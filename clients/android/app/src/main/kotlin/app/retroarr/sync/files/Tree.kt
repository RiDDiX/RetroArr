package app.retroarr.sync.files

import android.content.ContentResolver
import android.net.Uri
import android.os.ParcelFileDescriptor
import android.provider.DocumentsContract
import android.provider.DocumentsContract.Document
import android.system.ErrnoException
import android.system.Os
import android.system.OsConstants
import app.retroarr.sync.Problem
import app.retroarr.sync.StoppedException
import app.retroarr.sync.SyncException
import app.retroarr.sync.storageLimit
import java.io.FileNotFoundException
import java.io.FileOutputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.security.MessageDigest

class Doc(
    val uri: Uri,
    val name: String,
    val isFolder: Boolean,
    val size: Long,
    val modified: Long,
    val canRename: Boolean,
) {
    /** Names the document whatever folder the user picked to get there. */
    val key: String get() = "${uri.authority}/${DocumentsContract.getDocumentId(uri)}"
}

/**
 * A folder the user picked, through the Storage Access Framework. Every query is slow, so a listing is kept and
 * follows the app's own changes. Others can change the folder too, that is why each result is checked by its name.
 */
class Tree(private val resolver: ContentResolver, val uri: Uri) {
    /** By folder, then by [nameKey]. A file system that knows upper and lower case can have several with one key. */
    private val listings = HashMap<Uri, HashMap<String, List<Doc>>>()

    /** With a failure as well, so that a card that is out is asked only once. */
    private val found by lazy {
        runCatching {
            val id = DocumentsContract.getTreeDocumentId(uri)
            attempt(Problem.FOLDER_GONE) { query(DocumentsContract.buildDocumentUriUsingTree(uri, id)).firstOrNull() }
                ?: throw broken(Problem.FOLDER_GONE)
        }
    }

    val root: Doc get() = found.getOrThrow()

    /** Asks whether [path] is still there, before a long transfer relies on a listing. Fails when the card is out. */
    fun verify(path: String) {
        if (current((find(path) ?: root).uri) == null) listings.clear()
    }

    fun reread(folder: Doc) {
        listings.remove(folder.uri)
    }

    private fun children(folder: Doc) = listings.getOrPut(folder.uri) {
        val id = DocumentsContract.getDocumentId(folder.uri)
        attempt(Problem.FOLDER_GONE) {
            query(DocumentsContract.buildChildDocumentsUriUsingTree(uri, id)).groupByTo(HashMap()) { nameKey(it.name) }
        }.let { HashMap<String, List<Doc>>(it) }
    }

    private fun added(folder: Doc, doc: Doc) {
        listings[folder.uri]?.merge(nameKey(doc.name), listOf(doc)) { old, new -> old + new }
    }

    private fun removed(folder: Doc, doc: Doc) {
        listings[folder.uri]?.computeIfPresent(nameKey(doc.name)) { _, docs ->
            docs.filter { it.uri != doc.uri }.ifEmpty { null }
        }
    }

    /** The document at [path], ignoring case and the form of accents. */
    fun find(path: String): Doc? = path.split('/').filter { it.isNotEmpty() }.fold(root as Doc?) { folder, name ->
        if (folder == null || !folder.isFolder) null else child(folder, name)
    }

    fun child(folder: Doc, name: String): Doc? {
        val matches = children(folder)[nameKey(name)].orEmpty()
        return matches.find { it.name == name } ?: matches.firstOrNull()
    }

    /** The folder at [path], created as far as it is missing. */
    fun folder(path: String): Doc = path.split('/').filter { it.isNotEmpty() }.fold(root) { folder, name ->
        val child = child(folder, name) ?: create(folder, name, Document.MIME_TYPE_DIR)
        if (!child.isFolder) throw SyncException(Problem.FOREIGN_FILE, path)
        child
    }

    /** A new empty file. A plain type keeps Android from adding an extension of its own. */
    fun createFile(folder: Doc, name: String): Doc = create(folder, name, "application/octet-stream")

    private fun create(folder: Doc, name: String, type: String): Doc {
        val doc = attempt(Problem.STORAGE_REFUSED, name) {
            DocumentsContract.createDocument(resolver, folder.uri, type, name)?.let { query(it).firstOrNull() }
        } ?: throw broken(Problem.STORAGE_REFUSED, name)
        added(folder, doc)
        return claimed(folder, doc, name)
    }

    /**
     * Never replaces anything: when the name is taken the provider chooses another one. The caller has to look at the
     * name of the result.
     */
    fun rename(folder: Doc, doc: Doc, name: String): Doc {
        val renamed = attempt(Problem.STORAGE_REFUSED, name) {
            DocumentsContract.renameDocument(resolver, doc.uri, name)?.let { query(it).firstOrNull() }
        } ?: throw broken(Problem.STORAGE_REFUSED, name)
        removed(folder, doc)
        added(folder, renamed)
        return renamed
    }

    /** Gives [doc], a file of the app, the name an emulator looks for. */
    fun place(folder: Doc, doc: Doc, name: String): Doc = claimed(folder, rename(folder, doc, name), name)

    /** The app has made [doc] itself, so it may go again when the provider gave it another name than [wanted]. */
    private fun claimed(folder: Doc, doc: Doc, wanted: String): Doc {
        if (composed(doc.name) == composed(wanted)) return doc
        delete(folder, doc)
        reread(folder)
        val taken = child(folder, wanted) != null
        throw SyncException(if (taken) Problem.FOREIGN_FILE else Problem.NAME_REFUSED, wanted)
    }

    fun delete(folder: Doc, doc: Doc) {
        attempt(Problem.STORAGE_REFUSED, doc.name) {
            if (!DocumentsContract.deleteDocument(resolver, doc.uri)) throw FileNotFoundException()
        }
        removed(folder, doc)
    }

    fun write(doc: Doc, writer: (OutputStream) -> Unit) = attempt(Problem.STORAGE_REFUSED, doc.name) {
        val descriptor = resolver.openFileDescriptor(doc.uri, "wt") ?: throw FileNotFoundException()
        ParcelFileDescriptor.AutoCloseOutputStream(descriptor).use { stream ->
            writer(stream)
            sync(stream)
        }
    }

    private fun sync(stream: FileOutputStream) = try {
        Os.fsync(stream.fd)
    } catch (e: ErrnoException) {
        // Some providers take the bytes through a pipe, and that has nothing to sync.
        if (e.errno != OsConstants.EINVAL) throw IOException(e)
        Unit
    }

    fun open(doc: Doc): InputStream = attempt(Problem.STORAGE_REFUSED, doc.name) {
        resolver.openInputStream(doc.uri) ?: throw FileNotFoundException()
    }

    /** Size and SHA-256 of what is stored now. */
    fun digest(doc: Doc, onRead: (Int) -> Unit = {}): Pair<Long, String> = attempt(Problem.STORAGE_REFUSED, doc.name) {
        open(doc).use { it.digest(onRead = onRead) }
    }

    /** [doc] with the size and time it has now, null when it is gone. */
    fun refreshed(folder: Doc, doc: Doc): Doc? {
        val now = current(doc.uri)
        removed(folder, doc)
        if (now != null) added(folder, now)
        return now
    }

    /** The same for [doc] at [path]. */
    fun refreshed(path: String, doc: Doc): Doc? = find(path.substringBeforeLast('/', ""))?.let { refreshed(it, doc) }

    /** Fails when the folder itself can't be reached, so a card that is out doesn't look like deleted files. */
    private fun current(document: Uri): Doc? = try {
        attempt(Problem.STORAGE_REFUSED) { query(document).firstOrNull() }
    } catch (e: SyncException) {
        if (e.problem != Problem.STORAGE_REFUSED) throw e
        null
    }

    private fun query(uri: Uri): List<Doc> {
        val cursor = resolver.query(uri, COLUMNS, null, null) ?: throw FileNotFoundException()
        return cursor.use {
            List(it.count) { _ ->
                it.moveToNext()
                val flags = it.getInt(5)
                Doc(
                    uri = DocumentsContract.buildDocumentUriUsingTree(this.uri, it.getString(0)),
                    name = it.getString(1).orEmpty(),
                    isFolder = it.getString(2) == Document.MIME_TYPE_DIR,
                    size = if (it.isNull(3)) -1 else it.getLong(3),
                    modified = it.getLong(4),
                    canRename = flags and Document.FLAG_SUPPORTS_RENAME != 0,
                )
            }
        }
    }

    private inline fun <T> attempt(problem: Problem, detail: String? = null, action: () -> T): T = try {
        action()
    } catch (e: SyncException) {
        throw e
    } catch (e: StoppedException) {
        throw e
    } catch (e: IOException) {
        throw broken(problem, detail, e)
    } catch (e: RuntimeException) {
        // Providers answer with SecurityException, IllegalStateException, UnsupportedOperationException and others.
        throw broken(problem, detail, e)
    }

    /** Looks for the common reason first: the user took the permission, the folder or the whole card away. */
    private fun broken(problem: Problem, detail: String? = null, cause: Exception? = null): SyncException = when {
        cause?.storageLimit() != null -> SyncException(cause.storageLimit()!!, cause = cause)
        !isGranted(resolver, uri) -> SyncException(Problem.FOLDER_PERMISSION, cause = cause)
        problem == Problem.FOLDER_GONE || !isThere() -> SyncException(Problem.FOLDER_GONE, cause = cause)
        else -> SyncException(problem, detail, cause)
    }

    private fun isThere(): Boolean = try {
        val id = DocumentsContract.getTreeDocumentId(uri)
        query(DocumentsContract.buildDocumentUriUsingTree(uri, id)).isNotEmpty()
    } catch (e: IOException) {
        false
    } catch (e: RuntimeException) {
        false
    }

    companion object {
        private val COLUMNS = arrayOf(
            Document.COLUMN_DOCUMENT_ID, Document.COLUMN_DISPLAY_NAME, Document.COLUMN_MIME_TYPE,
            Document.COLUMN_SIZE, Document.COLUMN_LAST_MODIFIED, Document.COLUMN_FLAGS,
        )

        fun isGranted(resolver: ContentResolver, tree: Uri) = resolver.persistedUriPermissions.any {
            it.uri == tree && it.isReadPermission && it.isWritePermission
        }
    }
}

/** Reads to the end or to [limit]; gives the number of bytes and their SHA-256. */
internal fun InputStream.digest(limit: Long = Long.MAX_VALUE, onRead: (Int) -> Unit = {}): Pair<Long, String> {
    val digest = MessageDigest.getInstance("SHA-256")
    var size = 0L
    val buffer = ByteArray(BUFFER_SIZE)
    while (size < limit) {
        val count = read(buffer, 0, minOf(buffer.size.toLong(), limit - size).toInt())
        if (count < 0) break
        digest.update(buffer, 0, count)
        size += count
        onRead(count)
    }
    return size to digest.digest().hex()
}

internal fun ByteArray.hex() = joinToString("") { "%02x".format(it) }

internal const val BUFFER_SIZE = 256 shl 10
