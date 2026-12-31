package app.retroarr.sync.sync

import app.retroarr.sync.Problem
import app.retroarr.sync.StopSignal
import app.retroarr.sync.SyncException
import app.retroarr.sync.files.Doc
import app.retroarr.sync.files.Download
import app.retroarr.sync.files.Staging
import app.retroarr.sync.files.Target
import app.retroarr.sync.files.Targets
import app.retroarr.sync.files.Volumes
import app.retroarr.sync.files.hex
import app.retroarr.sync.files.isSafePath
import app.retroarr.sync.files.nameKey
import app.retroarr.sync.net.GameSet
import app.retroarr.sync.net.RemoteFile
import app.retroarr.sync.net.SetState
import app.retroarr.sync.store.LocalFile
import app.retroarr.sync.store.LocalFiles
import java.security.MessageDigest

/** What is in the target folder where a file of the server belongs. */
enum class Local {
    ABSENT,

    /** Has the server's content. */
    PRESENT,

    /** Could have it, only reading the file will tell. */
    UNCHECKED,

    /** As the app wrote it, but the server has another version now. */
    OUTDATED,

    /** Written by the app, then changed by someone else. */
    CHANGED,

    /** Not written by the app, and something else than the server has. */
    FOREIGN,
}

class FilePlan(val file: RemoteFile, val local: Local, val doc: Doc?, val known: LocalFile?)

/** What a sync of [set] has to do. [problem] tells why it can't. */
class SetPlan(
    val set: GameSet,
    val target: Target?,
    val files: List<FilePlan>,
    val problem: Problem? = null,
    val detail: String? = null,
) {
    val replaced = files.filter { it.local == Local.OUTDATED || it.local == Local.CHANGED }
    val missing = files.filter { it.local == Local.ABSENT }
    val unchecked = files.filter { it.local == Local.UNCHECKED }
    val writes = files.filter { it in missing || it in replaced }

    /**
     * The entry point when only other files change. It is written again from what is there, so that no emulator finds
     * it while they are replaced. One that is not from the app stays where it is.
     */
    val renewed = files.lastOrNull()?.takeIf {
        replaced.isNotEmpty() && it.local == Local.PRESENT && it.known?.written == it.file.sha256
    }
    val isPresent = files.isNotEmpty() && files.all { it.local == Local.PRESENT }

    /** SHA-256 of the files the game needs no download for any more. */
    val present = files.partition { it.local == Local.PRESENT }.let { (there, others) ->
        there.mapNotNullTo(HashSet()) { it.file.sha256 } - others.mapNotNull { it.file.sha256 }.toSet()
    }

    /**
     * Stands for exactly this replacement: these files with this content by that version. The user's consent is kept
     * under it, so it doesn't count for a later version or for other changes on the device.
     */
    val replaceToken: String? = if (replaced.isEmpty()) {
        null
    } else {
        val what = replaced.joinToString("\n", "${set.version}\n") { "${it.doc?.key} ${it.known?.sha256}" }
        MessageDigest.getInstance("SHA-256").digest(what.toByteArray()).hex()
    }
}

/** Which files are read to learn their content. */
enum class Reading { NONE, DOUBTFUL, ALL }

/** Compares games of the server with the target folders and with what the app remembers. Changes no file. */
class Planner(
    private val targets: Targets,
    private val files: LocalFiles,
    private val volumes: Volumes,
    private val stop: StopSignal = StopSignal(),
    private val find: (document: String) -> LocalFile? = files::find,
) {
    private val chosen = HashMap<String, Target>()

    /** Free bytes by volume, less what the games that got their folder will take. */
    private val room = HashMap<String, Long>()

    /**
     * The folder of [set], the same as long as this object lives. A game stays on the storage it is on, a new one goes
     * where more is free. Null when the user has not picked a folder.
     */
    fun target(set: GameSet): Target? {
        chosen[set.setId]?.let { return it }
        val all = targets.of(set.platform)
        val target = if (all.size < 2) all.firstOrNull()?.getOrThrow() else {
            // On a card that is out the game could be as well, so that one fails instead of loading it twice.
            holder(set, all.mapNotNull { it.getOrNull() }) ?: roomiest(set, all.map { it.getOrThrow() })
        }
        return target?.also { chosen[set.setId] = it }
    }

    /** The folder that has files of [set]. If several do, the one with the server's content, then the one that could have it. */
    private fun holder(set: GameSet, targets: List<Target>): Target? = targets.map { target ->
        target to set.files.mapNotNull { file ->
            target.tree.find(target.path(file.path))?.let { Triple(file, it, find(it.key)?.sha256) }
        }
    }.filter { it.second.isNotEmpty() }.maxWithOrNull(
        compareBy(
            { (_, there) -> there.count { (file, _, sha256) -> sha256 != null && sha256 == file.sha256 } },
            { (_, there) -> there.count { (file, doc, sha256) -> sha256 == null && doc.size == file.size } },
            { (_, there) -> there.size },
        ),
    )?.first

    /**
     * The folder with the most loaded of [set], as from the other one it would have to be copied. Else the one with
     * more room, or the first when Android doesn't tell how much is free.
     */
    private fun roomiest(set: GameSet, targets: List<Target>): Target {
        val begun = targets.associateWith { loaded(set, it) }
        val places = targets.map { target ->
            val volume = volumes.of(target.tree.uri) ?: return targets.maxBy(begun::getValue)
            if (volume.id !in room) room[volume.id] = volume.free ?: return targets.maxBy(begun::getValue)
            target to volume.id
        }
        val (target, id) = places.maxWith(compareBy({ begun.getValue(it.first) }, { room.getValue(it.second) }))
        room[id] = room.getValue(id) - (set.size - begun.getValue(target))
        return target
    }

    /** Bytes of [set] in the hidden folder beside the games. */
    private fun loaded(set: GameSet, target: Target): Long {
        val folder = target.tree.find(Staging.FOLDER)?.takeIf { it.isFolder } ?: return 0
        val wanted = set.files.mapNotNullTo(HashSet()) { it.sha256 }
        return target.tree.files(folder).map { Download.OfDoc(target.tree, folder, it) }
            .filter { it.sha256 in wanted }.sumOf { maxOf(0, it.size) }
    }

    /**
     * Files whose content is not known for sure stay [Local.UNCHECKED] if they are not to be read. Trouble with the
     * target folder is part of the result.
     */
    fun plan(set: GameSet, reading: Reading = Reading.NONE, onRead: (Int) -> Unit = {}): SetPlan {
        if (!set.canBeChosen) {
            return SetPlan(set, null, emptyList(), Problem.NOT_OFFERED, set.problems.firstOrNull()?.message)
        }
        set.files.find { !isSafePath(it.path) }?.let {
            return SetPlan(set, null, emptyList(), Problem.UNSAFE_PATH, it.path)
        }
        if (set.files.distinctBy { nameKey(it.path) }.size < set.files.size) {
            return SetPlan(set, null, emptyList(), Problem.UNSAFE_PATH, set.title)
        }
        val target = try {
            target(set) ?: return SetPlan(set, null, emptyList(), Problem.NO_FOLDER, set.platform.name)
        } catch (e: SyncException) {
            return SetPlan(set, null, emptyList(), e.problem, e.detail)
        }
        val plans = try {
            set.files.map { inspect(it, target, reading, onRead) }
        } catch (e: SyncException) {
            return SetPlan(set, target, emptyList(), e.problem, e.detail)
        }
        val foreign = plans.filter { it.local == Local.FOREIGN }
        return when {
            foreign.isNotEmpty() ->
                SetPlan(set, target, plans, Problem.FOREIGN_FILE, foreign.joinToString("\n") { target.path(it.file.path) })
            set.state == SetState.HASHING -> SetPlan(set, target, plans, Problem.HASHING)
            else -> SetPlan(set, target, plans)
        }
    }

    private fun inspect(file: RemoteFile, target: Target, reading: Reading, onRead: (Int) -> Unit): FilePlan {
        val path = target.path(file.path)
        val listed = target.tree.find(path) ?: return FilePlan(file, Local.ABSENT, null, null)
        if (listed.isFolder) return FilePlan(file, Local.FOREIGN, listed, null)
        // The listing can be hours old when the turn of a game comes.
        val doc = (if (reading == Reading.NONE) listed else target.tree.refreshed(path, listed))
            ?: return FilePlan(file, Local.ABSENT, null, null)

        val known = find(doc.key)
        // Without a time a change of the same size doesn't show, so a sync reads such a file.
        val isKnown = known?.isUnchanged(doc) == true &&
            (reading == Reading.NONE || reading == Reading.DOUBTFUL && doc.modified > 0)
        if (isKnown) return FilePlan(file, compare(file, known!!), doc, known)

        val otherSize = doc.size >= 0 && doc.size != file.size
        if (known?.written == null && otherSize) return FilePlan(file, Local.FOREIGN, doc, known)
        if (reading == Reading.NONE || file.sha256 == null) return FilePlan(file, Local.UNCHECKED, doc, known)
        val (_, sha256) = target.tree.digest(doc) {
            stop.check()
            onRead(it)
        }
        files.record(doc, path, sha256)
        val now = files.find(doc.key)!!
        return FilePlan(file, compare(file, now), doc, now)
    }

    private fun compare(file: RemoteFile, known: LocalFile): Local = when {
        file.sha256 == null -> Local.UNCHECKED
        known.sha256 == file.sha256 -> Local.PRESENT
        known.written == null -> Local.FOREIGN
        known.sha256 == known.written -> Local.OUTDATED
        else -> Local.CHANGED
    }

    /**
     * Games of [sets] that want one file with different content, with the file and the other games. The server can't
     * see this, it doesn't know which platforms share a folder here.
     */
    fun collisions(sets: Collection<GameSet>): Map<String, String> {
        class Wish(val set: GameSet, val path: String, val sha256: String)

        // The biggest first, small ones still find room later.
        val wishes = sets.filter { it.canBeChosen }.sortedByDescending { it.size }.flatMap { set ->
            val target = try {
                target(set)
            } catch (e: SyncException) {
                null
            }
            if (target == null) emptyList() else set.files.mapNotNull { file ->
                file.sha256?.let { target.key(file.path) to Wish(set, target.path(file.path), it) }
            }
        }.groupBy({ it.first }, { it.second })
        val result = HashMap<String, String>()
        for (group in wishes.values) {
            if (group.distinctBy { it.sha256 }.size < 2) continue
            for (wish in group) {
                val others = group.filter { it.sha256 != wish.sha256 }.map { it.set.title }.distinct()
                result.putIfAbsent(wish.set.setId, wish.path + "\n" + others.joinToString())
            }
        }
        return result
    }
}
