package tech.daelus.daelink

import android.app.Activity
import android.app.Application
import android.content.Context
import android.content.Intent
import android.util.Log
import android.content.pm.ActivityInfo
import android.graphics.Color
import android.graphics.drawable.GradientDrawable
import android.os.Bundle
import android.util.DisplayMetrics
import android.view.Gravity
import android.view.View
import android.view.WindowManager
import android.widget.FrameLayout
import android.widget.TextView
import com.freerdp.freerdpcore.application.GlobalApp
import com.freerdp.freerdpcore.presentation.SessionActivity

/** Gives the remote desktop the whole screen: full screen, a matching size, and a rotate button. */
object SessionScreen : Application.ActivityLifecycleCallbacks {
    private const val PREFS = "daelink-screen"
    private var installed = false
    var password: String? = null

    private fun landscape(c: Context) = c.getSharedPreferences(PREFS, Context.MODE_PRIVATE).getBoolean("landscape", true)

    fun prepare(c: Context) {
        if (!installed) { (c.applicationContext as Application).registerActivityLifecycleCallbacks(this); installed = true }
        c.getSharedPreferences(c.packageName + "_preferences", Context.MODE_PRIVATE).edit()   // the engine's own settings
            .putBoolean("ui.hide_status_bar", true)
            .putBoolean("ui.hide_navigation_bar", true)
            .apply()
    }

    /** The desktop size to ask for: the phone's full screen, the way round the session will be shown. */
    @Suppress("DEPRECATION")
    fun size(c: Context): String {
        val m = DisplayMetrics()
        (c.getSystemService(Context.WINDOW_SERVICE) as WindowManager).defaultDisplay.getRealMetrics(m)
        val long = maxOf(m.widthPixels, m.heightPixels) and 1.inv()
        val short = minOf(m.widthPixels, m.heightPixels) and 1.inv()
        return if (landscape(c)) "${long}x$short" else "${short}x$long"
    }

    private fun orient(a: Activity) {
        a.requestedOrientation = if (landscape(a)) ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
            else ActivityInfo.SCREEN_ORIENTATION_SENSOR_PORTRAIT
    }

    override fun onActivityCreated(a: Activity, b: Bundle?) {
        if (a !is SessionActivity) return
        password?.let { pw ->
            a.intent.data?.let { a.intent = Intent(a.intent).setData(it.buildUpon().appendQueryParameter("p", pw).build()) }
            password = null
        }
        orient(a)
        a.window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
    }

    override fun onActivityPostCreated(a: Activity, b: Bundle?) {
        if (a !is SessionActivity) return
        val root = a.findViewById<FrameLayout>(android.R.id.content) ?: return
        val d = a.resources.displayMetrics.density
        val button = TextView(a).apply {
            text = "⟳"; textSize = 20f; gravity = Gravity.CENTER; setTextColor(Color.WHITE)
            contentDescription = "Rotate the screen"
            background = GradientDrawable().apply { shape = GradientDrawable.OVAL; setColor(Color.parseColor("#10233F")) }
            alpha = 0.45f
            setOnClickListener {
                a.getSharedPreferences(PREFS, Context.MODE_PRIVATE).edit().putBoolean("landscape", !landscape(a)).apply()
                orient(a)
            }
        }
        // Left edge, half way down: clear of window buttons and the taskbar.
        root.addView(button, FrameLayout.LayoutParams((36 * d).toInt(), (36 * d).toInt(), Gravity.START or Gravity.CENTER_VERTICAL))

        // Reshape the remote desktop when the phone turns. Height alone changes for the keyboard, so follow width.
        var width = 0
        root.addOnLayoutChangeListener(View.OnLayoutChangeListener { v, l, _, r, _, _, _, _, _ ->
            val now = r - l
            val turned = width != 0 && now != width
            width = now
            if (turned) v.postDelayed({
                val w = v.width and 1.inv(); val h = v.height and 1.inv()
                val sent = GlobalApp.getSessions().map { com.freerdp.freerdpcore.services.LibFreeRDP.sendMonitorLayout(it.instance, w, h) }
                Log.i("Daelink", "screen turned: asked for ${w}x$h, sent=$sent")
            }, 700)
        })
    }

    override fun onActivityStarted(a: Activity) {}
    override fun onActivityResumed(a: Activity) {}
    override fun onActivityPaused(a: Activity) {}
    override fun onActivityStopped(a: Activity) {}
    override fun onActivitySaveInstanceState(a: Activity, b: Bundle) {}
    override fun onActivityDestroyed(a: Activity) {}
}
