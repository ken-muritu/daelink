package tech.daelus.daelink

import android.app.AlertDialog
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.graphics.Color
import android.graphics.Typeface
import android.os.Bundle
import android.view.Gravity
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import java.text.DateFormat
import java.util.Date

/** Trusted laptops, with one-tap unlink. */
class MainActivity : AppCompatActivity() {
    private val ivory = Color.parseColor("#F3EEE6")
    private val brass = Color.parseColor("#D9A54C")
    private val muted = Color.parseColor("#98A2B3")

    override fun onResume() { super.onResume(); render() }

    private fun dp(v: Int) = (v * resources.displayMetrics.density).toInt()

    private fun text(s: String, size: Float, color: Int, bold: Boolean = false) = TextView(this).apply {
        text = s; textSize = size; setTextColor(color); if (bold) typeface = Typeface.DEFAULT_BOLD
    }

    /** Paste the link (offered from the clipboard when it looks right). Empty removes it. */
    private fun askVmLink(current: String?) {
        val clip = (getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager).primaryClip
            ?.takeIf { it.itemCount > 0 }?.getItemAt(0)?.text?.toString()
        val input = EditText(this).apply {
            setText(current ?: clip?.takeIf { Vms.valid(it) } ?: ""); hint = "http://100.x.x.x:8765/?t=..."
            setSingleLine(); setPadding(dp(20), dp(16), dp(20), dp(8))
        }
        AlertDialog.Builder(this).setTitle("VM control link")
            .setMessage("Paste the link from your laptop. It stays on this phone and works only on your Tailscale network. Leave it empty to remove it.")
            .setView(input)
            .setPositiveButton("Save") { _, _ ->
                val v = input.text.toString().trim()
                if (v.isEmpty()) { Vms.set(this, null); render() }
                else if (Vms.valid(v)) { Vms.set(this, v); render() }
                else Toast.makeText(this, "That is not a VM control link.", Toast.LENGTH_LONG).show()
            }
            .setNegativeButton("Cancel", null).show()
    }

    private fun render() {
        Trust.publicKeyB64()
        val col = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(dp(24), dp(48), dp(24), dp(24)) }
        col.addView(text("Daelink", 30f, ivory, true))
        col.addView(text("Your phone, on your laptop.", 16f, brass).apply { setPadding(0, dp(4), 0, dp(28)) })
        col.addView(Button(this).apply {
            text = "Connect without a cable"; isAllCaps = false
            setOnClickListener { startActivity(Intent(this@MainActivity, SetupActivity::class.java)) }
        })
        col.addView(text("AZURE VMS", 12f, muted, true).apply { typeface = Typeface.MONOSPACE; setPadding(0, dp(28), 0, 0) })
        val vmLink = Vms.get(this)
        if (vmLink == null) {
            col.addView(text("One tap to open and keep your four VMs connected, from the laptop that holds them.", 15f, muted)
                .apply { setPadding(0, dp(12), 0, dp(8)) })
            col.addView(Button(this).apply { text = "Set VM link"; isAllCaps = false; setOnClickListener { askVmLink(null) } })
        } else {
            col.addView(Button(this).apply {
                text = "Open VM control"; isAllCaps = false
                setOnClickListener {
                    try { startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(vmLink))) }
                    catch (e: Exception) { Toast.makeText(this@MainActivity, "No browser found.", Toast.LENGTH_LONG).show() }
                }
            })
            col.addView(Button(this).apply {
                text = "Change or remove link"; isAllCaps = false; setTextColor(brass); setBackgroundColor(Color.TRANSPARENT)
                setOnClickListener { askVmLink(vmLink) }
            })
        }
        col.addView(text("TRUSTED LAPTOPS", 12f, muted, true).apply { typeface = Typeface.MONOSPACE })

        val pcs = Trust.list(this)
        if (pcs.length() == 0) col.addView(text(
            "None yet. When Daelink on Windows links to this phone, you will confirm it here with your fingerprint.",
            15f, muted).apply { setPadding(0, dp(12), 0, 0) })
        pcs.keys().forEach { id ->
            val o = pcs.getJSONObject(id)
            val row = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL; gravity = Gravity.CENTER_VERTICAL; setPadding(0, dp(16), 0, dp(16)) }
            val t = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
            t.addView(text(o.optString("name", id), 17f, ivory, true))
            t.addView(text("Linked " + DateFormat.getDateInstance().format(Date(o.optLong("since"))), 13f, muted))
            row.addView(t, LinearLayout.LayoutParams(0, -2, 1f))
            row.addView(Button(this).apply {
                text = "Unlink"; setTextColor(brass); setBackgroundColor(Color.TRANSPARENT)
                setOnClickListener {
                    AlertDialog.Builder(this@MainActivity).setTitle("Unlink ${o.optString("name", "this laptop")}?")
                        .setMessage("It will need your fingerprint again to link.")
                        .setPositiveButton("Unlink") { _, _ -> Trust.remove(this@MainActivity, id); render() }
                        .setNegativeButton("Cancel", null).show()
                }
            })
            col.addView(row)
        }
        col.addView(text("Nothing leaves this phone except to the laptops you link. No account, no cloud.", 13f, muted)
            .apply { setPadding(0, dp(36), 0, 0) })
        setContentView(ScrollView(this).apply { addView(col) })
    }
}
