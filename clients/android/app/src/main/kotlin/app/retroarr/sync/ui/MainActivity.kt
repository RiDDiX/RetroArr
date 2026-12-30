package app.retroarr.sync.ui

import android.app.AlertDialog
import android.content.Intent
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.text.Editable
import android.text.TextWatcher
import android.view.KeyEvent
import android.view.View
import android.widget.AdapterView
import android.widget.Button
import android.widget.EditText
import android.widget.ListView
import android.widget.ProgressBar
import android.widget.ScrollView
import android.widget.TextView
import app.retroarr.sync.Problem
import app.retroarr.sync.R
import app.retroarr.sync.net.SetState
import app.retroarr.sync.net.SyncApi
import app.retroarr.sync.store.QueueStatus
import app.retroarr.sync.store.RunState
import app.retroarr.sync.sync.Game
import app.retroarr.sync.sync.LibraryView
import app.retroarr.sync.sync.Progress
import app.retroarr.sync.sync.ProgressHub

/** The assigned games, what is on the device, and the button that starts the sync. */
class MainActivity : Screen() {
    private val primary by lazy { findViewById<Button>(R.id.primary) }
    private val secondary by lazy { findViewById<Button>(R.id.secondary) }
    private val select by lazy { findViewById<Button>(R.id.select) }
    private val platformButton by lazy { findViewById<Button>(R.id.platform) }
    private val search by lazy { findViewById<EditText>(R.id.search) }
    private val list by lazy { findViewById<ListView>(R.id.list) }
    private val adapter by lazy { GameAdapter(this, texts, ::openDetails) }

    private var view: LibraryView? = null
    private val chosen = HashSet<String>()

    /** Shows only the games of this platform. */
    private var platform: String? = null

    private var isRefreshing = false
    private var refreshDetail: String? = null
    private var isLoading = false
    private var loadAgain = false
    private var shownState = RunState.NONE
    private var shownSetId: String? = null
    private var isReadingQueue = false
    private var neededPairing = false

    private val handler = Handler(Looper.getMainLooper())
    private val poll = Runnable { pollChecksums() }
    private var polls = 0
    private var isPolling = false
    private val listener = ProgressHub.Listener(::onProgress)

    override fun onCreate(state: Bundle?) {
        super.onCreate(state)
        setContentView(R.layout.main)
        platform = state?.getString(PLATFORM)
        list.adapter = adapter
        list.setOnItemClickListener { _, _, position, _ -> adapter.gameAt(position)?.let(::toggle) }
        list.setOnItemLongClickListener { _, _, position, _ -> adapter.gameAt(position)?.let(::openDetails) != null }
        list.setOnKeyListener { _, _, event -> onListKey(event) }
        list.onItemSelectedListener = object : AdapterView.OnItemSelectedListener {
            override fun onNothingSelected(parent: AdapterView<*>?) = Unit
            override fun onItemSelected(parent: AdapterView<*>?, row: View?, position: Int, id: Long) = reveal(position)
        }
        search.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(text: CharSequence?, start: Int, count: Int, after: Int) = Unit
            override fun onTextChanged(text: CharSequence?, start: Int, before: Int, count: Int) = Unit
            override fun afterTextChanged(text: Editable?) = showGames()
        })
        platformButton.setOnClickListener { choosePlatform() }
        select.setOnClickListener { chooseShown() }
        findViewById<View>(R.id.refresh).setOnClickListener { refresh() }
        findViewById<View>(R.id.folders).setOnClickListener { open(FoldersActivity::class.java) }
        findViewById<View>(R.id.settings).setOnClickListener { open(SettingsActivity::class.java) }
        graph.library.last?.let(::show)
    }

    override fun onSaveInstanceState(state: Bundle) {
        super.onSaveInstanceState(state)
        state.putString(PLATFORM, platform)
    }

    override fun onStart() {
        super.onStart()
        graph.control.replan()
        shownState = graph.control.state
        neededPairing = needsPairing
        graph.progress.add(listener)
        if (shownState != RunState.RUNNING) graph.control.settle(::load)
        load()
        refreshIfStale()
        polls = 0
        handler.postDelayed(poll, POLL_FAST)
    }

    override fun onStop() {
        handler.removeCallbacks(poll)
        graph.progress.remove(listener)
        super.onStop()
    }

    private fun refreshIfStale() {
        val canRead = graph.settings.server != null && graph.networks.problem(graph.settings.anyNetwork) == null
        if (canRead && isOutdated) refresh(always = false)
    }

    private val isOutdated get() = graph.library.isStale || graph.settings.catalogProblem != null

    /** Reads the catalog again. Unless [always], a read that an earlier screen has begun is enough. */
    private fun refresh(always: Boolean = true) {
        if (isRefreshing || graph.settings.server == null) return
        isRefreshing = true
        showPanel()
        fun finished(detail: String?) {
            isRefreshing = false
            refreshDetail = detail
            showPanel()
        }
        remote({ if (always || isOutdated) graph.library.refresh() }, failed = {
            finished(it.detail)
            showStatus()
        }) {
            finished(null)
            load()
        }
    }

    /** Compares the catalog with the folders. */
    private fun load() {
        loadAgain = isLoading
        if (isLoading) return
        isLoading = true
        local({ graph.library.view() }, failed = {
            isLoading = false
            complain(it)
        }) {
            isLoading = false
            if (loadAgain) load() else show(it)
        }
    }

    private fun show(view: LibraryView) {
        this.view = view
        chosen.clear()
        chosen += view.chosen
        adapter.results = view.games.mapNotNull { it.result }.associateBy { it.setId }
        if (view.games.none { it.platform == platform }) platform = null
        showGames()
        showPanel()
    }

    private fun showGames() {
        val games = view?.games.orEmpty()
        val query = searchKey(search.text.toString())
        val shown = games.filter { (platform == null || it.platform == platform) && (query.isEmpty() || query in searchKey(it.title)) }
        adapter.show(shown, chosen)
        platformButton.text = platform ?: getString(R.string.all_platforms)
        select.isEnabled = shown.any { it.canBeChosen }
        select.setText(if (isAllChosen(shown)) R.string.select_none else R.string.select_all)
        findViewById<View>(R.id.filter).visibility = if (games.isEmpty()) View.GONE else View.VISIBLE
        val empty = findViewById<TextView>(R.id.empty)
        empty.visibility = if (shown.isEmpty()) View.VISIBLE else View.GONE
        empty.setText(
            when {
                graph.settings.server == null -> R.string.empty_not_paired
                view?.readAt == null -> R.string.empty_no_catalog
                games.isEmpty() -> R.string.empty_no_games
                else -> R.string.empty_no_match
            },
        )
    }

    private fun isAllChosen(shown: List<Game>) = shown.filter { it.canBeChosen }.let { games ->
        games.isNotEmpty() && games.all { it.setId in chosen }
    }

    private fun onProgress(progress: Progress?) {
        val state = graph.control.state
        adapter.progress = progress
        adapter.isRunning = state == RunState.RUNNING || state == RunState.SCHEDULED
        if (state != shownState && !adapter.isRunning) {
            load()
        } else if (progress?.setId != shownSetId && !isReadingQueue) {
            isReadingQueue = true
            shownSetId = progress?.setId
            local({ graph.queue.entries() }, failed = { isReadingQueue = false }) { entries ->
                isReadingQueue = false
                adapter.results = entries.associateBy { it.setId }
                showPanel()
            }
        }
        if (state != shownState) showStatus()
        shownState = state
        showPanel()
        // The pairing can end after its screen was left.
        if (neededPairing && !needsPairing) {
            load()
            refreshIfStale()
        }
        neededPairing = needsPairing
    }

    /** The news is at the top of the panel, which can be scrolled down to the buttons. */
    private fun showStatus() = findViewById<ScrollView?>(R.id.scroll)?.smoothScrollTo(0, 0)

    private val needsPairing
        get() = graph.settings.server == null ||
            graph.settings.catalogProblem.let { it == Problem.ACCESS_WITHDRAWN || it == Problem.NOT_PAIRED }

    private fun showPanel() {
        val settings = graph.settings
        val state = graph.control.state
        val progress = graph.progress.progress
        val results = adapter.results.values
        val hasRest = results.any { it.status == QueueStatus.WAITING }
        val problem = settings.catalogProblem

        findViewById<TextView>(R.id.title).text = settings.deviceName ?: getString(R.string.app_name)
        findViewById<TextView>(R.id.catalog).text = listOfNotNull(
            if (needsPairing) getString(R.string.not_paired) else null,
            if (isRefreshing) getString(R.string.catalog_reading) else problem?.let { texts.problem(it, refreshDetail) },
            view?.readAt?.let { getString(R.string.catalog_from, texts.date(it)) },
        ).joinToString("\n")
        showSummary()

        val runText = when {
            graph.control.isStopping -> getString(R.string.run_stopping)
            state == RunState.RUNNING -> texts.work(progress) + progress?.let { "\n" + texts.overall(it) }.orEmpty()
            state == RunState.NONE || needsPairing && !hasRest -> ""
            state == RunState.SCHEDULED -> texts.run(state, null, null)
            else -> texts.run(state, settings.runProblem.takeIf { it != problem }, settings.runDetail) + "\n" + texts.counts(results.toList())
        }
        showIfAny(findViewById(R.id.run), runText)
        findViewById<ProgressBar>(R.id.progress).also {
            it.visibility = if (state == RunState.RUNNING) View.VISIBLE else View.GONE
            it.progress = progress?.allPercent ?: 0
            it.isIndeterminate = progress == null || progress.allBytes == 0L
        }

        val canResume = hasRest && (state == RunState.PAUSED || state == RunState.INTERRUPTED)
        when {
            adapter.isRunning -> {
                button(primary, R.string.pause, !graph.control.isStopping) { graph.control.pause() }
                button(secondary, R.string.cancel, !graph.control.isStopping) { graph.control.cancel() }
            }
            needsPairing -> {
                button(primary, R.string.pair) { open(PairActivity::class.java) }
                button(secondary, null)
            }
            canResume -> {
                button(primary, R.string.resume) { graph.control.start() }
                button(secondary, R.string.cancel) { graph.control.cancel() }
            }
            else -> {
                button(primary, R.string.sync_now, choices().isNotEmpty()) { open(ReviewActivity::class.java) }
                button(secondary, R.string.last_result.takeIf { results.isNotEmpty() }) { open(ReportActivity::class.java) }
            }
        }
        findViewById<View>(R.id.refresh).isEnabled = settings.server != null && !isRefreshing
    }

    private fun showSummary() {
        val games = choices()
        val text = if (view == null || graph.settings.server == null) "" else listOfNotNull(
            getString(R.string.summary_chosen, texts.games(games.size), texts.size(games.sumOf { it.size })),
            getString(R.string.summary_to_load, texts.size(games.sumOf { it.toLoad })).takeIf { games.isNotEmpty() },
            view?.free?.let { getString(R.string.summary_free, texts.size(it)) },
        ).joinToString("\n")
        showIfAny(findViewById(R.id.summary), text)
    }

    private fun showIfAny(view: TextView, text: String) {
        view.text = text
        view.visibility = if (text.isEmpty()) View.GONE else View.VISIBLE
    }

    private fun button(button: Button, text: Int?, enabled: Boolean = true, onClick: () -> Unit = {}) {
        button.visibility = if (text == null) View.GONE else View.VISIBLE
        if (text != null) button.setText(text)
        button.isEnabled = enabled
        button.setOnClickListener { onClick() }
    }

    private fun choices() = view?.games.orEmpty().filter { it.setId in chosen && it.canBeChosen }

    private fun toggle(game: Game) {
        if (game.canBeChosen) choose(listOf(game), game.setId !in chosen) else openDetails(game)
    }

    private fun chooseShown() {
        val shown = adapter.games
        choose(shown.filter { it.canBeChosen }, !isAllChosen(shown))
    }

    private fun choose(games: List<Game>, isChosen: Boolean) {
        val server = graph.settings.server ?: return
        val ids = games.map { it.setId }
        if (isChosen) chosen += ids else chosen -= ids.toSet()
        local({ graph.catalog.select(server, ids, isChosen) })
        // What is being loaded has the old choice.
        loadAgain = isLoading
        showGames()
        showPanel()
    }

    private fun choosePlatform() {
        val names = view?.games.orEmpty().map { it.platform }.distinct()
        val items = listOf(getString(R.string.all_platforms)) + names
        AlertDialog.Builder(this)
            .setSingleChoiceItems(items.toTypedArray(), names.indexOf(platform) + 1) { dialog, index ->
                platform = names.getOrNull(index - 1)
                showGames()
                dialog.dismiss()
            }
            .show()
    }

    /** What a gamepad can do besides moving and choosing. */
    private fun onListKey(event: KeyEvent): Boolean {
        val game = adapter.gameAt(list.selectedItemPosition)
        when (event.keyCode) {
            KeyEvent.KEYCODE_DPAD_RIGHT, KeyEvent.KEYCODE_BUTTON_X, KeyEvent.KEYCODE_BUTTON_Y ->
                if (event.action == KeyEvent.ACTION_DOWN && event.repeatCount == 0 && game != null) openDetails(game)
            KeyEvent.KEYCODE_BUTTON_L1 -> if (event.action == KeyEvent.ACTION_DOWN) turnPage(-1)
            KeyEvent.KEYCODE_BUTTON_R1 -> if (event.action == KeyEvent.ACTION_DOWN) turnPage(1)
            else -> return false
        }
        return true
    }

    /** The list itself leaves a row at the edge cut off, and the name of the platform above it out of sight. */
    private fun reveal(position: Int) {
        val first = if (position > 0 && adapter.gameAt(position - 1) == null) position - 1 else position
        val top = list.getChildAt(first - list.firstVisiblePosition)?.top
        list.smoothScrollToPosition(if (top == null || top < list.paddingTop) first else position)
    }

    private fun turnPage(direction: Int) {
        val position = list.selectedItemPosition.coerceAtLeast(0) + direction * (list.childCount - 1).coerceAtLeast(1)
        list.setSelection(position.coerceIn(0, maxOf(0, adapter.count - 1)))
    }

    private fun openDetails(game: Game) =
        startActivity(GameActivity.intent(this, game))

    private fun open(screen: Class<out Screen>) = startActivity(Intent(this, screen))

    /** The server works on checksums as long as somebody asks. A run asks by itself. */
    private fun pollChecksums() {
        val hashing = view?.games.orEmpty().mapNotNull { it.set }.filter { it.state == SetState.HASHING }
        val waitedFor = hashing.filter { it.setId in chosen }
        handler.postDelayed(poll, if (waitedFor.isNotEmpty() && polls++ < FAST_POLLS) POLL_FAST else POLL_SLOW)
        if (hashing.isEmpty() || isPolling || adapter.isRunning || isRefreshing || graph.settings.catalogProblem != null) return
        if (graph.networks.problem(graph.settings.anyNetwork) != null) return
        val asked = waitedFor.ifEmpty { hashing }.take(SyncApi.PAGE_SIZE)
        isPolling = true
        remote({ graph.library.refreshHashing(asked) }, failed = { isPolling = false }) { hasChanged ->
            isPolling = false
            if (hasChanged) load()
        }
    }

    private companion object {
        const val PLATFORM = "platform"
        const val POLL_FAST = 5_000L
        const val POLL_SLOW = 20_000L
        const val FAST_POLLS = 24
    }
}
