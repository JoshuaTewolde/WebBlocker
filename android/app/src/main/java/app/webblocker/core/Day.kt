package app.webblocker.core

import java.time.Instant
import java.time.LocalDate
import java.time.LocalTime
import java.time.ZoneId

/**
 * WebBlocker's days start at 6 AM, not midnight: time after midnight still counts toward
 * the evening before, and used-up limits come back at 6 AM. (Same as the PC's LocalDay.)
 */
object Day {
    const val START_HOUR = 6L
    const val START_TEXT = "6 AM"

    /** Which day [millis] belongs to, as an epoch day (named by the date it starts on). */
    fun of(millis: Long, zone: ZoneId = ZoneId.systemDefault()): Long =
        Instant.ofEpochMilli(millis).atZone(zone).minusHours(START_HOUR).toLocalDate().toEpochDay()

    /** When [epochDay] starts (6 AM local), in epoch millis. */
    fun startMillis(epochDay: Long, zone: ZoneId = ZoneId.systemDefault()): Long =
        LocalDate.ofEpochDay(epochDay).atTime(LocalTime.of(START_HOUR.toInt(), 0)).atZone(zone).toInstant().toEpochMilli()
}
