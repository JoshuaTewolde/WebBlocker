package app.webblocker.core

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.LocalDate
import java.time.ZoneId
import java.time.ZonedDateTime

/** Days start at 6 AM, as on the PC (LocalDayStartsAt6AM in HistoryAndAddressTests.cs). */
class DayTest {
    private val eastern = ZoneId.of("America/New_York")
    private fun at(day: Int, hour: Int) = ZonedDateTime.of(2026, 12, day, hour, 0, 0, 0, eastern).toInstant().toEpochMilli()
    private fun epoch(day: Int) = LocalDate.of(2026, 12, day).toEpochDay()

    @Test fun afterMidnightCountsTowardTheEveningBefore() {
        assertEquals(epoch(14), Day.of(at(14, 22), eastern))
        assertEquals(epoch(14), Day.of(at(15, 2), eastern))
        assertEquals(epoch(14), Day.of(at(15, 5) + 59 * 60_000L, eastern))
        assertEquals(epoch(15), Day.of(at(15, 6), eastern))
        assertEquals(at(14, 6), Day.startMillis(epoch(14), eastern))
    }

    @Test fun usedUpLimitLastsUntil6AM() {
        var now = at(14, 22)
        val book = RuleBook(BlockerState(blockingOn = true), { now }, eastern)
        book.request(Change.Add("youtube.com", 30))
        book.markLimitReached("youtube.com")
        now = at(15, 1); book.tick()
        assertTrue(book.isBlocked("youtube.com"))
        now = at(15, 5); book.tick()
        assertTrue(book.isBlocked("youtube.com"))
        now = at(15, 6); book.tick()
        assertFalse(book.isBlocked("youtube.com"))
    }
}
