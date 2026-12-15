package app.webblocker

import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.URL
import javax.net.ssl.HttpsURLConnection

/**
 * Answers the lookups that aren't blocked, using Cloudflare's encrypted DNS (DNS over HTTPS),
 * like the PC setup. If both DoH addresses fail, it tries plain DNS so browsing still works.
 * The app is left out of its own VPN, so these connections go straight to the network.
 */
class Upstream {
    private val doh = listOf("https://1.1.1.1/dns-query", "https://1.0.0.1/dns-query")

    fun resolve(query: ByteArray): ByteArray? {
        for (url in doh) {
            try {
                return post(url, query)
            } catch (e: IOException) {
                // try the next one
            }
        }
        return plain(query)
    }

    private fun post(url: String, query: ByteArray): ByteArray {
        val c = URL(url).openConnection() as HttpsURLConnection
        try {
            c.connectTimeout = 3000
            c.readTimeout = 3000
            c.requestMethod = "POST"
            c.doOutput = true
            c.setRequestProperty("Content-Type", "application/dns-message")
            c.setRequestProperty("Accept", "application/dns-message")
            c.outputStream.use { it.write(query) }
            if (c.responseCode != 200) throw IOException("DoH ${c.responseCode}")
            return c.inputStream.use { it.readBytes() }
        } catch (e: IOException) {
            c.disconnect()
            throw e
        }
    }

    private fun plain(query: ByteArray): ByteArray? = try {
        DatagramSocket().use { s ->
            s.soTimeout = 3000
            s.send(DatagramPacket(query, query.size, InetAddress.getByName("1.1.1.1"), 53))
            val buf = ByteArray(4096)
            val p = DatagramPacket(buf, buf.size)
            s.receive(p)
            buf.copyOf(p.length)
        }
    } catch (e: IOException) {
        null
    }
}
