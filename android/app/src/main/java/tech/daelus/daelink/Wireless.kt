package tech.daelus.daelink

import android.Manifest
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.Service
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.provider.Settings

/**
 * Wireless debugging, kept on across restarts when the user asks for it.
 *
 * Android only lets an app switch it with WRITE_SECURE_SETTINGS, which Daelink on the laptop grants over adb.
 * Android still decides which laptops get in, and asks "Allow wireless debugging on this network?" on a new network.
 */
object Wireless {
    private const val PREFS = "wireless"
    private const val KEEP = "keepOn"

    val supported get() = Build.VERSION.SDK_INT >= 30
    fun allowed(ctx: Context) =
        ctx.checkSelfPermission(Manifest.permission.WRITE_SECURE_SETTINGS) == PackageManager.PERMISSION_GRANTED
    fun developerOptions(ctx: Context) =
        Settings.Global.getInt(ctx.contentResolver, Settings.Global.DEVELOPMENT_SETTINGS_ENABLED, 0) == 1
    fun isOn(ctx: Context) = Settings.Global.getInt(ctx.contentResolver, "adb_wifi_enabled", 0) == 1

    fun onWifi(ctx: Context): Boolean {
        val net = ctx.getSystemService(ConnectivityManager::class.java)
        return net.allNetworks.any { net.getNetworkCapabilities(it)?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) == true }
    }

    fun keepOn(ctx: Context) = ctx.getSharedPreferences(PREFS, Context.MODE_PRIVATE).getBoolean(KEEP, false)
    fun setKeepOn(ctx: Context, on: Boolean) {
        ctx.getSharedPreferences(PREFS, Context.MODE_PRIVATE).edit().putBoolean(KEEP, on).apply()
        if (on) turnOn(ctx) else ctx.stopService(Intent(ctx, WirelessService::class.java))
    }

    /** Switches wireless debugging on if it may. Developer options must already be on: that stays the user's step. */
    fun turnOn(ctx: Context): Boolean {
        if (!supported || !allowed(ctx) || !developerOptions(ctx) || !onWifi(ctx)) return false
        return Settings.Global.putInt(ctx.contentResolver, "adb_wifi_enabled", 1)
    }
}

class BootReceiver : BroadcastReceiver() {
    override fun onReceive(ctx: Context, intent: Intent) {
        if (intent.action == Intent.ACTION_BOOT_COMPLETED && Wireless.supported && Wireless.keepOn(ctx))
            ctx.startForegroundService(Intent(ctx, WirelessService::class.java))
    }
}

/**
 * Runs from boot until Wireless debugging is on. After a restart Wi-Fi is rarely up yet, so it waits for it.
 * A service and not a scheduled job: Android holds jobs of rarely opened apps back for hours.
 */
class WirelessService : Service() {
    private val handler = Handler(Looper.getMainLooper())
    private var tries = 0

    private val attempt = object : Runnable {
        override fun run() {
            val context = this@WirelessService
            // Android may switch it back off while Wi-Fi is still settling, so check again a few times.
            if (!Wireless.keepOn(context) || Wireless.isOn(context) && tries > 0 || tries >= 6) { stopSelf(); return }
            if (Wireless.turnOn(context)) tries++
            handler.postDelayed(this, 10_000)
        }
    }

    private val wifi = object : ConnectivityManager.NetworkCallback() {
        override fun onAvailable(network: Network) {
            handler.removeCallbacks(attempt)
            handler.post(attempt)
        }
    }

    override fun onCreate() {
        super.onCreate()
        val channel = NotificationChannel("wireless", "Wireless debugging", NotificationManager.IMPORTANCE_LOW)
        getSystemService(NotificationManager::class.java).createNotificationChannel(channel)
        startForeground(1, Notification.Builder(this, channel.id)
            .setSmallIcon(R.drawable.ic_mark)
            .setContentTitle("Daelink")
            .setContentText("Turning Wireless debugging on when Wi-Fi connects")
            .build())
        val request = NetworkRequest.Builder().addTransportType(NetworkCapabilities.TRANSPORT_WIFI).build()
        getSystemService(ConnectivityManager::class.java).registerNetworkCallback(request, wifi)
    }

    override fun onDestroy() {
        handler.removeCallbacks(attempt)
        getSystemService(ConnectivityManager::class.java).unregisterNetworkCallback(wifi)
        super.onDestroy()
    }

    override fun onBind(intent: Intent?): IBinder? = null
}
