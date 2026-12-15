package app.webblocker

import app.webblocker.core.SiteRule
import org.json.JSONArray
import org.json.JSONObject
import java.time.Instant

/** A device's post: its whole site list. Same JSON as the PC's SyncMessage. */
data class SyncMessage(
    val device: String,
    val name: String,
    val sentAt: Long,
    val sites: List<SiteRule>,
    val removed: Map<String, Long>,
)

/** The JSON shapes shared with the PC: sites as in rules.json, times as ISO-8601 UTC. */
object SyncJson {
    fun iso(millis: Long): String = Instant.ofEpochMilli(millis).toString()
    fun millis(iso: String): Long = Instant.parse(iso).toEpochMilli()

    fun siteTo(r: SiteRule): JSONObject = JSONObject()
        .put("domain", r.domain).put("subdomains", JSONArray(r.subdomains)).put("enabled", r.enabled)
        .apply {
            r.dailyLimitMinutes?.let { put("dailyLimitMinutes", it) }
            r.updatedAt?.let { put("updatedUtc", iso(it)) }
        }

    fun siteFrom(s: JSONObject): SiteRule = SiteRule(
        domain = s.getString("domain").lowercase(),
        enabled = s.optBoolean("enabled", true),
        dailyLimitMinutes = if (s.has("dailyLimitMinutes") && !s.isNull("dailyLimitMinutes")) s.getInt("dailyLimitMinutes") else null,
        subdomains = s.optJSONArray("subdomains")?.let { a -> List(a.length()) { a.getString(it) } } ?: listOf("www", "m"),
        updatedAt = s.optString("updatedUtc").takeIf { it.isNotEmpty() && it != "null" }?.let { millis(it) },
    )

    fun sitesFrom(a: JSONArray?): List<SiteRule> =
        if (a == null) emptyList() else List(a.length()) { siteFrom(a.getJSONObject(it)) }

    fun removedTo(removed: Map<String, Long>): JSONArray =
        JSONArray(removed.entries.sortedBy { it.key }.map { (d, t) -> JSONObject().put("domain", d).put("removedUtc", iso(t)) })

    fun removedFrom(a: JSONArray?): Map<String, Long> {
        val out = mutableMapOf<String, Long>()
        if (a != null) for (i in 0 until a.length()) {
            val r = a.getJSONObject(i)
            out[r.getString("domain").lowercase()] = millis(r.getString("removedUtc"))
        }
        return out
    }

    fun messageTo(m: SyncMessage): String = JSONObject()
        .put("v", 1).put("device", m.device).put("name", m.name).put("sentUtc", iso(m.sentAt))
        .put("sites", JSONArray(m.sites.map { siteTo(it) }))
        .put("removed", removedTo(m.removed))
        .toString()

    /** Null if it isn't a message we understand. */
    fun messageFrom(json: String): SyncMessage? = try {
        val j = JSONObject(json)
        SyncMessage(
            device = j.getString("device"),
            name = j.optString("name", "Other device"),
            sentAt = millis(j.getString("sentUtc")),
            sites = sitesFrom(j.optJSONArray("sites")),
            removed = removedFrom(j.optJSONArray("removed")),
        )
    } catch (e: Exception) {
        null
    }
}
