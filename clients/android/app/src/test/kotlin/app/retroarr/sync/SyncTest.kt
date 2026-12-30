package app.retroarr.sync

import android.net.NetworkCapabilities
import app.retroarr.sync.store.QueueStatus.FAILED
import app.retroarr.sync.store.QueueStatus.INSTALLED
import app.retroarr.sync.store.QueueStatus.PRESENT
import app.retroarr.sync.store.QueueStatus.SKIPPED
import app.retroarr.sync.store.QueueStatus.WAITING
import app.retroarr.sync.store.PlatformFolder
import app.retroarr.sync.store.RunState
import app.retroarr.sync.sync.GameState
import app.retroarr.sync.sync.Work
import mockwebserver3.MockResponse
import okio.Buffer
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.shadows.ShadowSystemClock
import java.io.File
import java.text.Normalizer
import java.time.Duration

@RunWith(RobolectricTestRunner::class)
class SyncTest {
    @get:Rule
    val device = TestDevice()

    private val server get() = device.server
    private val card get() = device.card

    private fun cue(name: String, folder: String = "$name/") = arrayOf(
        TestFile("$folder$name (Track 1).bin", content("$name 1", 5_000)),
        TestFile("$folder$name (Track 2).bin", content("$name 2", 3_000)),
        TestFile("$folder$name.cue", "FILE \"$name (Track 1).bin\" BINARY".toByteArray()),
    )

    /** The names files got when they became visible, in that order. */
    private fun placed() = card.changes.filter { it.startsWith("rename ") }.map { it.substringAfter(" > ") }

    private fun expected(vararg games: TestGame) =
        games.flatMap { game -> game.files.map { "${game.slug}/${it.path}" to it.sha256 } }.toMap()

    @Test
    fun `one file goes into the shared folder of its platform`() {
        val game = TestGame(1, "Tetris", "gb", TestFile("Tetris.gb", content("tetris")))
        server.games += game
        assertEquals(mapOf("Tetris" to INSTALLED), device.sync().statuses)
        assertEquals(RunState.FINISHED, device.runState)
        assertEquals(expected(game), device.files())
        assertEquals(GameState.PRESENT, device.game("Tetris").state)
        assertEquals(emptyList<File>(), device.staged())
    }

    @Test
    fun `the same sync again asks for no file and writes nothing`() {
        server.games += TestGame(1, "Tetris", "gb", TestFile("Tetris.gb", content("tetris")))
        server.games += TestGame(2, "Racer", "psx", *cue("Racer"))
        device.sync()
        val requests = server.fileRequests.size
        val changes = card.changes.size
        device.restart()
        assertEquals(mapOf("Tetris" to PRESENT, "Racer" to PRESENT), device.sync().statuses)
        assertEquals(requests, server.fileRequests.size)
        assertEquals(changes, card.changes.size)
    }

    @Test
    fun `the entry point of a cue and an m3u comes last`() {
        val racer = TestGame(1, "Racer", "psx", *cue("Racer"))
        val quest = TestGame(
            2, "Quest", "psx",
            *cue("Quest (Disc 1)", "Quest/"), *cue("Quest (Disc 2)", "Quest/"),
            TestFile("Quest/Quest.m3u", "Quest (Disc 1).cue\nQuest (Disc 2).cue".toByteArray()),
        )
        server.games += listOf(racer, quest)
        device.sync()
        assertEquals(expected(racer, quest), device.files())
        assertEquals((quest.files + racer.files).map { it.path.substringAfterLast('/') }, placed())
        // Nothing is visible before everything is on the card and checked.
        val firstName = card.changes.indexOfFirst { it.startsWith("rename ") }
        assertEquals(7, card.changes.take(firstName).count { it.startsWith("write ") })
    }

    @Test
    fun `names in other scripts and forms`() {
        val composed = "Pokémon Édition – Größe ポケモン 𠮷.gba"
        val game = TestGame(1, "Pokémon", "gba", TestFile(composed, content("pokemon")))
        server.games += game
        device.sync()
        assertEquals(expected(game), device.files())

        // The same file under the decomposed name a Mac writes, and in other case.
        val other = Normalizer.normalize(composed, Normalizer.Form.NFD).map(Char::uppercaseChar).joinToString("")
        File(device.roms, "gba/$composed").renameTo(File(device.roms, "gba/$other"))
        device.restart()
        assertEquals(PRESENT, device.sync()["Pokémon"]!!.status)
        assertEquals(1, device.files().size)
    }

    @Test
    fun `an existing folder is used whatever its case`() {
        File(device.roms, "PSX/RACER").mkdirs()
        server.games += TestGame(1, "Racer", "psx", *cue("Racer"))
        device.sync()
        assertEquals(listOf("PSX"), device.roms.list()!!.toList())
        assertEquals(3, File(device.roms, "PSX/RACER").list()!!.size)
    }

    @Test
    fun `folders follow the names of ES-DE unless there is one already`() {
        File(device.roms, "vita").mkdirs()
        for ((id, slug) in listOf(1L to "gamecube", 2L to "vita", 3L to "3ds", 4L to "gp32")) {
            server.games += TestGame(id, slug, slug, TestFile("$slug.bin", content(slug)))
        }
        device.sync()
        assertEquals(setOf("gc/gamecube.bin", "vita/vita.bin", "n3ds/3ds.bin", "gp32/gp32.bin"), device.files().keys)
    }

    @Test
    fun `a platform can have its own subfolder or its own picked folder`() {
        server.games += TestGame(1, "One", "gb", TestFile("One.gb", content("one")))
        server.games += TestGame(2, "Two", "gba", TestFile("Two.gba", content("two")))
        File(device.roms.parentFile, "Other").mkdirs()
        device.graph.platformFolders.set("gb", PlatformFolder(null, "handhelds/game boy"))
        device.graph.platformFolders.set("gba", PlatformFolder(TestStorage.pick(device.context, "Other"), ""))
        assertEquals(setOf(INSTALLED), device.sync().statuses.values.toSet())
        assertEquals(setOf("handhelds/game boy/One.gb"), device.files().keys)
        assertTrue(File(device.roms.parentFile, "Other/Two.gba").exists())
    }

    @Test
    fun `without a folder the games say so and the others go on`() {
        device.graph.settings.baseTree = null
        device.graph.platformFolders.set("gba", PlatformFolder(TestStorage.pick(device.context, "ROMs"), ""))
        server.games += TestGame(1, "One", "gb", TestFile("One.gb", content("one")))
        server.games += TestGame(2, "Two", "gba", TestFile("Two.gba", content("two")))
        val results = device.sync()
        assertEquals(Problem.NO_FOLDER, results["One"]!!.problem)
        assertEquals(INSTALLED, results["Two"]!!.status)
    }

    @Test
    fun `two games that want one file with different content are both left out`() {
        server.games += TestGame(1, "One", "gb", TestFile("Same.gb", content("one")))
        server.games += TestGame(2, "Two", "gbc", TestFile("SAME.gb", content("two")))
        server.games += TestGame(3, "Three", "gb", TestFile("Three.gb", content("three")))
        device.graph.platformFolders.set("gbc", PlatformFolder(null, "GB"))
        device.refresh()
        device.choose()
        // Known before anything is transferred.
        for ((title, other) in listOf("One" to "Two", "Two" to "One")) {
            assertEquals(GameState.CONFLICT, device.game(title).state)
            assertTrue(other in device.game(title).collision!!)
        }
        val results = device.run()
        assertEquals(Problem.TWO_GAMES, results["One"]!!.problem)
        assertEquals(Problem.TWO_GAMES, results["Two"]!!.problem)
        assertEquals(INSTALLED, results["Three"]!!.status)
        assertEquals(setOf("gb/Three.gb"), device.files().keys)
    }

    @Test
    fun `picked folders inside each other are the same folder`() {
        File(device.roms, "gb").mkdirs()
        server.games += TestGame(1, "One", "gb", TestFile("Same.gb", content("one")))
        server.games += TestGame(2, "Two", "gbc", TestFile("Same.gb", content("two")))
        device.graph.platformFolders.set("gbc", PlatformFolder(TestStorage.pick(device.context, "ROMs/gb"), ""))
        assertEquals(setOf(Problem.TWO_GAMES), device.sync().values.map { it.problem }.toSet())
    }

    @Test
    fun `two games that share a file get it once`() {
        val shared = content("shared", 9_000)
        val one = TestGame(1, "One", "psx", TestFile("Common/audio.bin", shared), TestFile("One.cue", content("cue1")))
        val two = TestGame(2, "Two", "psx", TestFile("Common/audio.bin", shared), TestFile("Two.cue", content("cue2")))
        val three = TestGame(3, "Three", "psx", TestFile("Three/audio.bin", shared), TestFile("Three.cue", content("cue3")))
        server.games += listOf(one, two, three)
        assertEquals(setOf(INSTALLED), device.sync().statuses.values.toSet())
        assertEquals(expected(one, two, three), device.files())
        assertEquals(1, server.fileRequests.count { it.target.endsWith(one.fileId(one.files[0])) || it.target.endsWith(two.fileId(two.files[0])) || it.target.endsWith(three.fileId(three.files[0])) })
    }

    @Test
    fun `a file of someone else stays, same content is taken as it is`() {
        val mine = content("my own hack")
        val same = TestFile("Same.gb", content("same"))
        device.put("gb/Other.gb", mine)
        device.put("gb/same.GB", same.bytes)
        server.games += TestGame(1, "Other", "gb", TestFile("Other.gb", content("from server", 2_000)))
        server.games += TestGame(2, "Same", "gb", same)
        device.refresh()
        assertEquals(GameState.CONFLICT, device.game("Other").state)
        assertEquals(GameState.UNCHECKED, device.game("Same").state)

        val results = device.sync()
        assertEquals(SKIPPED, results["Other"]!!.status)
        assertEquals(Problem.FOREIGN_FILE, results["Other"]!!.problem)
        assertEquals("gb/Other.gb", results["Other"]!!.detail)
        assertEquals(PRESENT, results["Same"]!!.status)
        assertEquals(0, server.fileRequests.size)
        assertEquals(mapOf("gb/Other.gb" to sha256(mine), "gb/same.GB" to same.sha256), device.files())
        assertEquals(null, device.graph.localFiles.all().values.single { "same" in it.document }.written)

        // It is still not the app's file when the server gets a new version.
        same.bytes = content("newer")
        assertEquals(Problem.FOREIGN_FILE, device.sync("Same")["Same"]!!.problem)
        assertEquals(sha256(content("same")), device.files()["gb/same.GB"])
    }

    @Test
    fun `a file of the same size is read before it counts as something else`() {
        device.put("gb/Game.gb", content("mine"))
        server.games += TestGame(1, "Game", "gb", TestFile("Game.gb", content("server")))
        val result = device.sync()["Game"]!!
        assertEquals(Problem.FOREIGN_FILE, result.problem)
        assertEquals(sha256(content("mine")), device.files()["gb/Game.gb"])
    }

    @Test
    fun `a new version replaces the files only after the user agreed`() {
        val game = TestGame(1, "Racer", "psx", *cue("Racer"))
        server.games += game
        device.sync()
        device.put("psx/Racer/Racer.srm", content("save"))
        val old = device.files()

        game.files[0].bytes = content("track 1, version 2", 6_000)
        var result = device.sync()["Racer"]!!
        assertEquals(GameState.OUTDATED, device.game("Racer").state)
        assertEquals(SKIPPED, result.status)
        assertEquals(Problem.NOT_CONFIRMED, result.problem)
        assertEquals("Racer/Racer (Track 1).bin", result.detail)
        assertEquals(old, device.files())

        val token = device.game("Racer").plan!!.replaceToken!!
        device.graph.queue.confirm("1-main", token)
        result = device.sync()["Racer"]!!
        assertEquals(INSTALLED, result.status)
        assertEquals(old + expected(game), device.files())
        assertEquals(null, device.graph.queue.confirmation("1-main"))

        // The consent was for that version only.
        game.files[0].bytes = content("track 1, version 3", 6_000)
        device.graph.queue.confirm("1-main", token)
        assertEquals(Problem.NOT_CONFIRMED, device.sync()["Racer"]!!.problem)
    }

    @Test
    fun `a file changed on the device is only replaced after the user agreed`() {
        val game = TestGame(1, "Game", "gb", TestFile("Game.gb", content("server")))
        server.games += game
        device.sync()
        val patched = content("patched", 1_500)
        device.put("gb/Game.gb", patched)

        assertEquals(GameState.UNCHECKED, device.game("Game").state)
        assertEquals(Problem.NOT_CONFIRMED, device.sync()["Game"]!!.problem)
        assertEquals(GameState.CHANGED, device.game("Game").state)
        assertEquals(sha256(patched), device.files()["gb/Game.gb"])

        // Changed once more after the user has agreed: that was not what the user agreed to.
        device.graph.queue.confirm("1-main", device.game("Game").plan!!.replaceToken)
        val again = content("patched again", 1_600)
        device.put("gb/Game.gb", again)
        assertEquals(Problem.NOT_CONFIRMED, device.sync()["Game"]!!.problem)
        assertEquals(sha256(again), device.files()["gb/Game.gb"])

        device.graph.queue.confirm("1-main", device.game("Game").plan!!.replaceToken)
        assertEquals(INSTALLED, device.sync()["Game"]!!.status)
        assertEquals(expected(game), device.files())
    }

    @Test
    fun `another date alone is no change`() {
        server.games += TestGame(1, "Game", "gb", TestFile("Game.gb", content("server")))
        device.sync()
        File(device.roms, "gb/Game.gb").setLastModified(1_000_000_000_000)
        assertEquals(PRESENT, device.sync()["Game"]!!.status)
        assertEquals(1, server.fileRequests.size)
        assertEquals(GameState.PRESENT, device.game("Game").state)
    }

    @Test
    fun `files a new version no longer has stay and are known as left over`() {
        val game = TestGame(1, "Racer", "psx", *cue("Racer"))
        server.games += game
        device.sync()
        game.files = listOf(TestFile("Racer/Racer.chd", content("chd")))
        assertEquals(INSTALLED, device.sync()["Racer"]!!.status)
        assertEquals(4, device.files().size)
        val left = device.game("Racer").installed!!.files.filter { !it.current }.map { it.file.path.substringAfterLast('/') }
        assertEquals(setOf("Racer (Track 1).bin", "Racer (Track 2).bin", "Racer.cue"), left.toSet())
    }

    @Test
    fun `games that are no longer chosen or assigned stay with their saves`() {
        for (id in 1L..3L) server.games += TestGame(id, "Game $id", "gb", TestFile("$id.gb", content("$id")))
        device.sync()
        device.put("gb/2.srm", content("save"))
        val before = device.files()
        server.games.removeAt(1)

        device.sync("Game 1")
        assertEquals(before, device.files())
        assertEquals(GameState.PRESENT, device.game("Game 3").state)
        assertEquals(GameState.UNASSIGNED, device.game("Game 2").state)

        // Only when the user deletes the file it disappears from the list.
        File(device.roms, "gb/2.gb").delete()
        assertFalse(device.view().games.any { it.title == "Game 2" })
        assertEquals(sha256(content("save")), device.files()["gb/2.srm"])
    }

    @Test
    fun `a game that disappears from the server during the run is left out`() {
        server.games += TestGame(1, "One", "gb", TestFile("One.gb", content("one")))
        server.games += TestGame(2, "Two", "gb", TestFile("Two.gb", content("two")))
        device.refresh()
        device.choose()
        server.games.removeAt(0)
        val results = device.run()
        assertEquals(Problem.NOT_ASSIGNED, results["One"]!!.problem)
        assertEquals(INSTALLED, results["Two"]!!.status)
    }

    @Test
    fun `a merged game takes over its files without a transfer`() {
        val game = TestGame(1, "Racer", "psx", *cue("Racer"))
        server.games += game
        device.sync()
        server.games.clear()
        server.games += TestGame(9, "Racer", "psx", *game.files.toTypedArray())
        val requests = server.fileRequests.size

        assertEquals(PRESENT, device.sync()["Racer"]!!.status)
        assertEquals(requests, server.fileRequests.size)
        // The old entry has nothing left of its own.
        assertEquals(listOf("9-main"), device.view().games.map { it.setId })
    }

    @Test
    fun `a merge that leaves files behind shows them as no longer assigned`() {
        val game = TestGame(1, "Racer", "psx", *cue("Racer"))
        server.games += game
        device.sync()
        server.games.clear()
        server.games += TestGame(9, "Racer DX", "psx", TestFile("Racer/Racer.cue", game.files.last().bytes))
        assertEquals(PRESENT, device.sync()["Racer DX"]!!.status)
        assertEquals(GameState.UNASSIGNED, device.game("Racer").state)
        assertEquals(3, device.files().size)
    }

    @Test
    fun `a second game may not replace the file of an installed one`() {
        server.games += TestGame(1, "One", "gb", TestFile("Same.gb", content("one")))
        device.sync()
        server.games += TestGame(2, "Two", "gb", TestFile("Same.gb", content("two")))
        val results = device.sync("Two")
        assertEquals(Problem.TWO_GAMES, results["Two"]!!.problem)
        assertEquals(sha256(content("one")), device.files()["gb/Same.gb"])
    }

    @Test
    fun `a withdrawn access stops the run and keeps files and queue`() {
        for (id in 1L..3L) server.games += TestGame(id, "Game $id", "gb", TestFile("$id.gb", content("$id")))
        device.refresh()
        device.choose()
        server.intercept = { if (server.fileRequests.size == 2) server.revoked = true; null }
        val results = device.run()
        assertEquals(listOf(INSTALLED, WAITING, WAITING), results.values.map { it.status })
        assertEquals(RunState.INTERRUPTED, device.runState)
        assertEquals(Problem.ACCESS_WITHDRAWN, device.graph.settings.runProblem)
        assertEquals(setOf("gb/1.gb"), device.files().keys)

        server.revoked = false
        server.intercept = { null }
        device.pair()
        assertEquals(RunState.INTERRUPTED, device.runState)
        assertEquals(setOf(INSTALLED), device.run().statuses.values.toSet())
    }

    @Test
    fun `another server for the same games loads nothing again`() {
        val game = TestGame(1, "Game", "gb", TestFile("Game.gb", content("game")))
        server.games += game
        device.sync()
        TestServer().use { other ->
            other.games += TestGame(77, "Game", "gb", *game.files.toTypedArray())
            app.retroarr.sync.sync.Library(device.graph).pair(other.address, other.code)
            assertEquals(PRESENT, device.sync()["Game"]!!.status)
            assertEquals(0, other.fileRequests.size)
            assertEquals(1, device.view().games.size)
        }
    }

    @Test
    fun `ready games come first, the others when their checksums are there`() {
        val slow = TestGame(1, "A slow one", "gb", TestFile("slow.gb", content("slow")), state = "hashing")
        server.games += slow
        server.games += TestGame(2, "Ready", "gb", TestFile("ready.gb", content("ready")))
        device.refresh()
        assertEquals(GameState.HASHING, device.game("A slow one").state)
        device.choose()
        var polls = 0
        server.intercept = { request ->
            if ("gameIds=1" in request.target && server.fileRequests.isNotEmpty() && ++polls == 4) slow.state = "ready"
            null
        }
        val work = mutableListOf<Work>()
        val stop = TestStop()
        val results = device.run(stop) { if (work.lastOrNull() != it.work) work += it.work }
        assertEquals(setOf(INSTALLED), results.statuses.values.toSet())
        assertEquals(listOf("ready.gb", "slow.gb"), placed())
        assertTrue(Work.WAITING in work)
        assertTrue("${stop.slept}", stop.slept in 15_000..30_000)
        // Only the chosen games are asked for, not the whole catalog.
        assertEquals(1, server.requests.count { "limit=" in it.target })
    }

    @Test
    fun `waiting for checksums ends when nothing moves any more`() {
        server.games += TestGame(1, "Stuck", "gb", TestFile("stuck.gb", content("stuck")), state = "hashing")
        val stop = TestStop()
        val result = device.sync(stop = stop)["Stuck"]!!
        assertEquals(SKIPPED, result.status)
        assertEquals(Problem.HASHING, result.problem)
        assertTrue(stop.slept > 40 * 60_000)
        assertEquals(RunState.FINISHED, device.runState)
    }

    @Test
    fun `a long download is no reason to give up on checksums`() {
        val slow = TestGame(3, "Slow", "gb", TestFile("slow.gb", content("slow")), state = "hashing")
        val big = TestFile("big.gb", content("big"))
        server.games += TestGame(1, "First", "gb", TestFile("first.gb", content("first")))
        server.games += TestGame(2, "Second", "gb", big)
        server.games += slow
        device.refresh()
        device.choose("First", "Second", "Slow")
        var polls = 0
        server.intercept = { request ->
            if ("/files/" in request.target) {
                val isBig = request.target.endsWith(server.games[1].fileId(big))
                ShadowSystemClock.advanceBy(Duration.ofSeconds(if (isBig) 3_000 else 6))
            }
            if ("gameIds=3" in request.target && server.fileRequests.isNotEmpty() && ++polls == 3) slow.state = "ready"
            null
        }
        assertEquals(setOf(INSTALLED), device.run().statuses.values.toSet())
        assertEquals("slow.gb", placed().last())
    }

    @Test
    fun `a file deleted while another game is loaded comes back`() {
        val first = TestGame(1, "First", "gb", TestFile("first.gb", content("first")))
        val second = TestGame(2, "Second", "gb", TestFile("second.gb", content("second")))
        server.games += second
        device.sync()
        server.games += first
        device.refresh()
        device.choose()
        server.intercept = { request ->
            if (request.target.endsWith(first.fileId(first.files[0]))) File(device.roms, "gb/second.gb").delete()
            null
        }
        assertEquals(mapOf("First" to INSTALLED, "Second" to INSTALLED), device.run().statuses)
        assertEquals(expected(first, second), device.files())
    }

    @Test
    fun `the progress covers all games from the first byte to the last`() {
        server.games += TestGame(1, "One", "gb", TestFile("One.gb", content("one", 4_000)))
        server.games += TestGame(2, "Two", "gb", TestFile("Two.gb", content("two", 3_000)))
        device.refresh()
        device.choose()
        val totals = mutableSetOf<Long>()
        device.run { if (it.work == Work.LOADING) totals += it.allBytes }
        assertEquals(setOf(7_000L), totals)
    }

    @Test
    fun `BIOS files need the switch and a folder of their own`() {
        val bios = TestFile("scph5501.bin", content("made up bios"))
        server.bios += bios
        server.games += TestGame(1, "Game", "gb", TestFile("Game.gb", content("game")))
        assertEquals(setOf("Game"), device.sync().keys)
        assertEquals(0, server.requests.count { "bios" in it.target })

        device.graph.settings.syncBios = true
        var results = device.sync()
        assertEquals(Problem.NO_FOLDER, results["scph5501.bin"]!!.problem)

        val folder = File(device.roms.parentFile, "RetroArch/system").also { it.mkdirs() }
        device.graph.platformFolders.set(":bios", PlatformFolder(TestStorage.pick(device.context, "RetroArch/system"), ""))
        results = device.sync()
        assertEquals(INSTALLED, results["scph5501.bin"]!!.status)
        assertEquals(bios.sha256, sha256(File(folder, "scph5501.bin").readBytes()))
        assertEquals(setOf("gb/Game.gb"), device.files().keys)

        // The user's own file of that name is safe as well.
        File(folder, "gba_bios.bin").writeBytes(content("dumped myself"))
        server.bios += TestFile("gba_bios.bin", content("another one"))
        assertEquals(Problem.FOREIGN_FILE, device.sync()["gba_bios.bin"]!!.problem)
        assertEquals(sha256(content("dumped myself")), sha256(File(folder, "gba_bios.bin").readBytes()))
    }

    @Test
    fun `unsafe paths and save files are refused`() {
        for ((id, path) in listOf(
            "../evil.gb", "/etc/evil.gb", "a//b.gb", "a\\b.gb", "a/./b.gb", "bell\u0007.gb", "Game.srm", "Game.state1",
            "Game.STATE.auto", "dir/Game.sav", "con:.gb", "trailing./x.gb",
        ).withIndex()) {
            server.games += TestGame(id + 1L, path, "gb", TestFile(path, content(path)))
        }
        val results = device.sync()
        for (result in results.values) assertEquals(result.title, Problem.UNSAFE_PATH, result.problem)
        assertEquals(12, results.size)
        assertEquals(emptyMap<String, String>(), device.files())
        assertEquals(0, server.fileRequests.size)
    }

    @Test
    fun `only Wi-Fi or Ethernet unless the user allows any network`() {
        server.games += TestGame(1, "Game", "gb", TestFile("Game.gb", content("game")))
        device.refresh()
        device.choose()
        device.connect(NetworkCapabilities.TRANSPORT_CELLULAR)
        device.run()
        assertEquals(RunState.INTERRUPTED, device.runState)
        assertEquals(Problem.WRONG_NETWORK, device.graph.settings.runProblem)
        assertEquals(0, server.fileRequests.size)
        device.graph.settings.anyNetwork = true
        assertEquals(INSTALLED, device.run()["Game"]!!.status)
    }

    @Test
    fun `pause keeps the queue and the part, cancel ends the run`() {
        val big = TestFile("Big.gb", content("big", 3_000_000))
        server.games += TestGame(1, "A first", "gb", TestFile("First.gb", content("first")))
        server.games += TestGame(2, "Big", "gb", big)
        device.refresh()
        device.choose()
        for (reason in listOf(StopSignal.Reason.PAUSED, StopSignal.Reason.CANCELLED)) {
            val stop = TestStop()
            val results = device.run(stop) { if (it.title == "Big" && it.work == Work.LOADING && it.done > 1_000_000) stop.stop(reason) }
            assertEquals(listOf(INSTALLED, WAITING), results.values.map { it.status })
            assertEquals(reason.name, device.runState.name)
            assertEquals(setOf("gb/First.gb"), device.files().keys)
            val part = device.staged().single()
            assertTrue(part.name.endsWith(".part") && part.length() > 1_000_000)
        }
        device.run()
        assertEquals(big.sha256, device.files()["gb/Big.gb"])
        assertNotEquals(null, server.fileRequests.last().headers["Range"])
    }

    @Test
    fun `an unusual answer in the middle does not break the queue`() {
        server.games += TestGame(1, "One", "gb", TestFile("One.gb", content("one")))
        server.games += TestGame(2, "Two", "gb", TestFile("Two.gb", content("two")))
        val first = server.games[0].fileId(server.games[0].files[0])
        // Longer than announced, with the right ETag.
        server.intercept = { request ->
            if (!request.target.endsWith(first)) null else MockResponse.Builder()
                .addHeader("ETag", "\"" + server.games[0].files[0].sha256 + "\"").body(Buffer().write(content("one", 5_000))).build()
        }
        val results = device.sync()
        assertEquals(FAILED, results["One"]!!.status)
        assertEquals(INSTALLED, results["Two"]!!.status)
    }
}
