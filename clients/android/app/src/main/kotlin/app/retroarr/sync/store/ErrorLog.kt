package app.retroarr.sync.store

import app.retroarr.sync.Problem

class LoggedError(val at: Long, val problem: Problem, val detail: String?)

/** The last errors, for the diagnosis text. */
class ErrorLog(private val database: Database) {

    fun add(problem: Problem, detail: String?) = database.transaction {
        database.change(
            "INSERT INTO error_log (at, problem, detail) VALUES (?, ?, ?)",
            // The diagnosis text has no names of hosts.
            System.currentTimeMillis(), problem.name, detail.takeIf { problem != Problem.REDIRECT },
        )
        database.change("DELETE FROM error_log WHERE rowid <= (SELECT MAX(rowid) FROM error_log) - $KEEP")
    }

    fun last(): List<LoggedError> =
        database.query("SELECT at, problem, detail FROM error_log ORDER BY rowid DESC") {
            LoggedError(it.getLong(0), Problem.valueOf(it.getString(1)), it.textOrNull(2))
        }

    private companion object {
        const val KEEP = 20
    }
}
