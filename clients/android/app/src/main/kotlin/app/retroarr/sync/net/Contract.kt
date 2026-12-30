package app.retroarr.sync.net

import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject

/** The answers of docs/DEVICE_SYNC_API.md. */
class Pairing(val deviceName: String, val token: String)

class Manifest(val revision: String, val collections: List<String>, val sets: List<GameSet>)

/** [HASHING] waits for the server's checksums. Everything after it can't be downloaded. */
enum class SetState { READY, HASHING, INCOMPLETE, UNSUPPORTED, MISSING, UNKNOWN }

class RemoteFile(val id: String, val path: String, val size: Long, val sha256: String?)

class ServerProblem(val code: String, val message: String, val file: String?)

class Platform(val slug: String, val name: String, val folder: String?, val folderNames: List<String>)

/** One game as the server offers it. [json] is the unchanged item, that is what the database keeps. */
class GameSet(
    val setId: String,
    val gameId: Long,
    val title: String,
    val year: Int?,
    val region: String?,
    val platform: Platform,
    val state: SetState,
    val version: String?,
    val size: Long,
    /** The entry point is the last one. */
    val files: List<RemoteFile>,
    val problems: List<ServerProblem>,
    val json: String,
) {
    val isBios get() = platform.slug == BIOS
    val canBeChosen get() = state == SetState.READY || state == SetState.HASHING

    companion object {
        /** Slug of the pseudo platform for BIOS files. No platform of a server has a colon. */
        const val BIOS = ":bios"

        private val SHA256 = Regex("[0-9a-f]{64}")

        fun parse(json: JSONObject): GameSet {
            val files = json.optJSONArray("files").objects().map {
                RemoteFile(
                    id = it.getString("id"),
                    path = it.getString("path"),
                    size = it.getLong("size"),
                    sha256 = it.text("sha256")?.takeIf(SHA256::matches),
                )
            }
            val entryPoint = json.text("entryPoint")
            val platform = json.getJSONObject("platform")
            val state = when (json.text("state")) {
                "ready" -> SetState.READY
                "hashing" -> SetState.HASHING
                "incomplete" -> SetState.INCOMPLETE
                "unsupported" -> SetState.UNSUPPORTED
                "missing" -> SetState.MISSING
                else -> SetState.UNKNOWN
            }
            val version = json.text("version")
            val complete = version != null && files.any { it.path == entryPoint } &&
                files.all { it.sha256 != null && it.size >= 0 }
            val isEmpty = files.isEmpty() && state == SetState.HASHING
            return GameSet(
                setId = json.getString("setId"),
                gameId = json.optLong("gameId"),
                title = json.text("title") ?: json.getString("setId"),
                year = json.optInt("year").takeIf { it > 0 },
                region = json.text("region"),
                platform = Platform(
                    slug = platform.getString("slug"),
                    name = platform.text("name") ?: platform.getString("slug"),
                    folder = platform.text("folder"),
                    folderNames = platform.optJSONArray("folderNames").texts(),
                ),
                state = if (state == SetState.READY && !complete || isEmpty) SetState.UNKNOWN else state,
                version = version,
                size = json.optLong("size"),
                files = files.sortedBy { it.path == entryPoint },
                problems = json.optJSONArray("problems").objects().map {
                    ServerProblem(it.text("code").orEmpty(), it.text("message") ?: it.text("code").orEmpty(), it.text("file"))
                },
                json = json.toString(),
            )
        }

        /** A BIOS file goes through the same steps as a game with one file. */
        fun ofBios(file: JSONObject): GameSet {
            val name = file.getString("name")
            val sha256 = file.text("sha256")
            return parse(
                JSONObject()
                    .put("setId", file.getString("id"))
                    .put("title", name)
                    .put("platform", JSONObject().put("slug", BIOS).put("name", "BIOS"))
                    .put("state", if (sha256 == null) "hashing" else "ready")
                    .putOpt("version", sha256)
                    .put("entryPoint", name)
                    .put("size", file.getLong("size"))
                    .put("files", JSONArray().put(JSONObject(file.toString()).put("path", name))),
            )
        }
    }
}

internal fun JSONObject.text(name: String): String? = if (isNull(name)) null else optString(name).ifEmpty { null }

internal fun JSONArray?.objects(): List<JSONObject> = if (this == null) emptyList() else List(length(), ::getJSONObject)

internal fun JSONArray?.texts(): List<String> = if (this == null) emptyList() else List(length(), ::getString)

internal fun parseObject(text: String): JSONObject? = try {
    JSONObject(text)
} catch (e: JSONException) {
    null
}
