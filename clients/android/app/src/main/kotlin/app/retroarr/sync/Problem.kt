package app.retroarr.sync

import android.system.ErrnoException
import android.system.OsConstants
import java.io.IOException

/** Everything that can go wrong. The database keeps the name, `ui/Texts.kt` has the explanation for the user. */
enum class Problem {
    ADDRESS_INVALID,
    ADDRESS_NOT_HTTPS,
    OFFLINE,
    WRONG_NETWORK,
    UNREACHABLE,
    CERTIFICATE_UNTRUSTED,
    CERTIFICATE_NAME,
    CERTIFICATE_DATE,
    TLS_FAILED,
    REDIRECT,
    NO_DEVICE_SYNC,
    NEWER_SERVER,
    SERVER_ERROR,
    REQUEST_REFUSED,
    NOT_PAIRED,
    INVALID_CODE,
    TOO_MANY_ATTEMPTS,
    ACCESS_WITHDRAWN,
    KEYSTORE,
    CATALOG_CHANGED,
    NOT_STARTED,

    SERVER_SAYS,
    NOT_ASSIGNED,
    HASHING,
    NOT_OFFERED,
    FILE_GONE,
    FILE_NOT_READY,
    FILE_UNAVAILABLE,
    OTHER_VERSION,
    RANGE_REJECTED,
    CHECKSUM,
    NO_FOLDER,
    FOLDER_PERMISSION,
    FOLDER_GONE,
    NAME_REFUSED,
    STORAGE_REFUSED,
    READ_BACK,
    NO_SPACE,
    FILE_TOO_LARGE,
    FOREIGN_FILE,
    TWO_GAMES,
    NOT_CONFIRMED,
    UNSAFE_PATH,
    ;

    /** The connection or the pairing is the problem, so the next game would fail the same way. */
    val endsRun get() = this <= NOT_STARTED
}

/** [detail] is shown to the user: a file name, a status, a foreign host. Never a token, a code or the address. */
class SyncException(val problem: Problem, val detail: String? = null, cause: Throwable? = null) :
    IOException(problem.name, cause)

/** What the storage itself has said about a write, null when it is something else. */
internal fun Throwable.storageLimit(): Problem? = when {
    isNoSpace() -> Problem.NO_SPACE
    // FAT32 ends at 4 GB.
    causes().any { it is ErrnoException && it.errno == OsConstants.EFBIG || "EFBIG" in it.message.orEmpty() } -> Problem.FILE_TOO_LARGE
    else -> null
}

private fun Throwable.causes() = generateSequence(this) { it.cause }.take(10)

internal fun Throwable.isNoSpace() = causes().any {
    it is ErrnoException && (it.errno == OsConstants.ENOSPC || it.errno == OsConstants.EDQUOT) ||
        it.message.orEmpty().let { text -> "ENOSPC" in text || "No space left" in text }
}
