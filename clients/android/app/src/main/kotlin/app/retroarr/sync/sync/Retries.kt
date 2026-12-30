package app.retroarr.sync.sync

import app.retroarr.sync.Problem
import app.retroarr.sync.StopSignal
import app.retroarr.sync.SyncException

/** Bridges a gap in the Wi-Fi or a restart of the server, so that a sync over night doesn't end there. */
class Retries(private val stop: StopSignal, private val onPause: () -> Unit) {
    private var failures = 0

    fun succeeded() {
        failures = 0
    }

    /** Waits longer each time. Fails with [e] when waiting doesn't help. */
    fun pause(e: SyncException, attempts: Int = Int.MAX_VALUE) {
        if (e.problem !in TEMPORARY || failures >= minOf(attempts, PAUSES.size)) throw e
        onPause()
        stop.sleep(PAUSES[failures++])
    }

    companion object {
        /** Enough for a server that is switched on but doesn't answer the first time. */
        const val FEW = 3

        /** Ten minutes, as long as a router or a server needs for an update. */
        private val PAUSES = longArrayOf(1, 2, 5, 10, 20, 30, 60, 60, 60, 60, 60, 60, 60, 60, 60)
            .map { it * 1_000 }.toLongArray()

        /**
         * A proxy without the server behind it answers 404 or 502. A connection that breaks is an error of TLS for
         * Android as well; a certificate that isn't right has its own problem. RetroArr limits only the pairing, but a proxy can limit all.
         */
        private val TEMPORARY = setOf(
            Problem.OFFLINE, Problem.WRONG_NETWORK, Problem.UNREACHABLE, Problem.TLS_FAILED, Problem.SERVER_ERROR,
            Problem.NO_DEVICE_SYNC, Problem.FILE_UNAVAILABLE, Problem.RANGE_REJECTED,
            Problem.TOO_MANY_ATTEMPTS,
        )
    }
}
