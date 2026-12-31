package app.retroarr.sync.sync

import android.net.Uri
import app.retroarr.sync.Problem
import app.retroarr.sync.SyncException
import app.retroarr.sync.files.Doc
import app.retroarr.sync.files.Download
import app.retroarr.sync.files.Staging
import app.retroarr.sync.files.Volume
import app.retroarr.sync.files.Volumes

/**
 * [needed] includes temporary copies and the reserve. Android doesn't tell every folder's volume, then [label] is null,
 * nor how much is free there, then [free] is.
 */
class SpaceNeed(val label: String?, val needed: Long, val free: Long?) {
    val fits get() = free == null || free >= needed
}

/** Works out how much space a sync takes at its fullest moment, for each volume it writes to. */
class Space(private val volumes: Volumes, private val staging: Staging) {

    /** Downloads in [keep] are needed by other games as well, so they are copied and not moved. */
    fun needs(plans: List<SetPlan>, keep: Set<String> = emptySet()): List<SpaceNeed> {
        val places = LinkedHashMap<String, Place>()
        val downloads = loaded(places)
        val lastUse = HashMap<String, SetPlan>()
        for (plan in plans) for (file in plan.set.files) if (file.sha256 !in plan.present) file.sha256?.let { lastUse[it] = plan }
        for (plan in plans) {
            val target = plan.target ?: continue
            if (plan.problem != null && plan.problem != Problem.HASHING) continue
            // The app's own files that still have to be compared count as missing. Others are never written.
            val writes = plan.files.filter {
                it.local != Local.PRESENT && !(it.local == Local.UNCHECKED && it.known?.written == null)
            }.map { it.file }
            if (writes.isEmpty()) continue
            val tree = target.tree.uri
            val stage = if (Staging.isMovable(tree)) null else placeOf(volumes.staging(tree), places)
            val folder = placeOf(tree, plan.files.firstNotNullOfOrNull { it.doc }?.takeIf { !it.isFolder }, places)

            val renewed = plan.renewed?.file?.size ?: 0
            var copies = renewed
            val dropped = ArrayList<Loaded>()
            for ((key, same) in writes.groupBy { it.sha256 ?: "${plan.set.setId}/${it.path}" }) {
                val size = same.first().size
                val download = downloads.getOrPut(key) { Loaded(tree.takeIf { stage == null }, stage ?: folder, 0) }
                download.place.add(maxOf(0, size - download.bytes))
                download.bytes = size
                val isKept = key in keep || lastUse[key].let { it != null && it !== plan }
                val isMoved = !isKept && download.tree == tree
                copies += size * if (isMoved) same.size - 1 else same.size
                if (!isKept && !isMoved) dropped += download
            }
            folder.add(copies)
            for (download in dropped) download.place.add(-download.bytes)
            folder.add(-plan.replaced.sumOf { maxOf(0, it.doc?.size ?: 0) } - renewed)
        }
        return places.values.filter { it.peak > 0 }.map { SpaceNeed(it.label, it.peak + RESERVE, it.free) }
    }

    /** What still has to be transferred. */
    fun toLoad(plan: SetPlan, loaded: Map<String, Long>): Long =
        plan.writes.map { it.file }.distinctBy { it.sha256 ?: it.path }.sumOf { maxOf(0, it.size - (loaded[it.sha256] ?: 0)) }

    /** [keep] as for [needs]. */
    fun check(plan: SetPlan, keep: Set<String>) {
        needs(listOf(plan), keep).find { !it.fits }?.let { throw SyncException(Problem.NO_SPACE, it.label) }
    }

    /** What earlier runs left, by SHA-256. It goes on where it lies. */
    private fun loaded(places: MutableMap<String, Place>): HashMap<String, Loaded> {
        val volumeOf = volumes.all().associateBy { it.staging }
        // Android is asked for the volume once per folder, not for each of its files.
        val placeOf = HashMap<Uri, Place>()
        val result = HashMap<String, Loaded>()
        for (download in staging.all()) {
            val bytes = download.size
            if (bytes < (result[download.sha256]?.bytes ?: 0)) continue
            result[download.sha256] = when (download) {
                is Download.OfDoc -> download.tree.uri.let { tree ->
                    Loaded(tree, placeOf.getOrPut(tree) { placeOf(tree, download.doc, places) }, bytes)
                }
                is Download.OfFile -> Loaded(null, placeOf(volumeOf[download.file.parentFile!!] ?: continue, places), bytes)
            }
        }
        return result
    }

    private fun placeOf(volume: Volume, places: MutableMap<String, Place>) =
        places.getOrPut(volume.id) { Place(volume.label, volume.free) }

    private fun placeOf(tree: Uri, sample: Doc?, places: MutableMap<String, Place>): Place =
        volumes.of(tree)?.let { placeOf(it, places) }
            ?: places.getOrPut(tree.toString()) { Place(null, volumes.free(tree, sample)) }

    /** A download in the hidden folder of [tree], or in the app's own when that is null. */
    private class Loaded(val tree: Uri?, val place: Place, var bytes: Long)

    private class Place(val label: String?, val free: Long?) {
        private var used = 0L
        var peak = 0L
            private set

        fun add(bytes: Long) {
            used += bytes
            peak = maxOf(peak, used)
        }
    }

    companion object {
        /** Android and the emulators need some room for themselves, for saves for example. */
        const val RESERVE = 256L shl 20
    }
}
