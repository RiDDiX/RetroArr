package app.retroarr.sync

import app.retroarr.sync.files.Volumes
import app.retroarr.sync.store.QueueStatus.INSTALLED
import app.retroarr.sync.store.QueueStatus.PRESENT
import app.retroarr.sync.store.RunState
import app.retroarr.sync.sync.Work
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import java.io.File

/**
 * Ends the process at every point of a publication: before and after each change of the card, in the middle of each
 * file and at each step of the journal. The next start has to find its way from there. All of it once where downloads
 * are moved into place and once where they are copied.
 */
@RunWith(RobolectricTestRunner::class)
class KillTest {
    private class Killed : Error()

    /** Lets [survive] events pass and kills at the next one. */
    private class Killer(private val device: TestDevice, private val survive: Int) {
        private var events = 0
        private val earlier = device.card.changes.size

        fun arm() {
            device.card.before = { check(); event() }
            device.card.after = { event(); check() }
        }

        fun disarm() {
            device.card.before = {}
            device.card.after = {}
        }

        fun event() {
            if (events++ >= survive) throw Killed()
        }

        /** An unfinished file is no longer than what was written, but it can be shorter. */
        fun eventWhileWriting() = try {
            event()
        } catch (e: Killed) {
            // Elsewhere nothing on the card is being written: the app loads into its own folder, or a move comes next.
            val last = device.card.changes.drop(earlier).lastOrNull()?.takeIf { it.startsWith("write ") } ?: throw e
            val files = File(device.roms, "psx/Racer").listFiles().orEmpty().toList() + device.staged()
            files.single { "write ${it.name}" == last }.let { it.writeBytes(it.readBytes().copyOf(it.length().toInt() / 2)) }
            throw e
        }

        /** Whenever an emulator can see the entry point, all files belong to the same version. */
        private fun check() {
            val folder = File(device.roms, "psx/Racer")
            if (!File(folder, "Racer.cue").exists()) return
            val tracks = listOf("Racer (Track 1).bin", "Racer (Track 2).bin").map {
                File(folder, it).takeIf(File::exists)?.readBytes()?.let(::sha256)
            }
            assertTrue(listOf("1", "2", SAME_CUE).any { version -> files(version).dropLast(1).map { it.sha256 } == tracks })
        }
    }

    /** The number of points for each of the two ways. */
    private fun everywhere(
        update: String?, canRename: Boolean, killInRecovery: Boolean = false, journal: Boolean = false,
    ): List<Int> = listOf(Volumes.STORAGE_PROVIDER, TestStorage.AUTHORITY).map { authority ->
        var point = 0
        while (true) {
            val killed = TestDevice(authority).open().use { device ->
                val case = Case(device, update, canRename)
                case.run(point, killInRecovery, journal).also {
                    val isMoved = device.card.changes.any { it.startsWith("move ") }
                    assertEquals("$point", canRename && authority == Volumes.STORAGE_PROVIDER, isMoved)
                }
            }
            if (!killed) break
            point++
        }
        point
    }

    /** Goes from the first version to [update], or installs the first one. */
    private class Case(private val device: TestDevice, update: String?, canRename: Boolean) {
        private val game = TestGame(1, "Racer", "psx", *files("1").toTypedArray())
        private val old: Map<String, String>
        private val new: Map<String, String>

        init {
            device.card.canRename = canRename
            device.server.games += game
            device.put("psx/Racer/Racer.srm", content("save"))
            device.put("psx/Racer.cue", content("not from here"))
            if (update != null) {
                device.sync()
                game.files = files(update)
                device.refresh()
                device.graph.queue.confirm(game.setId, device.game("Racer").plan!!.replaceToken)
            } else {
                device.refresh()
            }
            old = device.files()
            new = old + game.files.associate { "psx/${it.path}" to it.sha256 }
            device.choose()
        }

        /** False when the run was over before [point]. */
        fun run(point: Int, killInRecovery: Boolean, journal: Boolean): Boolean {
            val killed = if (journal) killAtStep(point) else killAtEvent(point)
            device.restart()
            if (killInRecovery) recoverInSmallSteps()

            // The start of the app settles it, without a server.
            assertEquals("$point", emptyMap<String, Any>(), recover())
            val files = device.files()
            assertTrue("$point ${files.keys}", files == old || files == new)
            val installed = device.graph.localFiles.installed().find { it.setId == game.setId }
            assertEquals("$point", files == new, installed?.version == game.json().getString("version"))

            val status = if (killed) device.run()["Racer"]!!.status else device.graph.queue.entries().single().status
            assertTrue("$point $status", status in setOf(INSTALLED, PRESENT))
            assertEquals("$point", new, device.files())
            assertEquals(1, device.graph.localFiles.installed().size)
            assertEquals(0, device.graph.journal.open().size)
            assertEquals("$point", emptyList<File>(), device.staged())
            return killed
        }

        private fun recover() = device.graph.run { publisher(targets(), StopSignal()).recover() }

        private fun killAtEvent(point: Int): Boolean {
            val killer = Killer(device, point)
            killer.arm()
            return try {
                device.run { if (it.work in setOf(Work.LOADING, Work.COPYING) && it.done > 0) killer.eventWhileWriting() }
                false
            } catch (e: Killed) {
                true
            } finally {
                killer.disarm()
            }
        }

        private fun recoverInSmallSteps() {
            repeat(50) {
                val killer = Killer(device, 4)
                killer.arm()
                try {
                    recover()
                    return
                } catch (e: Killed) {
                    device.restart()
                } finally {
                    killer.disarm()
                }
            }
            throw AssertionError("No progress")
        }

        /** The database refuses the step number [point] and all after it, so nothing else happens either. */
        private fun killAtStep(point: Int): Boolean {
            val database = device.graph.database
            database.change("CREATE TABLE steps (id INTEGER PRIMARY KEY)")
            val events = listOf("INSERT ON publication", "UPDATE ON publication", "DELETE ON publication", "UPDATE ON publication_file")
            events.forEachIndexed { i, event ->
                database.change(
                    """CREATE TRIGGER step_$i BEFORE $event BEGIN
                        SELECT RAISE(ABORT, 'killed') WHERE (SELECT COUNT(*) FROM steps) >= $point;
                        INSERT INTO steps (id) VALUES (NULL);
                    END""",
                )
            }
            device.run()
            events.indices.forEach { database.change("DROP TRIGGER step_$it") }
            database.change("DROP TABLE steps")
            return device.runState == RunState.INTERRUPTED
        }
    }

    @Test
    fun `new game`() = assertBetween(20, 40, everywhere(update = null, canRename = true))

    @Test
    fun `new version`() = assertBetween(20, 60, everywhere(update = "2", canRename = true))

    @Test
    fun `new game where nothing can be renamed`() =
        assertBetween(15, 60, everywhere(update = null, canRename = false))

    @Test
    fun `new version where nothing can be renamed`() =
        assertBetween(20, 60, everywhere(update = "2", canRename = false))

    @Test
    fun `new version with the same entry point`() {
        for (canRename in listOf(false, true)) assertBetween(20, 80, everywhere(SAME_CUE, canRename))
    }

    @Test
    fun `again and again while it finds its way`() {
        for (update in listOf(null, "2", SAME_CUE)) {
            for (canRename in listOf(false, true)) everywhere(update, canRename, killInRecovery = true)
        }
    }

    @Test
    fun `at every step of the journal`() {
        for (update in listOf(null, "2", SAME_CUE)) {
            for (canRename in listOf(false, true)) {
                assertBetween(5, 40, everywhere(update, canRename, journal = true))
            }
        }
    }

    private fun assertBetween(low: Int, high: Int, points: List<Int>) =
        assertTrue("$points", points.all { it in low..high })

    private companion object {
        const val SAME_CUE = "same cue"

        /** Either the second track is the same as in the first version or the entry point. */
        fun files(version: String) = listOf(
            TestFile("Racer/Racer (Track 1).bin", content("track 1 of $version", 4_000)),
            TestFile("Racer/Racer (Track 2).bin", content(if (version == SAME_CUE) "another track 2" else "track 2", 3_000)),
            TestFile("Racer/Racer.cue", content(if (version == SAME_CUE) "cue 1" else "cue $version", 500)),
        )
    }
}
