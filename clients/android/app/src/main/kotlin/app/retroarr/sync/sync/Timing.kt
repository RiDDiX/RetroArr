package app.retroarr.sync.sync

/** Where the time of the downloads of one run goes, for the diagnosis. */
class Timing {
    enum class Part { NETWORK, WRITING, SYNCING, CHECKSUM }

    private val nanos = LongArray(Part.entries.size)
    private var part: Part? = null
    private var since = 0L
    private var bytes = 0L
    private var writes = 0
    private var files = 0
    private var moved = 0

    /** Ends the part before. Null while nothing is loaded. */
    fun enter(next: Part?) {
        val now = System.nanoTime()
        part?.let { nanos[it.ordinal] += now - since }
        part = next
        since = now
    }

    fun wrote(count: Int) {
        bytes += count
        writes++
    }

    /** Of [files] in a finished game, [moved] were not copied. */
    fun placed(files: Int, moved: Int) {
        this.files += files
        this.moved += moved
    }

    /** Null when the run has done nothing worth telling. */
    fun text(): String? {
        if (bytes == 0L && files == 0) return null
        val parts = Part.entries.joinToString { "${it.name.lowercase()} ${nanos[it.ordinal] / 1_000_000_000} s" }
        return "${bytes shr 20} MiB in $writes writes, $parts, moved $moved of $files files"
    }
}
