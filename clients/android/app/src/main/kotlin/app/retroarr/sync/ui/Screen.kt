package app.retroarr.sync.ui

import android.app.Activity
import android.database.sqlite.SQLiteException
import android.database.sqlite.SQLiteFullException
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.view.View
import android.view.WindowInsets
import android.widget.Toast
import app.retroarr.sync.Problem
import app.retroarr.sync.R
import app.retroarr.sync.SyncException
import app.retroarr.sync.graph
import java.util.concurrent.ExecutorService
import java.util.concurrent.Executors

/** What all screens share. */
abstract class Screen : Activity() {
    protected val graph get() = applicationContext.graph
    protected val texts by lazy { Texts(this) }

    override fun onContentChanged() {
        super.onContentChanged()
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.R) return
        // From Android 15 on the app also draws below the bars. Older versions have nothing left to report here.
        findViewById<View>(R.id.root).setOnApplyWindowInsetsListener { view, insets ->
            val space = insets.getInsets(
                WindowInsets.Type.systemBars() or WindowInsets.Type.displayCutout() or WindowInsets.Type.ime(),
            )
            view.setPadding(space.left, space.top, space.right, space.bottom)
            WindowInsets.CONSUMED
        }
    }

    override fun onStart() {
        super.onStart()
        graph.control.screens++
    }

    override fun onStop() {
        graph.control.screens--
        super.onStop()
    }

    /** What went wrong, for work that has no better place to say it. */
    protected open fun complain(e: SyncException) =
        Toast.makeText(this, texts.problem(e.problem, e.detail), Toast.LENGTH_LONG).show()

    /** Work with the database and the folders, in the order of the calls. */
    protected fun <T> local(work: () -> T, failed: (SyncException) -> Unit = ::complain, done: (T) -> Unit = {}) =
        run(LOCAL, work, failed, done)

    /** Work with the server. */
    protected fun <T> remote(work: () -> T, failed: (SyncException) -> Unit, done: (T) -> Unit) =
        run(REMOTE, work, failed, done)

    /** [failed] and [done] are only called while the screen is still there. */
    private fun <T> run(executor: ExecutorService, work: () -> T, failed: (SyncException) -> Unit, done: (T) -> Unit) =
        executor.execute {
            val answer: () -> Unit = try {
                val result = work();
                { done(result) }
            } catch (e: SyncException) {
                { failed(e) }
            } catch (e: SQLiteException) {
                val problem = if (e is SQLiteFullException) Problem.NO_SPACE else Problem.STORAGE_REFUSED;
                { failed(SyncException(problem, cause = e)) }
            }
            MAIN.post { if (!isDestroyed) answer() }
        }

    private companion object {
        val LOCAL: ExecutorService = Executors.newSingleThreadExecutor()
        val REMOTE: ExecutorService = Executors.newSingleThreadExecutor()
        val MAIN = Handler(Looper.getMainLooper())
    }
}
