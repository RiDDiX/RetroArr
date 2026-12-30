package app.retroarr.sync.sync

import android.os.SystemClock
import app.retroarr.sync.Graph
import app.retroarr.sync.Problem
import app.retroarr.sync.SyncException
import app.retroarr.sync.files.Targets
import app.retroarr.sync.net.GameSet
import app.retroarr.sync.net.ServerAddress
import app.retroarr.sync.net.SyncApi
import app.retroarr.sync.store.InstalledSet
import app.retroarr.sync.store.QueueEntry
import app.retroarr.sync.store.QueueStatus
import app.retroarr.sync.store.RunState

/** How a game of the list stands. */
enum class GameState {
    ABSENT, PRESENT, OUTDATED, CHANGED, UNCHECKED, CONFLICT, HASHING, NOT_OFFERED, NO_FOLDER, UNASSIGNED,
}

/** One game of the list. [set] is null for a game that is only on the device. */
class Game(
    val setId: String,
    val title: String,
    val platform: String,
    val size: Long,
    val state: GameState,
    val set: GameSet?,
    val plan: SetPlan? = null,
    val installed: InstalledSet? = null,
    /** File and other game of a [GameState.CONFLICT] between two games. */
    val collision: String? = null,
    /** What became of the game in the last run. */
    val result: QueueEntry? = null,
    /** Bytes a sync would transfer, as far as that is known without reading files. */
    val toLoad: Long = 0,
) {
    val canBeChosen get() = set?.canBeChosen == true

    /** Server of a game that is only on the device. Another one can use the same [setId] for a different game. */
    val formerServer get() = if (set == null) installed?.server else null
}

class LibraryView(
    val readAt: Long?,
    val collections: List<String>,
    val games: List<Game>,
    val chosen: Set<String>,
    /** Free bytes where the base folder and the second one are, null when Android doesn't tell. */
    val free: Long?,
)

/** Pairing, the catalog and its comparison with the device. Everything in here blocks. */
class Library(private val graph: Graph) {
    private val settings = graph.settings

    /** The last [view], so that a screen has something to show at once. */
    @Volatile
    var last: LibraryView? = null
        private set

    @Volatile
    private var refreshedAt: Long? = null

    /** The catalog should be read again: it is some minutes old, or something has changed that it depends on. */
    val isStale get() = refreshedAt.let { it == null || SystemClock.elapsedRealtime() - it > STALE_AFTER }

    fun expire() {
        refreshedAt = null
    }

    fun pair(address: String, code: String) {
        val server = ServerAddress.parse(address)
        val pairing = SyncApi(server, token = null).pair(code)
        graph.tokens.save(server.base, pairing.token)
        if (settings.server != server.base) graph.queue.fill(emptyList())
        settings.server = server.base
        settings.deviceName = pairing.deviceName
        settings.catalogProblem = null
        expire()
        // The queue of a run that ended because the access was withdrawn can go on now.
        val waits = graph.queue.entries().any { it.status == QueueStatus.WAITING }
        settings.setRun(if (waits) RunState.INTERRUPTED else RunState.NONE)
    }

    /** Forgets the token. Games, what is known about them and the folders stay. */
    fun disconnect() {
        graph.tokens.clear()
        graph.queue.fill(emptyList())
        settings.server = null
        settings.deviceName = null
        settings.catalogProblem = null
        settings.setRun(RunState.NONE)
    }

    /** Reads the whole catalog. When anything goes wrong the old one stays. */
    fun refresh() {
        try {
            graph.networks.check(settings.anyNetwork)
            val connection = graph.connection()
            val manifest = connection.api.manifest()
            val bios = if (settings.syncBios) connection.api.bios() else emptyList()
            graph.catalog.replace(
                connection.server, manifest.collections, manifest.sets + bios, System.currentTimeMillis(),
            )
            settings.catalogProblem = null
        } catch (e: SyncException) {
            settings.catalogProblem = e.problem
            graph.errors.add(e.problem, e.detail)
            throw e
        } finally {
            refreshedAt = SystemClock.elapsedRealtime()
        }
    }

    /** Asks again for games whose checksums the server is still calculating. True when something changed. */
    fun refreshHashing(sets: List<GameSet>): Boolean {
        graph.networks.check(settings.anyNetwork)
        val answer = graph.connection().api.current(sets)
        graph.catalog.update(sets.map { it.setId }, answer)
        return answer.mapTo(HashSet()) { it.json } != sets.mapTo(HashSet()) { it.json }
    }

    /** Compares the catalog with the target folders. Reads folder listings, but no file. */
    fun view(): LibraryView {
        val server = settings.server
        val catalog = server?.let(graph.catalog::load)
        val known = graph.localFiles.all()
        val targets = graph.targets()
        val planner = Planner(targets, graph.localFiles, graph.volumes, find = known::get)
        val installed = graph.localFiles.installed()
        val ofServer = installed.filter { it.server == server }.associateBy { it.setId }
        val chosen = server?.let(graph.catalog::selection).orEmpty()
        val results = graph.queue.entries().associateBy { it.setId }
        val loaded = graph.staging.loaded()

        val sets = catalog?.sets.orEmpty()
        val collisions = planner.collisions(sets.filter { it.setId in chosen || it.setId in ofServer })
        val games = sets.map { set ->
            val plan = planner.plan(set)
            val collision = collisions[set.setId].takeIf { !plan.isPresent }
            val state = state(plan, collision)
            Game(
                setId = set.setId,
                title = set.title,
                platform = set.platform.name,
                size = set.size,
                state = state,
                set = set,
                plan = plan,
                // Without a plan for its files nothing else notices that they are gone.
                installed = ofServer[set.setId]?.takeUnless { state == GameState.NOT_OFFERED && isDeleted(it, targets) },
                collision = collision,
                result = results[set.setId],
                toLoad = if (collision != null || plan.problem == Problem.FOREIGN_FILE) 0 else graph.space.toLoad(plan, loaded),
            )
        }.sortedWith(compareBy<Game> { it.set!!.isBios }.thenBy(String.CASE_INSENSITIVE_ORDER) { it.platform }
            .thenBy(String.CASE_INSENSITIVE_ORDER) { it.title })
        return LibraryView(
            readAt = catalog?.readAt,
            collections = catalog?.collections.orEmpty(),
            games = games + unassigned(games, installed, targets),
            chosen = chosen,
            free = free(),
        ).also { last = it }
    }

    private fun free(): Long? = listOfNotNull(settings.baseTree, settings.secondTree)
        .distinctBy { graph.volumes.of(it)?.id ?: it }
        .map { graph.volumes.free(it, null) ?: return null }
        .ifEmpty { null }?.sum()

    private fun state(plan: SetPlan, collision: String?): GameState = when {
        plan.isPresent -> GameState.PRESENT
        plan.problem == Problem.HASHING -> GameState.HASHING
        plan.problem == Problem.NOT_OFFERED || plan.problem == Problem.UNSAFE_PATH -> GameState.NOT_OFFERED
        plan.problem == Problem.FOREIGN_FILE || collision != null -> GameState.CONFLICT
        plan.problem != null -> GameState.NO_FOLDER
        plan.files.any { it.local == Local.CHANGED } -> GameState.CHANGED
        plan.replaced.isNotEmpty() -> GameState.OUTDATED
        plan.unchecked.isNotEmpty() -> GameState.UNCHECKED
        else -> GameState.ABSENT
    }

    /**
     * Games on the device that the server no longer assigns. When another game has taken over all their files, for
     * example after RetroArr merged two entries, there is nothing left to show.
     */
    private fun unassigned(games: List<Game>, installed: List<InstalledSet>, targets: Targets): List<Game> {
        val assigned = games.flatMapTo(HashSet()) { game -> game.plan?.files.orEmpty().mapNotNull { it.known?.document } }
        val ids = games.mapTo(HashSet()) { it.setId }
        return installed.filter { set ->
            val own = set.server == settings.server && set.setId in ids
            !own && set.files.any { it.current && it.file.document !in assigned }
        }.filterNot { set ->
            isDeleted(set, targets).also { if (it) graph.localFiles.forget(set) }
        }.map { set ->
            Game(
                setId = set.setId,
                title = set.title,
                platform = set.platform,
                size = set.files.filter { it.current }.sumOf { it.file.size },
                state = GameState.UNASSIGNED,
                set = null,
                installed = set,
            )
        }
    }

    private fun isDeleted(set: InstalledSet, targets: Targets): Boolean = try {
        set.files.none { targets.treeOf(it.file.uri).find(it.file.path) != null }
    } catch (e: SyncException) {
        false
    }

    private companion object {
        const val STALE_AFTER = 5 * 60_000L
    }
}
