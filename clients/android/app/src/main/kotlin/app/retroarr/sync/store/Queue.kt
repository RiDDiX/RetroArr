package app.retroarr.sync.store

import app.retroarr.sync.Problem
import app.retroarr.sync.sync.SetPlan

/** [WAITING] is the only one that is still to be done. */
enum class QueueStatus { WAITING, INSTALLED, PRESENT, SKIPPED, FAILED }

class QueueEntry(
    val setId: String,
    val title: String,
    val status: QueueStatus,
    val problem: Problem?,
    val detail: String?,
)

/** The games of a run, and what came of them. Survives the process, stays until the next run. */
class Queue(private val database: Database) {

    fun entries(): List<QueueEntry> =
        database.query("SELECT set_id, title, status, problem, detail FROM queue ORDER BY position") {
            QueueEntry(
                setId = it.getString(0),
                title = it.getString(1),
                status = QueueStatus.valueOf(it.getString(2)),
                problem = it.textOrNull(3)?.let(Problem::valueOf),
                detail = it.textOrNull(4),
            )
        }

    fun fill(sets: List<Pair<String, String>>) = database.transaction {
        database.change("DELETE FROM queue")
        sets.forEachIndexed { position, (setId, title) ->
            database.change(
                "INSERT INTO queue (set_id, position, title, status) VALUES (?, ?, ?, ?)",
                setId, position, title, QueueStatus.WAITING.name,
            )
        }
    }

    fun set(setId: String, status: QueueStatus, problem: Problem? = null, detail: String? = null) = database.change(
        "UPDATE queue SET status = ?, problem = ?, detail = ? WHERE set_id = ?", status.name, problem?.name, detail, setId,
    )

    /** What the user allowed to be replaced, see [SetPlan.replaceToken]. */
    fun confirmation(setId: String): String? =
        database.query("SELECT token FROM confirmation WHERE set_id = ?", setId) { it.getString(0) }.firstOrNull()

    fun isConfirmed(plan: SetPlan) = plan.replaceToken != null && plan.replaceToken == confirmation(plan.set.setId)

    fun confirm(setId: String, token: String?) = if (token == null) {
        database.change("DELETE FROM confirmation WHERE set_id = ?", setId)
    } else {
        database.change("INSERT OR REPLACE INTO confirmation (set_id, token) VALUES (?, ?)", setId, token)
    }
}
