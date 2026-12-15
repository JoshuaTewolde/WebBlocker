package app.webblocker

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.net.VpnService
import android.util.Log

/** Turns blocking back on after the phone restarts or the app is updated. */
class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        Blocker.init(context)
        if (!Blocker.state.blockingOn || VpnService.prepare(context) != null) return
        try {
            BlockerVpnService.start(context)
        } catch (e: Exception) {
            Log.w("WebBlocker", "Couldn't start blocking after boot", e)
        }
    }
}
