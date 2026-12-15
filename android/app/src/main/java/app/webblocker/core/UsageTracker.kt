package app.webblocker.core

import java.net.IDN
import java.time.Instant
import java.time.ZoneId
import kotlin.math.ceil

/** What the watcher saw in the browser in front: its name and the address bar's text. */
data class Snapshot(val browser: String, val addressBar: String, val editing: Boolean = false)

/** Time spent on one page, for history. */
data class Visit(val startMillis: Long, val endMillis: Long, val browser: String, val host: String, val url: String)

fun interface VisitSink {
    fun record(visit: Visit)
}

sealed class TrackerAction {
    /** Leave the browser (go to the home screen): the page in front is blocked. */
    data class GoHome(val host: String) : TrackerAction()
    data class Notify(val title: String, val text: String) : TrackerAction()
    /** Today's time for [domain] is used up: block it until the day ends (6 AM). */
    data class LimitReached(val domain: String) : TrackerAction()
}

/**
 * Counts time per site while a browser is in front and the screen is on (so a video
 * counts too), warns at 5 and 1 minutes left, reports "time's up", and sends you away
 * from pages that are blocked. Called about once a second.
 */
class UsageTracker(private val sink: VisitSink, private val zone: ZoneId = ZoneId.systemDefault()) {
    companion object {
        const val MAX_GAP_MS = 3_000L          // longer gaps between ticks aren't counted
        const val MAX_SEGMENT_MS = 60_000L     // history is written at least once a minute
        const val CLOSE_COOLDOWN_MS = 2_000L

        /**
         * The site in an address bar ("example.com", "https://www.example.com/x"), or null
         * for searches being typed, browser pages, IP addresses and names without a dot.
         */
        fun hostFromAddressBar(value: String): String? {
            val s = value.trim()
            if (s.isEmpty() || s.any { it.isWhitespace() }) return null
            val scheme = s.indexOf("://")
            if (scheme >= 0) {
                val name = s.substring(0, scheme).lowercase()
                if (name != "http" && name != "https") return null
            } else if (Regex("^[a-zA-Z][a-zA-Z0-9+.-]*:[^0-9]").containsMatchIn(s)) {
                return null   // about:blank, chrome://, view-source:, data: ...
            }
            var h = (if (scheme >= 0) s.substring(scheme + 3) else s)
                .substringBefore('/').substringBefore('?').substringBefore('#')
                .substringAfterLast('@').substringBefore(':').trimEnd('.').lowercase()
            if (!h.contains('.') || h.all { it.isDigit() || it == '.' } || h.startsWith("[")) return null
            h = try { IDN.toASCII(h, IDN.ALLOW_UNASSIGNED).lowercase() } catch (e: IllegalArgumentException) { return null }
            if (h.split('.').any { it.isEmpty() || it.length > 63 }) return null
            if (h.any { !(it in 'a'..'z' || it in '0'..'9' || it == '-' || it == '.' || it == '_') }) return null
            return if (h.startsWith("www.")) h.substring(4) else h
        }
    }

    private class Open(val browser: String, val host: String, var url: String, val start: Long, var end: Long)

    /** Milliseconds per site today. */
    val usageByHost = mutableMapOf<String, Long>()

    private var day = Long.MIN_VALUE
    private var current: Open? = null
    private var lastTick = 0L
    private var lastHost: String? = null
    private var sameHostTicks = 0
    private var lastClose = Long.MIN_VALUE / 2
    private val warned = mutableSetOf<String>()
    private val reported = mutableSetOf<String>()

    /** Starts the day from what history already holds (after the app restarts). */
    fun seed(epochDay: Long, usage: Map<String, Long>) {
        day = epochDay
        usageByHost.clear()
        usageByHost.putAll(usage)
    }

    /** Time used today on [domain] and its subdomains. */
    fun usedMillis(domain: String) = usageByHost.entries.filter { Domains.isSameOrSubdomain(it.key, domain) }.sumOf { it.value }

    fun tick(now: Long, snap: Snapshot?, screenOn: Boolean, rules: RuleBook): List<TrackerAction> {
        rollOver(now)
        val host = snap?.takeIf { !it.editing }?.let { hostFromAddressBar(it.addressBar) }
        val active = screenOn && host != null

        // Time
        val c = current
        val gap = now - lastTick
        if (active && c != null && c.host == host && c.browser == snap!!.browser && gap in 1..MAX_GAP_MS) {
            usageByHost[host!!] = (usageByHost[host] ?: 0) + gap
            c.end = now
            c.url = snap.addressBar
            if (c.end - c.start >= MAX_SEGMENT_MS) {
                record(c)
                current = Open(c.browser, c.host, c.url, now, now)
            }
        } else {
            c?.let { record(it) }
            current = if (active) Open(snap!!.browser, host!!, snap.addressBar, now, now) else null
        }
        lastTick = now

        if (!active) {
            lastHost = null
            sameHostTicks = 0
            return emptyList()
        }

        // Limits and blocks
        if (host == lastHost) sameHostTicks++ else { lastHost = host; sameHostTicks = 1 }
        val actions = mutableListOf<TrackerAction>()
        val rule = rules.ruleFor(host!!)
        val limit = rule?.dailyLimitMinutes
        if (rule != null && limit != null && rules.state.blockingOn && !rules.isUnlocked(rule.domain) && !rules.isLimitReached(rule.domain)) {
            val left = limit * 60_000L - usedMillis(rule.domain)
            if (left <= 0) {
                if (reported.add(rule.domain)) {
                    actions += TrackerAction.LimitReached(rule.domain)
                    actions += TrackerAction.Notify("Time's up", "${rule.domain} is blocked until ${Day.START_TEXT}.")
                    lastClose = now
                    actions += TrackerAction.GoHome(host)
                }
                return actions
            }
            val minutes = ceil(left / 60_000.0).toInt()
            if (left <= 60_000 && warned.add("${rule.domain}:1")) {
                warned += "${rule.domain}:5"
                actions += TrackerAction.Notify("1 minute left", "on ${rule.domain} today.")
            } else if (left <= 5 * 60_000 && warned.add("${rule.domain}:5")) {
                actions += TrackerAction.Notify("$minutes minutes left", "on ${rule.domain} today.")
            }
        }
        if (rules.isBlocked(host) && sameHostTicks >= 2 && now - lastClose >= CLOSE_COOLDOWN_MS) {
            lastClose = now
            val domain = rule?.domain ?: host
            val why = if (limit != null) "Today's time on $domain is used up." else "$domain is blocked."
            actions += TrackerAction.Notify("Blocked", why)
            actions += TrackerAction.GoHome(host)
        }
        return actions
    }

    /** Writes the visit in progress to history (when the watcher stops). */
    fun flush() {
        current?.let { record(it) }
        current = null
    }

    private fun record(o: Open) {
        if (o.end - o.start >= 1000) sink.record(Visit(o.start, o.end, o.browser, o.host, o.url))
    }

    private fun rollOver(now: Long) {
        val today = Day.of(now, zone)
        if (today == day) return
        flush()
        day = today
        usageByHost.clear()
        warned.clear()
        reported.clear()
    }
}
