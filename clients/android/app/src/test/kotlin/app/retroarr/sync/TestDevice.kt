package app.retroarr.sync

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import app.retroarr.sync.files.Staging
import app.retroarr.sync.store.QueueEntry
import app.retroarr.sync.store.QueueStatus
import app.retroarr.sync.store.RunState
import app.retroarr.sync.sync.Library
import app.retroarr.sync.sync.Progress
import app.retroarr.sync.sync.SyncEngine
import org.junit.rules.ExternalResource
import org.junit.rules.TemporaryFolder
import org.robolectric.RuntimeEnvironment
import org.robolectric.Shadows.shadowOf
import org.robolectric.shadows.ShadowNetworkCapabilities
import org.robolectric.shadows.ShadowSystemClock
import java.io.Closeable
import java.io.File
import java.time.Duration

/** Waits in no time, but the clock moves on. */
class TestStop : StopSignal() {
    var slept = 0L

    override fun sleep(millis: Long) {
        slept += millis
        ShadowSystemClock.advanceBy(Duration.ofMillis(millis))
        check()
    }
}

/**
 * A handheld with a memory card and Wi-Fi, paired with [server]. The base folder is "ROMs" on the card. Only behind the
 * authority of Android's own storages downloads are moved into place, everywhere else they are copied.
 */
class TestDevice(private val authority: String = TestStorage.AUTHORITY) : ExternalResource(), Closeable {
    private val temp = TemporaryFolder()
    private val app by lazy { RuntimeEnvironment.getApplication() as SyncApp }
    val context: Context get() = app

    lateinit var server: TestServer
    lateinit var card: TestStorage
    val graph get() = app.graph

    val roms get() = File(temp.root, "ROMs")

    override fun before() {
        open()
    }

    override fun after() = close()

    fun open() = apply {
        temp.create()
        roms.mkdir()
        TestKeystore.install()
        TestServer.installAuthority()
        server = TestServer()
        card = TestStorage.mount(temp.root, authority)
        app.graph = Graph(app)
        connect(NetworkCapabilities.TRANSPORT_WIFI)
        graph.settings.baseTree = TestStorage.pick(context, "ROMs", authority)
        pair()
    }

    /** Leaves nothing for a next device in the same test. */
    override fun close() {
        graph.database.close()
        context.deleteDatabase("sync.db")
        context.getSharedPreferences("settings", Context.MODE_PRIVATE).edit().clear().commit()
        staged().forEach { it.delete() }
        server.close()
        TestServer.removeAuthority()
        temp.delete()
    }

    fun pair() = Library(graph).pair(server.address, server.code)

    fun connect(transport: Int?) {
        val manager = shadowOf(context.getSystemService(ConnectivityManager::class.java))
        val network = context.getSystemService(ConnectivityManager::class.java).activeNetwork!!
        val capabilities = ShadowNetworkCapabilities.newInstance()
        if (transport != null) shadowOf(capabilities).addTransportType(transport)
        manager.setNetworkCapabilities(network, if (transport == null) null else capabilities)
    }

    /** A new process: nothing but what is on the disk is left. */
    fun restart() {
        graph.database.close()
        app.graph = Graph(app)
    }

    fun refresh() = Library(graph).refresh()

    fun view() = Library(graph).view()

    fun game(title: String) = view().games.single { it.title == title }

    /** Chooses [titles], or everything that can be, and puts it into the queue. */
    fun choose(vararg titles: String) {
        val games = view().games.filter { if (titles.isEmpty()) it.canBeChosen else it.title in titles }
        val server = graph.settings.server!!
        graph.catalog.select(server, graph.catalog.selection(server), chosen = false)
        graph.catalog.select(server, games.map { it.setId }, chosen = true)
        graph.queue.fill(games.map { it.setId to it.title })
    }

    /** Reads the catalog, chooses and syncs. Gives what became of each game, by title. */
    fun sync(vararg titles: String, stop: StopSignal = TestStop()): Map<String, QueueEntry> {
        refresh()
        choose(*titles)
        return run(stop)
    }

    fun run(stop: StopSignal = TestStop(), onProgress: (Progress) -> Unit = {}): Map<String, QueueEntry> {
        SyncEngine(graph, stop, onProgress).run()
        return graph.queue.entries().associateBy { it.title }
    }

    val runState: RunState get() = graph.settings.runState

    /** All files below [roms] with their content, but not the downloads. */
    fun files(): Map<String, String> = roms.walkTopDown().filter { it.isFile && it.parentFile!!.name != Staging.FOLDER }
        .associate { it.relativeTo(roms).path to sha256(it.readBytes()) }

    fun put(path: String, bytes: ByteArray) = File(roms, path).also {
        it.parentFile!!.mkdirs()
        it.writeBytes(bytes)
    }

    /** The downloads, whether in the app's folder or on the card. */
    fun staged(): List<File> = graph.volumes.all().flatMap { it.staging.listFiles().orEmpty().toList() } +
        File(roms, Staging.FOLDER).listFiles().orEmpty()
}

val Map<String, QueueEntry>.statuses: Map<String, QueueStatus> get() = mapValues { it.value.status }
