package app.webblocker.core

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.ZoneOffset
import java.time.ZonedDateTime

class RuleBookTest {
    private var now = ZonedDateTime.of(2026, 12, 14, 15, 0, 0, 0, ZoneOffset.UTC).toInstant().toEpochMilli()
    private val book = RuleBook(BlockerState(blockingOn = true), { now }, ZoneOffset.UTC)

    private fun advance(minutes: Int) { now += minutes * 60_000L }

    private fun challenge(change: Change) = (book.request(change) as Outcome.NeedsTyping).challenge

    /** Asks, types the text, waits out the delay. */
    private fun loosen(change: Change) {
        val c = challenge(change)
        assertTrue(book.confirm(c.id, c.text) is Outcome.Done)
        advance(c.delayMinutes)
        book.tick()
    }

    @Test
    fun addingBlocksTheSiteAndEverySubdomainAtOnce() {
        assertTrue(book.request(Change.Add("reddit.com")) is Outcome.Done)
        assertTrue(book.isBlocked("reddit.com"))
        assertTrue(book.isBlocked("www.reddit.com"))
        assertTrue(book.isBlocked("i.old.reddit.com"))
        assertFalse(book.isBlocked("notreddit.com"))
    }

    @Test
    fun nothingIsBlockedWhileBlockingIsOff() {
        book.request(Change.Add("reddit.com"))
        book.state.blockingOn = false
        assertFalse(book.isBlocked("reddit.com"))
    }

    @Test
    fun removingNeedsTypingThenWaits() {
        book.request(Change.Add("reddit.com"))
        val c = challenge(Change.Remove("reddit.com"))
        assertEquals(40, c.text.length)
        assertTrue(c.text.all { it in RuleBook.ALPHABET })

        assertTrue(book.confirm(c.id, "wrong") is Outcome.Failed)
        val spaced = c.text.chunked(5).joinToString(" ")
        assertTrue(book.confirm(c.id, spaced) is Outcome.Done)
        assertTrue(book.isBlocked("reddit.com"))

        advance(4); book.tick()
        assertTrue(book.isBlocked("reddit.com"))
        advance(1); book.tick()
        assertFalse(book.isBlocked("reddit.com"))
        assertTrue(book.state.rules.isEmpty())
    }

    @Test
    fun challengeIsSingleUseAndExpires() {
        book.request(Change.Add("reddit.com"))
        val c = challenge(Change.Remove("reddit.com"))
        assertTrue(book.confirm(c.id, c.text) is Outcome.Done)
        assertTrue(book.confirm(c.id, c.text) is Outcome.Failed)

        val late = challenge(Change.Unlock("reddit.com", 10))
        advance(16)
        assertTrue(book.confirm(late.id, late.text) is Outcome.Failed)
    }

    @Test
    fun challengeGrowsEachTimeTodayAndResetsTomorrow() {
        for (d in listOf("a.com", "b.com", "c.com")) book.request(Change.Add(d))
        assertEquals(40, challenge(Change.Unlock("a.com", 5)).text.length)
        loosen(Change.Unlock("a.com", 5))
        assertEquals(60, challenge(Change.Unlock("b.com", 5)).text.length)
        loosen(Change.Unlock("b.com", 5))
        assertEquals(80, challenge(Change.Unlock("c.com", 5)).text.length)

        advance(24 * 60)
        assertEquals(40, challenge(Change.Unlock("c.com", 5)).text.length)
    }

    @Test
    fun unlockOpensForAWhile() {
        book.request(Change.Add("reddit.com"))
        loosen(Change.Unlock("reddit.com", 15))
        assertFalse(book.isBlocked("www.reddit.com"))

        advance(14); book.tick()
        assertFalse(book.isBlocked("reddit.com"))
        advance(1)
        assertEquals(listOf("reddit.com is blocked again."), book.tick())
        assertTrue(book.isBlocked("reddit.com"))
    }

    @Test
    fun relockAndCancel() {
        book.request(Change.Add("reddit.com"))
        loosen(Change.Unlock("reddit.com", 30))
        assertTrue(book.relock("reddit.com") is Outcome.Done)
        assertTrue(book.isBlocked("reddit.com"))

        val c = challenge(Change.Remove("reddit.com"))
        book.confirm(c.id, c.text)
        assertTrue(book.cancel(null) is Outcome.Done)
        advance(10); book.tick()
        assertTrue(book.isBlocked("reddit.com"))
    }

    @Test
    fun whatCountsAsLoosening() {
        book.request(Change.Add("reddit.com"))
        assertTrue(book.isLoosening(Change.Remove("reddit.com")))
        assertTrue(book.isLoosening(Change.SetEnabled("reddit.com", false)))
        assertTrue(book.isLoosening(Change.Unlock("reddit.com", 5)))
        assertTrue(book.isLoosening(Change.StopBlocking))
        assertFalse(book.isLoosening(Change.SetEnabled("reddit.com", true)))
        assertFalse(book.isLoosening(Change.Add("x.com")))

        loosen(Change.SetEnabled("reddit.com", false))
        assertFalse(book.isLoosening(Change.Remove("reddit.com")))   // nothing enforced, so free
        assertFalse(book.isLoosening(Change.StopBlocking))            // no enabled sites left
    }

    @Test
    fun stoppingBlockingIsLoosening() {
        book.request(Change.Add("reddit.com"))
        loosen(Change.StopBlocking)
        assertFalse(book.state.blockingOn)
        assertFalse(book.isBlocked("reddit.com"))
    }

    @Test
    fun badRequestsFailWithoutAChallenge() {
        book.request(Change.Add("reddit.com"))
        assertTrue(book.request(Change.Add("reddit.com")) is Outcome.Failed)   // already blocked
        assertTrue(book.request(Change.Add("not a site")) is Outcome.Failed)
        assertTrue(book.request(Change.Unlock("other.com", 5)) is Outcome.Failed)
        assertTrue(book.request(Change.Unlock("reddit.com", 600)) is Outcome.Failed)
        assertTrue(book.request(Change.Remove("other.com")) is Outcome.Failed)
    }

    @Test
    fun mostSpecificRuleWins() {
        book.request(Change.Add("reddit.com"))
        book.request(Change.Add("old.reddit.com"))
        loosen(Change.Unlock("old.reddit.com", 10))
        assertFalse(book.isBlocked("old.reddit.com"))
        assertTrue(book.isBlocked("www.reddit.com"))
    }

    @Test
    fun limitedSitesAreBlockedOnlyOnceTimeIsUp() {
        book.request(Change.Add("youtube.com", limitMinutes = 30))
        assertFalse(book.isBlocked("youtube.com"))
        assertTrue(book.hasRule("youtube.com"))

        assertTrue(book.markLimitReached("youtube.com"))
        assertFalse(book.markLimitReached("youtube.com"))      // once a day
        assertTrue(book.isBlocked("www.youtube.com"))

        advance(24 * 60)                                       // the next day
        book.tick()
        assertFalse(book.isBlocked("youtube.com"))
        assertTrue(book.state.limitReachedDay.isEmpty())
    }

    @Test
    fun onlySitesWithALimitCanRunOutOfTime() {
        book.request(Change.Add("reddit.com"))
        assertFalse(book.markLimitReached("reddit.com"))
        assertFalse(book.markLimitReached("unknown.com"))
    }

    @Test
    fun whichLimitChangesAreLoosening() {
        book.request(Change.Add("youtube.com", limitMinutes = 30))
        book.request(Change.Add("reddit.com"))
        assertFalse(book.isLoosening(Change.SetLimit("youtube.com", 10)))   // less time
        assertFalse(book.isLoosening(Change.SetLimit("youtube.com", null))) // always block
        assertTrue(book.isLoosening(Change.SetLimit("youtube.com", 60)))    // more time
        assertTrue(book.isLoosening(Change.SetLimit("reddit.com", 30)))     // from always blocked

        assertTrue(book.request(Change.SetLimit("youtube.com", 10)) is Outcome.Done)
        assertEquals(10, book.find("youtube.com")!!.dailyLimitMinutes)
        assertTrue(book.request(Change.SetLimit("youtube.com", 99999)) is Outcome.Failed)
        assertTrue(book.request(Change.Add("x.com", limitMinutes = 0)) is Outcome.Failed)
    }

    @Test
    fun moreTimeAfterTheTypingClearsTodaysBlock() {
        book.request(Change.Add("youtube.com", limitMinutes = 30))
        book.markLimitReached("youtube.com")
        loosen(Change.SetLimit("youtube.com", 60))
        assertFalse(book.isBlocked("youtube.com"))
        assertEquals(60, book.find("youtube.com")!!.dailyLimitMinutes)
    }

    @Test
    fun unlockWorksOnASiteWhoseTimeIsUp() {
        book.request(Change.Add("youtube.com", limitMinutes = 30))
        book.markLimitReached("youtube.com")
        loosen(Change.Unlock("youtube.com", 10))
        assertFalse(book.isBlocked("youtube.com"))
        advance(10); book.tick()
        assertTrue(book.isBlocked("youtube.com"))
    }
}
