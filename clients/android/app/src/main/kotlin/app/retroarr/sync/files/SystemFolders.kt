package app.retroarr.sync.files

import app.retroarr.sync.net.Platform

/**
 * Names of the platform folders in ES-DE, by RetroArr's slug of the platform. From ES-DE's list for Android,
 * resources/systems/android/es_systems.xml. Platforms ES-DE doesn't have are not in here.
 */
object SystemFolders {
    private val SAME = """
        3do adam amiga amiga1200 amstradcpc apple2 apple2gs arcade arcadia archimedes arduboy atari2600 atari5200
        atari7800 atari800 atarist atomiswave bbcmicro c64 channelf coco colecovision cps1 cps2 cps3 crvision daphne dos
        dragon32 dreamcast electron epic fbneo fds fm7 fmtowns gamate gameandwatch gamecom gamegear gb gba gbc gmaster
        gx4000 intellivision lcdgames lowresnx mastersystem megadrive megaduck model2 model3 msx msx2 msxturbor
        multivision n64 n64dd naomi naomi2 nds neogeo neogeocd nes ngage ngp ngpc openbor pc88 pc98 pcengine pcenginecd
        pcfx pokemini ports ps2 ps3 ps4 psp pv1000 samcoupe satellaview saturn scummvm scv segacd sfc sgb snes
        spectravideo steam sufami supergrafx supervision supracan switch ti99 triforce uzebox vectrex vic20 vircon32
        virtualboy vsmile wii wiiu wonderswan wonderswancolor x1 x68000 xbox xbox360 xboxone zx81 zxspectrum
    """.trim().split(Regex("\\s+")).associateWith { it }

    private val DIFFERENT = mapOf(
        "32x" to "sega32x",
        "3ds" to "n3ds",
        "amigacdtv" to "cdtv",
        "astrocade" to "astrocde",
        "cd32" to "amigacd32",
        "cdi" to "cdimono1",
        "cplus4" to "plus4",
        "dosbox" to "dos",
        "gamecube" to "gc",
        "jaguar" to "atarijaguar",
        "jaguarcd" to "atarijaguarcd",
        "lynx" to "atarilynx",
        "macos" to "macintosh",
        "o2em" to "odyssey2",
        "oricatmos" to "oric",
        "pc" to "windows",
        "ps1" to "psx",
        "segastv" to "stv",
        "sg1000" to "sg-1000",
        "thomson" to "moto",
        "vita" to "psvita",
        "xegs" to "atarixe",
    )

    /** Names the folder of [platform] can have, the best one first. */
    fun names(platform: Platform): List<String> =
        (listOfNotNull(DIFFERENT[platform.slug] ?: SAME[platform.slug], platform.folder?.substringAfterLast('/')) +
            platform.folderNames + platform.slug).filter(::isSafeName).distinctBy(::nameKey)
}
