package app.webblocker.core

import java.security.SecureRandom
import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter

/** One site. Same fields as the PC's rules.json, so the two can share rules. */
data class SiteRule(
    val domain: String,
    val enabled: Boolean = true,
    val dailyLimitMinutes: Int? = null,
    val subdomains: List<String> = listOf("www", "m"),
    /** When this rule last changed (epoch millis), for syncing; null for rules from before sync. */
    val updatedAt: Long? = null,
)

data class UnlockSettings(
    val challengeLength: Int = 40,
    val challengeStep: Int = 20,
    val maxChallengeLength: Int = 200,
    val delayMinutes: Int = 5,
    val maxUnlockMinutes: Int = 60,
)

sealed class Change {
    /** Block a site; with [limitMinutes], only once that much time is used up each day. */
    data class Add(val domain: String, val limitMinutes: Int? = null) : Change()
    /** Change a site's daily limit; null means always blocked. */
    data class SetLimit(val domain: String, val minutes: Int?) : Change()
    data class Remove(val domain: String) : Change()
    data class SetEnabled(val domain: String, val enabled: Boolean) : Change()
    data class Unlock(val domain: String, val minutes: Int) : Change()
    data object StopBlocking : Change()
}

data class Pending(val id: String, val change: Change, val activateAtMillis: Long)

class BlockerState(
    val rules: MutableList<SiteRule> = mutableListOf(),
    var unlock: UnlockSettings = UnlockSettings(),
    var blockingOn: Boolean = false,
    val unlockedUntil: MutableMap<String, Long> = mutableMapOf(),
    val pending: MutableList<Pending> = mutableListOf(),
    var loosenDay: Long = -1,     // the local day (epoch day) loosenCount is for
    var loosenCount: Int = 0,
    val limitReachedDay: MutableMap<String, Long> = mutableMapOf(),   // domain -> local epoch day its time ran out
    val removed: MutableMap<String, Long> = mutableMapOf(),           // domain -> when it was removed (for sync)
)

data class Challenge(val id: String, val text: String, val description: String, val delayMinutes: Int)

sealed class Outcome {
    data class Done(val message: String) : Outcome()
    data class NeedsTyping(val challenge: Challenge) : Outcome()
    data class Failed(val message: String) : Outcome()
}

/**
 * The rules and what it takes to change them. Tightening happens at once. Loosening
 * (removing or turning off a site, unlocking it, turning blocking off) needs a random
 * text typed by hand, then waits [UnlockSettings.delayMinutes] before it happens.
 */
class RuleBook(
    val state: BlockerState,
    private val clock: () -> Long = System::currentTimeMillis,
    private val zone: ZoneId = ZoneId.systemDefault(),
    private val random: SecureRandom = SecureRandom(),
) {
    companion object {
        const val ALPHABET = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789"
        const val CHALLENGE_LIFETIME_MS = 15 * 60_000L
        const val DEFAULT_UNLOCK_MINUTES = 15
        const val MAX_LIMIT_MINUTES = 24 * 60
    }

    private class Open(val challenge: Challenge, val change: Change, val expiresAt: Long)

    private val open = mutableMapOf<String, Open>()
    private val timeFormat = DateTimeFormatter.ofPattern("h:mm a").withZone(zone)

    private fun now() = clock()

    fun find(domain: String) = state.rules.firstOrNull { it.domain.equals(domain, ignoreCase = true) }

    fun isUnlocked(domain: String) = (state.unlockedUntil[domain] ?: 0) > now()

    /** The enabled rule that covers [host]; the most specific one if several do. */
    @Synchronized
    fun ruleFor(host: String): SiteRule? = state.rules
        .filter { it.enabled && Domains.isSameOrSubdomain(host, it.domain) }
        .maxByOrNull { it.domain.length }

    /**
     * Whether [host] is blocked right now: always-blocked sites, and sites whose daily time
     * has run out today, unless unlocked.
     */
    @Synchronized
    fun isBlocked(host: String): Boolean {
        if (!state.blockingOn) return false
        val rule = ruleFor(host) ?: return false
        if (isUnlocked(rule.domain)) return false
        return rule.dailyLimitMinutes == null || isLimitReached(rule.domain)
    }

    @Synchronized
    fun isLimitReached(domain: String) = state.limitReachedDay[domain] == today()

    /** Records that [domain] used up today's time. Only for sites that have a limit. */
    @Synchronized
    fun markLimitReached(domain: String): Boolean {
        if (find(domain)?.dailyLimitMinutes == null || isLimitReached(domain)) return false
        state.limitReachedDay[domain] = today()
        return true
    }

    /** Whether [host] falls under an enabled rule (blocked or unlocked right now). */
    @Synchronized
    fun hasRule(host: String) = state.rules.any { it.enabled && Domains.isSameOrSubdomain(host, it.domain) }

    @Synchronized
    fun turnOn(): Boolean {
        if (state.blockingOn) return false
        state.blockingOn = true
        return true
    }

    @Synchronized
    fun request(change: Change): Outcome {
        validate(change)?.let { return Outcome.Failed(it) }
        if (!isLoosening(change)) return Outcome.Done(apply(change))

        val text = buildString { repeat(challengeLength()) { append(ALPHABET[random.nextInt(ALPHABET.length)]) } }
        val challenge = Challenge(newId(), text, describe(change), state.unlock.delayMinutes)
        open.values.removeAll { it.expiresAt <= now() }
        open[challenge.id] = Open(challenge, change, now() + CHALLENGE_LIFETIME_MS)
        return Outcome.NeedsTyping(challenge)
    }

    @Synchronized
    fun confirm(challengeId: String, answer: String): Outcome {
        val o = open[challengeId] ?: return Outcome.Failed("That text was already used or has expired. Start again.")
        if (o.expiresAt <= now()) {
            open.remove(challengeId)
            return Outcome.Failed("That text has expired (after 15 minutes). Start again.")
        }
        if (answer.filterNot { it.isWhitespace() } != o.challenge.text)
            return Outcome.Failed("That doesn't match. Check it and try again (the same text still works).")

        open.remove(challengeId)
        countLoosening()
        validate(o.change)?.let { return Outcome.Failed(it) }
        val delay = state.unlock.delayMinutes
        if (delay <= 0) return Outcome.Done(apply(o.change))
        val p = Pending(newId(), o.change, now() + delay * 60_000L)
        state.pending.add(p)
        return Outcome.Done("Accepted. Will ${describe(o.change)} at ${time(p.activateAtMillis)} (in $delay min).")
    }

    /** Cancels one pending change, or all of them when [id] is null. */
    @Synchronized
    fun cancel(id: String?): Outcome {
        val gone = state.pending.filter { id == null || it.id == id }
        if (gone.isEmpty()) return Outcome.Failed("Nothing is waiting.")
        state.pending.removeAll(gone)
        return Outcome.Done("Cancelled: " + gone.joinToString(", ") { describe(it.change) })
    }

    @Synchronized
    fun relock(domain: String): Outcome {
        if (state.unlockedUntil.remove(domain) == null) return Outcome.Failed("$domain isn't unlocked.")
        return Outcome.Done("$domain is blocked again.")
    }

    /** Runs changes whose wait is over and ends unlocks. Returns what happened, for notifications. */
    @Synchronized
    fun tick(): List<String> {
        val messages = mutableListOf<String>()
        val due = state.pending.filter { it.activateAtMillis <= now() }
        for (p in due) {
            state.pending.remove(p)
            val problem = validate(p.change)
            messages += problem ?: apply(p.change)
        }
        state.limitReachedDay.values.removeAll { it < today() }
        val ended = state.unlockedUntil.filterValues { it <= now() }.keys
        for (d in ended) {
            state.unlockedUntil.remove(d)
            messages += "$d is blocked again."
        }
        return messages
    }

    /**
     * Merges another device's sites into these (see [SyncMerge]). That device already made
     * you type and wait for any loosening. Returns what changed, or null if nothing did.
     */
    @Synchronized
    fun mergeRemote(sites: List<SiteRule>, removed: Map<String, Long>): String? {
        val before = SyncSet(state.rules.toList(), state.removed.toMap())
        val after = SyncMerge.merge(before, SyncSet(sites, removed), now())
        if (SyncMerge.digest(after) == SyncMerge.digest(before)) return null
        state.rules.clear(); state.rules += after.sites
        state.removed.clear(); state.removed += after.removed
        for (old in before.sites) {
            val new = find(old.domain)
            if (new == null) {
                state.unlockedUntil.remove(old.domain)
                state.limitReachedDay.remove(old.domain)
            } else if (new.dailyLimitMinutes != old.dailyLimitMinutes) {
                state.limitReachedDay.remove(old.domain)   // the new limit counts from now
            }
        }
        return SyncMerge.describe(before, after)
    }

    fun challengeLength(): Int {
        val passed = if (state.loosenDay == today()) state.loosenCount else 0
        val u = state.unlock
        return minOf(u.maxChallengeLength, u.challengeLength + u.challengeStep * passed)
    }

    fun describe(change: Change) = when (change) {
        is Change.Add -> if (change.limitMinutes == null) "block ${change.domain}"
            else "allow ${change.domain} for ${change.limitMinutes} minutes a day"
        is Change.SetLimit -> if (change.minutes == null) "always block ${change.domain}"
            else "allow ${change.domain} for ${change.minutes} minutes a day"
        is Change.Remove -> "remove ${change.domain}"
        is Change.SetEnabled -> (if (change.enabled) "turn on " else "turn off ") + change.domain
        is Change.Unlock -> "unlock ${change.domain} for ${change.minutes} minute${if (change.minutes == 1) "" else "s"}"
        Change.StopBlocking -> "turn off all blocking"
    }

    fun time(millis: Long): String = timeFormat.format(Instant.ofEpochMilli(millis))

    internal fun isLoosening(change: Change): Boolean = when (change) {
        is Change.Add -> false
        is Change.SetLimit -> {
            val rule = find(change.domain)
            val old = rule?.dailyLimitMinutes
            rule?.enabled == true && change.minutes != null && (old == null || change.minutes > old)
        }
        is Change.Remove -> find(change.domain)?.enabled == true
        is Change.SetEnabled -> !change.enabled && find(change.domain)?.enabled == true
        is Change.Unlock -> true
        Change.StopBlocking -> state.blockingOn && state.rules.any { it.enabled }
    }

    private fun validate(change: Change): String? = when (change) {
        is Change.Add -> {
            val existing = find(change.domain)
            if (Domains.normalize(change.domain) != change.domain) "${change.domain} isn't a website address."
            else if (existing?.enabled == true) "${change.domain} is already in the list."
            else limitProblem(change.limitMinutes)
        }
        is Change.SetLimit -> if (find(change.domain) == null) "${change.domain} isn't in the list." else limitProblem(change.minutes)
        is Change.Remove -> if (find(change.domain) == null) "${change.domain} isn't in the list." else null
        is Change.SetEnabled -> if (find(change.domain) == null) "${change.domain} isn't in the list." else null
        is Change.Unlock -> {
            val rule = find(change.domain)
            when {
                rule == null || !rule.enabled -> "${change.domain} isn't blocked."
                change.minutes !in 1..state.unlock.maxUnlockMinutes -> "Unlock for 1 to ${state.unlock.maxUnlockMinutes} minutes."
                isUnlocked(rule.domain) -> "${change.domain} is already unlocked until ${time(state.unlockedUntil[rule.domain]!!)}."
                else -> null
            }
        }
        Change.StopBlocking -> if (!state.blockingOn) "Blocking is already off." else null
    }

    private fun apply(change: Change): String = when (change) {
        is Change.Add -> {
            state.rules.removeAll { it.domain == change.domain }
            state.rules += SiteRule(change.domain, dailyLimitMinutes = change.limitMinutes, updatedAt = now())
            state.removed.remove(change.domain)
            state.rules.sortBy { it.domain }
            if (change.limitMinutes == null) "Blocking ${change.domain}."
            else "${change.domain}: ${change.limitMinutes} minutes a day."
        }
        is Change.SetLimit -> {
            val i = state.rules.indexOfFirst { it.domain.equals(change.domain, ignoreCase = true) }
            val old = state.rules[i].dailyLimitMinutes
            state.rules[i] = state.rules[i].copy(dailyLimitMinutes = change.minutes, updatedAt = now())
            // More time than before: today's "time's up" no longer holds.
            if (change.minutes != null && (old == null || change.minutes > old)) state.limitReachedDay.remove(change.domain)
            if (change.minutes == null) "${change.domain} is always blocked now."
            else "${change.domain}: ${change.minutes} minutes a day."
        }
        is Change.Remove -> {
            state.rules.removeAll { it.domain.equals(change.domain, ignoreCase = true) }
            state.removed[change.domain.lowercase()] = now()
            state.unlockedUntil.remove(change.domain)
            state.limitReachedDay.remove(change.domain)
            "Removed ${change.domain}."
        }
        is Change.SetEnabled -> {
            val i = state.rules.indexOfFirst { it.domain.equals(change.domain, ignoreCase = true) }
            state.rules[i] = state.rules[i].copy(enabled = change.enabled, updatedAt = now())
            if (change.enabled) "Blocking ${change.domain} again." else "Turned off ${change.domain}."
        }
        is Change.Unlock -> {
            val until = now() + change.minutes * 60_000L
            state.unlockedUntil[change.domain] = until
            "${change.domain} is unlocked until ${time(until)}."
        }
        Change.StopBlocking -> {
            state.blockingOn = false
            "Blocking is off."
        }
    }

    private fun limitProblem(minutes: Int?) =
        if (minutes != null && minutes !in 1..MAX_LIMIT_MINUTES) "A daily limit is 1 to $MAX_LIMIT_MINUTES minutes." else null

    private fun countLoosening() {
        val day = today()
        if (state.loosenDay != day) {
            state.loosenDay = day
            state.loosenCount = 0
        }
        state.loosenCount++
    }

    /** Today as an epoch day; days start at 6 AM (see [Day]). */
    fun today() = Day.of(now(), zone)

    private fun newId() = buildString { repeat(8) { append("0123456789abcdef"[random.nextInt(16)]) } }
}
