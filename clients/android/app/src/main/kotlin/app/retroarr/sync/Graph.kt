package app.retroarr.sync

import android.content.Context
import app.retroarr.sync.files.Staging
import app.retroarr.sync.files.Targets
import app.retroarr.sync.files.Volumes
import app.retroarr.sync.net.Networks
import app.retroarr.sync.net.ServerAddress
import app.retroarr.sync.net.SyncApi
import app.retroarr.sync.run.SyncControl
import app.retroarr.sync.store.CatalogStore
import app.retroarr.sync.store.Database
import app.retroarr.sync.store.ErrorLog
import app.retroarr.sync.store.Journal
import app.retroarr.sync.store.LocalFiles
import app.retroarr.sync.store.PlatformFolders
import app.retroarr.sync.store.Queue
import app.retroarr.sync.store.Settings
import app.retroarr.sync.store.TokenStore
import app.retroarr.sync.sync.Library
import app.retroarr.sync.sync.ProgressHub
import app.retroarr.sync.sync.Publisher
import app.retroarr.sync.sync.Space

class Connection(val server: String, val api: SyncApi)

/** The parts of the app that live as long as the process. */
class Graph(private val context: Context) {
    val database = Database(context)
    val settings = Settings(context)
    val tokens = TokenStore(context)
    val catalog = CatalogStore(database)
    val localFiles = LocalFiles(database)
    val platformFolders = PlatformFolders(database)
    val queue = Queue(database)
    val journal = Journal(database)
    val errors = ErrorLog(database)
    val networks = Networks(context)
    val volumes = Volumes(context)
    val staging = Staging(volumes, context.contentResolver)
    val space = Space(volumes, staging)
    val progress = ProgressHub()
    val library = Library(this)
    val control = SyncControl(context, this)

    /** A fresh look at the target folders. */
    fun targets() = Targets(context.contentResolver, settings, platformFolders)

    fun publisher(targets: Targets, stop: StopSignal, onBytes: (Long) -> Unit = {}) =
        Publisher(database, journal, localFiles, targets, staging, stop, onBytes)

    /** The paired server. Without a readable token the user has to pair again. */
    fun connection(stop: StopSignal = StopSignal()): Connection {
        val server = settings.server ?: throw SyncException(Problem.NOT_PAIRED)
        val token = tokens.load(server) ?: throw SyncException(Problem.NOT_PAIRED)
        return Connection(server, SyncApi(ServerAddress.parse(server), token, stop))
    }
}
