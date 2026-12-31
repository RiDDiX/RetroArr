package app.retroarr.sync.sync

import android.net.Uri
import app.retroarr.sync.Problem
import app.retroarr.sync.StopSignal
import app.retroarr.sync.StoppedException
import app.retroarr.sync.SyncException
import app.retroarr.sync.files.BUFFER_SIZE
import app.retroarr.sync.files.Doc
import app.retroarr.sync.files.Staging
import app.retroarr.sync.files.Targets
import app.retroarr.sync.files.Tree
import app.retroarr.sync.files.digest
import app.retroarr.sync.store.Database
import app.retroarr.sync.store.Journal
import app.retroarr.sync.store.LocalFiles
import app.retroarr.sync.store.Phase
import app.retroarr.sync.store.Publication
import app.retroarr.sync.store.PublicationFile
import app.retroarr.sync.store.Step
import java.io.IOException
import java.io.InputStream

/**
 * Moves the checked files of a game from the staging area into its folder.
 *
 * All new files are written under temporary names and read back. A download that is already in the picked folder is
 * only moved, and read once if an earlier process left it. Then the files they replace step aside, the entry
 * point first, and the new ones get their names, the entry point last. A provider that can't rename gets each file
 * under its final name right away, in the same order.
 *
 * The journal knows every step before it happens. After a kill [recover] finishes the game or takes away exactly what
 * this app left.
 */
class Publisher(
    private val database: Database,
    private val journal: Journal,
    private val files: LocalFiles,
    private val targets: Targets,
    private val staging: Staging,
    private val stop: StopSignal,
    private val onBytes: (Long) -> Unit = {},
) {
    /** Downloads in [keep] are needed again, so they are copied and not moved. Returns how many were moved. */
    fun publish(server: String, plan: SetPlan, keep: Set<String>): Int {
        val target = plan.target!!
        val lastUse = plan.writes.associateBy { it.file.sha256!! }
        val writes = plan.writes.map {
            val sha256 = it.file.sha256!!
            val isLast = sha256 !in keep && it === lastUse[sha256]
            Triple(it.file, it.doc?.name, if (isLast) staging.movable(target.tree, sha256) else null)
        } + listOfNotNull(plan.renewed).map { Triple(it.file, it.doc?.name, null) }
        val publication = journal.begin(server, plan.set, target.tree.uri, target.subfolder, writes)
        try {
            val read = write(publication, target.tree)
            journal.phase(publication, Phase.SWAPPING)
            swap(publication, target.tree) { if (it !in read) onBytes(it.size) }
            finish(publication, target.tree)
            return publication.files.count { it.isMoved }
        } catch (e: StoppedException) {
            giveUp(publication, target.tree)
            throw e
        } catch (e: SyncException) {
            giveUp(publication, target.tree, e)
            throw e
        }
    }

    /** Settles what an earlier process left. Returns what it could not settle now, by game and picked folder. */
    fun recover(): Map<Pair<String, Uri>, SyncException> {
        val unsettled = HashMap<Pair<String, Uri>, SyncException>()
        for (publication in journal.open()) {
            val tree = targets.tree(publication.tree)
            try {
                disown(publication, tree)
                mend(publication, tree)
                when (publication.phase) {
                    Phase.WRITING, Phase.UNDOING -> undo(publication, tree)
                    Phase.SWAPPING -> {
                        // A card can lose the renames of the last seconds when the power goes, the journal does not.
                        // Later, while tidying, nothing tells the old file from one of the user, so that one stays.
                        for (file in publication.files) {
                            if (file.direct || file.step <= Step.ROOM_MADE) continue
                            val folder = tree.find(file.folder) ?: continue
                            // Beside a file in its place, one in the staging area is only left over.
                            val isUnnamed = tree.child(folder, file.tempName) != null ||
                                file.isMoved && staging.find(tree, file.tempName) != null &&
                                !hasContent(tree, tree.child(folder, file.name), file)
                            if (isUnnamed) journal.step(file, Step.NONE)
                        }
                        // Of these only the earlier process knows the content. Others can have changed them since.
                        val unread = publication.files.filterTo(HashSet()) { !it.isMoved || it.step > Step.ROOM_MADE }
                        try {
                            swap(publication, tree)
                            finish(publication, tree, unread)
                        } catch (e: SyncException) {
                            giveUp(publication, tree, e)
                            throw e
                        }
                    }
                    Phase.TIDYING -> tidy(publication, tree)
                }
                if (publication.phase == Phase.TIDYING) {
                    staging.drop(publication.files.mapTo(HashSet()) { it.sha256 }, journal::neededDownloads)
                }
            } catch (e: SyncException) {
                unsettled[publication.set.setId to publication.tree] = e
            }
        }
        return unsettled
    }

    /** Meanwhile the user can have put an own file in the place of an unfinished one. That one stays. */
    private fun disown(publication: Publication, tree: Tree) {
        for (file in publication.files) {
            if (file.step != Step.FILLING) continue
            val folder = tree.find(file.folder) ?: continue
            val doc = tree.child(folder, file.name) ?: continue
            if (doc.isFolder || !isBeginning(tree, doc, tree.child(folder, file.tempName), file)) {
                journal.step(file, Step.ROOM_MADE)
            }
        }
    }

    /**
     * Without power in the middle of a rename or a move the card can have both names, and its check empties one of them.
     * That one goes, or it would pass for a file of the user.
     */
    private fun mend(publication: Publication, tree: Tree) {
        for (file in publication.files) {
            if (file.direct) continue
            val folder = tree.find(file.folder) ?: continue
            val aside = file.asideName?.let { tree.child(folder, it) }
            val temp = if (file.step > Step.ROOM_MADE) tree.child(folder, file.tempName) else null
            // The move can still be lost when the name after it is not.
            val isHidden = file.step > Step.ROOM_MADE && file.isMoved && temp == null
            val hidden = if (isHidden) staging.find(tree, file.tempName) else null
            val named = tree.child(folder, file.name)?.takeIf { !it.isFolder } ?: continue
            if (named.size == 0L) {
                // A new file can be empty itself. Then its name says nothing about the old one.
                val canBeNew = file.size == 0L && file.step > Step.ROOM_MADE && publication.phase != Phase.UNDOING
                val hasOther = temp != null || (hidden?.size ?: 0) > 0 || !canBeNew && (aside?.size ?: 0) > 0
                if (hasOther) tree.delete(folder, named)
            } else {
                if (temp?.size == 0L && file.size > 0) tree.delete(folder, temp)
                // While the new file has the name, an empty old one is just that.
                if (aside?.size == 0L && (isOld(named, file) || !hasContent(tree, named, file))) tree.delete(folder, aside)
            }
        }
    }

    /** Whether [doc] is an old file with the same content as the new one, as an entry point that stays the same. */
    private fun isOld(doc: Doc, file: PublicationFile) = file.oldName != null && files.find(doc.key)?.sha256 == file.sha256

    private fun isBeginning(tree: Tree, doc: Doc, temp: Doc?, file: PublicationFile): Boolean {
        if (temp == null && staging.checked(file.sha256) == null) return false
        val now = tree.digest(doc)
        return now == digestOf(now.first) { if (temp != null) tree.open(temp) else staged(file) }
    }

    private fun digestOf(limit: Long = Long.MAX_VALUE, open: () -> InputStream) = try {
        open().use { it.digest(limit) }
    } catch (e: SyncException) {
        throw e
    } catch (e: IOException) {
        throw SyncException(Problem.STORAGE_REFUSED, cause = e)
    }

    /** Returns the files that are moved but had to be read first. */
    private fun write(publication: Publication, tree: Tree): Set<PublicationFile> {
        val read = HashSet<PublicationFile>()
        for (file in publication.files) {
            stop.check()
            val folder = tree.folder(file.folder)
            if (file.isMoved) {
                // One with its name can only be left over from a publication the journal no longer knows.
                deleteTemp(file, tree)
                val doc = staging.find(tree, file.tempName) ?: throw SyncException(Problem.STORAGE_REFUSED, file.path)
                val isIntact = staging.isIntact(tree, doc, file.sha256, file.size) {
                    stop.check()
                    read += file
                    onBytes(it.toLong())
                }
                if (isIntact) continue
                staging.discard(tree, file.tempName)
                throw SyncException(Problem.READ_BACK, file.path)
            }
            val temp = tree.createFile(folder, file.tempName)
            if (!temp.canRename) {
                journal.direct(file)
                if (file.oldName == null) {
                    tree.delete(folder, temp)
                    continue
                }
            }
            // An entry point that stays the same was not loaded.
            val same = file.oldName?.let { tree.child(folder, it) }?.takeIf { isOld(it, file) }
            fill(tree, temp, file, stoppable = true) { if (same != null) tree.open(same) else staged(file) }
        }
        return read
    }

    private fun swap(publication: Publication, tree: Tree, onMoved: (PublicationFile) -> Unit = {}) {
        // Where nothing can step aside, the first old file is only deleted when all of them may go.
        for (file in publication.files) {
            if (!file.direct || file.step != Step.NONE) continue
            val folder = folderOf(file, tree)
            if (file.oldName != null) {
                oldOf(file, folder, tree)
            } else {
                tree.reread(folder)
                if (tree.child(folder, file.name) != null) throw SyncException(Problem.FOREIGN_FILE, file.path)
            }
        }
        // Moved before any old file steps aside, so the game is as before when this fails or is stopped.
        for (file in publication.files) {
            if (!file.isMoved || file.step > Step.ROOM_MADE) continue
            stop.check()
            tempOf(file, folderOf(file, tree), tree) ?: throw SyncException(Problem.STORAGE_REFUSED, file.path)
            onMoved(file)
        }
        for (file in publication.files.asReversed()) {
            if (file.oldName != null && file.step <= Step.ROOM_MADE) makeRoom(file, tree)
        }
        for (file in publication.files) {
            // An old file that was deleted can't come back, so a new one that got lost is written again.
            val isLost = file.direct && tree.child(folderOf(file, tree), file.name) == null
            if (file.step == Step.PLACED && !isLost) continue
            if (file.direct) placeDirectly(publication, file, tree) else place(file, tree)
            journal.step(file, Step.PLACED)
            if (file.direct) deleteTemp(file, tree)
        }
    }

    private fun makeRoom(file: PublicationFile, tree: Tree) {
        val folder = folderOf(file, tree)
        if (!file.direct && tree.child(folder, file.asideName!!) != null) return journal.step(file, Step.ROOM_MADE)

        val old = oldOf(file, folder, tree)
        if (file.direct) {
            journal.step(file, Step.ROOM_MADE)
            if (old != null) tree.delete(folder, old)
        } else {
            if (old != null) stepAside(folder, old, file, tree)
            journal.step(file, Step.ROOM_MADE)
        }
    }

    /** The file to replace. The user agreed to that for the file as it was then. */
    private fun oldOf(file: PublicationFile, folder: Doc, tree: Tree): Doc? {
        val old = tree.child(folder, file.oldName!!)?.let { tree.refreshed(folder, it) }
        if (old == null) return null
        val known = files.find(old.key)
        // Where files have no time, one of the same size can still be another one.
        val isSame = known?.isUnchanged(old) == true && (old.modified > 0 || tree.digest(old).second == known.sha256)
        if (!isSame) throw SyncException(Problem.NOT_CONFIRMED, file.path)
        return old
    }

    private fun stepAside(folder: Doc, old: Doc, file: PublicationFile, tree: Tree) {
        val moved = tree.rename(folder, old, file.asideName!!)
        if (moved.name == file.asideName) return
        // Under any other name a restart would not find it again.
        tree.rename(folder, moved, file.oldName!!)
        throw SyncException(Problem.NAME_REFUSED, file.path)
    }

    private fun place(file: PublicationFile, tree: Tree) {
        val folder = folderOf(file, tree)
        val temp = tree.child(folder, file.tempName)
        if (temp == null) {
            if (file.step == Step.PLACING && hasContent(tree, tree.child(folder, file.name), file)) return
            throw SyncException(Problem.STORAGE_REFUSED, file.path)
        }
        claim(file) { tree.place(folder, temp, file.name) }
    }

    /** [action] gives [file] its final name. */
    private fun claim(file: PublicationFile, action: () -> Doc): Doc {
        journal.step(file, Step.PLACING)
        try {
            return action()
        } catch (e: SyncException) {
            // What has the name now is not from here.
            if (e.problem == Problem.FOREIGN_FILE) journal.step(file, Step.ROOM_MADE)
            throw e
        }
    }

    private fun placeDirectly(publication: Publication, file: PublicationFile, tree: Tree) {
        val folder = folderOf(file, tree)
        val temp = tree.child(folder, file.tempName)
        var doc = tree.child(folder, file.name)
        if (doc == null) {
            doc = claim(file) { tree.createFile(folder, file.name) }
        } else if (!isUnfinished(file, doc)) {
            throw SyncException(Problem.FOREIGN_FILE, file.path)
        }
        journal.step(file, Step.FILLING)
        // Once an old file is gone there is only one way, and it is forward.
        fill(tree, doc, file, stoppable = publication.canUndo) { if (temp != null) tree.open(temp) else staged(file) }
    }

    /** Whether [doc] is what the app itself began under the final name of [file]. */
    private fun isUnfinished(file: PublicationFile, doc: Doc) = file.direct &&
        (file.step == Step.FILLING && doc.size <= file.size || file.step == Step.PLACING && doc.size == 0L)

    private fun deleteTemp(file: PublicationFile, tree: Tree) {
        val folder = folderOf(file, tree)
        tree.child(folder, file.tempName)?.let { tree.delete(folder, it) }
    }

    /** The new file under its temporary name, brought from the staging area if it is still there. */
    private fun tempOf(file: PublicationFile, folder: Doc, tree: Tree): Doc? {
        var temp = tree.child(folder, file.tempName)
        if (!file.isMoved) return temp
        if (temp?.size != file.size) {
            // Without power in the middle of a move the card can have it twice, and its check empties one of them.
            if (temp != null) tree.delete(folder, temp)
            temp = staging.give(tree, file.tempName, folder) ?: return null
        }
        // An old file only goes for one that is good.
        if (staging.isIntact(tree, temp!!, file.sha256, file.size) { stop.check() }) return temp
        tree.delete(folder, temp)
        throw SyncException(Problem.READ_BACK, file.path)
    }

    private fun folderOf(file: PublicationFile, tree: Tree) =
        tree.find(file.folder) ?: throw SyncException(Problem.STORAGE_REFUSED, file.path)

    private fun fill(tree: Tree, doc: Doc, file: PublicationFile, stoppable: Boolean, open: () -> InputStream) {
        tree.write(doc) { output ->
            open().use { input ->
                val buffer = ByteArray(BUFFER_SIZE)
                while (true) {
                    if (stoppable) stop.check()
                    val count = input.read(buffer)
                    if (count < 0) break
                    output.write(buffer, 0, count)
                    onBytes(count.toLong())
                }
            }
        }
        repeat(READ_BACKS) {
            val (size, sha256) = tree.digest(doc) { if (stoppable) stop.check() }
            if (size == file.size && sha256 == file.sha256) return
            // A provider with a pipe may still be busy with the last bytes.
            if (size < file.size) Thread.sleep(READ_BACK_PAUSE)
        }
        val source = digestOf(open = open)
        if (source.second != file.sha256) staging.drop(setOf(file.sha256))
        throw SyncException(Problem.READ_BACK, file.path)
    }

    private fun staged(file: PublicationFile): InputStream =
        staging.checked(file.sha256)?.open() ?: throw SyncException(Problem.STORAGE_REFUSED, file.path)

    /** The content of the files in [unread] is not known for sure. */
    private fun finish(publication: Publication, tree: Tree, unread: Set<PublicationFile> = emptySet()) {
        val placed = publication.files.map { file ->
            val folder = folderOf(file, tree)
            val doc = tree.child(folder, file.name)?.let { tree.refreshed(folder, it) }
            file to (doc ?: throw SyncException(Problem.STORAGE_REFUSED, file.path))
        }
        val found = placed.filter { it.first in unread }.associate { (file, doc) -> file.id to tree.digest(doc).second }
        val prefix = if (publication.subfolder.isEmpty()) "" else publication.subfolder + "/"
        val documents = publication.set.files.mapNotNull { tree.find(prefix + it.path)?.key }
        database.transaction {
            for ((file, doc) in placed) {
                files.record(doc, file.path, file.sha256, written = true)
                found[file.id]?.let { files.record(doc, file.path, it) }
            }
            files.install(publication.server, publication.set, documents)
            journal.phase(publication, Phase.TIDYING)
        }
        try {
            tidy(publication, tree)
        } catch (e: SyncException) {
            // The game is complete. The journal keeps the old files for the next start.
        }
    }

    private fun tidy(publication: Publication, tree: Tree) {
        for (file in publication.files) {
            val folder = tree.find(file.folder) ?: continue
            var isPlaced = file.direct || tree.child(folder, file.name) != null
            if (isPlaced) {
                deleteTemp(file, tree)
            } else {
                // A card can lose the last renames when the power goes.
                tempOf(file, folder, tree)?.let {
                    tree.place(folder, it, file.name)
                    isPlaced = true
                }
            }
            val old = file.asideName?.let { tree.child(folder, it) } ?: continue
            // The old file is better than none.
            if (isPlaced) tree.delete(folder, old) else tree.rename(folder, old, file.oldName!!)
        }
        journal.remove(publication)
    }

    private fun giveUp(publication: Publication, tree: Tree, reason: SyncException? = null) {
        if (reason?.isFolderLost == true) return
        try {
            // With a file in the way that the user has not agreed to replace, there is no way forward either.
            val isAgreed = reason?.problem != Problem.NOT_CONFIRMED
            if (!publication.canUndo && isAgreed && !isStuck(publication, tree)) return
            undo(publication, tree)
        } catch (e: SyncException) {
            // The next start tries again.
        }
    }

    /** The user deleted a folder, or a new file is needed that is no longer there. The next sync loads the game again. */
    private fun isStuck(publication: Publication, tree: Tree) = publication.files.any { file ->
        val folder = tree.find(file.folder) ?: return@any true
        val isPlaced = file.step == Step.PLACED && tree.child(folder, file.name) != null
        !isPlaced && tree.child(folder, file.tempName) == null && staging.checked(file.sha256) == null
    }

    private fun undo(publication: Publication, tree: Tree) {
        if (publication.phase == Phase.SWAPPING) journal.phase(publication, Phase.UNDOING)
        for (file in publication.files.asReversed()) {
            val folder = tree.find(file.folder) ?: continue
            val temp = tree.child(folder, file.tempName)
            val placed = tree.child(folder, file.name)
            val aside = file.asideName?.let { tree.child(folder, it) }
            // Without the one that stepped aside it can be the old file itself, back from before a kill.
            val isBack = placed != null && aside == null && !file.direct && isOld(placed, file)
            val isOurs = placed != null && !isBack && when (file.step) {
                Step.PLACED -> hasContent(tree, placed, file)
                // Without its temporary file it got its name right before a kill.
                Step.PLACING, Step.FILLING ->
                    isUnfinished(file, placed) || !file.direct && temp == null && hasContent(tree, placed, file)
                Step.NONE, Step.ROOM_MADE -> false
            }
            for (doc in listOfNotNull(temp, placed.takeIf { isOurs })) {
                if (!file.isMoved || !staging.takeBack(tree, folder, doc, file.tempName)) tree.delete(folder, doc)
            }
            // If the name is taken by now, the old file comes back under a similar one.
            aside?.let { tree.rename(folder, it, file.oldName!!) }
        }
        journal.remove(publication)
    }

    private fun hasContent(tree: Tree, doc: Doc?, file: PublicationFile) =
        doc != null && !doc.isFolder && tree.digest(doc) == file.size to file.sha256

    private companion object {
        const val READ_BACKS = 3
        const val READ_BACK_PAUSE = 500L
    }
}

internal val SyncException.isFolderLost
    get() = problem == Problem.FOLDER_GONE || problem == Problem.FOLDER_PERMISSION
