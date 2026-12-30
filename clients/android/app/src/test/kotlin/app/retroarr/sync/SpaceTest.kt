package app.retroarr.sync

import android.os.StatFs
import app.retroarr.sync.store.PlatformFolder
import app.retroarr.sync.sync.GameState
import app.retroarr.sync.sync.Space
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.shadows.ShadowStatFs
import java.io.File

@RunWith(RobolectricTestRunner::class)
class SpaceTest {
    /** Android's own provider, the only one that tells the volume of a folder. */
    @get:Rule
    val device = TestDevice("com.android.externalstorage.documents")

    private val server get() = device.server
    private val reserve = Space.RESERVE

    private fun needs() = device.graph.space.needs(
        device.view().run { games.filter { it.setId in chosen }.map { it.plan!! } },
    )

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
        // The card is not the volume of the staging area here, so each has its own need.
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
