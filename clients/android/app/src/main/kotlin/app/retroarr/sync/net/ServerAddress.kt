package app.retroarr.sync.net

import app.retroarr.sync.Problem
import app.retroarr.sync.SyncException
import java.net.IDN
import java.net.URL

/** `https://host[:port][/base/path]` without a slash at the end. */
class ServerAddress private constructor(val base: String) {

    fun endpoint(path: String) = URL("$base/api/v3/sync/v1/$path")

    companion object {
        private const val SCHEME = "https://"
        private val HOST = Regex("""[A-Za-z0-9._-]+|\[[0-9A-Fa-f:.]+]""")
        private val PATH = Regex("""(/[A-Za-z0-9._~!$&'()*+,;=:@%-]+)*""")

        fun parse(text: String): ServerAddress {
            val input = text.trim()
            if (input.startsWith("http://", ignoreCase = true)) throw SyncException(Problem.ADDRESS_NOT_HTTPS)
            if (!input.startsWith(SCHEME, ignoreCase = true)) throw invalid()

            val authority = input.drop(SCHEME.length).substringBefore('/')
            val path = input.drop(SCHEME.length + authority.length).trimEnd('/')
            val name = Regex(""":\d*$""").replace(authority, "")
            val port = authority.drop(name.length).drop(1)
            val host = try {
                IDN.toASCII(name).lowercase()
            } catch (e: IllegalArgumentException) {
                throw invalid()
            }
            val validPort = port.isEmpty() || port.toIntOrNull() in 1..65535
            if (!HOST.matches(host) || !validPort || !PATH.matches(path)) throw invalid()
            if (path.split('/').any { it == "." || it == ".." }) throw invalid()
            return ServerAddress(SCHEME + host + (if (port.isEmpty() || port == "443") "" else ":$port") + path)
        }

        private fun invalid() = SyncException(Problem.ADDRESS_INVALID)
    }
}
