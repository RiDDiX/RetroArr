package app.retroarr.sync.store

import android.database.Cursor
import android.net.Uri
import app.retroarr.sync.files.Doc
import app.retroarr.sync.net.GameSet
import kotlin.math.abs

/** What the app knows about a file in a target folder. */
class LocalFile(
    val id: Long,
    /** The document whatever folder it was reached through, see Doc.key. */
    val document: String,
    val uri: Uri,
    val path: String,
    val size: Long,
    val modified: Long,
    /** Content when the file was read last. */
    val sha256: String,
    /** Content the app wrote, null when the file is not from the app. */
    val written: String?,
) {
    /** FAT keeps only every second second, so a card that was taken out can show another time for the same file. */
    fun isUnchanged(doc: Doc) = doc.size == size && abs(doc.modified - modified) < 2_000
}

class InstalledFile(val file: LocalFile, val current: Boolean)

class InstalledSet(
    val server: String,
    val setId: String,
    val title: String,
    val platform: String,
    val version: String,
    val files: List<InstalledFile>,
)

/** Files and games on the device. Nothing in here is ever deleted because of the server. */
class LocalFiles(private val database: Database) {

    fun all(): Map<String, LocalFile> = files("").associateBy { it.document }

    fun find(document: String): LocalFile? = files("WHERE document = ?", document).firstOrNull()

    /** Notes the content [doc] has now. [written] when the app has just put it there. */
    fun record(doc: Doc, path: String, sha256: String, written: Boolean = false) = database.transaction {
        database.change(
            """INSERT OR IGNORE INTO local_file (document, uri, path, size, modified, sha256)
                VALUES (?, '', '', 0, 0, '')""",
            doc.key,
        )
        database.change(
            """UPDATE local_file SET uri = ?, path = ?, size = ?, modified = ?, sha256 = ?,
                written = COALESCE(?, written) WHERE document = ?""",
            doc.uri.toString(), path, doc.size, doc.modified, sha256, if (written) sha256 else null, doc.key,
        )
    }

    /** For games whose files the user deleted. */
    fun forget(set: InstalledSet) = database.transaction {
        for (it in set.files) database.change("DELETE FROM local_file WHERE id = ?", it.file.id)
        database.change("DELETE FROM installed_set WHERE server = ? AND set_id = ?", set.server, set.setId)
    }

    /**
     * Marks a game as installed with the files [documents], as far as they are known. Files of an older version stay
     * with it as left over.
     */
    fun install(server: String, set: GameSet, documents: Collection<String>) = database.transaction {
        database.change(
            "INSERT OR IGNORE INTO installed_set (server, set_id, title, platform, version) VALUES (?, ?, '', '', '')",
            server, set.setId,
        )
        database.change(
            "UPDATE installed_set SET title = ?, platform = ?, version = ? WHERE server = ? AND set_id = ?",
            set.title, set.platform.name, set.version, server, set.setId,
        )
        val id = "(SELECT id FROM installed_set WHERE server = ? AND set_id = ?)"
        database.change("UPDATE installed_file SET current = 0 WHERE installed = $id", server, set.setId)
        for (document in documents) {
            database.change(
                """INSERT OR REPLACE INTO installed_file (installed, file, current)
                    SELECT $id, id, 1 FROM local_file WHERE document = ?""",
                server, set.setId, document,
            )
        }
    }

    fun installed(): List<InstalledSet> {
        val files = database.query(
            """SELECT f.id, document, uri, path, size, modified, sha256, written, installed, current
                FROM installed_file JOIN local_file f ON f.id = file ORDER BY path""",
        ) { it.getLong(8) to InstalledFile(file(it), it.getInt(9) == 1) }.groupBy({ it.first }, { it.second })
        return database.query("SELECT id, server, set_id, title, platform, version FROM installed_set ORDER BY title") {
            InstalledSet(
                it.getString(1), it.getString(2), it.getString(3), it.getString(4), it.getString(5),
                files[it.getLong(0)].orEmpty(),
            )
        }
    }

    private fun files(where: String, vararg values: Any) = database.query(
        "SELECT id, document, uri, path, size, modified, sha256, written FROM local_file $where", *values, row = ::file,
    )

    private fun file(row: Cursor) = LocalFile(
        id = row.getLong(0),
        document = row.getString(1),
        uri = Uri.parse(row.getString(2)),
        path = row.getString(3),
        size = row.getLong(4),
        modified = row.getLong(5),
        sha256 = row.getString(6),
        written = row.textOrNull(7),
    )
}
