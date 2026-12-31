package app.retroarr.sync

import android.database.sqlite.SQLiteException
import app.retroarr.sync.files.Volumes
import app.retroarr.sync.store.Phase
import app.retroarr.sync.store.QueueStatus.INSTALLED
import app.retroarr.sync.store.QueueStatus.PRESENT
import app.retroarr.sync.store.QueueStatus.SKIPPED
import app.retroarr.sync.sync.GameState
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import java.io.File

/** Somebody else changes the folders while a game is on its way into them, or between a kill and the next start. */
@RunWith(RobolectricTestRunner::class)
open class SafetyTest {
    protected open val authority get() = TestStorage.AUTHORITY

    @get:Rule
    val device = TestDevice(authority)

    @get:Rule
    val temp = TemporaryFolder()

    private class Killed : Error()

    protected val card get() = device.card
    protected val a1 = TestFile("a.bin", content("a 1", 4_000))
    protected val b1 = TestFile("b.bin", content("b 1", 3_000))
    private val a2 = TestFile("a.bin", content("a 2", 4_000))
    private val b2 = TestFile("b.bin", content("b 2", 3_000))
    protected val cue1 = TestFile("Racer.cue", content("cue 1", 300))
    private val cue2 = TestFile("Racer.cue", content("cue 2", 300))
    protected val game = TestGame(1, "Racer", "psx", a1, b1, cue1)

    protected fun inFolder(vararg files: TestFile) = files.associate { "psx/${it.path}" to it.sha256 }

    /** The first version is installed, and the user agreed to replace it with [files]. */
    private fun prepareUpdate(vararg files: TestFile) {
        device.server.games += game
        device.sync()
        game.files = files.toList()
        device.refresh()
        agree()
    }

    private fun agree() {
        device.graph.queue.confirm(game.setId, device.game("Racer").plan!!.replaceToken)
        device.choose()
    }

    /** Runs until [event] of the card has happened. */
    protected fun killAfter(event: String) {
        card.after = { if (it == event) throw Killed() }
        try {
            device.run()
            throw AssertionError("No $event in ${card.changes}")
        } catch (e: Killed) {
            card.after = {}
        }
    }

    /** All files have their names, but the app hasn't noted that the game is installed. */
    private fun killBeforeTidying() {
        val database = device.graph.database
        database.change(
            """CREATE TRIGGER kill BEFORE UPDATE ON publication WHEN NEW.phase = '${Phase.TIDYING}'
                BEGIN SELECT RAISE(ABORT, 'killed'); END""",
        )
        device.run()
        database.change("DROP TRIGGER kill")
        assertEquals(Phase.SWAPPING, device.graph.journal.open().single().phase)
    }

    private fun killAgainBeforeTidying() {
        val trigger = "CREATE TRIGGER kill BEFORE UPDATE ON publication WHEN NEW.phase = '${Phase.TIDYING}' BEGIN SELECT RAISE(ABORT, 'killed'); END"
        device.graph.database.change(trigger)
        assertThrows(SQLiteException::class.java) { recover() }
        device.graph.database.change("DROP TRIGGER kill")
    }

    protected fun recover(): Problem? {
        device.restart()
        return device.graph.run { publisher(targets(), StopSignal()).recover() }.values.singleOrNull()?.problem
    }

    private fun edit(name: String, bytes: ByteArray) =
        device.put("psx/$name", bytes).also { it.setLastModified(it.lastModified() + 60_000) }

    /** The next games go to a second card, into the folder that comes with it. */
    private fun useOtherCard(): Pair<TestStorage, File> {
        val folder = temp.newFolder("ROMs")
        val authority = "app.retroarr.sync.test.other"
        val other = TestStorage.mount(temp.root, authority)
        device.graph.settings.baseTree = TestStorage.pick(device.context, "ROMs", authority)
        return other to folder
    }

    protected fun assertSettled() = assertEquals(0, device.graph.journal.open().size)

    @Test
    fun `without renaming nothing is deleted when one of the files has changed`() {
        card.canRename = false
        prepareUpdate(a2, b1, cue2)
        val mine = TestFile("a.bin", content("mine", 4_100))
        card.before = { if (it.startsWith("create .retroarr")) edit("a.bin", mine.bytes) }
        val result = device.run()["Racer"]!!
        card.before = {}
        assertEquals(SKIPPED to Problem.NOT_CONFIRMED, result.status to result.problem)
        assertEquals(inFolder(mine, b1, cue1), device.files())
        assertSettled()

        // The next sync reads the file, so that the user knows what the consent is for.
        assertEquals(Problem.NOT_CONFIRMED, device.sync()["Racer"]!!.problem)
        agree()
        assertEquals(INSTALLED, device.run()["Racer"]!!.status)
        assertEquals(inFolder(a2, b1, cue2), device.files())
    }

    @Test
    fun `without renaming a file that changed between two deletions can be agreed to again`() {
        card.canRename = false
        prepareUpdate(a2, b1, cue2)
        killAfter("delete Racer.cue")
        val mine = TestFile("a.bin", content("mine", 4_100))
        edit("a.bin", mine.bytes)
        assertEquals(Problem.NOT_CONFIRMED, recover())
        assertSettled()
        assertEquals(inFolder(mine, b1), device.files())

        assertEquals(Problem.NOT_CONFIRMED, device.sync()["Racer"]!!.problem)
        agree()
        assertEquals(INSTALLED, device.run()["Racer"]!!.status)
        assertEquals(inFolder(a2, b1, cue2), device.files())
    }

    @Test
    fun `a new file that got lost before the end brings the old version back`() {
        prepareUpdate(a2, b2, cue2)
        killBeforeTidying()
        File(device.roms, "psx/a.bin").delete()
        assertEquals(Problem.STORAGE_REFUSED, recover())
        assertEquals(null, recover())
        assertSettled()
        assertEquals(inFolder(a1, b1, cue1), device.files())

        device.refresh()
        agree()
        assertEquals(INSTALLED, device.run()["Racer"]!!.status)
        assertEquals(inFolder(a2, b2, cue2), device.files())
    }

    @Test
    fun `without renaming a new file that got lost is written again`() {
        card.canRename = false
        prepareUpdate(a2, b2, cue2)
        killBeforeTidying()
        File(device.roms, "psx/a.bin").delete()
        assertEquals(null, recover())
        assertSettled()
        assertEquals(inFolder(a2, b2, cue2), device.files())
    }

    @Test
    fun `a card that lost the last rename keeps the new file`() {
        prepareUpdate(a2, b2, cue2)
        card.before = { if (it.startsWith("delete .retroarr")) throw Killed() }
        try {
            device.run()
        } catch (e: Killed) {
            card.before = {}
        }
        val publication = device.graph.journal.open().single()
        assertEquals(Phase.TIDYING, publication.phase)
        val temp = publication.files.single { it.name == "a.bin" }.tempName
        assertTrue(File(device.roms, "psx/a.bin").renameTo(File(device.roms, "psx/$temp")))
        assertEquals(null, recover())
        assertEquals(inFolder(a2, b2, cue2), device.files())
        assertSettled()
    }

    @Test
    fun `a card that lost both renames of a file still gets the new version`() {
        prepareUpdate(a2, b2, cue2)
        killBeforeTidying()
        // Track 2 alone, then the others as well.
        for (names in listOf(listOf("b.bin"), listOf("a.bin", "b.bin", "Racer.cue"))) {
            for (file in device.graph.journal.open().single().files.filter { it.name in names }) {
                val (new, old) = File(device.roms, "psx/${file.name}") to File(device.roms, "psx/${file.asideName}")
                assertTrue(new.renameTo(File(device.roms, "psx/${file.tempName}")))
                assertTrue(old.renameTo(new))
            }
            if (names.size == 1) killAgainBeforeTidying() else assertEquals(null, recover())
        }
        assertEquals(inFolder(a2, b2, cue2), device.files())
        assertSettled()
        assertEquals(GameState.PRESENT, device.game("Racer").state)
    }

    /** Without power in the middle of a rename a card can have both names, and its check empties one of them. */
    @Test
    fun `an old file that is there twice after a power loss`() {
        for (isAsideEmpty in listOf(true, false)) {
            prepareUpdate(a2, b2, cue2)
            card.after = { if (it.startsWith("rename a.bin >")) throw Killed() }
            try {
                device.run()
            } catch (e: Killed) {
                card.after = {}
            }
            val old = File(device.roms, "psx/a.bin")
            val aside = File(device.roms, "psx/" + device.graph.journal.open().single().files.single { it.name == "a.bin" }.asideName)
            if (isAsideEmpty) assertTrue(aside.renameTo(old) && aside.createNewFile()) else assertTrue(old.createNewFile())
            assertEquals(null, recover())
            assertEquals(inFolder(a2, b2, cue2), device.files())
            assertSettled()
            device.close()
            device.open()
            game.files = listOf(a1, b1, cue1)
        }
    }

    @Test
    fun `a renamed folder after a kill does not stop the start`() {
        prepareUpdate(a2, b1, cue2)
        killBeforeTidying()
        assertTrue(File(device.roms, "psx").renameTo(File(device.roms, "PSX")))
        assertEquals(null, recover())
        assertSettled()
        device.choose()
        assertEquals(PRESENT, device.run()["Racer"]!!.status)
        assertEquals(3, device.files().size)
    }

    @Test
    fun `without renaming a file of the user in the place of an unfinished one stays`() {
        card.canRename = false
        device.server.games += game
        device.refresh()
        device.choose()
        killAfter("write a.bin")
        val mine = TestFile("a.bin", content("mine", 4_000))
        device.put("psx/a.bin", mine.bytes)
        assertEquals(Problem.FOREIGN_FILE, recover())
        assertSettled()
        assertEquals(inFolder(mine), device.files())
    }

    @Test
    fun `a file changed between a kill and the next start counts as changed`() {
        prepareUpdate(a2, b1, cue2)
        killBeforeTidying()
        val mine = TestFile("a.bin", content("mine", 4_100))
        device.put("psx/a.bin", mine.bytes)
        assertEquals(null, recover())
        assertEquals(GameState.CHANGED, device.game("Racer").state)
        device.choose()
        assertEquals(Problem.NOT_CONFIRMED, device.run()["Racer"]!!.problem)
        assertEquals(inFolder(mine, b1, cue2), device.files())
        agree()
        assertEquals(INSTALLED, device.run()["Racer"]!!.status)
        assertEquals(inFolder(a2, b1, cue2), device.files())
    }

    @Test
    fun `a change of the same size is found where files have no time`() {
        card.hasTimes = false
        prepareUpdate(a2, b1, cue2)
        // An untouched game is updated as everywhere.
        assertEquals(INSTALLED, device.run()["Racer"]!!.status)

        val mine = TestFile("a.bin", content("mine", 4_000))
        device.put("psx/a.bin", mine.bytes)
        assertEquals(Problem.NOT_CONFIRMED, device.sync()["Racer"]!!.problem)
        assertEquals(GameState.CHANGED, device.game("Racer").state)
        assertEquals(mine.sha256, device.files()["psx/a.bin"])
    }

    @Test
    fun `without renaming and times a file of the user in the place of the old one stays`() {
        card.canRename = false
        card.hasTimes = false
        for (event in listOf("write a.bin", "delete a.bin")) {
            prepareUpdate(a2, b1, cue2)
            killAfter(event)
            val mine = TestFile("a.bin", content("mine", 4_000))
            device.put("psx/a.bin", mine.bytes)
            assertEquals(event, Problem.NOT_CONFIRMED, recover())
            assertSettled()
            assertEquals(event, mine.sha256, device.files()["psx/a.bin"])
            device.close()
            device.open()
            card.canRename = false
            card.hasTimes = false
            game.files = listOf(a1, b1, cue1)
        }
    }

    @Test
    fun `without renaming a game whose folder was deleted halfway is loaded again`() {
        card.canRename = false
        prepareUpdate(a2, b1, cue2)
        killAfter("delete Racer.cue")
        assertTrue(File(device.roms, "psx").deleteRecursively())
        recover()
        assertSettled()
        assertEquals(INSTALLED, device.sync()["Racer"]!!.status)
        assertEquals(inFolder(a2, b1, cue2), device.files())
    }

    @Test
    fun `without renaming a game whose download got lost halfway is loaded again`() {
        val added = TestFile("n.bin", content("new", 2_000))
        card.canRename = false
        prepareUpdate(a2, b1, added, cue2)
        killAfter("delete a.bin")
        device.staged().forEach { it.delete() }
        recover()
        assertSettled()
        assertEquals(INSTALLED, device.sync()["Racer"]!!.status)
        assertEquals(inFolder(a2, b1, added, cue2), device.files())
    }

    @Test
    fun `without renaming the downloads of an unfinished game outlast a sync`() {
        val added = TestFile("n.bin", content("new", 2_000))
        card.canRename = false
        prepareUpdate(a2, b1, added, cue2)
        killAfter("delete a.bin")
        card.gone = true
        game.files = listOf(a2, b1, TestFile("n.bin", content("newer", 2_000)), cue2)
        device.restart()
        device.sync()
        card.gone = false
        assertEquals(null, recover())
        assertEquals(inFolder(a2, b1, added, cue2), device.files())
    }

    @Test
    fun `without renaming a download two unfinished games share stays for both`() {
        val added = TestFile("n.bin", content("new", 2_000))
        card.canRename = false
        prepareUpdate(a2, b1, added, cue2)
        killAfter("delete a.bin")
        card.gone = true
        device.restart()
        val (other, folder) = useOtherCard()
        other.canRename = false
        device.server.games += TestGame(2, "Other", "psx", added)
        device.refresh()
        device.choose("Other")
        other.after = { if (it == "create n.bin") throw Killed() }
        try {
            device.run()
        } catch (e: Killed) {
            other.after = {}
        }
        assertEquals(2, device.graph.journal.open().size)

        card.gone = false
        assertEquals(null, recover())
        assertSettled()
        assertEquals(inFolder(a2, b1, added, cue2), device.files())
        assertEquals(added.sha256, sha256(File(folder, "psx/n.bin").readBytes()))
        assertEquals(emptyList<File>(), device.staged())
    }

    @Test
    fun `without renaming a game on another card leaves the shared download`() {
        val added = TestFile("n.bin", content("new", 2_000))
        card.canRename = false
        prepareUpdate(a2, b1, added, cue2)
        killAfter("delete a.bin")
        card.gone = true
        device.restart()
        useOtherCard()
        device.server.games += TestGame(2, "Other", "psx", added)
        assertEquals(INSTALLED, device.sync("Other")["Other"]!!.status)

        card.gone = false
        assertEquals(null, recover())
        assertSettled()
        assertEquals(inFolder(a2, b1, added, cue2), device.files())
    }

    @Test
    fun `without renaming an empty file in the place of a deleted one is not filled`() {
        card.canRename = false
        prepareUpdate(a2, b1, cue2)
        val mine = TestFile("Racer.cue", ByteArray(0))
        card.before = { if (it == "create Racer.cue") device.put("psx/Racer.cue", mine.bytes) }
        assertEquals(Problem.FOREIGN_FILE, device.run()["Racer"]!!.problem)
        card.before = {}
        assertEquals(Problem.NOT_CONFIRMED, recover())
        assertSettled()
        assertEquals(inFolder(b1, mine), device.files())
    }

    @Test
    fun `an entry point that is not from the app stays when the other files change`() {
        for (canRename in listOf(true, false)) {
            card.canRename = canRename
            val cue = device.put("psx/Racer.cue", cue1.bytes)
            prepareUpdate(a2, b2, cue1)
            card.changes.clear()
            assertEquals(INSTALLED, device.run()["Racer"]!!.status)
            assertEquals(inFolder(a2, b2, cue1), device.files())
            assertEquals(emptyList<String>(), card.changes.filter { cue.name in it })
            device.close()
            device.open()
            game.files = listOf(a1, b1, cue1)
        }
    }

    @Test
    fun `without renaming a file in the place of an added one is seen before anything is deleted`() {
        val added = TestFile("n.bin", content("new", 2_000))
        val mine = TestFile("n.bin", content("mine", 2_000))
        card.canRename = false
        prepareUpdate(a2, b1, added, cue2)
        card.before = { if (it.startsWith("write .retroarr")) device.put("psx/n.bin", mine.bytes) }
        val result = device.run()["Racer"]!!
        card.before = {}
        assertEquals(Problem.FOREIGN_FILE, result.problem)
        assertEquals(inFolder(a1, b1, cue1, mine), device.files())
        assertSettled()

        assertTrue(File(device.roms, "psx/n.bin").delete())
        device.refresh()
        agree()
        assertEquals(INSTALLED, device.run()["Racer"]!!.status)
        assertEquals(inFolder(a2, b1, added, cue2), device.files())
    }

    @Test
    open fun `a card that is gone for good does not keep a game from another one`() {
        device.server.games += game
        device.refresh()
        device.choose()
        card.before = { if (it.startsWith("write")) throw Killed() }
        try {
            device.run()
        } catch (e: Killed) {
            card.before = {}
        }
        card.gone = true
        assertEquals(Problem.FOLDER_GONE, recover())

        val (_, other) = useOtherCard()
        assertEquals(INSTALLED, device.sync()["Racer"]!!.status)
        assertEquals(3, other.walk().count { it.isFile })
        assertEquals(PRESENT, device.sync()["Racer"]!!.status)

        // The old card comes back. What was left on it goes away, the game stays where it is.
        card.gone = false
        assertEquals(null, recover())
        assertSettled()
        assertEquals(emptyMap<String, String>(), device.files())
        assertEquals(PRESENT, device.sync()["Racer"]!!.status)
    }
}

/** The same where downloads are moved into place. */
class MovedSafetyTest : SafetyTest() {
    override val authority get() = Volumes.STORAGE_PROVIDER

    @Test
    override fun `a card that is gone for good does not keep a game from another one`() {
        device.server.games += game
        device.refresh()
        device.choose()
        killAfter("move .retroarr-${b1.sha256}.new")
        card.gone = true
        assertEquals(Problem.FOLDER_GONE, recover())

        val other = temp.newFolder("Games")
        card.others["primary"] = temp.root
        device.graph.settings.baseTree = TestStorage.pick(device.context, "Games", authority, "primary")
        assertEquals(INSTALLED, device.sync()["Racer"]!!.status)
        assertEquals(3, other.walk().count { it.isFile })
        assertEquals(PRESENT, device.sync()["Racer"]!!.status)

        // The old card comes back with one download left on it, and the game there is finished.
        card.gone = false
        assertEquals(null, recover())
        assertSettled()
        assertEquals(inFolder(a1, b1, cue1), device.files())
        assertEquals(emptyList<File>(), device.staged())
        assertEquals(PRESENT, device.sync()["Racer"]!!.status)
    }
}
