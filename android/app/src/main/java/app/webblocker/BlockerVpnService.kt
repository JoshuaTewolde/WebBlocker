package app.webblocker

import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.VpnService
import android.os.Build
import android.os.ParcelFileDescriptor
import android.system.ErrnoException
import android.system.Os
import android.system.OsConstants
import android.system.StructPollfd
import android.util.Log
import app.webblocker.core.Dns
import app.webblocker.core.Packets
import app.webblocker.core.UdpPacket
import java.io.FileInputStream
import java.io.FileOutputStream
import java.io.IOException
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import kotlin.concurrent.thread

/**
 * A "VPN" that only carries DNS lookups: Android sends every app's lookups to a made-up
 * DNS server address inside it. Blocked names get "no such site"; the rest are forwarded
 * over encrypted DNS. No other traffic goes through it.
 */
class BlockerVpnService : VpnService() {
    companion object {
        private const val TAG = "WebBlocker"
        const val ACTION_START = "app.webblocker.START"
        const val ACTION_STOP = "app.webblocker.STOP"
        private const val ADDR4 = "10.111.222.2"
        private const val DNS4 = "10.111.222.1"
        private const val ADDR6 = "fd00:7762:6c6b::2"
        private const val DNS6 = "fd00:7762:6c6b::1"

        @Volatile
        var isRunning = false
            private set

        fun start(context: Context) {
            context.startService(Intent(context, BlockerVpnService::class.java).setAction(ACTION_START))
        }

        fun stop(context: Context) {
            context.startService(Intent(context, BlockerVpnService::class.java).setAction(ACTION_STOP))
        }
    }

    private var tun: ParcelFileDescriptor? = null
    private var out: FileOutputStream? = null
    @Volatile private var reading = false
    private val workers = Executors.newFixedThreadPool(8)
    private val timer = Executors.newSingleThreadScheduledExecutor()
    private val upstream = Upstream()

    override fun onCreate() {
        super.onCreate()
        Blocker.init(this)
        timer.scheduleWithFixedDelay({ onTick() }, 5, 5, TimeUnit.SECONDS)
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == ACTION_STOP) {
            stopVpn()
            stopSelf()
            return START_NOT_STICKY
        }
        // Started by the app, by boot, or by Android's "Always-on VPN": blocking is on.
        Blocker.turnOn()
        startVpn()
        return START_STICKY
    }

    override fun onRevoke() {
        // Turned off in Android's settings, or another VPN took over.
        stopVpn()
        stopSelf()
    }

    override fun onDestroy() {
        stopVpn()
        timer.shutdownNow()
        workers.shutdownNow()
        super.onDestroy()
    }

    @Synchronized
    private fun startVpn() {
        if (tun != null) return
        val builder = Builder()
            .setSession("WebBlocker")
            .addAddress(ADDR4, 32).addRoute(DNS4, 32).addDnsServer(DNS4)
            .addAddress(ADDR6, 128).addRoute(DNS6, 128).addDnsServer(DNS6)
            .setMtu(16384)
            .setBlocking(false)
            .setConfigureIntent(
                PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE)
            )
        // Our own lookups go straight out. Android Auto and Google Play Services (which
        // runs wireless Android Auto's connection) are left out too: Android Auto won't
        // connect to the car while their traffic is inside a VPN, and neither is a browser.
        val excluded = listOf(packageName, "com.google.android.projection.gearhead", "com.google.android.gms")
        for (pkg in excluded) {
            try {
                builder.addDisallowedApplication(pkg)
            } catch (e: PackageManager.NameNotFoundException) {
                if (pkg == packageName) Log.w(TAG, "Couldn't leave the app out of its own VPN", e)
            }
        }
        if (Build.VERSION.SDK_INT >= 29) builder.setMetered(false)

        val fd = try {
            builder.establish()
        } catch (e: Exception) {
            Log.e(TAG, "Couldn't start the VPN", e)
            null
        } ?: return   // Android hasn't given permission yet; the screen asks for it

        tun = fd
        out = FileOutputStream(fd.fileDescriptor)
        reading = true
        isRunning = true
        thread(name = "dns-reader") { readLoop(fd) }
        Log.i(TAG, "Blocking started")
    }

    @Synchronized
    private fun stopVpn() {
        reading = false
        isRunning = false
        try { tun?.close() } catch (e: IOException) { }
        tun = null
        out = null
    }

    private fun readLoop(fd: ParcelFileDescriptor) {
        val input = FileInputStream(fd.fileDescriptor)
        val buf = ByteArray(32767)
        val poll = StructPollfd().apply {
            this.fd = fd.fileDescriptor
            events = OsConstants.POLLIN.toShort()
        }
        while (reading) {
            try {
                if (Os.poll(arrayOf(poll), 1000) == 0) continue
                val n = input.read(buf)
                if (n > 0) handle(buf, n)
            } catch (e: ErrnoException) {
                if (e.errno != OsConstants.EINTR) break
            } catch (e: IOException) {
                break
            }
        }
    }

    private fun handle(buf: ByteArray, n: Int) {
        val packet = Packets.parse(buf, n) ?: return
        if (packet.dstPort != 53) return
        val q = Dns.parseQuery(packet.payload) ?: return
        if (Blocker.isBlocked(q.name)) {
            Blocker.noteBlocked(q.name)
            send(packet, Dns.blockedReply(packet.payload, q))
        } else {
            // An unlocked site's answers are only good for a few seconds, so the block
            // comes back quickly when the unlock ends instead of after the DNS cache expires.
            val shortLived = Blocker.hasRule(q.name)
            workers.execute {
                upstream.resolve(packet.payload)?.let { send(packet, if (shortLived) Dns.capTtl(it, 10) else it) }
            }
        }
    }

    private fun send(to: UdpPacket, payload: ByteArray) {
        val reply = Packets.reply(to, payload)
        synchronized(this) {
            try { out?.write(reply) } catch (e: IOException) { }
        }
    }

    private fun onTick() {
        try {
            val messages = Blocker.tick()
            messages.forEach { Log.i(TAG, it) }
            if (!Blocker.state.blockingOn) {
                stopVpn()
                stopSelf()
            }
        } catch (e: Exception) {
            Log.e(TAG, "Tick failed", e)
        }
    }
}
