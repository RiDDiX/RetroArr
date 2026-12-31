package app.retroarr.sync

import android.content.ContentResolver
import android.content.Context
import android.content.Intent
import android.content.pm.ProviderInfo
import android.database.Cursor
import android.database.MatrixCursor
import android.net.Uri
import android.os.CancellationSignal
import android.os.ParcelFileDescriptor
import android.provider.DocumentsContract
import android.provider.DocumentsContract.Document
import android.provider.DocumentsProvider
import org.robolectric.Robolectric
import java.io.File
import java.io.FileNotFoundException

/**
 * A memory card made of a folder on the test machine, behind a real DocumentsProvider. Names behave as on FAT:
 * case doesn't matter. An existing name gets a number or refuses a move, as Android 13's own storage provider does it.
 */
class TestStorage : DocumentsProvider() {
    lateinit var folder: File

    /** Other storages behind the same provider, by their id. */
    val others = mutableMapOf<String, File>()
    var canRename = true
    var canMove = true
    var gone = false
    var denied = false
    var full = false
    var streamsOnly = false
    var hasTimes = true

    /** How often the app has asked for a document or a folder, also when there is none. */
    var queries = 0

    /** How many documents the listings of folders had, all together. */
    var listed = 0

    /** How often the app has opened a file to read it. */
    var reads = 0

    /** Takes every byte and stores none. */
    var forgetful = false

    /** The name of a file that can't be opened any more. */
    var broken: String? = null
    var changeName: (String) -> String = { it }

    /** Every call that changes the card, as "create name", "write name", "rename old > new", "move name" or "delete name". */
    val changes = mutableListOf<String>()
    var before: (String) -> Unit = {}
    var after: (String) -> Unit = {}

    override fun onCreate() = true

    override fun queryRoots(projection: Array<out String>?): Cursor = MatrixCursor(arrayOf("root_id"))

    override fun queryDocument(documentId: String, projection: Array<out String>?): Cursor {
        queries++
        val file = fileOf(documentId)
        if (!file.exists()) throw FileNotFoundException("Missing file for $documentId")
        return cursor(projection).also { add(it, file) }
    }

    override fun queryChildDocuments(parentDocumentId: String, projection: Array<out String>?, sortOrder: String?): Cursor {
        queries++
        val children = fileOf(parentDocumentId).listFiles() ?: throw FileNotFoundException(parentDocumentId)
        listed += children.size
        return cursor(projection).also { cursor -> children.forEach { add(cursor, it) } }
    }

    override fun isChildDocument(parentDocumentId: String, documentId: String): Boolean {
        val isThere = try {
            fileOf(documentId).exists()
        } catch (e: FileNotFoundException) {
            false
        }
        if (!isThere) queries++
        require(isThere) { "Missing file for $documentId" }
        return documentId.startsWith("$parentDocumentId/") || parentDocumentId.endsWith(":") && documentId.startsWith(parentDocumentId)
    }

    override fun createDocument(parentDocumentId: String, mimeType: String, displayName: String): String =
        change("create $displayName") {
            val isFolder = mimeType == Document.MIME_TYPE_DIR
            val file = free(fileOf(parentDocumentId), changeName(displayName), isFolder)
            val created = if (isFolder) file.mkdir() else file.createNewFile()
            check(created) { "Failed to create $file" }
            idOf(file)
        }

    override fun renameDocument(documentId: String, displayName: String): String {
        val file = fileOf(documentId)
        if (!canRename) throw UnsupportedOperationException("Rename not supported")
        return change("rename ${file.name} > $displayName") {
            val target = free(file.parentFile!!, changeName(displayName))
            check(file.renameTo(target)) { "Failed to rename to $target" }
            idOf(target)
        }
    }

    override fun moveDocument(sourceDocumentId: String, sourceParentDocumentId: String, targetParentDocumentId: String): String {
        val file = fileOf(sourceDocumentId)
        val folder = fileOf(targetParentDocumentId)
        if (!canMove) throw UnsupportedOperationException("Move not supported")
        return change("move ${file.name}") {
            val target = File(folder, file.name)
            check(!isTaken(folder, file.name)) { "Already exists $target" }
            check(file.renameTo(target)) { "Failed to move to $target" }
            idOf(target)
        }
    }

    override fun deleteDocument(documentId: String) {
        val file = fileOf(documentId)
        change("delete ${file.name}") {
            check(file.deleteRecursively()) { "Failed to delete $file" }
        }
    }

    override fun openDocument(documentId: String, mode: String, signal: CancellationSignal?): ParcelFileDescriptor {
        val file = fileOf(documentId)
        if (!file.exists()) throw FileNotFoundException(documentId)
        if (mode == "r") {
            if (file.name == broken) throw FileNotFoundException("open failed: EIO (I/O error)")
            reads++
            return ParcelFileDescriptor.open(file, ParcelFileDescriptor.MODE_READ_ONLY)
        }
        return change("write ${file.name}") {
            when {
                full -> ParcelFileDescriptor.open(File("/dev/full"), ParcelFileDescriptor.MODE_READ_WRITE)
                forgetful -> ParcelFileDescriptor.open(File("/dev/null"), ParcelFileDescriptor.MODE_READ_WRITE)
                streamsOnly -> pipeTo(file)
                else -> ParcelFileDescriptor.open(file, ParcelFileDescriptor.parseMode(mode))
            }
        }
    }

    /** A provider for a network share or an archive has no file to hand out, only a stream. */
    private fun pipeTo(file: File): ParcelFileDescriptor {
        val pipe = File.createTempFile("pipe", null).also { it.delete() }
        check(ProcessBuilder("mkfifo", pipe.path).start().waitFor() == 0)
        val write = ParcelFileDescriptor.open(pipe, ParcelFileDescriptor.MODE_READ_WRITE)
        val read = pipe.inputStream()
        pipe.delete()
        Thread { read.use { file.outputStream().use(it::copyTo) } }.start()
        return write
    }

    private fun <T> change(what: String, action: () -> T): T {
        before(what)
        val result = action()
        changes += what
        after(what)
        return result
    }

    private fun cursor(projection: Array<out String>?) = MatrixCursor(projection ?: COLUMNS)

    private fun add(cursor: MatrixCursor, file: File) {
        val row = cursor.newRow()
        for (column in cursor.columnNames) {
            row.add(
                column,
                when (column) {
                    Document.COLUMN_DOCUMENT_ID -> idOf(file)
                    Document.COLUMN_DISPLAY_NAME -> file.name
                    Document.COLUMN_MIME_TYPE -> if (file.isDirectory) Document.MIME_TYPE_DIR else "application/octet-stream"
                    Document.COLUMN_SIZE -> file.length()
                    Document.COLUMN_LAST_MODIFIED -> file.lastModified().takeIf { hasTimes }
                    Document.COLUMN_FLAGS -> Document.FLAG_SUPPORTS_DELETE or
                        (if (canRename) Document.FLAG_SUPPORTS_RENAME else 0) or
                        (if (canMove) Document.FLAG_SUPPORTS_MOVE else 0) or
                        (if (file.isDirectory) Document.FLAG_DIR_SUPPORTS_CREATE else Document.FLAG_SUPPORTS_WRITE)
                    else -> null
                },
            )
        }
    }

    private fun fileOf(documentId: String): File {
        if (denied) throw SecurityException("Permission Denial")
        val (root, path) = documentId.split(':', limit = 2)
        if (gone && root == ROOT) throw FileNotFoundException("No root for $ROOT")
        val top = others[root] ?: folder
        return if (path.isEmpty()) top else File(top, path)
    }

    private fun idOf(file: File): String {
        val (root, top) = others.entries.find { file.startsWith(it.value) }?.toPair() ?: (ROOT to folder)
        return "$root:" + file.relativeTo(top).path
    }

    private fun isTaken(parent: File, name: String) = parent.list().orEmpty().any { it.equals(name, ignoreCase = true) }

    private fun free(parent: File, name: String, isFolder: Boolean = false): File {
        val base = if (isFolder) name else name.substringBeforeLast('.', name)
        val extension = name.removePrefix(base)
        return File(parent, generateSequence(0) { it + 1 }
            .map { if (it == 0) name else "$base ($it)$extension" }
            .first { !isTaken(parent, it) })
    }

    companion object {
        const val ROOT = "1A2B-3C4D"
        const val AUTHORITY = "app.retroarr.sync.test.documents"
        private val COLUMNS = arrayOf(
            Document.COLUMN_DOCUMENT_ID, Document.COLUMN_DISPLAY_NAME, Document.COLUMN_MIME_TYPE,
            Document.COLUMN_SIZE, Document.COLUMN_LAST_MODIFIED, Document.COLUMN_FLAGS,
        )

        fun mount(folder: File, authority: String = AUTHORITY): TestStorage {
            val info = ProviderInfo().also {
                it.authority = authority
                it.exported = true
                it.grantUriPermissions = true
                it.readPermission = android.Manifest.permission.MANAGE_DOCUMENTS
                it.writePermission = android.Manifest.permission.MANAGE_DOCUMENTS
            }
            return Robolectric.buildContentProvider(TestStorage::class.java).create(info).get().also { it.folder = folder }
        }

        /** What the picker returns for [path], with the permission the app keeps. */
        fun pick(context: Context, path: String = "", authority: String = AUTHORITY, root: String = ROOT): Uri {
            val tree = DocumentsContract.buildTreeDocumentUri(authority, "$root:$path")
            val resolver: ContentResolver = context.contentResolver
            resolver.takePersistableUriPermission(
                tree, Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION,
            )
            return tree
        }
    }
}
