package app.retroarr.sync

import app.retroarr.sync.TestServer.Companion.brokenOff
import app.retroarr.sync.TestServer.Companion.error
import app.retroarr.sync.files.Staging
import app.retroarr.sync.files.Volumes
import app.retroarr.sync.store.QueueStatus.FAILED
import app.retroarr.sync.store.QueueStatus.INSTALLED
import app.retroarr.sync.store.QueueStatus.PRESENT
import app.retroarr.sync.store.QueueStatus.WAITING
import app.retroarr.sync.store.RunState
import mockwebserver3.MockResponse
import okio.Buffer
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import java.io.File
import java.io.IOException
import java.nio.file.Files

/** Loads into the app's own folder. */
@RunWith(RobolectricTestRunner::class)
open class DownloadTest {
    protected open val authority get() = TestStorage.AUTHORITY

    @get:Rule
    val device = TestDevice(authority)

    protected val rom = TestFile("Game.gb", content("game", 1_000_000))
    private val server get() = device.server
    private val rest get() = server.fileRequests.map { it.headers["Range"] }

    private fun addGame() {
        server.games += TestGame(1, "Game", "gb", rom)
    }

    private fun assertInstalled() {
        assertEquals(mapOf("gb/Game.gb" to rom.sha256), device.files())
        assertEquals(emptyList<File>(), device.staged())
    }

    protected open val part get() = File(device.graph.volumes.all().first().staging, rom.sha256 + ".part")

    /** Leaves the first [size] bytes in the staging area, as a killed process does. */
    protected fun part(bytes: ByteArray, size: Int = bytes.size) {
        part.parentFile!!.mkdirs()
        part.writeBytes(bytes.copyOf(size))
    }

    @Test
    fun `goes on after the connection broke`() {
        addGame()
        var broken = false
        server.intercept = { request ->
            if ("/files/" in request.target && !broken) {
                broken = true
                server.file(request, rom.bytes).brokenOff()
            } else {
                null
            }
        }
        assertEquals(INSTALLED, device.sync()["Game"]!!.status)
        assertInstalled()

        val (first, second) = server.fileRequests
        assertEquals(null, first.headers["Range"])
        assertEquals("identity", first.headers["Accept-Encoding"])
        val from = Regex("bytes=(\\d+)-").matchEntire(second.headers["Range"]!!)!!.groupValues[1].toInt()
        assertTrue("$from", from in 100_000..900_000)
        assertEquals("\"${rom.sha256}\"", second.headers["If-Range"])
        assertEquals("identity", second.headers["Accept-Encoding"])
    }

    @Test
    fun `goes on with what an earlier process left`() {
        addGame()
        part(rom.bytes, 400_000)
        assertEquals(INSTALLED, device.sync()["Game"]!!.status)
        assertInstalled()
        assertEquals(listOf("bytes=400000-"), rest)
    }

    @Test
    fun `a complete part is only checked`() {
        addGame()
        part(rom.bytes)
        assertEquals(INSTALLED, device.sync()["Game"]!!.status)
        assertInstalled()
        assertEquals(0, server.fileRequests.size)
    }

    @Test
    fun `a whole file instead of the rest replaces the part`() {
        addGame()
        part(rom.bytes, 400_000)
        server.intercept = { request ->
            if ("/files/" !in request.target) null else {
                MockResponse.Builder().addHeader("ETag", "\"${rom.sha256}\"").body(Buffer().write(rom.bytes)).build()
            }
        }
        assertEquals(INSTALLED, device.sync()["Game"]!!.status)
        assertInstalled()
        assertEquals(1, server.fileRequests.size)
    }

    @Test
    fun `starts over when the server refuses the range`() {
        addGame()
        part(rom.bytes, 400_000)
        server.intercept = { request ->
            if (request.headers["Range"] == null) null else {
                MockResponse.Builder().code(416).addHeader("Content-Range", "bytes */1000000").build()
            }
        }
        assertEquals(INSTALLED, device.sync()["Game"]!!.status)
        assertInstalled()
        assertEquals(listOf("bytes=400000-", null), rest)
    }

    @Test
    fun `a server that can't go on and breaks off each time fails only this game`() {
        addGame()
        server.games += TestGame(2, "Other", "gb", TestFile("Other.gb", content("other")))
        val id = server.games[0].fileId(rom)
        for (refuses in listOf(false, true)) {
            var requests = 0
            server.intercept = { request ->
                if (!request.target.endsWith(id)) null else {
                    if (++requests > 20) {
                        error(404, "file_not_found")
                    } else if (refuses && request.headers["Range"] != null) {
                        MockResponse.Builder().code(416).addHeader("Content-Range", "bytes */1000000").build()
                    } else {
                        MockResponse.Builder().addHeader("ETag", "\"${rom.sha256}\"").body(Buffer().write(rom.bytes)).build()
                            .brokenOff()
                    }
                }
            }
            val results = device.sync()
            assertEquals(FAILED to Problem.RANGE_REJECTED, results["Game"]!!.run { status to problem })
            assertTrue(results["Other"]!!.status in setOf(INSTALLED, PRESENT))
            assertEquals(RunState.FINISHED, device.runState)
            assertTrue("$requests", requests <= 8)
        }
    }

    @Test
    fun `a part that is too long is thrown away`() {
        addGame()
        part(rom.bytes + 1)
        assertEquals(INSTALLED, device.sync()["Game"]!!.status)
        assertInstalled()
        assertEquals(listOf<String?>(null), rest)
    }

    @Test
    fun `an answer with a wrong range is not used`() {
        addGame()
        part(rom.bytes, 400_000)
        server.intercept = { request ->
            if (request.headers["Range"] == null) null else {
                MockResponse.Builder().code(206).addHeader("ETag", "\"${rom.sha256}\"")
                    .addHeader("Content-Range", "bytes 300000-999999/1000000")
                    .body(Buffer().write(rom.bytes, 300_000, 700_000)).build()
            }
        }
        assertEquals(INSTALLED, device.sync()["Game"]!!.status)
        assertInstalled()
    }

    @Test
    fun `new bytes are never added to a part of another version`() {
        addGame()
        val newer = content("newer", 1_000_000)
        part(rom.bytes, 400_000)
        for (etag in listOf("\"${sha256(newer)}\"", "W/\"${rom.sha256}\"", null)) {
            server.intercept = { request ->
                if ("/files/" !in request.target) null else {
                    val answer = MockResponse.Builder().code(206).addHeader("Content-Range", "bytes 400000-999999/1000000")
                        .body(Buffer().write(newer, 400_000, 600_000))
                    if (etag != null) answer.addHeader("ETag", etag)
                    answer.build()
                }
            }
            val result = device.sync()["Game"]!!
            assertEquals(FAILED, result.status)
            assertEquals(Problem.OTHER_VERSION, result.problem)
            assertEquals(emptyMap<String, String>(), device.files())
            assertEquals(sha256(rom.bytes.copyOf(400_000)), sha256(device.staged().single().readBytes()))
        }
    }

    @Test
    fun `a new version on the server is read and loaded in the same run`() {
        addGame()
        device.refresh()
        device.choose()
        var changed = false
        server.intercept = { request ->
            // The file changes after the app has asked for the game.
            if ("/files/" in request.target && !changed) {
                changed = true
                rom.bytes = content("newer", 800_000)
                error(409, "file_not_ready")
            } else {
                null
            }
        }
        assertEquals(INSTALLED, device.run()["Game"]!!.status)
        assertInstalled()
    }

    @Test
    fun `wrong content is loaded once more and then refused`() {
        addGame()
        val wrong = rom.bytes.copyOf().also { it[500_000]++ }
        var answers = 0
        server.intercept = { request ->
            if ("/files/" !in request.target) null else {
                answers++
                MockResponse.Builder().addHeader("ETag", "\"${rom.sha256}\"").body(Buffer().write(wrong)).build()
            }
        }
        val result = device.sync()["Game"]!!
        assertEquals(FAILED, result.status)
        assertEquals(Problem.CHECKSUM, result.problem)
        assertEquals("Game.gb", result.detail)
        assertEquals(2, answers)
        assertEquals(emptyList<File>(), device.staged())
        assertEquals(emptyMap<String, String>(), device.files())

        server.intercept = { null }
        assertEquals(INSTALLED, device.sync()["Game"]!!.status)
    }

    @Test
    fun `a full staging area ends the game and keeps the queue going`() {
        addGame()
        val other = TestFile("Small.gb", content("small"))
        server.games += TestGame(2, "Small", "gb", other)
        part.parentFile!!.mkdirs()
        Files.createSymbolicLink(part.toPath(), File("/dev/full").toPath())

        val results = device.sync()
        assertEquals(Problem.NO_SPACE, results["Game"]!!.problem)
        assertEquals(INSTALLED, results["Small"]!!.status)
        assertEquals(mapOf("gb/Small.gb" to other.sha256), device.files())
    }

    @Test
    fun `a server that is gone interrupts the run and the queue stays`() {
        addGame()
        device.refresh()
        device.choose()
        server.intercept = { if ("/files/" in it.target) MockResponse.Builder().code(503).body("starting").build() else null }
        val stop = TestStop()
        assertEquals(WAITING, device.run(stop)["Game"]!!.status)
        assertEquals(RunState.INTERRUPTED, device.runState)
        assertEquals(Problem.SERVER_ERROR, device.graph.settings.runProblem)
        assertTrue(stop.slept > 60_000)

        server.intercept = { null }
        device.restart()
        assertEquals(INSTALLED, device.run()["Game"]!!.status)
        assertEquals(RunState.FINISHED, device.runState)
        assertInstalled()
    }

    @Test
    fun `a limit of a proxy is waited for`() {
        addGame()
        var isLimited = true
        server.intercept = {
            if ("/files/" in it.target && isLimited) {
                isLimited = false
                MockResponse.Builder().code(429).build()
            } else {
                null
            }
        }
        assertEquals(INSTALLED, device.sync()["Game"]!!.status)
        assertInstalled()
    }

    @Test
    fun `a file system with small files is no write protection`() {
        val limit = IOException("write failed", IOException("EFBIG (File too large)"))
        assertEquals(Problem.FILE_TOO_LARGE, limit.storageLimit())
        assertEquals(Problem.NO_SPACE, IOException("write failed: ENOSPC (No space left on device)").storageLimit())
        assertEquals(null, IOException("write failed: EIO (I/O error)").storageLimit())
    }

    @Test
    fun `a file the server can't read fails only this game`() {
        addGame()
        server.games += TestGame(2, "Other", "gb", TestFile("Other.gb", content("other")))
        val id = server.games[0].fileId(rom)
        server.intercept = { if (it.target.endsWith(id)) error(503, "file_unavailable") else null }
        val results = device.sync()
        assertEquals(Problem.FILE_UNAVAILABLE, results["Game"]!!.problem)
        assertEquals(INSTALLED, results["Other"]!!.status)
        assertEquals(RunState.FINISHED, device.runState)
    }

    /** Nobody can read a folder as a file. */
    protected open fun leaveUnreadablePart() = assertTrue(part.mkdirs())

    @Test
    fun `a part that can't be read fails once and is loaded again`() {
        addGame()
        server.games += TestGame(2, "Other", "gb", TestFile("Other.gb", content("other")))
        leaveUnreadablePart()
        val results = device.sync()
        assertEquals(Problem.STORAGE_REFUSED, results["Game"]!!.problem)
        assertEquals(INSTALLED, results["Other"]!!.status)
        assertEquals(INSTALLED, device.sync()["Game"]!!.status)
    }

    @Test
    fun `a full database ends the run with a reason`() {
        addGame()
        device.refresh()
        device.choose()
        val database = device.graph.database
        for (event in listOf("UPDATE ON queue", "INSERT ON error_log")) database.change(
            "CREATE TRIGGER full_${event.substringBefore(' ')} BEFORE $event BEGIN SELECT RAISE(ABORT, 'full'); END",
        )
        device.run()
        assertEquals(RunState.INTERRUPTED, device.runState)
        assertEquals(Problem.STORAGE_REFUSED, device.graph.settings.runProblem)
    }
}

/** The same into the folder on the card from which the files are moved. */
class MovedDownloadTest : DownloadTest() {
    override val authority get() = Volumes.STORAGE_PROVIDER
    override val part get() = File(device.roms, "${Staging.FOLDER}/.retroarr-${rom.sha256}.part")

    override fun leaveUnreadablePart() {
        part(rom.bytes, 400_000)
        device.card.broken = part.name
    }
}
