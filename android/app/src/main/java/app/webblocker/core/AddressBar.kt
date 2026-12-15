package app.webblocker.core

/** Reading address bars that don't hold the address as plain text. */
object AddressBar {
    /** Test tags (shown as view ids) of Firefox's Compose toolbar, 2025 and later. */
    const val FIREFOX_URL_BOX = "ADDRESSBAR_URL_BOX"
    const val FIREFOX_SEARCH_BOX = "ADDRESSBAR_SEARCH_BOX"

    /**
     * The address in Firefox's toolbar label, which reads like
     * " example.com. Search or enter address" (the second sentence is translated, the
     * address comes first). A new tab's label is just "Search": no address, so null.
     */
    fun fromLabel(label: String): String? {
        val first = label.trim().substringBefore(' ').trimEnd('.')
        return first.takeIf { UsageTracker.hostFromAddressBar(it) != null }
    }
}
