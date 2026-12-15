package app.webblocker

import android.Manifest
import android.app.Activity
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.provider.Settings
import android.graphics.Typeface
import android.net.VpnService
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.text.InputType
import android.util.TypedValue
import android.view.Gravity
import android.view.View
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.view.inputmethod.EditorInfo
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import android.widget.Toast
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.ViewCompat
import androidx.core.view.WindowInsetsCompat
import app.webblocker.core.Challenge
import app.webblocker.core.Change
import app.webblocker.core.Domains
import app.webblocker.core.Outcome
import app.webblocker.core.RuleBook
import com.google.android.material.button.MaterialButton
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import com.google.android.material.divider.MaterialDivider

class MainActivity : AppCompatActivity() {
    // The screen is three stacked parts. The status and the lists are rebuilt every few
    // seconds; the "Block a site" box in between is built once so typing isn't lost.
    private lateinit var top: LinearLayout
    private lateinit var addBox: LinearLayout
    private lateinit var bottom: LinearLayout
    private lateinit var root: LinearLayout      // the part the helpers below are adding to
    private val handler = Handler(Looper.getMainLooper())
    private var dialogOpen = false

    private val refresher = object : Runnable {
        override fun run() {
            Blocker.tick()
            if (!dialogOpen) render()
            handler.postDelayed(this, 5000)
        }
    }

    private val vpnConsent = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) {
        if (it.resultCode == Activity.RESULT_OK) startBlocking()
        else toast("Android needs your OK before WebBlocker can block sites.")
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        Blocker.init(this)
        val page = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(20), dp(16), dp(20), dp(24))
        }
        top = vertical(); addBox = vertical(); bottom = vertical()
        page.addView(top); page.addView(addBox); page.addView(bottom)
        root = addBox
        buildAddBox()
        val scroll = ScrollView(this).apply { addView(page) }
        ViewCompat.setOnApplyWindowInsetsListener(scroll) { v, insets ->
            val bars = insets.getInsets(WindowInsetsCompat.Type.systemBars() or WindowInsetsCompat.Type.ime())
            v.setPadding(bars.left, bars.top, bars.right, bars.bottom)
            insets
        }
        setContentView(scroll)
        if (Build.VERSION.SDK_INT >= 33 &&
            checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), 1)
    }

    override fun onResume() {
        super.onResume()
        // Blocking is on but the VPN isn't running (e.g. after an update): start it again.
        if (Blocker.state.blockingOn && !BlockerVpnService.isRunning && VpnService.prepare(this) == null)
            BlockerVpnService.start(this)
        handler.post(refresher)
        SyncClient.poke(1)
    }

    override fun onPause() {
        handler.removeCallbacks(refresher)
        super.onPause()
    }

    // ---- Screen ----------------------------------------------------------------------------

    private fun render() {
        root = top
        top.removeAllViews()
        val state = Blocker.state
        val book = Blocker.rules
        val now = System.currentTimeMillis()

        text("WebBlocker", 26f, bold = true)

        val on = state.blockingOn
        val running = BlockerVpnService.isRunning
        val active = state.rules.count { it.enabled }
        text(
            when {
                on && running -> "Blocking is on: $active site${if (active == 1) "" else "s"} blocked in every browser and app."
                on -> "Blocking is on, but Android stopped it. Tap below to start it again."
                else -> "Blocking is off."
            },
            15f, topDp = 8
        )
        if (!on || !running) button(if (on) "Start blocking again" else "Turn on blocking", filled = true) { turnOn() }
        else button("Turn off blocking…", filled = false) { ask(Change.StopBlocking) }

        if (WatcherService.isRunning) {
            text("Time limits and history: on.", 14f, secondary = true, topDp = 12)
        } else {
            text(
                "Time limits and history are off. To turn them on, open Accessibility settings › " +
                    "WebBlocker time limits › turn it on. If it's greyed out: Settings › Apps › WebBlocker › " +
                    "⋮ menu › Allow restricted settings, then try again.",
                14f, topDp = 12
            )
            button("Open Accessibility settings", filled = false) {
                startActivity(Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS))
            }
        }

        root = bottom
        bottom.removeAllViews()

        // Waiting changes
        if (state.pending.isNotEmpty()) {
            section("Waiting")
            for (p in state.pending.sortedBy { it.activateAtMillis }) {
                item(
                    book.describe(p.change).replaceFirstChar { it.uppercase() },
                    "at ${book.time(p.activateAtMillis)}",
                    "Cancel" to { show(Blocker.cancel(p.id)); render() },
                )
            }
        }
        renderSites(state, book, now)
    }

    private fun buildAddBox() {
        section("Block a site")
        val row = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL; gravity = Gravity.CENTER_VERTICAL }
        val input = EditText(this).apply {
            hint = "e.g. reddit.com"
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI
            imeOptions = EditorInfo.IME_ACTION_DONE
            isSingleLine = true
        }
        row.addView(input, LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f))
        val add = MaterialButton(this).apply { text = "Block" }
        val addSite = {
            val domain = Domains.normalize(input.text.toString())
            if (domain == null) toast("That doesn't look like a website address.")
            else {
                val o = Blocker.request(Change.Add(domain))
                show(o)
                if (o is Outcome.Done) input.text.clear()
                render()
            }
        }
        add.setOnClickListener { addSite() }
        val limit = MaterialButton(this, null, com.google.android.material.R.attr.materialButtonOutlinedStyle).apply { text = "Limit…" }
        limit.setOnClickListener {
            val domain = Domains.normalize(input.text.toString())
            if (domain == null) toast("That doesn't look like a website address.")
            else askNumber("Daily limit for $domain", "Minutes a day (1 to ${RuleBook.MAX_LIMIT_MINUTES})", 30, 1..RuleBook.MAX_LIMIT_MINUTES) { m ->
                val o = Blocker.request(Change.Add(domain, m))
                show(o)
                if (o is Outcome.Done) input.text.clear()
                render()
            }
        }
        input.setOnEditorActionListener { _, id, _ -> if (id == EditorInfo.IME_ACTION_DONE) { addSite(); true } else false }
        row.addView(add, LinearLayout.LayoutParams(WRAP_CONTENT, WRAP_CONTENT).apply { marginStart = dp(8) })
        row.addView(limit, LinearLayout.LayoutParams(WRAP_CONTENT, WRAP_CONTENT).apply { marginStart = dp(6) })
        root.addView(row)
    }

    private fun renderSites(state: app.webblocker.core.BlockerState, book: RuleBook, now: Long) {
        // Sites
        section("Sites")
        if (state.rules.isEmpty()) text("No sites yet.", 14f, secondary = true)
        for (r in state.rules.sortedBy { it.domain }) {
            val until = state.unlockedUntil[r.domain]?.takeIf { it > now }
            val limit = r.dailyLimitMinutes
            val used = Blocker.tracker.usedMillis(r.domain)
            val changeLimit = "Limit…" to { askLimit(r.domain, limit) }
            val remove = "Remove…" to { ask(Change.Remove(r.domain)) }
            when {
                !r.enabled -> item(r.domain, "off", "Turn on" to { show(Blocker.request(Change.SetEnabled(r.domain, true))); render() },
                    "Remove" to { show(Blocker.request(Change.Remove(r.domain))); render() })
                until != null -> item(r.domain, "unlocked until ${book.time(until)}" + (if (limit != null) " · ${minutes(used)} used today" else ""),
                    "Re-lock" to { show(Blocker.relock(r.domain)); render() })
                limit == null -> item(r.domain, "always blocked, with all its subdomains",
                    "Unlock…" to { askUnlock(r.domain) }, changeLimit, remove)
                book.isLimitReached(r.domain) -> item(r.domain, "time's up for today (${limit} min) · blocked until ${app.webblocker.core.Day.START_TEXT}",
                    "Unlock…" to { askUnlock(r.domain) }, changeLimit, remove)
                else -> item(r.domain, "${minutes(used)} of $limit min used today", changeLimit, remove)
            }
        }

        // Today
        val today = Blocker.tracker.usageByHost.entries.filter { it.value >= 60_000 }.sortedByDescending { it.value }
        section("Today")
        if (today.isEmpty()) {
            text(if (WatcherService.isRunning) "Nothing yet (sites show up after a minute)." else "Turn on time limits above to see time per site.", 14f, secondary = true)
        } else {
            text("${minutes(today.sumOf { it.value })} in the browser", 15f)
            for ((host, ms) in today.take(10)) text("${minutes(ms).padEnd(8)}  $host", 14f, secondary = true, topDp = 2, mono = true)
        }
        val zone = java.time.ZoneId.systemDefault()
        val todayDay = app.webblocker.core.Day.of(System.currentTimeMillis(), zone)
        val weekStart = app.webblocker.core.Day.startMillis(todayDay - 6, zone)
        val byDay = Blocker.history.timeByDaySince(weekStart) { zone.rules.getOffset(java.time.Instant.ofEpochMilli(it)).totalSeconds * 1000 }
        if (byDay.isNotEmpty()) {
            section("Last 7 days")
            val fmt = java.time.format.DateTimeFormatter.ofPattern("EEE MMM d")
            for (i in 6 downTo 0) {
                val d = java.time.LocalDate.ofEpochDay(todayDay - i)
                text("${d.format(fmt).padEnd(11)}  ${minutes(byDay[d.toEpochDay()] ?: 0)}", 14f, secondary = true, topDp = 2, mono = true)
            }
        }

        // Recently blocked
        val recent = Blocker.recentlyBlocked()
        if (recent.isNotEmpty()) {
            section("Recently blocked")
            for ((time, host) in recent.take(10)) text("${book.time(time)}   $host", 14f, secondary = true, topDp = 2)
        }

        renderSync(book)

        section("Tips")
        text(
            "• Android Settings › Network › VPN › WebBlocker › turn on \"Always-on VPN\" so blocking survives restarts.\n" +
                "• Leave Android's Private DNS on \"Automatic\" or \"Off\". A custom Private DNS hostname skips WebBlocker.\n" +
                "• Chrome: Settings › Privacy › Use secure DNS should stay on \"Automatic\" (the default).\n" +
                "• Firefox: Settings › Privacy › DNS over HTTPS should be \"Off\" or \"Default\".\n" +
                "• Lookups that aren't blocked go to Cloudflare over encrypted DNS.\n" +
                "• Time counts while a browser is in front and the screen is on, so videos count. History stays on this phone.",
            13f, secondary = true
        )
    }

    private fun renderSync(book: RuleBook) {
        section("Sync with PC")
        val s = SyncClient.status()
        if (s.code == null) {
            text(
                "Off. To share blocked sites and limits with WebBlocker on your PC, run this on the PC:\n" +
                    "    webblocker sync new\n" +
                    "and type the code it shows here. Works anywhere with internet; the sites are encrypted " +
                    "with that code before they leave each device.",
                14f, secondary = true
            )
            button("Pair with PC…", filled = false) { askPairingCode() }
            return
        }
        val now = System.currentTimeMillis()
        fun ago(t: Long) = when {
            t == 0L -> "never"
            now - t < 60_000 -> "just now"
            now - t < 3_600_000 -> "${(now - t) / 60_000} min ago"
            else -> book.time(t)
        }
        val lines = mutableListOf<String>()
        lines += if (s.busy) "Syncing…" else "On · last checked ${ago(s.lastCheckAt)}"
        lines += if (s.peers.isEmpty()) "Waiting to hear from the PC. Is it paired with the same code?"
            else "Synced with: " + s.peers.joinToString(", ") + " (last heard ${ago(s.lastReceivedAt)})"
        s.lastChange?.let { lines += it }
        s.lastError?.let { lines += "Last problem: $it" }
        lines += "Daily limits are shared, but time used is counted on each device separately."
        text(lines.joinToString("\n"), 14f, secondary = true)
        val row = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        row.addView(MaterialButton(this, null, com.google.android.material.R.attr.materialButtonOutlinedStyle).apply {
            text = "Sync now"
            setOnClickListener { SyncClient.poke(0); toast("Syncing…"); handler.postDelayed({ if (!dialogOpen) render() }, 4000) }
        })
        row.addView(MaterialButton(this, null, androidx.appcompat.R.attr.borderlessButtonStyle).apply {
            text = "Unpair…"
            setOnClickListener {
                MaterialAlertDialogBuilder(this@MainActivity)
                    .setTitle("Stop syncing?")
                    .setMessage("The sites on this phone stay as they are. To sync again, type the PC's code again.")
                    .setPositiveButton("Stop syncing") { _, _ -> SyncClient.unpair(); render() }
                    .setNegativeButton("Never mind", null)
                    .show()
            }
        }, LinearLayout.LayoutParams(WRAP_CONTENT, WRAP_CONTENT).apply { marginStart = dp(8) })
        root.addView(row)
    }

    private fun askPairingCode() {
        val field = EditText(this).apply {
            hint = "ABCD-EFGH-JKLM-NPQR"
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_CAP_CHARACTERS or InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
            typeface = Typeface.MONOSPACE
        }
        dialogOpen = true
        MaterialAlertDialogBuilder(this)
            .setTitle("Pair with PC")
            .setMessage("On the PC, run: webblocker sync new\nThen type the code it shows. Sites from both devices are combined.")
            .setView(padded(field))
            .setPositiveButton("Pair") { _, _ ->
                val problem = SyncClient.join(field.text.toString())
                if (problem != null) toast(problem)
                else {
                    toast("Paired. Syncing…")
                    handler.postDelayed({ if (!dialogOpen) render() }, 5000)
                }
            }
            .setNegativeButton("Never mind", null)
            .setOnDismissListener { dialogOpen = false; render() }
            .show()
    }

    // ---- Actions ---------------------------------------------------------------------------

    private fun turnOn() {
        val consent = VpnService.prepare(this)
        if (consent != null) vpnConsent.launch(consent) else startBlocking()
    }

    private fun startBlocking() {
        Blocker.turnOn()
        BlockerVpnService.start(this)
        handler.postDelayed({ render() }, 600)
    }

    private fun askUnlock(domain: String) {
        val max = Blocker.state.unlock.maxUnlockMinutes
        askNumber("Unlock $domain", "For how many minutes? (1 to $max)", RuleBook.DEFAULT_UNLOCK_MINUTES, 1..max) {
            ask(Change.Unlock(domain, it))
        }
    }

    private fun askLimit(domain: String, current: Int?) {
        askNumber(
            "Daily limit for $domain",
            "Minutes a day, or 0 to always block it. Less time happens right away; more time needs the typing and the wait.",
            current ?: 0, 0..RuleBook.MAX_LIMIT_MINUTES
        ) { ask(Change.SetLimit(domain, if (it == 0) null else it)) }
    }

    private fun askNumber(title: String, message: String, initial: Int, range: IntRange, then: (Int) -> Unit) {
        val field = EditText(this).apply {
            inputType = InputType.TYPE_CLASS_NUMBER
            setText(initial.toString())
            setSelectAllOnFocus(true)
        }
        MaterialAlertDialogBuilder(this)
            .setTitle(title)
            .setMessage(message)
            .setView(padded(field))
            .setPositiveButton("Next") { _, _ ->
                val m = field.text.toString().toIntOrNull()
                if (m == null || m !in range) toast("Pick ${range.first} to ${range.last}.") else then(m)
            }
            .setNegativeButton("Never mind", null)
            .show()
    }

    private fun ask(change: Change) {
        when (val o = Blocker.request(change)) {
            is Outcome.NeedsTyping -> showChallenge(o.challenge)
            else -> {
                show(o)
                if (o is Outcome.Done && change == Change.StopBlocking) BlockerVpnService.stop(this)
                render()
            }
        }
    }

    private fun showChallenge(c: Challenge) {
        val box = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(dp(24), dp(8), dp(24), 0) }
        box.addView(TextView(this).apply {
            text = "To ${c.description}, type this text by hand. Then it happens after ${c.delayMinutes} minutes."
        })
        box.addView(TextView(this).apply {
            text = group(c.text)
            typeface = Typeface.MONOSPACE
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 18f)
            setTextIsSelectable(false)
            setPadding(dp(12), dp(12), dp(12), dp(12))
            setBackgroundResource(R.drawable.challenge_box)
        }, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT).apply { topMargin = dp(12) })
        val input = NoPasteEditText(this).apply { hint = "Type it here (spaces don't matter)" }
        box.addView(input, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT).apply { topMargin = dp(12) })
        val result = TextView(this).apply { setTextColor(0xFFDC3C3D.toInt()) }
        box.addView(result)

        val dialog = MaterialAlertDialogBuilder(this)
            .setTitle("Type to confirm")
            .setView(box)
            .setPositiveButton("Submit", null)
            .setNegativeButton("Never mind", null)
            .create()
        dialog.setOnShowListener {
            dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener {
                when (val o = Blocker.confirm(c.id, input.text.toString())) {
                    is Outcome.Done -> { toast(o.message); dialog.dismiss() }
                    is Outcome.Failed -> result.text = o.message
                    is Outcome.NeedsTyping -> {}
                }
            }
        }
        dialog.setOnDismissListener { dialogOpen = false; render() }
        dialogOpen = true
        dialog.show()
    }

    // ---- Little helpers --------------------------------------------------------------------

    private fun minutes(ms: Long): String {
        val m = ms / 60_000
        return if (m < 60) "$m min" else "${m / 60}h ${"%02d".format(m % 60)}m"
    }

    private fun vertical() = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }

    private fun group(s: String) = s.chunked(5).chunked(4).joinToString("\n") { it.joinToString(" ") }

    private fun show(o: Outcome) = when (o) {
        is Outcome.Done -> toast(o.message)
        is Outcome.Failed -> toast(o.message)
        is Outcome.NeedsTyping -> showChallenge(o.challenge)
    }

    private fun toast(message: String) = Toast.makeText(this, message, Toast.LENGTH_LONG).show()

    private fun dp(v: Int) = (v * resources.displayMetrics.density).toInt()

    private fun padded(v: View) = LinearLayout(this).apply { setPadding(dp(24), 0, dp(24), 0); addView(v, MATCH_PARENT, WRAP_CONTENT) }

    private fun text(s: String, sp: Float, bold: Boolean = false, secondary: Boolean = false, topDp: Int = 0, mono: Boolean = false): TextView {
        val t = TextView(this).apply {
            text = s
            if (mono) typeface = Typeface.MONOSPACE
            setTextSize(TypedValue.COMPLEX_UNIT_SP, sp)
            if (bold) setTypeface(typeface, Typeface.BOLD)
            if (secondary) alpha = 0.7f
        }
        root.addView(t, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT).apply { topMargin = dp(topDp) })
        return t
    }

    private fun section(title: String) {
        root.addView(MaterialDivider(this), LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT).apply { topMargin = dp(20) })
        text(title, 17f, bold = true, topDp = 12)
    }

    private fun button(label: String, filled: Boolean, onClick: () -> Unit) {
        val b = if (filled) MaterialButton(this)
        else MaterialButton(this, null, com.google.android.material.R.attr.materialButtonOutlinedStyle)
        b.text = label
        b.setOnClickListener { onClick() }
        root.addView(b, LinearLayout.LayoutParams(WRAP_CONTENT, WRAP_CONTENT).apply { topMargin = dp(8) })
    }

    private fun item(title: String, detail: String, vararg actions: Pair<String, () -> Unit>) {
        // Name and status, with the buttons on a line underneath (three don't fit beside a long name).
        val block = vertical()
        block.addView(TextView(this).apply { text = title; setTextSize(TypedValue.COMPLEX_UNIT_SP, 16f) })
        block.addView(TextView(this).apply { text = detail; setTextSize(TypedValue.COMPLEX_UNIT_SP, 13f); alpha = 0.7f })
        val buttons = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        for ((label, action) in actions) {
            val b: Button = MaterialButton(this, null, androidx.appcompat.R.attr.borderlessButtonStyle)
            b.text = label
            b.minWidth = 0
            b.setPadding(dp(8), 0, dp(8), 0)
            b.setOnClickListener { action() }
            buttons.addView(b)
        }
        block.addView(buttons, LinearLayout.LayoutParams(WRAP_CONTENT, WRAP_CONTENT).apply { marginStart = -dp(8) })
        root.addView(block, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT).apply { topMargin = dp(10) })
    }
}
