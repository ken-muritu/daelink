package tech.daelus.daelink

import android.app.Activity
import android.app.AlertDialog
import android.content.Context
import android.content.Intent
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.os.PowerManager
import java.net.Inet4Address
import java.net.InetSocketAddress
import java.net.Socket

/** The private link your own computers are reached over: is it up, and bringing it up. */
object Tailscale {
    const val PKG = "com.tailscale.ipn"

    fun installed(c: Context) = c.packageManager.getLaunchIntentForPackage(PKG) != null

    /** True when a VPN with a Tailscale address (100.64.0.0/10) is up. Mobile carriers use that range too, so only VPNs count. */
    @Suppress("DEPRECATION")
    fun isOn(c: Context): Boolean {
        val cm = c.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
        return cm.allNetworks.any { n ->
            cm.getNetworkCapabilities(n)?.hasTransport(NetworkCapabilities.TRANSPORT_VPN) == true &&
                cm.getLinkProperties(n)?.linkAddresses?.any {
                    val b = it.address.address
                    it.address is Inet4Address && b[0].toInt() == 100 && (b[1].toInt() and 0xC0) == 0x40
                } == true
        }
    }

    fun batteryExempt(c: Context) =
        (c.getSystemService(Context.POWER_SERVICE) as PowerManager).isIgnoringBatteryOptimizations(PKG)

    fun openApp(c: Context) { c.packageManager.getLaunchIntentForPackage(PKG)?.let { c.startActivity(it) } }

    /**
     * Runs [then] on the screen's thread with Tailscale up, asking Tailscale to connect first if it is off.
     * If it does not come up, [otherwise] runs, or a message offers to open Tailscale.
     */
    fun ensure(a: Activity, otherwise: (() -> Unit)? = null, then: () -> Unit) {
        if (isOn(a)) { then(); return }
        fun failed() {
            if (otherwise != null) { otherwise(); return }
            AlertDialog.Builder(a).setTitle("Tailscale is off")
                .setMessage(if (installed(a)) "Your computers are reached over Tailscale and it did not connect. Open it, sign in if asked and switch it on."
                    else "Your computers are reached over Tailscale. Install it from Setup and sign in to the same account as your laptop.")
                .apply { if (installed(a)) setPositiveButton("Open Tailscale") { _, _ -> openApp(a) } }
                .setNegativeButton("Close", null).show()
        }
        if (!installed(a)) { failed(); return }
        try { a.startActivity(Intent("com.tailscale.ipn.CONNECT_VPN").setPackage(PKG)) }
        catch (e: Exception) { failed(); return }
        Thread {
            var on = false
            for (i in 1..24) { Thread.sleep(500); if (isOn(a)) { on = true; break } }
            a.runOnUiThread { if (!a.isFinishing && !a.isDestroyed) { if (on) then() else failed() } }
        }.start()
    }

    /** Blocking: whether something is listening there. */
    fun answers(host: String, port: Int) =
        runCatching { Socket().use { it.connect(InetSocketAddress(host, port), 5000) } }.isSuccess
}
