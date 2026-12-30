package app.retroarr.sync.ui

import android.content.Context
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.BaseAdapter
import android.widget.CheckBox
import android.widget.TextView
import app.retroarr.sync.R
import app.retroarr.sync.files.Place
import app.retroarr.sync.store.QueueEntry
import app.retroarr.sync.store.QueueStatus
import app.retroarr.sync.sync.Game
import app.retroarr.sync.sync.GameState
import app.retroarr.sync.sync.Progress
import app.retroarr.sync.sync.Work
import java.text.Normalizer

/** Rows of games below the names of their platforms. */
class GameAdapter(
    private val context: Context,
    private val texts: Texts,
    private val onDetails: (Game) -> Unit,
) : BaseAdapter() {
    var games: List<Game> = emptyList()
        private set

    /** Games, and the names of platforms before them. */
    private var rows: List<Any> = emptyList()
    private var chosen: Set<String> = emptySet()

    var progress: Progress? = null
        set(value) {
            field = value
            notifyDataSetChanged()
        }

    var results: Map<String, QueueEntry> = emptyMap()
        set(value) {
            field = value
            notifyDataSetChanged()
        }

    var isRunning = false

    fun show(games: List<Game>, chosen: Set<String>) {
        this.games = games
        this.chosen = chosen
        rows = games.groupBy { it.platform }.flatMap { (platform, games) -> listOf(platform) + games }
        notifyDataSetChanged()
    }

    fun gameAt(position: Int) = rows.getOrNull(position) as? Game

    override fun getCount() = rows.size
    override fun getItem(position: Int) = rows[position]
    override fun getItemId(position: Int) = position.toLong()
    override fun getViewTypeCount() = 2
    override fun getItemViewType(position: Int) = if (rows[position] is Game) 1 else 0
    override fun areAllItemsEnabled() = false
    override fun isEnabled(position: Int) = rows[position] is Game

    override fun getView(position: Int, old: View?, parent: ViewGroup): View {
        val game = rows[position] as? Game
        val layout = if (game == null) R.layout.heading else R.layout.game_row
        val view = old ?: LayoutInflater.from(context).inflate(layout, parent, false)
        if (game == null) (view as TextView).text = rows[position] as String else fill(view, game)
        return view
    }

    private fun fill(view: View, game: Game) {
        view.findViewById<CheckBox>(R.id.chosen).also {
            it.isChecked = game.setId in chosen && game.canBeChosen
            it.visibility = if (game.canBeChosen) View.VISIBLE else View.INVISIBLE
        }
        view.findViewById<TextView>(R.id.name).text = game.title
        view.findViewById<TextView>(R.id.size).text = if (game.size > 0) texts.size(game.size) else ""
        val (text, color) = state(game)
        view.findViewById<TextView>(R.id.state).also {
            it.text = text
            it.setTextColor(context.getColor(color))
        }
        view.findViewById<View>(R.id.details).setOnClickListener { onDetails(game) }
    }

    private fun state(game: Game): Pair<String, Int> {
        // The queue is about the games of the present server.
        val progress = progress?.takeIf { game.set != null && it.setId == game.setId }
        val entry = results[game.setId].takeIf { game.set != null }
        val name = when (progress?.work) {
            Work.LOADING, Work.RECONNECTING -> R.string.row_loading
            Work.COPYING -> R.string.row_copying
            Work.COMPARING -> R.string.row_comparing
            else -> null
        }
        return when {
            progress != null && name != null -> context.getString(name, progress.percent) to R.color.accent
            entry?.status == QueueStatus.WAITING && isRunning -> context.getString(R.string.row_waiting) to R.color.text_soft
            entry?.status == QueueStatus.FAILED && game.state != GameState.PRESENT ->
                context.getString(R.string.row_failed, texts.problem(entry.problem!!, entry.detail)) to R.color.error
            isRunning && (entry?.status == QueueStatus.INSTALLED || entry?.status == QueueStatus.PRESENT) ->
                context.getString(R.string.state_present) to R.color.ok
            else -> texts.state(game) to color(game.state)
        }
    }

    companion object {
        fun color(state: GameState) = when (state) {
            GameState.PRESENT -> R.color.ok
            GameState.OUTDATED, GameState.CHANGED, GameState.CONFLICT, GameState.NO_FOLDER -> R.color.warn
            else -> R.color.text_soft
        }

        fun color(place: Place) = if (place.path == null || place.second?.problem != null) R.color.warn else R.color.text_soft
    }
}

private val ACCENTS = Regex("\\p{Mn}+")

/** So that "pokemon" finds "Pokémon". */
internal fun searchKey(text: String) =
    ACCENTS.replace(Normalizer.normalize(text.trim(), Normalizer.Form.NFD), "").lowercase()
