package app.webblocker.core

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class DomainsTest {
    @Test
    fun normalizesWhatPeopleType() {
        assertEquals("reddit.com", Domains.normalize("https://www.Reddit.com/r/all?x=1"))
        assertEquals("youtube.com", Domains.normalize("  youtube.com:443  "))
        assertEquals("example.com", Domains.normalize("*.example.com."))
        assertEquals("old.reddit.com", Domains.normalize("old.reddit.com"))
        assertEquals("xn--bcher-kva.example", Domains.normalize("bücher.example"))
    }

    @Test
    fun rejectsThingsThatArentSites() {
        assertNull(Domains.normalize(""))
        assertNull(Domains.normalize("localhost"))
        assertNull(Domains.normalize("192.168.1.1"))
        assertNull(Domains.normalize("[::1]"))
        assertNull(Domains.normalize("not a site"))
        assertNull(Domains.normalize("-bad-.com"))
    }

    @Test
    fun subdomainMatching() {
        assertTrue(Domains.isSameOrSubdomain("reddit.com", "reddit.com"))
        assertTrue(Domains.isSameOrSubdomain("i.redd.it.reddit.com", "reddit.com"))
        assertTrue(Domains.isSameOrSubdomain("WWW.Reddit.com", "reddit.com"))
        assertFalse(Domains.isSameOrSubdomain("notreddit.com", "reddit.com"))
        assertFalse(Domains.isSameOrSubdomain("reddit.com.evil.net", "reddit.com"))
    }
}
