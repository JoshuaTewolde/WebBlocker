package app.webblocker.core

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.ZoneOffset
import java.time.ZonedDateTime

class UsageTrackerTest {
    private var now = ZonedDateTime.of(2026, 12, 14, 15, 0, 0, 0, ZoneOffset.UTC).toInstant().toEpochMilli()
    private val visits = mutableListOf<Visit>()
    private val book = RuleBook(BlockerState(blockingOn = true), { now }, ZoneOffset.UTC)
    private val tracker = UsageTracker({ visits += it }, ZoneOffset.UTC)

    private fun chrome(address: String, editing: Boolean = false) = Snapshot("Chrome", address, editing)

    /** [seconds] one-second ticks on [snap]; returns every action. */
    private fun run(seconds: Int, snap: Snapshot?, screenOn: Boolean = true): List<TrackerAction> {
        val actions = mutableListOf<TrackerAction>()
        repeat(seconds) {
            actions += tracker.tick(now, snap, screenOn, book)
            // The watcher marks the limit as soon as it's reported.
            actions.filterIsInstance<TrackerAction.LimitReached>().forEach { book.markLimitReached(it.domain) }
            now += 1000
        }
        return actions
    }

    @Test
    fun addressBarParsing() {
        assertEquals("example.com", UsageTracker.hostFromAddressBar("example.com"))
        assertEquals("example.com", UsageTracker.hostFromAddressBar("https://www.example.com/a?b"))
        assertEquals("m.youtube.com", UsageTracker.hostFromAddressBar("m.youtube.com/watch?v=1"))
        assertEquals("example.com", UsageTracker.hostFromAddressBar("example.com:8080/x"))
        assertNull(UsageTracker.hostFromAddressBar("how to bake bread"))
        assertNull(UsageTracker.hostFromAddressBar("chrome://settings"))
        assertNull(UsageTracker.hostFromAddressBar("about:blank"))
        assertNull(UsageTracker.hostFromAddressBar("192.168.0.1"))
        assertNull(UsageTracker.hostFromAddressBar("localhost"))
        assertNull(UsageTracker.hostFromAddressBar("ftp://example.com"))
        assertNull(UsageTracker.hostFromAddressBar("Search or type URL"))
    }

    @Test
    fun countsTimeWhileThePageIsInFrontAndTheScreenIsOn() {
        run(31, chrome("example.com"))
        run(10, chrome("example.com"), screenOn = false)
        run(10, null)                                     // another app in front
        run(5, chrome("example.com", editing = true))     // typing in the address bar
        tracker.flush()

        assertEquals(30_000L, tracker.usageByHost["example.com"])
        assertEquals(1, visits.size)
        assertEquals("example.com", visits[0].host)
        assertEquals(30_000L, visits[0].endMillis - visits[0].startMillis)
    }

    @Test
    fun longStaysAreWrittenToHistoryEveryMinute() {
        run(150, chrome("youtube.com/watch?v=x"))
        assertEquals(2, visits.size)
        tracker.flush()
        assertEquals(149_000L, visits.sumOf { it.endMillis - it.startMillis })
    }

    @Test
    fun gapsArentCounted() {
        run(10, chrome("example.com"))
        now += 60_000                                     // the phone slept
        run(10, chrome("example.com"))
        assertEquals(18_000L, tracker.usageByHost["example.com"])
    }

    @Test
    fun warnsThenTimesUpThenLeavesAndBlocks() {
        book.request(Change.Add("youtube.com", limitMinutes = 6))
        assertFalse(book.isBlocked("youtube.com"))

        val actions = run(6 * 60 + 5, chrome("m.youtube.com/watch"))
        val notes = actions.filterIsInstance<TrackerAction.Notify>().map { it.title }
        assertEquals(listOf("5 minutes left", "1 minute left", "Time's up"), notes.take(3))
        assertEquals(1, actions.count { it is TrackerAction.LimitReached })
        assertTrue(actions.any { it is TrackerAction.GoHome })
        assertTrue(book.isBlocked("youtube.com"))
        assertTrue(book.isBlocked("m.youtube.com"))

        // Coming back keeps being sent away, but not more than every 2 seconds.
        val again = run(6, chrome("youtube.com"))
        assertEquals(3, again.count { it is TrackerAction.GoHome })
    }

    @Test
    fun alwaysBlockedSiteIsLeftAfterTwoTicks() {
        book.request(Change.Add("reddit.com"))
        val first = run(1, chrome("reddit.com"))
        assertTrue(first.none { it is TrackerAction.GoHome })
        val second = run(1, chrome("reddit.com"))
        assertTrue(second.any { it is TrackerAction.GoHome })
    }

    @Test
    fun unlockedSitesAreCountedButLeftAlone() {
        book.request(Change.Add("reddit.com"))
        book.state.unlock = book.state.unlock.copy(delayMinutes = 0)
        val c = (book.request(Change.Unlock("reddit.com", 10)) as Outcome.NeedsTyping).challenge
        book.confirm(c.id, c.text)

        val actions = run(30, chrome("reddit.com"))
        assertTrue(actions.none { it is TrackerAction.GoHome })
        assertEquals(29_000L, tracker.usageByHost["reddit.com"])
    }

    @Test
    fun usageAddsUpAcrossSubdomains() {
        run(11, chrome("www.youtube.com"))
        run(11, chrome("m.youtube.com"))
        assertEquals(20_000L, tracker.usedMillis("youtube.com"))
    }

    @Test
    fun newDayStartsFromZero() {
        book.request(Change.Add("youtube.com", limitMinutes = 1))
        run(70, chrome("youtube.com"))
        assertTrue(book.isLimitReached("youtube.com"))

        now = ZonedDateTime.of(2026, 12, 15, 9, 0, 0, 0, ZoneOffset.UTC).toInstant().toEpochMilli()
        run(5, chrome("youtube.com"))
        assertEquals(4_000L, tracker.usedMillis("youtube.com"))
        assertFalse(book.isLimitReached("youtube.com"))
        assertFalse(book.isBlocked("youtube.com"))
    }

    @Test
    fun seededUsageCountsTowardTheLimit() {
        book.request(Change.Add("youtube.com", limitMinutes = 10))
        tracker.seed(book.today(), mapOf("youtube.com" to 10 * 60_000L - 2_000))
        val actions = run(5, chrome("youtube.com"))
        assertTrue(actions.any { it is TrackerAction.LimitReached })
    }
}
