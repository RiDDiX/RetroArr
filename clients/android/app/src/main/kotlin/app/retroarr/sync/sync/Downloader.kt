package app.retroarr.sync.sync

import app.retroarr.sync.Problem
import app.retroarr.sync.StopSignal
import app.retroarr.sync.SyncException
import app.retroarr.sync.files.BUFFER_SIZE
import app.retroarr.sync.files.Download
import app.retroarr.sync.files.Staging
import app.retroarr.sync.files.Tree
import app.retroarr.sync.files.hex
import app.retroarr.sync.net.GameSet
import app.retroarr.sync.net.RemoteFile
import app.retroarr.sync.net.SyncApi
import app.retroarr.sync.storageLimit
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
    /** SHA-256 of what is there already. Looking for any other file would ask each storage in vain. */
    private val staged: MutableSet<String>,
    private val timing: Timing = Timing(),
    /** Change of the bytes that are there; negative when a part has to be thrown away. */
    private val onBytes: (Long) -> Unit = {},
) {
    /** Returns the file once size and SHA-256 are right. */
    fun fetch(set: GameSet, file: RemoteFile, tree: Tree): Download {
        val sha256 = file.sha256!!
        val isStaged = !staged.add(sha256)
        if (isStaged) staging.checked(sha256)?.let { return it }
        repeat(CHECKSUM_ATTEMPTS) {
            val part = (if (isStaged) staging.part(sha256) else null) ?: staging.newPart(tree, sha256)
            val loaded = try {
                load(set, file, part)
            } finally {
                timing.enter(null)
            }
            if (loaded == sha256) return staging.complete(part)
            onBytes(-file.size)
            part.delete()
        }
        throw SyncException(Problem.CHECKSUM, file.path)
    }

    /** Completes [part] and returns its SHA-256. */
    private fun load(set: GameSet, file: RemoteFile, part: Download): String {
        val digest = MessageDigest.getInstance("SHA-256")
        val buffer = ByteArray(BUFFER_SIZE)
        var size = if (part.size > 0) resume(digest, part, buffer) else 0
        var restarts = 0

        store { part.append() }.use { output ->
            fun startOver() {
                store { output.channel.truncate(0) }
                digest.reset()
                onBytes(-size)
                size = 0
                restarts++
            }
            if (size > file.size) startOver()
            while (size < file.size) {
                stop.check()
                // Each start from zero brings new bytes, so the retries alone would never come to an end.
                if (restarts > Retries.FEW) throw SyncException(Problem.RANGE_REJECTED, file.path)
                try {
                    checkNetwork()
                    timing.enter(Timing.Part.NETWORK)
                    api.open(set, file, size).use { download ->
                        if (download.offset != size) startOver()
                        download.forEach(buffer) { count ->
                            if (size + count > file.size) throw SyncException(Problem.OTHER_VERSION, file.path)
                            timing.enter(Timing.Part.WRITING)
                            store { output.write(buffer, 0, count) }
                            timing.wrote(count)
                            timing.enter(Timing.Part.CHECKSUM)
                            digest.update(buffer, 0, count)
                            timing.enter(Timing.Part.NETWORK)
                            size += count
                            onBytes(count.toLong())
                            retries.succeeded()
                        }
                    }
                    if (size < file.size) throw SyncException(Problem.UNREACHABLE)
                } catch (e: SyncException) {
                    timing.enter(null)
                    if (e.problem == Problem.RANGE_REJECTED && size > 0) startOver()
                    // The server is there, so waiting long for this one file would only hold up the others.
                    if (e.problem == Problem.FILE_UNAVAILABLE) retries.pause(e, Retries.FEW) else retries.pause(e)
                }
            }
            timing.enter(Timing.Part.SYNCING)
            store { output.fd.sync() }
        }
        return digest.digest().hex()
    }

    /** A part that can't be read any more would fail each time, so the next attempt starts from zero. */
    private fun resume(digest: MessageDigest, part: Download, buffer: ByteArray): Long = try {
        store { readInto(digest, part, buffer) }
    } catch (e: SyncException) {
        if (e.problem == Problem.STORAGE_REFUSED) part.delete()
        throw e
    }

    private fun readInto(digest: MessageDigest, part: Download, buffer: ByteArray): Long {
        var size = 0L
        part.open().use {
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

    private companion object {
        const val CHECKSUM_ATTEMPTS = 2
    }
}

internal fun <T> store(action: () -> T): T = try {
    action()
} catch (e: SyncException) {
    throw e
} catch (e: IOException) {
    throw SyncException(e.storageLimit() ?: Problem.STORAGE_REFUSED, cause = e)
}
