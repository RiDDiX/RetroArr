package app.retroarr.sync.files

import app.retroarr.sync.Problem
import app.retroarr.sync.SyncException
import java.io.File

/**
 * Downloads before they go into a game folder, in the app's own folder on each volume. They are named by their SHA-256,
 * so a download goes on after a restart and two games share a file. A name without ending is complete and checked.
 */
class Staging(private val volumes: Volumes) {

    fun checked(sha256: String): File? = folders().map { File(it, sha256) }.find { it.isFile }

    fun part(volume: Volume, sha256: String): File {
        val name = "$sha256.part"
        folders().map { File(it, name) }.find { it.exists() }?.let { return it }
        volume.staging.mkdirs()
        return File(volume.staging, name)
    }

    fun complete(part: File): File {
        val file = File(part.path.removeSuffix(".part"))
        if (!part.renameTo(file)) throw SyncException(Problem.STORAGE_REFUSED)
        return file
    }

    /** Bytes that need not be loaded any more, by SHA-256. */
    fun loaded(): Map<String, Long> =
        files().groupingBy { it.name.removeSuffix(".part") }.fold(0L) { most, file -> maxOf(most, file.length()) }

    fun drop(sha256: String) {
        for (folder in folders()) {
            File(folder, sha256).delete()
            File(folder, "$sha256.part").delete()
        }
    }

    /** Removes what belongs to versions the server no longer has. */
    fun keepOnly(hashes: Set<String>) =
        files().filter { it.name.removeSuffix(".part") !in hashes }.forEach { it.delete() }

    fun size(): Long = files().sumOf { it.length() }

    fun clear() = files().forEach { it.delete() }

    private fun files() = folders().flatMap { it.listFiles().orEmpty().toList() }

    private fun folders() = volumes.all().map { it.staging }
}
