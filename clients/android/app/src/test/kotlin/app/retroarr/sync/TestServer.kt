package app.retroarr.sync

import app.retroarr.sync.files.hex
import mockwebserver3.Dispatcher
import mockwebserver3.MockResponse
import mockwebserver3.MockWebServer
import mockwebserver3.RecordedRequest
import mockwebserver3.SocketEffect
import okhttp3.tls.HandshakeCertificates
import okhttp3.tls.HeldCertificate
import okio.Buffer
import org.json.JSONArray
import org.json.JSONObject
import java.io.Closeable
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.security.MessageDigest
import java.util.concurrent.CopyOnWriteArrayList
import javax.net.ServerSocketFactory
import javax.net.ssl.HttpsURLConnection

fun sha256(bytes: ByteArray) = MessageDigest.getInstance("SHA-256").digest(bytes).hex()

/** Content made for the tests, the same for the same [seed]. */
fun content(seed: String, size: Int = 1000) = ByteArray(size) { i -> (seed.hashCode() * 31 + i * 7 + i / 251).toByte() }

class TestFile(val path: String, var bytes: ByteArray) {
    val sha256 get() = sha256(bytes)
}

class TestGame(
    val id: Long,
    val title: String,
    val slug: String,
    vararg files: TestFile,
    var setId: String = "$id-main",
    var state: String = "ready",
    val problems: List<Pair<String, String>> = emptyList(),
) {
    /** The entry point is the last one. */
    var files = files.toList()

    fun fileId(file: TestFile) = "$id-" + sha256(file.path.toByteArray()).take(12)

    fun json() = JSONObject()
        .put("gameId", id)
        .put("setId", setId)
        .put("title", title)
        .put("year", 1997)
        .put("platform", JSONObject().put("id", 1).put("slug", slug).put("name", slug.uppercase()).put("folder", slug).put("folderNames", JSONArray(listOf(slug))))
        .put("collectionIds", JSONArray(listOf(7)))
        .put("type", "single")
        .put("state", state)
        .put("size", files.sumOf { it.bytes.size })
        .put("futureField", "ignored")
        .also { json ->
            if (files.isNotEmpty()) json.put("entryPoint", files.last().path)
            if (state == "ready") json.put("version", sha256(files.joinToString { it.path + it.sha256 }.toByteArray()))
            json.put("files", JSONArray(files.map { file ->
                JSONObject().put("id", fileId(file)).put("path", file.path).put("size", file.bytes.size)
                    .also { if (state != "hashing") it.put("sha256", file.sha256) }
            }))
            json.put("problems", JSONArray(problems.map { JSONObject().put("code", it.first).put("message", it.second) }))
        }
}

/** Sends small answers at once. Otherwise each request waits 40 ms for the acknowledgement of the one before. */
private object PromptSockets : ServerSocketFactory() {
    override fun createServerSocket(): ServerSocket = object : ServerSocket() {
        override fun accept(): Socket = super.accept().also { it.tcpNoDelay = true }
    }

    override fun createServerSocket(port: Int) = throw UnsupportedOperationException()
    override fun createServerSocket(port: Int, backlog: Int) = throw UnsupportedOperationException()
    override fun createServerSocket(port: Int, backlog: Int, address: InetAddress?) = throw UnsupportedOperationException()
}

/** RetroArr as docs/DEVICE_SYNC_API.md describes it, over TLS and below a base path. */
class TestServer(certificate: HeldCertificate = trusted) : Closeable {
    val games = CopyOnWriteArrayList<TestGame>()
    val bios = CopyOnWriteArrayList<TestFile>()
    val requests = CopyOnWriteArrayList<RecordedRequest>()

    val code = "K7QF-M2XP"
    var token = "token-of-the-device"
    var revoked = false
    var revision = "r1"

    /** Answers instead of the server when it returns something. */
    var intercept: (RecordedRequest) -> MockResponse? = { null }

    private val server = MockWebServer()
    private val apiPath = "/retro/api/v3/sync/v1/"

    init {
        server.serverSocketFactory = PromptSockets
        server.useHttps(HandshakeCertificates.Builder().heldCertificate(certificate, authority.certificate).build().sslSocketFactory())
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                requests += request
                return intercept(request) ?: answer(request)
            }
        }
        server.start()
    }

    val port get() = server.port
    val address get() = "https://localhost:$port/retro"
    val fileRequests get() = requests.filter { "/files/" in it.target || "/bios/" in it.target }

    override fun close() = server.close()

    private fun answer(request: RecordedRequest): MockResponse {
        val url = request.url
        if (!url.encodedPath.startsWith(apiPath)) return MockResponse.Builder().code(404).body("nothing here").build()
        val route = url.encodedPath.removePrefix(apiPath)
        if (route == "pair") {
            val sent = JSONObject(request.body!!.utf8()).getString("code")
            return if (sent.uppercase().filter(Char::isLetterOrDigit) == code.replace("-", "")) {
                json(JSONObject().put("apiVersion", 1).put("deviceId", 3).put("deviceName", "Test handheld").put("token", token))
            } else {
                error(400, "invalid_code")
            }
        }
        if (revoked || request.headers["Authorization"] != "Bearer $token") return error(401, "device_unauthorized")
        return when {
            route == "manifest" -> manifest(request)
            route == "bios" -> json(JSONObject().put("apiVersion", 1).put("files", JSONArray(bios.map {
                JSONObject().put("id", biosId(it)).put("name", it.path).put("size", it.bytes.size).put("sha256", it.sha256)
            })))
            route.startsWith("bios/") -> bios.find { biosId(it) == route.removePrefix("bios/") }
                ?.let { file(request, it.bytes) } ?: error(404, "file_not_found")
            route.startsWith("files/") -> games.firstNotNullOfOrNull { game ->
                game.files.find { game.fileId(it) == route.removePrefix("files/") }
            }?.let { file(request, it.bytes) } ?: error(404, "file_not_found")
            else -> error(404, "not_found")
        }
    }

    private fun biosId(file: TestFile) = "bios-" + sha256(file.path.toByteArray()).take(12)

    private fun manifest(request: RecordedRequest): MockResponse {
        val url = request.url
        val answer = JSONObject().put("apiVersion", 1).put("revision", revision).put("total", games.size)
            .put("collections", JSONArray().put(JSONObject().put("id", 7).put("name", "Offline")))
        val ids = url.queryParameter("gameIds")
        if (ids != null) {
            val wanted = ids.split(",").map(String::toLong)
            return json(answer.put("items", JSONArray(games.filter { it.id in wanted }.map { it.json() })))
        }
        val limit = url.queryParameter("limit")?.toInt() ?: 100
        val cursor = url.queryParameter("cursor")
        if (cursor != null && cursor.substringBefore('.') != revision) return error(409, "manifest_changed")
        val rest = games.sortedBy { it.id }.filter { cursor == null || it.id > cursor.substringAfter('.').toLong() }
        val page = rest.take(limit)
        if (rest.size > limit) answer.put("nextCursor", "$revision.${page.last().id}")
        return json(answer.put("items", JSONArray(page.map { it.json() })))
    }

    fun file(request: RecordedRequest, bytes: ByteArray, etag: String = "\"${sha256(bytes)}\""): MockResponse {
        val from = request.headers["Range"]?.removePrefix("bytes=")?.removeSuffix("-")?.toInt()
        val answer = MockResponse.Builder().addHeader("ETag", etag).addHeader("Accept-Ranges", "bytes")
        return when {
            from == null || request.headers["If-Range"] != etag -> answer.body(Buffer().write(bytes)).build()
            from >= bytes.size -> answer.code(416).addHeader("Content-Range", "bytes */${bytes.size}").build()
            else -> answer.code(206).addHeader("Content-Range", "bytes $from-${bytes.size - 1}/${bytes.size}")
                .body(Buffer().write(bytes, from, bytes.size - from)).build()
        }
    }

    companion object {
        private val authority = HeldCertificate.Builder().commonName("Test CA").certificateAuthority(0).build()

        val trusted: HeldCertificate = certificate("localhost")

        fun certificate(host: String, notBefore: Long = 0, notAfter: Long = 0): HeldCertificate {
            val builder = HeldCertificate.Builder().commonName(host).addSubjectAlternativeName(host).signedBy(authority)
            if (notAfter != 0L) builder.validityInterval(notBefore, notAfter)
            return builder.build()
        }

        /** What a user does by installing the certificate in the settings of Android. */
        fun installAuthority() {
            val certificates = HandshakeCertificates.Builder().addTrustedCertificate(authority.certificate).build()
            HttpsURLConnection.setDefaultSSLSocketFactory(certificates.sslSocketFactory())
        }

        private val untouched = HttpsURLConnection.getDefaultSSLSocketFactory()

        fun removeAuthority() = HttpsURLConnection.setDefaultSSLSocketFactory(untouched)

        fun json(body: JSONObject): MockResponse =
            MockResponse.Builder().addHeader("Content-Type", "application/json").body(body.toString()).build()

        fun error(status: Int, code: String, text: String = "Test"): MockResponse = MockResponse.Builder().code(status)
            .addHeader("Content-Type", "application/json")
            .body(JSONObject().put("code", code).put("error", text).toString()).build()

        /** Breaks the connection after half of the body. */
        fun MockResponse.brokenOff(): MockResponse = newBuilder().onResponseBody(SocketEffect.CloseSocket()).build()
    }
}
