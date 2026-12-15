package app.webblocker

import android.content.Context
import android.os.Build
import app.webblocker.core.SyncCode
import app.webblocker.core.SyncKey
import app.webblocker.core.SyncMerge
import org.json.JSONObject
import java.io.File
import java.net.HttpURLConnection
import java.net.URL
import java.security.SecureRandom
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit

/**
 * Syncs the site list with the PC through ntfy.sh, encrypted with a key made from the
 * pairing code (see SyncCrypto.kt). Checks every 5 minutes while the app is running (it runs
 * whenever blocking or time limits are on), when the app opens, and soon after any change.
 * The WebBlocker app is outside its own VPN, so it reaches ntfy.sh directly.
 */
object SyncClient {
    const val SERVER = "https://ntfy.sh"
    private const val HEARTBEAT_MS = 4 * 60 * 60_000L   // ntfy keeps posts for 12 hours
    private const val EVERY_MINUTES = 5L

    /** What the screen shows. */
    data class Status(
        val code: String?,
        val lastCheckAt: Long,
        val lastReceivedAt: Long,
        val lastSentAt: Long,
        val lastChange: String?,
        val lastError: String?,
        val peers: List<String>,
        val busy: Boolean,
    )

    private lateinit var file: File
    private val executor = Executors.newSingleThreadScheduledExecutor { r -> Thread(r, "sync").apply { isDaemon = true } }
    private var started = false
    private var soon: ScheduledFuture<*>? = null
    @Volatile private var busy = false

    // sync.json
    private var code: String? = null
    private var deviceId = ""
    private var lastDigestSent: String? = null
    private var lastSentAt = 0L
    private var lastMessageTime = 0L   // ntfy's unix time of the newest message read
    private var lastCheckAt = 0L
    private var lastReceivedAt = 0L
    private var lastChange: String? = null
    private var lastError: String? = null
    private val peers = mutableMapOf<String, Pair<String, Long>>()   // device -> (name, last heard)

    private var key: SyncKey? = null

    @Synchronized
    fun start(context: Context) {
        if (started) return
        started = true
        file = File(context.applicationContext.filesDir, "sync.json")
        load()
        executor.scheduleWithFixedDelay({ runOnce() }, 15, EVERY_MINUTES * 60, TimeUnit.SECONDS)
    }

    @Synchronized
    fun status() = Status(code, lastCheckAt, lastReceivedAt, lastSentAt, lastChange, lastError,
        peers.values.sortedByDescending { it.second }.map { it.first }, busy)

    /** Sync in a few seconds (after a change, or when the app opens). */
    @Synchronized
    fun poke(delaySeconds: Long = 3) {
        if (!started || code == null) return
        soon?.cancel(false)
        soon = executor.schedule({ runOnce() }, delaySeconds, TimeUnit.SECONDS)
    }

    /** Pairs with a code made on the PC. Returns an error message, or null. */
    @Synchronized
    fun join(input: String): String? {
        val normalized = SyncCode.normalize(input)
            ?: return "That isn't a pairing code. It's 16 letters and digits, like ABCD-EFGH-JKLM-NPQR."
        reset(SyncCode.format(normalized))
        poke(0)
        return null
    }

    @Synchronized
    fun unpair() = reset(null)

    private fun reset(newCode: String?) {
        code = newCode; key = null
        lastDigestSent = null; lastSentAt = 0; lastMessageTime = 0; lastCheckAt = 0; lastReceivedAt = 0
        lastChange = null; lastError = null; peers.clear()
        save()
    }

    // ---- One round -------------------------------------------------------------------------

    private fun runOnce() {
        val code = synchronized(this) { code } ?: return
        busy = true
        try {
            val key = synchronized(this) { key?.takeIf { this.code == code } }
                ?: SyncKey.fromCode(code).also { k -> synchronized(this) { if (this.code == code) key = k } }
            round(code, key)
        } catch (e: Exception) {
            synchronized(this) {
                if (this.code == code) { lastError = "${e.javaClass.simpleName}: ${e.message}"; lastCheckAt = System.currentTimeMillis(); save() }
            }
        } finally {
            busy = false
        }
    }

    private fun round(code: String, key: SyncKey) {
        val now = System.currentTimeMillis()
        var since = synchronized(this) { lastMessageTime }
        var peerNeedsUs = false
        var changed: String? = null
        val heard = mutableMapOf<String, Pair<String, Long>>()

        val body = get("$SERVER/${key.topic}/json?poll=1&since=${if (since > 0) since.toString() else "12h"}")
        for (line in body.lineSequence().filter { it.isNotBlank() }) {
            val e = JSONObject(line)
            if (e.optString("event") != "message") continue
            since = maxOf(since, e.optLong("time"))
            var text: String? = e.optString("message").takeIf { it.isNotEmpty() }
            e.optJSONObject("attachment")?.optString("url")?.takeIf { it.isNotEmpty() }?.let { text = get(it) }
            val json = text?.let { key.open(it) } ?: continue
            val msg = SyncJson.messageFrom(json) ?: continue
            if (msg.device == deviceId) continue

            heard[msg.device] = msg.name to now
            Blocker.mergeRemote(msg.sites, msg.removed)?.let { changed = "From ${msg.name}: $it" }
            val sentBefore = synchronized(this) { lastSentAt }
            if (SyncMerge.digest(Blocker.syncSet()) != SyncMerge.digest(app.webblocker.core.SyncSet(msg.sites, msg.removed)) &&
                (sentBefore == 0L || msg.sentAt > sentBefore)
            ) peerNeedsUs = true
        }

        val set = Blocker.syncSet()
        val digest = SyncMerge.digest(set)
        val (lastDigest, lastSent) = synchronized(this) { lastDigestSent to lastSentAt }
        var sent = false
        if (peerNeedsUs || digest != lastDigest || lastSent == 0L || now - lastSent > HEARTBEAT_MS) {
            val msg = SyncMessage(deviceId, deviceName(), now, set.sites, set.removed)
            post("$SERVER/${key.topic}", key.seal(SyncJson.messageTo(msg)))
            sent = true
        }

        synchronized(this) {
            if (this.code != code) return   // unpaired or re-paired meanwhile
            lastMessageTime = since
            lastCheckAt = now
            peers += heard
            if (heard.isNotEmpty()) lastReceivedAt = now
            changed?.let { lastChange = it }
            if (sent) { lastSentAt = now; lastDigestSent = digest }
            lastError = null
            save()
        }
    }

    private fun deviceName() = "Phone (${Build.MODEL})"

    private fun get(url: String): String {
        val c = URL(url).openConnection() as HttpURLConnection
        try {
            c.connectTimeout = 15_000; c.readTimeout = 20_000
            c.setRequestProperty("User-Agent", "WebBlocker/1.0")
            if (c.responseCode !in 200..299) throw java.io.IOException("ntfy.sh answered ${c.responseCode}")
            return c.inputStream.bufferedReader().use { it.readText() }
        } finally {
            c.disconnect()
        }
    }

    private fun post(url: String, body: String) {
        val c = URL(url).openConnection() as HttpURLConnection
        try {
            c.connectTimeout = 15_000; c.readTimeout = 20_000
            c.requestMethod = "POST"; c.doOutput = true
            c.setRequestProperty("User-Agent", "WebBlocker/1.0")
            c.setRequestProperty("Content-Type", "text/plain")
            c.outputStream.use { it.write(body.toByteArray()) }
            if (c.responseCode !in 200..299) throw java.io.IOException("ntfy.sh answered ${c.responseCode}")
        } finally {
            c.disconnect()
        }
    }

    // ---- sync.json -------------------------------------------------------------------------

    private fun load() {
        val j = if (file.exists()) try { JSONObject(file.readText()) } catch (e: Exception) { null } else null
        deviceId = j?.optString("deviceId")?.takeIf { it.isNotEmpty() }
            ?: buildString { val r = SecureRandom(); repeat(12) { append("0123456789abcdef"[r.nextInt(16)]) } }
        if (j == null) { save(); return }
        code = j.optString("code").takeIf { it.isNotEmpty() }
        lastDigestSent = j.optString("lastDigestSent").takeIf { it.isNotEmpty() }
        lastSentAt = j.optLong("lastSentAt"); lastMessageTime = j.optLong("lastMessageTime")
        lastCheckAt = j.optLong("lastCheckAt"); lastReceivedAt = j.optLong("lastReceivedAt")
        lastChange = j.optString("lastChange").takeIf { it.isNotEmpty() }
        lastError = j.optString("lastError").takeIf { it.isNotEmpty() }
        j.optJSONObject("peers")?.let { p -> p.keys().forEach { k -> val o = p.getJSONObject(k); peers[k] = o.getString("name") to o.getLong("at") } }
    }

    private fun save() {
        val j = JSONObject()
            .put("deviceId", deviceId).put("code", code ?: "").put("lastDigestSent", lastDigestSent ?: "")
            .put("lastSentAt", lastSentAt).put("lastMessageTime", lastMessageTime)
            .put("lastCheckAt", lastCheckAt).put("lastReceivedAt", lastReceivedAt)
            .put("lastChange", lastChange ?: "").put("lastError", lastError ?: "")
            .put("peers", JSONObject().apply { peers.forEach { (k, v) -> put(k, JSONObject().put("name", v.first).put("at", v.second)) } })
        val tmp = File(file.path + ".tmp")
        tmp.writeText(j.toString(2))
        if (!tmp.renameTo(file)) { file.delete(); tmp.renameTo(file) }
    }
}
