package app.retroarr.sync

import android.content.ContextWrapper
import android.os.Environment
import android.os.Process
import android.os.storage.StorageManager
import app.retroarr.sync.files.Download
import app.retroarr.sync.files.Staging
import app.retroarr.sync.files.Volumes
import app.retroarr.sync.store.PlatformFolder
import app.retroarr.sync.store.QueueStatus.INSTALLED
import app.retroarr.sync.store.QueueStatus.PRESENT
import app.retroarr.sync.sync.GameState
import app.retroarr.sync.sync.Space
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.Shadows.shadowOf
import org.robolectric.shadows.ShadowEnvironment
import org.robolectric.shadows.ShadowStatFs
import org.robolectric.shadows.StorageVolumeBuilder
import java.io.File

private val reserve = Space.RESERVE

private fun TestDevice.needs() = graph.space.needs(view().run { games.filter { it.setId in chosen }.map { it.plan!! } })

/** A provider that doesn't tell the volume of a folder. Downloads lie in the app's folder and are copied from there. */
@RunWith(RobolectricTestRunner::class)
class SpaceTest {
    @get:Rule
    val device = TestDevice(TestStorage.AUTHORITY)

    private val server get() = device.server

    private fun needs() = device.needs()

    private fun setFree(bytes: Long) {
        val folder = device.graph.volumes.all().first().staging.parentFile!!
        ShadowStatFs.registerStats(folder, 1 shl 20, (bytes / ShadowStatFs.BLOCK_SIZE).toInt(), (bytes / ShadowStatFs.BLOCK_SIZE).toInt())
    }

    @Test
    fun `one game after the other is loaded and then copied`() {
        server.games += TestGame(1, "Big", "psx", TestFile("a.bin", content("a", 40_000)), TestFile("a.cue", content("b", 1_000)))
        server.games += TestGame(2, "Small", "psx", TestFile("b.bin", content("c", 10_000)))
        device.refresh()
        device.choose()
        val (staging, card) = needs()
        assertEquals(41_000 + reserve, staging.needed)
        assertEquals(51_000 + reserve, card.needed)
    }

    @Test
    fun `what is there or loaded already counts no more`() {
        val big = TestGame(1, "Big", "psx", TestFile("a.bin", content("a", 40_000)))
        server.games += big
        server.games += TestGame(2, "There", "psx", TestFile("b.bin", content("c", 10_000)))
        device.sync("There")
        device.choose()
        val folder = device.graph.volumes.all().first().staging.also { it.mkdirs() }
        File(folder, big.files[0].sha256 + ".part").writeBytes(big.files[0].bytes.copyOf(30_000))
        val (staging, card) = needs()
        assertEquals(10_000 + reserve, staging.needed)
        assertEquals(40_000 + reserve, card.needed)
    }

    @Test
    fun `too little space is known before the transfer`() {
        server.games += TestGame(1, "Big", "psx", TestFile("a.bin", content("a", 4_000_000)))
        server.games += TestGame(2, "Small", "psx", TestFile("b.bin", content("b", 1_000)))
        device.refresh()
        device.choose()
        setFree(reserve + 1_000_000)
        assertEquals(listOf(false, true), needs().map { it.fits })

        val results = device.run()
        assertEquals(Problem.NO_SPACE, results["Big"]!!.problem)
        assertEquals(null, results["Small"]!!.problem)
        assertEquals(1, server.fileRequests.size)
        assertEquals(setOf("psx/b.bin"), device.files().keys)

        setFree(reserve + 8_000_000)
        device.choose()
        assertEquals(null, device.run()["Big"]!!.problem)
    }

    @Test
    fun `unknown space is said to be unknown`() {
        server.games += TestGame(1, "Game", "gb", TestFile("a.gb", content("a", 4_000)))
        device.graph.platformFolders.set("gb", PlatformFolder(null, ""))
        device.refresh()
        device.choose()
        val (_, card) = needs()
        assertNull(card.free)
        assertEquals(true, card.fits)
    }

    @Test
    fun `files of others need no space, whether they fit or not`() {
        val there = TestFile("a.bin", content("a", 4_000_000))
        server.games += TestGame(1, "There", "psx", there)
        device.put("psx/a.bin", there.bytes)
        device.refresh()
        device.choose()
        assertEquals(GameState.UNCHECKED, device.game("There").state)
        assertEquals(0, needs().size)
    }

    @Test
    fun `games that are left out have nothing to load`() {
        server.games += TestGame(1, "One", "psx", TestFile("x.bin", content("one", 3_000)))
        server.games += TestGame(2, "Two", "psx", TestFile("x.bin", content("two", 3_000)))
        server.games += TestGame(3, "Foreign", "psx", TestFile("y.bin", content("y", 3_000)), TestFile("y.cue", content("cue")))
        device.put("psx/y.cue", content("mine", 10))
        device.refresh()
        device.choose()
        assertEquals(listOf(GameState.CONFLICT), device.view().games.map { it.state }.distinct())
        assertEquals(0, device.view().games.sumOf { it.toLoad })
    }

    @Test
    fun `an entry point that stays the same is not loaded but copied`() {
        val game = TestGame(1, "Game", "psx", TestFile("a.bin", content("a", 40_000)), TestFile("a.cue", content("cue", 1_000)))
        server.games += game
        device.sync()
        game.files[0].bytes = content("b", 30_000)
        device.refresh()
        device.choose()
        val (staging, card) = needs()
        assertEquals(30_000 + reserve, staging.needed)
        assertEquals(31_000 + reserve, card.needed)
    }
}

/** Android's own provider. Downloads lie beside the games and are moved. The second folder is on the internal storage. */
@RunWith(RobolectricTestRunner::class)
class MovedSpaceTest {
    @get:Rule
    val device = TestDevice(Volumes.STORAGE_PROVIDER)

    @get:Rule
    val temp = TemporaryFolder()

    private val server get() = device.server
    private val games by lazy { temp.newFolder("Games") }
    private val internal by lazy { temp.newFolder("internal") }
    private val card by lazy { temp.newFolder("card") }

    @Before
    fun mountCard() {
        for (folder in listOf(internal, card)) ShadowEnvironment.setExternalStorageState(folder, Environment.MEDIA_MOUNTED)
        shadowOf(device.context.getSystemService(StorageManager::class.java)).addStorageVolume(
            StorageVolumeBuilder("card", card, "Card", Process.myUserHandle(), Environment.MEDIA_MOUNTED)
                .setFsUuid(TestStorage.ROOT).build(),
        )
        device.card.others["primary"] = games.parentFile!!
        storages(internal, card)
        free(card = 100_000_000, internal = 50_000_000)
    }

    /** How often the app has asked Android for its storages. */
    private var asked = 0

    private fun storages(vararg folders: File) {
        device.graph.database.close()
        (device.context as SyncApp).graph = Graph(object : ContextWrapper(device.context) {
            override fun getExternalFilesDirs(type: String?) = arrayOf(*folders).also { asked++ }
        })
    }

    private fun free(card: Long, internal: Long) {
        for ((folder, bytes) in listOf(this.card to card, this.internal to internal)) {
            val blocks = ((bytes + reserve) / ShadowStatFs.BLOCK_SIZE).toInt()
            ShadowStatFs.registerStats(folder, 1 shl 20, blocks, blocks)
        }
    }

    /** What is needed besides the reserve, by volume. */
    private fun needs(): Map<String?, Long> {
        device.refresh()
        device.choose()
        return device.needs().associate { it.label to it.needed - reserve }
    }

    private fun part(file: TestFile, size: Int) =
        device.put("${Staging.FOLDER}/${Download.PREFIX}${file.sha256}.part", file.bytes.copyOf(size))

    @Test
    fun `a download takes its room only once`() {
        server.games += TestGame(1, "Big", "psx", TestFile("a.bin", content("a", 4_000_000)), TestFile("a.cue", content("b", 1_000)))
        server.games += TestGame(2, "Small", "psx", TestFile("b.bin", content("c", 10_000)))
        assertEquals(mapOf("Card" to 4_011_000L), needs())
        free(card = 5_000_000, internal = 0)
        assertEquals(setOf(INSTALLED), device.run().statuses.values.toSet())
    }

    @Test
    fun `a part beside the games already has its room`() {
        val big = TestFile("a.bin", content("a", 40_000))
        server.games += TestGame(1, "Big", "psx", big)
        part(big, 30_000)
        assertEquals(mapOf("Card" to 10_000L), needs())
    }

    @Test
    fun `a part in the app's folder is copied`() {
        val big = TestFile("a.bin", content("a", 40_000))
        server.games += TestGame(1, "Big", "psx", big)
        val old = File(card, "staging/${big.sha256}.part")
        old.parentFile!!.mkdirs()
        old.writeBytes(big.bytes.copyOf(30_000))
        assertEquals(mapOf("Card" to 50_000L), needs())

        File(internal, "staging").mkdirs()
        old.renameTo(File(internal, "staging/${old.name}"))
        val needs = needs()
        assertEquals(40_000L, needs["Card"])
        assertEquals(10_000L, (needs - "Card").values.single())
    }

    @Test
    fun `a part in another picked folder is copied`() {
        val big = TestFile("a.bin", content("a", 40_000))
        server.games += TestGame(1, "Big", "psx", big)
        part(big, 30_000)
        File(device.roms.parentFile, "Other").mkdir()
        device.graph.platformFolders.set(
            "psx", PlatformFolder(TestStorage.pick(device.context, "Other", Volumes.STORAGE_PROVIDER), ""),
        )
        assertEquals(mapOf("Card" to 50_000L), needs())
    }

    @Test
    fun `a file used more than once is copied for every use but the last`() {
        val same = content("same", 3_000)
        server.games += TestGame(1, "One", "psx", TestFile("One/x.bin", same))
        server.games += TestGame(2, "Two", "psx", TestFile("Two/y.bin", same), TestFile("Two/z.bin", same))
        assertEquals(mapOf("Card" to 9_000L), needs())

        val plan = device.game("One").plan!!
        free(card = 5_000, internal = 0)
        device.graph.space.check(plan, emptySet())
        assertThrows(SyncException::class.java) {
            device.graph.space.check(plan, keep = setOf(plan.files.single().file.sha256!!))
        }
    }

    @Test
    fun `a game that is there already needs no download of a shared file`() {
        val same = content("same", 4_000_000)
        server.games += TestGame(2, "Two", "psx", TestFile("Two/y.bin", same))
        device.sync()
        server.games += TestGame(1, "One", "psx", TestFile("One/x.bin", same))
        assertEquals(mapOf("Card" to 4_000_000L), needs())
        free(card = 6_000_000, internal = 0)
        device.card.changes.clear()
        assertEquals(mapOf("One" to INSTALLED, "Two" to PRESENT), device.run().statuses)
        assertEquals(1, device.card.changes.count { it.startsWith("write ") })
        assertEquals(emptyList<File>(), device.staged())
    }

    @Test
    fun `a game that is loaded only has to be moved`() {
        val rom = TestFile("a.bin", content("a", 40_000))
        server.games += TestGame(1, "Game", "psx", rom)
        device.refresh()
        device.choose()
        device.put("${Staging.FOLDER}/${Download.nameOf(rom.sha256)}", rom.bytes)
        free(card = -100_000_000, internal = 0)
        val result = device.run()["Game"]!!
        assertEquals(INSTALLED to null, result.status to result.problem)
    }

    @Test
    fun `the volumes are not asked for once per download`() {
        server.games += TestGame(1, "Game", "psx", TestFile("a.bin", content("a", 40_000)))
        val (few, many) = listOf(1, 50).map { count ->
            repeat(count) { device.put("${Staging.FOLDER}/${Download.nameOf(sha256(content("$count $it")))}", ByteArray(10)) }
            device.refresh()
            device.choose()
            asked = 0
            device.needs()
            asked
        }
        assertEquals(few, many)
    }

    @Test
    fun `an entry point that stays the same is copied`() {
        val game = TestGame(1, "Game", "psx", TestFile("a.bin", content("a", 40_000)), TestFile("a.cue", content("cue", 1_000)))
        server.games += game
        device.sync()
        game.files[0].bytes = content("b", 30_000)
        assertEquals(mapOf("Card" to 31_000L), needs())
    }

    @Test
    fun `a storage Android doesn't name has a need of its own`() {
        storages(internal)
        server.games += TestGame(1, "Game", "psx", TestFile("a.bin", content("a", 40_000)))
        assertEquals(mapOf(null to 40_000L), needs())
        assertNull(device.needs().single().free)
    }

    @Test
    fun `a game goes on where its download began`() {
        val big = TestFile("a.bin", content("a", 4_000_000))
        server.games += TestGame(1, "Big", "psx", big)
        server.games += TestGame(2, "New", "psx", TestFile("b.bin", content("b", 1_000)))
        device.graph.settings.secondTree = TestStorage.pick(device.context, "Games", Volumes.STORAGE_PROVIDER, "primary")
        part(big, 3_000_000)
        free(card = 2_000_000, internal = 9_000_000)
        assertEquals(1_000_000L, needs()["Card"])
        assertEquals(setOf(INSTALLED), device.run().statuses.values.toSet())
        assertEquals(setOf("psx/a.bin"), device.files().keys)
        assertEquals(1, device.card.changes.count { it.startsWith("move ") && big.sha256 in it })
    }
}
