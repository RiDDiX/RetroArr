package app.retroarr.sync.sync

import android.database.sqlite.SQLiteException
import android.database.sqlite.SQLiteFullException
import android.net.Uri
import android.os.SystemClock
import app.retroarr.sync.Graph
import app.retroarr.sync.Problem
import app.retroarr.sync.StopSignal
import app.retroarr.sync.StoppedException
import app.retroarr.sync.SyncException
import app.retroarr.sync.net.GameSet
import app.retroarr.sync.net.RemoteFile
import app.retroarr.sync.net.SetState
import app.retroarr.sync.net.SyncApi
import app.retroarr.sync.store.QueueEntry
import app.retroarr.sync.store.QueueStatus
import app.retroarr.sync.store.RunState

/** Works through the queue, one game after the other. One object is good for one run. */
class SyncEngine(
    private val graph: Graph,
    private val stop: StopSignal,
    private val onProgress: (Progress) -> Unit = {},
) {
    private val settings = graph.settings
    private val queue = graph.queue
    private val targets = graph.targets()
    private val planner = Planner(targets, graph.localFiles, graph.volumes, stop)
    private val publisher = graph.publisher(targets, stop) { count ->
        copied += count
        report(Work.COPYING, copied, copyBytes)
    }

    private lateinit var server: String
    private lateinit var api: SyncApi

    /** The games of the queue as the server described them last. A game it no longer assigns is missing. */
    private val sets = HashMap<String, GameSet>()
    private var collisions = emptyMap<String, String>()
    private var unsettled = emptyMap<Pair<String, Uri>, SyncException>()

    /** Games outside the queue. They stay as they are during a run. */
    private val installed by lazy {
        graph.localFiles.installed().filter { it.server == server && it.setId !in sets }
            .mapNotNull { graph.catalog.find(it.setId) }
    }

    /** Bytes still to load, by game. */
    private val pending = LinkedHashMap<String, Long>()
    private var pendingBytes = 0L

    /** What the games in [pending] have already, by game. */
    private val present = HashMap<String, Set<String>>()
    private val updates = HashMap<String, Int>()
    private val retries = Retries(stop) { report(Work.RECONNECTING, loaded, loadBytes) }
    private var games = 0

    private var current: QueueEntry? = null
    private var loadedBefore = 0L
    private var loaded = 0L
    private var loadBytes = 0L
    private var copied = 0L
    private var copyBytes = 0L
    private val speed = Speed()
    private val timing = Timing()

    fun run() {
        settings.setRun(RunState.RUNNING)
        try {
            work()
            settings.setRun(RunState.FINISHED)
        } catch (e: StoppedException) {
            settings.setRun(
                when (stop.reason) {
                    StopSignal.Reason.PAUSED -> RunState.PAUSED
                    StopSignal.Reason.CANCELLED -> RunState.CANCELLED
                    else -> RunState.INTERRUPTED
                },
            )
        } catch (e: SyncException) {
            interrupted(e.problem, e.detail)
        } catch (e: SQLiteFullException) {
            interrupted(Problem.NO_SPACE, null)
        } catch (e: SQLiteException) {
            interrupted(Problem.STORAGE_REFUSED, null)
        } finally {
            timing.enter(null)
            timing.text()?.let { settings.lastTransfer = it }
        }
    }

    private fun interrupted(problem: Problem, detail: String?) {
        // The catalog can't be read either, and the user has to do the same about it.
        if (problem == Problem.ACCESS_WITHDRAWN || problem == Problem.NOT_PAIRED) settings.catalogProblem = problem
        settings.setRun(RunState.INTERRUPTED, problem, detail)
        try {
            graph.errors.add(problem, detail)
        } catch (e: SQLiteException) {
            // Without space for the database there is no entry in the log either.
        }
    }

    private fun work() {
        report(Work.PREPARING)
        unsettled = publisher.recover()
        val connection = graph.connection(stop)
        server = connection.server
        api = connection.api

        val all = queue.entries()
        for (entry in all) graph.catalog.find(entry.setId)?.let { sets[entry.setId] = it }
        refresh(all.filter { it.status == QueueStatus.WAITING }.map { it.setId }, Retries.FEW)
        val waiting = all.filterTo(ArrayList()) { it.status == QueueStatus.WAITING }
        val staged = graph.staging.loaded()
        for (entry in waiting) {
            stop.check()
            await(entry.setId, staged)
        }
        games = all.size

        val polls = Polls()
        while (true) {
            stop.check()
            val (hashing, ready) = waiting.partition { sets[it.setId]?.state == SetState.HASHING }
            if (waiting.isEmpty()) break
            if (hashing.isNotEmpty() && polls.isDue()) {
                refresh(hashing.map { it.setId })
                polls.done(hashing.sumOf { entry -> sets[entry.setId]?.files.orEmpty().count { it.sha256 == null } })
            } else if (ready.isNotEmpty()) {
                val entry = ready.first()
                process(entry)
                if (entry.setId !in pending) waiting -= entry
            } else if (polls.isHopeless()) {
                hashing.forEach { queue.set(it.setId, QueueStatus.SKIPPED, Problem.HASHING) }
                waiting -= hashing.toSet()
            } else {
                current = null
                report(Work.WAITING)
                polls.sleep(stop)
            }
        }
        graph.staging.keepOnly(graph.catalog.hashes() + graph.journal.neededDownloads())
    }

    /** Asks for the present state of [setIds], which also makes the server calculate their checksums first. */
    private fun refresh(setIds: List<String>, attempts: Int = Int.MAX_VALUE) {
        val answer = ask(setIds.mapNotNull { sets[it] }, attempts)
        graph.catalog.update(setIds, answer)
        sets.keys -= setIds.toSet()
        for (set in answer) if (set.setId in setIds) sets[set.setId] = set

        collisions = planner.collisions(sets.values + installed)
    }

    private fun ask(known: List<GameSet>, attempts: Int): List<GameSet> {
        while (true) {
            try {
                checkNetwork()
                return api.current(known).also { retries.succeeded() }
            } catch (e: SyncException) {
                retries.pause(e, attempts)
            }
        }
    }

    private fun checkNetwork() = graph.networks.check(settings.anyNetwork)

    private fun await(setId: String, staged: Map<String, Long> = graph.staging.loaded()) {
        val plan = sets[setId]?.let { planner.plan(it) }
        val bytes = plan?.let { graph.space.toLoad(it, staged) } ?: 0
        present[setId] = plan?.present.orEmpty()
        pending[setId] = bytes
        pendingBytes += bytes
    }

    private fun process(entry: QueueEntry) {
        current = entry
        loaded = 0
        loadBytes = pending.remove(entry.setId) ?: 0
        pendingBytes -= loadBytes
        copied = 0
        copyBytes = 0
        try {
            queue.set(entry.setId, sync(entry.setId))
        } catch (e: SyncException) {
            if (e.problem.endsRun) throw e
            if (e.problem in OUTDATED_CATALOG && updates.merge(entry.setId, 1, Int::plus)!! < MAX_UPDATES) {
                // The game changed on the server. It stays in the queue, with what the server says now.
                stop.sleep(UPDATE_PAUSE)
                refresh(listOf(entry.setId))
                await(entry.setId)
            } else {
                val status = if (e.problem in SKIPS) QueueStatus.SKIPPED else QueueStatus.FAILED
                queue.set(entry.setId, status, e.problem, e.detail)
                graph.errors.add(e.problem, e.detail)
            }
        } finally {
            loadedBefore += loaded
        }
    }

    private fun sync(setId: String): QueueStatus {
        val set = sets[setId] ?: throw SyncException(Problem.NOT_ASSIGNED)
        val tree = planner.target(set)?.tree?.uri
        for ((place, reason) in unsettled) {
            // What waits on a card that is out does not keep the game from another one.
            if (place.first == setId && (place.second == tree || !reason.isFolderLost)) throw reason
        }

        var read = 0L
        report(Work.COMPARING, 0, set.size)
        val plan = planner.plan(set, Reading.DOUBTFUL) {
            read += it
            report(Work.COMPARING, read, set.size)
        }
        if (plan.problem != null) throw SyncException(plan.problem, plan.detail)
        if (plan.isPresent) {
            graph.localFiles.install(server, set, plan.files.map { it.doc!!.key })
            dropStaged(set.files, tree)
            return QueueStatus.PRESENT
        }
        collisions[setId]?.let { throw SyncException(Problem.TWO_GAMES, it) }
        if (plan.replaceToken != null && !queue.isConfirmed(plan)) {
            throw SyncException(Problem.NOT_CONFIRMED, plan.replaced.joinToString("\n") { it.file.path })
        }
        plan.target!!.let { it.tree.verify(it.subfolder) }
        val keep = neededLater(tree)
        graph.space.check(plan, keep)

        val writes = plan.writes.map { it.file }
        val staged = graph.staging.loaded()
        val downloader = Downloader(api, graph.staging, stop, ::checkNetwork, retries, HashSet(staged.keys), timing) {
            loaded += it
            speed.add(it)
            report(Work.LOADING, loaded, loadBytes)
        }
        loadBytes = graph.space.toLoad(plan, staged)
        report(Work.LOADING, 0, loadBytes)
        for (file in writes) downloader.fetch(set, file, plan.target.tree)

        copyBytes = writes.sumOf { it.size } + (plan.renewed?.file?.size ?: 0)
        report(Work.COPYING, 0, copyBytes)
        timing.placed(writes.size, publisher.publish(server, plan, keep))
        queue.confirm(setId, null)
        dropStaged(writes, tree)
        return QueueStatus.INSTALLED
    }

    /** Files another waiting or unfinished game needs as well stay, so they are loaded once. */
    private fun dropStaged(files: List<RemoteFile>, tree: Uri?) =
        graph.staging.drop(files.mapNotNullTo(HashSet()) { it.sha256 }) { neededLater(tree) }

    private fun neededLater(tree: Uri?): Set<String> =
        pending.keys.flatMapTo(HashSet(graph.journal.neededDownloads(tree))) { id ->
            sets[id]?.files.orEmpty().mapNotNull { it.sha256 } - present[id].orEmpty()
        }

    private fun report(work: Work, done: Long = 0, bytes: Long = 0) = onProgress(
        Progress(
            work = work,
            setId = current?.setId,
            title = current?.title,
            game = games - pending.size,
            games = games,
            done = done,
            bytes = bytes,
            allDone = loadedBefore + loaded,
            allBytes = loadedBefore + loadBytes + pendingBytes,
            perSecond = if (work == Work.LOADING) speed.perSecond() else 0,
        ),
    )

    /** When to ask for missing checksums again. */
    private class Polls {
        private val start = now()
        private var last = now()
        private var missing = Int.MAX_VALUE
        private var progress = now()

        private val interval get() = when {
            now() - start < 60_000 -> 5_000L
            now() - start < 300_000 -> 10_000L
            else -> 30_000L
        }

        fun isDue() = now() - last >= interval

        fun done(stillMissing: Int) {
            // While a game was loaded nobody asked, and after some minutes of that the server stops calculating.
            val isLate = now() - last > 2 * interval
            last = now()
            if (stillMissing != missing || isLate) progress = last
            missing = stillMissing
        }

        /** One big file on a slow disk takes long, but not that long. */
        fun isHopeless() = now() - progress > 45 * 60_000

        fun sleep(stop: StopSignal) = stop.sleep(maxOf(1, last + interval - now()))

        private fun now() = SystemClock.elapsedRealtime()
    }

    /** Bytes per second over the last seconds. */
    private class Speed {
        private val samples = ArrayDeque<Pair<Long, Long>>()

        fun add(bytes: Long) {
            val now = SystemClock.elapsedRealtime()
            val last = samples.lastOrNull()
            if (last != null && now - last.first < SAMPLE) {
                samples[samples.lastIndex] = last.first to last.second + bytes
            } else {
                samples.addLast(now to bytes)
            }
            while (now - samples.first().first > WINDOW) samples.removeFirst()
        }

        fun perSecond(): Long {
            val first = samples.firstOrNull()?.first ?: return 0
            val time = SystemClock.elapsedRealtime() - first
            return if (time < 1_000) 0 else samples.sumOf { it.second } * 1_000 / time
        }

        private companion object {
            const val WINDOW = 5_000L
            const val SAMPLE = 250L
        }
    }

    private companion object {
        const val MAX_UPDATES = 3
        const val UPDATE_PAUSE = 2_000L

        /** The server has the file no longer in the version its catalog had. */
        val OUTDATED_CATALOG = setOf(Problem.FILE_GONE, Problem.FILE_NOT_READY, Problem.OTHER_VERSION)

        /** Nothing went wrong, but the game can't or must not be synced as things are. */
        val SKIPS = setOf(
            Problem.NOT_ASSIGNED, Problem.HASHING, Problem.NOT_OFFERED, Problem.NO_FOLDER, Problem.FOREIGN_FILE,
            Problem.TWO_GAMES, Problem.NOT_CONFIRMED, Problem.UNSAFE_PATH,
        )
    }
}
