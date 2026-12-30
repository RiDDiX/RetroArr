package app.retroarr.sync.store

import android.content.Context
import android.database.Cursor
import android.database.sqlite.SQLiteDatabase
import android.database.sqlite.SQLiteOpenHelper
import android.os.Build

class Database(context: Context) : SQLiteOpenHelper(context, "sync.db", null, 1) {

    init {
        // The journal has to survive a flat battery, not only a killed process.
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
            setOpenParams(
                SQLiteDatabase.OpenParams.Builder().setJournalMode("TRUNCATE").setSynchronousMode("FULL").build(),
            )
        }
    }

    override fun onConfigure(db: SQLiteDatabase) = db.setForeignKeyConstraintsEnabled(true)

    override fun onCreate(db: SQLiteDatabase) = SCHEMA.forEach(db::execSQL)

    override fun onUpgrade(db: SQLiteDatabase, oldVersion: Int, newVersion: Int) = Unit

    fun <T> transaction(action: () -> T): T {
        val db = writableDatabase
        db.beginTransaction()
        try {
            val result = action()
            db.setTransactionSuccessful()
            return result
        } finally {
            db.endTransaction()
        }
    }

    fun change(sql: String, vararg values: Any?) = writableDatabase.execSQL(sql, values)

    fun <T> query(sql: String, vararg values: Any, row: (Cursor) -> T): List<T> =
        readableDatabase.rawQuery(sql, values.map(Any::toString).toTypedArray()).use { cursor ->
            List(cursor.count) {
                cursor.moveToNext()
                row(cursor)
            }
        }

    private companion object {
        val SCHEMA = listOf(
            // What the server offered last, for one server at a time.
            """CREATE TABLE catalog_state (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                server TEXT NOT NULL,
                read_at INTEGER NOT NULL,
                collections TEXT NOT NULL
            )""",
            "CREATE TABLE catalog (set_id TEXT PRIMARY KEY, position INTEGER NOT NULL, item TEXT NOT NULL)",
            "CREATE TABLE selection (server TEXT NOT NULL, set_id TEXT NOT NULL, PRIMARY KEY (server, set_id))",
            // tree is empty for a subfolder of the base folder.
            "CREATE TABLE platform_folder (slug TEXT PRIMARY KEY, tree TEXT, subfolder TEXT NOT NULL)",
            // Files the app wrote or compared, whatever server they belong to. sha256 is the content when it was read
            // last, written the content the app put there and null for a file of someone else.
            """CREATE TABLE local_file (
                id INTEGER PRIMARY KEY,
                document TEXT NOT NULL UNIQUE,
                uri TEXT NOT NULL,
                path TEXT NOT NULL,
                size INTEGER NOT NULL,
                modified INTEGER NOT NULL,
                sha256 TEXT NOT NULL,
                written TEXT
            )""",
            """CREATE TABLE installed_set (
                id INTEGER PRIMARY KEY,
                server TEXT NOT NULL,
                set_id TEXT NOT NULL,
                title TEXT NOT NULL,
                platform TEXT NOT NULL,
                version TEXT NOT NULL,
                UNIQUE (server, set_id)
            )""",
            // current = 0: left over from an older version of the game.
            """CREATE TABLE installed_file (
                installed INTEGER NOT NULL REFERENCES installed_set (id) ON DELETE CASCADE,
                file INTEGER NOT NULL REFERENCES local_file (id) ON DELETE CASCADE,
                current INTEGER NOT NULL,
                PRIMARY KEY (installed, file)
            )""",
            "CREATE INDEX installed_file_file ON installed_file (file)",
            // Also holds the result of the last run until the next one starts.
            """CREATE TABLE queue (
                set_id TEXT PRIMARY KEY,
                position INTEGER NOT NULL,
                title TEXT NOT NULL,
                status TEXT NOT NULL,
                problem TEXT,
                detail TEXT
            )""",
            "CREATE TABLE confirmation (set_id TEXT PRIMARY KEY, token TEXT NOT NULL)",
            // The journal: games whose files are on the way into their folder.
            """CREATE TABLE publication (
                id INTEGER PRIMARY KEY,
                server TEXT NOT NULL,
                item TEXT NOT NULL,
                tree TEXT NOT NULL,
                subfolder TEXT NOT NULL,
                phase TEXT NOT NULL
            )""",
            """CREATE TABLE publication_file (
                id INTEGER PRIMARY KEY,
                publication INTEGER NOT NULL REFERENCES publication (id) ON DELETE CASCADE,
                path TEXT NOT NULL,
                size INTEGER NOT NULL,
                sha256 TEXT NOT NULL,
                temp_name TEXT NOT NULL,
                old_name TEXT,
                aside_name TEXT,
                direct INTEGER NOT NULL DEFAULT 0,
                step TEXT NOT NULL
            )""",
            "CREATE TABLE error_log (at INTEGER NOT NULL, problem TEXT NOT NULL, detail TEXT)",
        )
    }
}

internal fun Cursor.textOrNull(column: Int): String? = if (isNull(column)) null else getString(column)
