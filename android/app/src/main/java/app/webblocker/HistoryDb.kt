package app.webblocker

import android.content.ContentValues
import android.content.Context
import android.database.sqlite.SQLiteDatabase
import android.database.sqlite.SQLiteOpenHelper
import app.webblocker.core.Visit
import app.webblocker.core.VisitSink
import java.util.concurrent.Executors

/** Browsing history on the phone: one row per stretch of time on a page (history.db). */
class HistoryDb(context: Context) : SQLiteOpenHelper(context.applicationContext, "history.db", null, 1), VisitSink {
    private val writer = Executors.newSingleThreadExecutor()

    override fun onCreate(db: SQLiteDatabase) {
        db.execSQL(
            """CREATE TABLE visits (
                 id INTEGER PRIMARY KEY AUTOINCREMENT,
                 start_ms INTEGER NOT NULL,
                 end_ms INTEGER NOT NULL,
                 browser TEXT NOT NULL,
                 host TEXT NOT NULL,
                 url TEXT NOT NULL)"""
        )
        db.execSQL("CREATE INDEX visits_start ON visits(start_ms)")
    }

    override fun onUpgrade(db: SQLiteDatabase, oldVersion: Int, newVersion: Int) {}

    override fun record(visit: Visit) {
        writer.execute {
            writableDatabase.insert("visits", null, ContentValues().apply {
                put("start_ms", visit.startMillis)
                put("end_ms", visit.endMillis)
                put("browser", visit.browser)
                put("host", visit.host)
                put("url", visit.url)
            })
        }
    }

    /** Milliseconds per site since [sinceMillis]. */
    fun timeByHostSince(sinceMillis: Long): Map<String, Long> {
        val result = mutableMapOf<String, Long>()
        readableDatabase.rawQuery(
            "SELECT host, SUM(end_ms - start_ms) FROM visits WHERE start_ms >= ? GROUP BY host",
            arrayOf(sinceMillis.toString())
        ).use { c -> while (c.moveToNext()) result[c.getString(0)] = c.getLong(1) }
        return result
    }

    /** Milliseconds per local day (epoch day) since [sinceMillis]. */
    fun timeByDaySince(sinceMillis: Long, zoneOffsetMillis: (Long) -> Int): Map<Long, Long> {
        val result = mutableMapOf<Long, Long>()
        readableDatabase.rawQuery(
            "SELECT start_ms, end_ms FROM visits WHERE start_ms >= ?",
            arrayOf(sinceMillis.toString())
        ).use { c ->
            while (c.moveToNext()) {
                val start = c.getLong(0)
                // Days start at 6 AM (see Day.kt).
                val day = Math.floorDiv(start + zoneOffsetMillis(start) - app.webblocker.core.Day.START_HOUR * 3_600_000L, 86_400_000L)
                result[day] = (result[day] ?: 0) + (c.getLong(1) - start)
            }
        }
        return result
    }
}
