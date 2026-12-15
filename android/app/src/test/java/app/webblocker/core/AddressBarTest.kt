package app.webblocker.core

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class AddressBarTest {
    @Test
    fun readsFirefoxToolbarLabels() {
        // As Firefox 162 labels its toolbar, in normal and private tabs alike.
        assertEquals("example.com", AddressBar.fromLabel(" example.com. Search or enter address"))
        assertEquals("en.m.wikipedia.org", AddressBar.fromLabel("en.m.wikipedia.org. Suchbegriff oder Adresse"))
        assertEquals("youtube.com", UsageTracker.hostFromAddressBar(AddressBar.fromLabel("www.youtube.com. Search or enter address")!!))
    }

    @Test
    fun noAddressInEmptyToolbar() {
        assertNull(AddressBar.fromLabel("Search"))
        assertNull(AddressBar.fromLabel(""))
        assertNull(AddressBar.fromLabel("Search or enter address"))
    }
}
