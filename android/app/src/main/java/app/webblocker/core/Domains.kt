package app.webblocker.core

import java.net.IDN

/** Turning what people type ("https://www.Reddit.com/r/all") into a domain ("reddit.com"). Same rules as the PC app. */
object Domains {
    fun normalize(input: String): String? {
        var s = input.trim().lowercase()
        if (s.isEmpty()) return null
        val scheme = s.indexOf("://")
        if (scheme >= 0) s = s.substring(scheme + 3)
        s = s.substringBefore('/').substringBefore('?').substringBefore('#').substringAfterLast('@')
        if (s.startsWith("[")) return null          // IPv6 literal
        s = s.substringBefore(':').trimEnd('.')
        if (s.startsWith("*.")) s = s.substring(2)
        if (s.startsWith("www.")) s = s.substring(4)
        val ascii = try {
            IDN.toASCII(s, IDN.ALLOW_UNASSIGNED).lowercase()
        } catch (e: IllegalArgumentException) {
            return null
        }
        val labels = ascii.split('.')
        if (labels.size < 2 || labels.any { !isValidLabel(it) }) return null
        if (labels.last().all { it.isDigit() }) return null   // an IP address
        return ascii
    }

    private fun isValidLabel(label: String) =
        label.length in 1..63 && label.first() != '-' && label.last() != '-' &&
            label.all { it in 'a'..'z' || it in '0'..'9' || it == '-' || it == '_' }

    fun isSameOrSubdomain(host: String, domain: String) =
        host.equals(domain, ignoreCase = true) || host.endsWith(".$domain", ignoreCase = true)
}
