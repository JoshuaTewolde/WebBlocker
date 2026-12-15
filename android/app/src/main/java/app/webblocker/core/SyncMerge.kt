package app.webblocker.core

import java.security.MessageDigest

/** A device's site list plus its "removed" markers (domain -> epoch millis). */
data class SyncSet(val sites: List<SiteRule>, val removed: Map<String, Long>)

/**
 * Merging two devices' site lists. Must give exactly what the PC's SyncMerge (Sync.cs) gives,
 * or the two would keep posting to each other.
 */
object SyncMerge {
    /** Removed-site markers are kept this long, then forgotten. */
    const val KEEP_REMOVED_MS = 60L * 24 * 60 * 60 * 1000

    /**
     * For each site, the newest of: this device's rule, the other's rule, and either
     * device's "removed" marker. A rule beats a removal made at the same moment. Rules
     * with no time (from before sync) count as oldest.
     */
    fun merge(local: SyncSet, remote: SyncSet, now: Long): SyncSet {
        val localSites = local.sites.associateBy { it.domain.lowercase() }
        val otherSites = mutableMapOf<String, SiteRule>()
        for (s in remote.sites) otherSites.putIfAbsent(s.domain.lowercase(), s)
        val removedAt = mutableMapOf<String, Long>()
        for ((d, t) in local.removed.entries + remote.removed.entries) {
            val k = d.lowercase()
            if (t > (removedAt[k] ?: Long.MIN_VALUE)) removedAt[k] = t
        }

        val sites = mutableListOf<SiteRule>()
        val removed = mutableMapOf<String, Long>()
        for (domain in (localSites.keys + otherSites.keys + removedAt.keys).toSortedSet()) {
            val site = newer(localSites[domain], otherSites[domain])
            val siteTime = site?.updatedAt ?: Long.MIN_VALUE
            val removedTime = removedAt[domain]
            if (site != null && (removedTime == null || siteTime >= removedTime)) {
                sites += site.copy(domain = domain, subdomains = site.subdomains.toList())
            } else if (removedTime != null && now - removedTime < KEEP_REMOVED_MS) {
                removed[domain] = removedTime
            }
        }
        return SyncSet(sites, removed)
    }

    private fun newer(a: SiteRule?, b: SiteRule?): SiteRule? {
        if (a == null || b == null) return a ?: b
        val ta = a.updatedAt ?: Long.MIN_VALUE
        val tb = b.updatedAt ?: Long.MIN_VALUE
        if (ta != tb) return if (ta > tb) a else b
        // Same moment: pick the same one on both devices.
        return if (canonical(a) >= canonical(b)) a else b
    }

    /** A site's settings as text (identical on the PC). */
    fun canonical(r: SiteRule) =
        "${r.domain.lowercase()}|${r.enabled}|${r.dailyLimitMinutes ?: ""}|${r.subdomains.joinToString(",")}"

    /** A fingerprint of the site list, to tell whether two devices agree. */
    fun digest(set: SyncSet): String {
        val lines = set.sites.map { canonical(it) + "|" + (it.updatedAt ?: 0) } +
            set.removed.map { (d, t) -> "-" + d.lowercase() + "|" + t }
        val hash = MessageDigest.getInstance("SHA-256").digest(lines.sorted().joinToString("\n").toByteArray())
        return hash.joinToString("") { "%02X".format(it) }.take(16)
    }

    /** "added x.com, removed y.com" for the notification. */
    fun describe(before: SyncSet, after: SyncSet): String {
        val parts = mutableListOf<String>()
        val old = before.sites.associateBy { it.domain.lowercase() }
        val new = after.sites.associateBy { it.domain.lowercase() }
        for ((d, s) in new) {
            val o = old[d]
            if (o == null) parts += "added $d" else if (canonical(o) != canonical(s)) parts += "changed $d"
        }
        for (d in old.keys) if (d !in new) parts += "removed $d"
        return if (parts.isEmpty()) "no visible changes" else parts.joinToString(", ")
    }
}
