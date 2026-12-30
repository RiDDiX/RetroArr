package app.retroarr.sync.ui

import android.content.Context
import android.content.Intent
import android.os.Bundle
import app.retroarr.sync.Problem
import app.retroarr.sync.R
import app.retroarr.sync.StopSignal
import app.retroarr.sync.StoppedException
import app.retroarr.sync.store.QueueStatus
import app.retroarr.sync.store.RunState
import app.retroarr.sync.sync.FilePlan
import app.retroarr.sync.sync.Game
import app.retroarr.sync.sync.GameState
import app.retroarr.sync.sync.Local
import app.retroarr.sync.sync.Planner
import app.retroarr.sync.sync.Reading

/** Files, problems and possible actions of one game. */
class GameActivity : Page(R.string.details) {
    private val setId by lazy { intent.getStringExtra(SET_ID)!! }
    private val formerServer by lazy { intent.getStringExtra(FORMER_SERVER) }

    /** Ends reading the files when the screen closes. */
    private var check = StopSignal()

    private class Details(val game: Game?, val isChosen: Boolean, val isConfirmed: Boolean)

    override fun onStart() {
        super.onStart()
        load(graph.library.last == null)
    }

    override fun onStop() {
        check.stop(StopSignal.Reason.CANCELLED)
        super.onStop()
    }

    private fun load(again: Boolean) {
        isBusy = true
        local({
            val view = graph.library.last.takeIf { !again } ?: graph.library.view()
            val game = view.games.find { it.setId == setId && it.formerServer == formerServer }
            Details(
                game, graph.settings.server?.let { setId in graph.catalog.selection(it) } == true,
                game?.plan?.let(graph.queue::isConfirmed) == true,
            )
        }) {
            isBusy = false
            show { build(it) }
        }
    }

    private fun build(details: Details) {
        val game = details.game ?: return finish()
        heading(game.title)
        text(
            listOfNotNull(
                game.platform, game.set?.year?.toString(), game.set?.region, texts.size(game.size).takeIf { game.size > 0 },
            ).joinToString(" · "),
            R.color.text_soft,
        )
        text(texts.state(game), GameAdapter.color(game.state))
        game.collision?.let { text(texts.problem(Problem.TWO_GAMES, it), R.color.warn) }
        if (game.collision == null && game.state == GameState.CONFLICT) {
            text(texts.problem(game.plan!!.problem!!, game.plan.detail), R.color.warn)
        }
        game.result?.takeIf { it.status == QueueStatus.FAILED }?.let {
            text(getString(R.string.row_failed, texts.problem(it.problem!!, it.detail)), R.color.error)
        }
        for (problem in game.set?.problems.orEmpty()) {
            text(listOfNotNull(problem.message, problem.file).joinToString(": "), R.color.warn)
        }
        if (game.state == GameState.UNASSIGNED) text(getString(R.string.unassigned_help), R.color.text_soft)

        if (game.canBeChosen) {
            toggle(getString(R.string.choose_game), "", details.isChosen) { yes ->
                local({ graph.settings.server?.let { graph.catalog.select(it, listOf(setId), yes) } })
            }
        }
        if (game.plan?.replaceToken != null) {
            toggle(getString(R.string.replace_at_sync), getString(R.string.review_replace_help), details.isConfirmed) { yes ->
                local({ graph.queue.confirm(setId, game.plan.replaceToken.takeIf { yes }) })
            }
        }

        showFiles(game)
        val hasFiles = game.plan?.files.orEmpty().any { it.doc != null }
        if (hasFiles && graph.control.state != RunState.RUNNING) button(R.string.check_files) { checkFiles(game) }
    }

    private fun showFiles(game: Game) {
        val plans = game.plan?.files.orEmpty()
        val present = game.installed?.files.orEmpty().filter { it.current }
        val leftover = game.installed?.files.orEmpty().filter { !it.current }
        if (plans.isNotEmpty()) {
            heading(getString(R.string.files))
            val target = game.plan!!.target!!
            if (graph.settings.secondTree != null) graph.volumes.of(target.tree.uri)?.let { text(it.label, R.color.text_soft) }
            for (plan in plans) {
                text(target.path(plan.file.path) + "\n" + texts.size(plan.file.size) + " · " + getString(word(plan)))
            }
        } else if (game.state == GameState.NOT_OFFERED && present.isNotEmpty()) {
            heading(getString(R.string.files))
            for (file in present) text(file.file.path + "\n" + texts.size(file.file.size))
        } else if (game.set != null && game.set.files.isNotEmpty()) {
            heading(getString(R.string.files))
            for (file in game.set.files) text(file.path + "\n" + texts.size(file.size))
        }
        if (game.set == null) {
            heading(getString(R.string.files))
            for (file in game.installed?.files.orEmpty()) text(file.file.path + "\n" + texts.size(file.file.size))
        } else if (leftover.isNotEmpty()) {
            heading(getString(R.string.leftover))
            text(getString(R.string.leftover_help), R.color.text_soft)
            for (file in leftover) text(file.file.path + "\n" + texts.size(file.file.size))
        }
    }

    private fun word(plan: FilePlan) = when (plan.local) {
        Local.ABSENT -> R.string.state_absent
        Local.PRESENT -> R.string.state_present
        Local.UNCHECKED -> R.string.state_unchecked
        Local.OUTDATED -> R.string.state_outdated
        Local.CHANGED -> R.string.state_changed
        Local.FOREIGN -> R.string.file_foreign
    }

    /** Reads the files again, whatever size and date say. */
    private fun checkFiles(game: Game) {
        check = StopSignal()
        val stop = check
        isBusy = true
        show { text(getString(R.string.checking_files)) }
        local({
            try {
                Planner(graph.targets(), graph.localFiles, graph.volumes, stop).plan(game.set!!, Reading.ALL)
            } catch (e: StoppedException) {
                // The screen is gone.
            }
        }, failed = {
            complain(it)
            load(again = true)
        }) { load(again = true) }
    }

    companion object {
        const val SET_ID = "setId"
        private const val FORMER_SERVER = "formerServer"

        fun intent(context: Context, game: Game): Intent = Intent(context, GameActivity::class.java)
            .putExtra(SET_ID, game.setId).putExtra(FORMER_SERVER, game.formerServer)
    }
}
