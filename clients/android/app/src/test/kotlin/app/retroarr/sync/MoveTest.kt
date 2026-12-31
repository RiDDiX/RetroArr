package app.retroarr.sync

import android.os.Looper
import app.retroarr.sync.files.Staging
import app.retroarr.sync.files.Volumes
import app.retroarr.sync.store.Phase
import app.retroarr.sync.store.PlatformFolder
import app.retroarr.sync.store.QueueStatus.FAILED
import app.retroarr.sync.store.QueueStatus.INSTALLED
import app.retroarr.sync.store.QueueStatus.PRESENT
import app.retroarr.sync.store.QueueStatus.SKIPPED
import app.retroarr.sync.store.QueueStatus.WAITING
import app.retroarr.sync.store.RunState
import app.retroarr.sync.sync.GameState
import app.retroarr.sync.sync.Work
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.Shadows.shadowOf
import java.io.File
import java.io.FileNotFoundException
import java.util.concurrent.TimeUnit

/** Android's own storages take a download from the hidden folder on the card into the game's folder without a copy. */
@RunWith(RobolectricTestRunner::class)
class MoveTest {
    @get:Rule
    val device = TestDevice(Volumes.STORAGE_PROVIDER)

    private class Killed : Error()

    private val server get() = device.server
    private val card get() = device.card
    private val a = TestFile("Racer/a.bin", content("a", 5_000))
    private val b = TestFile("Racer/b.bin", content("b", 4_000))
    private val cue = TestFile("Racer/c.cue", content("cue", 700))
    private val hidden get() = File(device.roms, Staging.FOLDER)

    private fun nameOf(file: TestFile) = ".retroarr-${file.sha256}.new"

    private fun expected(vararg files: TestFile) = files.associate { "psx/${it.path}" to it.sha256 }

    private fun prepare(vararg files: TestFile = arrayOf(a, b, cue)) {
        server.games += TestGame(1, "Racer", "psx", *files)
        device.refresh()
        device.choose()
    }

    private fun changes(kind: String) = card.changes.filter { it.startsWith("$kind ") }

    private fun recover() = device.graph.run { publisher(targets(), StopSignal()).recover() }

    /**
     * Does [action] at event number [point] of the card, counted from the first one that [isStart]. False when the run was
     * over before.
     */
    private fun runUntil(
        point: Int, isStart: (String) -> Boolean, stop: StopSignal = TestStop(), action: () -> Unit = { throw Killed() },
    ): Boolean {
        var events = 0
        var isCounting = false
        val event = { change: String ->
            isCounting = isCounting || isStart(change)
            if (isCounting && events++ == point) action()
        }
        card.before = event
        card.after = event
        try {
            device.run(stop)
        } catch (e: Killed) {
            // The next start has to go on from here.
        } finally {
            card.before = {}
            card.after = {}
        }
        return events > point
    }

    /** Ends the process when all downloads are complete and none has left the hidden folder. */
    private fun killAfterLoading() {
        assertTrue(runUntil(1, { it.endsWith(" > ${nameOf(cue)}") }))
        device.restart()
    }

    private val newer = listOf(a, b, cue).map { TestFile(it.path, content("${it.path} 2", it.bytes.size + 10)) }.toTypedArray()

    /** The first version is installed, and the user agreed to replace it with [newer]. */
    private fun prepareUpdate() {
        prepare()
        device.run()
        server.games.single().files = newer.toList()
        device.refresh()
        device.graph.queue.confirm(server.games.single().setId, device.game("Racer").plan!!.replaceToken)
        device.choose()
    }

    private fun startAnew() {
        device.close()
        device.open()
    }

    private fun assertWorksAgain(requests: Int = 3) {
        device.choose()
        assertEquals(INSTALLED, device.run()["Racer"]!!.status)
        assertEquals(expected(a, b, cue), device.files())
        assertEquals(emptyList<File>(), device.staged())
        assertEquals(requests, server.fileRequests.size)
    }

    @Test
    fun `each file is written once and then only moved`() {
        prepare()
        assertEquals(INSTALLED, device.run()["Racer"]!!.status)
        assertEquals(expected(a, b, cue), device.files())
        assertEquals(emptyList<File>(), device.staged())
        assertEquals(listOf(a, b, cue).map { "write .retroarr-${it.sha256}.part" }, changes("write"))
        assertEquals(listOf(a, b, cue).map { "move ${nameOf(it)}" }, changes("move"))
        assertEquals(0, card.reads)
        assertTrue(device.graph.settings.lastTransfer!!.endsWith("moved 3 of 3 files"))
        // Nothing is visible before all is on the card, and the entry point comes last.
        val names = changes("rename").map { it.substringAfter(" > ") }
        assertEquals(listOf(a, b, cue).map(::nameOf) + listOf("a.bin", "b.bin", "c.cue"), names)
    }

    @Test
    fun `what an earlier process has loaded is read once`() {
        prepare()
        killAfterLoading()
        assertWorksAgain()
        // One is opened a second time to ask how much is free there.
        assertTrue("${card.reads}", card.reads in 3..4)
        assertEquals(3, changes("write").size)
    }

    @Test
    fun `only the last use of a shared file moves it`() {
        val same = content("same", 3_000)
        val one = TestGame(1, "One", "psx", TestFile("One/x.bin", same))
        val two = TestGame(2, "Two", "psx", TestFile("Two/y.bin", same), TestFile("Two/z.bin", same))
        server.games += listOf(one, two)
        assertEquals(setOf(INSTALLED), device.sync().statuses.values.toSet())
        assertEquals(expected(*(one.files + two.files).toTypedArray()), device.files())
        assertEquals(1, server.fileRequests.size)
        assertEquals(1, changes("move").size)
        assertEquals(emptyList<File>(), device.staged())
    }

    @Test
    fun `a file shared with a game in another picked folder is loaded once`() {
        val same = content("same", 3_000)
        val other = File(device.roms.parentFile, "Other").also { it.mkdirs() }
        device.graph.platformFolders.set(
            "gba", PlatformFolder(TestStorage.pick(device.context, "Other", Volumes.STORAGE_PROVIDER), ""),
        )
        server.games += TestGame(1, "One", "psx", TestFile("one.bin", same))
        server.games += TestGame(2, "Two", "gba", TestFile("two.bin", same))
        assertEquals(setOf(INSTALLED), device.sync().statuses.values.toSet())
        assertEquals(1, server.fileRequests.size)
        assertEquals(mapOf("psx/one.bin" to sha256(same)), device.files())
        assertEquals(mapOf("two.bin" to sha256(same)), other.walk().filter { it.isFile }.associate { it.name to sha256(it.readBytes()) })
        assertEquals(emptyList<File>(), device.staged())
    }

    @Test
    fun `without the flag for moving everything is copied`() {
        card.canMove = false
        prepare()
        assertWorksAgain()
        assertEquals(emptyList<String>(), changes("move") + changes("write").filter { it.endsWith(".part") })
    }

    @Test
    fun `an entry point that stays the same is copied and comes last`() {
        val game = TestGame(1, "Racer", "psx", a, b, cue)
        server.games += game
        device.sync()
        val newer = TestFile(a.path, content("a 2", 6_000))
        game.files = listOf(newer, b, cue)
        device.refresh()
        device.graph.queue.confirm(game.setId, device.game("Racer").plan!!.replaceToken)
        device.choose()
        card.changes.clear()
        assertEquals(INSTALLED, device.run()["Racer"]!!.status)
        assertEquals(expected(newer, b, cue), device.files())
        assertEquals(emptyList<File>(), device.staged())
        assertEquals(4, server.fileRequests.size)
        assertEquals(listOf("move ${nameOf(newer)}"), changes("move"))
        assertEquals(2, changes("write").size)
        assertEquals("c.cue", changes("rename").last().substringAfter(" > "))
    }

    @Test
    fun `no kill after the download costs another one`() {
        val twin = TestFile("Racer/b again.bin", b.bytes)
        var point = 0
        while (true) {
            prepare(a, b, twin, cue)
            val isKilled = runUntil(point, { it.endsWith(" > ${nameOf(cue)}") })
            device.restart()
            assertTrue("$point", device.run()["Racer"]!!.status in setOf(INSTALLED, PRESENT))
            assertEquals("$point", 3, server.fileRequests.size)
            assertEquals("$point", expected(a, b, twin, cue), device.files())
            assertEquals("$point", emptyList<File>(), device.staged())
            if (!isKilled) break
            point++
            startAnew()
        }
        assertTrue("$point", point in 15..40)
    }

    @Test
    fun `no pause after the download costs another one`() {
        var point = 0
        while (true) {
            prepare()
            val stop = TestStop()
            val isPaused = runUntil(point, { it.endsWith(" > ${nameOf(cue)}") }, stop) { stop.stop(StopSignal.Reason.PAUSED) }
            assertTrue("$point ${device.files().keys}", device.files() in setOf(emptyMap(), expected(a, b, cue)))
            assertEquals("$point", 0, device.graph.journal.open().size)
            device.run()
            assertEquals("$point", expected(a, b, cue), device.files())
            assertEquals("$point", emptyList<File>(), device.staged())
            assertEquals("$point", 3, server.fileRequests.size)
            if (!isPaused) break
            point++
            startAnew()
        }
        assertTrue("$point", point in 10..40)
    }

    @Test
    fun `an undo gives the downloads back, also when it is killed`() {
        val mine = TestFile(cue.path, content("mine"))
        var point = 0
        var strays = 0
        while (true) {
            prepare()
            val isKilled = runUntil(point, { change ->
                change.endsWith(" > c.cue").also { if (it) device.put("psx/${mine.path}", mine.bytes) }
            })
            device.restart()
            recover()
            // Killed right after the card chose another name, nobody knows any more whose file this is.
            val isStray = File(device.roms, "psx/Racer/c (1).cue").delete()
            if (isStray) strays++
            assertEquals("$point", expected(mine), device.files())
            assertEquals("$point", 0, device.graph.journal.open().size)

            assertTrue(File(device.roms, "psx/${mine.path}").delete())
            assertWorksAgain(requests = if (isStray) 4 else 3)
            if (!isKilled) break
            point++
            startAnew()
        }
        assertTrue("$point", point in 10..30)
        assertTrue("$strays", strays <= 2)
    }

    @Test
    fun `a name taken at the last moment keeps the downloads`() {
        prepare()
        val mine = content("somebody else")
        card.before = { if (it.endsWith(" > c.cue")) device.put("psx/Racer/C.CUE", mine) }
        val result = device.run()["Racer"]!!
        card.before = {}
        assertEquals(SKIPPED to Problem.FOREIGN_FILE, result.status to result.problem)
        assertEquals(mapOf("psx/Racer/C.CUE" to sha256(mine)), device.files())
        assertEquals(listOf(a, b, cue).map(::nameOf).toSet(), device.staged().map { it.name }.toSet())

        assertTrue(File(device.roms, "psx/Racer/C.CUE").delete())
        assertWorksAgain()
    }

    @Test
    fun `a name the card changes does not cost a download each time`() {
        prepare()
        card.changeName = { it.replace(".cue", ".cue.bin") }
        repeat(2) {
            device.choose()
            assertEquals(Problem.NAME_REFUSED, device.run()["Racer"]!!.problem)
            assertEquals(emptyMap<String, String>(), device.files())
        }
        card.changeName = { it }
        assertWorksAgain()
    }

    @Test
    fun `a download changed between two starts is not used`() {
        for (changed in listOf(content("changed", 5_000), content("a", 5_000).copyOf(2_000), ByteArray(0))) {
            prepare()
            killAfterLoading()
            File(hidden, nameOf(a)).writeBytes(changed)
            device.run()
            assertTrue(device.files()["psx/${a.path}"] in setOf(null, a.sha256))
            device.sync()
            assertEquals(expected(a, b, cue), device.files())
            assertEquals(emptyList<File>(), device.staged())
            assertEquals(4, server.fileRequests.size)
            startAnew()
        }
    }

    @Test
    fun `a rename that is cut off by a power loss leaves the part to go on with`() {
        prepare()
        killAfterLoading()
        assertTrue(File(hidden, nameOf(a)).renameTo(File(hidden, ".retroarr-${a.sha256}.part")))
        assertTrue(File(hidden, nameOf(a)).createNewFile())
        assertEquals(Problem.READ_BACK, device.run()["Racer"]!!.problem)
        assertWorksAgain()
    }

    @Test
    fun `a card that keeps less than it was given is noticed`() {
        prepare()
        card.after = { if (it.endsWith(" > ${nameOf(a)}")) File(hidden, nameOf(a)).run { writeBytes(readBytes().copyOf(2_000)) } }
        val result = device.run()["Racer"]!!
        card.after = {}
        assertEquals(FAILED to Problem.READ_BACK, result.status to result.problem)
        assertEquals(emptyMap<String, String>(), device.files())
        assertWorksAgain(requests = 4)
    }

    /** What a card without power can make of the last changes, before and after the journal has the game as installed. */
    @Test
    fun `lost and halved moves`() {
        fun File.become(target: File) = assertTrue(renameTo(target))
        val name = nameOf(a)
        val states = mapOf<String, (File) -> Unit>(
            "move and rename lost" to { File(it, "a.bin").become(File(hidden, name)) },
            "rename lost" to { File(it, "a.bin").become(File(it, name)) },
            "in both folders, empty in the game's" to {
                File(it, "a.bin").become(File(hidden, name))
                File(it, name).createNewFile()
            },
            "in both folders, empty in the hidden one" to {
                File(it, "a.bin").become(File(it, name))
                File(hidden, name).createNewFile()
            },
            "a copy left in the hidden folder" to { File(it, "a.bin").copyTo(File(hidden, name)) },
            "an empty file left in the hidden folder" to { File(hidden, name).createNewFile() },
            "under both names, the final one empty" to {
                File(it, "a.bin").become(File(it, name))
                File(it, "a.bin").createNewFile()
            },
            "under both names, the temporary one empty" to { File(it, name).createNewFile() },
            "in both folders, the final one empty" to {
                File(it, "a.bin").become(File(hidden, name))
                File(it, "a.bin").createNewFile()
            },
        )
        val ends = mapOf(
            Phase.SWAPPING to "BEFORE UPDATE ON publication WHEN NEW.phase = '${Phase.TIDYING}'",
            Phase.TIDYING to "BEFORE DELETE ON publication",
        )
        for ((phase, event) in ends) for ((state, change) in states) {
            val case = "$phase, $state"
            prepare()
            val database = device.graph.database
            database.change("CREATE TRIGGER kill $event BEGIN SELECT RAISE(ABORT, 'killed'); END")
            device.run()
            database.change("DROP TRIGGER kill")
            assertEquals(phase, device.graph.journal.open().single().phase)
            change(File(device.roms, "psx/Racer"))

            device.restart()
            assertEquals(case, emptyMap<Any, Any>(), recover())
            assertEquals(case, expected(a, b, cue), device.files())
            assertEquals(case, emptyList<File>(), device.staged())
            assertEquals(case, 0, device.graph.journal.open().size)
            assertEquals(case, GameState.PRESENT, device.game("Racer").state)
            startAnew()
        }
    }

    @Test
    fun `a download that went bad does not replace the old game`() {
        val (first, second) = newer
        val states = mapOf<String, () -> File>(
            "still in the hidden folder" to { File(hidden, nameOf(second)) },
            "moved" to { File(device.roms, "psx/Racer/${nameOf(first)}") },
        )
        for ((state, file) in states) for (size in listOf(null, 0)) {
            val case = "$state, $size"
            prepareUpdate()
            assertTrue(runUntil(1, { it == "move ${nameOf(first)}" }))
            device.restart()
            file().run { writeBytes(ByteArray(size ?: length().toInt())) }
            assertEquals(case, 1, recover().size)
            assertEquals(case, expected(a, b, cue), device.files())
            assertEquals(case, 0, device.graph.journal.open().size)

            assertEquals(case, INSTALLED, device.run()["Racer"]!!.status)
            assertEquals(case, expected(*newer), device.files())
            assertEquals(case, 7, server.fileRequests.size)
            startAnew()
        }
    }

    @Test
    fun `lost moves while tidying cost neither the new nor the old game`() {
        for (isDeleted in listOf(false, true)) {
            prepareUpdate()
            assertTrue(runUntil(0, { it.startsWith("delete .retroarr-") && it.endsWith(".old") }))
            device.restart()
            assertEquals(Phase.TIDYING, device.graph.journal.open().single().phase)
            hidden.mkdir()
            for (file in newer) assertTrue(File(device.roms, "psx/${file.path}").renameTo(File(hidden, nameOf(file))))
            // What the button in the settings does, or the user himself.
            if (isDeleted) hidden.deleteRecursively() else device.graph.staging.keepOnly(device.graph.journal.neededDownloads())
            assertEquals(emptyMap<Any, Any>(), recover())
            assertEquals(if (isDeleted) expected(a, b, cue) else expected(*newer), device.files())
            assertEquals(0, device.graph.journal.open().size)
            assertEquals(emptyList<File>(), device.staged())
            startAnew()
        }
    }

    @Test
    fun `a final name that is empty after a power loss costs neither the new nor the old game`() {
        val points = mapOf<Phase, (String) -> Boolean>(
            Phase.SWAPPING to { it.endsWith(" > c.cue") },
            Phase.TIDYING to { it.startsWith("delete .retroarr-") && it.endsWith(".old") },
        )
        for ((phase, isStart) in points) {
            prepareUpdate()
            assertTrue(runUntil(0, isStart))
            device.restart()
            assertEquals(phase, device.graph.journal.open().single().phase)
            val (first) = newer
            hidden.mkdir()
            val named = File(device.roms, "psx/${first.path}")
            assertTrue(named.renameTo(File(hidden, nameOf(first))) && named.createNewFile())
            assertEquals("$phase", emptyMap<Any, Any>(), recover())
            assertEquals("$phase", expected(*newer), device.files())
            assertEquals("$phase", emptyList<File>(), device.staged())
            startAnew()
        }
    }

    @Test
    fun `an undo that is cut off by a power loss brings the old file back`() {
        for (isNameEmpty in listOf(true, false)) {
            prepareUpdate()
            val mine = File(device.roms, "psx/${cue.path}")
            card.before = { if (it.endsWith(" > c.cue")) mine.writeBytes(content("mine")) }
            card.after = { if (".old > a.bin" in it) throw Killed() }
            try {
                device.run()
            } catch (e: Killed) {
                // The next start has to go on from here.
            }
            card.before = {}
            card.after = {}
            device.restart()
            val publication = device.graph.journal.open().single()
            assertEquals(Phase.UNDOING, publication.phase)
            val named = File(device.roms, "psx/${a.path}")
            val aside = File(named.parentFile, publication.files.single { it.name == "a.bin" }.asideName!!)
            if (isNameEmpty) assertTrue(named.renameTo(aside) && named.createNewFile()) else assertTrue(aside.createNewFile())
            assertEquals(emptyMap<Any, Any>(), recover())
            assertEquals("$isNameEmpty", a.sha256, device.files()["psx/${a.path}"])
            val names = named.parentFile!!.list()!!.toList()
            assertTrue("$names", names.none { it.startsWith("a (") || it.startsWith(".retroarr-") })
            startAnew()
        }
    }

    /** The first version is installed, and only its first file changes. */
    private fun prepareSameCue() {
        prepare()
        device.run()
        server.games.single().files = listOf(newer[0], b, cue)
        device.refresh()
        device.graph.queue.confirm(server.games.single().setId, device.game("Racer").plan!!.replaceToken)
        device.choose()
    }

    @Test
    fun `an undo that is killed keeps an entry point that stays the same`() {
        for (isHalved in listOf(false, true)) {
            prepareSameCue()
            card.after = {
                // The new file vanishes when all are in place.
                if (it.endsWith(" > c.cue") && ".new" in it) assertTrue(File(device.roms, "psx/${a.path}").delete())
                if (".old > c.cue" in it) throw Killed()
            }
            try {
                device.run()
            } catch (e: Killed) {
                // The next start has to go on from here.
            }
            card.after = {}
            device.restart()
            val publication = device.graph.journal.open().single()
            assertEquals(Phase.UNDOING, publication.phase)
            val aside = publication.files.single { it.name == "c.cue" }.asideName!!
            if (isHalved) assertTrue(File(device.roms, "psx/Racer/$aside").createNewFile())
            assertEquals(emptyMap<Any, Any>(), recover())
            assertEquals("$isHalved", expected(a, b, cue), device.files())
            startAnew()
        }
    }

    /** Both changes of a file halved, or that of the old one. Either version may stay. */
    @Test
    fun `halved changes never cost both versions`() {
        fun File.become(target: File) = assertTrue(renameTo(target))
        val points = mapOf<String, (String) -> Boolean>(
            "aside" to { it.endsWith(" > a.bin") },
            "placing" to { it.endsWith(" > c.cue") },
            "tidying" to { it.startsWith("delete .retroarr-") && it.endsWith(".old") },
        )
        val states = mapOf<String, (File, File, File) -> Unit>(
            "three names, the hidden one good" to { named, temp, _ ->
                if (named.exists()) named.become(File(hidden, temp.name)) else temp.become(File(hidden, temp.name))
                named.createNewFile()
                temp.createNewFile()
            },
            "only the old one good" to { named, temp, _ ->
                temp.delete()
                named.writeBytes(ByteArray(0))
            },
            "old one halved, its name empty" to { named, temp, _ ->
                if (named.exists()) named.become(temp)
                named.createNewFile()
            },
            "old one halved, empty aside" to { named, temp, aside ->
                if (named.exists()) named.become(temp)
                aside.become(named)
                aside.createNewFile()
            },
        )
        for (isSameCue in listOf(false, true)) for ((point, start) in points) for ((state, change) in states) {
            val case = "$isSameCue, $point, $state"
            if (isSameCue) prepareSameCue() else prepareUpdate()
            assertTrue(case, runUntil(0, start))
            device.restart()
            hidden.mkdir()
            // The entry point is copied when it stays the same, so there the first file has the hidden copy.
            val file = device.graph.journal.open().single().files.first()
            val folder = File(device.roms, "psx/Racer")
            val aside = File(folder, file.asideName!!)
            if (!aside.exists()) File(folder, file.name).become(aside)
            change(File(folder, file.name), File(folder, file.tempName), aside)
            recover()
            val updated = if (isSameCue) expected(newer[0], b, cue) else expected(*newer)
            val files = device.files()
            if (point == "tidying" && state in setOf("only the old one good", "old one halved, empty aside")) {
                // The new one is lost, or the old one could just as well be a file of the user. The next sync loads it.
                assertEquals(case, updated + expected(a), files)
                device.choose()
                // The consent to the update still counts when exactly the same is to be replaced.
                if (device.run()["Racer"]!!.problem == Problem.NOT_CONFIRMED) {
                    device.graph.queue.confirm(server.games.single().setId, device.game("Racer").plan!!.replaceToken)
                    device.choose()
                    assertEquals(case, INSTALLED, device.run()["Racer"]!!.status)
                }
                assertEquals(case, updated, device.files())
            } else {
                assertTrue("$case ${files.keys}", files == expected(a, b, cue) || files == updated)
            }
            assertEquals(case, 0, device.graph.journal.open().size)
            startAnew()
        }
    }

    @Test
    fun `a new file that is empty is not taken for half of a rename`() {
        prepare()
        device.run()
        val empty = TestFile(a.path, ByteArray(0))
        server.games.single().files = listOf(empty, newer[1], newer[2])
        device.refresh()
        device.graph.queue.confirm(server.games.single().setId, device.game("Racer").plan!!.replaceToken)
        device.choose()
        assertTrue(runUntil(0, { it.endsWith(" > c.cue") }))
        device.restart()
        // Both renames are lost.
        val file = device.graph.journal.open().single().files.first()
        val folder = File(device.roms, "psx/Racer")
        assertTrue(File(folder, "a.bin").renameTo(File(folder, file.tempName)))
        assertTrue(File(folder, file.asideName!!).renameTo(File(folder, "a.bin")))
        assertEquals(emptyMap<Any, Any>(), recover())
        assertEquals(expected(empty, newer[1], newer[2]), device.files())
    }

    @Test
    fun `no old file steps aside before all new ones are there`() {
        prepareUpdate()
        card.changes.clear()
        assertEquals(INSTALLED, device.run()["Racer"]!!.status)
        val lastMove = card.changes.indexOfLast { it.startsWith("move ") }
        assertTrue(lastMove in 0 until card.changes.indexOfFirst { it.startsWith("rename ") && it.endsWith(".old") })
    }

    @Test
    fun `a leftover in the game's folder is not taken for the download`() {
        device.put("psx/Racer/${nameOf(a)}", ByteArray(a.bytes.size))
        prepare()
        assertEquals(INSTALLED, device.run()["Racer"]!!.status)
        assertEquals(expected(a, b, cue), device.files())
    }

    @Test
    fun `a pause while files are moved costs no reading`() {
        prepare()
        val stop = TestStop()
        assertTrue(runUntil(0, { it == "move ${nameOf(b)}" }, stop) { stop.stop(StopSignal.Reason.PAUSED) })
        assertEquals(RunState.PAUSED, device.runState)
        card.reads = 0
        assertWorksAgain()
        // One is opened to ask how much is free there.
        assertTrue("${card.reads}", card.reads <= 1)
    }

    @Test
    fun `the progress follows the moves`() {
        prepare()
        val seen = mutableListOf<Long>()
        val atMove = mutableListOf<Long>()
        card.before = { if (it.startsWith("move ")) atMove += seen.last() }
        device.run { if (it.work == Work.COPYING) seen += it.done }
        card.before = {}
        assertEquals(listOf(0L, 5_000, 9_000), atMove)
        assertEquals(9_700L, seen.last())

        // Reading what an earlier process left is most of the work, so then that counts.
        startAnew()
        prepare()
        killAfterLoading()
        device.run { if (it.work == Work.COPYING) seen += it.done }
        assertEquals(9_700L, seen.last())
    }

    @Test
    fun `finishing a killed game at the start leaves no hidden folder`() {
        prepare()
        assertTrue(runUntil(1, { it == "move ${nameOf(b)}" }))
        device.restart()
        var isDone = false
        device.graph.control.settle { isDone = true }
        val end = System.nanoTime() + TimeUnit.SECONDS.toNanos(20)
        while (!isDone) {
            assertTrue(System.nanoTime() < end)
            shadowOf(Looper.getMainLooper()).idle()
            Thread.sleep(5)
        }
        assertEquals(expected(a, b, cue), device.files())
        assertTrue(!hidden.exists())
    }

    @Test
    fun `a card that is taken out while files are moved`() {
        val moves = mapOf<String, () -> Unit>(
            "before" to { card.before = { if (it == "move ${nameOf(b)}") { card.gone = true; throw FileNotFoundException() } } },
            "after" to { card.after = { if (it == "move ${nameOf(b)}") card.gone = true } },
        )
        for ((moment, takeOut) in moves) {
            prepare()
            takeOut()
            assertEquals(moment, Problem.FOLDER_GONE, device.run()["Racer"]!!.problem)
            card.before = {}
            card.after = {}
            assertEquals(moment, 1, device.graph.journal.open().size)

            // Still out at the next start.
            device.restart()
            device.choose()
            assertEquals(moment, Problem.FOLDER_GONE, device.run()["Racer"]!!.problem)
            assertEquals(moment, 1, device.graph.journal.open().size)

            card.gone = false
            device.choose()
            assertEquals(moment, PRESENT, device.run()["Racer"]!!.status)
            assertEquals(moment, expected(a, b, cue), device.files())
            assertEquals(moment, emptyList<File>(), device.staged())
            assertEquals(moment, 3, server.fileRequests.size)
            startAnew()
        }
    }

    @Test
    fun `a card that is taken out before a part is opened`() {
        prepare()
        card.before = { if (it == "write .retroarr-${b.sha256}.part") { card.gone = true; throw FileNotFoundException() } }
        assertEquals(Problem.FOLDER_GONE, device.run()["Racer"]!!.problem)
        card.before = {}
        card.gone = false
        assertWorksAgain()
    }

    @Test
    fun `the downloads of an unfinished game are needed`() {
        prepare()
        assertTrue(runUntil(1, { it == "move ${nameOf(a)}" }))
        device.restart()
        assertTrue(device.graph.journal.open().single().needsDownloads)
        val other = device.put("${Staging.FOLDER}/.retroarr-${"0".repeat(64)}.part", ByteArray(10))
        device.graph.staging.keepOnly(device.graph.journal.neededDownloads())
        assertTrue(!other.exists())
        assertEquals(emptyMap<Any, Any>(), recover())
        assertEquals(expected(a, b, cue), device.files())
    }

    @Test
    fun `other files in the hidden folder stay`() {
        val mine = listOf("notes.txt", "a.bin", ".retroarr-notes.new", "${a.sha256}.txt")
        for (name in mine) device.put("${Staging.FOLDER}/$name", content(name))
        prepare()
        assertEquals(INSTALLED, device.run()["Racer"]!!.status)
        assertEquals(expected(a, b, cue), device.files())
        assertEquals(0, device.graph.staging.size())
        device.graph.staging.keepOnly(emptySet())
        assertEquals(mine.associateWith { sha256(content(it)) }, device.staged().associate { it.name to sha256(it.readBytes()) })
    }

    @Test
    fun `downloads nobody needs any more leave the card`() {
        prepare()
        killAfterLoading()
        assertEquals(9_700, device.graph.staging.size())
        val newer = TestFile(a.path, content("a 2", 6_000))
        server.games.single().files = listOf(newer, b, cue)
        assertEquals(INSTALLED, device.sync()["Racer"]!!.status)
        assertEquals(expected(newer, b, cue), device.files())
        assertEquals(4, server.fileRequests.size)
        assertEquals(emptyList<File>(), device.staged())
        startAnew()

        // What the button in the settings does.
        prepare()
        killAfterLoading()
        device.graph.staging.keepOnly(emptySet())
        assertEquals(emptyList<File>(), device.staged())
        assertWorksAgain(requests = 6)
    }

    @Test
    fun `downloads from before the update go on in the app's folder`() {
        prepare()
        val folder = device.graph.volumes.all().first().staging.also { it.mkdirs() }
        File(folder, "${a.sha256}.part").writeBytes(a.bytes.copyOf(2_000))
        File(folder, b.sha256).writeBytes(b.bytes)
        assertWorksAgain(requests = 2)
        assertEquals(listOf("bytes=2000-", null), server.fileRequests.map { it.headers["Range"] })
        assertEquals(listOf("move ${nameOf(cue)}"), changes("move"))
    }

    @Test
    fun `a part on the card goes on after a pause`() {
        val big = TestFile("Big.bin", content("big", 3_000_000))
        prepare(big)
        val stop = TestStop()
        val results = device.run(stop) { if (it.work == Work.LOADING && it.done > 1_000_000) stop.stop(StopSignal.Reason.PAUSED) }
        assertEquals(WAITING, results["Racer"]!!.status)
        assertEquals(RunState.PAUSED, device.runState)
        assertEquals(emptyMap<String, String>(), device.files())
        val part = File(hidden, ".retroarr-${big.sha256}.part")
        assertEquals(listOf(part), device.staged())
        val size = part.length()
        assertTrue("$size", size > 1_000_000)

        device.restart()
        assertEquals(INSTALLED, device.run()["Racer"]!!.status)
        assertEquals(expected(big), device.files())
        assertEquals(emptyList<File>(), device.staged())
        assertEquals(listOf(null, "bytes=$size-"), server.fileRequests.map { it.headers["Range"] })
    }

    @Test
    fun `a full card`() {
        prepare()
        card.full = true
        val result = device.run()["Racer"]!!
        card.full = false
        assertEquals(FAILED to Problem.NO_SPACE, result.status to result.problem)
        assertEquals(emptyMap<String, String>(), device.files())
        assertEquals(0, device.graph.journal.open().size)
        assertWorksAgain(requests = 4)
    }

    @Test
    fun `a card that is read only is known before anything is loaded`() {
        prepare()
        card.before = { throw IllegalStateException("Failed to touch") }
        assertEquals(Problem.STORAGE_REFUSED, device.run()["Racer"]!!.problem)
        card.before = {}
        assertEquals(0, server.fileRequests.size)
        assertWorksAgain()
    }

    @Test
    fun `folders deleted during a run are made again`() {
        for (id in 1L..6L) server.games += TestGame(id, "Game $id", "gb", TestFile("$id.gb", content("$id")))
        device.refresh()
        device.choose()
        card.after = {
            if (it.endsWith(" > 1.gb")) {
                card.after = {}
                assertTrue(File(device.roms, "gb").deleteRecursively() && hidden.deleteRecursively())
            }
        }
        assertEquals(5, device.run().values.count { it.status == INSTALLED })
        assertEquals((2..6).map { "gb/$it.gb" }.toSet(), device.files().keys)
    }
}
