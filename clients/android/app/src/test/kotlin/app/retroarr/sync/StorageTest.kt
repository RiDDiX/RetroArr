package app.retroarr.sync

import android.content.Intent
import android.net.Uri
import android.os.ParcelFileDescriptor
import android.provider.DocumentsContract
import android.provider.DocumentsContract.Document
import app.retroarr.sync.store.QueueStatus.FAILED
import app.retroarr.sync.store.QueueStatus.INSTALLED
import app.retroarr.sync.store.QueueStatus.PRESENT
import app.retroarr.sync.store.QueueStatus.SKIPPED
import app.retroarr.sync.sync.GameState
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import java.io.File

/** Folders and providers that don't do what the app would like. */
@RunWith(RobolectricTestRunner::class)
class StorageTest {
    @get:Rule
    val device = TestDevice()

    private val server get() = device.server
    private val card get() = device.card
    private val game = TestGame(
        1, "Racer", "psx",
        TestFile("Racer/Racer.bin", content("bin", 4_000)), TestFile("Racer/Racer.cue", content("cue")),
    )
    private val expected get() = game.files.associate { "psx/${it.path}" to it.sha256 }

    private fun result() = device.graph.queue.entries().single()

    private fun prepare() {
        server.games += game
        device.refresh()
        device.choose()
    }

    /** Everything is loaded and checked, so the next attempt needs no transfer. */
    private fun assertStagedOnly() {
        assertEquals(emptyMap<String, String>(), device.files())
        assertEquals(game.files.map { it.sha256 }.toSet(), device.staged().map { it.name }.toSet())
    }

    private fun assertWorksAgain(requests: Int = game.files.size) {
        device.choose()
        assertEquals(INSTALLED, device.run()["Racer"]!!.status)
        assertEquals(expected, device.files())
        assertEquals(emptyList<File>(), device.staged())
        assertEquals(requests, server.fileRequests.size)
    }

    @Test
    fun `a full card`() {
        prepare()
        card.full = true
        assertEquals(Problem.NO_SPACE, device.run()["Racer"]!!.problem)
        assertEquals(FAILED, result().status)
        assertStagedOnly()
        assertEquals(0, device.graph.journal.open().size)

        card.full = false
        assertWorksAgain()
    }

    @Test
    fun `a card that is taken out while its files are written`() {
        prepare()
        card.after = { if (it.startsWith("rename ")) card.gone = true }
        assertEquals(Problem.FOLDER_GONE, device.run()["Racer"]!!.problem)
        card.after = {}
        assertEquals(1, device.graph.journal.open().size)
        assertEquals(GameState.NO_FOLDER, device.game("Racer").state)
        assertEquals(Problem.FOLDER_GONE, device.game("Racer").plan!!.problem)

        // Still out at the next start.
        device.restart()
        device.choose()
        assertEquals(Problem.FOLDER_GONE, device.run()["Racer"]!!.problem)
        assertEquals(1, device.graph.journal.open().size)

        card.gone = false
        device.choose()
        assertEquals(PRESENT, device.run()["Racer"]!!.status)
        assertEquals(expected, device.files())
        assertEquals(emptyList<File>(), device.staged())
    }

    private fun addMany() {
        for (id in 1L..6L) server.games += TestGame(id, "Game $id", "gb", TestFile("$id.gb", content("$id")))
        device.refresh()
        device.choose()
    }

    @Test
    fun `a card that is taken out does not let the other games load`() {
        addMany()
        card.after = { if (it.startsWith("rename ")) card.gone = true }
        assertEquals(setOf<Problem?>(Problem.FOLDER_GONE), device.run().values.map { it.problem }.toSet())
        assertEquals(1, server.fileRequests.size)
    }

    @Test
    fun `a platform folder deleted during a run is made again`() {
        addMany()
        val results = run {
            card.after = {
                if (it.startsWith("rename ")) {
                    card.after = {}
                    File(device.roms, "gb").deleteRecursively()
                }
            }
            device.run()
        }
        assertEquals(5, results.values.count { it.status == INSTALLED })
        assertEquals(5, device.files().size)
    }

    @Test
    fun `a card that is out is no reason to forget its games`() {
        server.games += game
        device.sync()
        server.games.clear()
        device.refresh()
        assertEquals(GameState.UNASSIGNED, device.game("Racer").state)
        card.gone = true
        assertEquals(GameState.UNASSIGNED, device.game("Racer").state)
        card.gone = false
        File(device.roms, "psx/Racer").deleteRecursively()
        assertEquals(0, device.view().games.size)
        assertEquals(0, device.graph.localFiles.installed().size)
    }

    @Test
    fun `a folder that was deleted`() {
        prepare()
        device.roms.deleteRecursively()
        assertEquals(Problem.FOLDER_GONE, device.run()["Racer"]!!.problem)
        // Android has taken its place away, not only the games. The user has to pick a folder.
        device.roms.mkdir()
        assertWorksAgain()
    }

    @Test
    fun `a permission that was withdrawn`() {
        prepare()
        val tree = device.graph.settings.baseTree!!
        val flags = Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION
        device.context.contentResolver.releasePersistableUriPermission(tree, flags)
        card.denied = true
        assertEquals(Problem.FOLDER_PERMISSION, device.run()["Racer"]!!.problem)
        assertEquals(0, server.fileRequests.size)

        card.denied = false
        TestStorage.pick(device.context, "ROMs")
        assertWorksAgain()
    }

    @Test
    fun `a card that is read only`() {
        prepare()
        card.before = { throw IllegalStateException("Failed to touch") }
        assertEquals(Problem.STORAGE_REFUSED, device.run()["Racer"]!!.problem)
        card.before = {}
        assertStagedOnly()
        assertWorksAgain()
    }

    @Test
    fun `a provider that changes names`() {
        device.put("psx/keep.txt", content("keep"))
        prepare()
        card.changeName = { it.replace(".cue", ".cue.bin") }
        val result = device.run()["Racer"]!!
        assertEquals(Problem.NAME_REFUSED, result.problem)
        assertEquals("Racer.cue", result.detail)
        assertEquals(setOf("psx/keep.txt"), device.files().keys)
        assertEquals(0, device.graph.journal.open().size)

        // Not even the temporary names.
        card.changeName = { "$it.bin" }
        device.choose()
        assertEquals(Problem.NAME_REFUSED, device.run()["Racer"]!!.problem)
        assertEquals(setOf("psx/keep.txt"), device.files().keys)
    }

    @Test
    fun `a name that is taken at the last moment stays with its owner`() {
        prepare()
        card.before = {
            if (it.endsWith(" > Racer.cue")) File(device.roms, "psx/Racer/racer.CUE").writeBytes(content("somebody else"))
        }
        val result = device.run()["Racer"]!!
        assertEquals(Problem.FOREIGN_FILE, result.problem)
        assertEquals(SKIPPED, result.status)
        assertEquals(mapOf("psx/Racer/racer.CUE" to sha256(content("somebody else"))), device.files())
    }

    @Test
    fun `the same where nothing can be renamed`() {
        card.canRename = false
        prepare()
        card.before = {
            if (it == "create Racer.cue") File(device.roms, "psx/Racer/racer.CUE").writeBytes(content("somebody else"))
        }
        assertEquals(Problem.FOREIGN_FILE, device.run()["Racer"]!!.problem)
        assertEquals(mapOf("psx/Racer/racer.CUE" to sha256(content("somebody else"))), device.files())
    }

    @Test
    fun `without rename the entry point still comes last`() {
        card.canRename = false
        prepare()
        assertEquals(INSTALLED, device.run()["Racer"]!!.status)
        assertEquals(expected, device.files())
        val named = card.changes.filter { it.startsWith("write ") && ".retroarr" !in it }
        assertEquals(listOf("write Racer.bin", "write Racer.cue"), named)
    }

    @Test
    fun `a provider that loses what it was given`() {
        prepare()
        card.forgetful = true
        assertEquals(Problem.READ_BACK, device.run()["Racer"]!!.problem)
        card.forgetful = false
        assertStagedOnly()
        assertWorksAgain()
    }

    @Test
    fun `a provider that takes a stream`() {
        prepare()
        card.streamsOnly = true
        assertWorksAgain()
    }

    @Test
    fun `a folder where a file should go`() {
        File(device.roms, "psx/Racer/Racer.cue").mkdirs()
        prepare()
        assertEquals(GameState.CONFLICT, device.game("Racer").state)
        assertEquals(Problem.FOREIGN_FILE, device.run()["Racer"]!!.problem)
        assertTrue(File(device.roms, "psx/Racer/Racer.cue").isDirectory)
    }

    @Test
    fun `a file where a folder should go`() {
        device.put("psx", content("a file"))
        prepare()
        assertEquals(Problem.FOREIGN_FILE, device.run()["Racer"]!!.problem)
        assertEquals(setOf("psx"), device.files().keys)
    }

    @Test
    fun `an empty file that takes the name stays as well`() {
        card.canRename = false
        prepare()
        card.before = { if (it == "create Racer.cue") device.put("psx/Racer/Racer.cue", ByteArray(0)) }
        assertEquals(Problem.FOREIGN_FILE, device.run()["Racer"]!!.problem)
        assertEquals(mapOf("psx/Racer/Racer.cue" to sha256(ByteArray(0))), device.files())
    }

    /** What Android 13 did with a real card. The tests of the app are worth only as much as this is true. */
    @Test
    fun `the card of these tests behaves like Android's own storage`() {
        val resolver = device.context.contentResolver
        val tree = device.graph.settings.baseTree!!
        val root = DocumentsContract.buildDocumentUriUsingTree(tree, DocumentsContract.getTreeDocumentId(tree))
        fun create(name: String, type: String = Document.MIME_TYPE_DIR) = DocumentsContract.createDocument(resolver, root, type, name)!!
        val from = create(".hidden")
        val to = create("Game")
        create(".hidden")
        assertEquals(setOf(".hidden", ".hidden (1)", "Game"), device.roms.list()!!.toSet())

        val source = device.put(".hidden/a.new", ByteArray(0))
        val file = DocumentsContract.buildDocumentUriUsingTree(tree, "${TestStorage.ROOT}:ROMs/.hidden/a.new")
        for ((mode, text) in listOf("wt" to "Hello", "wa" to "!", "w" to "J")) {
            ParcelFileDescriptor.AutoCloseOutputStream(resolver.openFileDescriptor(file, mode)).use { it.write(text.toByteArray()) }
        }
        assertEquals("Jello!", source.readText())

        val taken = device.put("Game/A.NEW", content("mine"))
        assertThrows(IllegalStateException::class.java) { DocumentsContract.moveDocument(resolver, file, from, to) }
        assertEquals("Jello!", source.readText())
        assertEquals(sha256(content("mine")), sha256(taken.readBytes()))
        assertTrue(taken.delete())

        val moved = DocumentsContract.moveDocument(resolver, file, from, to)!!
        assertEquals("${TestStorage.ROOT}:ROMs/Game/a.new", DocumentsContract.getDocumentId(moved))
        assertThrows(IllegalArgumentException::class.java) { resolver.query(file, null, null, null) }

        fun flags(document: Uri) = resolver.query(document, arrayOf(Document.COLUMN_FLAGS), null, null)!!.use {
            it.moveToFirst()
            it.getInt(0)
        }
        val common = Document.FLAG_SUPPORTS_MOVE or Document.FLAG_SUPPORTS_RENAME or Document.FLAG_SUPPORTS_DELETE
        assertEquals(common or Document.FLAG_SUPPORTS_WRITE, flags(moved))
        assertEquals(common or Document.FLAG_DIR_SUPPORTS_CREATE, flags(to))
    }
}
