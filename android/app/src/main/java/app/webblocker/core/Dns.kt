package app.webblocker.core

/** Just enough of the DNS wire format to read a question and answer "no such site". */
object Dns {
    data class Query(val id: Int, val name: String, val type: Int, val questionEnd: Int)

    /** The single question of a standard query, or null for anything else. */
    fun parseQuery(m: ByteArray): Query? {
        if (m.size < 12) return null
        val flags = u16(m, 2)
        if (flags and 0x8000 != 0) return null            // a response, not a query
        if ((flags shr 11) and 0xF != 0) return null      // not a standard query
        if (u16(m, 4) != 1) return null                   // exactly one question

        var p = 12
        val name = StringBuilder()
        while (true) {
            if (p >= m.size) return null
            val len = m[p].toInt() and 0xFF
            p++
            if (len == 0) break
            if (len and 0xC0 != 0 || p + len > m.size) return null   // no compression in a question
            if (name.isNotEmpty()) name.append('.')
            for (i in 0 until len) name.append((m[p + i].toInt() and 0xFF).toChar().lowercaseChar())
            p += len
            if (name.length > 253) return null
        }
        if (p + 4 > m.size) return null
        return Query(u16(m, 0), name.toString(), u16(m, p), p + 4)
    }

    /** An NXDOMAIN ("no such site") reply to [query], echoing its id and question. */
    fun blockedReply(query: ByteArray, q: Query): ByteArray {
        val r = query.copyOf(q.questionEnd)
        val recursionDesired = query[2].toInt() and 0x01
        r[2] = (0x80 or recursionDesired).toByte()   // response, standard query
        r[3] = 0x83.toByte()                          // recursion available, NXDOMAIN
        for (i in 6..11) r[i] = 0                     // no answer, authority or extra records
        return r
    }

    /**
     * A copy of [response] with every record's time-to-live cut to at most [maxSeconds],
     * so phones and browsers don't keep using the answer after an unlock ends.
     * Returns [response] unchanged if it can't be read.
     */
    fun capTtl(response: ByteArray, maxSeconds: Int): ByteArray {
        val r = response.copyOf()
        if (r.size < 12) return response
        var p = 12
        repeat(u16(r, 4)) {                                   // questions
            p = skipName(r, p) ?: return response
            p += 4
        }
        val records = u16(r, 6) + u16(r, 8) + u16(r, 10)
        repeat(records) {
            p = skipName(r, p) ?: return response
            if (p + 10 > r.size) return response
            val type = u16(r, p)
            if (type != 41) {                                 // OPT uses the TTL field for flags
                val ttl = (u16(r, p + 4).toLong() shl 16) or u16(r, p + 6).toLong()
                if (ttl > maxSeconds) {
                    r[p + 4] = 0; r[p + 5] = 0
                    r[p + 6] = (maxSeconds shr 8).toByte(); r[p + 7] = maxSeconds.toByte()
                }
            }
            p += 10 + u16(r, p + 8)
            if (p > r.size) return response
        }
        return r
    }

    private fun skipName(m: ByteArray, start: Int): Int? {
        var p = start
        while (p < m.size) {
            val len = m[p].toInt() and 0xFF
            when {
                len == 0 -> return p + 1
                len and 0xC0 == 0xC0 -> return if (p + 2 <= m.size) p + 2 else null
                len and 0xC0 != 0 -> return null
                else -> p += 1 + len
            }
        }
        return null
    }

    internal fun u16(b: ByteArray, i: Int) = ((b[i].toInt() and 0xFF) shl 8) or (b[i + 1].toInt() and 0xFF)
}
