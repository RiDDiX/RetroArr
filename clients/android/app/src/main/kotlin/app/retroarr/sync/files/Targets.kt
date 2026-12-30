package app.retroarr.sync.files

import android.content.ContentResolver
import android.net.Uri
import android.provider.DocumentsContract
import app.retroarr.sync.SyncException
import app.retroarr.sync.net.Platform
import app.retroarr.sync.store.PlatformFolder
import app.retroarr.sync.store.PlatformFolders
import app.retroarr.sync.store.Settings

/** The folder a platform's games go to: [subfolder] below the picked folder [tree]. */
class Target(val tree: Tree, val subfolder: String) {
    fun path(file: String) = if (subfolder.isEmpty()) file else "$subfolder/$file"

    /**
     * The same for two targets when [file] would be the same document. Android's storage provider puts the path into
     * its ids, so this also sees that one picked folder lies in another.
     */
    fun key(file: String) = nameKey("${tree.root.key}/${path(file)}".replace(":/", ":"))
}

/** Where the games of [platform] go, for the user to read. [path] is null without a folder, or when it can't be reached. */
class Place(
    val platform: Platform,
    val path: String?,
    val isNew: Boolean = false,
    /** A folder of its own instead of a subfolder of the base folder. */
    val isOwn: Boolean = false,
    val problem: SyncException? = null,
)

/** The target folders as one run or one refresh sees them. Listings are kept as long as this object lives. */
class Targets(
    private val resolver: ContentResolver,
    private val settings: Settings,
    private val folders: PlatformFolders,
) {
    private val trees = HashMap<Uri, Tree>()
    private val chosen by lazy { folders.all() }
    private val found = HashMap<String, Result<Target?>>()

    fun tree(uri: Uri): Tree = trees.getOrPut(uri) { Tree(resolver, uri) }

    /** The picked folder [document] was reached through. */
    fun treeOf(document: Uri): Tree =
        tree(DocumentsContract.buildTreeDocumentUri(document.authority, DocumentsContract.getTreeDocumentId(document)))

    /**
     * Null when the user has not picked a folder that covers [platform]. A folder that can't be reached fails the same
     * way for every game after it, without asking again.
     */
    fun of(platform: Platform): Target? = found.getOrPut(platform.slug) {
        runCatching {
            val own = chosen[platform.slug]
            val tree = own?.tree ?: settings.baseTree
            val subfolder = own?.subfolder ?: suggestion(platform)
            if (tree == null || subfolder == null) null else Target(tree(tree), subfolder).also { it.tree.root }
        }
    }.getOrThrow()

    fun place(platform: Platform): Place = try {
        val isOwn = chosen[platform.slug]?.tree != null
        val target = of(platform)
        if (target == null) Place(platform, null) else {
            val path = listOf(target.tree.root.name, target.subfolder).filter { it.isNotEmpty() }.joinToString("/")
            Place(platform, path, isNew = target.tree.find(target.subfolder) == null, isOwn = isOwn)
        }
    } catch (e: SyncException) {
        Place(platform, null, problem = e)
    }

    /**
     * An existing folder with one of the platform's names, else the name ES-DE uses, else the one of the server.
     * BIOS files have no default, they only go where the user wants them.
     */
    fun suggestion(platform: Platform): String? {
        val base = settings.baseTree ?: return null
        val names = SystemFolders.names(platform)
        val tree = tree(base)
        return names.firstNotNullOfOrNull { name -> tree.child(tree.root, name)?.takeIf { it.isFolder }?.name }
            ?: names.firstOrNull()
    }

    /** Keeps the suggestions, so a folder that appears later doesn't move a platform. */
    fun accept(platforms: Collection<Platform>) {
        for (platform in platforms) {
            if (platform.slug in chosen) continue
            suggestion(platform)?.let { folders.set(platform.slug, PlatformFolder(null, it)) }
        }
    }
}
