package app.retroarr.sync.sync

import app.retroarr.sync.StopSignal
import app.retroarr.sync.files.Staging
import app.retroarr.sync.files.Tree
import kotlin.random.Random

/** Measures a storage by writing a file as a download is written, with the sync at its end. */
class Benchmark(private val staging: Staging, private val stop: StopSignal, private val size: Int = 64 shl 20) {
    private val data = Random.nextBytes(BLOCKS.max())

    /** Bytes per second by block size, where downloads for [tree] go, or in the app's own folder. */
    fun run(tree: Tree?): Map<Int, Long> = try {
        val nanos = LongArray(BLOCKS.size)
        // There and back, so that a card that gets slower or faster meanwhile does not favour one size.
        for (i in BLOCKS.indices + BLOCKS.indices.reversed()) nanos[i] += write(tree, BLOCKS[i])
        BLOCKS.indices.associate { BLOCKS[it] to (2.0 * size / maxOf(1, nanos[it]) * 1_000_000_000).toLong() }
    } finally {
        staging.dropTest()
        staging.removeEmptyFolders()
    }

    private fun write(tree: Tree?, block: Int): Long {
        staging.dropTest()
        return store {
            staging.newTest(tree).append().use { output ->
                val start = System.nanoTime()
                for (at in 0 until size step block) {
                    stop.check()
                    output.write(data, at % data.size, minOf(block, size - at))
                }
                output.fd.sync()
                System.nanoTime() - start
            }
        }
    }

    private companion object {
        /** The first is about what one read from the network brings. */
        val BLOCKS = intArrayOf(8 shl 10, 256 shl 10, 1 shl 20, 4 shl 20)
    }
}
