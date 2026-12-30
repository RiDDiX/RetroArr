package app.retroarr.sync.ui

import android.app.AlertDialog
import android.content.ActivityNotFoundException
import android.content.Intent
import android.net.Uri
import android.os.Bundle
import android.provider.DocumentsContract
import android.text.InputType
import android.view.View
import android.view.inputmethod.EditorInfo
import android.widget.EditText
import android.widget.FrameLayout
import android.widget.Toast
import app.retroarr.sync.R
import app.retroarr.sync.SyncException
import app.retroarr.sync.files.Place
import app.retroarr.sync.files.isSafePath
import app.retroarr.sync.net.GameSet
import app.retroarr.sync.net.Platform
import app.retroarr.sync.store.Catalog
import app.retroarr.sync.store.PlatformFolder

/** The base folder, a second one, and which subfolders each platform uses. */
class FoldersActivity : Page(R.string.folders) {

    /** The platform a folder is being picked for, null for the base folder, or [SECOND]. */
    private var picking: String? = null
    private var isReading = false
    private var failure: SyncException? = null

    override fun onCreate(state: Bundle?) {
        super.onCreate(state)
        picking = state?.getString(PICKING)
    }

    override fun onSaveInstanceState(state: Bundle) {
        super.onSaveInstanceState(state)
        state.putString(PICKING, picking)
    }

    override fun onStart() {
        super.onStart()
        failure = null
        load()
    }

    private fun load() {
        isBusy = true
        local({ graph.settings.server?.let { graph.catalog.load(it) } }) { catalog ->
            if (catalog != null || graph.settings.server == null || failure != null) compare(catalog) else read()
        }
    }

    /** Right after pairing nobody has asked the server for the platforms yet. */
    private fun read() {
        if (isReading) return
        isReading = true
        fun finished(e: SyncException?) {
            isReading = false
            failure = e
            load()
        }
        remote({ graph.library.refresh() }, failed = ::finished) { finished(null) }
    }

    private fun compare(catalog: Catalog?) = local({
        val bios = if (graph.settings.syncBios) listOf(Platform(GameSet.BIOS, "BIOS", null, emptyList())) else emptyList()
        val targets = graph.targets()
        (catalog?.sets.orEmpty().map { it.platform } + bios).distinctBy { it.slug }
            .sortedWith(compareBy<Platform> { it.slug == GameSet.BIOS }.thenBy(String.CASE_INSENSITIVE_ORDER) { it.name })
            .map(targets::place)
    }) {
        isBusy = false
        show { build(it) }
    }

    private fun build(places: List<Place>) {
        text(getString(R.string.folders_help))
        val base = graph.settings.baseTree
        row(getString(R.string.base_folder), base?.let(::describe) ?: getString(R.string.choose_folder)) { pick(null, base) }
        if (base != null) {
            val second = graph.settings.secondTree
            row(getString(R.string.second_folder), second?.let(::describe) ?: getString(R.string.second_folder_unused)) {
                if (second == null) pick(SECOND, null) else editSecond(second)
            }
        }
        heading(getString(R.string.platforms))
        if (places.isEmpty()) {
            text(getString(R.string.folders_no_platforms), R.color.text_soft)
            failure?.let { text(texts.problem(it.problem, it.detail), R.color.warn) }
        }
        for (place in places) {
            row(place.platform.name, texts.place(place), GameAdapter.color(place)) { edit(place) }
        }
        button(R.string.done, primary = true) { accept(places.map { it.platform }) }
    }

    /** "SD card: ROMs", as far as Android tells. */
    private fun describe(tree: Uri): String {
        val name = Uri.decode(DocumentsContract.getTreeDocumentId(tree)).substringAfter(':')
        val volume = graph.volumes.of(tree)?.label
        return listOfNotNull(volume, name.ifEmpty { null }).joinToString(": ")
    }

    private fun accept(platforms: List<Platform>) =
        local({ graph.targets().accept(platforms) }) { finish() }

    private fun editSecond(second: Uri) {
        AlertDialog.Builder(this).setTitle(R.string.second_folder)
            .setMessage(getString(R.string.second_folder_help, describe(second)))
            .setPositiveButton(R.string.own_folder) { _, _ -> pick(SECOND, second) }
            .setNeutralButton(R.string.second_folder_remove) { _, _ -> local({ graph.settings.secondTree = null }) { load() } }
            .setNegativeButton(R.string.back, null)
            .show()
    }

    private fun edit(place: Place) {
        val platform = place.platform
        val dialog = AlertDialog.Builder(this).setTitle(platform.name)
            .setNeutralButton(R.string.own_folder) { _, _ -> pick(platform.slug, null) }
            .setNegativeButton(R.string.back, null)
        if (platform.slug == GameSet.BIOS || graph.settings.baseTree == null) {
            pick(platform.slug, null)
            return
        }
        val field = EditText(this).also {
            it.id = R.id.subfolder
            it.inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
            it.imeOptions = EditorInfo.IME_ACTION_DONE or EditorInfo.IME_FLAG_NO_EXTRACT_UI
            it.setHint(R.string.subfolder)
            it.setText(if (place.isOwn) "" else place.path.orEmpty().substringAfter('/', ""))
        }
        val frame = FrameLayout(this).also {
            val space = resources.getDimensionPixelSize(R.dimen.dialog_space)
            it.setPadding(space, 0, space, 0)
            it.addView(field)
        }
        dialog.setMessage(getString(R.string.subfolder_help, describe(graph.settings.baseTree!!)))
            .setView(frame)
            .setPositiveButton(R.string.save) { _, _ -> save(platform, field.text.toString()) }
            .show()
    }

    /** An empty field goes back to the suggestion. */
    private fun save(platform: Platform, text: String) {
        val path = text.trim().trim('/')
        if (path.isNotEmpty() && !isSafePath(path)) {
            Toast.makeText(this, R.string.subfolder_invalid, Toast.LENGTH_LONG).show()
            return
        }
        val folder = if (path.isEmpty()) null else PlatformFolder(null, path)
        local({ graph.platformFolders.set(platform.slug, folder) }) { load() }
    }

    private fun pick(slug: String?, start: Uri?) {
        picking = slug
        val intent = Intent(Intent.ACTION_OPEN_DOCUMENT_TREE).addFlags(
            Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION or
                Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION,
        )
        (start ?: graph.settings.baseTree)?.let {
            val folder = DocumentsContract.buildDocumentUriUsingTree(it, DocumentsContract.getTreeDocumentId(it))
            intent.putExtra(DocumentsContract.EXTRA_INITIAL_URI, folder)
        }
        try {
            startActivityForResult(intent, PICK)
        } catch (e: ActivityNotFoundException) {
            Toast.makeText(this, R.string.no_picker, Toast.LENGTH_LONG).show()
        }
    }

    override fun onActivityResult(request: Int, result: Int, data: Intent?) {
        super.onActivityResult(request, result, data)
        val tree = data?.data
        if (request != PICK || result != RESULT_OK || tree == null) return
        try {
            contentResolver.takePersistableUriPermission(
                tree, Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION,
            )
        } catch (e: SecurityException) {
            Toast.makeText(this, R.string.folder_read_only, Toast.LENGTH_LONG).show()
            return
        }
        val slug = picking
        if (slug == SECOND && tree == graph.settings.baseTree) {
            Toast.makeText(this, R.string.second_folder_same, Toast.LENGTH_LONG).show()
            return
        }
        local({
            if (slug == SECOND) {
                graph.settings.secondTree = tree
            } else if (slug != null) {
                graph.platformFolders.set(slug, PlatformFolder(tree, ""))
            } else if (tree != graph.settings.baseTree) {
                graph.platformFolders.forgetSubfolders()
                graph.settings.baseTree = tree
                if (tree == graph.settings.secondTree) graph.settings.secondTree = null
            }
        }) { load() }
    }

    private companion object {
        /** No slug has a slash. */
        const val SECOND = "/second"
        const val PICKING = "picking"
        const val PICK = 1
    }
}
