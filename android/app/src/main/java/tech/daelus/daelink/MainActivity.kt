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

    private fun fillVms(box: LinearLayout, link: String, fleet: Fleet?, err: Throwable?, offline: Boolean = false) {
        box.removeAllViews()
        if (fleet == null) {
            box.addView(text("Can't reach the VM host (${err?.javaClass?.simpleName}: ${err?.message}). Is Tailscale on, and the laptop awake?", 15f, muted).apply { setPadding(0, dp(12), 0, dp(8)) })
            box.addView(Button(this).apply { text = "Try again"; isAllCaps = false; setOnClickListener { render() } })
            return
        }
        if (offline) box.addView(text((if (Tailscale.isOn(this)) "The VM host laptop is not answering" else "Tailscale is off") + ", so these are the last known computers.", 13f, brass).apply { setPadding(0, dp(8), 0, dp(4)) })
        fleet.vms.forEach { vm ->
            val row = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL; gravity = Gravity.CENTER_VERTICAL; setPadding(0, dp(10), 0, dp(10)) }
            val t = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
            t.addView(text(vm.name, 17f, ivory, true))
            t.addView(text(if (offline) "last known" else if (vm.phone) "on your phone" else if (vm.up) "connected on the laptop" else "not connected", 13f, if (vm.phone) brass else muted))
            row.addView(t, LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f))
            if (vm.phone && !offline) row.addView(Button(this).apply { text = "Hand back"; isAllCaps = false; setOnClickListener { handBack(link, vm) } })
            row.addView(Button(this).apply { text = if (vm.phone) "Open" else "Control"; isAllCaps = false; setOnClickListener { control(link, vm, offline) } })
            box.addView(row)
        }
        if (fleet.machines.isNotEmpty()) {
            box.addView(text("MY COMPUTERS", 12f, muted, true).apply { typeface = Typeface.MONOSPACE; setPadding(0, dp(20), 0, 0) })
            fleet.machines.forEach { m ->
                val row = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL; gravity = Gravity.CENTER_VERTICAL; setPadding(0, dp(10), 0, dp(10)) }
                val t = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
                t.addView(text(m.name, 17f, ivory, true))
                val state = text("checking...", 13f, muted)
                t.addView(state)
                if (!Tailscale.isOn(this)) state.text = "needs Tailscale"
                else Thread {
                    val up = Tailscale.answers(m.ip, m.port)
                    runOnUiThread { state.text = if (up) "ready" else "not answering"; if (!up) state.setTextColor(brass) }
                }.start()
                row.addView(t, LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f))
                val shares = m.share in 1..65535 && m.key.isNotEmpty()
                // Sharing keeps the computer's own keyboard and mouse working, so Control prefers it.
                if (shares) row.addView(Button(this).apply { text = "Remote Desktop"; isAllCaps = false; setOnClickListener { openMachine(m) } })
                row.addView(Button(this).apply { text = "Control"; isAllCaps = false; setOnClickListener { if (shares) shareOrOpen(m) else openMachine(m) } })
                box.addView(row)
            }
        }
        if (offline) { box.addView(Button(this).apply { text = "Try the host again"; isAllCaps = false; setOnClickListener { render() } }); return }
        box.addView(Button(this).apply {
            text = "Open the control page"; isAllCaps = false; setTextColor(brass); setBackgroundColor(Color.TRANSPARENT)
            setOnClickListener {
                try { startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(link))) }
                catch (e: Exception) { Toast.makeText(this@MainActivity, "No browser found.", Toast.LENGTH_LONG).show() }
            }
        })
    }

    /** Take the VM from the laptop (pausing its auto-reconnect), then open the live session. */
    private fun control(link: String, vm: Vm, offline: Boolean = false) {
        val pw = Vault.get(this, vm.name)
        if (pw == null) { askPassword(vm, vm.name) { control(link, vm, offline) }; return }
        Toast.makeText(this, "Opening ${vm.name}...", Toast.LENGTH_SHORT).show()
        // The VM itself does not need Tailscale, but telling the host laptop to let go of it does.
        val open = {
            Thread {
                val took = vm.phone || runCatching { Vms.takeover(link, vm.name) }.isSuccess
                runOnUiThread {
                    if (took || offline) Remote.open(this, vm.ip, vm.user, pw)
                    else Toast.makeText(this, "Could not reach the VM host.", Toast.LENGTH_LONG).show()
                }
            }.start()
        }
        Tailscale.ensure(this, otherwise = { open() }) { open() }
    }

    /** Shares the computer's screen; falls back to Remote Desktop when sharing isn't running (nobody signed in). */
    private fun shareOrOpen(m: Vm) {
        Tailscale.ensure(this) {
            Thread {
                val up = Tailscale.answers(m.ip, m.share)
                runOnUiThread {
                    if (!up) openMachine(m)
                    else startActivity(Intent(this, ShareActivity::class.java)
                        .putExtra("host", m.ip).putExtra("port", m.share).putExtra("key", m.key).putExtra("name", m.name))
                }
            }.start()
        }
    }

    /** A laptop you sit at: no takeover step, just open its screen. */
    private fun openMachine(m: Vm) {
        val pw = Vault.get(this, "pc-" + m.name)
        if (pw == null) { askPassword(m, "pc-" + m.name) { openMachine(m) }; return }
        Tailscale.ensure(this) {
            Toast.makeText(this, "Opening ${m.name}...", Toast.LENGTH_SHORT).show()
            Thread {
                val up = Tailscale.answers(m.ip, m.port)
                runOnUiThread {
                    if (up) Remote.open(this, m.ip, m.user, pw, m.port, m.gfx)
                    else if (!isFinishing) AlertDialog.Builder(this).setTitle("${m.name} is not answering")
                        .setMessage("Tailscale is on, but nothing answers at ${m.ip} port ${m.port}. Check that ${m.name} is awake, online, signed in to Tailscale and has Remote Desktop on.")
                        .setPositiveButton("Try again") { _, _ -> openMachine(m) }
                        .setNegativeButton("Close", null).show()
                }
            }.start()
        }
    }

    private fun handBack(link: String, vm: Vm) {
        Tailscale.ensure(this) {
            Thread {
                val done = runCatching { Vms.handback(link, vm.name) }.isSuccess
                runOnUiThread {
                    if (!done) Toast.makeText(this, "Could not reach the VM host.", Toast.LENGTH_LONG).show()
                    render()
                }
            }.start()
        }
    }

    private fun askPassword(vm: Vm, key: String, then: () -> Unit) {
        val input = EditText(this).apply {
            hint = "${vm.user} password"; setSingleLine()
            inputType = android.text.InputType.TYPE_CLASS_TEXT or android.text.InputType.TYPE_TEXT_VARIATION_PASSWORD
            setPadding(dp(20), dp(16), dp(20), dp(8))
        }
        AlertDialog.Builder(this).setTitle("${vm.name} password")
            .setMessage("Saved only on this phone, locked by its hardware keystore. Asked once.")
            .setView(input)
            .setPositiveButton("Save and open") { _, _ ->
                val v = input.text.toString()
                if (v.isEmpty()) return@setPositiveButton
                Vault.put(this, key, v); then()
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
        if (vmLink != null && !Tailscale.isOn(this)) {
            col.addView(text("Tailscale is off, so your computers cannot be reached.", 15f, brass).apply { setPadding(0, 0, 0, dp(8)) })
            col.addView(Button(this).apply { text = "Turn on Tailscale"; isAllCaps = false; setOnClickListener { Tailscale.ensure(this@MainActivity) { render() } } })
        }
        if (vmLink == null) {
            col.addView(text("See and control your four VMs from here, over Tailscale.", 15f, muted)
                .apply { setPadding(0, dp(12), 0, dp(8)) })
            col.addView(Button(this).apply { text = "Set VM link"; isAllCaps = false; setOnClickListener { askVmLink(null) } })
        } else {
            val box = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
            col.addView(box)
            box.addView(text("Checking your VMs...", 15f, muted).apply { setPadding(0, dp(12), 0, dp(8)) })
            Thread {
                val r = runCatching { Vms.status(vmLink) }
                r.getOrNull()?.let { Vms.remember(this, it) }
                val saved = if (r.isFailure) Vms.remembered(this) else null
                runOnUiThread { fillVms(box, vmLink, r.getOrNull() ?: saved, r.exceptionOrNull(), saved != null) }
            }.start()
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
