package app.retroarr.sync

import android.net.NetworkCapabilities
import app.retroarr.sync.TestServer.Companion.error
import app.retroarr.sync.sync.GameState
import app.retroarr.sync.sync.Library
import mockwebserver3.MockResponse
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import java.io.File

@RunWith(RobolectricTestRunner::class)
class CatalogTest {
    @get:Rule
    val device = TestDevice()

    private fun addGames(range: LongRange) = range.forEach { id ->
        device.server.games += TestGame(id, "Game $id", "gb", TestFile("$id.gb", content("$id", 10)))
    }

    private fun refreshProblem() = assertThrows(SyncException::class.java) { device.refresh() }.problem

    @Test
    fun `a refresh that breaks off keeps the old catalog`() {
        addGames(1L..3L)
        device.refresh()
        val readAt = device.view().readAt

        addGames(4L..300L)
        device.server.intercept = { if ("cursor" in it.target) MockResponse.Builder().code(502).build() else null }
        assertEquals(Problem.SERVER_ERROR, refreshProblem())
        assertEquals(3, device.view().games.size)
        assertEquals(readAt, device.view().readAt)
        assertEquals(Problem.SERVER_ERROR, device.graph.settings.catalogProblem)

        device.server.intercept = { null }
        device.refresh()
        assertEquals(300, device.view().games.size)
        assertNull(device.graph.settings.catalogProblem)
    }

    @Test
    fun `the catalog and the choice are still there offline after a restart`() {
        addGames(1L..2L)
        device.refresh()
        device.choose("Game 2")
        device.connect(null)
        device.server.close()
        device.restart()

        val view = device.view()
        assertEquals(listOf("Game 1", "Game 2"), view.games.map { it.title })
        assertEquals(setOf("2-main"), view.chosen)
        assertNotNull(view.readAt)
        assertEquals(Problem.OFFLINE, refreshProblem())
        assertEquals(2, device.view().games.size)

        device.connect(NetworkCapabilities.TRANSPORT_WIFI)
        assertEquals(Problem.UNREACHABLE, refreshProblem())
        assertEquals(2, device.view().games.size)
    }

    @Test
    fun `reasons of the server are kept, known or not`() {
        device.server.games += TestGame(1, "Broken", "psx", state = "incomplete", problems = listOf("missing_file" to "track 2 is missing"))
        device.server.games += TestGame(2, "Odd", "psx", state = "unsupported", problems = listOf("something_new" to "a new reason"))
        device.server.games += TestGame(3, "Future", "psx", state = "archived", problems = listOf("later" to "comes later"))
        device.refresh()
        val games = device.view().games.associateBy { it.title }
        for ((title, reason) in listOf("Broken" to "track 2 is missing", "Odd" to "a new reason", "Future" to "comes later")) {
            assertEquals(GameState.NOT_OFFERED, games[title]!!.state)
            assertEquals(reason, games[title]!!.plan!!.detail)
            assertEquals(false, games[title]!!.canBeChosen)
        }
    }

    @Test
    fun `another server starts with its own catalog and choice`() {
        addGames(1L..2L)
        device.refresh()
        device.choose("Game 1")
        TestServer().use { other ->
            Library(device.graph).pair(other.address, other.code)
            assertNull(device.view().readAt)
            assertEquals(emptySet<String>(), device.view().chosen)
            assertEquals(0, device.graph.queue.entries().size)
            Library(device.graph).refresh()
            assertTrue(other.requests.isNotEmpty())
        }
        device.pair()
        assertEquals(setOf("1-main"), device.view().chosen)
    }

    @Test
    fun `a refresh with a withdrawn access says so and keeps everything`() {
        addGames(1L..1L)
        device.sync()
        device.server.revoked = true
        assertEquals(Problem.ACCESS_WITHDRAWN, refreshProblem())
        assertEquals(Problem.ACCESS_WITHDRAWN, device.graph.settings.catalogProblem)
        assertEquals(GameState.PRESENT, device.game("Game 1").state)

        device.server.revoked = false
        device.pair()
        device.refresh()
        assertEquals(GameState.PRESENT, device.game("Game 1").state)
    }

    @Test
    fun `an unknown error or a game without files loses neither the pairing nor the catalog`() {
        addGames(1L..1L)
        device.sync()
        device.server.games += TestGame(2, "Empty", "gb", state = "hashing")
        device.refresh()
        assertEquals(GameState.NOT_OFFERED, device.game("Empty").state)

        for (status in listOf(401, 403, 503)) {
            device.server.intercept = { TestServer.error(status, "server_busy", "Moving the database") }
            assertEquals(if (status == 503) Problem.SERVER_ERROR else Problem.SERVER_SAYS, refreshProblem())
            assertEquals(GameState.PRESENT, device.game("Game 1").state)
        }
        device.server.intercept = { null }
        device.refresh()
        assertNull(device.graph.settings.catalogProblem)
    }

    @Test
    fun `the network is only judged by its kind`() {
        val networks = device.graph.networks
        assertNull(networks.problem(anyNetwork = false))
        device.connect(NetworkCapabilities.TRANSPORT_ETHERNET)
        assertNull(networks.problem(anyNetwork = false))
        device.connect(NetworkCapabilities.TRANSPORT_CELLULAR)
        assertEquals(Problem.WRONG_NETWORK, networks.problem(anyNetwork = false))
        assertNull(networks.problem(anyNetwork = true))
        device.connect(null)
        assertEquals(Problem.OFFLINE, networks.problem(anyNetwork = true))
    }

    @Test
    fun `without a readable token the user is asked to pair again`() {
        addGames(1L..1L)
        device.refresh()
        TestKeystore.keys.clear()
        device.restart()
        assertEquals(Problem.NOT_PAIRED, refreshProblem())
        assertEquals(1, device.view().games.size)
    }

    @Test
    fun `an old RetroArr without device sync does not look like a withdrawn access`() {
        device.server.intercept = { MockResponse.Builder().code(401).body("""{"error":"Missing or invalid API key."}""").build() }
        assertEquals(Problem.NO_DEVICE_SYNC, refreshProblem())
        device.server.intercept = { error(401, "device_unauthorized") }
        assertEquals(Problem.ACCESS_WITHDRAWN, refreshProblem())
    }

    @Test
    fun `games without a server cost no question to the card each`() {
        addGames(1L..30L)
        device.sync()
        device.graph.library.disconnect()
        File(device.roms, "gb").listFiles()!!.first().delete()
        device.card.queries = 0
        assertEquals(29, device.view().games.count { it.state == GameState.UNASSIGNED })
        assertTrue("${device.card.queries}", device.card.queries < 10)

        device.card.gone = true
        device.card.queries = 0
        assertEquals(29, device.view().games.count { it.state == GameState.UNASSIGNED })
        assertTrue("${device.card.queries}", device.card.queries < 10)
    }
}
