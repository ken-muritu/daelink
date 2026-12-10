package tech.daelus.daelink

import android.app.AlertDialog
import android.content.Intent
import android.graphics.Color
import android.graphics.Typeface
import android.os.Bundle
import android.view.Gravity
import android.widget.Button
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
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

    private fun render() {
        Trust.publicKeyB64()
        val col = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(dp(24), dp(48), dp(24), dp(24)) }
        col.addView(text("Daelink", 30f, ivory, true))
        col.addView(text("Your phone, on your laptop.", 16f, brass).apply { setPadding(0, dp(4), 0, dp(28)) })
        col.addView(Button(this).apply {
            text = "Connect without a cable"; isAllCaps = false
            setOnClickListener { startActivity(Intent(this@MainActivity, SetupActivity::class.java)) }
        })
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
