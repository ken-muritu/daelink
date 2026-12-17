package tech.daelus.daelink

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/** VM passwords, encrypted with a key that never leaves this phone's hardware keystore. */
object Vault {
    private const val ALIAS = "daelink-vm-vault"
    private const val PREFS = "daelink-vm-vault"

    private fun key(): SecretKey {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (ks.getKey(ALIAS, null) as? SecretKey)?.let { return it }
        val g = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
        g.init(KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .setKeySize(256).build())
        return g.generateKey()
    }

    fun has(c: Context, vm: String) = c.getSharedPreferences(PREFS, Context.MODE_PRIVATE).contains(vm)

    fun put(c: Context, vm: String, password: String) {
        val cipher = Cipher.getInstance("AES/GCM/NoPadding").apply { init(Cipher.ENCRYPT_MODE, key()) }
        val blob = cipher.iv + cipher.doFinal(password.toByteArray(Charsets.UTF_8))
        c.getSharedPreferences(PREFS, Context.MODE_PRIVATE).edit().putString(vm, Base64.encodeToString(blob, Base64.NO_WRAP)).apply()
    }

    fun get(c: Context, vm: String): String? {
        val b64 = c.getSharedPreferences(PREFS, Context.MODE_PRIVATE).getString(vm, null) ?: return null
        return try {
            val blob = Base64.decode(b64, Base64.NO_WRAP)
            val cipher = Cipher.getInstance("AES/GCM/NoPadding").apply { init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, blob.copyOfRange(0, 12))) }
            String(cipher.doFinal(blob, 12, blob.size - 12), Charsets.UTF_8)
        } catch (e: Exception) { null }
    }

    fun forget(c: Context, vm: String) { c.getSharedPreferences(PREFS, Context.MODE_PRIVATE).edit().remove(vm).apply() }
}
