package app.retroarr.sync

import app.retroarr.sync.store.TokenStore
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import java.io.File
import javax.crypto.spec.SecretKeySpec

@RunWith(RobolectricTestRunner::class)
class TokenStoreTest {
    @get:Rule
    val device = TestDevice()

    private val server get() = device.graph.settings.server!!

    @Test
    fun `only the paired server gets the token`() {
        assertEquals(device.server.token, TokenStore(device.context).load(server))
        assertNull(device.graph.tokens.load("https://other.example"))
        device.graph.tokens.clear()
        assertNull(device.graph.tokens.load(server))
    }

    @Test
    fun `no file of the app has the token or the code`() {
        device.server.games += TestGame(1, "Game", "gb", TestFile("Game.gb", content("game")))
        device.server.intercept = { if ("/files/" in it.target) device.server.revoked = true; null }
        device.sync()
        assertEquals(Problem.ACCESS_WITHDRAWN, device.graph.settings.runProblem)
        val files = device.context.dataDir.walk().filter { it.isFile }.toList()
        assertTrue(files.any { it.name == "sync.db" } && files.any { it.name == "settings.xml" })
        for (file in files) {
            val text = file.readText(Charsets.ISO_8859_1)
            assertFalse(file.name, device.server.token in text)
            assertFalse(file.name, device.server.code in text)
        }
    }

    @Test
    fun `a lost key means pairing again and nothing else`() {
        device.server.games += TestGame(1, "Game", "gb", TestFile("Game.gb", content("game")))
        device.sync()
        TestKeystore.keys.clear()
        device.restart()
        val failure = assertThrows(SyncException::class.java) { device.refresh() }
        assertEquals(Problem.NOT_PAIRED, failure.problem)
        assertEquals(1, device.view().games.size)

        device.pair()
        device.refresh()
        assertEquals(device.server.token, device.graph.tokens.load(server))
    }

    @Test
    fun `a key that no longer works is replaced`() {
        for (name in TestKeystore.keys.keys.toList()) TestKeystore.keys[name] = SecretKeySpec(ByteArray(3), "AES")
        assertNull(device.graph.tokens.load(server))
        device.pair()
        assertEquals(device.server.token, device.graph.tokens.load(server))
    }

    @Test
    fun `without a keystore the token is not stored`() {
        device.graph.tokens.clear()
        TestKeystore.isBroken = true
        val failure = assertThrows(SyncException::class.java) { device.pair() }
        assertEquals(Problem.KEYSTORE, failure.problem)
        assertFalse(File(device.context.noBackupFilesDir, "device-token").exists())
    }

    @Test
    fun `a damaged file is no crash`() {
        val file = File(device.context.noBackupFilesDir, "device-token")
        for (bytes in listOf(ByteArray(0), ByteArray(5), ByteArray(60))) {
            file.writeBytes(bytes)
            assertNull(TokenStore(device.context).load(server))
        }
    }
}
