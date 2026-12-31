package app.retroarr.sync.store

import android.net.Uri
import app.retroarr.sync.files.Download
import app.retroarr.sync.net.GameSet
import app.retroarr.sync.net.RemoteFile
import org.json.JSONObject
import java.util.UUID

/** What a killed process leaves behind depends on how far it was. */
enum class Phase {
    /** New files are written under temporary names, the game is as before. After a kill they go away. */
    WRITING,

    /** All new files are complete, old ones make room for them. After a kill this goes on. */
    SWAPPING,

    /** The new files are taken away again and the old ones come back. After a kill this goes on. */
    UNDOING,

    /** The game is installed, only old files are left to delete. */
    TIDYING,
}

/** How far one file is. */
enum class Step {
    NONE,

    /** The old file has stepped aside. Where nothing can be renamed: it is being deleted. */
    ROOM_MADE,

    /** The file is about to get its final name. */
    PLACING,

    /** The file under the final name is the app's, but not complete yet. Only where nothing can be renamed. */
    FILLING,

    /** The file is complete under its final name. */
    PLACED,
}

class PublicationFile(
    val id: Long,
    val path: String,
    val size: Long,
    val sha256: String,
    val tempName: String,
    /** The file to replace, and the name it has until the new one is in place. */
    val oldName: String?,
    val asideName: String?,
    /** The provider can't rename. */
    var direct: Boolean,
    var step: Step,
) {
    /** The download itself goes into the folder. Until then it lies in the staging area under [tempName]. */
    val isMoved get() = tempName == Download.nameOf(sha256)
    val folder get() = path.substringBeforeLast('/', "")
    val name get() = path.substringAfterLast('/')
}

/** One game on its way into the target folder. The entry point is the last of [files]. */
class Publication(
    val id: Long,
    val server: String,
    val set: GameSet,
    val tree: Uri,
    val subfolder: String,
    var phase: Phase,
    val files: List<PublicationFile>,
) {
    /** False once an old file is deleted for good, which only happens where the provider can't rename. */
    val canUndo get() = files.none { it.direct && it.oldName != null && it.step != Step.NONE }

    /**
     * It goes on after a restart, and its downloads are not yet all in the target folder. While tidying they should be,
     * but a card can lose the last moves when the power goes.
     */
    val needsDownloads
        get() = (phase == Phase.SWAPPING || phase == Phase.TIDYING) && files.any { it.direct || it.isMoved }
}

/** Remembers which documents the app is working on, so that a restart touches these and no others. */
class Journal(private val database: Database) {

    /** [files] has with each new file the name of the file it replaces, and that of the download if it is moved. */
    fun begin(server: String, set: GameSet, tree: Uri, subfolder: String, files: List<Triple<RemoteFile, String?, String?>>) =
        database.transaction {
            database.change(
                "INSERT INTO publication (server, item, tree, subfolder, phase) VALUES (?, ?, ?, ?, ?)",
                server, set.json, tree.toString(), subfolder, Phase.WRITING.name,
            )
            val id = database.query("SELECT last_insert_rowid()") { it.getLong(0) }.first()
            for ((file, oldName, movable) in files) {
                val mark = UUID.randomUUID().toString().take(8)
                database.change(
                    """INSERT INTO publication_file (publication, path, size, sha256, temp_name, old_name, aside_name, step)
                        VALUES (?, ?, ?, ?, ?, ?, ?, ?)""",
                    id, if (subfolder.isEmpty()) file.path else "$subfolder/${file.path}", file.size, file.sha256,
                    movable ?: ".retroarr-$mark.new", oldName, oldName?.let { ".retroarr-$mark.old" }, Step.NONE.name,
                )
            }
            load("WHERE id = ?", id).single()
        }

    fun open(): List<Publication> = load("ORDER BY id")

    /**
     * SHA-256 of the downloads that have to stay for games that go on after a restart. One that is moved only helps in
     * the picked folder it lies in, so with a [tree] those of other folders don't count.
     */
    fun neededDownloads(tree: Uri? = null): Set<String> = open().filter { it.needsDownloads }.flatMapTo(HashSet()) {
        it.files.filter { file -> !file.isMoved || tree == null || it.tree == tree }.map { file -> file.sha256 }
    }

    fun phase(publication: Publication, phase: Phase) {
        database.change("UPDATE publication SET phase = ? WHERE id = ?", phase.name, publication.id)
        publication.phase = phase
    }

    fun step(file: PublicationFile, step: Step) {
        database.change("UPDATE publication_file SET step = ? WHERE id = ?", step.name, file.id)
        file.step = step
    }

    fun direct(file: PublicationFile) {
        database.change("UPDATE publication_file SET direct = 1 WHERE id = ?", file.id)
        file.direct = true
    }

    fun remove(publication: Publication) = database.change("DELETE FROM publication WHERE id = ?", publication.id)

    private fun load(where: String, vararg values: Any) =
        database.query("SELECT id, server, item, tree, subfolder, phase FROM publication $where", *values) {
            Publication(
                id = it.getLong(0),
                server = it.getString(1),
                set = GameSet.parse(JSONObject(it.getString(2))),
                tree = Uri.parse(it.getString(3)),
                subfolder = it.getString(4),
                phase = Phase.valueOf(it.getString(5)),
                files = files(it.getLong(0)),
            )
        }

    private fun files(publication: Long) = database.query(
        """SELECT id, path, size, sha256, temp_name, old_name, aside_name, direct, step
            FROM publication_file WHERE publication = ? ORDER BY id""",
        publication,
    ) {
        PublicationFile(
            id = it.getLong(0),
            path = it.getString(1),
            size = it.getLong(2),
            sha256 = it.getString(3),
            tempName = it.getString(4),
            oldName = it.textOrNull(5),
            asideName = it.textOrNull(6),
            direct = it.getInt(7) == 1,
            step = Step.valueOf(it.getString(8)),
        )
    }
}
