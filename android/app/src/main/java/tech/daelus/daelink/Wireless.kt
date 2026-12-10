package tech.daelus.daelink

import android.Manifest
import android.app.job.JobInfo
import android.app.job.JobParameters
import android.app.job.JobScheduler
import android.app.job.JobService
import android.content.BroadcastReceiver
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.os.Build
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
    private const val JOB = 1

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
        if (on) turnOn(ctx) else ctx.getSystemService(JobScheduler::class.java).cancel(JOB)
    }

    /** Switches wireless debugging on if it may. Developer options must already be on: that stays the user's step. */
    fun turnOn(ctx: Context): Boolean {
        if (!supported || !allowed(ctx) || !developerOptions(ctx) || !onWifi(ctx)) return false
        return Settings.Global.putInt(ctx.contentResolver, "adb_wifi_enabled", 1)
    }

    /** After a restart Wi-Fi is rarely up yet, so wait for it. */
    fun turnOnWhenOnWifi(ctx: Context) {
        val job = JobInfo.Builder(JOB, ComponentName(ctx, WirelessJob::class.java))
            .setRequiredNetworkType(JobInfo.NETWORK_TYPE_UNMETERED)
            .build()
        ctx.getSystemService(JobScheduler::class.java).schedule(job)
    }
}

class BootReceiver : BroadcastReceiver() {
    override fun onReceive(ctx: Context, intent: Intent) {
        if (intent.action == Intent.ACTION_BOOT_COMPLETED && Wireless.keepOn(ctx)) Wireless.turnOnWhenOnWifi(ctx)
    }
}

class WirelessJob : JobService() {
    override fun onStartJob(params: JobParameters): Boolean {
        if (Wireless.keepOn(this)) Wireless.turnOn(this)
        return false
    }

    override fun onStopJob(params: JobParameters) = true
}
