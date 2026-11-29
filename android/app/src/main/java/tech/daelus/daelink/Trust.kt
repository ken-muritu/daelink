package tech.daelus.daelink

import android.content.Context
import android.os.Build
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.PrivateKey
import java.security.Signature
import java.security.spec.ECGenParameterSpec

/**
 * The phone's device key and its list of trusted laptops.
 *
 * The key is an EC P-256 key in the Android Keystore (hardware-backed where the phone has it). It can only sign
 * after the user confirms with a fingerprint (or the screen lock), and the private key never leaves the phone.
 * The Daelink Windows app reads the public key and the signed answers from this app's external files folder over adb.
 */
object Trust {
    private const val ALIAS = "daelink-device"
    private const val PREFS = "trusted"

    fun dir(ctx: Context): File = ctx.getExternalFilesDir(null)!!.also { it.mkdirs() }

    fun publicKeyB64(): String {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        if (!ks.containsAlias(ALIAS)) create()
        return Base64.encodeToString(ks.getCertificate(ALIAS).publicKey.encoded, Base64.NO_WRAP)
    }

    private fun create() {
        val spec = KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_SIGN)
            .setAlgorithmParameterSpec(ECGenParameterSpec("secp256r1"))
            .setDigests(KeyProperties.DIGEST_SHA256)
            .setUserAuthenticationRequired(true)
            .setInvalidatedByBiometricEnrollment(false)
            .apply {
                if (Build.VERSION.SDK_INT >= 30)
                    setUserAuthenticationParameters(0, KeyProperties.AUTH_BIOMETRIC_STRONG or KeyProperties.AUTH_DEVICE_CREDENTIAL)
            }
            .build()
        KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, "AndroidKeyStore").apply { initialize(spec) }.generateKeyPair()
    }

    /** A Signature ready to be unlocked by BiometricPrompt. */
    fun signer(): Signature {
        publicKeyB64()
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        return Signature.getInstance("SHA256withECDSA").apply { initSign(ks.getKey(ALIAS, null) as PrivateKey) }
    }

    fun message(pcId: String, nonce: String) = "daelink-link-v1|$pcId|$nonce".toByteArray()

    fun list(ctx: Context): JSONObject =
        JSONObject(ctx.getSharedPreferences(PREFS, 0).getString("pcs", "{}")!!)

    fun add(ctx: Context, pcId: String, name: String) =
        save(ctx, list(ctx).put(pcId, JSONObject().put("name", name).put("since", System.currentTimeMillis())))

    fun remove(ctx: Context, pcId: String) = save(ctx, list(ctx).apply { remove(pcId) })

    private fun save(ctx: Context, l: JSONObject) {
        ctx.getSharedPreferences(PREFS, 0).edit().putString("pcs", l.toString()).apply()
        // The Windows app checks this file on every connect: a laptop missing from it has been unlinked on the phone.
        val ids = JSONArray(); l.keys().forEach { ids.put(it) }
        File(dir(ctx), "trusted.json").writeText(JSONObject().put("v", 1).put("pub", publicKeyB64()).put("pcs", ids).toString())
    }

    fun writeResult(ctx: Context, o: JSONObject) = File(dir(ctx), "link-result.json").writeText(o.toString())
}
