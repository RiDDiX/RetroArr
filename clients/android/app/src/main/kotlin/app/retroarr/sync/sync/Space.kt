package app.retroarr.sync.sync

import app.retroarr.sync.Problem
import app.retroarr.sync.SyncException
import app.retroarr.sync.files.Staging
import app.retroarr.sync.files.Target
import app.retroarr.sync.files.Volumes
import app.retroarr.sync.net.RemoteFile

/**
 * [needed] includes the copy in the staging area and the reserve. Android doesn't tell every folder's volume, then
 * [label] is null, nor how much is free there, then [free] is.
 */
class SpaceNeed(val label: String?, val needed: Long, val free: Long?) {
    val fits get() = free == null || free >= needed
}

/** Works out how much space a sync takes at its fullest moment, for each volume it writes to. */
class Space(private val volumes: Volumes, private val staging: Staging) {

    fun needs(plans: List<SetPlan>): List<SpaceNeed> {
        val places = LinkedHashMap<String, Place>()
        val loaded = staging.loaded()
        for (plan in plans) {
            val target = plan.target ?: continue
            if (plan.problem != null && plan.problem != Problem.HASHING) continue
            // The app's own files that still have to be compared count as missing. Others are never written.
            val writes = plan.files.filter {
                it.local != Local.PRESENT && !(it.local == Local.UNCHECKED && it.known?.written == null)
            }.map { it.file }
            if (writes.isEmpty()) continue
            val volume = volumes.staging(target.tree.uri)
            val stage = places.getOrPut(volume.id) { Place(volume.label, volume.free) }
            val folder = placeOf(target, plan, places)

            stage.add(toLoad(writes, loaded))
            val renewed = plan.renewed?.file?.size ?: 0
            folder.add(writes.sumOf { it.size } + renewed)
            stage.add(-writes.distinctBy { it.sha256 ?: it.path }.sumOf { it.size })
            folder.add(-plan.replaced.sumOf { maxOf(0, it.doc?.size ?: 0) } - renewed)
        }
        return places.values.map { SpaceNeed(it.label, it.peak + RESERVE, it.free) }
    }

    /** What still has to be transferred. */
    fun toLoad(plan: SetPlan, loaded: Map<String, Long> = staging.loaded()) = toLoad(plan.writes.map { it.file }, loaded)

    private fun toLoad(files: List<RemoteFile>, loaded: Map<String, Long>): Long =
        files.distinctBy { it.sha256 ?: it.path }.sumOf { maxOf(0, it.size - (loaded[it.sha256] ?: 0)) }

    fun check(plan: SetPlan) {
        needs(listOf(plan)).find { !it.fits }?.let { throw SyncException(Problem.NO_SPACE, it.label) }
    }

    private fun placeOf(target: Target, plan: SetPlan, places: MutableMap<String, Place>): Place {
        val volume = volumes.of(target.tree.uri)
        return if (volume != null) {
            places.getOrPut(volume.id) { Place(volume.label, volume.free) }
        } else {
            places.getOrPut(target.tree.uri.toString()) {
                val sample = plan.files.firstNotNullOfOrNull { it.doc }?.takeIf { !it.isFolder }
                Place(null, volumes.free(target.tree.uri, sample))
            }
        }
    }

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
