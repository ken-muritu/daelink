package tech.daelus.daelink

import android.content.Context
import android.content.Intent
import android.net.Uri
import com.freerdp.freerdpcore.presentation.SessionActivity

/** Opens a live, touch-controlled Remote Desktop session using the built-in engine (FreeRDP). */
object Remote {
    fun open(c: Context, host: String, user: String, password: String) {
        val uri = Uri.Builder().scheme("freerdp")
            .encodedAuthority(Uri.encode(user) + "@" + host + ":3389")
            .path("/connect")
            .appendQueryParameter("p", password)
            .appendQueryParameter("cert", "tofu")      // trust a machine on first use, warn if it ever changes
            .appendQueryParameter("clipboard", "+")
            .appendQueryParameter("sound", "")
            .build()
        c.startActivity(Intent(c, SessionActivity::class.java).setData(uri))
    }
}
