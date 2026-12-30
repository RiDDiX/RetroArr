package app.retroarr.sync.store

import android.net.Uri

/** [tree] is null for a subfolder of the base folder. */
class PlatformFolder(val tree: Uri?, val subfolder: String)

/** The folders the user set, or accepted, for each platform. */
class PlatformFolders(private val database: Database) {

    fun all(): Map<String, PlatformFolder> =
        database.query("SELECT slug, tree, subfolder FROM platform_folder") {
            it.getString(0) to PlatformFolder(it.textOrNull(1)?.let(Uri::parse), it.getString(2))
        }.toMap()

    fun set(slug: String, folder: PlatformFolder?) = if (folder == null) {
        database.change("DELETE FROM platform_folder WHERE slug = ?", slug)
    } else {
        database.change(
            "INSERT OR REPLACE INTO platform_folder (slug, tree, subfolder) VALUES (?, ?, ?)",
            slug, folder.tree?.toString(), folder.subfolder,
        )
    }

    /** Subfolders of one base folder say nothing about another one. */
    fun forgetSubfolders() = database.change("DELETE FROM platform_folder WHERE tree IS NULL")
}
