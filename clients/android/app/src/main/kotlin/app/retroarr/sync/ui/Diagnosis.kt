package app.retroarr.sync.ui

import android.content.Context
import android.net.Uri
import android.os.Build
import app.retroarr.sync.BuildConfig
import app.retroarr.sync.Graph
import app.retroarr.sync.StopSignal
import app.retroarr.sync.StoppedException
import app.retroarr.sync.SyncException
import app.retroarr.sync.files.Tree
import app.retroarr.sync.net.SyncApi
import app.retroarr.sync.sync.Benchmark
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

/**
 * The state of the app as a text for a bug report, always in English. It names neither the server nor games, folders
 * or anything secret.
 */
class Diagnosis(private val context: Context, private val graph: Graph) {
    private val settings = graph.settings

    fun text(): String {
        val view = graph.library.view()
        val queue = graph.queue.entries()
        val lines = mutableListOf(
            "RetroArr Sync ${BuildConfig.VERSION_NAME} (${BuildConfig.VERSION_CODE})",
            "Android ${Build.VERSION.RELEASE} (API ${Build.VERSION.SDK_INT}), ${Build.MANUFACTURER} ${Build.MODEL}",
            "Paired: ${yes(settings.server != null)}, sync API version ${SyncApi.API_VERSION}",
            "Catalog: ${view.readAt?.let(::time) ?: "never read"}, last problem: ${settings.catalogProblem ?: "none"}",
            "Collections: ${view.collections.size}",
            "Games: " + counts(view.games.map { it.state }),
            "Chosen: ${view.chosen.size}",
            "Last run: ${settings.runState}, problem: ${settings.runProblem ?: "none"}",
            "Results: " + counts(queue.map { it.problem ?: it.status }),
            "Last transfer: ${settings.lastTransfer ?: "none"}",
            "Network: ${graph.networks.problem(anyNetwork = false) ?: "Wi-Fi or Ethernet"}, any allowed: ${yes(settings.anyNetwork)}",
            "BIOS files: ${yes(settings.syncBios)}",
            "Base folder: " + (settings.baseTree?.let(::folder) ?: "none"),
            "Second folder: " + (settings.secondTree?.let(::folder) ?: "none"),
        )
        graph.platformFolders.all().values.mapNotNull { it.tree }.mapTo(lines) { "Own folder: " + folder(it) }
        graph.volumes.all().mapTo(lines) { "Volume ${it.kind}: free ${size(it.free)}" }
        lines += "Temporary files: ${size(graph.staging.size())}"
        lines += "Unfinished games: ${graph.journal.open().size}"
        lines += "Last errors:"
        graph.errors.last().mapTo(lines) { error ->
            // Everything else, and what the server wrote, can have names of games in it.
            val detail = error.detail.takeIf { error.problem.endsRun }?.substringBefore(':')
            "  ${time(error.at)} ${error.problem}" + detail?.let { " ($it)" }.orEmpty()
        }
        return lines.joinToString("\n")
    }

    /** Measures the storages downloads go to, one after the other. Null when [stop] ended it. */
    fun storageTest(stop: StopSignal): String? = try {
        val targets = graph.targets()
        val trees = listOf("Base folder" to settings.baseTree, "Second folder" to settings.secondTree)
            .mapNotNull { (name, uri) -> uri?.let { "$name (${graph.volumes.of(it)?.kind ?: "unknown"})" to targets.tree(it) } }
        val results = (trees + ("App folder (${graph.volumes.all().first().kind})" to null)).map { (name, tree) ->
            val speeds = try {
                Benchmark(graph.staging, stop).run(tree).entries
                    .joinToString { (block, speed) -> String.format(Locale.US, "%d KiB: %.1f MB/s", block shr 10, speed / 1e6) }
            } catch (e: SyncException) {
                "${e.problem}"
            }
            "  $name: $speeds"
        }
        (listOf("Storage test, written and synced:") + results).joinToString("\n")
    } catch (e: StoppedException) {
        null
    }

    private fun folder(tree: Uri) = "${tree.authority}, volume ${graph.volumes.of(tree)?.kind ?: "unknown"}, " +
        "permission: ${yes(Tree.isGranted(context.contentResolver, tree))}"

    private fun counts(names: List<Any>) =
        names.groupingBy { it }.eachCount().entries.joinToString { "${it.key} ${it.value}" }.ifEmpty { "none" }

    private fun size(bytes: Long?) = if (bytes == null) "unknown" else "${bytes shr 20} MiB"

    private fun yes(value: Boolean) = if (value) "yes" else "no"

    private fun time(at: Long) = SimpleDateFormat("yyyy-MM-dd HH:mm", Locale.US).format(Date(at))
}
