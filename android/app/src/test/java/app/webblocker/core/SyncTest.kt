package app.webblocker.core

import app.webblocker.SyncJson
import app.webblocker.SyncMessage
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** The same values as the PC's SyncTests.cs: the two must derive, open and merge alike. */
class SyncCryptoTest {
    companion object {
        const val CODE = "ABCD-EFGH-JKLM-NPQR"
        const val KEY_HEX = "925f908206e788f7465ba0b1101ce96c0fd3637523d6db287242d55ec5583811"
        const val TOPIC = "wbbf08f3d327c54ab2879a3ced23a6dffd"
        // Sealed by the PC.
        const val SEALED = "AQIDBAUGBwgJCgsMSpSp+BLD0fONJAO0nl/3HGlDm145TvEIbc4Tjp1kyCVOFqVrF1yCNKZqDK7y7y5gOv0sJ4gKeSE9FdQ="
    }

    @Test fun codesAreNormalizedAndChecked() {
        assertEquals("ABCDEFGHJKLMNPQR", SyncCode.normalize(" abcd efgh-jklm-npqr "))
        assertNull(SyncCode.normalize("ABCD-EFGH-JKLM-NPQ"))
        assertNull(SyncCode.normalize("ABCD-EFGH-JKLM-NPQ0"))
        assertEquals(CODE, SyncCode.format("abcdefghjklmnpqr"))
        assertTrue(Regex("[A-Z2-9]{4}(-[A-Z2-9]{4}){3}").matches(SyncCode.new()))
    }

    @Test fun keyAndTopicMatchThePc() {
        val key = SyncKey.fromCode("abcd efgh jklm npqr")
        assertEquals(KEY_HEX, key.key.joinToString("") { "%02x".format(it) })
        assertEquals(TOPIC, key.topic)
    }

    @Test fun opensWhatThePcSealed() {
        assertEquals("""{"hello":"phone","n":1}""", SyncKey.fromCode(CODE).open(SEALED))
    }

    @Test fun sealAndOpen() {
        val key = SyncKey.fromCode(CODE)
        val text = "reddit.com youtube.com ".repeat(200)
        val a = key.seal(text)
        assertNotEquals(a, key.seal(text))
        assertEquals(text, key.open(a))
        assertTrue(a.length < text.length / 5)
        assertNull(SyncKey.fromCode("ZZZZ-ZZZZ-ZZZZ-ZZZZ").open(a))
        assertNull(key.open("not base64!"))
        val bytes = java.util.Base64.getDecoder().decode(a); bytes[20] = (bytes[20].toInt() xor 1).toByte()
        assertNull(key.open(java.util.Base64.getEncoder().encodeToString(bytes)))
    }
}

class SyncMergeTest {
    private val t0 = 1_765_724_400_000L
    private val now = t0 + 86_400_000L

    private fun site(d: String, at: Long?, limit: Int? = null) = SiteRule(d, dailyLimitMinutes = limit, updatedAt = at)

    @Test fun digestMatchesThePc() {
        val set = SyncSet(listOf(site("reddit.com", 1765724400123), site("youtube.com", null, 30)), mapOf("x.com" to 1765720000000))
        assertEquals("1D9DDBCB68DAF38B", SyncMerge.digest(set))
    }

    @Test fun readsThePcsMessages() {
        // As the PC's System.Text.Json writes it (trailing zeros of the fraction dropped).
        val json = """{"v":1,"device":"0a1b2c3d4e5f","name":"PC (DESK)","sentUtc":"2025-12-14T15:00:00.1Z","sites":[{"domain":"reddit.com","subdomains":["www","m"],"enabled":true,"updatedUtc":"2025-12-14T15:00:00.123Z"},{"domain":"youtube.com","subdomains":["www","m"],"enabled":true,"dailyLimitMinutes":30}],"removed":[{"domain":"x.com","removedUtc":"2025-12-14T13:46:40Z"}]}"""
        val m = SyncJson.messageFrom(json)!!
        assertEquals("PC (DESK)", m.name)
        assertEquals(1765724400100, m.sentAt)
        assertEquals("1D9DDBCB68DAF38B", SyncMerge.digest(SyncSet(m.sites, m.removed)))
        // And what the phone writes reads back the same.
        val again = SyncJson.messageFrom(SyncJson.messageTo(SyncMessage("me", "Phone", m.sentAt, m.sites, m.removed)))!!
        assertEquals(SyncMerge.digest(SyncSet(m.sites, m.removed)), SyncMerge.digest(SyncSet(again.sites, again.removed)))
    }

    @Test fun newerChangeWins() {
        val local = SyncSet(listOf(site("youtube.com", t0, 30)), emptyMap())
        assertEquals(10, SyncMerge.merge(local, SyncSet(listOf(site("youtube.com", t0 + 1, 10)), emptyMap()), now).sites.single().dailyLimitMinutes)
        assertEquals(30, SyncMerge.merge(local, SyncSet(listOf(site("youtube.com", t0 - 1, 60)), emptyMap()), now).sites.single().dailyLimitMinutes)
    }

    @Test fun removalsWinOnlyWhenNewer() {
        val local = SyncSet(listOf(site("reddit.com", t0)), emptyMap())
        val gone = SyncMerge.merge(local, SyncSet(emptyList(), mapOf("reddit.com" to t0 + 5)), now)
        assertTrue(gone.sites.isEmpty()); assertEquals(setOf("reddit.com"), gone.removed.keys)
        val kept = SyncMerge.merge(local, SyncSet(emptyList(), mapOf("reddit.com" to t0 - 5)), now)
        assertEquals(1, kept.sites.size); assertTrue(kept.removed.isEmpty())
    }

    @Test fun mergingConverges() {
        val pc = SyncSet(listOf(site("a.com", t0), site("b.com", t0 + 3_600_000, 20)), mapOf("c.com" to t0))
        val phone = SyncSet(listOf(site("c.com", t0 - 3_600_000), site("d.com", t0 + 7_200_000)), emptyMap())
        val onPc = SyncMerge.merge(pc, phone, now)
        val onPhone = SyncMerge.merge(phone, onPc, now)
        assertEquals(SyncMerge.digest(onPc), SyncMerge.digest(onPhone))
        assertEquals(listOf("a.com", "b.com", "d.com"), onPc.sites.map { it.domain })
        val x = site("y.com", t0, 30); val y = site("y.com", t0, 60)
        assertEquals(SyncMerge.digest(SyncMerge.merge(SyncSet(listOf(x), emptyMap()), SyncSet(listOf(y), emptyMap()), now)),
            SyncMerge.digest(SyncMerge.merge(SyncSet(listOf(y), emptyMap()), SyncSet(listOf(x), emptyMap()), now)))
    }

    @Test fun ruleBookTimesChangesAndMerges() {
        var clock = t0
        val book = RuleBook(BlockerState(blockingOn = true, unlock = UnlockSettings(delayMinutes = 0)), clock = { clock })
        book.request(Change.Add("reddit.com"))
        assertEquals(t0, book.find("reddit.com")!!.updatedAt)

        clock += 1000
        val c = (book.request(Change.Remove("reddit.com")) as Outcome.NeedsTyping).challenge
        book.confirm(c.id, c.text)
        assertEquals(mapOf("reddit.com" to t0 + 1000), book.state.removed)

        // The PC adds youtube with a limit; the phone's time on it so far was used up.
        book.request(Change.Add("youtube.com", 10))
        book.markLimitReached("youtube.com")
        clock += 1000
        val summary = book.mergeRemote(listOf(SiteRule("youtube.com", dailyLimitMinutes = 60, updatedAt = clock)), emptyMap())
        assertEquals("changed youtube.com", summary)
        assertEquals(60, book.find("youtube.com")!!.dailyLimitMinutes)
        assertTrue(!book.isLimitReached("youtube.com"))
        assertNull(book.mergeRemote(listOf(SiteRule("youtube.com", dailyLimitMinutes = 60, updatedAt = clock)), emptyMap()))
    }
}
