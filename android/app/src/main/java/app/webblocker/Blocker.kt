package app.webblocker

import android.content.Context
import app.webblocker.core.BlockerState
import app.webblocker.core.Change
import app.webblocker.core.Outcome
import app.webblocker.core.Pending
import app.webblocker.core.RuleBook
import app.webblocker.core.SiteRule
import app.webblocker.core.SyncMerge
import app.webblocker.core.SyncSet
import app.webblocker.core.UnlockSettings
import app.webblocker.core.UsageTracker
import org.json.JSONArray
import org.json.JSONObject
import java.io.File

/**
 * The app's one RuleBook, shared by the screen and the VPN service (same process),
 * saved to rules.json (same shape as the PC's) and state.json after every change.
 */
object Blocker {
    private var book: RuleBook? = null
    private lateinit var rulesFile: File
    private lateinit var stateFile: File

    /** Browsing history, and today's time per site (used on the main thread only). */
    lateinit var history: HistoryDb
        private set
    lateinit var tracker: UsageTracker
        private set

    /** The last sites blocked, newest first, for the screen. */
    private val recent = ArrayDeque<Pair<Long, String>>()

    @Synchronized
    fun init(context: Context) {
        if (book != null) return
        val dir = context.applicationContext.filesDir
        rulesFile = File(dir, "rules.json")
        stateFile = File(dir, "state.json")
        book = RuleBook(load())
        history = HistoryDb(context)
        tracker = UsageTracker(history)
        val today = app.webblocker.core.Day.of(System.currentTimeMillis())
        tracker.seed(today, history.timeByHostSince(app.webblocker.core.Day.startMillis(today)))
        SyncClient.start(context)
    }

    private val b get() = book ?: error("Blocker.init wasn't called")
    val rules: RuleBook get() = b
    val state: BlockerState get() = b.state

    fun isBlocked(host: String) = b.isBlocked(host)
    fun hasRule(host: String) = b.hasRule(host)

    fun request(change: Change): Outcome = edit { b.request(change) }
    fun confirm(id: String, answer: String): Outcome = edit { b.confirm(id, answer) }
    fun cancel(id: String?): Outcome = edit { b.cancel(id) }
    fun relock(domain: String): Outcome = edit { b.relock(domain) }
    fun turnOn() = edit { b.turnOn() }
    fun tick(): List<String> = edit { b.tick() }
    fun markLimitReached(domain: String) = edit { b.markLimitReached(domain) }

    fun noteBlocked(host: String) = synchronized(recent) {
        // Browsers retry blocked lookups constantly: keep each site once, newest first.
        recent.removeAll { it.second == host }
        recent.addFirst(System.currentTimeMillis() to host)
        while (recent.size > 30) recent.removeLast()
    }

    fun recentlyBlocked(): List<Pair<Long, String>> = synchronized(recent) { recent.toList() }

    /** Merges the other device's sites (from sync). Returns what changed, or null. */
    fun mergeRemote(sites: List<SiteRule>, removed: Map<String, Long>): String? = edit { b.mergeRemote(sites, removed) }

    /** The site list as sync sees it. */
    fun syncSet(): SyncSet = synchronized(b) { SyncSet(b.state.rules.toList(), b.state.removed.toMap()) }

    private inline fun <T> edit(action: () -> T): T = synchronized(this) {
        synchronized(b) {
            val before = SyncMerge.digest(syncSet())
            action().also {
                save()
                if (SyncMerge.digest(syncSet()) != before) SyncClient.poke()
            }
        }
    }

    // ---- Files -----------------------------------------------------------------------------

    private fun load(): BlockerState {
        val state = BlockerState()
        readJson(rulesFile)?.let { j ->
            state.rules += SyncJson.sitesFrom(j.optJSONArray("sites"))
            state.removed += SyncJson.removedFrom(j.optJSONArray("removed"))
            j.optJSONObject("unlock")?.let { u ->
                val d = UnlockSettings()
                state.unlock = UnlockSettings(
                    challengeLength = u.optInt("challengeLength", d.challengeLength),
                    challengeStep = u.optInt("challengeStep", d.challengeStep),
                    maxChallengeLength = u.optInt("maxChallengeLength", d.maxChallengeLength),
                    delayMinutes = u.optInt("delayMinutes", d.delayMinutes),
                    maxUnlockMinutes = u.optInt("maxUnlockMinutes", d.maxUnlockMinutes),
                )
            }
        }
        readJson(stateFile)?.let { j ->
            state.blockingOn = j.optBoolean("blockingOn", false)
            state.loosenDay = j.optLong("loosenDay", -1)
            state.loosenCount = j.optInt("loosenCount", 0)
            j.optJSONObject("unlockedUntil")?.let { u -> u.keys().forEach { state.unlockedUntil[it] = u.getLong(it) } }
            j.optJSONObject("limitReachedDay")?.let { u -> u.keys().forEach { state.limitReachedDay[it] = u.getLong(it) } }
            j.optJSONArray("pending")?.let { a ->
                for (i in 0 until a.length()) {
                    val p = a.getJSONObject(i)
                    changeFrom(p.getJSONObject("change"))?.let { state.pending += Pending(p.getString("id"), it, p.getLong("activateAt")) }
                }
            }
        }
        return state
    }

    private fun save() {
        val s = b.state
        val rules = JSONObject()
            .put("version", 1)
            .put("sites", JSONArray(s.rules.map { SyncJson.siteTo(it) }))
            .put("removed", SyncJson.removedTo(s.removed))
            .put("unlock", JSONObject()
                .put("challengeLength", s.unlock.challengeLength)
                .put("challengeStep", s.unlock.challengeStep)
                .put("maxChallengeLength", s.unlock.maxChallengeLength)
                .put("delayMinutes", s.unlock.delayMinutes)
                .put("maxUnlockMinutes", s.unlock.maxUnlockMinutes))
        val state = JSONObject()
            .put("blockingOn", s.blockingOn)
            .put("loosenDay", s.loosenDay)
            .put("loosenCount", s.loosenCount)
            .put("unlockedUntil", JSONObject(s.unlockedUntil as Map<*, *>))
            .put("limitReachedDay", JSONObject(s.limitReachedDay as Map<*, *>))
            .put("pending", JSONArray(s.pending.map {
                JSONObject().put("id", it.id).put("activateAt", it.activateAtMillis).put("change", changeTo(it.change))
            }))
        writeJson(rulesFile, rules)
        writeJson(stateFile, state)
    }

    private fun changeTo(c: Change): JSONObject = when (c) {
        is Change.Add -> JSONObject().put("kind", "add").put("domain", c.domain).apply { c.limitMinutes?.let { put("minutes", it) } }
        is Change.SetLimit -> JSONObject().put("kind", "limit").put("domain", c.domain).apply { c.minutes?.let { put("minutes", it) } }
        is Change.Remove -> JSONObject().put("kind", "remove").put("domain", c.domain)
        is Change.SetEnabled -> JSONObject().put("kind", "enable").put("domain", c.domain).put("enabled", c.enabled)
        is Change.Unlock -> JSONObject().put("kind", "unlock").put("domain", c.domain).put("minutes", c.minutes)
        Change.StopBlocking -> JSONObject().put("kind", "stop")
    }

    private fun changeFrom(j: JSONObject): Change? = when (j.optString("kind")) {
        "add" -> Change.Add(j.getString("domain"), if (j.has("minutes")) j.getInt("minutes") else null)
        "limit" -> Change.SetLimit(j.getString("domain"), if (j.has("minutes")) j.getInt("minutes") else null)
        "remove" -> Change.Remove(j.getString("domain"))
        "enable" -> Change.SetEnabled(j.getString("domain"), j.getBoolean("enabled"))
        "unlock" -> Change.Unlock(j.getString("domain"), j.getInt("minutes"))
        "stop" -> Change.StopBlocking
        else -> null
    }

    private fun readJson(f: File): JSONObject? =
        if (!f.exists()) null else try { JSONObject(f.readText()) } catch (e: Exception) { null }

    private fun writeJson(f: File, j: JSONObject) {
        val tmp = File(f.path + ".tmp")
        tmp.writeText(j.toString(2))
        if (!tmp.renameTo(f)) { f.delete(); tmp.renameTo(f) }
    }
}
