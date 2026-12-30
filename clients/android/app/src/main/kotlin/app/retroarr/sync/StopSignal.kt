package app.retroarr.sync

class StoppedException : RuntimeException()

/** Ends a run from another thread, also while it waits for the network. */
open class StopSignal {
    /** In rising order: a cancel wins over a pause, a pause over a stop by the system. */
    enum class Reason { INTERRUPTED, PAUSED, CANCELLED }

    private val lock = Object()
    private var abort: (() -> Unit)? = null

    @Volatile
    var reason: Reason? = null
        private set

    fun stop(why: Reason) {
        val action = synchronized(lock) {
            if (reason.let { it == null || it < why }) reason = why
            lock.notifyAll()
            abort
        }
        // Closing a connection can write to the network, which Android forbids on the main thread.
        if (action != null) Thread(action).start()
    }

    fun check() {
        if (reason != null) throw StoppedException()
    }

    open fun sleep(millis: Long) {
        synchronized(lock) { if (reason == null) lock.wait(millis) }
        check()
    }

    /** Runs [action]; a stop meanwhile calls [onStop], which has to make it fail. */
    fun <T> abortable(onStop: () -> Unit, action: () -> T): T {
        synchronized(lock) { abort = onStop }
        try {
            check()
            return action()
        } finally {
            synchronized(lock) { abort = null }
        }
    }
}
