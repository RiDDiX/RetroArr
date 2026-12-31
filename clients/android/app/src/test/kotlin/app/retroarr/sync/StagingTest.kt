package app.retroarr.sync

import android.content.Intent
import app.retroarr.sync.files.Doc
import app.retroarr.sync.files.Download
import app.retroarr.sync.files.Staging
import app.retroarr.sync.files.Tree
import app.retroarr.sync.files.Volumes
import app.retroarr.sync.store.PlatformFolder
import app.retroarr.sync.store.QueueStatus.INSTALLED
import app.retroarr.sync.sync.Benchmark
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import java.io.File

/** The hidden folder on the card, one download at a time. */
@RunWith(RobolectricTestRunner::class)
class StagingTest {
    @get:Rule
    val device = TestDevice(Volumes.STORAGE_PROVIDER)

    private val bytes = content("a", 5_000)
    private val sha256 = sha256(bytes)
    private val name = Download.nameOf(sha256)
    private val card get() = device.card
    private val staging get() = device.graph.staging
    private val hidden get() = File(device.roms, Staging.FOLDER)

    private fun tree() = Tree(device.context.contentResolver, device.graph.settings.baseTree!!)

    private fun part(tree: Tree) = staging.part(sha256) ?: staging.newPart(tree, sha256)

    private fun load(tree: Tree) {
        val part = part(tree)
        part.append().use { it.write(bytes) }
        staging.complete(part)
    }

    /** The game's folder and the download in it, still under its temporary name. */
    private fun move(tree: Tree): Pair<Doc, Doc> {
        load(tree)
        val folder = tree.folder("psx")
        return folder to staging.give(tree, name, folder)!!
    }

    private fun problem(action: () -> Unit) = assertThrows(SyncException::class.java) { action() }.problem

    /** Counts what the app asks while it installs a game of [count] files. */
    private fun install(count: Int, title: String = "Many $count") {
        val files = Array(count) { TestFile("$title/$it.bin", content("$title $it", 50)) }
        device.server.games += TestGame(device.server.games.size + 1L, title, "psx", *files)
        device.refresh()
        device.choose(title)
        card.queries = 0
        card.listed = 0
        assertEquals(INSTALLED, device.run()[title]!!.status)
        assertFalse(hidden.exists())
    }

    @Test
    fun `what a file costs does not grow with the game`() {
        val (small, big) = listOf(10, 40).map { count ->
            install(count)
            card.queries / count to card.listed / count
        }
        assertTrue("$small $big", big.first <= small.first && big.second <= small.second + 1)
    }

    @Test
    fun `what a file costs does not grow with the picked folders`() {
        val (one, many) = listOf(0, 8).map { others ->
            for (i in 1..others) {
                File(device.roms.parentFile, "Other $i").mkdir()
                val folder = TestStorage.pick(device.context, "Other $i", Volumes.STORAGE_PROVIDER)
                device.graph.platformFolders.set("other $i", PlatformFolder(folder, ""))
            }
            val (small, big) = listOf(10, 40).map { install(it, "$it and $others").run { card.queries } }
            (big - small) / 30
        }
        assertEquals(one, many)
        assertTrue("$one", one <= 12)
    }

    @Test
    fun `an old listing makes no second folder or file`() {
        val before = tree().also { it.files(it.root) }
        load(tree())
        staging.drop(setOf(sha256))
        part(before)
        val after = tree().also { it.files(it.find(Staging.FOLDER)!!) }
        assertTrue(hidden.deleteRecursively())
        part(after)
        part(tree())
        assertEquals(listOf(Staging.FOLDER), device.roms.list()!!.toList())
        assertEquals(listOf(".retroarr-$sha256.part"), hidden.list()!!.toList())
    }

    @Test
    fun `the hidden folder goes when nothing else is in it`() {
        load(tree())
        val folder = File(hidden, "folder").also { it.mkdir() }
        staging.keepOnly(emptySet())
        assertEquals(listOf("folder"), hidden.list()!!.toList())
        assertTrue(folder.delete())
        staging.keepOnly(emptySet())
        assertFalse(hidden.exists())
    }

    @Test
    fun `a refused name keeps the download unless nothing would find it again`() {
        val tree = tree()
        val (folder, doc) = move(tree)
        card.changeName = { it.replace(".cue", ".cue.bin") }
        assertEquals(Problem.NAME_REFUSED, problem { tree.place(folder, doc, "a.cue") })
        assertEquals(setOf("psx/$name"), device.files().keys)

        card.changeName = { "$it.bin" }
        assertEquals(Problem.NAME_REFUSED, problem { tree.place(folder, tree.child(folder, name)!!, "a.cue") })
        assertEquals(emptySet<String>(), device.files().keys)
    }

    @Test
    fun `a card that is out or closed does not look like a lost download`() {
        val tree = tree()
        load(tree)
        val folder = tree.folder("psx")
        val flags = Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION
        val resolver = device.context.contentResolver

        fun assertOut(problem: Problem) {
            assertEquals(problem, problem { staging.find(tree, name) })
            assertEquals(problem, problem { staging.movable(tree, sha256) })
            assertEquals(problem, problem { staging.give(tree, name, folder) })
            assertEquals(problem, problem { part(tree) })
            // The other storages can still be used.
            assertEquals(null, staging.checked(sha256))
            assertEquals(0, staging.size())
            staging.drop(setOf(sha256))
            staging.keepOnly(emptySet())
        }

        card.gone = true
        assertOut(Problem.FOLDER_GONE)
        card.gone = false
        card.denied = true
        resolver.releasePersistableUriPermission(tree.uri, flags)
        assertOut(Problem.FOLDER_PERMISSION)
        card.denied = false
        resolver.takePersistableUriPermission(tree.uri, flags)
        assertEquals(name, staging.find(tree, name)?.name)
    }

    @Test
    fun `taking a download back when the hidden folder has it too`() {
        val tree = tree()
        // Without power in the middle of a move either of the two can be the empty one.
        val (folder, doc) = move(tree)
        File(hidden, name).writeBytes(ByteArray(0))
        assertTrue(staging.takeBack(tree, folder, doc, name))
        assertEquals(sha256, sha256(File(hidden, name).readBytes()))
        assertEquals(emptySet<String>(), device.files().keys)

        File(device.roms, "psx/$name").writeBytes(ByteArray(0))
        tree.reread(folder)
        assertFalse(staging.takeBack(tree, folder, tree.child(folder, name)!!, name))
        assertEquals(sha256, sha256(File(hidden, name).readBytes()))
    }

    @Test
    fun `a download is read again only when it has another time`() {
        val tree = tree()
        val (folder, doc) = move(tree)
        tree.place(folder, doc, "a.cue")
        assertTrue(staging.takeBack(tree, folder, tree.child(folder, "a.cue")!!, name))
        var read = 0
        fun isIntact() = staging.isIntact(tree, staging.find(tree, name)!!, sha256, 5_000) { read += it }

        // FAT gives back a time that is up to two seconds older.
        val file = File(hidden, name)
        val time = file.lastModified()
        assertTrue(file.setLastModified(time - 1_900) && isIntact())
        assertEquals(0, read)

        assertTrue(file.setLastModified(time + 60_000))
        repeat(2) { assertTrue(isIntact()) }
        assertEquals(5_000, read)

        file.writeBytes(ByteArray(5_000))
        assertTrue(file.setLastModified(time + 120_000))
        assertFalse(isIntact())
    }

    @Test
    fun `a whole card can be the picked folder`() {
        device.graph.settings.baseTree = TestStorage.pick(device.context, "", Volumes.STORAGE_PROVIDER)
        load(tree())
        val folder = File(device.roms.parentFile, Staging.FOLDER)
        assertEquals(listOf(name), folder.list()!!.toList())
        assertEquals(5_000, staging.checked(sha256)!!.size)
        staging.keepOnly(emptySet())
        assertFalse(folder.exists())
    }

    @Test
    fun `measuring a storage leaves nothing behind`() {
        load(tree())
        val before = device.staged()
        val sizes = setOf(8 shl 10, 256 shl 10, 1 shl 20, 4 shl 20)
        for (tree in listOf(tree(), null)) {
            val speeds = Benchmark(staging, StopSignal(), size = 5_000_000).run(tree)
            assertEquals(sizes, speeds.keys)
            assertTrue(speeds.values.all { it > 0 })
            assertEquals(before, device.staged())
        }
        assertEquals(8, card.changes.count { it == "write .retroarr-${"0".repeat(64)}.part" })

        // What a killed app leaves is no obstacle, and neither a stop nor a full card leaves more.
        staging.newTest(tree())
        val stop = StopSignal().also { it.stop(StopSignal.Reason.CANCELLED) }
        assertThrows(StoppedException::class.java) { Benchmark(staging, stop).run(tree()) }
        assertEquals(before, device.staged())
        card.full = true
        assertEquals(Problem.NO_SPACE, problem { Benchmark(staging, StopSignal()).run(tree()) })
        assertEquals(before, device.staged())
    }
}
