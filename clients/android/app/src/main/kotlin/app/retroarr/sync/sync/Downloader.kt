package app.retroarr.sync.sync

import app.retroarr.sync.Problem
import app.retroarr.sync.StopSignal
import app.retroarr.sync.SyncException
import app.retroarr.sync.files.BUFFER_SIZE
import app.retroarr.sync.files.Staging
import app.retroarr.sync.files.Volume
import app.retroarr.sync.files.hex
import app.retroarr.sync.net.GameSet
import app.retroarr.sync.net.RemoteFile
import app.retroarr.sync.net.SyncApi
import app.retroarr.sync.storageLimit
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.security.MessageDigest

/** Loads files into the staging area and goes on where an earlier attempt stopped. */
class Downloader(
    private val api: SyncApi,
    private val staging: Staging,
    private val stop: StopSignal,
    /** Throws when the present network may not be used. */
    private val checkNetwork: () -> Unit,
    private val retries: Retries,
    /** Change of the bytes that are there; negative when a part has to be thrown away. */
    private val onBytes: (Long) -> Unit = {},
) {
    /** Returns the file once size and SHA-256 are right. */
    fun fetch(set: GameSet, file: RemoteFile, volume: Volume): File {
        val sha256 = file.sha256!!
        staging.checked(sha256)?.let { return it }
        val part = staging.part(volume, sha256)
        repeat(CHECKSUM_ATTEMPTS) {
            if (load(set, file, part) == sha256) return staging.complete(part)
            onBytes(-part.length())
            part.delete()
        }
        throw SyncException(Problem.CHECKSUM, file.path)
    }

    /** Completes [part] and returns its SHA-256. */
    private fun load(set: GameSet, file: RemoteFile, part: File): String {
        val digest = MessageDigest.getInstance("SHA-256")
        val buffer = ByteArray(BUFFER_SIZE)
        if (part.length() > file.size) {
            onBytes(-part.length())
            part.delete()
        }
        var size = if (part.length() > 0) resume(digest, part, buffer) else 0
        var restarts = 0

        store { FileOutputStream(part, true) }.use { output ->
            fun startOver() {
                store { output.channel.truncate(0) }
                digest.reset()
                onBytes(-size)
                size = 0
                restarts++
            }
            while (size < file.size) {
                stop.check()
                // Each start from zero brings new bytes, so the retries alone would never come to an end.
                if (restarts > Retries.FEW) throw SyncException(Problem.RANGE_REJECTED, file.path)
                try {
                    checkNetwork()
                    api.open(set, file, size).use { download ->
                        if (download.offset != size) startOver()
                        download.forEach(buffer) { count ->
                            if (size + count > file.size) throw SyncException(Problem.OTHER_VERSION, file.path)
                            store { output.write(buffer, 0, count) }
                            digest.update(buffer, 0, count)
                            size += count
                            onBytes(count.toLong())
                            retries.succeeded()
                        }
                    }
                    if (size < file.size) throw SyncException(Problem.UNREACHABLE)
                } catch (e: SyncException) {
                    if (e.problem == Problem.RANGE_REJECTED && size > 0) startOver()
                    // The server is there, so waiting long for this one file would only hold up the others.
                    if (e.problem == Problem.FILE_UNAVAILABLE) retries.pause(e, Retries.FEW) else retries.pause(e)
                }
            }
            store { output.fd.sync() }
        }
        return digest.digest().hex()
    }

    /** A part that can't be read any more would fail each time, so the next attempt starts from zero. */
    private fun resume(digest: MessageDigest, part: File, buffer: ByteArray): Long = try {
        readInto(digest, part, buffer)
    } catch (e: IOException) {
        part.delete()
        throw SyncException(Problem.STORAGE_REFUSED, cause = e)
    }

    private fun readInto(digest: MessageDigest, part: File, buffer: ByteArray): Long {
        var size = 0L
        part.inputStream().use {
            while (true) {
                stop.check()
                val count = it.read(buffer)
                if (count < 0) break
                digest.update(buffer, 0, count)
                size += count
            }
        }
        return size
    }

    private fun <T> store(action: () -> T): T = try {
        action()
    } catch (e: IOException) {
        throw SyncException(e.storageLimit() ?: Problem.STORAGE_REFUSED, cause = e)
    }

    private companion object {
        const val CHECKSUM_ATTEMPTS = 2
    }
}
