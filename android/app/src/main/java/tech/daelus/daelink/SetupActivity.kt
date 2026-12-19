package tech.daelus.daelink

import android.content.Intent
import android.graphics.Color
import android.graphics.Typeface
import android.net.Uri
import android.os.Bundle
import android.provider.Settings
import android.widget.Button
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity

/**
 * A live checklist that takes the user to the exact settings screen for each missing step.
 * Opened from the app, or by scanning the setup code the laptop shows (daelink.daelus.co.ke/connect).
 */
class SetupActivity : AppCompatActivity() {
    private val ivory = Color.parseColor("#F3EEE6")
    private val brass = Color.parseColor("#D9A54C")
    private val muted = Color.parseColor("#98A2B3")

    override fun onResume() {
        super.onResume()
        if (Wireless.keepOn(this)) Wireless.turnOn(this)
        render()
    }

    private fun dp(v: Int) = (v * resources.displayMetrics.density).toInt()

    private fun text(s: String, size: Float, color: Int, bold: Boolean = false) = TextView(this).apply {
        text = s; textSize = size; setTextColor(color); if (bold) typeface = Typeface.DEFAULT_BOLD
    }

    private fun button(label: String, action: () -> Unit) = Button(this).apply {
        text = label; isAllCaps = false; setOnClickListener { action() }
    }

    /** Opens a settings screen, scrolled to one row where the phone supports that. */
    private fun open(action: String, row: String? = null) {
        val intent = Intent(action)
        if (row != null) {
            intent.putExtra(":settings:fragment_args_key", row)
            intent.putExtra(":settings:show_fragment_args", Bundle().apply { putString(":settings:fragment_args_key", row) })
        }
        try { startActivity(intent) } catch (e: Exception) { startActivity(Intent(Settings.ACTION_SETTINGS)) }
    }

    private fun LinearLayout.step(done: Boolean, title: String, how: String, label: String?, action: () -> Unit = {}) {
        addView(text((if (done) "✓  " else "○  ") + title, 17f, if (done) muted else ivory, true).apply { setPadding(0, dp(18), 0, 0) })
        if (done) return
        addView(text(how, 14f, muted).apply { setPadding(0, dp(4), 0, dp(6)) })
        if (label != null) addView(button(label, action))
    }

    private fun render() {
        val col = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(dp(24), dp(40), dp(24), dp(24)) }
        col.addView(text("Connect without a cable", 26f, ivory, true))
        col.addView(text("Do the steps that are not ticked, top to bottom.", 15f, brass).apply { setPadding(0, dp(6), 0, dp(8)) })

        if (!Wireless.supported) {
            col.addView(text("This phone's Android is older than 11, so it has no Wireless debugging. Connect with the cable.", 15f, ivory))
        } else {
            val developer = Wireless.developerOptions(this)
            col.step(developer, "Developer options",
                "Tap the button, then Software information, then tap Build number 7 times. Come back here after.",
                "Open About phone") { open(Settings.ACTION_DEVICE_INFO_SETTINGS) }
            col.step(Wireless.onWifi(this), "Wi-Fi",
                "Join the same Wi-Fi as your laptop.", "Open Wi-Fi") { open(Settings.ACTION_WIFI_SETTINGS) }
            val on = Wireless.isOn(this)
            col.step(on, "Wireless debugging",
                "Turn on Wireless debugging and tap Allow.", if (developer) "Open Developer options" else null) {
                if (!Wireless.turnOn(this)) open(Settings.ACTION_APPLICATION_DEVELOPMENT_SETTINGS, "toggle_adb_wireless")
                else render()
            }
            if (developer && on) col.addView(button("Pair a new laptop (once per laptop)") {
                open(Settings.ACTION_APPLICATION_DEVELOPMENT_SETTINGS, "toggle_adb_wireless")
            })
            if (developer && on) col.addView(text(
                "Open Wireless debugging, tap Pair device with QR code, and scan the first code in Daelink on the laptop.", 14f, muted))

            val allowed = Wireless.allowed(this)
            col.step(Wireless.keepOn(this), "Keep it on after a restart",
                if (allowed) "Daelink turns Wireless debugging back on when your phone restarts. Only laptops you approved can connect."
                else "Connect from your laptop once; Daelink there gives this app the permission. Then come back.",
                if (allowed) "Keep Wireless debugging on" else null) { Wireless.setKeepOn(this, true); render() }
            if (Wireless.keepOn(this)) col.addView(button("Stop keeping it on") { Wireless.setKeepOn(this, false); render() })
        }

        val installed = Tailscale.installed(this)
        col.step(installed, "Tailscale (needed for your computers and other networks)",
            "Install it here and on the laptop, signed in to the same account.", "Get Tailscale") {
            startActivity(Intent(Intent.ACTION_VIEW, Uri.parse("https://play.google.com/store/apps/details?id=${Tailscale.PKG}")))
        }
        if (installed) {
            col.step(Tailscale.isOn(this), "Tailscale switched on",
                "Sign in if asked and switch it on.", "Turn on Tailscale") { Tailscale.ensure(this) { render() } }
            col.step(Tailscale.batteryExempt(this), "Let Tailscale run in the background",
                "Open Battery and allow it to run without restrictions, so the phone does not stop it.", "Open Tailscale's settings") {
                startActivity(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:${Tailscale.PKG}")))
            }
        }
        setContentView(ScrollView(this).apply { addView(col) })
    }
}
