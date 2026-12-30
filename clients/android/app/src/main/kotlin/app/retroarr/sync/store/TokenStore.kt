package app.retroarr.sync.store

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.AtomicFile
import app.retroarr.sync.Problem
import app.retroarr.sync.SyncException
import app.retroarr.sync.isNoSpace
import java.io.File
import java.io.IOException
import java.security.GeneralSecurityException
import java.security.KeyStore
import java.security.ProviderException
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * The device token, encrypted with a key that never leaves the Android Keystore. The server address is part of what is
 * sealed, so a token can only be read for the server that gave it out.
 */
class TokenStore(context: Context) {
    private val file = AtomicFile(File(context.noBackupFilesDir, "device-token"))
    private val keys: KeyStore by lazy { KeyStore.getInstance(PROVIDER).apply { load(null) } }

    /** Fails where the Keystore doesn't work. The token is never stored without it. */
    fun save(server: String, token: String) {
        // Android can throw a key away, for example when the screen lock changes on some devices.
        val sealed = attempt { seal(server, token, key() ?: newKey()) } ?: attempt { seal(server, token, newKey()) }
            ?: throw SyncException(Problem.KEYSTORE)
        try {
            val stream = file.startWrite()
            try {
                stream.write(sealed)
                file.finishWrite(stream)
            } catch (e: IOException) {
                file.failWrite(stream)
                throw e
            }
        } catch (e: IOException) {
            throw SyncException(if (e.isNoSpace()) Problem.NO_SPACE else Problem.STORAGE_REFUSED, cause = e)
        }
    }

    private fun seal(server: String, token: String, key: SecretKey): ByteArray {
        val cipher = Cipher.getInstance(TRANSFORMATION)
        cipher.init(Cipher.ENCRYPT_MODE, key)
        cipher.updateAAD(server.toByteArray())
        return cipher.iv + cipher.doFinal(token.toByteArray())
    }

    /** Null when there is no token for [server], or when its key is gone as on a restored device. */
    fun load(server: String): String? {
        val sealed = try {
            file.readFully()
        } catch (e: IOException) {
            return null
        }
        if (sealed.size <= IV_BYTES) return null
        return attempt {
            key()?.let { key ->
                val cipher = Cipher.getInstance(TRANSFORMATION)
                cipher.init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(TAG_BITS, sealed, 0, IV_BYTES))
                cipher.updateAAD(server.toByteArray())
                String(cipher.doFinal(sealed, IV_BYTES, sealed.size - IV_BYTES))
            }
        }
    }

    fun clear() {
        file.delete()
        // Without the file the key opens nothing, so it doesn't matter if this fails.
        attempt { keys.deleteEntry(ALIAS) }
    }

    /** Null when the Keystore fails, which it reports in both of these ways. */
    private fun <T> attempt(action: () -> T): T? = try {
        action()
    } catch (e: GeneralSecurityException) {
        null
    } catch (e: ProviderException) {
        null
    }

    private fun key() = keys.getKey(ALIAS, null) as SecretKey?

    private fun newKey(): SecretKey {
        val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, PROVIDER)
        generator.init(
            KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build(),
        )
        return generator.generateKey()
    }

    private companion object {
        const val PROVIDER = "AndroidKeyStore"
        const val ALIAS = "device-token"
        const val TRANSFORMATION = "AES/GCM/NoPadding"
        const val IV_BYTES = 12
        const val TAG_BITS = 128
    }
}
