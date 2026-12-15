package app.webblocker.core

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Test
import java.io.ByteArrayOutputStream

class DnsAndPacketsTest {
    /** A real-looking query: id 0xBEEF, recursion desired, one question, plus an EDNS record. */
    private fun query(name: String, type: Int = 1, edns: Boolean = true): ByteArray {
        val b = ByteArrayOutputStream()
        b.write(byteArrayOf(0xBE.toByte(), 0xEF.toByte(), 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, if (edns) 1 else 0))
        for (label in name.split('.')) { b.write(label.length); b.write(label.toByteArray()) }
        b.write(0)
        b.write(byteArrayOf(0, type.toByte(), 0, 1))
        if (edns) b.write(byteArrayOf(0, 0, 41, 0x10, 0, 0, 0, 0, 0, 0, 0))
        return b.toByteArray()
    }

    @Test
    fun parsesTheQuestion() {
        val q = Dns.parseQuery(query("WWW.Example.com", type = 28))!!
        assertEquals(0xBEEF, q.id)
        assertEquals("www.example.com", q.name)
        assertEquals(28, q.type)
        assertEquals(12 + 17 + 4, q.questionEnd)
    }

    @Test
    fun ignoresResponsesAndJunk() {
        val response = query("example.com").also { it[2] = (it[2].toInt() or 0x80).toByte() }
        assertNull(Dns.parseQuery(response))
        assertNull(Dns.parseQuery(ByteArray(5)))
        assertNull(Dns.parseQuery(query("example.com").copyOf(20)))   // cut off mid-name
    }

    @Test
    fun blockedReplyIsNxdomainForTheSameQuestion() {
        val bytes = query("reddit.com")
        val q = Dns.parseQuery(bytes)!!
        val r = Dns.blockedReply(bytes, q)

        assertEquals(q.questionEnd, r.size)                      // EDNS record dropped
        assertEquals(0xBE.toByte(), r[0]); assertEquals(0xEF.toByte(), r[1])
        assertEquals(0x81.toByte(), r[2])                        // response + recursion desired
        assertEquals(3, r[3].toInt() and 0x0F)                   // NXDOMAIN
        assertEquals(1, Dns.u16(r, 4))                           // the question is echoed
        assertEquals(0, Dns.u16(r, 6) + Dns.u16(r, 8) + Dns.u16(r, 10))
        assertArrayEquals(bytes.copyOfRange(12, q.questionEnd), r.copyOfRange(12, q.questionEnd))
    }

    @Test
    fun capTtlShortensAnswersButNotOpt() {
        // Response to "example.com A": question, a CNAME (compressed name) with TTL 3600,
        // an A record with TTL 5, and an OPT record whose "TTL" field holds flags.
        val q = query("example.com", edns = false)
        val b = ByteArrayOutputStream()
        b.write(q.copyOf(12).also { it[2] = 0x81.toByte(); it[3] = 0x80.toByte(); it[7] = 2; it[11] = 1 })
        b.write(q, 12, q.size - 12)
        b.write(byteArrayOf(0xC0.toByte(), 12, 0, 5, 0, 1, 0, 0, 0x0E, 0x10, 0, 2, 0xC0.toByte(), 12))   // CNAME 3600s
        b.write(byteArrayOf(0xC0.toByte(), 12, 0, 1, 0, 1, 0, 0, 0, 5, 0, 4, 1, 2, 3, 4))                // A 5s
        b.write(byteArrayOf(0, 0, 41, 0x10, 0, 0, 0, 0x7F, 0x7F, 0, 0))                                   // OPT
        val r = b.toByteArray()

        val capped = Dns.capTtl(r, 10)
        val cnameTtl = 29 + 6
        assertEquals(10, (Dns.u16(capped, cnameTtl) shl 16) or Dns.u16(capped, cnameTtl + 2))
        val aTtl = 29 + 14 + 6
        assertEquals(5, Dns.u16(capped, aTtl + 2))
        assertEquals(0x7F7F, Dns.u16(capped, r.size - 11 + 7))
        assertEquals(3600, Dns.u16(r, cnameTtl + 2))                            // original untouched
        assertArrayEquals(byteArrayOf(1, 2), Dns.capTtl(byteArrayOf(1, 2), 10))  // junk passes through
    }

    private val v4a = byteArrayOf(10, 111, 222.toByte(), 2)
    private val v4b = byteArrayOf(10, 111, 222.toByte(), 1)
    private val v6a = ByteArray(16) { if (it == 15) 2 else if (it == 0) 0xFD.toByte() else 0 }
    private val v6b = ByteArray(16) { if (it == 15) 1 else if (it == 0) 0xFD.toByte() else 0 }

    @Test
    fun ipv4RoundTripWithValidChecksums() {
        val payload = query("example.com")
        val p = Packets.build(false, v4a, v4b, 40000, 53, payload)

        assertEquals(0, Packets.checksum(p, 0, 20, 0))           // IP header checksum checks out
        assertEquals(0, udpChecksum(p, 20, v4a, v4b))

        val parsed = Packets.parse(p, p.size)!!
        assertEquals(40000, parsed.srcPort)
        assertEquals(53, parsed.dstPort)
        assertArrayEquals(payload, parsed.payload)

        val reply = Packets.reply(parsed, byteArrayOf(1, 2, 3))
        val back = Packets.parse(reply, reply.size)!!
        assertArrayEquals(v4b, back.src)
        assertArrayEquals(v4a, back.dst)
        assertEquals(53, back.srcPort)
        assertEquals(40000, back.dstPort)
    }

    @Test
    fun ipv6RoundTripWithValidChecksum() {
        val payload = query("example.com", type = 28)
        val p = Packets.build(true, v6a, v6b, 5353, 53, payload)
        assertEquals(0, udpChecksum(p, 40, v6a, v6b))
        val parsed = Packets.parse(p, p.size)!!
        assertEquals(true, parsed.ipv6)
        assertArrayEquals(payload, parsed.payload)
    }

    @Test
    fun parseIgnoresFragmentsAndOtherProtocols() {
        val p = Packets.build(false, v4a, v4b, 1, 53, ByteArray(4))
        val tcp = p.copyOf().also { it[9] = 6 }
        assertNull(Packets.parse(tcp, tcp.size))
        val fragment = p.copyOf().also { it[6] = 0x20 }          // more-fragments flag
        assertNull(Packets.parse(fragment, fragment.size))
        assertNotNull(Packets.parse(p, p.size))
    }

    private fun udpChecksum(p: ByteArray, off: Int, src: ByteArray, dst: ByteArray): Int {
        var pseudo = 0L
        for (a in listOf(src, dst)) for (i in a.indices step 2) pseudo += ((a[i].toInt() and 0xFF) shl 8) or (a[i + 1].toInt() and 0xFF)
        pseudo += 17 + (p.size - off)
        return Packets.checksum(p, off, p.size - off, pseudo)
    }
}
