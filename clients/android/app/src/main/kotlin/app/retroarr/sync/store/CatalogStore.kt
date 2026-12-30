package app.retroarr.sync.store

import app.retroarr.sync.net.GameSet
import app.retroarr.sync.net.texts
import org.json.JSONArray
import org.json.JSONObject

class Catalog(val readAt: Long, val collections: List<String>, val sets: List<GameSet>)

/** What the server offered last, and what the user chose from it. */
class CatalogStore(private val database: Database) {

    /** Null when nothing was read from [server] yet. */
    fun load(server: String): Catalog? = database.query(
        "SELECT read_at, collections FROM catalog_state WHERE server = ?", server,
    ) { Catalog(it.getLong(0), JSONArray(it.getString(1)).texts(), sets()) }.firstOrNull()

    private fun sets(): List<GameSet> = database.query("SELECT item FROM catalog ORDER BY position") {
        GameSet.parse(JSONObject(it.getString(0)))
    }

    /** SHA-256 of every file the server offers. */
    fun hashes(): Set<String> = sets().flatMapTo(HashSet()) { set -> set.files.mapNotNull { it.sha256 } }

    fun find(setId: String): GameSet? = database.query("SELECT item FROM catalog WHERE set_id = ?", setId) {
        GameSet.parse(JSONObject(it.getString(0)))
    }.firstOrNull()

    /** Replaces everything at once, so a refresh that breaks off changes nothing. */
    fun replace(server: String, collections: List<String>, sets: List<GameSet>, now: Long) = database.transaction {
        database.change("DELETE FROM catalog_state")
        database.change("DELETE FROM catalog")
        database.change(
            "INSERT INTO catalog_state (id, server, read_at, collections) VALUES (1, ?, ?, ?)",
            server, now, JSONArray(collections).toString(),
        )
        sets.forEachIndexed { position, set -> insert(position, set) }
    }

    /** Takes over the new state of [asked]. The ones that are not in [answer] are no longer assigned. */
    fun update(asked: Collection<String>, answer: List<GameSet>) = database.transaction {
        val positions = database.query("SELECT set_id, position FROM catalog") { it.getString(0) to it.getInt(1) }.toMap()
        for (setId in asked) database.change("DELETE FROM catalog WHERE set_id = ?", setId)
        for (set in answer) insert(positions[set.setId] ?: positions.size, set)
    }

    fun removeBios() = database.transaction {
        for (set in sets()) if (set.isBios) database.change("DELETE FROM catalog WHERE set_id = ?", set.setId)
    }

    private fun insert(position: Int, set: GameSet) = database.change(
        "INSERT OR REPLACE INTO catalog (set_id, position, item) VALUES (?, ?, ?)",
        set.setId, position, set.json,
    )

    fun selection(server: String): Set<String> =
        database.query("SELECT set_id FROM selection WHERE server = ?", server) { it.getString(0) }.toSet()

    fun select(server: String, setIds: Collection<String>, chosen: Boolean) = database.transaction {
        val sql = if (chosen) {
            "INSERT OR IGNORE INTO selection (server, set_id) VALUES (?, ?)"
        } else {
            "DELETE FROM selection WHERE server = ? AND set_id = ?"
        }
        for (id in setIds) database.change(sql, server, id)
    }
}
