package app.webblocker

import android.accessibilityservice.AccessibilityService
import android.os.Handler
import android.os.Looper
import android.os.PowerManager
import android.util.Log
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo
import app.webblocker.core.AddressBar
import app.webblocker.core.Snapshot
import app.webblocker.core.TrackerAction
import app.webblocker.core.UsageTracker

/**
 * Reads the address bar of the browser in front once a second (through Android's
 * accessibility feature, like the PC app reads it through UI Automation), counts time
 * per site, and leaves pages that are blocked or out of time.
 */
class WatcherService : AccessibilityService() {
    companion object {
        private const val TAG = "WebBlocker"

        @Volatile
        var isRunning = false
            private set

        /** Browser package -> name shown in history. */
        val BROWSERS = mapOf(
            "com.android.chrome" to "Chrome",
            "com.chrome.beta" to "Chrome",
            "com.chrome.dev" to "Chrome",
            "com.chrome.canary" to "Chrome",
            "org.mozilla.firefox" to "Firefox",
            "org.mozilla.firefox_beta" to "Firefox",
            "org.mozilla.fenix" to "Firefox",
            "org.mozilla.focus" to "Firefox Focus",
            "com.opera.browser" to "Opera",
            "com.opera.gx" to "Opera GX",
            "com.microsoft.emmx" to "Edge",
            "com.brave.browser" to "Brave",
            "com.sec.android.app.sbrowser" to "Samsung Internet",
        )

        /** Address-bar view ids, after "<package>:id/". */
        private val URL_IDS = listOf(
            "url_bar",                            // Chrome, Brave, Edge
            "mozac_browser_toolbar_url_view",     // Firefox
            "url_field",                          // Opera
            "location_bar_edit_text",             // Samsung Internet
            "addressbarEdit",
        )
    }

    private var sawTaggedBar = false
    private var lastSeen: String? = null
    private val handler = Handler(Looper.getMainLooper())
    private val loop = object : Runnable {
        override fun run() {
            try {
                tick()
            } catch (e: Exception) {
                Log.e(TAG, "Watcher tick failed", e)
            }
            handler.postDelayed(this, 1000)
        }
    }

    override fun onServiceConnected() {
        Blocker.init(this)
        isRunning = true
        handler.post(loop)
        Log.i(TAG, "Watcher started")
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) {}

    override fun onInterrupt() {}

    override fun onDestroy() {
        handler.removeCallbacks(loop)
        Blocker.tracker.flush()
        isRunning = false
        super.onDestroy()
    }

    private fun tick() {
        val screenOn = getSystemService(PowerManager::class.java).isInteractive
        val snap = if (screenOn) readBrowser() else null
        val seen = snap?.let { "${it.browser} ${UsageTracker.hostFromAddressBar(it.addressBar)}${if (it.editing) " (typing)" else ""}" }
        if (seen != lastSeen) {
            Log.d(TAG, "In front: ${seen ?: "no browser page"}")
            lastSeen = seen
        }
        for (a in Blocker.tracker.tick(System.currentTimeMillis(), snap, screenOn, Blocker.rules)) {
            when (a) {
                is TrackerAction.GoHome -> {
                    Log.i(TAG, "Leaving ${a.host}")
                    performGlobalAction(GLOBAL_ACTION_HOME)
                }
                is TrackerAction.Notify -> Notifier.show(this, a.title, a.text)
                is TrackerAction.LimitReached -> {
                    Log.i(TAG, "Limit reached: ${a.domain}")
                    Blocker.markLimitReached(a.domain)
                }
            }
        }
    }

    private fun readBrowser(): Snapshot? {
        val root = rootInActiveWindow ?: return null
        val pkg = root.packageName?.toString() ?: return null
        val name = BROWSERS[pkg] ?: return null

        for (id in URL_IDS) {
            val node = root.findAccessibilityNodeInfosByViewId("$pkg:id/$id").firstOrNull { !it.text.isNullOrBlank() }
            if (node != null) return Snapshot(name, node.text.toString(), editing = node.isFocused)
        }
        sawTaggedBar = false
        findTagged(root, 0)?.let { return Snapshot(name, it.first, editing = it.second) }
        // Firefox's toolbar with no address in it (new tab, typing nothing yet): don't guess
        // from other text on screen, such as search suggestions.
        if (sawTaggedBar) return null
        // Newer toolbars without a known id: the first text outside the web page that looks like a site.
        return findAddress(root, 0)?.let { (text, focused) -> Snapshot(name, text, editing = focused) }
    }

    /**
     * Firefox's Compose toolbar: the address is only in the label of the node tagged
     * ADDRESSBAR_URL_BOX; while typing, the text box is ADDRESSBAR_SEARCH_BOX.
     */
    private fun findTagged(node: AccessibilityNodeInfo, depth: Int): Pair<String, Boolean>? {
        if (depth > 30 || node.className == "android.webkit.WebView") return null
        val tag = node.viewIdResourceName
        if (tag == AddressBar.FIREFOX_SEARCH_BOX || tag == AddressBar.FIREFOX_URL_BOX) sawTaggedBar = true
        when (tag) {
            AddressBar.FIREFOX_SEARCH_BOX -> node.text?.toString()?.takeIf { it.isNotBlank() }?.let { return it to true }
            AddressBar.FIREFOX_URL_BOX -> {
                val label = node.text?.toString()?.takeIf { it.isNotBlank() } ?: node.contentDescription?.toString()
                label?.let(AddressBar::fromLabel)?.let { return it to false }
            }
        }
        for (i in 0 until node.childCount) {
            val child = node.getChild(i) ?: continue
            findTagged(child, depth + 1)?.let { return it }
        }
        return null
    }

    private fun findAddress(node: AccessibilityNodeInfo, depth: Int): Pair<String, Boolean>? {
        if (depth > 25 || node.className == "android.webkit.WebView") return null
        val text = node.text?.toString()
        if (text != null && UsageTracker.hostFromAddressBar(text) != null) return text to node.isFocused
        for (i in 0 until node.childCount) {
            val child = node.getChild(i) ?: continue
            findAddress(child, depth + 1)?.let { return it }
        }
        return null
    }
}
