package app.retroarr.sync

import app.retroarr.sync.TestServer.Companion.brokenOff
import app.retroarr.sync.TestServer.Companion.error
import app.retroarr.sync.TestServer.Companion.json
import app.retroarr.sync.net.GameSet
import app.retroarr.sync.net.ServerAddress
import app.retroarr.sync.net.SetState
import app.retroarr.sync.net.SyncApi
import app.retroarr.sync.sync.Retries
import mockwebserver3.MockResponse
import org.json.JSONArray
import org.json.JSONObject
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import java.net.SocketTimeoutException
import java.net.UnknownHostException
import java.security.cert.CertPathValidatorException
import java.security.cert.CertificateException
import java.security.cert.CertificateExpiredException
import java.security.cert.CertificateNotYetValidException
import javax.net.ssl.SSLException
import javax.net.ssl.SSLHandshakeException
import javax.net.ssl.SSLPeerUnverifiedException

@RunWith(RobolectricTestRunner::class)
class SyncApiTest {
    private lateinit var server: TestServer

    @Before
    fun start() {
        TestServer.installAuthority()
        server = TestServer()
    }

    @After
    fun stop() {
        server.close()
        TestServer.removeAuthority()
    }

    private fun api(token: String? = server.token, address: String = server.address) =
        SyncApi(ServerAddress.parse(address), token, TestStop())

    private fun failure(action: () -> Unit) = assertThrows(SyncException::class.java) { action() }

    @Test
    fun `pairing gives a token for the code`() {
        val pairing = api(null).pair(" k7qf m2xp ")
        assertEquals("Test handheld", pairing.deviceName)
        assertEquals(server.token, pairing.token)
        val request = server.requests.single()
        assertEquals("POST", request.method)
        assertEquals("/retro/api/v3/sync/v1/pair", request.target)
        assertNull(request.headers["Authorization"])
    }

    @Test
    fun `a wrong code and too many attempts have their own messages`() {
        assertEquals(Problem.INVALID_CODE, failure { api(null).pair("AAAA-BBBB") }.problem)
        server.intercept = { error(429, "too_many_attempts").newBuilder().addHeader("Retry-After", "30").build() }
        val refused = failure { api(null).pair(server.code) }
        assertEquals(Problem.TOO_MANY_ATTEMPTS, refused.problem)
        assertEquals("30", refused.detail)
    }

    @Test
    fun `an unusable token is refused before it gets into a header`() {
        server.intercept = { json(JSONObject().put("apiVersion", 1).put("token", "a\nb")) }
        val refused = failure { api(null).pair(server.code) }
        assertEquals(Problem.SERVER_ERROR, refused.problem)
        assertFalse("a\nb" in refused.toString())
    }

    @Test
    fun `other servers are told apart from a withdrawn access`() {
        server.intercept = { MockResponse.Builder().code(401).body("""{"error":"Missing or invalid API key."}""").build() }
        assertEquals(Problem.NO_DEVICE_SYNC, failure { api().manifest() }.problem)
        assertEquals(Problem.NO_DEVICE_SYNC, failure { api(null).pair(server.code) }.problem)
        server.intercept = { MockResponse.Builder().addHeader("Content-Type", "text/html").body("<html>Login</html>").build() }
        assertEquals(Problem.NO_DEVICE_SYNC, failure { api().manifest() }.problem)
        assertEquals(Problem.NO_DEVICE_SYNC, failure { api(null).pair(server.code) }.problem)
        server.intercept = { MockResponse.Builder().code(404).build() }
        assertEquals(Problem.NO_DEVICE_SYNC, failure { api().manifest() }.problem)

        server.intercept = { null }
        assertEquals(Problem.ACCESS_WITHDRAWN, failure { api("another").manifest() }.problem)
    }

    @Test
    fun `errors keep the code of the server`() {
        server.intercept = { error(400, "invalid_request") }
        failure { api().games(listOf(1)) }.let {
            assertEquals(Problem.REQUEST_REFUSED, it.problem)
            assertEquals("invalid_request", it.detail)
        }
        server.intercept = { MockResponse.Builder().code(502).body("Bad gateway").build() }
        failure { api().manifest() }.let {
            assertEquals(Problem.SERVER_ERROR, it.problem)
            assertEquals("HTTP 502", it.detail)
        }
        server.intercept = { json(JSONObject().put("apiVersion", 2).put("items", JSONArray())) }
        assertEquals(Problem.NEWER_SERVER, failure { api().manifest() }.problem)
    }

    @Test
    fun `an unknown code shows what the server says`() {
        server.intercept = { error(503, "server_busy", "RetroArr is moving\nits database.") }
        failure { api(null).pair(server.code) }.let {
            assertEquals(Problem.SERVER_ERROR, it.problem)
            assertEquals("HTTP 503: RetroArr is moving its database.", it.detail)
        }
        for (status in listOf(400, 401, 403, 404, 409)) {
            server.intercept = { error(status, "bios_file", "This is a BIOS file.") }
            failure { api().manifest() }.let {
                assertEquals(Problem.SERVER_SAYS, it.problem)
                assertEquals("This is a BIOS file.", it.detail)
            }
        }
        // Only a 401 speaks about the pairing.
        for (status in listOf(403, 409, 503)) {
            server.intercept = { error(status, "device_unauthorized") }
            assertFalse(failure { api().manifest() }.problem == Problem.ACCESS_WITHDRAWN)
        }
    }

    @Test
    fun `a certificate nobody vouches for is refused`() {
        TestServer.removeAuthority()
        assertEquals(Problem.CERTIFICATE_UNTRUSTED, failure { api().manifest() }.problem)
        assertEquals(Problem.CERTIFICATE_UNTRUSTED, failure { api(null).pair(server.code) }.problem)
        assertEquals(0, server.requests.size)
    }

    @Test
    fun `a certificate for another name or time is refused`() {
        for (certificate in listOf(
            TestServer.certificate("other.example"), TestServer.certificate("localhost", 1_000, 2_000_000),
        )) {
            TestServer(certificate).use { other ->
                failure { api(address = other.address).manifest() }
                assertEquals(0, other.requests.size)
            }
        }
    }

    @Test
    fun `tells the user what is wrong with a connection`() {
        // As Android reports them. A JVM words some of them differently.
        fun handshake(cause: Throwable) = SSLHandshakeException("Handshake failed").apply { initCause(CertificateException(cause)) }
        for ((error, problem) in listOf(
            SSLPeerUnverifiedException("Hostname nas not verified") to Problem.CERTIFICATE_NAME,
            handshake(CertPathValidatorException("Trust anchor for certification path not found.")) to Problem.CERTIFICATE_UNTRUSTED,
            handshake(CertPathValidatorException("timestamp check failed", CertificateExpiredException())) to Problem.CERTIFICATE_DATE,
            handshake(CertPathValidatorException("timestamp check failed", CertificateNotYetValidException())) to Problem.CERTIFICATE_DATE,
            SSLHandshakeException("Connection closed by peer") to Problem.TLS_FAILED,
            UnknownHostException("Unable to resolve host \"nas.example\"") to Problem.UNREACHABLE,
            SocketTimeoutException("timeout") to Problem.UNREACHABLE,
        )) {
            val explained = SyncApi.explain(error)
            assertEquals(problem, explained.problem)
            assertEquals(error.javaClass.simpleName, explained.detail)
        }
    }

    @Test
    fun `a redirect is an error and the token stays here`() {
        TestServer().use { other ->
            for (status in listOf(301, 302, 303, 307, 308)) {
                server.intercept = {
                    MockResponse.Builder().code(status).addHeader("Location", other.address + "/api/v3/sync/v1/manifest").build()
                }
                val refused = failure { api().manifest() }
                assertEquals(Problem.REDIRECT, refused.problem)
                assertEquals("localhost", refused.detail)
                assertEquals(Problem.REDIRECT, failure { api(null).pair(server.code) }.problem)
            }
            assertEquals(0, other.requests.size)
        }
    }

    @Test
    fun `reads all pages`() {
        for (id in 1L..450L) server.games += TestGame(id, "Game $id", "gb", TestFile("$id.gb", content("$id", 10)))
        assertEquals((1L..450L).map { "$it-main" }, api().manifest().sets.map { it.setId })
        assertEquals(3, server.requests.size)
        assertTrue(server.requests.all { it.target.startsWith("/retro/api/v3/sync/v1/manifest?limit=200") })
    }

    @Test
    fun `starts again when the library changes between two pages`() {
        for (id in 1L..300L) server.games += TestGame(id, "Game $id", "gb", TestFile("$id.gb", content("$id", 10)))
        server.intercept = { request ->
            // Changes once, right before the second page is asked for.
            if ("cursor" in request.target && server.revision == "r1") {
                server.revision = "r2"
                server.games += TestGame(301, "New", "gb", TestFile("new.gb", content("new", 10)))
            }
            null
        }
        val manifest = api().manifest()
        assertEquals("r2", manifest.revision)
        assertEquals(301, manifest.sets.size)
        assertEquals(4, server.requests.size)
    }

    @Test
    fun `gives up when the library never stands still`() {
        server.intercept = { error(400, "invalid_cursor") }
        assertEquals(Problem.CATALOG_CHANGED, failure { api().manifest() }.problem)
        assertEquals(5, server.requests.size)
    }

    @Test
    fun `a server that repeats a page does not hold the app`() {
        server.intercept = {
            json(
                JSONObject().put("apiVersion", 1).put("revision", "r").put("nextCursor", "r.1")
                    .put("items", JSONArray().put(TestGame(1, "Same", "gb", TestFile("a.gb", content("a"))).json())),
            )
        }
        assertEquals(Problem.SERVER_ERROR, failure { api().manifest() }.problem)
    }

    @Test
    fun `asks for chosen games in parts of 200`() {
        for (id in 1L..450L) server.games += TestGame(id, "Game $id", "gb", TestFile("$id.gb", content("$id", 10)))
        assertEquals(449, api().games((1L..449L) + 999).size)
        assertEquals(listOf(200, 200, 50), server.requests.map { it.url.queryParameter("gameIds")!!.split(",").size })
    }

    @Test
    fun `reads an item, unknown states and fields included`() {
        val item = TestGame(4, "Game", "psx", TestFile("a.cue", content("cue")), TestFile("a.bin", content("bin")))
        val json = item.json().put("entryPoint", "a.cue")
        GameSet.parse(json).let { set ->
            assertEquals(SetState.READY, set.state)
            assertEquals(listOf("a.bin", "a.cue"), set.files.map { it.path })
            assertEquals(1997, set.year)
        }
        assertEquals(SetState.UNKNOWN, GameSet.parse(JSONObject(json.toString()).put("state", "resting")).state)
        // Ready, but without what it takes to check a download.
        for (missing in listOf("version", "entryPoint")) {
            assertEquals(SetState.UNKNOWN, GameSet.parse(JSONObject(json.toString()).apply { remove(missing) }).state)
        }
        for (state in listOf("ready", "hashing")) for (files in listOf(null, JSONObject.NULL, JSONArray())) {
            val empty = GameSet.parse(JSONObject(json.toString()).put("state", state).put("files", files))
            assertEquals(SetState.UNKNOWN, empty.state)
            assertFalse(empty.canBeChosen)
        }
        val badHash = JSONObject(json.toString()).apply { getJSONArray("files").getJSONObject(0).put("sha256", "../x") }
        assertEquals(SetState.UNKNOWN, GameSet.parse(badHash).state)
    }

    @Test
    fun `a TLS connection that breaks is waited for, a wrong certificate is not`() {
        val stop = TestStop()
        val retries = Retries(stop) {}
        retries.pause(SyncApi.explain(SSLException("Read error: ssl=0x7b: I/O error during system call, Software caused connection abort")))
        assertEquals(1_000, stop.slept)
        assertThrows(SyncException::class.java) { retries.pause(SyncApi.explain(SSLPeerUnverifiedException("localhost"))) }
        assertEquals(1_000, stop.slept)
    }

    @Test
    fun `a file comes in full buffers, also what was left before a failure or a stop`() {
        val file = TestFile("Game.gb", content("game", 1_000_000))
        server.games += TestGame(1, "Game", "gb", file)
        val stop = TestStop()
        val api = SyncApi(ServerAddress.parse(server.address), server.token, stop)
        val set = api.games(listOf(1)).single()

        fun load(onCount: (Int) -> Unit = {}): List<Int> {
            val buffer = ByteArray(300_000)
            val counts = mutableListOf<Int>()
            var size = 0
            fun check(count: Int) {
                assertTrue(buffer.copyOf(count).contentEquals(file.bytes.copyOfRange(size, size + count)))
                size += count
                counts += count
                onCount(count)
            }
            try {
                api.open(set, set.files.single(), 0).use { it.forEach(buffer, ::check) }
            } catch (e: SyncException) {
                assertEquals(Problem.UNREACHABLE, e.problem)
            } catch (e: StoppedException) {
                // As wanted.
            }
            return counts
        }
        assertEquals(listOf(300_000, 300_000, 300_000, 100_000), load())

        server.intercept = { if ("/files/" in it.target) server.file(it, file.bytes).brokenOff() else null }
        val broken = load()
        assertEquals(300_000, broken.first())
        assertTrue("$broken", broken.size > 1 && broken.last() in 1 until 300_000)

        server.intercept = { null }
        assertEquals(listOf(300_000), load { stop.stop(StopSignal.Reason.PAUSED) })
    }
}
