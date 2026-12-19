package tech.daelus.daelink

import android.content.Context
import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL

/** One VM as the host laptop reports it. */
data class Vm(val name: String, val up: Boolean, val phone: Boolean, val ip: String, val user: String, val port: Int = 3389, val gfx: String = "", val share: Int = 0, val key: String = "")

/** The VMs and the other computers the host reports. */
data class Fleet(val vms: List<Vm>, val machines: List<Vm>)

/** The Azure VM control link, kept only on this phone, and the calls it allows over Tailscale. */
object Vms {
    private const val PREFS = "daelink-vms"
    private const val KEY = "link"
    private val linkRe = Regex("^http://([A-Za-z0-9][A-Za-z0-9.\\-]{0,252})(?::(\\d{2,5}))?/?\\?t=([A-Za-z0-9]{16,128})$")
    private val nameRe = Regex("^WVM[1-4]$")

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

    private fun call(link: String, path: String, extra: String = ""): String {
        val m = linkRe.matchEntire(link.trim()) ?: throw IllegalArgumentException("bad link")
        val port = m.groupValues[2].ifEmpty { "80" }
        val u = URL("http://${m.groupValues[1]}:$port$path?t=${m.groupValues[3]}$extra")
        val c = u.openConnection() as HttpURLConnection
        c.connectTimeout = 6000; c.readTimeout = 10000
        try {
            if (c.responseCode != 200) throw IllegalStateException("HTTP ${c.responseCode}")
            return c.inputStream.bufferedReader().readText()
        } finally { c.disconnect() }
    }

    /** Blocking: call from a background thread. */
    fun status(link: String): Fleet {
        val root = JSONObject(call(link, "/api/status"))
        fun list(key: String): List<Vm> {
            val a = root.optJSONArray(key) ?: return emptyList()
            return (0 until a.length()).map {
                val o = a.getJSONObject(it)
                Vm(o.getString("name"), o.optBoolean("up"), o.optBoolean("phone"), o.optString("ip"), o.optString("user"), o.optInt("port", 3389), o.optString("gfx"), o.optInt("share"), o.optString("key"))
            }
        }
        return Fleet(list("vms").filter { nameRe.matches(it.name) },
            list("machines").filter { it.name.matches(Regex("^[A-Za-z0-9 _-]{1,24}$")) && it.port in 1..65535 })
    }

    /** The last list the host gave, so computers and VMs can still be opened when the host laptop is off. */
    fun remember(c: Context, f: Fleet) {
        fun arr(l: List<Vm>) = org.json.JSONArray().apply { l.forEach { v -> put(JSONObject().put("name", v.name).put("ip", v.ip).put("user", v.user).put("port", v.port).put("gfx", v.gfx).put("share", v.share).put("key", v.key)) } }
        c.getSharedPreferences(PREFS, Context.MODE_PRIVATE).edit()
            .putString("fleet", JSONObject().put("vms", arr(f.vms)).put("machines", arr(f.machines)).toString()).apply()
    }

    fun remembered(c: Context): Fleet? {
        val raw = c.getSharedPreferences(PREFS, Context.MODE_PRIVATE).getString("fleet", null) ?: return null
        return try {
            val root = JSONObject(raw)
            fun list(k: String): List<Vm> { val a = root.getJSONArray(k); return (0 until a.length()).map { i -> val o = a.getJSONObject(i)
                Vm(o.getString("name"), false, false, o.getString("ip"), o.getString("user"), o.optInt("port", 3389), o.optString("gfx"), o.optInt("share"), o.optString("key")) } }
            Fleet(list("vms"), list("machines"))
        } catch (e: Exception) { null }
    }

    fun takeover(link: String, name: String) { require(nameRe.matches(name)); call(link, "/api/takeover", "&vm=$name") }
    fun handback(link: String, name: String) { require(nameRe.matches(name)); call(link, "/api/handback", "&vm=$name") }
}
