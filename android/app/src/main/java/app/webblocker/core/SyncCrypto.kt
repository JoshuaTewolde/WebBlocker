package app.webblocker.core

import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.security.GeneralSecurityException
import java.security.SecureRandom
import java.util.Base64
import java.util.zip.GZIPInputStream
import java.util.zip.GZIPOutputStream
import javax.crypto.AEADBadTagException
import javax.crypto.Cipher
import javax.crypto.SecretKeyFactory
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.PBEKeySpec
import javax.crypto.spec.SecretKeySpec

/** Pairing codes: 16 characters, shown as XXXX-XXXX-XXXX-XXXX. Same as the PC. */
object SyncCode {
    const val ALPHABET = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"
    const val LENGTH = 16

    fun new(random: SecureRandom = SecureRandom()) =
        format(buildString { repeat(LENGTH) { append(ALPHABET[random.nextInt(ALPHABET.length)]) } })

    /** Upper case, no spaces or dashes; null if it isn't a valid code. */
    fun normalize(input: String?): String? {
        val s = input?.filterNot { it.isWhitespace() || it == '-' }?.uppercase() ?: return null
        return if (s.length == LENGTH && s.all { it in ALPHABET }) s else null
    }

    fun format(code: String): String =
        (normalize(code) ?: throw IllegalArgumentException("Not a pairing code.")).chunked(4).joinToString("-")
}

/**
 * The key and ntfy topic that come from a pairing code, and sealing/opening messages:
 * gzip, then AES-256-GCM; base64 of nonce + ciphertext + tag. Same as the PC's SyncKey.
 */
class SyncKey private constructor(val key: ByteArray, val topic: String) {
    companion object {
        private val SALT = "WebBlocker sync v1".toByteArray()
        private val AAD = "WebBlocker sync v1".toByteArray()
        const val ITERATIONS = 200_000

        /** Slow on purpose (about a second on a phone): call it off the main thread. */
        fun fromCode(code: String): SyncKey {
            val normalized = SyncCode.normalize(code) ?: throw IllegalArgumentException("Not a pairing code.")
            val spec = PBEKeySpec(normalized.toCharArray(), SALT, ITERATIONS, 48 * 8)
            val bytes = SecretKeyFactory.getInstance("PBKDF2WithHmacSHA256").generateSecret(spec).encoded
            val topic = "wb" + bytes.copyOfRange(32, 48).joinToString("") { "%02x".format(it) }
            return SyncKey(bytes.copyOfRange(0, 32), topic)
        }
    }

    fun seal(text: String, nonce: ByteArray = ByteArray(12).also { SecureRandom().nextBytes(it) }): String {
        val zipped = ByteArrayOutputStream().also { out -> GZIPOutputStream(out).use { it.write(text.toByteArray()) } }.toByteArray()
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, SecretKeySpec(key, "AES"), GCMParameterSpec(128, nonce))
        cipher.updateAAD(AAD)
        return Base64.getEncoder().encodeToString(nonce + cipher.doFinal(zipped))
    }

    /** The text, or null if it wasn't sealed with this key (or is damaged). */
    fun open(sealed: String): String? = try {
        val data = Base64.getDecoder().decode(sealed.trim())
        if (data.size < 28) null
        else {
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.DECRYPT_MODE, SecretKeySpec(key, "AES"), GCMParameterSpec(128, data, 0, 12))
            cipher.updateAAD(AAD)
            val zipped = cipher.doFinal(data, 12, data.size - 12)
            GZIPInputStream(ByteArrayInputStream(zipped)).use { String(it.readBytes()) }
        }
    } catch (e: IllegalArgumentException) {
        null
    } catch (e: AEADBadTagException) {
        null
    } catch (e: GeneralSecurityException) {
        null
    } catch (e: java.io.IOException) {
        null
    }
}
