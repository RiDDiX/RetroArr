package app.retroarr.sync.sync

import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import java.util.concurrent.CopyOnWriteArraySet

enum class Work {
    PREPARING,
    COMPARING,
    LOADING,
    COPYING,

    /** The server still calculates checksums. */
    WAITING,

    /** The connection broke off. */
    RECONNECTING,
}

/** What a run is doing. Bytes are those of the present game, [allDone] and [allBytes] those of the run. */
data class Progress(
    val work: Work,
    val setId: String? = null,
    val title: String? = null,
    val game: Int = 0,
    val games: Int = 0,
    val done: Long = 0,
    val bytes: Long = 0,
    val allDone: Long = 0,
    val allBytes: Long = 0,
    val perSecond: Long = 0,
) {
    val percent get() = percent(done, bytes)
    val allPercent get() = percent(allDone, allBytes)

    private fun percent(part: Long, whole: Long) = if (whole > 0) (part * 100 / whole).coerceIn(0, 100).toInt() else 0
}

/** Tells the screens and the notification, on the main thread. [progress] is null while nothing runs. */
class ProgressHub {
    fun interface Listener {
        fun onProgress(progress: Progress?)
    }

    private val main = Handler(Looper.getMainLooper())
    private val listeners = CopyOnWriteArraySet<Listener>()
    private val announce = Runnable { listeners.forEach { it.onProgress(progress) } }

    @Volatile
    var progress: Progress? = null
        private set

    private var announced = 0L

    fun add(listener: Listener) {
        listeners += listener
        listener.onProgress(progress)
    }

    fun remove(listener: Listener) {
        listeners -= listener
    }

    /** Bytes arrive much faster than anybody can read, so equal kinds of work are only announced now and then. */
    @Synchronized
    fun set(new: Progress?) {
        val old = progress
        progress = new
        val now = SystemClock.elapsedRealtime()
        val same = old != null && new != null && old.work == new.work && old.setId == new.setId
        if (same && now - announced < INTERVAL) return
        announced = now
        announce()
    }

    /** Also for changes that are no progress, like the end of a run. */
    fun announce() {
        main.removeCallbacks(announce)
        main.post(announce)
    }

    private companion object {
        const val INTERVAL = 400L
    }
}
