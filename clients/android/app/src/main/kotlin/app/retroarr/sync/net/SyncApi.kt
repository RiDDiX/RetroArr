package app.retroarr.sync.net

import app.retroarr.sync.BuildConfig
import app.retroarr.sync.Problem
import app.retroarr.sync.StopSignal
import app.retroarr.sync.SyncException
import org.json.JSONException
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.Closeable
import java.io.IOException
import java.io.InputStream
import java.net.URI
import java.net.URISyntaxException
import java.net.URLEncoder
import java.security.cert.CertPathValidatorException
import java.security.cert.CertificateException
import java.security.cert.CertificateExpiredException
import java.security.cert.CertificateNotYetValidException
import javax.net.ssl.HttpsURLConnection
import javax.net.ssl.SSLException
import javax.net.ssl.SSLPeerUnverifiedException

/** Talks to one server. Follows no redirect, so the token stays there. */
class SyncApi(
    private val server: ServerAddress,
    private val token: String?,
    private val stop: StopSignal = StopSignal(),
) {
    fun pair(code: String): Pairing {
        val answer = json("pair", JSONObject().put("code", code.trim()))
        val token = answer.text("token")
        if (token == null || !TOKEN.matches(token)) throw SyncException(Problem.SERVER_ERROR)
        return Pairing(answer.text("deviceName").orEmpty(), token)
    }

    /** Reads all pages. When the library changes in between, the server wants a new start. */
    fun manifest(): Manifest {
        repeat(MAX_STARTS) {
            try {
                return allPages()
            } catch (e: SyncException) {
                if (e.problem != Problem.CATALOG_CHANGED) throw e
            }
            stop.sleep(RESTART_PAUSE)
        }
        throw SyncException(Problem.CATALOG_CHANGED)
    }

    /**
     * The current state of the games the user chose. The server calculates their checksums before all others.
     * A game that is missing in the result is no longer assigned to this device.
     */
    fun games(ids: Collection<Long>): List<GameSet> =
        ids.distinct().chunked(PAGE_SIZE).flatMap { page("manifest?gameIds=" + it.joinToString(",")).sets }

    /** The same for games and BIOS files the app already knows. */
    fun current(sets: Collection<GameSet>): List<GameSet> {
        val (bios, games) = sets.partition { it.isBios }
        return games(games.map { it.gameId }) + if (bios.isEmpty()) emptyList() else bios()
    }

    fun bios(): List<GameSet> = read { json("bios").optJSONArray("files").objects().map(GameSet::ofBios) }

    /** Opens a file at [offset]. The answer starts at zero when the server sends the whole file instead. */
    fun open(set: GameSet, file: RemoteFile, offset: Long): Download {
        val path = (if (set.isBios) "bios/" else "files/") + encode(file.id)
        val connection = connect(path)
        try {
            connection.setRequestProperty("Accept-Encoding", "identity")
            if (offset > 0) {
                connection.setRequestProperty("Range", "bytes=$offset-")
                connection.setRequestProperty("If-Range", "\"${file.sha256}\"")
            }
            return stop.abortable(connection::disconnect) {
                explained {
                    val status = connection.responseCode
                    if (status != 200 && status != 206) throw refusal(connection, status)
                    // A proxy that compresses or rewrites the file also changes or drops the ETag.
                    if (connection.getHeaderField("ETag") != "\"${file.sha256}\"") {
                        throw SyncException(Problem.OTHER_VERSION, file.path)
                    }
                    if (status == 206 && connection.getHeaderField("Content-Range") !=
                        "bytes $offset-${file.size - 1}/${file.size}"
                    ) {
                        throw SyncException(Problem.RANGE_REJECTED, file.path)
                    }
                    Download(connection, connection.inputStream, if (status == 206) offset else 0, stop)
                }
            }
        } catch (e: Exception) {
            connection.disconnect()
            throw e
        }
    }

    private fun allPages(): Manifest {
        val first = page("manifest?limit=$PAGE_SIZE")
        val sets = LinkedHashMap<String, GameSet>()
        first.sets.associateByTo(sets, GameSet::setId)
        var cursor = first.nextCursor
        while (cursor != null) {
            stop.check()
            val page = page("manifest?limit=$PAGE_SIZE&cursor=" + encode(cursor))
            if (page.revision != first.revision) throw SyncException(Problem.CATALOG_CHANGED)
            val before = sets.size
            page.sets.associateByTo(sets, GameSet::setId)
            // Without this a server that repeats itself would keep the app here for ever.
            if (sets.size == before) throw SyncException(Problem.SERVER_ERROR)
            cursor = page.nextCursor
        }
        return Manifest(first.revision, first.collections, sets.values.toList())
    }

    private class Page(
        val revision: String,
        val collections: List<String>,
        val sets: List<GameSet>,
        val nextCursor: String?,
    )

    private fun page(path: String): Page = read {
        val answer = json(path)
        Page(
            revision = answer.getString("revision"),
            collections = answer.optJSONArray("collections").objects().mapNotNull { it.text("name") },
            sets = answer.getJSONArray("items").objects().map(GameSet::parse).filterNot { it.isBios },
            nextCursor = answer.text("nextCursor"),
        )
    }

    private fun <T> read(action: () -> T): T = try {
        action()
    } catch (e: JSONException) {
        throw SyncException(Problem.SERVER_ERROR, cause = e)
    }

    private fun json(path: String, body: JSONObject? = null): JSONObject {
        val connection = connect(path)
        try {
            connection.setRequestProperty("Accept", "application/json")
            val text = stop.abortable(connection::disconnect) {
                explained {
                    if (body != null) {
                        connection.doOutput = true
                        connection.setRequestProperty("Content-Type", "application/json")
                        connection.outputStream.use { it.write(body.toString().toByteArray()) }
                    }
                    val status = connection.responseCode
                    if (status != 200) throw refusal(connection, status)
                    connection.inputStream.use { it.text(MAX_JSON) }
                }
            }
            val answer = parseObject(text) ?: throw SyncException(Problem.NO_DEVICE_SYNC)
            return when (answer.optInt("apiVersion")) {
                API_VERSION -> answer
                0 -> throw SyncException(Problem.NO_DEVICE_SYNC)
                else -> throw SyncException(Problem.NEWER_SERVER)
            }
        } finally {
            connection.disconnect()
        }
    }

    private fun connect(path: String): HttpsURLConnection {
        val connection = server.endpoint(path).openConnection() as HttpsURLConnection
        connection.instanceFollowRedirects = false
        connection.useCaches = false
        connection.connectTimeout = 15_000
        // A disk of the server that sleeps needs several seconds before the first byte.
        connection.readTimeout = 60_000
        connection.setRequestProperty("User-Agent", "RetroArr-Sync/" + BuildConfig.VERSION_NAME)
        if (token != null) connection.setRequestProperty("Authorization", "Bearer $token")
        return connection
    }

    private fun refusal(connection: HttpsURLConnection, status: Int): SyncException {
        if (status in 300..399) {
            return SyncException(Problem.REDIRECT, targetHost(connection.getHeaderField("Location")))
        }
        val body = connection.errorStream?.use { it.text(MAX_ERROR) }.orEmpty()
        val answer = parseObject(body)
        val code = answer?.text("code")
        return when (code) {
            "invalid_code" -> SyncException(Problem.INVALID_CODE)
            "invalid_cursor", "manifest_changed" -> SyncException(Problem.CATALOG_CHANGED)
            "invalid_request" -> SyncException(Problem.REQUEST_REFUSED, "invalid_request")
            "file_not_found" -> SyncException(Problem.FILE_GONE)
            "file_not_ready" -> SyncException(Problem.FILE_NOT_READY)
            "file_unavailable" -> SyncException(Problem.FILE_UNAVAILABLE)
            else -> when {
                status == 401 && code == "device_unauthorized" -> SyncException(Problem.ACCESS_WITHDRAWN)
                status == 416 -> SyncException(Problem.RANGE_REJECTED)
                status == 429 -> SyncException(Problem.TOO_MANY_ATTEMPTS, connection.getHeaderField("Retry-After"))
                // Codes of a later RetroArr. An error 5xx passes, so a sync waits for that.
                status >= 500 -> SyncException(
                    Problem.SERVER_ERROR, listOfNotNull("HTTP $status", answer?.message(code)).joinToString(": "),
                )
                code != null -> SyncException(Problem.SERVER_SAYS, answer.message(code))
                // A RetroArr without device sync asks for its API key, any other web server doesn't know the path.
                status == 401 || status == 404 || status == 405 -> SyncException(Problem.NO_DEVICE_SYNC)
                else -> SyncException(Problem.SERVER_ERROR, "HTTP $status")
            }
        }
    }

    private fun JSONObject.message(code: String?): String? =
        (text("error") ?: text("message") ?: code)?.replace(CONTROL, " ")?.take(MAX_MESSAGE)

    private fun targetHost(location: String?): String? = try {
        location?.let { URI(it).host }
    } catch (e: URISyntaxException) {
        null
    }

    private fun <T> explained(action: () -> T): T = try {
        action()
    } catch (e: SyncException) {
        throw e
    } catch (e: IOException) {
        stop.check()
        throw explain(e)
    }

    companion object {
        const val API_VERSION = 1
        const val PAGE_SIZE = 200
        private const val MAX_STARTS = 5
        private const val RESTART_PAUSE = 1_000L
        private const val MAX_JSON = 64 shl 20
        private const val MAX_ERROR = 64 shl 10
        private const val MAX_MESSAGE = 300
        private val CONTROL = Regex("\\p{Cntrl}+")
        private val TOKEN = Regex("[\\x21-\\x7E]+")

        private fun encode(id: String) = URLEncoder.encode(id, "UTF-8").replace("+", "%20")

        internal fun explain(e: IOException): SyncException {
            val chain = generateSequence<Throwable>(e) { it.cause }.take(10).toList()
            val problem = when {
                chain.any { it is CertificateExpiredException || it is CertificateNotYetValidException } ->
                    Problem.CERTIFICATE_DATE
                chain.any { it is SSLPeerUnverifiedException } -> Problem.CERTIFICATE_NAME
                chain.any { it is CertPathValidatorException || it is CertificateException } ->
                    Problem.CERTIFICATE_UNTRUSTED
                chain.any { it is SSLException } -> Problem.TLS_FAILED
                else -> Problem.UNREACHABLE
            }
            return SyncException(problem, e.javaClass.simpleName, e)
        }

        private fun InputStream.text(limit: Int): String {
            val result = ByteArrayOutputStream()
            val buffer = ByteArray(16 shl 10)
            while (true) {
                val count = read(buffer)
                if (count < 0) return result.toString("UTF-8")
                result.write(buffer, 0, count)
                if (result.size() > limit) throw SyncException(Problem.SERVER_ERROR)
            }
        }
    }
}

/** The body of a file, from byte [offset] on. */
class Download(
    private val connection: HttpsURLConnection,
    private val stream: InputStream,
    val offset: Long,
    private val stop: StopSignal,
) : Closeable {

    /**
     * Fills [buffer] and hands it to [take] until the answer ends. A read brings only a few KiB, and each
     * write to a picked folder goes through Android's media service. What came before a failure or a stop is handed
     * over as well.
     */
    fun forEach(buffer: ByteArray, take: (Int) -> Unit) = stop.abortable(connection::disconnect) {
        var filled = 0
        var since = System.nanoTime()
        fun hand() {
            val count = filled
            filled = 0
            if (count > 0) take(count)
            since = System.nanoTime()
        }
        try {
            while (true) {
                val count = try {
                    stream.read(buffer, filled, buffer.size - filled)
                } catch (e: IOException) {
                    stop.check()
                    throw SyncApi.explain(e)
                }
                if (count < 0) break
                filled += count
                // On a slow connection the progress still moves, and a kill costs no more than this.
                if (filled == buffer.size || System.nanoTime() - since > MAX_WAIT) hand()
                stop.check()
            }
        } finally {
            hand()
        }
    }

    override fun close() = connection.disconnect()

    private companion object {
        const val MAX_WAIT = 1_000_000_000L
    }
}
