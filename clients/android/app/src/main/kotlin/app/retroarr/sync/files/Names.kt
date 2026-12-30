package app.retroarr.sync.files

import java.text.Normalizer

/**
 * Two names with the same key are the same file on a memory card: FAT and exFAT ignore case, and a name can come with
 * composed or decomposed accents.
 */
internal fun nameKey(name: String): String = buildString {
    // Per character like the file systems do it. String.lowercase() would also turn one character into two.
    for (char in composed(name)) append(char.uppercaseChar().lowercaseChar())
}

internal fun composed(name: String): String = Normalizer.normalize(name, Normalizer.Form.NFC)

/**
 * The server checks its paths too, but this is what writes to the card. Saves and states are none of the server's
 * business, whatever it calls them.
 */
internal fun isSafePath(path: String): Boolean =
    path.length <= 1024 && path.split('/').all(::isSafeName) && !isSave(path)

internal fun isSafeName(name: String): Boolean =
    name.isNotBlank() && name != "." && name != ".." && name.length <= 255 && name.trimEnd(' ', '.') == name &&
        name.none { it < ' ' || it == '\u007F' || it in "\\/:*?\"<>|" }

private fun isSave(path: String) = SAVE.containsMatchIn(path)

private val SAVE = Regex("""\.(srm|sav|dsv|eep|sra|fla|mpk|mcr|mcd|rtc|state\d*|state\.auto)$""", RegexOption.IGNORE_CASE)
