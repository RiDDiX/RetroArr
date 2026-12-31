package app.retroarr.sync.store

import android.annotation.SuppressLint
import android.content.Context
import android.content.SharedPreferences
import android.net.Uri
import app.retroarr.sync.Problem

/** How the last run ended, or that it still goes on. [SCHEDULED] waits for Android to begin. */
enum class RunState { NONE, SCHEDULED, RUNNING, PAUSED, INTERRUPTED, CANCELLED, FINISHED }

/** The few values that are no table. */
class Settings(context: Context) {
    private val values: SharedPreferences = context.getSharedPreferences("settings", Context.MODE_PRIVATE)

    var server: String?
        get() = values.getString("server", null)
        set(value) = put { putString("server", value) }

    var deviceName: String?
        get() = values.getString("deviceName", null)
        set(value) = put { putString("deviceName", value) }

    /** The folder the platform folders are in. */
    var baseTree: Uri?
        get() = values.getString("baseTree", null)?.let(Uri::parse)
        set(value) = put { putString("baseTree", value?.toString()) }

    /** Another folder like the base folder, mostly on another storage. */
    var secondTree: Uri?
        get() = values.getString("secondTree", null)?.let(Uri::parse)
        set(value) = put { putString("secondTree", value?.toString()) }

    var anyNetwork: Boolean
        get() = values.getBoolean("anyNetwork", false)
        set(value) = put { putBoolean("anyNetwork", value) }

    var syncBios: Boolean
        get() = values.getBoolean("syncBios", false)
        set(value) = put { putBoolean("syncBios", value) }

    /** Android shows the question for the notification permission only a few times. */
    var askedForNotifications: Boolean
        get() = values.getBoolean("askedForNotifications", false)
        set(value) = put { putBoolean("askedForNotifications", value) }

    /** Why the catalog could not be read the last time, null when it was. */
    var catalogProblem: Problem?
        get() = problem("catalogProblem")
        set(value) = put { putString("catalogProblem", value?.name) }

    val runState: RunState
        get() = RunState.entries.find { it.name == values.getString("runState", null) } ?: RunState.NONE

    /** Why the run was interrupted. */
    val runProblem: Problem?
        get() = problem("runProblem")

    val runDetail: String?
        get() = values.getString("runDetail", null)

    fun setRun(state: RunState, problem: Problem? = null, detail: String? = null) = put {
        putString("runState", state.name)
        putString("runProblem", problem?.name)
        putString("runDetail", detail)
    }

    /** Where the time of the last run that loaded something went, for the diagnosis. */
    var lastTransfer: String?
        get() = values.getString("lastTransfer", null)
        set(value) = put { putString("lastTransfer", value) }

    private fun problem(name: String) = Problem.entries.find { it.name == values.getString(name, null) }

    // commit() because the process can be gone right after the call.
    @SuppressLint("ApplySharedPref")
    private fun put(change: SharedPreferences.Editor.() -> Unit) {
        values.edit().apply(change).commit()
    }
}
