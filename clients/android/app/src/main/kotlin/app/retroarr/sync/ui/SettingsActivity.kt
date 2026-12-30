package app.retroarr.sync.ui

import android.app.AlertDialog
import android.content.Intent
import app.retroarr.sync.BuildConfig
import app.retroarr.sync.R
import app.retroarr.sync.store.RunState

class SettingsActivity : Page(R.string.settings) {

    private class State(val staged: Long, val canClear: Boolean)

    override fun onStart() {
        super.onStart()
        load()
    }

    private fun load() {
        val isIdle = graph.control.state != RunState.RUNNING
        // An unfinished game in the folders still needs its files.
        local({ State(graph.staging.size(), isIdle && graph.journal.open().none { it.needsDownloads }) }) { show { build(it) } }
    }

    private fun build(state: State) {
        val settings = graph.settings
        toggle(getString(R.string.any_network), getString(R.string.any_network_help), settings.anyNetwork) {
            settings.anyNetwork = it
            graph.control.replan()
        }
        toggle(getString(R.string.sync_bios), getString(R.string.sync_bios_help), settings.syncBios) { on ->
            settings.syncBios = on
            // The list of released files comes with the catalog.
            graph.library.expire()
            if (!on) local({ graph.catalog.removeBios() })
            else startActivity(Intent(this, FoldersActivity::class.java))
        }
        row(getString(R.string.folders), "") { startActivity(Intent(this, FoldersActivity::class.java)) }
        row(getString(R.string.temporary_files), getString(R.string.temporary_files_help, texts.size(state.staged))) {
            if (state.canClear && state.staged > 0) askToClear()
        }
        row(getString(R.string.last_result), "") { startActivity(Intent(this, ReportActivity::class.java)) }
        row(getString(R.string.diagnosis), getString(R.string.diagnosis_help)) {
            startActivity(Intent(this, DiagnosisActivity::class.java))
        }
        if (settings.server != null) {
            row(getString(R.string.disconnect), settings.server.orEmpty()) { askToDisconnect() }
        } else {
            row(getString(R.string.pair), "") { startActivity(Intent(this, PairActivity::class.java)) }
        }
        text(getString(R.string.version, BuildConfig.VERSION_NAME), R.color.text_soft)
    }

    private fun askToClear() = AlertDialog.Builder(this)
        .setTitle(R.string.temporary_files)
        .setMessage(R.string.temporary_files_question)
        .setPositiveButton(R.string.delete) { _, _ -> clear() }
        .setNegativeButton(R.string.back, null)
        .show()

    /** A run can have begun since the page was built. */
    private fun clear() {
        if (graph.control.state == RunState.RUNNING) return load()
        local({ if (graph.journal.open().none { it.needsDownloads }) graph.staging.clear() }) { load() }
    }

    private fun askToDisconnect() = AlertDialog.Builder(this)
        .setTitle(R.string.disconnect)
        .setMessage(R.string.disconnect_question)
        .setPositiveButton(R.string.disconnect) { _, _ ->
            graph.control.cancel()
            local({ graph.library.disconnect() }) { load() }
        }
        .setNegativeButton(R.string.back, null)
        .show()
}
