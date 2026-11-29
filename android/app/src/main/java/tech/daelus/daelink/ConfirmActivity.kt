package tech.daelus.daelink

import android.os.Build
import android.os.Bundle
import android.util.Base64
import androidx.appcompat.app.AppCompatActivity
import androidx.biometric.BiometricManager.Authenticators.BIOMETRIC_STRONG
import androidx.biometric.BiometricManager.Authenticators.DEVICE_CREDENTIAL
import androidx.biometric.BiometricPrompt
import androidx.core.content.ContextCompat
import org.json.JSONObject

/**
 * Started by the Windows app over adb:
 *   am start -n tech.daelus.daelink/.ConfirmActivity --es pc <laptop id> --es name <laptop name> --es nonce <hex>
 * Shows the fingerprint prompt. On success it signs "daelink-link-v1|<pc>|<nonce>" with the device key, trusts the
 * laptop, and writes link-result.json for the Windows app to read. On cancel it writes ok=false.
 */
class ConfirmActivity : AppCompatActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val pc = intent.getStringExtra("pc").orEmpty()
        val name = intent.getStringExtra("name").orEmpty().take(64).ifBlank { "a laptop" }
        val nonce = intent.getStringExtra("nonce").orEmpty()
        if (!Regex("[A-Za-z0-9]{8,64}").matches(pc) || !Regex("[0-9a-f]{32}").matches(nonce)) { finish(); return }

        val result = JSONObject().put("v", 1).put("pc", pc).put("nonce", nonce)
        val signer = try { Trust.signer() } catch (e: Exception) {
            Trust.writeResult(this, result.put("ok", false).put("error", "key: ${e.javaClass.simpleName}")); finish(); return
        }

        val prompt = BiometricPrompt(this, ContextCompat.getMainExecutor(this), object : BiometricPrompt.AuthenticationCallback() {
            override fun onAuthenticationSucceeded(r: BiometricPrompt.AuthenticationResult) {
                val sig = r.cryptoObject!!.signature!!.run { update(Trust.message(pc, nonce)); sign() }
                Trust.add(this@ConfirmActivity, pc, name)
                Trust.writeResult(this@ConfirmActivity, result.put("ok", true)
                    .put("sig", Base64.encodeToString(sig, Base64.NO_WRAP)).put("pub", Trust.publicKeyB64()))
                finish()
            }
            override fun onAuthenticationError(code: Int, msg: CharSequence) {
                Trust.writeResult(this@ConfirmActivity, result.put("ok", false).put("error", msg.toString())); finish()
            }
        })
        val info = BiometricPrompt.PromptInfo.Builder()
            .setTitle("Link $name?")
            .setSubtitle("It will be able to see and control this phone.")
            .apply {
                if (Build.VERSION.SDK_INT >= 30) setAllowedAuthenticators(BIOMETRIC_STRONG or DEVICE_CREDENTIAL)
                else setAllowedAuthenticators(BIOMETRIC_STRONG).setNegativeButtonText("Don't link")
            }
            .setConfirmationRequired(true)
            .build()
        prompt.authenticate(info, BiometricPrompt.CryptoObject(signer))
    }
}
