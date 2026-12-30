package app.retroarr.sync.files

import android.content.ContentResolver
import android.content.Context
import android.net.Uri
import android.os.Environment
import android.os.StatFs
import android.os.storage.StorageManager
import android.provider.DocumentsContract
import android.system.ErrnoException
import android.system.Os
import app.retroarr.sync.R
import java.io.File
import java.io.IOException

/** A storage of the device with the folder this app may use on it without asking. */
class Volume(val id: String, val label: String, private val folder: File) {
    val staging get() = File(folder, "staging")

    /** Without the id, which would name the card. */
    val kind get() = if (id == PRIMARY) "internal" else "card"

    /** Null when Android doesn't tell. */
    val free: Long? get() = try {
        StatFs(folder.path).takeIf { it.blockCountLong > 0 }?.availableBytes
    } catch (e: IllegalArgumentException) {
        null
    }
}

class Volumes(private val context: Context) {
    private val storage = context.getSystemService(StorageManager::class.java)

    fun all(): List<Volume> = context.getExternalFilesDirs(null).orEmpty().filterNotNull()
        .filter { Environment.getExternalStorageState(it) == Environment.MEDIA_MOUNTED }
        .map { folder ->
            val volume = storage.getStorageVolume(folder)
            Volume(
                id = volume?.uuid ?: PRIMARY,
                label = volume?.getDescription(context) ?: context.getString(R.string.internal_storage),
                folder = folder,
            )
        }
        .ifEmpty { listOf(Volume(PRIMARY, context.getString(R.string.internal_storage), context.filesDir)) }

    /**
     * The volume [tree] is on. Only Android's own provider for storages has document ids that say so
     * ("1A2B-3C4D:ROMs"), null for any other.
     */
    fun of(tree: Uri): Volume? {
        if (tree.authority != STORAGE_PROVIDER) return null
        val root = DocumentsContract.getTreeDocumentId(tree).substringBefore(':')
        // "home" is the Documents folder of the internal storage.
        val id = if (root == "home") PRIMARY else root
        return all().find { it.id.equals(id, ignoreCase = true) }
    }

    /** Where to load files for [tree]: beside them if possible, so that a card's games don't fill the device. */
    fun staging(tree: Uri): Volume = of(tree) ?: all().first()

    fun free(tree: Uri, sample: Doc?): Long? = of(tree)?.free ?: sample?.let { free(context.contentResolver, it) }

    private fun free(resolver: ContentResolver, doc: Doc): Long? = try {
        resolver.openFileDescriptor(doc.uri, "r")?.use { descriptor ->
            // A pipe or another stand-in reports a file system without blocks.
            Os.fstatvfs(descriptor.fileDescriptor)?.takeIf { it.f_blocks > 0 }?.let { it.f_bavail * it.f_frsize }
        }
    } catch (e: IOException) {
        null
    } catch (e: ErrnoException) {
        null
    } catch (e: RuntimeException) {
        null
    }

    companion object {
        const val STORAGE_PROVIDER = "com.android.externalstorage.documents"
    }
}

private const val PRIMARY = "primary"
