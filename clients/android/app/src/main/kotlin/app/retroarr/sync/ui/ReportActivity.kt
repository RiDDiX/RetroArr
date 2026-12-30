package app.retroarr.sync.ui

import app.retroarr.sync.R
import app.retroarr.sync.store.InstalledSet
import app.retroarr.sync.store.QueueEntry
import app.retroarr.sync.store.QueueStatus

/** What became of each game in the last run. */
class ReportActivity : Page(R.string.last_result) {

    override fun onStart() {
        super.onStart()
        local({ graph.queue.entries() to graph.localFiles.installed() }) { (entries, installed) ->
            show { build(entries, installed) }
        }
    }

    private fun build(entries: List<QueueEntry>, installed: List<InstalledSet>) {
        val settings = graph.settings
        text(texts.run(graph.control.state, settings.runProblem, settings.runDetail) + "\n" + texts.counts(entries))

        val byStatus = entries.groupBy { it.status }
        val new = byStatus[QueueStatus.INSTALLED].orEmpty()
        if (new.isNotEmpty()) {
            heading(getString(R.string.rescan))
            text(getString(R.string.rescan_help))
        }
        list(R.string.report_failed, byStatus[QueueStatus.FAILED], R.color.error)
        list(R.string.report_skipped, byStatus[QueueStatus.SKIPPED], R.color.warn)
        list(R.string.report_waiting, byStatus[QueueStatus.WAITING], R.color.text)
        list(R.string.report_installed, new, R.color.text)

        val ids = new.mapTo(HashSet()) { it.setId }
        val leftover = installed.filter { it.server == settings.server && it.setId in ids }
            .flatMap { set -> set.files.filter { !it.current }.map { it.file.path } }
        if (leftover.isNotEmpty()) {
            heading(getString(R.string.leftover))
            text(getString(R.string.leftover_help), R.color.text_soft)
            text(leftover.joinToString("\n"))
        }
        list(R.string.report_present, byStatus[QueueStatus.PRESENT], R.color.text)
    }

    private fun list(title: Int, entries: List<QueueEntry>?, color: Int) {
        if (entries.isNullOrEmpty()) return
        heading(getString(title))
        val (explained, plain) = entries.partition { it.problem != null }
        if (explained.isNotEmpty()) {
            text(
                explained.groupBy { texts.problem(it.problem!!, it.detail) }.entries.joinToString("\n\n") { (why, some) ->
                    some.joinToString("\n") { it.title } + "\n" + why
                },
                color,
            )
        }
        if (plain.isNotEmpty()) text(plain.joinToString("\n") { it.title }, color)
    }
}
