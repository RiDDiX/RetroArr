package app.retroarr.sync.files

import android.content.ContentResolver
import android.net.Uri
import app.retroarr.sync.Problem
import app.retroarr.sync.SyncException
import java.io.File
import java.io.FileOutputStream
import java.io.InputStream

/** One download: a file in the app's own folder or a document in a picked one. */
sealed class Download(val sha256: String) {
    /** Of the moment it was found. */
    abstract val size: Long
    abstract fun open(): InputStream
    abstract fun append(): FileOutputStream
    abstract fun delete()
    abstract fun complete(): Download

    class OfFile(val file: File) : Download(file.name.removeSuffix(PART)) {
        override val size = file.length()
        override fun open() = file.inputStream()
        override fun append() = FileOutputStream(file, true)
        override fun delete() { file.delete() }
        override fun complete(): Download {
            val target = File(file.parentFile, sha256)
            if (!file.renameTo(target)) throw SyncException(Problem.STORAGE_REFUSED)
            return OfFile(target)
        }
    }

    class OfDoc(val tree: Tree, val folder: Doc, val doc: Doc) : Download(doc.name.removePrefix(PREFIX).substringBefore('.')) {
        override val size get() = doc.size
        override fun open() = tree.open(doc)
        override fun append() = tree.append(doc)
        override fun delete() = tree.delete(folder, doc)
        override fun complete(): Download = OfDoc(tree, folder, tree.place(folder, doc, nameOf(sha256)))
    }

    companion object {
        const val PREFIX = ".retroarr-"
        const val PART = ".part"
        const val DONE = ".new"
        fun nameOf(sha256: String) = PREFIX + sha256 + DONE
    }
}

/**
 * Downloads before they go into a game folder. On Android's own storages they lie in a hidden folder of the picked one
 * under the temporary name they keep in the game's folder, so one move brings them there. Else in the app's folder,
 * where a name without ending is complete. All are named by their SHA-256, so a download goes on after a restart and
 * two games share a file.
 */
class Staging(private val volumes: Volumes, private val resolver: ContentResolver) {
    /** The times of the documents this process has hashed, by SHA-256. A move or a new name does not change them. */
    private val verified = HashMap<String, Long>()

    fun checked(sha256: String): Download? = search(sha256, isComplete = true).firstOrNull()

    fun part(sha256: String): Download? = search(sha256, isComplete = false).firstOrNull()

    fun newPart(tree: Tree, sha256: String): Download {
        if (isMovable(tree.uri)) {
            val folder = makeFolder(tree)
            if (folder.canRename && folder.canMove) {
                return Download.OfDoc(tree, folder, tree.createFile(folder, Download.PREFIX + sha256 + Download.PART))
            }
        }
        return ownPart(volumes.staging(tree.uri), sha256)
    }

    /** An empty file where a download for [tree] would go, or in the app's own folder. A sync removes a forgotten one. */
    fun newTest(tree: Tree?): Download =
        if (tree != null) newPart(tree, TEST) else ownPart(volumes.all().first(), TEST)

    fun dropTest() = drop(setOf(TEST))

    private fun ownPart(volume: Volume, sha256: String) =
        Download.OfFile(File(volume.staging.also { it.mkdirs() }, sha256 + Download.PART))

    fun complete(part: Download): Download =
        part.complete().also { if (it is Download.OfDoc) verified[it.sha256] = it.doc.modified }

    /** The name under which the download can be moved into a folder of [tree], null when it has to be copied. */
    fun movable(tree: Tree, sha256: String): String? =
        Download.nameOf(sha256).takeIf { find(tree, it) != null }

    /** Fails when the card is out, so that doesn't look like a lost download. */
    fun find(tree: Tree, name: String): Doc? =
        if (isMovable(tree.uri)) tree.at("$FOLDER/$name")?.takeIf { !it.isFolder } else null

    /** Reads [doc], a complete download, unless this process knows it. An earlier one can have left it long ago. */
    fun isIntact(tree: Tree, doc: Doc, sha256: String, size: Long, onRead: (Int) -> Unit): Boolean {
        if (doc.size == size && verified[sha256]?.let(doc::hasTime) == true) return true
        if (tree.digest(doc, onRead) != size to sha256) return false
        verified[sha256] = doc.modified
        return true
    }

    /** Deletes the bad download [name], but not a part from which it can be made again. */
    fun discard(tree: Tree, name: String) {
        find(tree, name)?.let { tree.delete(makeFolder(tree), it) }
    }

    /** Moves the download [name] into [folder]. Null when there is none. */
    fun give(tree: Tree, name: String, folder: Doc): Doc? =
        find(tree, name)?.let { tree.move(makeFolder(tree), it, folder) }

    /** Undoes [give] for [doc], which may have its final name by now. False when it can go. */
    fun takeBack(tree: Tree, folder: Doc, doc: Doc, name: String): Boolean {
        val staging = makeFolder(tree)
        find(tree, name)?.let {
            // Without power in the middle of a move the card can have both, and its check empties one of them.
            if (it.size >= doc.size) return false
            tree.delete(staging, it)
        }
        tree.move(folder, if (doc.name == name) doc else tree.place(folder, doc, name), staging)
        return true
    }

    /** Bytes that need not be loaded any more, by SHA-256. */
    fun loaded(): Map<String, Long> =
        all().groupingBy { it.sha256 }.fold(0L) { most, file -> maxOf(most, file.size) }

    /** Removes the downloads of [hashes]. What is [needed] stays, which is only asked when there are any. */
    fun drop(hashes: Set<String>, needed: () -> Set<String> = { emptySet() }) {
        val kept by lazy(needed)
        all().filter { it.sha256 in hashes && it.sha256 !in kept }.forEach(::remove)
    }

    /** Removes all other downloads, and the hidden folders that are empty then. */
    fun keepOnly(hashes: Set<String>) {
        all().filter { it.sha256 !in hashes }.forEach(::remove)
        removeEmptyFolders()
    }

    fun removeEmptyFolders() {
        for (tree in trees()) ifReachable {
            // Deleting a folder takes along what is in it, so this looks again and also sees what is not the app's.
            folderIn(tree)?.let { if (tree.isEmpty(it)) tree.delete(tree.root, it) }
        }
    }

    fun size(): Long = all().sumOf { it.size }

    /** Asks for the one name in each place. A game can have thousands of files, and a listing would have them all. */
    private fun search(sha256: String, isComplete: Boolean): Sequence<Download> {
        val name = if (isComplete) sha256 else sha256 + Download.PART
        val docName = Download.PREFIX + sha256 + if (isComplete) Download.DONE else Download.PART
        val files = volumes.all().asSequence().map { File(it.staging, name) }
        return files.filter { if (isComplete) it.isFile else it.exists() }.map { Download.OfFile(it) } +
            trees().asSequence().mapNotNull { tree ->
                ifReachable { find(tree, docName)?.let { doc -> folderIn(tree)?.let { Download.OfDoc(tree, it, doc) } } }
            }
    }

    fun all(): List<Download> =
        volumes.all().flatMap { it.staging.listFiles().orEmpty().toList() }.map { Download.OfFile(it) } +
            trees().flatMap { tree ->
                ifReachable {
                    folderIn(tree)?.let { folder ->
                        tree.files(folder).filter { NAME.matches(it.name) }.map { Download.OfDoc(tree, folder, it) }
                    }
                }.orEmpty()
            }

    /** New ones each time, because the screens ask while a run works. */
    private fun trees() = resolver.persistedUriPermissions.filter { it.isWritePermission && isMovable(it.uri) }
        .map { Tree(resolver, it.uri) }

    private fun folderIn(tree: Tree) = tree.at(FOLDER)?.takeIf { it.isFolder }

    private fun makeFolder(tree: Tree): Doc = folderIn(tree) ?: run {
        // The listing can be older than the folder or than its end.
        tree.reread(tree.root)
        tree.folder(FOLDER)
    }

    /** What can't go now goes at the end of a later run. */
    private fun remove(file: Download) {
        ifReachable { file.delete() }
    }

    private inline fun <T> ifReachable(action: () -> T?): T? = try {
        action()
    } catch (e: SyncException) {
        null
    }

    companion object {
        const val FOLDER = ".retroarr-sync"
        private val TEST = "0".repeat(64)
        private val NAME = Regex("""\.retroarr-[0-9a-f]{64}\.(part|new)""")

        /** Others may hand out a pipe, which can't go on where a download stopped. Their ids need not be paths either. */
        fun isMovable(tree: Uri) = tree.authority == Volumes.STORAGE_PROVIDER
    }
}
