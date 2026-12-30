package app.retroarr.sync.ui

import android.content.Context
import android.text.format.DateUtils
import android.text.format.Formatter
import app.retroarr.sync.Problem
import app.retroarr.sync.R
import app.retroarr.sync.files.Place
import app.retroarr.sync.store.QueueEntry
import app.retroarr.sync.store.QueueStatus
import app.retroarr.sync.store.RunState
import app.retroarr.sync.sync.Game
import app.retroarr.sync.sync.GameState
import app.retroarr.sync.sync.Progress
import app.retroarr.sync.sync.SpaceNeed
import app.retroarr.sync.sync.Work

/** The words for what the other layers only have names for. */
class Texts(private val context: Context) {

    fun size(bytes: Long): String = Formatter.formatShortFileSize(context, bytes)

    fun games(count: Int): String = context.resources.getQuantityString(R.plurals.games, count, count)

    fun date(time: Long): String = DateUtils.formatDateTime(
        context, time, DateUtils.FORMAT_SHOW_DATE or DateUtils.FORMAT_SHOW_TIME or DateUtils.FORMAT_ABBREV_ALL,
    )

    /** What is going on, for the notification and the panel. */
    fun work(progress: Progress?): String = when (progress?.work) {
        null, Work.PREPARING -> text(R.string.work_preparing)
        Work.COMPARING -> text(R.string.work_comparing, progress.title.orEmpty())
        Work.LOADING -> text(R.string.work_loading, progress.title.orEmpty())
        Work.COPYING -> text(R.string.work_copying, progress.title.orEmpty())
        Work.WAITING -> text(R.string.work_waiting)
        Work.RECONNECTING -> text(R.string.work_reconnecting)
    }

    fun overall(progress: Progress): String = listOfNotNull(
        text(R.string.progress_games, progress.game, progress.games).takeIf { progress.games > 0 },
        text(R.string.progress_bytes, size(progress.allDone), size(progress.allBytes)).takeIf { progress.allBytes > 0 },
        text(R.string.progress_speed, size(progress.perSecond)).takeIf { progress.perSecond > 0 },
        timeLeft(progress),
    ).joinToString(" · ")

    private fun timeLeft(progress: Progress): String? {
        if (progress.perSecond <= 0) return null
        val minutes = (progress.allBytes - progress.allDone) / progress.perSecond / 60 + 1
        return when {
            minutes < 60 -> text(R.string.minutes_left, minutes)
            else -> text(R.string.hours_left, minutes / 60, minutes % 60)
        }
    }

    fun run(state: RunState, problem: Problem?, detail: String?): String = when (state) {
        RunState.NONE -> ""
        RunState.SCHEDULED -> text(R.string.run_scheduled)
        RunState.RUNNING -> text(R.string.work_preparing)
        RunState.PAUSED -> text(R.string.run_paused)
        RunState.CANCELLED -> text(R.string.run_cancelled)
        RunState.FINISHED -> text(R.string.run_finished)
        RunState.INTERRUPTED -> text(R.string.run_interrupted) + problem?.let { " " + problem(it, detail) }.orEmpty()
    }

    fun counts(entries: List<QueueEntry>): String = listOf(
        QueueStatus.INSTALLED to R.string.count_installed,
        QueueStatus.PRESENT to R.string.count_present,
        QueueStatus.SKIPPED to R.string.count_skipped,
        QueueStatus.FAILED to R.string.count_failed,
        QueueStatus.WAITING to R.string.count_waiting,
    ).mapNotNull { (status, name) ->
        val count = entries.count { it.status == status }
        if (count == 0) null else text(name, count)
    }.joinToString(", ")

    fun state(game: Game): String = when (game.state) {
        GameState.ABSENT -> text(R.string.state_absent)
        GameState.PRESENT -> text(R.string.state_present)
        GameState.OUTDATED -> text(R.string.state_outdated)
        GameState.CHANGED -> text(R.string.state_changed)
        GameState.UNCHECKED -> text(R.string.state_unchecked)
        GameState.CONFLICT -> text(R.string.state_conflict)
        GameState.HASHING -> text(R.string.state_hashing)
        GameState.NOT_OFFERED -> (if (game.installed?.files.orEmpty().any { it.current }) text(R.string.state_present) + " · " else "") +
            text(R.string.state_not_offered) +
            game.set?.problems?.firstOrNull()?.message?.let { ": $it" }.orEmpty()
        GameState.NO_FOLDER -> game.plan?.problem?.let { problem(it, game.plan.detail) } ?: text(R.string.state_no_folder)
        GameState.UNASSIGNED -> text(R.string.state_unassigned)
    }

    fun place(place: Place): String = placeAlone(place) + place.second?.let { "\n" + placeAlone(it) }.orEmpty()

    private fun placeAlone(place: Place): String = when {
        place.path != null -> place.path + if (place.isNew) text(R.string.folder_is_new) else ""
        place.problem != null -> problem(place.problem.problem, place.problem.detail)
        else -> text(R.string.choose_folder)
    }

    fun space(need: SpaceNeed): String {
        val place = need.label ?: text(R.string.target_folder)
        val free = need.free ?: return text(R.string.space_unknown, place, size(need.needed))
        return text(if (need.fits) R.string.space_fits else R.string.space_short, place, size(need.needed), size(free))
    }

    fun problem(problem: Problem, detail: String?): String {
        val name = detail.orEmpty()
        return when (problem) {
            Problem.ADDRESS_INVALID -> text(R.string.problem_address_invalid)
            Problem.ADDRESS_NOT_HTTPS -> text(R.string.problem_address_not_https)
            Problem.OFFLINE -> text(R.string.problem_offline)
            Problem.WRONG_NETWORK -> text(R.string.problem_wrong_network)
            Problem.UNREACHABLE -> text(R.string.problem_unreachable)
            Problem.CERTIFICATE_UNTRUSTED -> text(R.string.problem_certificate_untrusted)
            Problem.CERTIFICATE_NAME -> text(R.string.problem_certificate_name)
            Problem.CERTIFICATE_DATE -> text(R.string.problem_certificate_date)
            Problem.TLS_FAILED -> text(R.string.problem_tls_failed)
            Problem.REDIRECT -> text(R.string.problem_redirect, detail ?: text(R.string.another_address))
            Problem.NO_DEVICE_SYNC -> text(R.string.problem_no_device_sync)
            Problem.NEWER_SERVER -> text(R.string.problem_newer_server)
            Problem.SERVER_ERROR -> with(R.string.problem_server_error, detail)
            Problem.REQUEST_REFUSED -> with(R.string.problem_request_refused, detail)
            Problem.SERVER_SAYS -> text(R.string.problem_server_says, name)
            Problem.NOT_PAIRED -> text(R.string.problem_not_paired)
            Problem.INVALID_CODE -> text(R.string.problem_invalid_code)
            Problem.TOO_MANY_ATTEMPTS -> detail?.toIntOrNull()?.let {
                context.resources.getQuantityString(R.plurals.problem_too_many_attempts, it, it)
            } ?: text(R.string.problem_too_many_attempts)
            Problem.ACCESS_WITHDRAWN -> text(R.string.problem_access_withdrawn)
            Problem.KEYSTORE -> text(R.string.problem_keystore)
            Problem.CATALOG_CHANGED -> text(R.string.problem_catalog_changed)
            Problem.NOT_STARTED -> text(R.string.problem_not_started)
            Problem.NOT_ASSIGNED -> text(R.string.problem_not_assigned)
            Problem.HASHING -> text(R.string.problem_hashing)
            Problem.NOT_OFFERED -> with(R.string.state_not_offered, detail)
            Problem.FILE_GONE -> text(R.string.problem_file_gone)
            Problem.FILE_NOT_READY -> text(R.string.problem_file_not_ready)
            Problem.FILE_UNAVAILABLE -> text(R.string.problem_file_unavailable)
            Problem.OTHER_VERSION -> text(R.string.problem_other_version, name)
            Problem.RANGE_REJECTED -> text(R.string.problem_range_rejected, name)
            Problem.CHECKSUM -> text(R.string.problem_checksum, name)
            Problem.NO_FOLDER -> text(R.string.problem_no_folder, name)
            Problem.FOLDER_PERMISSION -> text(R.string.problem_folder_permission)
            Problem.FOLDER_GONE -> text(R.string.problem_folder_gone)
            Problem.NAME_REFUSED -> text(R.string.problem_name_refused, name)
            Problem.STORAGE_REFUSED -> with(R.string.problem_storage_refused, detail)
            Problem.READ_BACK -> text(R.string.problem_read_back, name)
            Problem.NO_SPACE -> with(R.string.problem_no_space, detail)
            Problem.FILE_TOO_LARGE -> text(R.string.problem_file_too_large)
            Problem.FOREIGN_FILE -> text(R.string.problem_foreign_file, name)
            Problem.TWO_GAMES -> text(
                R.string.problem_two_games, name.substringBefore('\n'), name.substringAfter('\n', ""),
            )
            Problem.NOT_CONFIRMED -> text(R.string.problem_not_confirmed, name)
            Problem.UNSAFE_PATH -> text(R.string.problem_unsafe_path, name)
        }
    }

    /** The sentence alone, or with what else is known. */
    private fun with(id: Int, detail: String?) = text(id) + detail?.let { " ($it)" }.orEmpty()

    private fun text(id: Int, vararg values: Any): String = context.getString(id, *values)
}
