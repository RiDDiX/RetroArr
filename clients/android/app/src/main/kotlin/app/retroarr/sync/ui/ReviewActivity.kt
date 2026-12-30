package app.retroarr.sync.ui

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import app.retroarr.sync.Problem
import app.retroarr.sync.R
import app.retroarr.sync.files.Place
import app.retroarr.sync.sync.Game
import app.retroarr.sync.sync.GameState
import app.retroarr.sync.sync.SpaceNeed

/** What the sync will do and how much space it takes, before it starts. */
class ReviewActivity : Page(R.string.sync_now) {
    private var bytes = 0L
    private var games = emptyList<Game>()

    private var wasSentToFolders = false

    private class Review(
        val games: List<Game>, val space: List<SpaceNeed>, val places: List<Place>, val confirmed: Set<String>,
    )

    override fun onStart() {
        super.onStart()
        load()
    }

    private fun load() {
        isBusy = true
        local({
            val view = graph.library.view()
            val games = view.games.filter { it.setId in view.chosen && it.canBeChosen }
            Review(
                games,
                graph.space.needs(games.filter { it.collision == null }.mapNotNull { it.plan }),
                // Where nothing changes there is nothing to look at either.
                games.filter { it.state != GameState.PRESENT }.map { it.set!!.platform }.distinctBy { it.slug }
                    .map(graph.targets()::place),
                games.filter { graph.queue.isConfirmed(it.plan!!) }.mapTo(HashSet()) { it.setId },
            )
        }) {
            isBusy = false
            if (!wasSentToFolders && it.places.isNotEmpty() && it.places.all { place -> place.path == null }) {
                wasSentToFolders = true
                openFolders()
            } else {
                show { build(it) }
            }
        }
    }

    private fun openFolders() = startActivity(Intent(this, FoldersActivity::class.java))

    private fun build(review: Review) {
        games = review.games
        bytes = games.sumOf { it.toLoad }
        val present = games.count { it.state == GameState.PRESENT }
        heading(getString(R.string.review_selection))
        text(
            listOfNotNull(
                getString(R.string.summary_chosen, texts.games(games.size), texts.size(games.sumOf { it.size })),
                getString(R.string.review_present, texts.games(present)).takeIf { present > 0 },
                getString(R.string.summary_to_load, texts.size(bytes)),
            ).joinToString("\n"),
        )

        if (review.space.isNotEmpty()) {
            heading(getString(R.string.review_space))
            for (need in review.space) {
                text(texts.space(need), if (need.free == null || !need.fits) R.color.warn else R.color.text)
            }
            text(getString(R.string.review_space_help), R.color.text_soft)
        }

        val replaced = games.filter { it.plan?.replaceToken != null && it.collision == null }
        if (replaced.isNotEmpty()) {
            heading(getString(R.string.review_replace))
            text(getString(R.string.review_replace_help))
            for (game in replaced.take(MAX_REPLACED)) {
                val reason = getString(if (game.state == GameState.CHANGED) R.string.state_changed else R.string.state_outdated)
                val files = game.plan!!.replaced.joinToString("\n") { it.file.path }
                toggle(getString(R.string.replace_files, game.title), "$reason\n$files", game.setId in review.confirmed) { yes ->
                    local({ graph.queue.confirm(game.setId, game.plan.replaceToken.takeIf { yes }) })
                }
            }
            val more = replaced.size - MAX_REPLACED
            if (more > 0) text(getString(R.string.review_replace_more, texts.games(more)), R.color.text_soft)
        }

        val left = games.filter { it.state == GameState.CONFLICT || it.state == GameState.NO_FOLDER }
        if (left.isNotEmpty()) {
            heading(getString(R.string.review_skipped))
            // Without the memory card these can be all games, too many for a view each.
            text(
                left.groupBy(::reason).entries.joinToString("\n\n") { (why, some) ->
                    some.joinToString("\n") { it.title } + "\n" + why
                },
                R.color.warn,
            )
        }
        val waiting = games.count { it.state == GameState.HASHING }
        if (waiting > 0) text(getString(R.string.review_hashing, texts.games(waiting)), R.color.text_soft)

        heading(getString(R.string.review_network))
        val problem = graph.networks.problem(graph.settings.anyNetwork)
        text(
            problem?.let { texts.problem(it, null) }
                ?: getString(if (graph.settings.anyNetwork) R.string.network_any else R.string.network_wifi),
            if (problem == null) R.color.text else R.color.warn,
        )

        if (review.places.isNotEmpty()) heading(getString(R.string.folders))
        for (place in review.places) {
            row(place.platform.name, texts.place(place), GameAdapter.color(place)) { openFolders() }
        }

        button(R.string.start, primary = true) { askForNotifications() }.isEnabled = games.isNotEmpty()
    }

    private fun reason(game: Game) = game.collision?.let { texts.problem(Problem.TWO_GAMES, it) }
        ?: texts.problem(game.plan!!.problem!!, game.plan.detail)

    /** Once, and the sync also runs without. */
    private fun askForNotifications() {
        val permission = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) Manifest.permission.POST_NOTIFICATIONS else null
        if (permission == null || graph.settings.askedForNotifications ||
            checkSelfPermission(permission) == PackageManager.PERMISSION_GRANTED
        ) {
            begin()
        } else {
            graph.settings.askedForNotifications = true
            requestPermissions(arrayOf(permission), 1)
        }
    }

    override fun onRequestPermissionsResult(request: Int, permissions: Array<String>, results: IntArray) {
        super.onRequestPermissionsResult(request, permissions, results)
        // A screen that Android has built again gets the answer before it knows the games.
        if (games.isNotEmpty()) begin()
    }

    private fun begin() {
        val queue = games.map { it.setId to it.title }
        val platforms = games.map { it.set!!.platform }.distinctBy { it.slug }
        local({
            val targets = graph.targets()
            // The run gives the reason for games whose folder can't be reached. The others don't have to wait for it.
            targets.accept(platforms.filter { targets.place(it).problem == null })
            graph.queue.fill(queue)
        }) {
            graph.control.start(bytes)
            finish()
        }
    }

    private companion object {
        /** Each one is a row of its own, and a repacked collection can have thousands. */
        const val MAX_REPLACED = 50
    }
}
