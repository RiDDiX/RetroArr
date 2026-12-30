package app.retroarr.sync

import android.content.ContextWrapper
import android.os.Environment
import android.os.Process
import android.os.storage.StorageManager
import app.retroarr.sync.store.PlatformFolder
import app.retroarr.sync.store.QueueStatus.INSTALLED
import app.retroarr.sync.store.QueueStatus.PRESENT
import app.retroarr.sync.sync.GameState
import app.retroarr.sync.sync.Space
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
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

/** The base folder is on the card, the second one on the internal storage. */
@RunWith(RobolectricTestRunner::class)
class SecondFolderTest {
    @get:Rule
    val device = TestDevice(AUTHORITY)

    @get:Rule
    val temp = TemporaryFolder()

    private val server get() = device.server
    private val games by lazy { temp.newFolder("Games") }

    @Before
    fun addStorage() {
        val internal = temp.newFolder("internal")
        val card = temp.newFolder("card")
        for (folder in listOf(internal, card)) ShadowEnvironment.setExternalStorageState(folder, Environment.MEDIA_MOUNTED)
        shadowOf(device.context.getSystemService(StorageManager::class.java)).addStorageVolume(
            StorageVolumeBuilder("card", card, "Card", Process.myUserHandle(), Environment.MEDIA_MOUNTED)
                .setFsUuid(TestStorage.ROOT).build(),
        )
        // Robolectric knows only one storage.
        device.graph.database.close()
        (device.context as SyncApp).graph = Graph(object : ContextWrapper(device.context) {
            override fun getExternalFilesDirs(type: String?) = arrayOf(internal, card)
        })
        device.card.others["primary"] = games.parentFile!!
        device.graph.settings.secondTree = TestStorage.pick(device.context, "Games", AUTHORITY, "primary")
        assertEquals(listOf("primary", TestStorage.ROOT), device.graph.volumes.all().map { it.id })
        free(card = 100_000_000, internal = 50_000_000)
    }

    private fun free(card: Long, internal: Long) {
        for (volume in device.graph.volumes.all()) {
            val blocks = ((if (volume.id == "primary") internal else card) + Space.RESERVE) / ShadowStatFs.BLOCK_SIZE
            ShadowStatFs.registerStats(volume.staging.parentFile!!, 1 shl 20, blocks.toInt(), blocks.toInt())
        }
    }

    private fun game(id: Long, title: String, size: Int = 1_000) =
        TestGame(id, title, "switch", TestFile("$title.nsp", content(title, size))).also { server.games += it }

    private fun internal() = games.walkTopDown().filter { it.isFile }.map { it.relativeTo(games).path }.toSet()

    @Test
    fun `a new game goes where more is free`() {
        game(1, "One")
        assertEquals(INSTALLED, device.sync().statuses["One"])
        assertEquals(setOf("switch/One.nsp"), device.files().keys)

        free(card = 50_000_000, internal = 100_000_000)
        game(2, "Two")
        assertEquals(mapOf("One" to PRESENT, "Two" to INSTALLED), device.sync().statuses)
        assertEquals(setOf("switch/One.nsp"), device.files().keys)
        assertEquals(setOf("switch/Two.nsp"), internal())
        assertEquals(GameState.PRESENT, device.game("Two").state)
        assertEquals(emptyList<File>(), device.staged())
    }

    @Test
    fun `games of one run share the room of both storages`() {
        free(card = 9_000_000, internal = 8_000_000)
        for (id in 1L..3) game(id, "Small $id", 1_000_000)
        game(4, "Big", 4_000_000)
        game(5, "Other", 3_500_000)
        device.refresh()
        device.choose()
        val view = device.view()
        assertTrue(device.graph.space.needs(view.games.map { it.plan!! }).run { size == 2 && all { it.fits } })
        assertEquals(17_000_000.0 + 2 * Space.RESERVE, view.free!!.toDouble(), 10_000.0)
        assertEquals(setOf(INSTALLED), device.run().statuses.values.toSet())
        assertTrue("switch/Big.nsp" in device.files())
        assertTrue("switch/Other.nsp" in internal())
        assertEquals(5, device.files().size + internal().size)
    }

    @Test
    fun `a game stays on the storage it is on`() {
        val own = game(1, "Own")
        val old = game(2, "Old")
        File(games, "Switch").mkdir()
        File(games, "Switch/Own.nsp").writeBytes(own.files[0].bytes)
        free(card = 1_000_000, internal = 100_000_000)
        device.graph.settings.secondTree.let { second ->
            device.graph.settings.secondTree = null
            device.sync("Old")
            device.graph.settings.secondTree = second
        }
        old.files[0].bytes = content("new", 2_000)
        device.refresh()
        device.choose()
        assertEquals(GameState.OUTDATED, device.game("Old").state)
        device.graph.queue.run { device.view().games.forEach { confirm(it.setId, it.plan!!.replaceToken) } }
        assertEquals(mapOf("Own" to PRESENT, "Old" to INSTALLED), device.run().statuses)
        assertEquals(mapOf("switch/Old.nsp" to old.files[0].sha256), device.files())
        assertEquals(setOf("Switch/Own.nsp"), internal())
    }

    @Test
    fun `without the card nothing that could be on it is loaded again`() {
        game(1, "Card")
        device.sync()
        free(card = 1_000_000, internal = 100_000_000)
        game(2, "Internal")
        device.sync()
        device.card.gone = true
        game(3, "New")
        val results = device.sync()
        assertEquals(PRESENT, results["Internal"]!!.status)
        assertEquals(Problem.FOLDER_GONE, results["Card"]!!.problem)
        assertEquals(Problem.FOLDER_GONE, results["New"]!!.problem)
        assertEquals(setOf("switch/Internal.nsp"), internal())
    }

    @Test
    fun `the copy with the content of the server counts`() {
        val game = game(1, "Game")
        device.put("switch/Game.nsp", content("mine", 1_000))
        File(games, "switch").mkdir()
        File(games, "switch/Game.nsp").writeBytes(game.files[0].bytes)
        // Same size on both, so the first look only learns what the base folder has.
        assertEquals(Problem.FOREIGN_FILE, device.sync()["Game"]!!.problem)
        assertEquals(PRESENT, device.sync()["Game"]!!.status)
        assertEquals(0, server.fileRequests.size)
    }

    @Test
    fun `a platform with a folder of its own does not use the second one`() {
        free(card = 1_000_000, internal = 100_000_000)
        File(device.roms.parentFile, "Other").mkdirs()
        device.graph.platformFolders.set(
            "switch", PlatformFolder(TestStorage.pick(device.context, "Other", AUTHORITY), ""),
        )
        game(1, "One")
        assertEquals(INSTALLED, device.sync().statuses["One"])
        assertTrue(File(device.roms.parentFile, "Other/One.nsp").exists())
        assertEquals(emptySet<String>(), internal())
    }

    private companion object {
        const val AUTHORITY = "com.android.externalstorage.documents"
    }
}
