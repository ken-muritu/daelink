package tech.daelus.daelink

import android.content.Context

/** The Azure VM control link, kept only on this phone. It is opened in the browser, over Tailscale. */
object Vms {
    private const val PREFS = "daelink-vms"
    private const val KEY = "link"
    private val linkRe = Regex("^http://([A-Za-z0-9][A-Za-z0-9.\\-]{0,252})(?::(\\d{2,5}))?/?\\?t=([A-Za-z0-9]{16,128})$")

    /** True when [text] looks like http://host[:port]/?t=TOKEN. */
    fun valid(text: String?): Boolean {
        val m = linkRe.matchEntire((text ?: "").trim()) ?: return false
        val port = m.groupValues[2]
        return port.isEmpty() || port.toInt() in 1..65535
    }

    fun get(c: Context): String? = c.getSharedPreferences(PREFS, Context.MODE_PRIVATE).getString(KEY, null)?.takeIf { valid(it) }

    fun set(c: Context, link: String?) {
        val e = c.getSharedPreferences(PREFS, Context.MODE_PRIVATE).edit()
        if (link == null) e.remove(KEY) else e.putString(KEY, link.trim())
        e.apply()
    }
}
