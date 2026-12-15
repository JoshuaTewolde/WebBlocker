package app.webblocker.core

/** A UDP datagram read from the VPN interface (IPv4 or IPv6). */
class UdpPacket(
    val ipv6: Boolean,
    val src: ByteArray,
    val dst: ByteArray,
    val srcPort: Int,
    val dstPort: Int,
    val payload: ByteArray,
)

/** Reading and writing raw IP/UDP packets for the VPN interface. */
object Packets {
    private const val UDP = 17

    fun parse(b: ByteArray, len: Int): UdpPacket? {
        if (len < 1) return null
        return when ((b[0].toInt() ushr 4) and 0xF) {
            4 -> {
                val ihl = (b[0].toInt() and 0xF) * 4
                if (ihl < 20 || len < ihl + 8) return null
                if (b[9].toInt() and 0xFF != UDP) return null
                if (u16(b, 6) and 0x3FFF != 0) return null           // a fragment
                val end = minOf(u16(b, 2), len)
                udp(b, ihl, end, false, b.copyOfRange(12, 16), b.copyOfRange(16, 20))
            }
            6 -> {
                if (len < 48 || b[6].toInt() and 0xFF != UDP) return null   // no extension headers
                val end = minOf(40 + u16(b, 4), len)
                udp(b, 40, end, true, b.copyOfRange(8, 24), b.copyOfRange(24, 40))
            }
            else -> null
        }
    }

    private fun udp(b: ByteArray, off: Int, end: Int, v6: Boolean, src: ByteArray, dst: ByteArray): UdpPacket? {
        val udpLen = u16(b, off + 4)
        if (udpLen < 8 || off + udpLen > end) return null
        return UdpPacket(v6, src, dst, u16(b, off), u16(b, off + 2), b.copyOfRange(off + 8, off + udpLen))
    }

    /** A reply to [to] carrying [payload]: addresses and ports swapped. */
    fun reply(to: UdpPacket, payload: ByteArray) = build(to.ipv6, to.dst, to.src, to.dstPort, to.srcPort, payload)

    fun build(v6: Boolean, src: ByteArray, dst: ByteArray, srcPort: Int, dstPort: Int, payload: ByteArray): ByteArray {
        val udpLen = 8 + payload.size
        val hdr = if (v6) 40 else 20
        val p = ByteArray(hdr + udpLen)
        if (v6) {
            p[0] = 0x60
            put16(p, 4, udpLen)
            p[6] = UDP.toByte()
            p[7] = 64
            src.copyInto(p, 8)
            dst.copyInto(p, 24)
        } else {
            p[0] = 0x45
            put16(p, 2, hdr + udpLen)
            p[6] = 0x40                       // don't fragment
            p[8] = 64
            p[9] = UDP.toByte()
            src.copyInto(p, 12)
            dst.copyInto(p, 16)
            put16(p, 10, checksum(p, 0, 20, 0))
        }
        put16(p, hdr, srcPort)
        put16(p, hdr + 2, dstPort)
        put16(p, hdr + 4, udpLen)
        payload.copyInto(p, hdr + 8)

        val pseudo = sum16(src) + sum16(dst) + UDP + udpLen
        val c = checksum(p, hdr, udpLen, pseudo)
        put16(p, hdr + 6, if (c == 0) 0xFFFF else c)
        return p
    }

    /** The Internet checksum (ones' complement of the ones' complement sum). */
    fun checksum(b: ByteArray, off: Int, len: Int, initial: Long): Int {
        var s = initial
        var i = off
        while (i + 1 < off + len) { s += u16(b, i); i += 2 }
        if (i < off + len) s += (b[i].toLong() and 0xFF) shl 8
        while (s shr 16 != 0L) s = (s and 0xFFFF) + (s shr 16)
        return (s.inv() and 0xFFFF).toInt()
    }

    private fun sum16(b: ByteArray): Long {
        var s = 0L
        var i = 0
        while (i + 1 < b.size) { s += u16(b, i); i += 2 }
        return s
    }

    private fun u16(b: ByteArray, i: Int) = ((b[i].toInt() and 0xFF) shl 8) or (b[i + 1].toInt() and 0xFF)

    private fun put16(b: ByteArray, i: Int, v: Int) {
        b[i] = (v shr 8).toByte()
        b[i + 1] = v.toByte()
    }
}
