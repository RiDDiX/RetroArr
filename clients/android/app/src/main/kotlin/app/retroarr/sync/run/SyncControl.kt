package app.retroarr.sync.run

import android.content.Context
import android.database.sqlite.SQLiteException
import android.os.Build
import android.os.Handler
import android.os.Looper
import app.retroarr.sync.Graph
import app.retroarr.sync.Problem
import app.retroarr.sync.StopSignal
import app.retroarr.sync.StopSignal.Reason
import app.retroarr.sync.store.RunState
import app.retroarr.sync.sync.SyncEngine
import java.util.concurrent.Callable
import java.util.concurrent.Executors

/** Starts, pauses and ends runs. There is one at a time, and it goes on without the screens. For the main thread. */
class SyncControl(private val context: Context, private val graph: Graph) {
    private val worker = Executors.newSingleThreadExecutor()
    private val main = Handler(Looper.getMainLooper())
    private val notifier = Notifier(context)
    private var current: StopSignal? = null

    /** Android has been asked to start a service, and it hasn't come yet. */
    private var isLaunched = false

    /** Screens the user can see. While there is one, the end of a run needs no notification. */
    var screens = 0
        set(value) {
            field = value
            if (value > 0) notifier.clearResult()
        }

    /** What the settings say about a run is only right as long as the process of that run lives. */
    val state: RunState
        get() {
            val state = graph.settings.runState
            return when {
                current != null -> RunState.RUNNING
                state !in UNFINISHED -> state
                isLaunched || isPending() -> RunState.SCHEDULED
                else -> RunState.INTERRUPTED
            }
        }

    /** Pause or cancel is on its way. */
    val isStopping get() = current?.reason != null

    /** Hands the queue to Android, which starts [run] from a service. [bytes] is what will be loaded, if known. */
    fun start(bytes: Long? = null) {
        if (current != null) return
        graph.settings.setRun(RunState.SCHEDULED)
        isLaunched = true
        val accepted = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            SyncJobService.schedule(context, graph.settings.anyNetwork, bytes)
        } else {
            SyncService.start(context)
        }
        if (!accepted) refused()
        graph.progress.announce()
    }

    /** A waiting job keeps the network it was planned for, also when the setting has changed since. */
    fun replan() {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.UPSIDE_DOWN_CAKE) return
        // Android takes such a job only from an app the user can see.
        if (screens == 0 || state != RunState.SCHEDULED) return
        if (SyncJobService.needsWifi(context) == graph.settings.anyNetwork) start()
    }

    /** Android didn't let the service work. */
    fun refused() {
        isLaunched = false
        graph.settings.setRun(RunState.INTERRUPTED, Problem.NOT_STARTED)
        graph.progress.announce()
    }

    fun pause() = stop(Reason.PAUSED, RunState.PAUSED)

    fun cancel() = stop(Reason.CANCELLED, RunState.CANCELLED)

    private fun stop(reason: Reason, state: RunState) {
        val run = current
        if (run != null) {
            run.stop(reason)
        } else {
            isLaunched = false
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) SyncJobService.cancel(context)
            graph.settings.setRun(state)
        }
        graph.progress.announce()
    }

    /** Works through the queue for the service that keeps the process alive. [onEnd] tells it to let go. */
    fun run(onEnd: () -> Unit): StopSignal {
        val stop = StopSignal()
        current = stop
        isLaunched = false
        worker.execute {
            SyncEngine(graph, stop, graph.progress::set).run()
            graph.progress.set(null)
            main.post {
                // Android can start the next run before the one it stopped has come to its end.
                if (current === stop) current = null
                onEnd()
                // Android can have put a job it stopped into its queue again, before or after the user's decision.
                val isOver = stop.reason == Reason.PAUSED || stop.reason == Reason.CANCELLED
                if (isOver) current?.stop(stop.reason!!)
                if (isOver && Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) SyncJobService.cancel(context)
                // The decision can also come after the run has noted that Android stopped it.
                if (isOver && graph.settings.runState == RunState.INTERRUPTED) {
                    graph.settings.setRun(if (stop.reason == Reason.PAUSED) RunState.PAUSED else RunState.CANCELLED)
                }
                val goesOn = stop.reason == Reason.INTERRUPTED && (state == RunState.SCHEDULED || state == RunState.RUNNING)
                if (screens == 0 && current == null && !goesOn) notifier.result(graph.settings, graph.queue.entries())
                // A job that has just ended counts as waiting until Android has heard of it.
                main.post {
                    replan()
                    graph.progress.announce()
                }
            }
        }
        return stop
    }

    /** Finishes or takes back what a killed process left in the game folders. [done] is called if there was something. */
    fun settle(done: () -> Unit) = worker.execute {
        try {
            if (graph.journal.open().isEmpty()) return@execute
            graph.publisher(graph.targets(), StopSignal()).recover()
            graph.staging.removeEmptyFolders()
            main.post(done)
        } catch (e: SQLiteException) {
            // The storage of the app is full, for example. The next start tries again.
        }
    }

    /** Waits for [work], which no sync disturbs: one that starts meanwhile comes after it. */
    fun <T> alone(work: () -> T): T = worker.submit(Callable { runCatching(work) }).get().getOrThrow()

    private fun isPending() =
        Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE && SyncJobService.isPending(context)

    private companion object {
        val UNFINISHED = setOf(RunState.SCHEDULED, RunState.RUNNING, RunState.INTERRUPTED)
    }
}
