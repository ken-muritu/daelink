package tech.daelus.daelink

import android.content.Context
import android.content.Intent
import android.net.Uri
import com.freerdp.freerdpcore.presentation.SessionActivity

/** Opens a live, touch-controlled Remote Desktop session using the built-in engine (FreeRDP). */
object Remote {
    fun open(c: Context, host: String, user: String, password: String, port: Int = 3389, gfx: String = "") {
        val uri = Uri.Builder().scheme("freerdp")
            .encodedAuthority(Uri.encode(user) + "@" + host + ":" + port)
            .path("/connect")
            .appendQueryParameter("p", password)
            .appendQueryParameter("cert", "tofu")      // trust a machine on first use, warn if it ever changes
            .appendQueryParameter("clipboard", "+")
            .appendQueryParameter("sound", "")
            .also { b -> if (gfx.matches(Regex("^[a-z0-9]{2,12}$"))) b.appendQueryParameter("gfx", gfx) }
            .build()
        c.startActivity(Intent(c, SessionActivity::class.java).setData(uri))
    }
}
