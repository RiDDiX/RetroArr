using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using RetroArr.Core.Configuration;
using RetroArr.Core.MetadataSource;
using RetroArr.Core.Debug;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace RetroArr.Core.Games
{
    [SuppressMessage("Microsoft.Performance", "CA1822:MarkMembersAsStatic")]
    [SuppressMessage("Microsoft.Globalization", "CA1303:Do not pass literals as localized parameters")]
    [SuppressMessage("Microsoft.Globalization", "CA1304:SpecifyCultureInfo")]
    [SuppressMessage("Microsoft.Globalization", "CA1307:SpecifyStringComparison")]
    [SuppressMessage("Microsoft.Globalization", "CA1311:SpecifyCultureForToLowerAndToUpper")]
    [SuppressMessage("Microsoft.Design", "CA1001:TypesThatOwnDisposableFieldsShouldBeDisposable")]
    [SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes")]
    [SuppressMessage("Microsoft.Performance", "CA1860:AvoidUsingAnyWhenUseCount")]
    [SuppressMessage("Microsoft.Reliability", "CA2007:DoNotDirectlyAwaitATask")]
    [SuppressMessage("Microsoft.Design", "CA1003:UseGenericEventHandlerInstances")]
    public class MediaScannerService
    {
        private readonly ConfigurationService _configService;
        private readonly IGameMetadataServiceFactory _metadataServiceFactory;
        private readonly IGameRepository _gameRepository;
        private readonly DebugLogService? _debugLog;
        private readonly TitleCleanerService _titleCleaner;
        
        // Sentinel used when platform resolution from key/slug/path fails.
        // Routes to the seeded Unknown platform so folder remains absolute; rows land
        // in the review queue instead of being misclassified as PC.
        private const int UnresolvedPlatformIdFallback = PlatformDefinitions.UnknownPlatformId;

        // Scan State Tracking (thread-safe via volatile + lock)
        private readonly object _stateLock = new();
        private volatile bool _isScanning;
        private volatile string? _lastGameFound;
        private volatile int _gamesAddedCount;
        private volatile string? _currentScanDirectory;
        private volatile string? _currentScanFile;
        private volatile int _filesScannedCount;
        private System.Threading.CancellationTokenSource? _scanCts;

        public bool IsScanning => _isScanning;

        // Why no scan may start although none runs, e.g. while the library is copied to another database
        private volatile string? _scanHold;
        public string? ScanHold => _scanHold;

        // False while a scan or another hold is there
        public bool TryHoldScans(string reason)
        {
            lock (_stateLock)
            {
                if (_isScanning || _scanHold != null) return false;
                _scanHold = reason;
                return true;
            }
        }

        // For the one who holds: another reason, or null to let scans start again
        public void SetScanHold(string? reason) => _scanHold = reason;

        public string? LastGameFound => _lastGameFound;
        public int GamesAddedCount => _gamesAddedCount;
        public string? CurrentScanDirectory => _currentScanDirectory;
        public string? CurrentScanFile => _currentScanFile;
        public int FilesScannedCount => _filesScannedCount;

        public event Action? OnScanStarted;

        private static readonly HashSet<string> _noiseWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "setup", "install", "installer", "gog", "repack", "fitgirl", "dodi", "cracked", 
            "unpacked", "steamrip", "portable", "multi10", "multi5", "multi2", "v1", "v2",
            "xatab", "codex", "skidrow", "reloaded", "razor1911", "plaza", "cpy", "dlpsgame",
            "nsw2u", "egold", "quacked", "venom", "inc", "rpgonly", "gamesfull", "bitsearch",
            "www", "app", "com", "net", "org", "iso", "bin", "decepticon", "empress", 
            "tenoke", "rune", "goldberg", "ali213", "p2p", "fairlight",
            "xyz", "dot", "v0", "v196608", "v65536", "v131072", "dlc", "update", "upd", "collection", "anniversary", "edition",
            "us", "eu", "es", "uk", "asia", "cn", "ru", "gb", "mb", "kb", "romslab", "nsw2u", "madloader", "rpgonly", "usa", "eur", "jp", "region",
            "eng", "english", "spa", "spanish", "fra", "french", "ger", "german", "ita", "italian", "kor", "korean", "chi", "chinese", "tw", "hk",
            "repack", "fitgirl", "dodi", "xatab", "codex", "skidrow", "reloaded", "plaza", "cpy", "dlpsgame", "egold", "quacked", "venom", "inc",
            "rpgarchive", "gamesmega", "gamesfull", "bitsearch", "nxdump", "nx", "switch", "game",
            "opoisso893", "cyb1k", "dlpsgame", "pppwn", "pppwngo", "goldhen", "ps4", "ps5", "playstation", "sony",
            "definitive", "edition", "collection", "remastered", "remake",
            "nsp", "xci", "nsz", "xcz", "nup", "vpk", "pkg", "iso", "bin", "nla", "zip", "rar", "7z"
        };
        public event Action<int>? OnScanFinished;
        public event Action? OnBatchFinished;

        // 1. Valid Extensions (Whitelist)
        private static readonly Dictionary<string, PlatformRule> _platformRules = new(StringComparer.OrdinalIgnoreCase)
        {
            // ========== 3DO ==========
            ["3do"] = new() { Extensions = new[] { ".iso", ".chd", ".cue", ".zip", ".7z", ".m3u" } },
            // ========== Sony PlayStation ==========
            ["nintendo_switch"] = new() { Extensions = new[] { ".nsp", ".xci", ".nsz", ".xcz", ".nso", ".nro", ".nca", ".kip", ".zip", ".7z" } },
            ["switch"] = new() { Extensions = new[] { ".nsp", ".xci", ".nsz", ".xcz", ".nso", ".nro", ".nca", ".kip", ".zip", ".7z" } },
            ["switch2"] = new() { Extensions = new[] { ".nsp", ".xci", ".nsz", ".xcz", ".nup", ".nso", ".nro", ".nca", ".kip", ".zip", ".7z" } },
            ["ps4"] = new() { Extensions = new[] { ".ps4", ".pkg", ".m3u", ".lnk", ".zip", ".7z" }, IsFolderMode = true },
            ["ps5"] = new() { Extensions = new[] { ".pkg", ".zip", ".7z" } },
            ["ps3"] = new() { Extensions = new[] { ".iso", ".pkg", ".bin", ".psn", ".squashfs", ".m3u", ".ps3", ".ps3dir", ".lnk", ".7z", ".zip", ".rar" }, IsFolderMode = true },
            ["ps2"] = new() { Extensions = new[] { ".iso", ".bin", ".cue", ".chd", ".cso", ".gz", ".mdf", ".nrg", ".img", ".dump", ".zip", ".7z" } },
            ["psx"] = new() { Extensions = new[] { ".bin", ".cue", ".chd", ".pbp", ".iso", ".img", ".mdf", ".toc", ".cbn", ".m3u", ".ccd", ".zip", ".7z", ".cso" } },
            ["psp"] = new() { Extensions = new[] { ".iso", ".cso", ".pbp", ".chd", ".elf", ".prx", ".zip", ".7z", ".squashfs" } },
            ["vita"] = new() { Extensions = new[] { ".vpk", ".mai", ".psvita", ".m3u", ".zip", ".7z" }, IsFolderMode = true },
            ["psvita"] = new() { Extensions = new[] { ".vpk", ".mai", ".psvita", ".m3u", ".zip", ".7z" }, IsFolderMode = true },
            ["pc"] = new() { Extensions = new[] { ".iso", ".exe", ".zip", ".rar", ".7z", ".setup", ".msi" }, IsFolderMode = true },
            ["pc_windows"] = new() { Extensions = new[] { ".iso", ".exe", ".zip", ".rar", ".7z", ".setup", ".msi" }, IsFolderMode = true },
            ["windows"] = new() { Extensions = new[] { ".iso", ".exe", ".zip", ".rar", ".7z", ".setup", ".msi" }, IsFolderMode = true },
            ["macos"] = new() { Extensions = new[] { ".dmg", ".pkg", ".app", ".zip", ".rar", ".7z" }, IsFolderMode = true },
            ["macintosh"] = new() { Extensions = new[] { ".dmg", ".pkg", ".app", ".zip", ".rar", ".7z" }, IsFolderMode = true },
            // ========== Microsoft Xbox ==========
            ["xbox"] = new() { Extensions = new[] { ".iso", ".xiso", ".zip", ".7z", ".squashfs" } },
            ["xbox360"] = new() { Extensions = new[] { ".iso", ".xex", ".god", ".zip", ".7z", ".rar", ".xbox360" }, IsFolderMode = true },
            ["xboxone"] = new() { Extensions = new[] { ".xvd", ".zip", ".7z" } },
            ["xboxseriesx"] = new() { Extensions = new[] { ".xvd", ".zip", ".7z" } },
            // ========== Nintendo ==========
            ["nes"] = new() { Extensions = new[] { ".nes", ".unf", ".unif", ".zip", ".7z" } },
            ["snes"] = new() { Extensions = new[] { ".sfc", ".smc", ".fig", ".gd3", ".gd7", ".dx2", ".bsx", ".swc", ".zip", ".7z" } },
            ["n64"] = new() { Extensions = new[] { ".z64", ".n64", ".v64", ".ndd", ".zip", ".7z" } },
            ["gamecube"] = new() { Extensions = new[] { ".iso", ".gcm", ".rvz", ".gcz", ".ciso", ".wbfs", ".elf", ".dol", ".m3u", ".nkit.iso", ".zip", ".7z" } },
            ["wii"] = new() { Extensions = new[] { ".iso", ".wbfs", ".rvz", ".gcz", ".ciso", ".wad", ".gcm", ".elf", ".dol", ".m3u", ".json", ".nkit.iso", ".zip", ".7z" } },
            ["wiiu"] = new() { Extensions = new[] { ".wud", ".wux", ".rpx", ".wua", ".wup", ".squashfs", ".iso", ".zip", ".7z" }, IsFolderMode = true },
            ["gb"] = new() { Extensions = new[] { ".gb", ".zip", ".7z" } },
            ["gbc"] = new() { Extensions = new[] { ".gbc", ".gb", ".zip", ".7z" } },
            ["gba"] = new() { Extensions = new[] { ".gba", ".zip", ".7z" } },
            ["nds"] = new() { Extensions = new[] { ".nds", ".bin", ".zip", ".7z" } },
            ["3ds"] = new() { Extensions = new[] { ".3ds", ".cia", ".cxi", ".cci", ".axf", ".elf", ".zip", ".7z", ".3dsx", ".z3dsx", ".zcci", ".zcxi", ".zcia", ".bcci", ".bcxi", ".bcia" } },
            // ========== Sega ==========
            ["megadrive"] = new() { Extensions = new[] { ".md", ".gen", ".smd", ".bin", ".sg", ".zip", ".7z" } },
            ["mastersystem"] = new() { Extensions = new[] { ".sms", ".bin", ".zip", ".7z" } },
            ["gamegear"] = new() { Extensions = new[] { ".gg", ".bin", ".zip", ".7z" } },
            ["saturn"] = new() { Extensions = new[] { ".iso", ".bin", ".cue", ".chd", ".ccd", ".m3u", ".zip", ".7z" } },
            ["dreamcast"] = new() { Extensions = new[] { ".gdi", ".cdi", ".chd", ".cue", ".bin", ".m3u", ".zip", ".7z" } },
            ["segacd"] = new() { Extensions = new[] { ".iso", ".bin", ".cue", ".chd", ".m3u", ".zip", ".7z" } },
            ["megacd"] = new() { Extensions = new[] { ".iso", ".bin", ".cue", ".chd", ".m3u", ".zip", ".7z" } },
            ["32x"] = new() { Extensions = new[] { ".32x", ".bin", ".smd", ".md", ".zip", ".7z" } },
            ["sega32x"] = new() { Extensions = new[] { ".32x", ".bin", ".smd", ".md", ".zip", ".7z" } },
            // ========== PC / Computer (additional) ==========
            ["dos"] = new() { Extensions = new[] { ".exe", ".com", ".bat", ".zip", ".7z" }, IsFolderMode = true },
            ["linux"] = new() { Extensions = new[] { ".AppImage", ".sh", ".deb", ".tar.gz", ".zip", ".7z" }, IsFolderMode = true },
            ["scummvm"] = new() { Extensions = null, IsFolderMode = true },
            ["dosbox"] = new() { Extensions = new[] { ".exe", ".com", ".bat", ".zip", ".7z" }, IsFolderMode = true },
            ["amiga"] = new() { Extensions = new[] { ".adf", ".adz", ".dms", ".dmz", ".ipf", ".hdf", ".uae", ".lha", ".exe", ".m3u", ".zip", ".7z" } },
            ["amiga500"] = new() { Extensions = new[] { ".adf", ".adz", ".dms", ".dmz", ".ipf", ".hdf", ".uae", ".lha", ".exe", ".m3u", ".zip", ".7z" } },
            ["c64"] = new() { Extensions = new[] { ".d64", ".d81", ".t64", ".tap", ".crt", ".prg", ".m3u", ".zip", ".7z" } },
            // ========== NEC / PC Engine ==========
            ["pcengine"] = new() { Extensions = new[] { ".pce", ".bin", ".cue", ".chd", ".zip", ".7z" } },
            ["pcenginecd"] = new() { Extensions = new[] { ".cue", ".chd", ".bin", ".iso", ".pce", ".ccd", ".img", ".zip", ".7z", ".m3u" } },
            ["supergrafx"] = new() { Extensions = new[] { ".pce", ".sgx", ".cue", ".ccd", ".chd", ".zip", ".7z" } },
            // ========== Arcade ==========
            ["arcade"] = new() { Extensions = new[] { ".zip", ".7z" } },
            ["mame"] = new() { Extensions = new[] { ".zip", ".7z" } },
            ["fbneo"] = new() { Extensions = new[] { ".zip", ".7z" } },
            ["neogeo"] = new() { Extensions = new[] { ".zip", ".7z" } },
            ["neogeocd"] = new() { Extensions = new[] { ".cue", ".chd", ".bin", ".iso", ".zip", ".7z", ".m3u" } },
            ["cps1"] = new() { Extensions = new[] { ".zip", ".7z" } },
            ["cps2"] = new() { Extensions = new[] { ".zip", ".7z" } },
            ["cps3"] = new() { Extensions = new[] { ".zip", ".7z" } },
            ["naomi"] = new() { Extensions = new[] { ".zip", ".7z", ".bin", ".dat", ".lst" } },
            ["naomi2"] = new() { Extensions = new[] { ".zip", ".7z" } },
            ["atomiswave"] = new() { Extensions = new[] { ".zip", ".7z", ".bin", ".dat", ".lst" } },
            ["daphne"] = new() { Extensions = new[] { ".daphne", ".zip", ".7z", ".squashfs" }, IsFolderMode = true },
            // ========== Sega (additional) ==========
            ["sg1000"] = new() { Extensions = new[] { ".sg", ".bin", ".zip", ".7z" } },
            // ========== Nintendo (additional) ==========
            ["fds"] = new() { Extensions = new[] { ".fds", ".zip", ".7z" } },
            ["sfc"] = new() { Extensions = new[] { ".sfc", ".smc", ".fig", ".gd3", ".gd7", ".dx2", ".bsx", ".swc", ".zip", ".7z" } },
            ["virtualboy"] = new() { Extensions = new[] { ".vb", ".zip", ".7z" } },
            ["pokemini"] = new() { Extensions = new[] { ".min", ".zip", ".7z" } },
            // ========== Atari ==========
            ["atari2600"] = new() { Extensions = new[] { ".a26", ".bin", ".zip", ".7z" } },
            ["atari5200"] = new() { Extensions = new[] { ".a52", ".bin", ".rom", ".xfd", ".atr", ".atx", ".cdm", ".cas", ".car", ".xex", ".zip", ".7z" } },
            ["atari7800"] = new() { Extensions = new[] { ".a78", ".bin", ".zip", ".7z" } },
            ["jaguar"] = new() { Extensions = new[] { ".j64", ".jag", ".cue", ".cof", ".abs", ".cdi", ".rom", ".zip", ".7z" } },
            ["jaguarcd"] = new() { Extensions = new[] { ".cue", ".chd", ".bin", ".iso", ".bigpimg", ".cdi", ".zip", ".7z", ".m3u" } },
            ["lynx"] = new() { Extensions = new[] { ".lnx", ".bll", ".lyx", ".o", ".zip", ".7z" } },
            ["atarist"] = new() { Extensions = new[] { ".st", ".stx", ".msa", ".dim", ".ipf", ".m3u", ".zip", ".7z" } },
            // ========== Handhelds ==========
            ["wonderswan"] = new() { Extensions = new[] { ".ws", ".zip", ".7z" } },
            ["wswan"] = new() { Extensions = new[] { ".ws", ".zip", ".7z" } },
            ["wonderswancolor"] = new() { Extensions = new[] { ".wsc", ".ws", ".zip", ".7z" } },
            ["wswanc"] = new() { Extensions = new[] { ".wsc", ".ws", ".zip", ".7z" } },
            ["ngp"] = new() { Extensions = new[] { ".ngp", ".zip", ".7z" } },
            ["ngpc"] = new() { Extensions = new[] { ".ngc", ".ngp", ".zip", ".7z" } },
            ["supervision"] = new() { Extensions = new[] { ".sv", ".bin", ".zip", ".7z" } },
            // ========== Computer (missing platforms) ==========
            ["cd32"] = new() { Extensions = new[] { ".iso", ".cue", ".chd", ".bin", ".zip", ".7z", ".m3u" } },
            ["amigacd32"] = new() { Extensions = new[] { ".iso", ".cue", ".chd", ".bin", ".zip", ".7z", ".m3u" } },
            ["vic20"] = new() { Extensions = new[] { ".prg", ".crt", ".d64", ".d81", ".tap", ".t64", ".a0", ".b0", ".m3u", ".zip", ".7z" } },
            ["c20"] = new() { Extensions = new[] { ".prg", ".crt", ".d64", ".d81", ".tap", ".t64", ".a0", ".b0", ".m3u", ".zip", ".7z" } },
            ["zxspectrum"] = new() { Extensions = new[] { ".tzx", ".tap", ".z80", ".sna", ".dsk", ".rzx", ".scl", ".trd", ".zip", ".7z" } },
            ["msx"] = new() { Extensions = new[] { ".rom", ".mx1", ".mx2", ".dsk", ".cas", ".m3u", ".zip", ".7z" } },
            ["msx1"] = new() { Extensions = new[] { ".rom", ".mx1", ".mx2", ".dsk", ".cas", ".m3u", ".zip", ".7z" } },
            ["msx2"] = new() { Extensions = new[] { ".rom", ".mx2", ".dsk", ".cas", ".m3u", ".zip", ".7z" } },
            ["x68000"] = new() { Extensions = new[] { ".dim", ".img", ".d88", ".88d", ".hdm", ".dup", ".2hd", ".xdf", ".hdf", ".cmd", ".m3u", ".zip", ".7z" } },
            ["apple2"] = new() { Extensions = new[] { ".dsk", ".do", ".po", ".nib", ".woz", ".mfi", ".dfi", ".rti", ".edd", ".wav", ".zip", ".7z" } },
            ["bbcmicro"] = new() { Extensions = new[] { ".ssd", ".dsd", ".uef", ".zip", ".7z", ".1dd", ".360", ".adf", ".adl", ".adm", ".ads", ".bbc", ".bin", ".cqi", ".cqm", ".d77", ".d88", ".dfi", ".dsk", ".fsd", ".hfe", ".ima", ".imd", ".img", ".ipf", ".mfi", ".mfm", ".tap", ".td0", ".ufi", ".wav" } },
            // ========== Sega (additional) ==========
            ["segastv"] = new() { Extensions = new[] { ".zip", ".7z" } },
            ["chihiro"] = new() { Extensions = new[] { ".iso", ".xbe", ".zip", ".7z" } },
            ["model2"] = new() { Extensions = new[] { ".zip", ".7z" } },
            ["model3"] = new() { Extensions = new[] { ".zip", ".7z" } },
            ["triforce"] = new() { Extensions = new[] { ".iso", ".zip", ".7z", ".ciso", ".dol", ".elf", ".gcm", ".gcz", ".m3u", ".wbfs" } },
            ["hikaru"] = new() { Extensions = new[] { ".zip", ".7z" } },
            // ========== Nintendo (additional) ==========
            ["n64dd"] = new() { Extensions = new[] { ".ndd", ".z64", ".n64", ".v64", ".zip", ".7z" } },
            ["satellaview"] = new() { Extensions = new[] { ".sfc", ".smc", ".bs", ".zip", ".7z", ".squashfs" } },
            ["sufami"] = new() { Extensions = new[] { ".sfc", ".smc", ".zip", ".7z", ".bs", ".fig", ".st" } },
            ["sgb"] = new() { Extensions = new[] { ".gb", ".gbc", ".zip", ".7z" } },
            // ========== Atari (additional) ==========
            ["atari800"] = new() { Extensions = new[] { ".xfd", ".atr", ".atx", ".cdm", ".cas", ".bin", ".a52", ".xex", ".zip", ".7z", ".car", ".rom" } },
            ["xegs"] = new() { Extensions = new[] { ".xfd", ".atr", ".atx", ".cdm", ".cas", ".bin", ".a52", ".xex", ".zip", ".7z", ".car", ".dsk", ".rom" } },
            // ========== NEC (additional) ==========
            ["pcfx"] = new() { Extensions = new[] { ".cue", ".chd", ".bin", ".iso", ".7z", ".ccd", ".toc", ".zip", ".m3u" } },
            // ========== Arcade (additional) ==========
            ["hbmame"] = new() { Extensions = new[] { ".zip", ".7z" } },
            ["neogeo64"] = new() { Extensions = new[] { ".zip", ".7z" } },
            ["cave"] = new() { Extensions = new[] { ".zip", ".7z" } },
            ["zinc"] = new() { Extensions = new[] { ".zip", ".7z" } },
            ["namco2x6"] = new() { Extensions = new[] { ".iso", ".bin", ".zip", ".7z" } },
            ["teknoparrot"] = new() { Extensions = null, IsFolderMode = true },
            ["gaelco"] = new() { Extensions = new[] { ".zip", ".7z" } },
            // ========== Classic Consoles ==========
            ["colecovision"] = new() { Extensions = new[] { ".col", ".rom", ".bin", ".zip", ".7z" } },
            ["intellivision"] = new() { Extensions = new[] { ".int", ".rom", ".bin", ".zip", ".7z" } },
            ["cdi"] = new() { Extensions = new[] { ".cdi", ".chd", ".iso", ".cdr", ".cue", ".gdi", ".nrg", ".toc", ".zip", ".7z", ".m3u" } },
            ["channelf"] = new() { Extensions = new[] { ".chf", ".bin", ".zip", ".7z", ".rom" } },
            ["o2em"] = new() { Extensions = new[] { ".bin", ".zip", ".7z" } },
            ["odyssey2"] = new() { Extensions = new[] { ".bin", ".zip", ".7z" } },
            ["actionmax"] = new() { Extensions = new[] { ".singedata", ".zip", ".7z" }, IsFolderMode = true },
            ["adam"] = new() { Extensions = new[] { ".dsk", ".ddp", ".rom", ".col", ".zip", ".7z", ".1dd", ".bin", ".cqi", ".cqm", ".d77", ".d88", ".dfi", ".hfe", ".imd", ".mfi", ".mfm", ".td0", ".wav" } },
            ["advision"] = new() { Extensions = new[] { ".bin", ".zip", ".7z" } },
            ["apfm1000"] = new() { Extensions = new[] { ".bin", ".zip", ".7z" } },
            ["arcadia"] = new() { Extensions = new[] { ".bin", ".zip", ".7z" } },
            ["astrocade"] = new() { Extensions = new[] { ".bin", ".zip", ".7z" } },
            ["casloopy"] = new() { Extensions = new[] { ".bin", ".zip", ".7z", ".ic1" } },
            ["loopy"] = new() { Extensions = new[] { ".bin", ".zip", ".7z", ".ic1" } },
            ["crvision"] = new() { Extensions = new[] { ".rom", ".bin", ".zip", ".7z" } },
            ["multivision"] = new() { Extensions = new[] { ".sg", ".bin", ".zip", ".7z" } },
            ["pv1000"] = new() { Extensions = new[] { ".bin", ".zip", ".7z" } },
            ["scv"] = new() { Extensions = new[] { ".bin", ".zip", ".7z", ".0" } },
            ["supracan"] = new() { Extensions = new[] { ".bin", ".zip", ".7z" } },
            ["uzebox"] = new() { Extensions = new[] { ".uze", ".hex", ".zip", ".7z" } },
            ["vc4000"] = new() { Extensions = new[] { ".bin", ".zip", ".7z", ".pgm", ".rom", ".tvc" } },
            ["vectrex"] = new() { Extensions = new[] { ".vec", ".bin", ".gam", ".zip", ".7z" } },
            ["vircon32"] = new() { Extensions = new[] { ".v32", ".zip", ".7z" } },
            ["vsmile"] = new() { Extensions = new[] { ".bin", ".zip", ".7z", ".u1", ".u3" } },
            ["lowresnx"] = new() { Extensions = new[] { ".nx", ".zip", ".7z" } },
            ["tvgames"] = new() { Extensions = new[] { ".zip", ".7z" } },
            ["gx4000"] = new() { Extensions = new[] { ".cpr", ".dsk", ".sna", ".zip", ".7z", ".m3u" } },
            // ========== Handhelds (additional) ==========
            ["ngage"] = new() { Extensions = new[] { ".ngage", ".app", ".sis", ".sisx", ".n-gage", ".zip", ".7z" } },
            ["arduboy"] = new() { Extensions = new[] { ".hex", ".arduboy", ".zip", ".7z" } },
            ["gamate"] = new() { Extensions = new[] { ".bin", ".zip", ".7z" } },
            ["gameandwatch"] = new() { Extensions = new[] { ".mgw", ".zip", ".7z" } },
            ["gamecom"] = new() { Extensions = new[] { ".tgc", ".bin", ".zip", ".7z" } },
            ["gamepock"] = new() { Extensions = new[] { ".bin", ".zip", ".7z" } },
            ["gmaster"] = new() { Extensions = new[] { ".bin", ".zip", ".7z" } },
            ["gp32"] = new() { Extensions = new[] { ".gxb", ".smc", ".bin", ".zip", ".7z" } },
            ["lcdgames"] = new() { Extensions = new[] { ".mgw", ".zip", ".7z" } },
            ["megaduck"] = new() { Extensions = new[] { ".bin", ".zip", ".7z" } },
            // ========== Computers (additional) ==========
            ["amigacdtv"] = new() { Extensions = new[] { ".iso", ".cue", ".chd", ".adf", ".zip", ".7z", ".bin", ".m3u" } },
            ["amiga1200"] = new() { Extensions = new[] { ".adf", ".adz", ".dms", ".dmz", ".ipf", ".hdf", ".uae", ".lha", ".exe", ".m3u", ".zip", ".7z" } },
            ["amiga4000"] = new() { Extensions = new[] { ".adf", ".adz", ".dms", ".dmz", ".ipf", ".hdf", ".uae", ".lha", ".exe", ".m3u", ".zip", ".7z" } },
            ["amstradcpc"] = new() { Extensions = new[] { ".dsk", ".sna", ".cdt", ".voc", ".kcr", ".m3u", ".zip", ".7z", ".tap" } },
            ["apple2gs"] = new() { Extensions = new[] { ".2mg", ".po", ".dsk", ".do", ".nib", ".woz", ".zip", ".7z", ".dfi", ".edd", ".mfi", ".rti", ".wav" } },
            ["c128"] = new() { Extensions = new[] { ".d64", ".d71", ".d81", ".t64", ".tap", ".crt", ".prg", ".m3u", ".zip", ".7z", ".lnx" } },
            ["cplus4"] = new() { Extensions = new[] { ".d64", ".d81", ".t64", ".tap", ".prg", ".m3u", ".zip", ".7z" } },
            ["pet"] = new() { Extensions = new[] { ".d64", ".d81", ".t64", ".tap", ".prg", ".zip", ".7z", ".a0", ".b0", ".crt", ".m3u" } },
            ["msx2+"] = new() { Extensions = new[] { ".rom", ".mx2", ".dsk", ".cas", ".m3u", ".zip", ".7z" } },
            ["msxturbor"] = new() { Extensions = new[] { ".rom", ".mx2", ".dsk", ".cas", ".m3u", ".zip", ".7z" } },
            ["x1"] = new() { Extensions = new[] { ".dx1", ".2d", ".2hd", ".tfd", ".d88", ".cmd", ".zip", ".7z", ".88d", ".dup", ".hdm", ".xdf" } },
            ["zx81"] = new() { Extensions = new[] { ".p", ".81", ".tzx", ".zip", ".7z" } },
            ["electron"] = new() { Extensions = new[] { ".uef", ".csw", ".ssd", ".dsd", ".zip", ".7z", ".1dd", ".adf", ".adl", ".adm", ".ads", ".bbc", ".bin", ".cqi", ".cqm", ".d77", ".d88", ".dfi", ".dsk", ".hfe", ".imd", ".img", ".mfi", ".mfm", ".rom", ".td0", ".wav" } },
            ["archimedes"] = new() { Extensions = new[] { ".adf", ".jfd", ".zip", ".7z", ".1dd", ".360", ".adl", ".adm", ".ads", ".apd", ".bbc", ".chd", ".cqi", ".cqm", ".d77", ".d88", ".dfi", ".dsd", ".dsk", ".hfe", ".ima", ".imd", ".img", ".ipf", ".mfi", ".mfm", ".msa", ".ssd", ".st", ".td0", ".ufi" } },
            ["atom"] = new() { Extensions = new[] { ".atm", ".tap", ".uef", ".zip", ".7z", ".1dd", ".40t", ".bin", ".cqi", ".cqm", ".csw", ".d77", ".d88", ".dfi", ".dsk", ".hfe", ".imd", ".mfi", ".mfm", ".rom", ".td0", ".wav" } },
            ["aquarius"] = new() { Extensions = new[] { ".bin", ".zip", ".7z" } },
            ["camplynx"] = new() { Extensions = new[] { ".tap", ".zip", ".7z", ".wav" } },
            ["dragon32"] = new() { Extensions = new[] { ".cas", ".ccc", ".rom", ".dsk", ".wav", ".zip", ".7z", ".bin", ".dmk" } },
            ["thomson"] = new() { Extensions = new[] { ".fd", ".sap", ".k7", ".m7", ".m5", ".rom", ".zip", ".7z" } },
            ["ti99"] = new() { Extensions = new[] { ".rpk", ".ctg", ".bin", ".zip", ".7z", ".wav" } },
            ["tutor"] = new() { Extensions = new[] { ".bin", ".zip", ".7z", ".wav" } },
            ["samcoupe"] = new() { Extensions = new[] { ".dsk", ".mgt", ".sbt", ".zip", ".7z", ".cpm", ".sad", ".sdf", ".td0" } },
            ["oricatmos"] = new() { Extensions = new[] { ".dsk", ".tap", ".wav", ".zip", ".7z" } },
            ["p2000t"] = new() { Extensions = new[] { ".cas", ".zip", ".7z" } },
            ["vg5k"] = new() { Extensions = new[] { ".k7", ".zip", ".7z" } },
            ["pegasus"] = new() { Extensions = new[] { ".bin", ".zip", ".7z" } },
            ["spectravideo"] = new() { Extensions = new[] { ".rom", ".mx1", ".dsk", ".cas", ".zip", ".7z" } },
            ["fmtowns"] = new() { Extensions = new[] { ".iso", ".cue", ".chd", ".ccd", ".bin", ".zip", ".7z", ".1dd", ".cdr", ".cqi", ".cqm", ".d77", ".d88", ".dfi", ".dsk", ".gdi", ".hfe", ".imd", ".m3u", ".mfi", ".mfm", ".nrg", ".td0", ".toc", ".xdf" } },
            ["fm7"] = new() { Extensions = new[] { ".d77", ".d88", ".t77", ".zip", ".7z", ".1dd", ".cqi", ".cqm", ".dfi", ".dsk", ".hfe", ".imd", ".mfi", ".mfm", ".td0", ".wav" } },
            ["pc88"] = new() { Extensions = new[] { ".d88", ".88d", ".cmt", ".t88", ".zip", ".7z", ".m3u", ".u88" } },
            ["pc98"] = new() { Extensions = new[] { ".fdi", ".hdi", ".hdd", ".d88", ".hdm", ".xdf", ".dup", ".cmd", ".nfd", ".zip", ".7z", ".2hd", ".88d", ".98d", ".d98", ".fdd", ".hdn", ".m3u", ".nhd", ".tfd", ".thd" } },
            ["coco"] = new() { Extensions = new[] { ".cas", ".ccc", ".rom", ".dsk", ".wav", ".zip", ".7z" } },
            // ========== Special / Modern ==========
            ["openbor"] = new() { Extensions = new[] { ".pak", ".zip", ".7z" }, IsFolderMode = true },
            ["ports"] = new() { Extensions = null, IsFolderMode = true },
            ["moonlight"] = new() { Extensions = null, IsFolderMode = true },
            ["steam"] = new() { Extensions = null, IsFolderMode = true },
            ["gog"] = new() { Extensions = null, IsFolderMode = true },
            // ========== Generic fallback ==========
            ["retro_emulation"] = new() { Extensions = new[] { 
                ".iso", ".bin", ".cue", ".chd", ".rvz", ".wbfs",
                ".z64", ".n64", ".v64",
                ".sfc", ".smc", ".nes",
                ".gb", ".gba", ".gbc",
                ".md", ".gen", ".smd",
                ".sms", ".gg", ".pce",
                ".zip", ".7z", ".rar"
            } },
            ["default"] = new() { Extensions = null, IsFolderMode = false }
        };

        private static string[] _allExtensions = _platformRules.Values
            .Where(r => r.Extensions != null)
            .SelectMany(r => r.Extensions)
            .Distinct()
            .Except(new[] { ".bin", ".json", ".dat", ".lst", ".wav" }, StringComparer.OrdinalIgnoreCase) // Too generic for Auto-Scan (matches system files)
            .ToArray();

        // 2. Exclusion Rules (Global Blacklist)
        // Non-game files to ignore during scanning
        private static readonly HashSet<string> _globalBlacklist = new(StringComparer.OrdinalIgnoreCase)
        {
            // Documents & Text
            ".nfo", ".txt", ".url", ".website", ".html", ".htm", ".md", ".rtf",
            ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".odt", ".ods", ".odp",
            ".csv", ".xml", ".json", ".yaml", ".yml", ".log", ".ini", ".cfg", ".conf",
            
            // Checksums & Metadata
            ".sfv", ".md5", ".sha1", ".sha256", ".crc", ".par", ".par2",
            
            // Images
            ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".tiff", ".tif",
            ".ico", ".svg", ".heic", ".heif", ".raw", ".psd", ".ai", ".eps",
            ".xcf", ".dds", ".tga", ".exr", ".hdr",
            
            // Videos
            ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".m4v",
            ".mpg", ".mpeg", ".3gp", ".3g2", ".vob", ".ogv", ".mts", ".m2ts",
            ".ts", ".divx", ".xvid", ".rm", ".rmvb", ".asf",
            
            // Audio
            ".mp3", ".wav", ".flac", ".ogg", ".aac", ".wma", ".m4a", ".opus",
            ".ape", ".alac", ".aiff", ".mid", ".midi", ".mka",
            
            // Subtitles
            ".srt", ".sub", ".ass", ".ssa", ".vtt", ".idx",
            
            // System & Libraries
            ".ds_store", ".db", ".sqlite", ".sqlite3",
            ".dll", ".so", ".lib", ".a", ".bin", ".dat", ".bak",
            ".tmp", ".temp", ".cache", ".thumbs",

            // What Steam keeps beside its games in steamapps
            ".acf", ".vdf"
        };

        // Long names of junk count anywhere: "Uninstaller.exe", "GameOverlayUI.exe", "Firmwares", "UnityCrashHandler32.exe"
        private static readonly Regex _junkNameParts = new(
            "steam_api|crashpad|crashhandler|unins000|uninstall|config|dxsetup|redist|physx|firmware|retroarch|overlay",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        // Short ones only as a word of their own, camel case split first: "Mono.Posix.dll", "MonoGame.Framework.dll" and
        // "bios7.bin" are junk, "Monopoly (USA).nes", "BioShock.exe", "Symbiosis.adf" and "FNAF World.exe" are games
        private static readonly Regex _junkWords = new(
            @"(?<!\p{L})(?:mono|bios|fna|shdr|slangp?|glslp?|cgp?)(?!\p{L})",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex _camelCase = new(@"(?<=\p{Ll})(?=\p{Lu})", RegexOptions.Compiled);

        // Updates and DLC are no game of their own, read as the import reads them: "Game (DLCs).nsp", "Game Updates.nsp" and
        // "GameUpdater.exe" are, "Game + All DLCs.nsp" is the game. A Switch title id in brackets says it outright.
        private static readonly Regex _updateMarker = new("update", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex _dlcMarker = new("dlc", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex _switchTitleId = new(@"\[01[0-9A-Fa-f]{10}([0-9A-Fa-f]{4})\]", RegexOptions.Compiled);

        // System ROMs the emulators ask for by name; the game serials next to them (SCUS, SLES, SCPS) are games
        private static readonly Regex _biosNames = new(
            @"^(?:neogeo|neocdz?|panafz(?:1j?|10)|dc_(?:boot|flash)|cdimono[12]|scph-?\d{3,5}[a-z]?|ps2-\d{4}[a-z]{1,2}(?:-[\d-]+)?|syscard[1-3]|disksys|sega_10[01]"
            + @"|mpr-(?:17933|18811-mx1|19367-mx1)|lynxboot|psxonpsp660|ps1_rom|firmware|.*(?<!\p{L})bios(?!\p{L}).*)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly HashSet<string> _filenameBlacklist = new(StringComparer.OrdinalIgnoreCase)
        {
            "steam_api.dll", "steam_api64.dll", "openvr_api.dll", "nvapi.dll", "nvapi64.dll",
            "d3dcompiler_47.dll", "d3dcompiler_43.dll", "xinput1_3.dll", "xinput9_1_0.dll",
            "msvcp140.dll", "vcruntime140.dll", "unityplayer.dll", "crashpad_handler.exe", "unitycrashhandler64.exe",
            "unins000.exe", "uninstall.exe", "update.exe", "updater.exe", "config.exe", "settings.exe",
            "wmplayer.exe",
            // .md is a Mega Drive ROM too
            "readme.md", "changelog.md", "license.md", "contributing.md"
        };

        private static readonly HashSet<string> _folderBlacklist = new(StringComparer.OrdinalIgnoreCase)
        {
            "_CommonRedist", "CommonRedist", "Redist", "DirectX", "Support", 
            "Prerequisites", "Launcher", "Ship", "Shipping", 
            "Retail", "x64", "x86", "System", "Binaries", "Engine", "Content", "Asset", "Resource",
            "shadercache", "compatdata", "depotcache", ".steam", ".local", ".cache", "temp", "tmp", "node_modules",
            "windows", "system32", "syswow64", "Microsoft.NET", "Framework", "Framework64", "Internet Explorer", "Accessories", "Windows NT", "INF", "WinSxS", "SysARM32", "Sysnative", "command",
            "retroarch", "autoconfig", "assets", "overlays", "database", "cursors", "cheats", "filters", "libretro", "thumbnails", "config", "remaps", "playlists", "cores", "screenshots",
            "images", "videos", "manuals", "snaps", "marquees", "wheels", "boxart", "fanart",
            "bios", "firmware", "saves", "savestates", "states", "textures",
            "z:", "d:"
        };

        // What Steam keeps beside its games: Proton builds, runtimes, mods and unfinished downloads. "Proton Pulse" is a game.
        private static readonly Regex _steamFolders = new(
            @"^(?:workshop|downloading|steamworks shared|steamlinuxruntime.*|proton (?:- experimental|hotfix|[0-9]+\.[0-9].*))$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        // A folder that holds no game: media (also the scrapers' downloaded_images/ and media/), tools, hidden, NAS system folders
        public static bool IsIgnoredFolder(string name) => _folderBlacklist.Contains(name) || IsIgnoredEntry(name)
            || name.StartsWith("downloaded_", StringComparison.OrdinalIgnoreCase) || name.Equals("media", StringComparison.OrdinalIgnoreCase);

        private static readonly HashSet<string> _containerNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "common", "steamapps", "games", "juegos", "roms", "emulators", "others", "downloads", "library", "biblioteca", "collection", "shortcuts"
        };

        internal static bool IsContainer(string folder) => _containerNames.Contains(folder);

        private static readonly HashSet<string> _supplementaryFolderNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "Updates+DLCs", "Patches+DLCs", "Updates", "Patches", "DLC", "DLCs",
            "Addons", "Add-ons", "Updates+DLC", "Patches+DLC",
            "updates+dlcs", "patches+dlcs"
        };

        internal static bool IsSupplementaryFolder(string folder) => _supplementaryFolderNames.Contains(folder);

        private static readonly HashSet<string> _noClusterExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".iso", ".bin", ".cue", ".pkg",
            ".nsp", ".xci", ".nsz", ".xcz", ".nup",
            ".z64", ".n64", ".v64",
            ".sfc", ".smc", ".nes",
            ".gb", ".gbc", ".gba",
            ".md", ".gen", ".smd", ".sms", ".gg",
            ".pce"
        };

        [SuppressMessage("Microsoft.Performance", "CA1852:SealInternalTypes")]
        private class PlatformRule
        {
            public string[] Extensions { get; set; } = Array.Empty<string>();
            public bool IsFolderMode { get; set; }
        }

        private static readonly HashSet<string> _pcPlatformKeys = new(StringComparer.OrdinalIgnoreCase)
            { "pc", "pc_windows", "windows", "macos", "macintosh", "linux", "dos", "dosbox" };

        // Files that never make a game present on their own. .bin, .dat and .md stay out: they are ROMs somewhere.
        private static readonly HashSet<string> _nonContentExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".nfo", ".txt", ".diz", ".url", ".website", ".html", ".htm", ".pdf", ".log",
            ".sfv", ".md5", ".sha1", ".sha256", ".crc",
            ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp",
            // saves and disc subchannel data
            ".srm", ".sav", ".sub", ".sbi"
        };

        // Disc descriptors: they only count while a data track they point to is there
        private static readonly HashSet<string> _descriptorExtensions = new(StringComparer.OrdinalIgnoreCase) { ".cue", ".gdi", ".m3u", ".ccd", ".toc", ".mds" };

        private static readonly HashSet<string> _archiveExtensions = new(StringComparer.OrdinalIgnoreCase) { ".zip", ".7z", ".rar" };

        private static bool IsArchive(string file) => _archiveExtensions.Contains(Path.GetExtension(file));

        // An .msi only ever installs
        private static bool IsMsi(string file) => file.EndsWith(".msi", StringComparison.OrdinalIgnoreCase);

        // An archive beside the game is an extra of it, however large. A file without an extension counts as the game
        // only when it can run: a LICENSE is none. An .msi beside an .exe comes with the game (PhysX.msi).
        private List<string> WithoutExtras(List<string> files)
        {
            if (files.Any(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))) files = files.Where(f => !IsMsi(f)).ToList();
            return files.Any(f => !IsArchive(f) && (Path.GetExtension(f).Length > 0 || IsExecutableBinary(f))) ? files.Where(f => !IsArchive(f)).ToList() : files;
        }

        // NAS and OS bookkeeping folders; names starting with a dot are skipped as well.
        private static readonly HashSet<string> _ignoredEntryNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "@eaDir", "#recycle", "#snapshot", "$RECYCLE.BIN", "System Volume Information"
        };

        private const int ContentWalkDepth = 10;

        // Walk all platform name variants (folder, slug, retrobat/batocera/aliases)
        // and return the first matching rule, or the caller fallback.
        private static PlatformRule ResolveRuleForPlatform(Platform platform, PlatformRule fallback)
        {
            if (_platformRules.TryGetValue(platform.GetEffectiveFolderName(), out var pr)) return pr;
            if (!string.IsNullOrEmpty(platform.Slug) && _platformRules.TryGetValue(platform.Slug, out pr)) return pr;
            if (!string.IsNullOrEmpty(platform.FolderName) && _platformRules.TryGetValue(platform.FolderName, out pr)) return pr;
            if (!string.IsNullOrEmpty(platform.RetroBatFolderName) && _platformRules.TryGetValue(platform.RetroBatFolderName, out pr)) return pr;
            if (!string.IsNullOrEmpty(platform.BatoceraFolderName) && _platformRules.TryGetValue(platform.BatoceraFolderName, out pr)) return pr;
            if (platform.FolderAliases != null)
            {
                foreach (var alias in platform.FolderAliases)
                {
                    if (!string.IsNullOrEmpty(alias) && _platformRules.TryGetValue(alias, out pr)) return pr;
                }
            }
            return fallback;
        }

        // What a game on a computer can start with: what the scan looks for on the platform, but no archive and no .msi,
        // and the scripts and files Linux games start with. A platform that takes any file goes by the PC's.
        internal static bool StartsAGame(string file, Platform platform) =>
            !IsArchive(file) && !IsMsi(file)
            && (ResolveRuleForPlatform(platform, _platformRules["pc"]).Extensions ?? _platformRules["pc"].Extensions)
                .Concat(new[] { ".bat", ".cmd", ".AppImage", ".sh", ".x86_64" }).Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase);

        // Programs, launch files and lists that are nothing without the folder around them
        private static readonly string[] _folderTypes =
        {
            ".exe", ".msi", ".setup", ".com", ".bat", ".cmd", ".app", ".dmg", ".AppImage", ".sh", ".deb", ".tar.gz", ".lnk",
            ".ps3", ".ps3dir", ".ps4", ".psn", ".psvita", ".mai", ".rpx", ".xbe", ".xbox360", ".god", ".daphne", ".singedata",
            ".lst", ".uae", ".json"
        };

        // The types of the platform that are the game on their own or with the files they name. A platform that takes any
        // file only has archives. In a folder game .xex and .bin are the program (default.xex, EBOOT.BIN).
        internal static HashSet<string> ImageTypes(Platform? platform)
        {
            var rule = platform == null ? _platformRules["retro_emulation"] : ResolveRuleForPlatform(platform, _platformRules["retro_emulation"]);
            var types = new HashSet<string>(rule.Extensions ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            types.ExceptWith(_folderTypes);
            if (rule.IsFolderMode) types.ExceptWith(new[] { ".xex", ".bin" });
            types.UnionWith(_archiveExtensions);
            return types;
        }

        internal static List<string> LibraryRoots(MediaSettings settings)
        {
            var roots = new List<string>();
            foreach (var path in new[] { settings.FolderPath, settings.DestinationPath })
            {
                if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) continue;
                string full;
                try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
                catch (Exception ex) when (IsPathError(ex)) { continue; }
                if (!roots.Contains(full, StringComparer.OrdinalIgnoreCase)) roots.Add(full);
            }
            return roots;
        }

        // A library root, or a platform's folder in one
        internal static bool IsSharedFolder(string full, IReadOnlyList<string> roots) =>
            roots.Any(r => r.Equals(full, StringComparison.OrdinalIgnoreCase))
            || (Path.GetDirectoryName(full) is { } parent && roots.Any(r => r.Equals(parent, StringComparison.OrdinalIgnoreCase))
                && PlatformDefinitions.AllPlatforms.Any(p => p.MatchesFolderName(Path.GetFileName(full))));

        // Whether the game's main content is still on disk. Unknown whenever the answer could come
        // from an unmounted library, a folder the game shares with others, or an unreadable path.
        internal static GameContent CheckContent(Game game, IReadOnlyList<string> roots)
        {
            if (string.IsNullOrEmpty(game.Path)) return GameContent.Unknown;
            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(game.Path));

                // Game.Platform is not loaded on light or untracked reads
                PlatformDefinitions.PlatformDictionary.TryGetValue(game.PlatformId, out var platform);
                var rule = platform != null ? ResolveRuleForPlatform(platform, _platformRules["default"]) : _platformRules["default"];
                var pcLike = platform != null && (_pcPlatformKeys.Contains(platform.GetEffectiveFolderName())
                    || _pcPlatformKeys.Contains(platform.Slug) || _pcPlatformKeys.Contains(platform.FolderName));
                // An emptied software folder is usually a game installed elsewhere, so only a gone folder counts
                var software = rule.IsFolderMode && (rule.Extensions == null || pcLike);
                var strict = rule.Extensions != null && !rule.IsFolderMode;
                var lost = software ? GameContent.Unknown : GameContent.Empty;
                var exe = string.IsNullOrEmpty(game.ExecutablePath) ? null : Path.GetFullPath(game.ExecutablePath);

                var parent = Path.GetDirectoryName(full);
                if (IsSharedFolder(full, roots))
                {
                    if (exe == null || !IsUnder(exe, full) || !HasEntries(full)) return GameContent.Unknown;
                    return File.Exists(exe) && IsContent(exe) ? GameContent.Present : lost;
                }

                var link = new FileInfo(full);
                if (link.LinkTarget != null && !Directory.Exists(full))
                {
                    var target = link.ResolveLinkTarget(true);
                    if (target == null || !target.Exists) return GameContent.Unknown;
                }

                if (File.Exists(full) && !Directory.Exists(full))
                    return IsContent(full) ? GameContent.Present : lost;

                if (Directory.Exists(full))
                {
                    if (exe != null && IsUnder(exe, full) && File.Exists(exe) && !InSupplementaryFolder(exe, full) && IsContent(exe))
                        return GameContent.Present;
                    return FolderHasContent(new DirectoryInfo(full), rule, strict, 0) ? GameContent.Present : lost;
                }

                if (roots.Any(r => IsUnder(full, r) && !Directory.Exists(r))) return GameContent.Unknown;
                var ancestor = parent;
                while (ancestor != null && !Directory.Exists(ancestor)) ancestor = Path.GetDirectoryName(ancestor);
                // An empty mount point, or a library root recreated empty while its share is down
                if (ancestor == null || !HasEntries(ancestor)) return GameContent.Unknown;
                return GameContent.Gone;
            }
            catch (Exception ex) when (IsPathError(ex))
            {
                return GameContent.Unknown;
            }
        }

        // A mass loss under one root, or in one folder of it (a platform folder mounted on its own), is far
        // more likely an unmounted share (which RetroArr may already have refilled with empty folders) than
        // a deletion, so nothing there is flagged. Only gone paths count: an emptied game folder is still
        // there, so its share is mounted.
        internal static List<(Game Game, GameContent Content)> CheckAll(IReadOnlyList<Game> games, IReadOnlyList<string> roots, List<string> held)
        {
            var results = games.Select(g => (Game: g, Content: CheckContent(g, roots))).ToList();
            var hold = new bool[results.Count];
            foreach (var keyOf in new Func<string?, string>[] { p => RootOf(p, roots), ParentOf })
            {
                foreach (var group in Enumerable.Range(0, results.Count).GroupBy(i => keyOf(results[i].Game.Path), StringComparer.OrdinalIgnoreCase))
                {
                    if (group.All(i => hold[i])) continue;
                    var known = group.Count(i => results[i].Content != GameContent.Unknown);
                    var losses = group.Count(i => results[i].Content == GameContent.Gone && Flags(results[i].Game, GameContent.Gone));
                    if (losses < MassLoss || losses * 2 <= known) continue;

                    held.Add($"{(group.Key.Length == 0 ? "outside the library" : group.Key)}: {losses} of {known}");
                    foreach (var i in group) hold[i] = true;
                }
            }
            for (var i = 0; i < results.Count; i++)
            {
                if (hold[i] && (results[i].Content == GameContent.Empty || results[i].Content == GameContent.Gone))
                    results[i] = (results[i].Game, GameContent.Unknown);
            }
            return results;
        }

        private const int MassLoss = 5;

        // CheckAll's answer for one game at a time over one read of the library (a merge, an import): whether the
        // others as read and the game as it is now, gone or emptied, hold it back. A root or a folder holds only with
        // MassLoss games or more that may be newly gone, which a path its folder lists is not, so the folders are
        // listed first and the games are checked on disk only when that can't rule it out. Each is done once.
        internal sealed class Breaker
        {
            private const int Unlisted = 0, Losses = 1, Known = 2;
            internal IReadOnlyList<string> Roots { get; }
            // Each game with a path as read: the game, its groups (its root, its folder) and what it counts in them
            private readonly Dictionary<int, (Game Game, string[] Groups, int[] Counts)> _read = new();
            private readonly Dictionary<string, int[]> _sums = new(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, HashSet<string>?> _listings;
            private readonly Dictionary<(string, string?, int), GameContent> _contents;
            private bool? _listed;
            private bool _checked;

            public Breaker(IEnumerable<Game> library, IReadOnlyList<string> roots) : this(library, roots, new(), new()) { }

            private Breaker(IEnumerable<Game> library, IReadOnlyList<string> roots,
                Dictionary<string, HashSet<string>?> listings, Dictionary<(string, string?, int), GameContent> contents)
            {
                Roots = roots;
                _listings = listings;
                _contents = contents;
                foreach (var g in library)
                    if (!string.IsNullOrEmpty(g.Path)) _read[g.Id] = (g, GroupsOf(g.Path), new int[3]);
            }

            // The library as it is now, with what was listed and checked on disk kept
            public Breaker Reread(IEnumerable<Game> library) => new(library, Roots, _listings, _contents);

            public bool Holds(Game game, GameContent content)
            {
                var groups = GroupsOf(game.Path);
                var loss = content == GameContent.Gone && Flags(game, GameContent.Gone) ? 1 : 0;
                if (_listed == null) List();
                if (_listed == true && !groups.Any(k => Sum(k, game.Id, Unlisted, loss) >= MassLoss)) return false;
                if (!_checked) Check();
                return groups.Any(k => Sum(k, game.Id, Losses, loss) is var losses && losses >= MassLoss && losses * 2 > Sum(k, game.Id, Known, 1));
            }

            private string[] GroupsOf(string? path) => new[] { "r" + RootOf(path, Roots), "f" + ParentOf(path) };

            // A group's sum with the game as it is now in place of its row as read
            private int Sum(string group, int id, int i, int own) =>
                (_sums.TryGetValue(group, out var sums) ? sums[i] : 0) + own
                - (_read.TryGetValue(id, out var read) && read.Groups.Contains(group, StringComparer.OrdinalIgnoreCase) ? read.Counts[i] : 0);

            private void List()
            {
                var gone = _read.Values.Where(e => Flags(e.Game, GameContent.Gone)).ToList();
                // A listing costs about what the check of a game does, so a game per folder is checked instead
                _listed = gone.Select(e => e.Groups[1]).Distinct(StringComparer.OrdinalIgnoreCase).Count() * 2 <= gone.Count;
                if (_listed == true)
                    foreach (var e in gone) Add(e, Unlisted, Listed(e.Game.Path!, _listings) ? 0 : 1);
            }

            private void Check()
            {
                foreach (var e in _read.Values)
                {
                    var key = (e.Game.Path!, e.Game.ExecutablePath, e.Game.PlatformId);
                    if (!_contents.TryGetValue(key, out var content)) _contents[key] = content = CheckContent(e.Game, Roots);
                    Add(e, Losses, content == GameContent.Gone && Flags(e.Game, GameContent.Gone) ? 1 : 0);
                    Add(e, Known, content != GameContent.Unknown ? 1 : 0);
                }
                _checked = true;
            }

            private void Add((Game Game, string[] Groups, int[] Counts) e, int i, int n)
            {
                e.Counts[i] = n;
                foreach (var k in e.Groups)
                {
                    if (!_sums.TryGetValue(k, out var sums)) _sums[k] = sums = new int[3];
                    sums[i] += n;
                }
            }
        }

        // Whether its folder lists the path, read once per folder. CheckContent finds such a path, unless the folder
        // can be listed but not searched; then nothing in it counts as listed.
        private static bool Listed(string path, Dictionary<string, HashSet<string>?> listings)
        {
            string full;
            try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
            catch (Exception ex) when (IsPathError(ex)) { return false; }
            var folder = Path.GetDirectoryName(full);
            if (folder == null) return false;
            if (!listings.TryGetValue(folder, out var names))
            {
                try
                {
                    names = Directory.EnumerateFileSystemEntries(folder).Select(e => Path.GetFileName(e)).ToHashSet(StringComparer.Ordinal);
                    var probe = names.Count > 0 ? Path.Combine(folder, names.First()) : null;
                    if (probe != null && !File.Exists(probe) && !Directory.Exists(probe)) names = null;
                }
                catch (Exception ex) when (IsPathError(ex)) { names = null; }
                listings[folder] = names;
            }
            return names != null && names.Contains(Path.GetFileName(full));
        }

        internal static bool Flags(Game game, GameContent content) =>
            (content == GameContent.Empty || content == GameContent.Gone)
            && new Game { Status = game.Status, MissingSince = game.MissingSince }.ApplyContent(content, default);

        private static bool IsPathError(Exception ex) =>
            ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException;

        internal static string RootOf(string? path, IReadOnlyList<string> roots)
        {
            try
            {
                var full = Path.GetFullPath(path!);
                return roots.Where(r => IsUnder(full, r)).OrderByDescending(r => r.Length).FirstOrDefault() ?? string.Empty;
            }
            catch (Exception ex) when (IsPathError(ex)) { return string.Empty; }
        }

        private static string ParentOf(string? path)
        {
            try { return Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path!))) ?? string.Empty; }
            catch (Exception ex) when (IsPathError(ex)) { return string.Empty; }
        }

        private static bool IsUnder(string path, string folder)
        {
            if (path.Equals(folder, StringComparison.OrdinalIgnoreCase)) return true;
            var prefix = Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar;
            return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        // The games' paths as stored, sorted the way IsUnder compares them, so the ones at or below a folder are one run
        internal static (string[] Paths, int[] Ids) SortedPaths(IEnumerable<Game> games)
        {
            var withPath = games.Where(g => !string.IsNullOrEmpty(g.Path)).ToList();
            var paths = withPath.Select(g => g.Path!).ToArray();
            var ids = withPath.Select(g => g.Id).ToArray();
            Array.Sort(paths, ids, StringComparer.OrdinalIgnoreCase);
            return (paths, ids);
        }

        // Any(g => g.Id != except && IsUnder(g.Path, folder)) over the sorted paths: the folder itself, then what lies below it
        internal static bool AnyOtherUnder((string[] Paths, int[] Ids) sorted, int except, string folder)
        {
            var prefix = Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar;
            for (var i = LowerBound(sorted.Paths, folder); i < sorted.Paths.Length && sorted.Paths[i].Equals(folder, StringComparison.OrdinalIgnoreCase); i++)
                if (sorted.Ids[i] != except) return true;
            for (var i = LowerBound(sorted.Paths, prefix); i < sorted.Paths.Length && sorted.Paths[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase); i++)
                if (sorted.Ids[i] != except) return true;
            return false;
        }

        // The first path not sorted before the value
        private static int LowerBound(string[] sorted, string value)
        {
            int lo = 0, hi = sorted.Length;
            while (lo < hi)
            {
                var mid = (lo + hi) / 2;
                if (StringComparer.OrdinalIgnoreCase.Compare(sorted[mid], value) < 0) lo = mid + 1; else hi = mid;
            }
            return lo;
        }

        // Case is ignored only on Windows and macOS, whose file systems usually ignore it: elsewhere a lost game
        // at /snes/Game.sfc is not the file at /SNES/Game.sfc.
        private static readonly StringComparer PathComparer =
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        // The same file or folder however the path is written
        internal static bool SamePath(string? a, string? b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            try
            {
                return PathComparer.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)));
            }
            catch (Exception ex) when (IsPathError(ex)) { return false; }
        }

        private static bool IsIgnoredEntry(string name) => name.StartsWith('.') || _ignoredEntryNames.Contains(name);

        // What a platform folder holds besides its games: bookkeeping, media and update folders (images/, Updates/, and
        // the scrapers' downloaded_images/ and media/), BIOS files, and files of a kind none of its games is (gamelist.xml, covers)
        internal static bool IsNoGame(string path, bool isFolder, Platform platform)
        {
            var name = Path.GetFileName(path);
            if (IsIgnoredEntry(name)) return true;
            if (isFolder)
                return _folderBlacklist.Contains(name) || _supplementaryFolderNames.Contains(name)
                    || name.StartsWith("downloaded_", StringComparison.OrdinalIgnoreCase) || name.Equals("media", StringComparison.OrdinalIgnoreCase);
            if (IsBios(name)) return true;
            var ext = Path.GetExtension(name);
            if (ext.Equals(".md", StringComparison.OrdinalIgnoreCase) && _filenameBlacklist.Contains(name)) return true;
            return _globalBlacklist.Contains(ext)
                && ResolveRuleForPlatform(platform, _platformRules["default"]).Extensions?.Contains(ext, StringComparer.OrdinalIgnoreCase) != true;
        }

        // Atari 5200's is asked for as 5200.rom; the number alone may be a game
        internal static bool IsBios(string file) => _biosNames.IsMatch(Path.GetFileNameWithoutExtension(file))
            || Path.GetFileName(file).Equals("5200.rom", StringComparison.OrdinalIgnoreCase);

        private static bool HasEntries(string folder) =>
            Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any(e => !IsIgnoredEntry(Path.GetFileName(e)));

        internal static bool InSupplementaryFolder(string file, string folder) =>
            Path.GetRelativePath(folder, Path.GetDirectoryName(file)!)
                .Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries)
                .Any(_supplementaryFolderNames.Contains);

        // Documents, saves and subchannel data never count; a descriptor only counts while a data track it
        // points to is there. One that points nowhere (tracks renamed since it was written, paths from another
        // machine) counts while a data file next to it is named after it.
        internal static bool IsContent(string file)
        {
            if (!_descriptorExtensions.Contains(Path.GetExtension(file))) return IsData(file);
            if (FileSetResolver.Resolve(file).CompanionFiles.Any(c => IsData(c) && File.Exists(c))) return true;
            var stem = Path.GetFileNameWithoutExtension(file);
            var folder = Path.GetDirectoryName(file);
            return folder != null && Directory.Exists(folder)
                && Directory.EnumerateFiles(folder).Any(f => IsData(f) && NamedAfter(Path.GetFileName(f), stem));
        }

        private static bool IsData(string file)
        {
            var ext = Path.GetExtension(file);
            return !_nonContentExtensions.Contains(ext) && !_descriptorExtensions.Contains(ext);
        }

        // "Game (USA) (Track 1).bin" and "GAME (USA).BIN" are named after "Game (USA)"; "Game (USA) II.bin" is not
        private static bool NamedAfter(string name, string stem) =>
            name.Length > stem.Length && name.StartsWith(stem, StringComparison.OrdinalIgnoreCase)
            && (name[stem.Length] == '.' || name.AsSpan(stem.Length).StartsWith(" (") || name.AsSpan(stem.Length).StartsWith(" ["));

        private static bool FolderHasContent(DirectoryInfo folder, PlatformRule rule, bool strict, int depth)
        {
            foreach (var entry in folder.EnumerateFileSystemInfos())
            {
                if (IsIgnoredEntry(entry.Name)) continue;
                if (entry is DirectoryInfo sub)
                {
                    if (_supplementaryFolderNames.Contains(sub.Name)) continue;
                    // An app bundle is the game itself
                    if (rule.Extensions != null && rule.Extensions.Contains(sub.Extension, StringComparer.OrdinalIgnoreCase) && HasEntries(sub.FullName)) return true;
                    if (depth < ContentWalkDepth && FolderHasContent(sub, rule, strict, depth + 1)) return true;
                }
                else if (IsRuleFile(entry.Name, rule, strict) && IsContent(entry.FullName))
                {
                    return true;
                }
            }
            return false;
        }

        // File-mode platforms need a ROM (or an archive of one); folder-mode ones take anything but junk.
        private static bool IsRuleFile(string name, PlatformRule rule, bool strict)
        {
            if (rule.Extensions != null && rule.Extensions.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase))) return true;
            var ext = Path.GetExtension(name);
            return strict ? _archiveExtensions.Contains(ext) : !_globalBlacklist.Contains(ext);
        }

        [SuppressMessage("Microsoft.Performance", "CA1852:SealInternalTypes")]
        private class GameCandidate
        {
            public string Title { get; set; } = string.Empty;
            public string Path { get; set; } = string.Empty;
            public string? PlatformKey { get; set; }
            public string? Serial { get; set; }
            public string? ExecutablePath { get; set; }
            public bool IsInstaller { get; set; }
            public bool IsExternal { get; set; }
            public string? Region { get; set; }
            public string? Languages { get; set; }
            public string? Revision { get; set; }
            public List<string>? Files { get; set; } // the whole set, when Path is a file
        }

        private readonly ReviewItemService? _reviewService;

        private readonly DuplicateGameMergeService? _mergeService;

        // discovery-only mode: walk the same paths but persist candidates instead of
        // running the full metadata pipeline. Set with the scan slot, cleared when it is freed.
        private bool _discoveryOnlyMode;
        private DiscoveredGameRepository? _discoveryRepo;

        public MediaScannerService(
            ConfigurationService configService,
            IGameMetadataServiceFactory metadataServiceFactory,
            IGameRepository gameRepository,
            TitleCleanerService titleCleaner,
            DebugLogService? debugLog = null,
            ReviewItemService? reviewService = null,
            DuplicateGameMergeService? mergeService = null,
            DiscoveredGameRepository? discoveryRepo = null)
        {
            _configService = configService;
            _metadataServiceFactory = metadataServiceFactory;
            _gameRepository = gameRepository;
            _titleCleaner = titleCleaner;
            _debugLog = debugLog;
            _reviewService = reviewService;
            _mergeService = mergeService;
            _discoveryRepo = discoveryRepo;
        }

        public async Task<int> DiscoverOnlyAsync(string? overridePath = null, string? overridePlatform = null)
        {
            if (_discoveryRepo == null)
            {
                Log("[Discovery] No repository wired, cannot run discovery scan.", LogLevel.Warning);
                return 0;
            }
            // What a discovery scan adds are discoveries
            return await RunScanAsync(overridePath, overridePlatform, externalOnly: false, discoveryOnly: true);
        }

        public bool IsDiscoveryMode => _discoveryOnlyMode;

        // Temporary per-import override that wins over the per-platform setting. Per call, so an import beside
        // another or beside a scan keeps its own.
        private readonly System.Threading.AsyncLocal<string?> _metadataSourceOverride = new();

        // Library roots for content checks, read once per scan.
        private List<string>? _roots;
        private List<string> Roots => _roots ?? LibraryRoots(_configService.LoadMediaSettings());
        private List<string>? _walkStops;
        private List<string> WalkStops => _walkStops ?? WalkStopsOf(_configService.LoadMediaSettings());
        // The whole library checked once per scan, by game id
        private Dictionary<int, GameContent>? _libraryContent;

        // existingGames: the library, read once for a batch of imports, which keep it current as a scan does
        public async Task<bool> ImportDiscoveredAsync(DiscoveredGame discovered, string? metadataSourceOverride = null, List<Game>? existingGames = null)
        {
            if (discovered == null) return false;
            existingGames ??= await _gameRepository.GetAllLightAsync();
            var metadataService = _metadataServiceFactory.CreateService();

            _metadataSourceOverride.Value = string.IsNullOrEmpty(metadataSourceOverride) ? null : metadataSourceOverride.ToLowerInvariant();
            try
            {
                return await ProcessPotentialGame(
                    discovered.Title,
                    existingGames,
                    metadataService,
                    discovered.Path,
                    discovered.PlatformKey,
                    discovered.Serial,
                    discovered.ExecutablePath,
                    discovered.IsInstaller,
                    discovered.IsExternal,
                    discovered.Region,
                    discovered.Languages,
                    discovered.Revision);
            }
            finally
            {
                _metadataSourceOverride.Value = null;
                // The next import checks the library again; a running scan keeps its own check
                if (!IsScanning) _libraryContent = null;
            }
        }

        public void StopScan()
        {
            var cts = _scanCts;
            if (IsScanning && cts != null)
            {
                Log("Cancellation requested by user.");
                try { cts.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }

        public async Task CleanLibraryAsync()
        {
            Log("Cleaning library...");
            await _gameRepository.DeleteAllAsync();
            _gamesAddedCount = 0;
            _lastGameFound = null;
            Log("Library cleaned.");
        }

        public Task<int> ScanAsync(string? overridePath = null, string? overridePlatform = null) => RunScanAsync(overridePath, overridePlatform, externalOnly: false, discoveryOnly: false);

        // Only the Wine prefix, as an external library
        public Task<int> ScanExternalAsync() => RunScanAsync(null, null, externalOnly: true, discoveryOnly: false);

        public const string ScanRunningMessage = "A scan is already running. Wait for it to finish or stop it, then start the scan again.";

        private async Task<int> RunScanAsync(string? overridePath, string? overridePlatform, bool externalOnly, bool discoveryOnly)
        {
            // Taken before anything is awaited, so a second request finds the scan running and leaves its mode alone
            lock (_stateLock)
            {
                if (_isScanning || _scanHold != null)
                {
                    _nlog.Warn($"Scan skipped: {_scanHold ?? "Another scan is already in progress."}");
                    return 0;
                }
                _isScanning = true;
                _discoveryOnlyMode = discoveryOnly;
            }

            // Freed once: by the scan before it tells it finished, or here when it ends any other way. A second free could
            // release the slot of a scan that took it in between.
            var freed = false;
            void Free()
            {
                if (freed) return;
                freed = true;
                FreeScanSlot();
            }
            try
            {
                return await ScanClaimedAsync(overridePath, overridePlatform, externalOnly, Free);
            }
            finally
            {
                Free();
            }
        }

        // Last thing a scan does: its mode goes with it, and the next one may start
        private void FreeScanSlot()
        {
            _discoveryOnlyMode = false;
            _isScanning = false;
        }

        // Games stored as Released while their content was there (as versions up to 1.0.223 stored new ones) count as
        // downloaded. Only that: a loss is left to the scans. Takes the scan slot, null while a scan has it, and stops
        // like a scan (OperationCanceledException).
        public async Task<int?> PromotePresentGamesAsync()
        {
            var cts = new System.Threading.CancellationTokenSource();
            lock (_stateLock)
            {
                if (_isScanning || _scanHold != null)
                {
                    cts.Dispose();
                    return null;
                }
                _isScanning = true;
                _scanCts = cts;
                // The status shows this pass, not the counts of the last scan
                _gamesAddedCount = 0;
                _lastGameFound = null;
            }
            var ct = cts.Token;
            try
            {
                var games = (await _gameRepository.GetAllLightAsync()).Where(g => !string.IsNullOrEmpty(g.Path)).ToList();
                var promoted = 0;
                foreach (var (game, content) in CheckAll(games, LibraryRoots(_configService.LoadMediaSettings()), new List<string>()))
                {
                    ct.ThrowIfCancellationRequested();
                    if (content != GameContent.Present || !new Game { Status = game.Status, MissingSince = game.MissingSince }.ApplyContent(content, default)) continue;
                    if ((await _gameRepository.ApplyContentStateAsync(game.Id, GameContent.Present, DateTime.UtcNow, game.Path))?.Changed == true) promoted++;
                }
                return promoted;
            }
            finally
            {
                // An import meanwhile kept its check of the library, which this pass made stale
                _libraryContent = null;
                _scanCts?.Dispose();
                _scanCts = null;
                FreeScanSlot();
            }
        }

        // The platform heal on its own, in the scan slot like PromotePresentGamesAsync: null while a scan or another
        // heal has it, so a retry doesn't heal and merge the same rows twice at once
        public async Task<(int healed, int dupesDropped, int mergedDuplicates)?> HealPlatformsAsync()
        {
            var cts = new System.Threading.CancellationTokenSource();
            lock (_stateLock)
            {
                if (_isScanning || _scanHold != null)
                {
                    cts.Dispose();
                    return null;
                }
                _isScanning = true;
                _scanCts = cts;
                // The status shows this pass, not the counts of the last scan
                _gamesAddedCount = 0;
                _lastGameFound = null;
            }
            try
            {
                return await HealWrongPlatformsAsync(cts.Token);
            }
            finally
            {
                _libraryContent = null;
                _scanCts?.Dispose();
                _scanCts = null;
                FreeScanSlot();
            }
        }

        private async Task<int> ScanClaimedAsync(string? overridePath, string? overridePlatform, bool externalOnly, Action freeSlot)
        {
            var settings = _configService.LoadMediaSettings();
            // The settings page sends the library root itself, which is a full scan
            if (SamePath(overridePath, settings.FolderPath)) overridePath = null;
            var folderPath = externalOnly ? settings.WinePrefixPath : overridePath ?? settings.FolderPath;
            var platformKey = overridePlatform ?? (string.IsNullOrWhiteSpace(settings.Platform) ? "default" : settings.Platform);

            if (string.IsNullOrEmpty(folderPath) || !Directory.Exists(folderPath))
            {
                var skipMsg = $"Media scanner skip: Path not configured or doesn't exist: '{folderPath}'";
                if (folderPath != null && folderPath.StartsWith("smb://", StringComparison.OrdinalIgnoreCase))
                {
                    skipMsg = "The address starts with 'smb://'. This is a protocol, not a path. Please mount the drive in Finder and use the path in '/Volumes/'.";
                }
                _nlog.Warn(skipMsg);
                Log(skipMsg);
                freeSlot();
                return 0;
            }

            if (!_platformRules.TryGetValue(platformKey, out var rule))
            {
                _nlog.Warn($"Unknown platform '{platformKey}', defaulting to standard rules.");
                rule = _platformRules["default"];
            }

            // Auto-enable platforms based on existing folders
            if (!externalOnly) AutoEnablePlatformsFromFolders(folderPath);

            var logMsg = $"Starting scan. Platform: {platformKey}, FolderMode: {rule.IsFolderMode}, Path: {folderPath}";
            Log(logMsg);

            int gamesAdded = 0;
            var existingGames = await _gameRepository.GetAllLightAsync();
            var metadataService = _metadataServiceFactory.CreateService();

            OnScanStarted?.Invoke();
            _roots = LibraryRoots(settings);
            _walkStops = WalkStopsOf(settings);
            _libraryContent = null;
            _gamesAddedCount = 0;
            _lastGameFound = null;
            _filesScannedCount = 0;
            _currentScanDirectory = folderPath;
            _currentScanFile = null;
            _scanCts = new System.Threading.CancellationTokenSource();
            _debugLog?.StartScan();
            _debugLog?.UpdateScanProgress(currentPlatform: platformKey);

            try
            {
                if (externalOnly)
                {
                    Log($"Scanning Wine/Whisky External Path: {folderPath}");
                    gamesAdded = await ScanExternalLibraryAsync(folderPath, existingGames, metadataService, _scanCts.Token);
                    return gamesAdded;
                }

                // Auto-detect platform subfolders (e.g., /Library/3ds/, /Library/switch/, /Library/ps4/)
                var platformSubfolders = DetectPlatformSubfolders(folderPath);

                // If a specific platform was requested, filter to only that platform
                if (!string.IsNullOrEmpty(overridePlatform) && overridePlatform != "default" && platformSubfolders.Count > 0)
                {
                    platformSubfolders = platformSubfolders
                        .Where(p => p.Platform.MatchesFolderName(overridePlatform))
                        .ToList();
                    Log($"[PlatformFilter] Filtered to platform '{overridePlatform}': {platformSubfolders.Count} match(es)");
                }

                // If no platform subfolders detected, check if the root folder ITSELF is a platform
                // (e.g., user configured /media/gamecube as library root instead of /media)
                if (platformSubfolders.Count == 0 && platformKey == "default")
                {
                    var rootFolderName = new DirectoryInfo(folderPath).Name;
                    var rootPlatform = PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.MatchesFolderName(rootFolderName));
                    if (rootPlatform != null)
                    {
                        Log($"[AutoPlatform] Root folder '{rootFolderName}' IS platform '{rootPlatform.Name}'. Treating as single-platform scan.");
                        platformSubfolders.Add((folderPath, rootPlatform));
                    }
                }

                if (platformSubfolders.Count > 0)
                {
                    Log($"[AutoPlatform] Detected {platformSubfolders.Count} platform subfolder(s): {string.Join(", ", platformSubfolders.Select(p => p.Platform.FolderName))}");
                    
                    foreach (var (platformFolder, platform) in platformSubfolders)
                    {
                        _scanCts.Token.ThrowIfCancellationRequested();

                        try
                        {
                            var platformRule = ResolveRuleForPlatform(platform, rule);
                            Log($"[AutoPlatform] Scanning '{platformFolder}' as {platform.Name}...");
                            UpdateScanProgress(directory: platformFolder);
                            _debugLog?.UpdateScanProgress(currentPlatform: platform.Name);
                            
                            if (platformRule.IsFolderMode)
                            {
                                var folderAdded = await ScanFolderModeAsync(platformFolder, platformRule, existingGames, platform.FolderName, metadataService, _scanCts.Token);
                                gamesAdded += folderAdded;

                                // Always also scan loose files in the platform root.
                                // Many platforms (Xbox 360, Wii U, PS3) mix folder-based
                                // games with loose .iso/.wua files in the same directory.
                                if (!_scanCts.Token.IsCancellationRequested)
                                {
                                    var looseAdded = await ScanFileModeAsync(platformFolder, platformRule, existingGames, platform.FolderName, metadataService, _scanCts.Token);
                                    if (looseAdded > 0)
                                        Log($"[AutoPlatform] FileMode picked up {looseAdded} loose file(s) for '{platform.Name}'.");
                                    gamesAdded += looseAdded;
                                }
                            }
                            else
                            {
                                gamesAdded += await ScanFileModeAsync(platformFolder, platformRule, existingGames, platform.FolderName, metadataService, _scanCts.Token);
                            }

                            // Scan supplementary folders (Updates+DLCs, Patches+DLCs, etc.) and link content to existing games
                            await ScanSupplementaryFoldersAsync(platformFolder, platform.FolderName, platformRule, existingGames, _scanCts.Token);

                            // PC-style: Patches/DLC live inside the game folder, not next to it
                            await ScanInGameSupplementaryFoldersAsync(platformFolder, platform.FolderName, _scanCts.Token);

                            // Cleanup stale games (paths no longer on disk) and resync existing games' files
                            await CleanupAndResyncPlatformAsync(platformFolder, platform.FolderName, existingGames, _scanCts.Token);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            Log($"[AutoPlatform] Error scanning platform '{platform.Name}' at '{platformFolder}': {ex.Message}. Continuing with next platform.", LogLevel.Error);
                        }
                    }
                }
                else if (rule.IsFolderMode)
                {
                    gamesAdded = await ScanFolderModeAsync(folderPath, rule, existingGames, platformKey, metadataService, _scanCts.Token);

                    // Also scan loose files - same reason as the platform-subfolder path above.
                    if (!_scanCts.Token.IsCancellationRequested)
                    {
                        var looseAdded = await ScanFileModeAsync(folderPath, rule, existingGames, platformKey, metadataService, _scanCts.Token);
                        if (looseAdded > 0)
                            Log($"FileMode picked up {looseAdded} loose file(s) for '{platformKey}'.");
                        gamesAdded += looseAdded;
                    }

                    await CleanupAndResyncPlatformAsync(folderPath, platformKey, existingGames, _scanCts.Token);
                }
                else
                {
                    gamesAdded = await ScanFileModeAsync(folderPath, rule, existingGames, platformKey, metadataService, _scanCts.Token);
                    await CleanupAndResyncPlatformAsync(folderPath, platformKey, existingGames, _scanCts.Token);
                }

                // Wine/Whisky integration (external library, scanned separately if configured)
                var winePath = settings.WinePrefixPath;
                // Only scan external libraries if we are doing a FULL library scan (no override path)
                if (string.IsNullOrEmpty(overridePath) && !string.IsNullOrEmpty(winePath) && Directory.Exists(winePath))
                {
                    Log($"Scanning Wine/Whisky External Path: {winePath}");
                    var externalGames = await ScanExternalLibraryAsync(winePath, existingGames, metadataService, _scanCts.Token);
                    gamesAdded += externalGames;
                }

                // Full sweep runs only on full-library scans (the Missing/purge
                // pass depends on seeing every platform). Per-platform scans
                // still get a cheap heal pass so wrong PlatformId rows get
                // fixed without waiting for the next full scan.
                if (string.IsNullOrEmpty(overridePath))
                {
                    await GlobalOrphanSweepAsync(settings, _scanCts.Token);
                }
                else
                {
                    try { await HealWrongPlatformsAsync(_scanCts.Token); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { Log($"[Heal] skipped: {ex.Message}", LogLevel.Warning); }
                }
            }
            catch (OperationCanceledException)
            {
                Log("Scan was cancelled by user.");
            }
            catch (Exception ex)
            {
                Log($"Error during scan: {ex.Message}");
            }
            finally
            {
                _roots = null;
                _walkStops = null;
                _libraryContent = null;
                _currentScanDirectory = null;
                _currentScanFile = null;
                _scanCts?.Dispose();
                _scanCts = null;
                _gamesAddedCount = gamesAdded;
                _debugLog?.EndScan();
                Log($"Scan Finished/Stopped. Added: {gamesAdded}");
                // After the state above is torn down, so a scan starting now keeps its own
                freeSlot();
                try { OnScanFinished?.Invoke(gamesAdded); }
                catch (Exception ex) { Log($"A handler of the finished scan failed: {ex.Message}", LogLevel.Warning); }
            }

            return gamesAdded;
        }

        private async Task<int> ScanFolderModeAsync(string rootPath, PlatformRule rule, List<Game> existingGames, string platformKey, GameMetadataService metadataService, System.Threading.CancellationToken ct)
        {
            var candidates = new List<GameCandidate>();
            List<string> directories;
            try
            {
                directories = Directory.GetDirectories(rootPath).ToList();
            }
            catch (Exception ex)
            {
                Log($"Error accessing root path: {ex.Message}");
                return 0;
            }

            // Resolve platform ID once outside the loop
            int scanPlatformId = 0;
            var scanPlatDef = PlatformDefinitions.AllPlatforms.FirstOrDefault(
                p => p.MatchesFolderName(platformKey));
            if (scanPlatDef != null) scanPlatformId = scanPlatDef.Id;
            var byTitle = TitlesOn(existingGames, scanPlatformId);
            var pc = _pcPlatformKeys.Contains(platformKey);
            var inRoot = directories.Count;
            (string[], int[])? libraryPaths = null;

            for (var i = 0; i < directories.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var dir = directories[i];
                var folderName = Path.GetFileName(dir);
                if (IsBlacklistedFolder(new DirectoryInfo(dir))) continue;
                if (_supplementaryFolderNames.Contains(folderName))
                {
                    Log($"[Scanner] Skipping supplementary folder (will scan later): {folderName}");
                    continue;
                }

                try
                {
                    // A container holds games and is none itself. One of its folders that holds a game of the library,
                    // which the file scan finds in there, is no game either.
                    if (_containerNames.Contains(folderName))
                    {
                        directories.AddRange(Directory.GetDirectories(dir));
                        continue;
                    }
                    if (i >= inRoot && AnyOtherUnder(libraryPaths ??= SortedPaths(existingGames), 0, dir)) continue;

                    // Advanced Scanner Logic V2: Find the best executable in the folder structure. A console's is
                    // only looked for once the folder is no game's in the library.
                    var (bestExePath, isInstaller) = pc ? FindBestExecutable(dir, rule.Extensions, isExternal: false) : (null, false);

                    // For console folder-mode platforms the folder IS the game - no executable required.
                    // PC platforms still need an executable to avoid picking up random folders.
                    if (string.IsNullOrEmpty(bestExePath) && pc)
                        continue;

                    // Strip container extensions (.ps3, .ps4) before title cleaning
                    var (baseFolderName, _) = TitleCleanerService.StripContainerExtension(folderName);
                    var (region, langs, revision) = TitleCleanerService.ExtractFilenameMetadata(baseFolderName);
                    var (cleanName, serial) = _titleCleaner.CleanGameTitle(baseFolderName);
                    
                    // Same title on a different platform OR a different region is a separate game
                    var existingGame = HoldingGame(byTitle[cleanName], existingGames, dir, g => g.Title.Equals(cleanName, StringComparison.OrdinalIgnoreCase) &&
                        (scanPlatformId == 0 || g.PlatformId == scanPlatformId) &&
                        SameRegion(g.Region, region));
                    if (existingGame == null)
                    {
                        if (!pc) (bestExePath, isInstaller) = FindBestExecutable(dir, rule.Extensions, isExternal: false);
                        var candidate = new GameCandidate
                        {
                            Title = cleanName,
                            Path = dir,
                            PlatformKey = platformKey,
                            Serial = serial,
                            ExecutablePath = bestExePath,
                            IsInstaller = isInstaller,
                            Region = region,
                            Languages = langs,
                            Revision = revision
                        };
                        candidates.Add(candidate);
                    }
                    else if (SamePath(dir, existingGame.Path))
                    {
                        await SyncGameFilesFromDisk(existingGame.Id, dir);
                        Log($"Game already exists in DB (resynced files): {cleanName}");
                    }
                    else
                    {
                        // Its files are not the game's, whose own folder may be offline right now
                        Log($"[Scanner] '{existingGame.Title}' stays at {existingGame.Path}; {dir} is another copy of it");
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    Log($"[Scanner] Error processing folder '{folderName}': {ex.Message}. Continuing.", LogLevel.Warning);
                }
            }

            return await ProcessCandidatesBatchAsync(candidates, existingGames, metadataService, ct);
        }

        // Updated Helper for V2 Scanner
        // Returns: (Path to best executable, IsInstaller)
        private (string? Path, bool IsInstaller) FindBestExecutable(string folderPath, string[]? allowedExtensions, bool isExternal = false)
        {
            try
            {
                var root = new DirectoryInfo(folderPath);
                if (!root.Exists) return (null, false);

                var candidates = new List<(FileInfo File, int Score, bool IsInstaller)>();
                
                // Recursive search with depth limit (e.g. 3-4 levels) to avoid scanning too deep
                // And explicitly skipping blacklist folders
                var allFiles = GetFilesSafe(root, 0, isExternal ? 5 : 3); 

                foreach (var file in allFiles)
                {
                    // PlayStation dumps start with eboot.bin, but only the PS3 rule lists .bin
                    bool isEboot = file.Name.Equals("eboot.bin", StringComparison.OrdinalIgnoreCase) && allowedExtensions?.Contains(".exe") != true;
                    bool isAllowedByPlatform = isEboot || allowedExtensions?.Contains(file.Extension, StringComparer.OrdinalIgnoreCase) == true;
                    if (allowedExtensions != null && !isAllowedByPlatform) continue;
                    if (!isAllowedByPlatform && _globalBlacklist.Contains(file.Extension)) continue;

                    int score = 0;
                    bool isInstaller = IsMsi(file.Name);
                    string name = Path.GetFileNameWithoutExtension(file.Name).ToLowerInvariant();
                    if (string.IsNullOrEmpty(name)) name = file.Name.ToLowerInvariant(); // Support extensionless files (v0.4.2)
                    string folderName = file.Directory?.Name.ToLowerInvariant() ?? "";
                    
                    // --- SCORING RULES (v0.4.2 Winner Takes All) ---
                    
                    // 1. Blacklist Filtering
                    if (IsBlacklistedFile(file.Name, isExternal)) continue;

                    // 2. Name Match (+100)
                    var rootFolderName = root.Name.ToLowerInvariant();
                    if (name == rootFolderName) score += 100;
                    else if (name.Replace(" ", "").Replace("-", "") == rootFolderName.Replace(" ", "").Replace("-", "")) score += 90;
                    else if (rootFolderName.Contains(name) && name.Length > 4) score += 30;

                    // 3. Priority Names (+50)
                    if (file.Name.Equals("AppRun", StringComparison.OrdinalIgnoreCase) || 
                        file.Name.Equals("Start.sh", StringComparison.OrdinalIgnoreCase))
                    {
                        score += 50;
                    }
                    if (isEboot) score += 150;

                    // 4. Installer/Config Penalty (-50)
                    if (name.Contains("launch") || name.Contains("settings") || name.Contains("server") || 
                        name.Contains("config") || name.Contains("setup") || name.Contains("install"))
                    {
                        score -= 50;
                        if (name.Contains("setup") || name.Contains("install")) isInstaller = true;
                    }

                    // 5. Folder Location Bonus
                    if (folderName == "binaries" || folderName == "win64" || folderName == "release" || folderName == "shipping" || folderName == "retail") score += 25;
                    
                    // 6. Native Linux executable bonus (on Linux systems)
                    if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Linux) && string.IsNullOrEmpty(file.Extension))
                    {
                        score += 10;
                    }
                    
                    candidates.Add((file, score, isInstaller));
                }

                var games = WithoutExtras(candidates.Select(c => c.File.FullName).ToList()).ToHashSet();
                candidates.RemoveAll(c => !games.Contains(c.File.FullName));

                if (!candidates.Any()) return (null, false);

                // 7. Largest File Bonus (+20)
                var largestFile = candidates.OrderByDescending(x => x.File.Length).FirstOrDefault();
                for (int i = 0; i < candidates.Count; i++)
                {
                    if (candidates[i].File.FullName == largestFile.File.FullName)
                    {
                        candidates[i] = (candidates[i].File, candidates[i].Score + 20, candidates[i].IsInstaller);
                    }
                }

                // Final Selection
                var winner = candidates.OrderByDescending(x => x.Score).FirstOrDefault();
                
                // --- Linux Executable Intelligence (v0.4.4) ---
                if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Linux) && 
                    winner.File != null && string.IsNullOrEmpty(winner.File.Extension))
                {
                    if (!IsExecutableBinary(winner.File.FullName))
                    {
                        Log($"[Scanner] Skipping non-binary Linux candidate: {winner.File.Name}");
                        return (null, false);
                    }
                }

                return (winner.File.FullName, winner.IsInstaller);
            }
            catch (Exception ex)
            {
                Log($"Error discovering executable in {folderPath}: {ex.Message}");
                return (null, false);
            }
        }

        // null and empty count as the same region bucket
        private static bool SameRegion(string? a, string? b)
        {
            var x = string.IsNullOrWhiteSpace(a) ? string.Empty : a.Trim();
            var y = string.IsNullOrWhiteSpace(b) ? string.Empty : b.Trim();
            return x.Equals(y, StringComparison.OrdinalIgnoreCase);
        }

        private static string RegionKey(string? r) => string.IsNullOrWhiteSpace(r) ? string.Empty : r.Trim().ToLowerInvariant();

        private List<FileInfo> GetFilesSafe(DirectoryInfo root, int currentDepth, int maxDepth)
        {
            var results = new List<FileInfo>();
            
            // Intelligence: If we are in a "Bridge" folder (common, SteamApps), reset depth to allow finding games inside
            if (root.Name.Equals("common", StringComparison.OrdinalIgnoreCase) || root.Name.Equals("SteamApps", StringComparison.OrdinalIgnoreCase))
            {
                maxDepth += 2; // Allow 2 more levels for Steam nested games
            }

            if (currentDepth > maxDepth) return results;

            // skip blacklist + supplementary folders so patch.exe never wins as main exe
            if (root.Name.StartsWith(".")
                || _folderBlacklist.Contains(root.Name)
                || _supplementaryFolderNames.Contains(root.Name)
                || IsMetadataSubfolder(root.Name))
            {
                return results;
            }

            try
            {
                results.AddRange(root.GetFiles().OrderBy(f => f.FullName, StringComparer.Ordinal));
                foreach (var dir in root.GetDirectories().OrderBy(d => d.FullName, StringComparer.Ordinal))
                {
                    results.AddRange(GetFilesSafe(dir, currentDepth + 1, maxDepth));
                }
            }
            catch { } // Ignore permission errors

            return results;
        }

        private async Task<int> ScanFileModeAsync(string rootPath, PlatformRule rule, List<Game> existingGames, string platformKey, GameMetadataService metadataService, System.Threading.CancellationToken ct)
        {
            var candidates = new List<GameCandidate>();
            var extensionsToUse = platformKey == "default" ? _allExtensions : rule.Extensions;
            Log($"Scanning (Fast FileMode) Root: {rootPath}. Valid Extensions: {(extensionsToUse != null ? string.Join(", ", extensionsToUse) : "ALL")}");

            // Resolve platform ID once for dedup checks
            int fileScanPlatformId = 0;
            var fileScanPlatDef = PlatformDefinitions.AllPlatforms.FirstOrDefault(
                p => p.MatchesFolderName(platformKey));
            if (fileScanPlatDef != null) fileScanPlatformId = fileScanPlatDef.Id;

            try
            {
                var validFilesByFolder = new Dictionary<string, List<string>>();

                // recurse for rom dirs, root only for folder-mode so patches inside a game stay attached
                int maxDepth = rule.IsFolderMode ? 0 : 4;
                DiscoverFilesHierarchical(new DirectoryInfo(rootPath), extensionsToUse, validFilesByFolder, ct, 0, maxDepth, rule.IsFolderMode);

                Log($"[FileMode] Discovery phase finished. Found {validFilesByFolder.Count} candidate folders items. Applying clustering...");

                var byTitle = TitlesOn(existingGames, fileScanPlatformId);
                var gamesByPath = _gamePaths.GetValue(existingGames, games => new GamePaths(games));
                // A library root or a platform folder is no game's folder: what lies loose in it is a game by its name
                var rootIsShared = Roots.Any(r => SamePath(r, rootPath))
                    || PlatformDefinitions.AllPlatforms.Any(p => p.MatchesFolderName(new DirectoryInfo(rootPath).Name));
                // Each folder is read once for the same-stem files of all the disc images in it
                var listings = new Dictionary<string, ILookup<string, string>>(StringComparer.Ordinal);
                foreach (var folderEntry in validFilesByFolder)
                {
                    ct.ThrowIfCancellationRequested();
                    var folderPath = folderEntry.Key;
                    var filePaths = folderEntry.Value;

                    var folderName = new DirectoryInfo(folderPath).Name;
                    bool isContainer = _containerNames.Contains(folderName);
                    bool isConsole = platformKey != "pc_windows" && platformKey != "pc" && platformKey != "windows" 
                                     && platformKey != "macos" && platformKey != "macintosh" 
                                     && platformKey != "dos" && platformKey != "linux" && platformKey != "default";

                    // Skip clustering for specific extensions (ROMs, ISOs, PKG, etc.)
                    // Check if ANY file in the folder has an extension that skips clustering
                    bool hasNoClusterExtension = filePaths.Any(f => _noClusterExtensions.Contains(Path.GetExtension(f)));

                    // LOGIC SWITCH: If it's a container, a console platform, a shared root, or has "No-Cluster" extensions, DO NOT cluster.
                    if (isContainer || isConsole || hasNoClusterExtension || (rootIsShared && SamePath(folderPath, rootPath)))
                    {
                        // Pair multi-file ROMs (cue+bin, gdi+bins, m3u+cues,
                        // identical-stem siblings) into one candidate.
                        var orderedPaths = filePaths
                            .OrderBy(f => Path.GetExtension(f).ToLowerInvariant() switch
                            {
                                ".m3u" => 0,
                                ".cue" => 1,
                                ".gdi" => 2,
                                _ => IsArchive(f) ? 5 : IsMsi(f) ? 4 : 3
                            })
                            .ToList();
                        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var byStem = orderedPaths.ToLookup(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase);
                        var folderTitle = _titleCleaner.CleanGameTitle(folderName).Title;
                        var images = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                        foreach (var filePath in orderedPaths)
                        {
                            if (claimed.Contains(filePath)) continue;

                            var fileSet = FileSetResolver.Resolve(filePath, listings);
                            var members = fileSet.AllFiles.Select(m => Path.GetFullPath(m)).ToList();

                            // Catches formats FileSetResolver doesn't model
                            // (.iso+.mds, .ccd+.img+.sub) by exact stem match.
                            var stem = Path.GetFileNameWithoutExtension(filePath);
                            if (!string.IsNullOrEmpty(stem)) members.AddRange(byStem[stem]);
                            claimed.UnionWith(members);

                            var rawFileName = FileSetResolver.WithoutPart(stem);
                            if (string.IsNullOrEmpty(rawFileName)) rawFileName = Path.GetFileName(filePath);

                            var (fileRegion, fileLangs, fileRevision) = TitleCleanerService.ExtractFilenameMetadata(rawFileName);
                            var (cleanTitle, serial) = _titleCleaner.CleanGameTitle(rawFileName);
                            if (cleanTitle.Length == 0) cleanTitle = rawFileName; // "setup.exe"

                            // When all images in a folder have the folder's title, it belongs to that game, and an archive
                            // with another title is an extra of it (manual, patch). This never applies to a platform folder.
                            if (!IsArchive(filePath)) images.Add(cleanTitle);
                            else if (images.Count == 1 && images.Contains(folderTitle) && !images.Contains(cleanTitle) && !SamePath(folderPath, rootPath))
                            {
                                Log($"[Scanner] Skipping '{filePath}': an extra in the folder of '{folderTitle}'");
                                continue;
                            }

                            // A game in the library that has one of the files keeps it
                            var gamePath = members.FirstOrDefault(m => gamesByPath.At(m) != null) ?? filePath;

                            if (HoldingGame(byTitle[cleanTitle], existingGames, gamePath, g => g.Title.Equals(cleanTitle, StringComparison.OrdinalIgnoreCase) &&
                                (fileScanPlatformId == 0 || g.PlatformId == fileScanPlatformId) &&
                                SameRegion(g.Region, fileRegion), members) == null)
                            {
                                var candidate = new GameCandidate 
                                { 
                                    Title = cleanTitle, 
                                    Path = gamePath,
                                    PlatformKey = platformKey == "default" ? _titleCleaner.GetPlatformFromExtension(Path.GetExtension(filePath)) : platformKey, 
                                    Serial = serial,
                                    ExecutablePath = gamePath,
                                    IsInstaller = !isConsole && (IsMsi(filePath) || stem.Contains("setup", StringComparison.OrdinalIgnoreCase) || stem.Contains("install", StringComparison.OrdinalIgnoreCase)),
                                    Region = fileRegion,
                                    Languages = fileLangs,
                                    Revision = fileRevision,
                                    Files = members
                                };

                                // Ambiguity Resolution for ISO/BIN/PKG in console mode too
                                if (candidate.PlatformKey == "default" || candidate.PlatformKey == "ps4")
                                {
                                    var refined = _titleCleaner.ResolvePlatformFromSerial(serial ?? "");
                                    if (refined != "default") candidate.PlatformKey = refined;
                                }

                                candidates.Add(candidate);
                            }
                        }
                        continue;
                    }

                    // PC/Desktop Logic: Only apply clustering if we have executable scripts/binaries
                    // Otherwise treat them as one-file-one-game if they are unique enough (or let the filter handle it)
                    var (bestExePath, isInstaller) = FindBestExecutableInList(folderPath, filePaths);

                    if (!string.IsNullOrEmpty(bestExePath))
                    {
                        var rawFileName = Path.GetFileNameWithoutExtension(bestExePath);
                        if (string.IsNullOrEmpty(rawFileName)) rawFileName = Path.GetFileName(bestExePath);
                        
                        var dirInfo = new DirectoryInfo(folderPath);
                        var rawFolderName = dirInfo.Name;

                        // Intelligence: If folder name is generic (e.g. "bin", "x64", "x64.gog"), climb up
                        var genericFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) 
                        { 
                            "bin", "binaries", "data", "system", "system32", "x64", "x86", "win64", "win32", 
                            "release", "retail", "debug", "shipping", "gog", "game", "games"
                        };

                        if ((genericFolders.Contains(rawFolderName) || rawFolderName.EndsWith(".gog", StringComparison.OrdinalIgnoreCase)) && dirInfo.Parent != null)
                        {
                            // Check if parent is also generic (could happen in nested structures like bin/x64)
                             if (genericFolders.Contains(dirInfo.Parent.Name))
                             {
                                 if (dirInfo.Parent.Parent != null) rawFolderName = dirInfo.Parent.Parent.Name;
                             }
                             else
                             {
                                 rawFolderName = dirInfo.Parent.Name;
                             }
                        }
                        
                        // Clean both to compare their "quality"
                        var (cleanFile, _) = _titleCleaner.CleanGameTitle(rawFileName);
                        var (cleanFolder, _) = _titleCleaner.CleanGameTitle(rawFolderName);

                        // Selection Heuristic
                        bool isGenericFile = rawFileName.Equals("setup", StringComparison.OrdinalIgnoreCase) || 
                                             rawFileName.Equals("install", StringComparison.OrdinalIgnoreCase) || 
                                             rawFileName.Equals("game", StringComparison.OrdinalIgnoreCase);

                        string selectedName;
                        string source;

                        if (isGenericFile)
                        {
                            selectedName = cleanFolder;
                            source = "Folder (Generic File)";
                        }
                        else if (cleanFolder.Equals(cleanFile, StringComparison.OrdinalIgnoreCase))
                        {
                            selectedName = cleanFolder;
                            source = "Folder (Exact Match)";
                        }
                        else if (cleanFolder.Contains(cleanFile, StringComparison.OrdinalIgnoreCase) && !_noiseWords.Any(nw => cleanFolder.Contains(nw, StringComparison.OrdinalIgnoreCase)))
                        {
                            selectedName = cleanFolder;
                            source = "Folder (Subset Match)";
                        }
                        else if (cleanFile.Contains(cleanFolder, StringComparison.OrdinalIgnoreCase))
                        {
                            // If filename contains folder name, usually filename has MORE noise (e.g. "Streets of Rage 4 g" vs "Streets of Rage 4")
                            // Prefer folder if it's cleaner/shorter
                            if (cleanFile.Length > cleanFolder.Length + 3)
                            {
                                selectedName = cleanFolder;
                                source = "Folder (Cleaner Substring)";
                            }
                            else
                            {
                                selectedName = cleanFile;
                                source = "Filename (Subset Match)";
                            }
                        }
                        else if (cleanFolder.Length > 3 && cleanFile.StartsWith(cleanFolder, StringComparison.OrdinalIgnoreCase))
                        {
                            selectedName = cleanFolder;
                            source = "Folder (Cleaner Prefix)";
                        }
                        else if (cleanFile.Length > 3 && cleanFolder.StartsWith(cleanFile, StringComparison.OrdinalIgnoreCase))
                        {
                            selectedName = cleanFile;
                            source = "Filename (Cleaner Prefix)";
                        }
                        else
                        {
                            selectedName = cleanFolder.Length > 0 ? cleanFolder : cleanFile;
                            source = cleanFolder.Length > 0 ? "Folder (Context Default)" : "Filename (Fallback)";
                        }

                        var finalTitle = selectedName;
                        var (_, serial) = _titleCleaner.CleanGameTitle(rawFileName); 
                        
                        Log($"[Scanner] Title Resolution: File('{cleanFile}') vs Folder('{cleanFolder}') -> Selected: '{finalTitle}' (Source: {source})");

                        if (!byTitle[finalTitle].Any(g => g.Title.Equals(finalTitle, StringComparison.OrdinalIgnoreCase) &&
                            (fileScanPlatformId == 0 || g.PlatformId == fileScanPlatformId)))
                        {
                            string finalPlatformKey = platformKey;
                            if (platformKey == "default") 
                            {
                                finalPlatformKey = _titleCleaner.GetPlatformFromExtension(Path.GetExtension(bestExePath));
                                
                                if (finalPlatformKey == "default" || finalPlatformKey == "ps4")
                                {
                                    var refined = _titleCleaner.ResolvePlatformFromSerial(serial ?? "");
                                    if (refined != "default") finalPlatformKey = refined;
                                }
                            }

                            var (clusterRegion, clusterLangs, clusterRevision) = TitleCleanerService.ExtractFilenameMetadata(rawFolderName);
                            candidates.Add(new GameCandidate 
                            { 
                                Title = finalTitle, 
                                Path = folderPath,
                                PlatformKey = finalPlatformKey, 
                                Serial = serial,
                                ExecutablePath = bestExePath,
                                IsInstaller = isInstaller,
                                Region = clusterRegion,
                                Languages = clusterLangs,
                                Revision = clusterRevision
                            });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"Error during Fast FileMode scan: {ex.Message}");
            }

            return await ProcessCandidatesBatchAsync(candidates, existingGames, metadataService, ct);
        }

        private void DiscoverFilesHierarchical(DirectoryInfo root, string[]? allowedExtensions, Dictionary<string, List<string>> results, System.Threading.CancellationToken ct, int currentDepth, int maxDepth, bool foldersAreGames)
        {
            ct.ThrowIfCancellationRequested();

            if (!root.Exists) return;

            bool isContainer = _containerNames.Contains(root.Name);

            // Intelligence: If we are in a "Bridge" (Container) folder, allow deeper scan. Where folders are games,
            // the folder scan takes those in it, and only its loose files are left.
            if (isContainer)
            {
                maxDepth = foldersAreGames ? currentDepth : maxDepth + 2;
            }

            if (currentDepth > maxDepth) return;

            if (currentDepth > 0 && (IsBlacklistedFolder(root) || IsMetadataSubfolder(root.Name))) return;
            if (_supplementaryFolderNames.Contains(root.Name)) return;

            try
            {
                // If it's a container, we still look for files (e.g., ROMs in 'Juegos')
                // but we give them a chance to be clustered differently.
                // Sort by full path so rescans pick the same primary file.
                var files = root.EnumerateFiles().OrderBy(f => f.FullName, StringComparer.Ordinal);
                foreach (var file in files)
                {
                    if (IsBlacklistedFile(file.Name, isExternal: false)) continue;

                    if (IsValidFile(file.FullName, allowedExtensions))
                    {
                        if (!results.ContainsKey(root.FullName))
                            results[root.FullName] = new List<string>();

                        results[root.FullName].Add(file.FullName);
                    }
                }

                foreach (var subDir in root.EnumerateDirectories().OrderBy(d => d.FullName, StringComparer.Ordinal))
                {
                    // PS3 dump folder marker
                    if (subDir.Name.Equals("PS3_GAME", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!results.ContainsKey(root.FullName))
                            results[root.FullName] = new List<string>();

                        if (!results[root.FullName].Contains(subDir.FullName))
                            results[root.FullName].Add(subDir.FullName);

                        continue;
                    }

                    // folder is the game (e.g. Game.psvita), don't dig in
                    if (TitleCleanerService.IsContainerExtension(Path.GetExtension(subDir.Name)))
                        continue;

                    DiscoverFilesHierarchical(subDir, allowedExtensions, results, ct, currentDepth + 1, maxDepth, foldersAreGames);
                }
            }
            catch { /* Skip permission errors */ }
        }

        // New Helper for clustering in File Mode
        private (string? Path, bool IsInstaller) FindBestExecutableInList(string folderPath, List<string> filePaths)
        {
            var candidates = new List<(string FilePath, int Score, bool IsInstaller)>();
            var root = new DirectoryInfo(folderPath);

            foreach (var filePath in WithoutExtras(filePaths))
            {
                var file = new FileInfo(filePath);
                int score = 0;
                bool isInstaller = IsMsi(filePath);
                string name = Path.GetFileNameWithoutExtension(file.Name).ToLowerInvariant();
                if (string.IsNullOrEmpty(name)) name = file.Name.ToLowerInvariant();
                
                // Scoring (Same logic as FindBestExecutable but for a specific list)
                var rootFolderName = root.Name.ToLowerInvariant();
                if (name == rootFolderName) score += 100;
                else if (name.Replace(" ", "").Replace("-", "") == rootFolderName.Replace(" ", "").Replace("-", "")) score += 90;
                else if (rootFolderName.Contains(name) && name.Length > 4) score += 30;

                if (file.Name.Equals("AppRun", StringComparison.OrdinalIgnoreCase) || 
                    file.Name.Equals("Start.sh", StringComparison.OrdinalIgnoreCase)) score += 50;

                if (name.Contains("launch") || name.Contains("settings") || name.Contains("server") || 
                    name.Contains("config") || name.Contains("setup") || name.Contains("install"))
                {
                    score -= 50;
                    if (name.Contains("setup") || name.Contains("install")) isInstaller = true;
                }

                candidates.Add((filePath, score, isInstaller));
            }

            if (!candidates.Any()) return (null, false);

            // Only cluster if we found typical PC executables/scripts
            // If we only have data files or other extensions, the selection might be weaker
            var winner = candidates.OrderByDescending(c => c.Score).First();
            
            // Check if winner extension is PC-specific for clustering
            var winnerExt = Path.GetExtension(winner.FilePath).ToLowerInvariant();
            bool isPcExec = winnerExt == ".exe" || winnerExt == ".bat" || winnerExt == ".sh" || string.IsNullOrEmpty(winnerExt);
            
            if (!isPcExec)
            {
                // If the "best" file isn't an executable, we might be mis-clustering.
                // FindBestExecutableInList is only called if clustering is allowed.
                // We already filtered No-Cluster extensions in ScanFileModeAsync.
            }

            // Tie-break with size if scores are equal
            var topScorers = candidates.Where(c => c.Score == winner.Score).ToList();
            if (topScorers.Count > 1)
            {
                 winner = topScorers.OrderByDescending(c => new FileInfo(c.FilePath).Length).First();
            }

            return (winner.FilePath, winner.IsInstaller);
        }

        private async Task<int> ScanExternalLibraryAsync(string rootPath, List<Game> existingGames, GameMetadataService metadataService, System.Threading.CancellationToken ct)
        {
            var candidates = new List<GameCandidate>();
            Log($"Starting Hierarchical External Scan: {rootPath}");
            
            await ScanDirectoryHierarchicalAsync(new DirectoryInfo(rootPath), candidates, existingGames, ct);
            
            return await ProcessCandidatesBatchAsync(candidates, existingGames, metadataService, ct);
        }

        private async Task ScanDirectoryHierarchicalAsync(DirectoryInfo dir, List<GameCandidate> candidates, List<Game> existingGames, System.Threading.CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            if (!dir.Exists || IsBlacklistedFolder(dir)) return;
            if (IsMetadataSubfolder(dir.Name)) return;

            // 1. Is this folder a game candidate?
            // Criteria: Not generic AND has a "local" executable.
            bool isGeneric = IsGenericFolderName(dir.Name);
            
            if (!isGeneric)
            {
                // We use FindBestExecutable with depth 5 for external libraries, 
                // but we check if the found EXE actually "belongs" to this folder level.
                var (bestExe, isInstaller) = FindBestExecutable(dir.FullName, new[] { ".exe" }, isExternal: true);

                if (!string.IsNullOrEmpty(bestExe))
                {
                    // Logic: If the EXE is found deep inside another NON-GENERIC folder, 
                    // then this current folder is just a container, and we should recurse.
                    if (IsExeBelongingToFolder(dir.FullName, bestExe))
                    {
                        var folderName = dir.Name;
                        var (cleanName, serial) = _titleCleaner.CleanGameTitle(folderName);

                        if (!IsBlacklistedTitle(cleanName))
                        {
                            bool alreadyInLibrary = existingGames.Any(g => g.Title.Equals(cleanName, StringComparison.OrdinalIgnoreCase));
                            bool alreadyInBatch = candidates.Any(c => c.Title.Equals(cleanName, StringComparison.OrdinalIgnoreCase));

                            if (!alreadyInLibrary && !alreadyInBatch)
                            {
                                candidates.Add(new GameCandidate
                                {
                                    Title = cleanName,
                                    Path = dir.FullName,
                                    ExecutablePath = bestExe,
                                    IsInstaller = isInstaller,
                                    IsExternal = true,
                                    PlatformKey = "pc_windows",
                                    Serial = serial
                                });
                                
                                Log($"[ExternalScan] Identified new game at: {dir.FullName} -> {cleanName}. Following subdirectories skipped.");
                            }
                            else
                            {
                                Log($"[ExternalScan] Folder {dir.FullName} identified as existing game '{cleanName}'. Skipping subdirectories.");
                            }

                            return; // STOP recursion here because this folder IS a game
                        }
                    }
                }
            }

            // 2. Otherwise (generic folder or no local EXE), continue searching subdirectories
            try
            {
                foreach (var subDir in dir.GetDirectories())
                {
                    await ScanDirectoryHierarchicalAsync(subDir, candidates, existingGames, ct);
                }
            }
            catch (Exception ex)
            {
                Log($"Error accessing subdirectories of {dir.FullName}: {ex.Message}");
            }
        }

        private bool IsExeBelongingToFolder(string folderPath, string exePath)
        {
            var relative = Path.GetRelativePath(folderPath, exePath);
            var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            
            // If it's more than 3 levels deep, it's likely a sub-game or too nested to be "the" game of this folder.
            if (parts.Length > 4) return false; 
            
            // If any folder in the path between current folder and EXE is NOT generic,
            // then the EXE probably belongs to that sub-folder instead.
            for (int i = 0; i < parts.Length - 1; i++)
            {
                if (!IsGenericFolderName(parts[i])) return false;
            }
            
            return true;
        }

        private bool IsGenericFolderName(string name)
        {
            var generics = new[] 
            { 
                "Ship", "Shipping", "Retail", "Binaries", "x64", "x86", "Win64", "Win32", "Release", 
                "drive_c", "Program Files", "Program Files (x86)", "Users", "Games", "Juegos", "My Games", "Mis Juegos",
                "FitGirl", "FitGirl Repack", "DODI", "DODI Repack", "KaOs", "ElAmigos", "Repack", "Bottles", "drive_c/Games",
                "GOG Games", "Epic Games", "SteamLibrary", "common", "Games_Installed", "Installer",
                "windows", "system32", "syswow64", "Microsoft.NET", "Internet Explorer", "Windows NT"
            };
            return generics.Any(g => name.Equals(g, StringComparison.OrdinalIgnoreCase) || name.Contains(g, StringComparison.OrdinalIgnoreCase));
        }
        
        public static bool IsBlacklistedFile(string fileName, bool isExternal)
        {
            if (string.IsNullOrEmpty(fileName)) return false;

            // 1. Exact Filename Blacklist
            if (_filenameBlacklist.Contains(fileName) || IsBios(fileName)) return true;

            // 2. Keyword Blacklist
            if (_junkNameParts.IsMatch(fileName) || _junkWords.IsMatch(_camelCase.Replace(fileName, " "))) return true;

            return IsUpdateOrDlc(fileName);
        }

        internal static bool IsUpdateOrDlc(string fileName)
        {
            var titleId = _switchTitleId.Match(fileName);
            if (titleId.Success) return (Convert.ToInt32(titleId.Groups[1].Value, 16) & 0x1FFF) != 0;
            return TitleCleanerService.ReadContentMarkers(fileName, _updateMarker.Match(fileName), _dlcMarker).Type != "Main";
        }

        private bool IsMetadataSubfolder(string name)
        {
            var metadataFolders = new[] { "artworks", "soundtrack", "avatars", "manual", "wallpapers", "Goodies",            "Common", "Prerequisites", "Support", "Redist", "DirectX", "DotNet", "VCRedist", "PhysX",
            "Windows Media Player", "MD5", "z:"
        };
    return metadataFolders.Any(f => name.EndsWith(f, StringComparison.OrdinalIgnoreCase) || name.Contains(f, StringComparison.OrdinalIgnoreCase));
        }

        private bool IsBlacklistedTitle(string title)
        {
             var block = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { 
                 "Windows", "Program Files", "Program Files (x86)", "Common Files", "Users", 
                 "drive_c", "dosdevices", "Binaries", "Win64", "Win32", "Common", "Engine", "Content",
                 "System32", "syswow64", "Microsoft.NET", "Accessories", "Command",
                 "x64", "x86", "Windows Media Player"
             };
             return block.Contains(title) || _folderBlacklist.Contains(title) || IsMetadataSubfolder(title) || Regex.IsMatch(title, @"^\d+$");
        }

        private bool IsBlacklistedFolder(DirectoryInfo dir)
        {
             return _folderBlacklist.Contains(dir.Name) || dir.Name.StartsWith(".") || _steamFolders.IsMatch(dir.Name);
        }

        internal TimeSpan BatchDelay = TimeSpan.FromMilliseconds(500);

        private async Task<int> ProcessCandidatesBatchAsync(List<GameCandidate> candidates, List<Game> existingGames, GameMetadataService metadataService, System.Threading.CancellationToken ct)
        {
            int added = 0;
            const int batchSize = 20;

            Log($"Processing {candidates.Count} candidates in batches of {batchSize}...");
            ILookup<string, Game>? gamesByPath = null;
            List<string>? stops = null;
            // A discovery scan leaves the library as it is
            HashSet<string>? libraryPaths = null;
            ILookup<string, Game>? libraryTitles = null;
            // Each folder is read once for the file sets of all the candidates in it
            var listings = new Dictionary<string, ILookup<string, string>>(StringComparer.Ordinal);

            for (int i = 0; i < candidates.Count; i += batchSize)
            {
                ct.ThrowIfCancellationRequested();
                var batch = candidates.Skip(i).Take(batchSize).ToList();
                // The delay spares the metadata providers, so it follows only a batch that may have asked them
                var lookedUp = false;

                foreach (var candidate in batch)
                {
                    ct.ThrowIfCancellationRequested();

                    try
                    {
                        // Another region or a disc in the folder of a game of its title is part of that game; its files are
                        // synced with it. Anything else there may still be a game of its own.
                        gamesByPath ??= GamesByPath(existingGames);
                        stops ??= WalkStops;
                        if (FolderOwner(candidate.Path, dir => gamesByPath[dir].FirstOrDefault(), stops) is { } owner && owner.Title.Equals(candidate.Title, StringComparison.OrdinalIgnoreCase))
                        {
                            Log($"[Scanner] Skipping '{candidate.Path}': it lies in the folder of '{owner.Title}' in the library");
                            continue;
                        }

                        // Re-evaluate executable for Folder candidates (Lazy evaluation)
                        string? exePath = candidate.ExecutablePath;
                        bool isInstaller = candidate.IsInstaller;

                        // If it's a folder (no extension) AND no explicit exe path set, try to find it
                        if (string.IsNullOrEmpty(exePath) && Directory.Exists(candidate.Path) && !File.Exists(candidate.Path))
                        {
                             // Folder Mode: Find best exe
                             var result = FindBestExecutable(candidate.Path, null, candidate.IsExternal); // Pass null for exts or assume defaults
                             exePath = result.Path;
                             isInstaller = result.IsInstaller;
                        }
                        else if (string.IsNullOrEmpty(exePath))
                        {
                            // File Mode: Path isExe
                            exePath = candidate.Path;
                            string fileName = Path.GetFileName(exePath);
                            var name = Path.GetFileNameWithoutExtension(exePath);
                            
                            // Check if file is blacklisted in File Mode (re-check with context if needed)
                            if (IsBlacklistedFile(fileName, candidate.IsExternal)) continue;

                            isInstaller = name.StartsWith("setup", StringComparison.OrdinalIgnoreCase) || name.StartsWith("install", StringComparison.OrdinalIgnoreCase);
                        }

                        // Safety gate: route ambiguous candidates to review instead of auto-adding
                        if (_reviewService != null && candidate.PlatformKey == "default" && string.IsNullOrEmpty(candidate.Serial))
                        {
                            var reviewItem = new ReviewItem
                            {
                                FilePaths = new List<string> { candidate.Path },
                                DetectedPlatformKey = candidate.PlatformKey,
                                DetectedTitle = candidate.Title,
                                DiskName = Path.GetFileName(candidate.Path),
                                Region = candidate.Region,
                                Serial = candidate.Serial,
                                Reason = ReviewReason.PlatformAmbiguous,
                                ReasonDetail = $"Platform could not be determined for '{candidate.Title}'. File: {candidate.Path}"
                            };
                            _reviewService.Add(reviewItem);
                            Log($"[Scanner] Routed to review (ambiguous platform): '{candidate.Title}' at {candidate.Path}");
                            continue;
                        }

                        if (_discoveryOnlyMode && _discoveryRepo != null)
                        {
                            // skip anything already in the library (same path, or same title+platform).
                            // also skip what the user has already seen in the discovery pool so we
                            // do not spam them on repeat scans.
                            int? platId = null;
                            if (!string.IsNullOrEmpty(candidate.PlatformKey))
                            {
                                var plat = PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.MatchesFolderName(candidate.PlatformKey));
                                if (plat != null) platId = plat.Id;
                            }

                            libraryPaths ??= existingGames.Where(g => !string.IsNullOrEmpty(g.Path)).Select(g => g.Path!).ToHashSet(StringComparer.OrdinalIgnoreCase);
                            libraryTitles ??= existingGames.Where(g => !string.IsNullOrEmpty(g.Title)).ToLookup(g => g.Title, StringComparer.OrdinalIgnoreCase);
                            var alreadyInLibrary = libraryPaths.Contains(candidate.Path)
                                || libraryTitles[candidate.Title].Any(g => g.PlatformId == (platId ?? 0));
                            if (alreadyInLibrary)
                            {
                                continue;
                            }

                            if (await _discoveryRepo.ExistsByPathAsync(candidate.Path))
                            {
                                continue;
                            }

                            await _discoveryRepo.AddAsync(new DiscoveredGame
                            {
                                Title = candidate.Title,
                                Path = candidate.Path,
                                PlatformKey = candidate.PlatformKey,
                                PlatformId = platId,
                                Serial = candidate.Serial,
                                ExecutablePath = exePath,
                                IsExternal = candidate.IsExternal,
                                IsInstaller = isInstaller,
                                Region = candidate.Region,
                                Languages = candidate.Languages,
                                Revision = candidate.Revision,
                                DiscoveredAt = DateTime.UtcNow
                            });
                            added++;
                            continue;
                        }

                        // A file of a game in the library is no new lookup
                        lookedUp |= _gamePaths.GetValue(existingGames, games => new GamePaths(games)).At(candidate.Path) == null;
                        if (await ProcessPotentialGame(candidate.Title, existingGames, metadataService, candidate.Path, candidate.PlatformKey, candidate.Serial, exePath, isInstaller, candidate.IsExternal, candidate.Region, candidate.Languages, candidate.Revision, listings, candidate.Files))
                        {
                            added++;
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        Log($"[Scanner] Error processing candidate '{candidate.Title}' at '{candidate.Path}': {ex.GetBaseException().Message}. Continuing.", LogLevel.Warning);
                    }
                }

                if (lookedUp && i + batchSize < candidates.Count) await Task.Delay(BatchDelay, ct);
            }
            
            // The pages reload on it, so only for games added or linked; what else changed is announced when the scan ends
            if (added > 0 && !_discoveryOnlyMode) OnBatchFinished?.Invoke();
            return added;
        }

        // A file matching a game in the library is that game's, and is left alone while the game may still have
        // its content. A game without a path takes the file, and so does one whose content is known to be gone
        // (the game was moved), but not while its library may be offline: the game comes back with it.
        // Nor does one hold its own file as long as its path is a folder of many games, see MergedGame.
        // titled: the games of the library with the file's title, in the library's order; files: see Runs
        private Game? HoldingGame(IEnumerable<Game> titled, List<Game> existingGames, string path, Func<Game, bool> matches, List<string>? files = null) =>
            titled.Where(matches).FirstOrDefault(g => !string.IsNullOrEmpty(g.Path) && !Lost(g, existingGames)
                && (SamePath(g.Path, path) || !Runs(g, path, files) || MergedGame(path, files, existingGames) != g));

        // The games of the platform (all with 0) by title, in the library's order, for a pass that only collects
        // files and leaves the library as it is
        internal static ILookup<string, Game> TitlesOn(IEnumerable<Game> games, int platformId) =>
            games.Where(g => platformId == 0 || g.PlatformId == platformId).ToLookup(g => g.Title, StringComparer.OrdinalIgnoreCase);

        // Gone or emptied on disk now, and not held back by the breaker when the scan checked the library. An import
        // asks the breaker for this game alone, over the library as it is now.
        private bool Lost(Game game, List<Game> existingGames)
        {
            var roots = Roots;
            var content = CheckContent(game, roots);
            if (content is not (GameContent.Gone or GameContent.Empty)) return false;
            if (_libraryContent == null && !IsScanning)
            {
                var listed = existingGames.LastOrDefault(g => g.Id == game.Id && !string.IsNullOrEmpty(g.Path));
                if (listed == null) return true;
                if (listed != game) content = CheckContent(listed, roots);
                return content is GameContent.Gone or GameContent.Empty && !ImportBreaker(existingGames, roots).Holds(listed, content);
            }
            return !LibraryContent(existingGames).TryGetValue(game.Id, out var found) || found is GameContent.Gone or GameContent.Empty;
        }

        // A batch of imports shares its library, and with it what its breaker listed and checked on disk
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<List<Game>, Breaker> _importBreakers = new();

        private Breaker ImportBreaker(List<Game> library, List<string> roots)
        {
            var breaker = _importBreakers.TryGetValue(library, out var last) && last.Roots.SequenceEqual(roots)
                ? last.Reread(library)
                : new Breaker(library, roots);
            _importBreakers.AddOrUpdate(library, breaker);
            return breaker;
        }

        // The breaker judges the whole library, so an outage of a share is seen even by a small platform in it
        private Dictionary<int, GameContent> LibraryContent(List<Game> existingGames)
        {
            if (_libraryContent == null)
            {
                _libraryContent = new Dictionary<int, GameContent>();
                foreach (var (game, content) in CheckAllLogged(existingGames.Where(g => !string.IsNullOrEmpty(g.Path)).ToList()))
                    _libraryContent[game.Id] = content;
            }
            return _libraryContent;
        }

        private static ILookup<string, Game> GamesByPath(IEnumerable<Game> games)
        {
            var paths = new List<(string Path, Game Game)>();
            foreach (var game in games)
            {
                if (string.IsNullOrEmpty(game.Path)) continue;
                try { paths.Add((Path.TrimEndingDirectorySeparator(Path.GetFullPath(game.Path)), game)); }
                catch (Exception ex) when (IsPathError(ex)) { }
            }
            return paths.ToLookup(p => p.Path, p => p.Game, PathComparer);
        }

        // The games of a list by full path, first in the list's order first: what FirstOrDefault(SamePath) finds in it.
        // Kept in step as games are added to the list, dropped from it and moved.
        internal sealed class GamePaths
        {
            private readonly Dictionary<string, List<Game>> _byPath = new(PathComparer);
            private readonly Dictionary<Game, (string? Key, int Order)> _of = new();
            private int _next;

            public GamePaths(IEnumerable<Game> games)
            {
                foreach (var game in games) Add(game);
            }

            public Game? At(string? path) => Key(path) is { } key && _byPath.TryGetValue(key, out var games) ? games.FirstOrDefault() : null;

            public void Add(Game game)
            {
                _of[game] = (null, _next++);
                Moved(game);
            }

            public void Remove(Game game)
            {
                if (_of.Remove(game, out var entry) && entry.Key != null) _byPath[entry.Key].Remove(game);
            }

            // After the game's path may have changed
            public void Moved(Game game)
            {
                if (!_of.TryGetValue(game, out var entry)) return;
                if (entry.Key != null) _byPath[entry.Key].Remove(game);
                var key = Key(game.Path);
                _of[game] = (key, entry.Order);
                if (key == null) return;
                if (!_byPath.TryGetValue(key, out var games)) _byPath[key] = games = new List<Game>();
                var at = games.FindIndex(g => _of[g].Order > entry.Order);
                games.Insert(at < 0 ? games.Count : at, game);
            }

            private static string? Key(string? path)
            {
                if (string.IsNullOrEmpty(path)) return null;
                try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
                catch (Exception ex) when (IsPathError(ex)) { return null; }
            }
        }

        // The scan's list, by path: only the scan changes it, through ProcessPotentialGame
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<List<Game>, GamePaths> _gamePaths = new();

        private Game? GameAt(List<Game> existingGames, string? path) =>
            _gamePaths.TryGetValue(existingGames, out var paths) ? paths.At(path) : existingGames.FirstOrDefault(g => SamePath(g.Path, path));

        // The game in whose folder the file or folder lies, below the stops. A platform folder or a container holds
        // many games and belongs to none of them.
        private static Game? FolderOwner(string? path, Func<string, Game?> gameAt, List<string> stops)
        {
            if (string.IsNullOrEmpty(path)) return null;
            try
            {
                for (var dir = Path.GetDirectoryName(Path.GetFullPath(path)); dir != null; dir = Path.GetDirectoryName(dir))
                {
                    if (stops.Any(r => IsUnder(r, dir))) return null;
                    if (IsShared(dir)) continue;
                    if (gameAt(dir) is { } owner) return owner;
                }
            }
            catch (Exception ex) when (IsPathError(ex)) { }
            return null;
        }

        // By its name a platform folder or a container
        private static bool IsShared(string dir)
        {
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(dir));
            return _containerNames.Contains(name) || PlatformDefinitions.AllPlatforms.Any(p => p.MatchesFolderName(name));
        }

        // Older versions made one game of everything in a platform folder or container and gave it that folder as its path.
        // It is the game with the file it runs. When it runs none and has only the folder's name, it becomes the first one found there.
        private Game? MergedGame(string? path, List<string>? files, List<Game> existingGames)
        {
            var paths = _gamePaths.GetValue(existingGames, games => new GamePaths(games));
            if (string.IsNullOrEmpty(path) || FolderOwner(path, paths.At, WalkStops) != null) return null;
            Game? merged = null;
            for (var dir = Path.GetDirectoryName(Path.GetFullPath(path)); dir != null && merged == null; dir = Path.GetDirectoryName(dir))
            {
                merged = paths.At(dir);
                if (WalkStops.Any(r => IsUnder(r, dir))) break;
            }
            if (merged == null || Runs(merged, path, files)) return merged;
            return OnlyNamedAfterFolder(merged) && !RunsAGame(merged, paths) ? merged : null;
        }

        // Whether the game runs what lies at the path or another file of its set: the .bin of a .cue, a disc of a playlist.
        // files: the set, read here when the caller has none.
        private static bool Runs(Game game, string path, List<string>? files) =>
            Within(game.ExecutablePath, path)
            || (files ?? FileSetResolver.Resolve(path).AllFiles).Any(f => SamePath(f, game.ExecutablePath));

        private bool OnlyNamedAfterFolder(Game game) =>
            game.IgdbId is null or 0 && string.IsNullOrEmpty(game.MetadataSource) && !game.MetadataConfirmedByUser
            && game.Title.Equals(_titleCleaner.CleanGameTitle(Path.GetFileName(Path.TrimEndingDirectorySeparator(game.Path!))).Title, StringComparison.OrdinalIgnoreCase);

        // Whether the file a merged game runs is there, one the scan finds, and no other game's
        private bool RunsAGame(Game merged, GamePaths paths)
        {
            var file = merged.ExecutablePath;
            if (!Within(file, merged.Path) || !File.Exists(file)) return false;
            var name = Path.GetFileName(file);
            PlatformDefinitions.PlatformDictionary.TryGetValue(merged.PlatformId, out var platform);
            var rule = platform != null ? ResolveRuleForPlatform(platform, _platformRules["default"]) : _platformRules["default"];
            if (IsBlacklistedFile(name, merged.IsExternal) || (!IsRuleFile(name, rule, strict: false) && !name.Equals("eboot.bin", StringComparison.OrdinalIgnoreCase))) return false;
            var folder = Path.GetRelativePath(merged.Path!, Path.GetDirectoryName(file)!).Split(Path.DirectorySeparatorChar)
                .FirstOrDefault(f => f != "." && !_containerNames.Contains(f));
            if (folder != null && (IsBlacklistedFolder(new DirectoryInfo(folder)) || _supplementaryFolderNames.Contains(folder))) return false;
            return paths.At(file) == null && FolderOwner(file, paths.At, WalkStops) == null;
        }

        // Nothing at or above a library root or the Wine prefix owns what lies in them
        private static List<string> WalkStopsOf(MediaSettings settings)
        {
            var stops = LibraryRoots(settings);
            var wine = settings.WinePrefixPath;
            try
            {
                if (Path.IsPathRooted(wine)) stops.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(wine)));
            }
            catch (Exception ex) when (IsPathError(ex)) { }
            return stops;
        }

        // listings: the folders read for the file sets of a batch of files, see FileSetResolver.Resolve; files: see Runs
        private async Task<bool> ProcessPotentialGame(string gameTitle, List<Game> existingGames, GameMetadataService metadataService, string? localPath = null, string? platformKey = null, string? serial = null, string? executablePath = null, bool isInstaller = false, bool isExternal = false, string? region = null, string? languages = null, string? revision = null, Dictionary<string, ILookup<string, string>>? listings = null, List<string>? files = null)
        {
            Log($"[Scanner-Trace] Processing Candidate: '{localPath}' (Title: {gameTitle})");
            
            var existingByPath = GameAt(existingGames, localPath);
            if (existingByPath != null)
            {
                int? correctedPlatformId = null;

                // Path is authoritative: the file lives where it lives, so the
                // folder dictates the platform. If a rival row already owns
                // this title on the target platform, the current row is a
                // stale duplicate - merge it into the rival, which keeps the slot.
                if (!string.IsNullOrEmpty(platformKey) && platformKey != "default")
                {
                    var correctPlatform = PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.MatchesFolderName(platformKey));
                    if (correctPlatform != null && existingByPath.PlatformId != correctPlatform.Id)
                    {
                        // the region the backfill below gives the row when it has none
                        var ownRegion = string.IsNullOrEmpty(existingByPath.Region) ? region : existingByPath.Region;
                        var rival = existingGames.FirstOrDefault(g =>
                            g.Id != existingByPath.Id &&
                            g.Title.Equals(existingByPath.Title, StringComparison.OrdinalIgnoreCase) &&
                            g.PlatformId == correctPlatform.Id &&
                            SameRegion(g.Region, ownRegion))
                            ?? existingGames.FirstOrDefault(g =>
                                g.Id != existingByPath.Id && g.IgdbId != null && g.IgdbId == existingByPath.IgdbId && g.PlatformId == correctPlatform.Id);

                        if (rival == null)
                        {
                            Log($"[Scanner] Correcting platform for '{existingByPath.Title}': {existingByPath.PlatformId} → {correctPlatform.Id} ({correctPlatform.Name})");
                            existingByPath.PlatformId = correctPlatform.Id;
                            correctedPlatformId = correctPlatform.Id;
                        }
                        else if (!OtherRegion(rival, ownRegion)) // else the other region has the IGDB id there, one per platform
                        {
                            Log($"[Scanner] Merging miscategorized '{existingByPath.Title}' (id={existingByPath.Id}, platform={existingByPath.PlatformId}) into id={rival.Id}, which platform {correctPlatform.Id} already has");
                            try { await MergeIntoRivalAsync(existingByPath, rival, existingGames, listings); }
                            catch (Exception ex) { Log($"[Scanner] Merge failed id={existingByPath.Id}: {ex.Message}", LogLevel.Warning); }
                            return false; // nothing more to do with the merged row
                        }
                    }
                }

                // Backfill: fill in missing region/languages/revision from filename
                var backfilled = FillFilenameMetadata(existingByPath, region, languages, revision);

                // Rediscovered on disk. The path alone doesn't prove content; losses are left to the cleanup.
                await MarkPresentAsync(existingByPath);

                if (backfilled || correctedPlatformId != null)
                {
                    try
                    {
                        await _gameRepository.UpdateFieldsAsync(existingByPath.Id, g =>
                        {
                            if (correctedPlatformId != null) g.PlatformId = correctedPlatformId.Value;
                            FillFilenameMetadata(g, region, languages, revision);
                        });
                    }
                    catch (Exception ex) { Log($"[Scanner] Backfill update failed for '{existingByPath.Title}': {ex.Message}"); }
                }

                // Refresh GameFiles so cue/bin companions show up.
                try { await SyncGameFilesFromDisk(existingByPath.Id, existingByPath.Path, listings); }
                catch (Exception ex) { Log($"[Scanner] File resync failed for '{existingByPath.Title}': {ex.Message}", LogLevel.Warning); }

                return false;
            }

            // Resolve numeric platform ID for this candidate so we can match by title+platform
            int candidatePlatformId = 0;
            if (!string.IsNullOrEmpty(platformKey))
            {
                var platDef = PlatformDefinitions.AllPlatforms.FirstOrDefault(
                    p => p.MatchesFolderName(platformKey));
                if (platDef != null) candidatePlatformId = platDef.Id;
            }

            // Match by title + platform + region. Different region of the same
            // title (e.g. Player Manager 2000 GE vs EU) gets its own row.
            var existingByTitle = existingGames.FirstOrDefault(g =>
                g.Title.Equals(gameTitle, StringComparison.OrdinalIgnoreCase) &&
                (candidatePlatformId == 0 || g.PlatformId == candidatePlatformId) &&
                SameRegion(g.Region, region));

            if (existingByTitle == null)
            {
                var crossPlatformMatch = existingGames.FirstOrDefault(g =>
                    g.Title.Equals(gameTitle, StringComparison.OrdinalIgnoreCase) &&
                    SameRegion(g.Region, region));
                if (crossPlatformMatch != null && candidatePlatformId > 0 && crossPlatformMatch.PlatformId != candidatePlatformId)
                {
                    Log($"[Scanner] '{gameTitle}' exists on platform {crossPlatformMatch.PlatformId} but scanning platform {candidatePlatformId}, creating separate entry");
                    existingByTitle = null;
                }
                else
                {
                    existingByTitle = crossPlatformMatch;
                }
            }

            var merged = MergedGame(localPath, files, existingGames);
            if (existingByTitle != null && existingByTitle != merged) merged = null;
            var unnamed = merged != null && OnlyNamedAfterFolder(merged);

            if (merged == null && existingByTitle != null && existingByTitle.IgdbId.HasValue && existingByTitle.IgdbId != 0)
            {
                return await UpdateExistingGamePaths(existingByTitle, existingGames, localPath, executablePath, isExternal, isInstaller, platformKey, region, languages, revision);
            }

            // A merged game with a title of its own keeps that and its metadata
            Game? finalGame = merged != null && !unnamed ? null
                : await TryFetchMetadata(gameTitle, existingGames, metadataService, localPath, platformKey, serial, executablePath, isExternal, region);

            // TryFetchMetadata may have matched an existing game by IgdbId and already updated it.
            // In that case finalGame.Id > 0 - do not try to insert again.
            if (finalGame != null && finalGame.Id > 0)
                return Linked(finalGame, localPath);

            // Unless a game of the title the lookup found is there already
            if (merged != null && !(finalGame != null && existingGames.Any(g => g != merged && g.PlatformId == merged.PlatformId
                && g.Title.Equals(finalGame.Title, StringComparison.OrdinalIgnoreCase) && SameRegion(g.Region, region))))
            {
                Log($"[Scanner] '{merged.Title}' had all of {merged.Path}; now it is the game at {localPath}");
                var runs = Within(merged.ExecutablePath, localPath) && RunsAGame(merged, _gamePaths.GetValue(existingGames, games => new GamePaths(games)));
                if (!await UpdateGameAsync(merged, existingGames, g =>
                {
                    if (unnamed) { g.Title = gameTitle; FillFilenameMetadata(g, region, languages, revision); }
                    g.Path = localPath;
                    if (runs) return;
                    g.ExecutablePath = executablePath;
                    g.IsExternal = isExternal;
                    if (isInstaller) g.Status = GameStatus.InstallerDetected;
                    else if (g.Status == GameStatus.InstallerDetected) g.Status = GameStatus.Downloaded;
                })) return false;
                existingByTitle = merged;
            }

            // Without a metadata match the game in the library keeps its own, and only takes the file
            if (finalGame == null && existingByTitle != null)
                return await MergePathsIntoExisting(existingByTitle, existingGames, localPath, executablePath, isExternal);

            if (finalGame == null)
                finalGame = await CreateOfflineFallback(gameTitle, localPath, executablePath, isExternal, platformKey);

            // Set region, languages, and revision from filename detection
            if (!string.IsNullOrEmpty(region) && string.IsNullOrEmpty(finalGame.Region))
                finalGame.Region = region;
            if (!string.IsNullOrEmpty(languages) && string.IsNullOrEmpty(finalGame.Languages))
                finalGame.Languages = languages;
            if (!string.IsNullOrEmpty(revision) && string.IsNullOrEmpty(finalGame.Revision))
                finalGame.Revision = revision;

            // last step: pull missing artwork from SteamGridDB if the user opted in
            if (metadataService.HasSteamGridDb)
                await metadataService.EnrichImagesFromSteamGridDbAsync(finalGame);

            if (existingByTitle != null)
            {
                // IGDB results carry none of the candidate's files; the game takes them unless its own content is still there
                FillPaths(finalGame, localPath, executablePath);
                finalGame.IsExternal = isExternal;
                return await MergeMetadataIntoExisting(existingByTitle, existingGames, finalGame, platformKey);
            }

            return await PersistNewGame(finalGame, existingGames, localPath, executablePath, isExternal, isInstaller, platformKey, gameTitle, listings);
        }

        private async Task<bool> UpdateExistingGamePaths(Game existing, List<Game> existingGames, string? localPath, string? executablePath, bool isExternal, bool isInstaller, string? platformKey = null, string? region = null, string? languages = null, string? revision = null)
        {
            Log($"Updating existing game '{existing.Title}' path to: {localPath}");

            // Correct platform if folder-based detection disagrees
            int? correctedPlatformId = null;
            if (!string.IsNullOrEmpty(platformKey) && platformKey != "default")
            {
                var correctPlatform = PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.MatchesFolderName(platformKey));
                if (correctPlatform != null && existing.PlatformId != correctPlatform.Id)
                {
                    Log($"[Scanner] Correcting platform for '{existing.Title}': {existing.PlatformId} → {correctPlatform.Id} ({correctPlatform.Name})");
                    correctedPlatformId = correctPlatform.Id;
                }
            }

            try
            {
                if (!await UpdateGameAsync(existing, existingGames, g =>
                {
                    if (correctedPlatformId != null) g.PlatformId = correctedPlatformId.Value;
                    if (!TakePath(g, existingGames, localPath, executablePath, isExternal)) return;
                    if (isInstaller) g.Status = GameStatus.InstallerDetected;
                    // Rediscovered on disk
                    if (CheckContent(g, Roots) == GameContent.Present)
                        g.ApplyContent(GameContent.Present, DateTime.UtcNow);
                    FillFilenameMetadata(g, region, languages, revision);
                })) return false;
                await SyncGameFilesFromDisk(existing.Id, existing.Path);
                return Linked(existing, localPath);
            }
            catch (Exception ex)
            {
                Log($"[Scanner] Update failed for '{existing.Title}': {ex.Message}");
                return false;
            }
        }

        private const double AutoAcceptThreshold = 0.85;

        private async Task<Game?> TryFetchMetadata(string gameTitle, List<Game> existingGames, GameMetadataService metadataService, string? localPath, string? platformKey, string? serial, string? executablePath, bool isExternal, string? region)
        {
            // Resolve internal platform ID for cross-platform checks
            int scanPlatformId = 0;
            if (!string.IsNullOrEmpty(platformKey))
            {
                var scanPlat = PlatformDefinitions.AllPlatforms.FirstOrDefault(
                    p => p.MatchesFolderName(platformKey));
                if (scanPlat != null) scanPlatformId = scanPlat.Id;
            }

            try
            {
                Log($"Searching metadata for: {gameTitle}");

                // Generate search variants (original, suffix-stripped, diacritics-normalized)
                var searchVariants = _titleCleaner.GenerateSearchVariants(gameTitle);
                if (searchVariants.Count == 0) searchVariants.Add(gameTitle);

                Log($"[Scanner] Search variants: {string.Join(" | ", searchVariants)}");

                // Check per-platform metadata source preference. The configured provider
                // is tried first for the listed sources; if it returns nothing the default
                // chain (IGDB then ScreenScraper then TheGamesDB) takes over. An import-time
                // override (set by ImportDiscoveredAsync) wins over the platform setting.
                var preferredSource = !string.IsNullOrEmpty(_metadataSourceOverride.Value)
                    ? _metadataSourceOverride.Value!
                    : (scanPlatformId > 0
                        ? PlatformService.GetMetadataSource(scanPlatformId).ToLowerInvariant()
                        : PlatformService.MetadataSourceIgdb);

                if (preferredSource == PlatformService.MetadataSourceScreenScraper)
                {
                    Log($"[Scanner] Platform {scanPlatformId} prefers ScreenScraper, trying it first");
                    var ssResults = await metadataService.SearchScreenScraperAsync(searchVariants.First(), platformKey);
                    if (ssResults.Count > 0)
                    {
                        var best = ssResults.First();
                        best.Path = localPath;
                        best.ExecutablePath = executablePath;
                        best.IsExternal = isExternal;
                        best.MetadataSource = "ScreenScraper";
                        best.NeedsMetadataReview = false;
                        if (best.PlatformId == 0 && scanPlatformId > 0)
                            best.PlatformId = scanPlatformId;
                        Log($"[Scanner] ScreenScraper match: '{best.Title}'");
                        return best;
                    }
                    Log($"[Scanner] ScreenScraper returned no results, falling back to default chain");
                }
                else if (preferredSource == PlatformService.MetadataSourceTheGamesDb)
                {
                    Log($"[Scanner] Platform {scanPlatformId} prefers TheGamesDB, trying it first");
                    var tgdbResults = await metadataService.SearchTheGamesDbAsync(searchVariants.First(), platformKey);
                    if (tgdbResults.Count > 0)
                    {
                        var best = tgdbResults.First();
                        best.Path = localPath;
                        best.ExecutablePath = executablePath;
                        best.IsExternal = isExternal;
                        best.MetadataSource = "TheGamesDB";
                        best.NeedsMetadataReview = false;
                        if (best.PlatformId == 0 && scanPlatformId > 0)
                            best.PlatformId = scanPlatformId;
                        Log($"[Scanner] TheGamesDB match: '{best.Title}'");
                        return best;
                    }
                    Log($"[Scanner] TheGamesDB returned no results, falling back to default chain");
                }
                else if (preferredSource == PlatformService.MetadataSourceEpic)
                {
                    Log($"[Scanner] Platform {scanPlatformId} prefers Epic Store, trying it first");
                    var epicResults = await metadataService.SearchEpicAsync(searchVariants.First(), platformKey);
                    if (epicResults.Count > 0)
                    {
                        var best = epicResults.First();
                        best.Path = localPath;
                        best.ExecutablePath = executablePath;
                        best.IsExternal = isExternal;
                        best.MetadataSource = "Epic";
                        best.NeedsMetadataReview = false;
                        if (best.PlatformId == 0 && scanPlatformId > 0)
                            best.PlatformId = scanPlatformId;
                        Log($"[Scanner] Epic Store match: '{best.Title}'");
                        return best;
                    }
                    Log($"[Scanner] Epic Store returned no results, falling back to default chain");
                }
                // SteamGridDB as preferred has no metadata path. Image enrichment runs anyway at end.

                // Multi-variant search with platform fallback (IGDB)
                var igdbCandidates = await metadataService.SearchWithVariantsAsync(searchVariants, platformKey, null, serial);

                if (igdbCandidates.Count > 0)
                {
                    int? expectedPlatformId = null;
                    if (!string.IsNullOrEmpty(platformKey))
                    {
                        var plat = PlatformDefinitions.AllPlatforms.FirstOrDefault(
                            p => p.MatchesFolderName(platformKey));
                        expectedPlatformId = plat?.IgdbPlatformId;
                    }

                    // Score all candidates and sort by confidence
                    var scored = igdbCandidates
                        .Select(c => new { Game = c, Score = metadataService.ScoreCandidate(c, searchVariants, expectedPlatformId) })
                        .OrderByDescending(x => x.Score)
                        .ToList();

                    var best = scored.First();
                    Log($"[Scanner] Best match: '{best.Game.Name}' (IGDB {best.Game.Id}) confidence={best.Score:F2}");

                    // Check if already in library - but only for the SAME platform, whose row comes first
                    var existing = existingGames.FirstOrDefault(g => g.IgdbId == best.Game.Id && g.PlatformId == scanPlatformId)
                        ?? existingGames.FirstOrDefault(g => g.IgdbId == best.Game.Id);
                    Game? otherRegion = null;
                    if (existing != null)
                    {
                        if (scanPlatformId > 0 && existing.PlatformId != scanPlatformId)
                        {
                            Log($"[Scanner] IGDB {best.Game.Id} exists on platform {existing.PlatformId}, scanning for {scanPlatformId} - skipping update, will create new entry");
                            // Don't update the cross-platform game; fall through to fetch fresh metadata
                        }
                        else if (OtherRegion(existing, region))
                        {
                            otherRegion = existing;
                        }
                        else
                        {
                            await AdoptPathAsync(existing, existingGames, localPath, executablePath, isExternal);
                            return existing;
                        }
                    }

                    // Fetch full metadata for the best candidate
                    var fullMetadata = await metadataService.GetGameMetadataAsync(best.Game.Id, null, platformKey);
                    if (fullMetadata != null)
                    {
                        fullMetadata.MatchConfidence = best.Score;
                        if (otherRegion != null) return RegionalRelease(fullMetadata, otherRegion, region);

                        if (best.Score >= AutoAcceptThreshold)
                        {
                            fullMetadata.NeedsMetadataReview = false;
                            Log($"[Scanner] Auto-accepted '{best.Game.Name}' (confidence={best.Score:F2} >= {AutoAcceptThreshold})");
                        }
                        else
                        {
                            fullMetadata.NeedsMetadataReview = true;
                            fullMetadata.MetadataReviewReason = best.Score < 0.40
                                ? "Low confidence"
                                : scored.Count > 1 && scored[1].Score > best.Score - 0.10
                                    ? "Multiple close matches"
                                    : "Below auto-accept threshold";
                            Log($"[Scanner] Needs review: '{best.Game.Name}' (confidence={best.Score:F2}, reason={fullMetadata.MetadataReviewReason})");
                        }

                        return fullMetadata;
                    }
                }

                // Fallback: try legacy single-query search (covers ScreenScraper fallback)
                var legacyResults = await metadataService.SearchGamesAsync(searchVariants.First(), platformKey, null, serial);
                if (legacyResults != null && legacyResults.Any())
                {
                    foreach (var gameData in legacyResults)
                    {
                        if (!gameData.IgdbId.HasValue) continue;

                        var match = existingGames.FirstOrDefault(g => g.IgdbId == gameData.IgdbId && g.PlatformId == scanPlatformId)
                            ?? existingGames.FirstOrDefault(g => g.IgdbId == gameData.IgdbId);
                        Game? otherRegion = null;
                        if (match != null)
                        {
                            if (scanPlatformId > 0 && match.PlatformId != scanPlatformId)
                            {
                                Log($"[Scanner] Legacy: IGDB {gameData.IgdbId} exists on platform {match.PlatformId}, scanning for {scanPlatformId} - skipping");
                                continue;
                            }
                            if (OtherRegion(match, region))
                            {
                                otherRegion = match;
                            }
                            else
                            {
                                await AdoptPathAsync(match, existingGames, localPath, executablePath, isExternal);
                                return match;
                            }
                        }

                        var fullMetadata = await metadataService.GetGameMetadataAsync(gameData.IgdbId.Value, null, platformKey);
                        if (fullMetadata != null)
                        {
                            if (fullMetadata.Year == 0 && string.IsNullOrEmpty(fullMetadata.Images.CoverUrl))
                            {
                                Log($"[Scanner] Metadata for Id {gameData.IgdbId} is empty (No Year/Cover). Trying next search result...");
                                continue;
                            }
                            if (otherRegion != null) return RegionalRelease(fullMetadata, otherRegion, region);
                            fullMetadata.NeedsMetadataReview = true;
                            fullMetadata.MetadataReviewReason = "ScreenScraper fallback";
                            return fullMetadata;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"Error processing metadata for {gameTitle}: {ex.Message}.");
                if (ex.Message.Contains("Forbidden") || ex.Message.Contains("authenticate") || ex.Message.Contains("Unauthorized"))
                {
                    Log("Skipping game addition due to authentication failure. Please check IGDB credentials.");
                    return null;
                }
                Log("Proceeding with offline fallback.");
            }
            return null;
        }

        private async Task<Game> CreateOfflineFallback(string gameTitle, string? localPath, string? executablePath, bool isExternal, string? platformKey)
        {
            Log($"[Scanner] No metadata found for: '{gameTitle}'. Creating offline entry.");
            var offlinePlatformId = await ResolvePlatformIdAsync(platformKey);
            var hitPlatformFallback = false;
            // Defense in depth: if platformKey didn't resolve, try the file path
            if (offlinePlatformId == UnresolvedPlatformIdFallback && (string.IsNullOrEmpty(platformKey) || platformKey == "default"))
            {
                var pathPlatformId = ResolvePlatformFromPath(localPath);
                if (pathPlatformId.HasValue && pathPlatformId.Value > 0 && pathPlatformId.Value != UnresolvedPlatformIdFallback)
                {
                    offlinePlatformId = pathPlatformId.Value;
                }
                else
                {
                    hitPlatformFallback = true;
                }
            }

            // Surface unanchored rows (no scraper, no platform) for manual review.
            var reviewReason = hitPlatformFallback
                ? "Offline fallback: no scraper match and no platform folder match."
                : "Offline fallback: no scraper match.";

            return new Game
            {
                Title = gameTitle,
                Path = localPath,
                ExecutablePath = executablePath,
                IsExternal = isExternal,
                PlatformId = offlinePlatformId,
                Status = GameStatus.Released,
                Year = 0,
                Overview = "Metadata not found. Added via offline fallback.",
                Images = new GameImages(),
                NeedsMetadataReview = true,
                MetadataReviewReason = reviewReason
            };
        }

        // Stores Present on the current row when the game's content is there, and copies the result
        // into the scan's copy so a later whole-row update keeps it.
        private async Task MarkPresentAsync(Game game)
        {
            if (CheckContent(game, Roots) != GameContent.Present) return;
            var stored = await _gameRepository.ApplyContentStateAsync(game.Id, GameContent.Present, DateTime.UtcNow, game.Path);
            if (stored == null) return;
            game.Status = stored.Value.Status;
            game.MissingSince = stored.Value.MissingSince;
        }

        // Writes only what change sets, on the row as it is stored now, so an edit made since the scan
        // loaded the game (Monitored, a new path from an import) survives. The scan's copy then takes the
        // saved row. False when the game is no longer in the library.
        private async Task<bool> UpdateGameAsync(Game game, List<Game> existingGames, Action<Game> change)
        {
            var saved = await _gameRepository.UpdateFieldsAsync(game.Id, change);
            if (saved == null) return false;
            TakeSaved(game, existingGames, saved);
            return true;
        }

        private void TakeSaved(Game game, List<Game> existingGames, Game saved)
        {
            foreach (var property in typeof(Game).GetProperties().Where(p => p.CanWrite))
                property.SetValue(game, property.GetValue(saved));
            if (_gamePaths.TryGetValue(existingGames, out var paths)) paths.Moved(game);
        }

        // The rival takes over what hangs off the row, and its path when its own content is gone; the scan's list follows
        private async Task MergeIntoRivalAsync(Game game, Game rival, List<Game> existingGames, Dictionary<string, ILookup<string, string>>? listings)
        {
            // As stored now: an import may have moved it since the scan read the library
            if (_mergeService == null || await _gameRepository.GetByIdAsync(game.Id) is not { } stored) return;
            var saved = await _mergeService.MergeIntoAsync(_gameRepository, stored, rival.Id);
            if (saved == null) return;

            existingGames.Remove(game);
            if (_gamePaths.TryGetValue(existingGames, out var paths)) paths.Remove(game);
            TakeSaved(rival, existingGames, saved);
            if (SamePath(rival.Path, stored.Path)) await SyncGameFilesFromDisk(rival.Id, rival.Path, listings);
        }

        // The file matched a game in the library by its metadata id
        private async Task AdoptPathAsync(Game game, List<Game> existingGames, string? localPath, string? executablePath, bool isExternal)
        {
            if (!await UpdateGameAsync(game, existingGames, g => TakePath(g, existingGames, localPath, executablePath, isExternal))) return;
            await MarkPresentAsync(game);
            await SyncGameFilesFromDisk(game.Id, game.Path);
        }

        // A game with a path keeps it unless its content is known to be gone (the game was moved): a different
        // file is another release of it (a second region beside the first), and while its library may be offline
        // the game comes back with it. Its own main file, lying within its path, only narrows the path to where it
        // lies. A file in the folder of another game is that game's. True when the game took the file.
        private bool TakePath(Game game, List<Game> existingGames, string? localPath, string? executablePath, bool isExternal)
        {
            var narrows = SamePath(game.ExecutablePath, executablePath) && Within(executablePath, game.Path);
            if (!string.IsNullOrEmpty(game.Path) && !narrows && !Lost(game, existingGames))
                return false;
            if (FolderOwner(localPath, _gamePaths.GetValue(existingGames, games => new GamePaths(games)).At, WalkStops) is { } owner && owner.Id != game.Id)
                return false;
            game.Path = localPath;
            game.ExecutablePath = executablePath;
            game.IsExternal = isExternal;
            return true;
        }

        private static bool AtOrBelow(string file, HashSet<string> places)
        {
            for (var path = file; path != null; path = Path.GetDirectoryName(path))
                if (places.Contains(path)) return true;
            return false;
        }

        // At or below the folder
        private static bool Within(string? path, string? folder)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(folder)) return false;
            try { return IsUnder(Path.GetFullPath(path), Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder))); }
            catch (Exception ex) when (IsPathError(ex)) { return false; }
        }

        // Both regions are known and differ: another release, which gets an entry of its own
        private static bool OtherRegion(Game game, string? region) =>
            !string.IsNullOrWhiteSpace(game.Region) && !string.IsNullOrWhiteSpace(region) && !SameRegion(game.Region, region);

        // Another region of a game in the library takes the lookup's metadata, but not its id: that stays with the
        // other region's entry, one per platform
        private Game RegionalRelease(Game metadata, Game other, string? region)
        {
            Log($"[Scanner] IGDB {metadata.IgdbId} is the {other.Region} release in the library; the {region} release gets an entry of its own");
            metadata.NeedsMetadataReview = true;
            metadata.MetadataReviewReason = $"Regional release of '{other.Title}', IGDB id {metadata.IgdbId} kept on entry {other.Id} ({other.Region})";
            metadata.IgdbId = null;
            return metadata;
        }

        // Whether the game in the library points at the file now. A file it didn't take stays unlinked
        // (a discovered one stays in the list).
        private bool Linked(Game game, string? localPath)
        {
            if (SamePath(game.Path, localPath)) return true;
            Log($"[Scanner] '{game.Title}' stays at {game.Path}; {localPath} is left unlinked");
            return false;
        }

        private static void FillPaths(Game game, string? path, string? executablePath)
        {
            if (string.IsNullOrEmpty(game.Path) && !string.IsNullOrEmpty(path))
                game.Path = path;
            if (string.IsNullOrEmpty(game.ExecutablePath) && !string.IsNullOrEmpty(executablePath))
                game.ExecutablePath = executablePath;
        }

        // True when a field was empty and got filled
        private static bool FillFilenameMetadata(Game game, string? region, string? languages, string? revision)
        {
            var filled = false;
            if (!string.IsNullOrEmpty(region) && string.IsNullOrEmpty(game.Region)) { game.Region = region; filled = true; }
            if (!string.IsNullOrEmpty(languages) && string.IsNullOrEmpty(game.Languages)) { game.Languages = languages; filled = true; }
            if (!string.IsNullOrEmpty(revision) && string.IsNullOrEmpty(game.Revision)) { game.Revision = revision; filled = true; }
            return filled;
        }

        private async Task<bool> MergeMetadataIntoExisting(Game existing, List<Game> existingGames, Game freshData, string? platformKey)
        {
            if (existing.MetadataConfirmedByUser)
            {
                Log($"[Scanner] Skip metadata overwrite for '{existing.Title}' (user-confirmed match - backfilling paths only).");
                return await MergePathsIntoExisting(existing, existingGames, freshData.Path, freshData.ExecutablePath, freshData.IsExternal);
            }

            // Folder-based platform always wins over IGDB metadata
            var folderPlatId = await ResolvePlatformIdAsync(platformKey);
            // Defense in depth: if platformKey didn't resolve, try the file path
            if (folderPlatId == UnresolvedPlatformIdFallback && (string.IsNullOrEmpty(platformKey) || platformKey == "default"))
            {
                var pathPlatformId = ResolvePlatformFromPath(existing.Path ?? freshData.Path);
                if (pathPlatformId.HasValue && pathPlatformId.Value > 0 && pathPlatformId.Value != UnresolvedPlatformIdFallback)
                    folderPlatId = pathPlatformId.Value;
            }
            if (!await UpdateGameAsync(existing, existingGames, g =>
            {
                g.Title = freshData.Title;
                g.Overview = freshData.Overview;
                g.Year = freshData.Year;
                g.Images = freshData.Images;
                g.IgdbId = freshData.IgdbId;
                // A folder that names no platform leaves the game on its own
                if (folderPlatId != UnresolvedPlatformIdFallback) g.PlatformId = folderPlatId;
                if (g.PlatformId == UnresolvedPlatformIdFallback)
                {
                    g.NeedsMetadataReview = true;
                    if (string.IsNullOrEmpty(g.MetadataReviewReason))
                        g.MetadataReviewReason = "Platform unresolved: no folder match.";
                }
                TakePath(g, existingGames, freshData.Path, freshData.ExecutablePath, freshData.IsExternal);
            })) return false;

            // Rediscovered on disk. The path alone doesn't prove content; losses are left to the cleanup.
            await MarkPresentAsync(existing);

            await SyncGameFilesFromDisk(existing.Id, existing.Path);
            return Linked(existing, freshData.Path);
        }

        private async Task<bool> MergePathsIntoExisting(Game existing, List<Game> existingGames, string? localPath, string? executablePath, bool isExternal)
        {
            if (!await UpdateGameAsync(existing, existingGames, g => TakePath(g, existingGames, localPath, executablePath, isExternal))) return false;
            await MarkPresentAsync(existing);
            await SyncGameFilesFromDisk(existing.Id, existing.Path);
            return Linked(existing, localPath);
        }

        private async Task<bool> PersistNewGame(Game finalGame, List<Game> existingGames, string? localPath, string? executablePath, bool isExternal, bool isInstaller, string? platformKey, string gameTitle, Dictionary<string, ILookup<string, string>>? listings)
        {
            finalGame.Path = localPath;
            finalGame.ExecutablePath = executablePath;
            finalGame.IsExternal = isExternal;
            
            // Folder-based platform always wins over IGDB metadata
            var folderPlatformId = await ResolvePlatformIdAsync(platformKey);
            // Defense in depth: if platformKey didn't resolve to a real platform, try the file path
            if (folderPlatformId == UnresolvedPlatformIdFallback && (string.IsNullOrEmpty(platformKey) || platformKey == "default"))
            {
                var pathPlatformId = ResolvePlatformFromPath(localPath);
                if (pathPlatformId.HasValue && pathPlatformId.Value > 0 && pathPlatformId.Value != UnresolvedPlatformIdFallback)
                    folderPlatformId = pathPlatformId.Value;
            }
            finalGame.PlatformId = folderPlatformId;
            if (folderPlatformId == UnresolvedPlatformIdFallback)
            {
                finalGame.NeedsMetadataReview = true;
                if (string.IsNullOrEmpty(finalGame.MetadataReviewReason))
                    finalGame.MetadataReviewReason = "Platform unresolved: no folder match.";
            }

            // Newly scanned games inherit the platform's "monitor new items" default.
            // Fallback false keeps the historic behavior (scanned games start unmonitored)
            // for any platform the user has not explicitly opted into.
            finalGame.Monitored = PlatformService.GetMonitorNewItemsDefault(finalGame.PlatformId, false);

            if (isInstaller) finalGame.Status = GameStatus.InstallerDetected;

            // Final dedup guard: IGDB metadata may have changed the title from the cleaned
            // folder name, so two different folders can resolve to the same Title+PlatformId+Region.
            // The game takes the file unless its own content is still there.
            var duplicate = existingGames.FirstOrDefault(g =>
                g.Title.Equals(finalGame.Title, StringComparison.OrdinalIgnoreCase) &&
                g.PlatformId == finalGame.PlatformId &&
                SameRegion(g.Region, finalGame.Region));
            if (duplicate != null)
            {
                Log($"[Scanner] Dedup guard: '{finalGame.Title}' (Platform {finalGame.PlatformId}) already exists (ID {duplicate.Id}). Updating path instead of inserting.");
                try
                {
                    return await MergePathsIntoExisting(duplicate, existingGames, localPath, executablePath, isExternal);
                }
                catch (Exception ex)
                {
                    Log($"[Scanner] Dedup path-merge failed for ID {duplicate.Id}: {ex.Message}");
                    return false;
                }
            }

            // Stored with its content state, so it doesn't wait for a later scan to count as downloaded
            if (CheckContent(finalGame, Roots) == GameContent.Present)
                finalGame.ApplyContent(GameContent.Present, DateTime.UtcNow);

            try
            {
                var newGame = await _gameRepository.AddAsync(finalGame);
                existingGames.Add(newGame);
                if (_gamePaths.TryGetValue(existingGames, out var paths)) paths.Add(newGame);
                
                Log($"Added new game: {newGame.Title} (Exe: {executablePath ?? "None"}, Ext: {isExternal})");
                _lastGameFound = newGame.Title;
                _gamesAddedCount++;
                await SyncGameFilesFromDisk(newGame.Id, localPath, listings);
                return true;
            }
            catch (Exception ex)
            {
                 var innerParam = ex.InnerException != null ? $" Inner: {ex.GetBaseException().Message}" : "";
                 Log($"Error saving game to DB {gameTitle} (with Metadata: {finalGame.IgdbId.HasValue}): {ex.Message}{innerParam}");
                 return false;
            }
        }
        
        // others: files and folders in the game's folder that are other games
        public async Task SyncGameFilesFromDisk(int gameId, string? gamePath, Dictionary<string, ILookup<string, string>>? listings = null, HashSet<string>? others = null)
        {
            if (string.IsNullOrEmpty(gamePath) || gameId <= 0) return;

            try
            {
                var files = new List<GameFile>();
                bool isFile = File.Exists(gamePath) && !Directory.Exists(gamePath);
                bool isDir = Directory.Exists(gamePath);

                if (isFile)
                {
                    var fi = new FileInfo(gamePath);
                    var parentDir = fi.DirectoryName ?? gamePath;
                    var fileType = parentDir.EndsWith("Patches", StringComparison.OrdinalIgnoreCase) || parentDir.EndsWith("Updates", StringComparison.OrdinalIgnoreCase) ? "Patch"
                                 : parentDir.EndsWith("DLC", StringComparison.OrdinalIgnoreCase) ? "DLC"
                                 : "Main";

                    // Pull cue/gdi/m3u track refs and same-stem siblings (cue+bin etc.)
                    // so the game owns the whole set, not just the primary file.
                    var fileSet = FileSetResolver.Resolve(gamePath, listings);
                    var seenStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var member in fileSet.AllFiles)
                    {
                        if (!File.Exists(member)) continue;
                        if (!seenStems.Add(Path.GetFullPath(member))) continue;
                        var mi = new FileInfo(member);
                        files.Add(new GameFile
                        {
                            GameId = gameId,
                            RelativePath = GameFilePaths.StoredPathIn(parentDir, member),
                            Size = mi.Length,
                            DateAdded = DateTime.UtcNow,
                            FileType = fileType
                        });
                    }
                }
                else if (isDir)
                {
                    var rootDir = new DirectoryInfo(gamePath);
                    var gameFolderName = rootDir.Name;
                    foreach (var fi in rootDir.EnumerateFiles("*", SearchOption.AllDirectories).OrderBy(f => f.FullName, StringComparer.Ordinal))
                    {
                        if (fi.Name.StartsWith(".")) continue;
                        if (others != null && AtOrBelow(fi.FullName, others)) continue;
                        var relativePath = GameFilePaths.StoredPathIn(gamePath, fi.FullName);

                        // Classify file type from path context
                        string fileType = "Main";
                        string? version = null;
                        string? contentName = null;
                        string? titleId = null;
                        string? serial = null;

                        // Check explicit subfolder prefixes first
                        if (relativePath.StartsWith("Patches/", StringComparison.OrdinalIgnoreCase) ||
                            relativePath.StartsWith("Updates/", StringComparison.OrdinalIgnoreCase))
                        {
                            fileType = "Patch";
                        }
                        else if (relativePath.StartsWith("DLC/", StringComparison.OrdinalIgnoreCase) ||
                                 relativePath.StartsWith("DLCs/", StringComparison.OrdinalIgnoreCase))
                        {
                            fileType = "DLC";
                        }
                        else
                        {
                            // Check if file is inside a subfolder with DLC/Update keywords
                            var parentRelDir = Path.GetDirectoryName(relativePath)?.Replace('\\', '/');
                            if (!string.IsNullOrEmpty(parentRelDir))
                            {
                                var info = _titleCleaner.ClassifySupplementaryContent(fi.Name, gameFolderName);
                                var folderInfo = _titleCleaner.ClassifySupplementaryContent(parentRelDir);
                                if (folderInfo.FileType != "Main")
                                {
                                    fileType = folderInfo.FileType;
                                    contentName = parentRelDir;
                                }
                                else if (info.FileType != "Main")
                                {
                                    fileType = info.FileType;
                                }
                                version = info.Version ?? folderInfo.Version;
                                serial = info.Serial ?? folderInfo.Serial;
                                titleId = info.TitleId ?? folderInfo.TitleId;
                                if (fileType != "Main") contentName ??= info.ContentName;
                            }
                            else
                            {
                                // Root-level file: check if it's a generic update
                                var info = _titleCleaner.ClassifySupplementaryContent(fi.Name, gameFolderName);
                                if (info.FileType != "Main")
                                {
                                    fileType = info.FileType;
                                    version = info.Version;
                                    serial = info.Serial;
                                    titleId = info.TitleId;
                                    contentName = info.ContentName;
                                }
                            }
                        }

                        files.Add(new GameFile
                        {
                            GameId = gameId,
                            RelativePath = relativePath,
                            Size = fi.Length,
                            DateAdded = DateTime.UtcNow,
                            FileType = fileType,
                            Version = version,
                            ContentName = contentName,
                            TitleId = titleId,
                            Serial = serial
                        });
                    }
                }

                // An emptied folder clears its rows too
                if (files.Count > 0 || isDir)
                {
                    // Updates and DLC linked from elsewhere stay while their file is there
                    var folder = GameFilePaths.FilesFolder(gamePath);
                    var read = new HashSet<string>(files.Select(f => f.RelativePath));
                    files.AddRange((await _gameRepository.GetGameFilesAsync(gameId)).Where(f =>
                        f.FileType != "Main" && !read.Contains(f.RelativePath) && GameFilePaths.ResolveIn(folder, f.RelativePath) is { } file
                        && File.Exists(file) && (others == null || !AtOrBelow(file, others))));
                    await _gameRepository.SyncGameFilesAsync(gameId, files);
                    Log($"Synced {files.Count} file(s) for game ID {gameId}");
                }
            }
            catch (Exception ex)
            {
                Log($"Error syncing game files for ID {gameId}: {ex.Message}", LogLevel.Warning);
            }
        }

        private static readonly NLog.Logger _nlog = NLog.LogManager.GetLogger(Logging.AppLoggerService.ScannerMedia);

        private void Log(string message, LogLevel level = LogLevel.Info)
        {
            _debugLog?.Log(level, "Scanner", message);

            var nlogLevel = level switch
            {
                LogLevel.Debug => NLog.LogLevel.Debug,
                LogLevel.Warning => NLog.LogLevel.Warn,
                LogLevel.Error => NLog.LogLevel.Error,
                _ => NLog.LogLevel.Info
            };
            _nlog.Log(nlogLevel, message);
        }

        private void UpdateScanProgress(string? directory = null, string? file = null, int? filesScanned = null)
        {
            if (directory != null) _currentScanDirectory = directory;
            if (file != null) _currentScanFile = file;
            if (filesScanned.HasValue) _filesScannedCount = filesScanned.Value;
            
            _debugLog?.UpdateScanProgress(
                currentDirectory: CurrentScanDirectory,
                currentFile: CurrentScanFile,
                filesScanned: FilesScannedCount,
                gamesFound: GamesAddedCount,
                lastGameFound: LastGameFound
            );
        }

        private bool IsValidFile(string filePath, string[]? validExtensions)
        {
            var fileName = Path.GetFileName(filePath);
            if (fileName.StartsWith("._")) return false; // Skip macOS metadata
            
            // Ignore common tool directories for PS4 exploits to prevent false positives
            if (filePath.Contains("PPPwnGo", StringComparison.OrdinalIgnoreCase) || 
                filePath.Contains("GoldHEN", StringComparison.OrdinalIgnoreCase)) return false;

            // Explicitly Ignore known PS4 tools that are often in the folder
            if (fileName.Contains("PS4.Remote.PKG.Sender", StringComparison.OrdinalIgnoreCase) ||
                fileName.Contains("npcap", StringComparison.OrdinalIgnoreCase)) return false;

            var ext = Path.GetExtension(filePath);

            // Linux support for extensionless binaries
            bool isLinux = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Linux);
            if (isLinux && string.IsNullOrEmpty(ext))
            {
                // On Linux, we allow files without extensions as valid candidates
                // provided they aren't hidden files AND they pass magic byte check.
                if (fileName.StartsWith(".")) return false;
                
                return IsExecutableBinary(filePath);
            }

            if (string.IsNullOrEmpty(ext)) return false;

            // Platform whitelist beats the global blacklist - .bin is garbage
            // on PC but a real ROM on PS1/PS2/Saturn/MegaDrive.
            if (validExtensions != null)
                return validExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
            
            // Default mode (no platform extensions): reject blacklisted extensions
            if (_globalBlacklist.Contains(ext)) return false;

            return true;
        }


        private async Task<int> ResolvePlatformIdAsync(string? platformKey)
        {
            // 1. Try to match by FolderName from PlatformDefinitions first
            if (!string.IsNullOrEmpty(platformKey))
            {
                var platformByFolder = PlatformDefinitions.AllPlatforms
                    .FirstOrDefault(p => p.MatchesFolderName(platformKey));
                
                if (platformByFolder != null)
                {
                    Log($"[Platform] Resolved '{platformKey}' -> '{platformByFolder.Name}' (ID: {platformByFolder.Id})");
                    return platformByFolder.Id;
                }
            }

            // 2. Fallback: Map internal scanner key to PlatformDefinitions slug
            //    Internal keys from TitleCleanerService.GetPlatformFromExtension use
            //    non-standard names that don't match MatchesFolderName. Map them here.
            string resolvedSlug = platformKey?.ToLowerInvariant() switch
            {
                "pc_windows" => "pc",
                "nintendo_switch" => "switch",
                "xbox_series" => "xboxseriesx",
                "nintendo_64" => "n64",
                "gameboy_advance" => "gba",
                "gameboy_color" => "gbc",
                "gameboy" => "gb",
                "sega_genesis" => "megadrive",
                "master_system" => "mastersystem",
                "game_gear" => "gamegear",
                "pc_engine" => "pcengine",
                "retro_emulation" => null,
                "default" => null,
                _ => null
            };

            if (!string.IsNullOrEmpty(resolvedSlug))
            {
                var resolved = PlatformDefinitions.AllPlatforms
                    .FirstOrDefault(p => p.Slug.Equals(resolvedSlug, StringComparison.OrdinalIgnoreCase)
                                      || p.MatchesFolderName(resolvedSlug));
                if (resolved != null)
                {
                    Log($"[Platform] Resolved internal key '{platformKey}' -> '{resolved.Name}' (ID: {resolved.Id})");
                    return resolved.Id;
                }
            }

            // 3. Try dynamic lookup from DB by slug. Without a key there is nothing to look up.
            var dbSlug = resolvedSlug ?? platformKey;
            if (!string.IsNullOrEmpty(dbSlug))
            {
                try
                {
                    var dbId = await _gameRepository.GetPlatformIdBySlugAsync(dbSlug);
                    if (dbId.HasValue)
                    {
                        return dbId.Value;
                    }
                }
                catch (Exception ex)
                {
                    Log($"[Platform] Error looking up slug '{dbSlug}': {ex.Message}");
                }
            }

            // 4. Ultimate fallback: route to the Unknown sentinel so folder stays authoritative
            //    and the row surfaces in the review queue.
            Log($"[Platform] WARNING: Could not resolve platform for key '{platformKey}'. Routing to Unknown.");
            return UnresolvedPlatformIdFallback;
        }

        /// <summary>
        /// Walk parent directories of a file path to find a platform folder match.
        /// Returns the platform ID or null if no match found.
        /// </summary>
        private static int? ResolvePlatformFromPath(string? filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return null;
            try
            {
                var dir = Directory.Exists(filePath) ? new DirectoryInfo(filePath) : new DirectoryInfo(Path.GetDirectoryName(filePath)!);
                while (dir != null)
                {
                    var match = PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.MatchesFolderName(dir.Name));
                    if (match != null) return match.Id;
                    dir = dir.Parent;
                }
            }
            catch { }
            return null;
        }
        private bool IsExecutableBinary(string filePath)
        {
            try
            {
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (fs.Length < 4) return false;

                    byte[] buffer = new byte[4];
                    fs.Read(buffer, 0, 4);

                    // Check for ELF Header (0x7F, 'E', 'L', 'F')
                    if (buffer[0] == 0x7F && buffer[1] == 0x45 && buffer[2] == 0x4C && buffer[3] == 0x46)
                        return true;

                    // Check for Shebang '#!' (0x23, 0x21) - Common for shell scripts wrapper
                    if (buffer[0] == 0x23 && buffer[1] == 0x21)
                        return true;
                }
            }
            catch 
            {
                // If we can't read it (permissions, etc.), assume false to remain safe.
                return false;
            }

            return false;
        }

        private void AutoEnablePlatformsFromFolders(string libraryPath)
        {
            try
            {
                if (!Directory.Exists(libraryPath))
                {
                    return;
                }

                var directories = Directory.GetDirectories(libraryPath);
                var folderNames = directories.Select(d => Path.GetFileName(d)).ToList();

                if (folderNames.Count == 0)
                {
                    return;
                }

                Log($"[AutoPlatform] Checking {folderNames.Count} folders for platform auto-enable...");

                // Get all platforms from static definitions
                var allPlatforms = PlatformDefinitions.AllPlatforms;

                foreach (var folderName in folderNames)
                {
                    PlatformService.EnablePlatformByFolderName(folderName, allPlatforms);
                }

                Log($"[AutoPlatform] Platform auto-enable check completed.");
            }
            catch (Exception ex)
            {
                Log($"[AutoPlatform] Error during auto-enable: {ex.Message}");
            }
        }

        private async Task ScanSupplementaryFoldersAsync(string platformFolderPath, string platformKey, PlatformRule rule, List<Game> existingGames, System.Threading.CancellationToken ct)
        {
            try
            {
                // Each file linked here, by the game it went to
                var linkedTo = new Dictionary<string, int>(PathComparer);
                // The games a file may belong to, and their serials, once for all the files: the pass leaves the library as it is
                var platformId = PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.MatchesFolderName(platformKey))?.Id ?? 0;
                var platformGames = platformId > 0 ? existingGames.Where(g => g.PlatformId == platformId).ToList() : existingGames;
                var serials = new Dictionary<Game, string?>();
                var directories = Directory.GetDirectories(platformFolderPath);
                foreach (var dir in directories)
                {
                    ct.ThrowIfCancellationRequested();
                    var folderName = Path.GetFileName(dir);
                    if (!_supplementaryFolderNames.Contains(folderName)) continue;

                    Log($"[Supplementary] Scanning supplementary folder: {dir}");

                    // Determine default file type from folder name
                    var lowerFolder = folderName.ToLowerInvariant();
                    string defaultType = lowerFolder.Contains("dlc") && !lowerFolder.Contains("update") && !lowerFolder.Contains("patch")
                        ? "DLC"
                        : lowerFolder.Contains("update") || lowerFolder.Contains("patch")
                            ? "Patch"
                            : "Patch"; // Mixed folders like "Updates+DLCs" - classify per-file

                    // Collect all files (flat + subfolders up to 3 levels)
                    var allFiles = new List<string>();
                    CollectSupplementaryFiles(new DirectoryInfo(dir), allFiles, rule.Extensions, 0, 3);

                    // Also collect immediate subdirectories as potential DLC folders (e.g. "Call of Duty Ghosts - ALL DLC [BLES01945]")
                    var subDirs = new List<string>();
                    try { subDirs.AddRange(Directory.GetDirectories(dir)); } catch { }

                    int linked = 0;

                    // Process individual files
                    foreach (var filePath in allFiles)
                    {
                        ct.ThrowIfCancellationRequested();
                        var fileName = Path.GetFileName(filePath);
                        var info = _titleCleaner.ClassifySupplementaryContent(fileName);

                        // Override type if classification returned Main but folder context says otherwise
                        if (info.FileType == "Main" && defaultType != "Main")
                        {
                            // Mixed folder: use folder context default
                            info.FileType = defaultType;
                        }

                        // Try to find the parent game
                        var parentGame = FindParentGame(info, platformGames, serials);
                        if (parentGame != null)
                        {
                            var fi = new FileInfo(filePath);
                            var gameFile = new GameFile
                            {
                                GameId = parentGame.Id,
                                RelativePath = GameFilePaths.StoredPath(parentGame.Path, filePath),
                                Size = fi.Length,
                                DateAdded = DateTime.UtcNow,
                                FileType = info.FileType,
                                Version = info.Version,
                                ContentName = info.ContentName,
                                TitleId = info.TitleId,
                                Serial = info.Serial
                            };

                            try
                            {
                                await _gameRepository.UpsertGameFilesAsync(parentGame.Id, new List<GameFile> { gameFile });
                                linkedTo[fi.FullName] = parentGame.Id;
                                linked++;
                                Log($"[Supplementary] Linked '{fileName}' -> '{parentGame.Title}' as {info.FileType}");
                            }
                            catch (Exception ex)
                            {
                                Log($"[Supplementary] Error linking '{fileName}': {ex.Message}", LogLevel.Warning);
                            }
                        }
                        else
                        {
                            Log($"[Supplementary] No parent game found for '{fileName}' (Serial: {info.Serial}, TitleId: {info.TitleId}, Title: {info.CleanParentTitle})");

                            if (_reviewService != null)
                            {
                                _reviewService.Add(new ReviewItem
                                {
                                    FilePaths = new List<string> { filePath },
                                    DetectedPlatformKey = platformKey,
                                    DetectedTitle = info.CleanParentTitle ?? fileName,
                                    DiskName = fileName,
                                    Serial = info.Serial,
                                    Reason = ReviewReason.PlatformAmbiguous,
                                    ReasonDetail = $"Supplementary content could not be matched to any game. Type: {info.FileType}, File: {filePath}"
                                });
                            }
                        }
                    }

                    // Process subdirectories as DLC bundles (e.g. "Game Name - ALL DLC [SERIAL]")
                    foreach (var subDir in subDirs)
                    {
                        ct.ThrowIfCancellationRequested();
                        var subFolderName = Path.GetFileName(subDir);
                        var info = _titleCleaner.ClassifySupplementaryContent(subFolderName);
                        if (info.FileType == "Main") info.FileType = "DLC"; // Subfolder in supplementary = DLC

                        var parentGame = FindParentGame(info, platformGames, serials);
                        if (parentGame != null)
                        {
                            // Add all files in this DLC subfolder to the parent game
                            var dlcFiles = new List<GameFile>();
                            var dlcPaths = new List<string>();
                            try
                            {
                                var folder = GameFilePaths.FilesFolder(parentGame.Path);
                                foreach (var fi in new DirectoryInfo(subDir).EnumerateFiles("*", SearchOption.AllDirectories))
                                {
                                    if (fi.Name.StartsWith(".")) continue;
                                    dlcPaths.Add(fi.FullName);
                                    dlcFiles.Add(new GameFile
                                    {
                                        GameId = parentGame.Id,
                                        RelativePath = GameFilePaths.StoredPathIn(folder, fi.FullName),
                                        Size = fi.Length,
                                        DateAdded = DateTime.UtcNow,
                                        FileType = info.FileType,
                                        Version = info.Version,
                                        ContentName = subFolderName,
                                        TitleId = info.TitleId,
                                        Serial = info.Serial
                                    });
                                }
                            }
                            catch (Exception ex)
                            {
                                Log($"[Supplementary] Error enumerating DLC folder '{subFolderName}': {ex.Message}", LogLevel.Warning);
                            }

                            if (dlcFiles.Count > 0)
                            {
                                try
                                {
                                    await _gameRepository.UpsertGameFilesAsync(parentGame.Id, dlcFiles);
                                    foreach (var path in dlcPaths) linkedTo[path] = parentGame.Id;
                                    linked += dlcFiles.Count;
                                    Log($"[Supplementary] Linked DLC folder '{subFolderName}' ({dlcFiles.Count} files) -> '{parentGame.Title}'");
                                }
                                catch (Exception ex)
                                {
                                    Log($"[Supplementary] Error syncing DLC folder: {ex.Message}", LogLevel.Warning);
                                }
                            }
                        }
                        else
                        {
                            Log($"[Supplementary] No parent game found for DLC folder '{subFolderName}'");
                        }
                    }

                    Log($"[Supplementary] Finished '{folderName}': linked {linked} file(s) to existing games");
                }

                await UnlinkFromOtherGamesAsync(linkedTo, existingGames, platformKey);
            }
            catch (Exception ex)
            {
                Log($"[Supplementary] Error scanning supplementary folders in '{platformFolderPath}': {ex.Message}", LogLevel.Warning);
            }
        }

        // A file linked to a game here is no other game's of the platform any more, as when a better match was added since.
        // The platform's linked rows are read once and each resolved against its own game.
        internal async Task UnlinkFromOtherGamesAsync(Dictionary<string, int> linkedTo, List<Game> existingGames, string platformKey)
        {
            var platformId = PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.MatchesFolderName(platformKey))?.Id ?? 0;
            if (linkedTo.Count == 0 || platformId == 0) return;

            var folders = new Dictionary<int, string?>();
            foreach (var game in existingGames.Where(g => g.PlatformId == platformId))
            {
                try { folders[game.Id] = GameFilePaths.FilesFolder(game.Path); }
                catch (Exception ex) when (IsPathError(ex)) { }
            }

            var stale = new List<int>();
            foreach (var row in await _gameRepository.GetSupplementaryFilesAsync(folders.Keys))
            {
                string? full;
                try { full = GameFilePaths.ResolveIn(folders[row.GameId], row.RelativePath); }
                catch (Exception ex) when (IsPathError(ex)) { continue; }
                if (full != null && linkedTo.TryGetValue(full, out var owner) && owner != row.GameId) stale.Add(row.Id);
            }

            var unlinked = await _gameRepository.RemoveGameFilesAsync(stale);
            if (unlinked.Count > 0)
                Log($"[Supplementary] Unlinked files from {unlinked.Count} game(s) they no longer belong to");
        }

        private void CollectSupplementaryFiles(DirectoryInfo dir, List<string> results, string[]? extensions, int depth, int maxDepth)
        {
            if (depth > maxDepth || !dir.Exists) return;
            if (dir.Name.StartsWith(".") || _folderBlacklist.Contains(dir.Name)) return;

            try
            {
                foreach (var file in dir.EnumerateFiles())
                {
                    if (file.Name.StartsWith(".")) continue;
                    if (extensions != null ? !extensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase) : _globalBlacklist.Contains(file.Extension)) continue;
                    results.Add(file.FullName);
                }

                // Only recurse into subdirectories at depth 0 (the supplementary folder itself)
                // Subdirectories at depth 0 are DLC bundles handled separately
                if (depth > 0)
                {
                    foreach (var sub in dir.EnumerateDirectories())
                    {
                        CollectSupplementaryFiles(sub, results, extensions, depth + 1, maxDepth);
                    }
                }
            }
            catch { }
        }

        // For each game on the platform, scan its own folder for Patches/DLC subfolders
        // and link those files. Single-file games at platform root are skipped here.
        private async Task ScanInGameSupplementaryFoldersAsync(string platformFolderPath, string platformKey, System.Threading.CancellationToken ct)
        {
            try
            {
                int platformId = 0;
                var platDef = PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.MatchesFolderName(platformKey));
                if (platDef != null) platformId = platDef.Id;
                if (platformId == 0) return;

                // The platform's games as stored now, not the whole library
                var platformGames = (await _gameRepository.GetAllPagedAsync(1, int.MaxValue, platformId)).Items
                    .Where(g => !string.IsNullOrEmpty(g.Path))
                    .Select(g => new Game { Id = g.Id, Title = g.Title, PlatformId = g.PlatformId, Path = g.Path })
                    .ToList();
                var paths = SortedPaths(platformGames);
                var normalizedPlatformRoot = Path.GetFullPath(platformFolderPath).TrimEnd(Path.DirectorySeparatorChar);

                foreach (var game in platformGames)
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrEmpty(game.Path)) continue;

                    string gameFolder;
                    if (Directory.Exists(game.Path))
                    {
                        gameFolder = game.Path;
                    }
                    else if (File.Exists(game.Path))
                    {
                        gameFolder = Path.GetDirectoryName(game.Path) ?? string.Empty;
                    }
                    else
                    {
                        continue;
                    }

                    var normalizedGameFolder = Path.GetFullPath(gameFolder).TrimEnd(Path.DirectorySeparatorChar);
                    // single file at platform root: handled by the platform-level scanner
                    if (string.Equals(normalizedGameFolder, normalizedPlatformRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    // Nor a folder the file shares with other games: what lies there is not all its own
                    if (!SamePath(gameFolder, game.Path) && AnyOtherUnder(paths, game.Id, normalizedGameFolder))
                    {
                        continue;
                    }

                    string[] subDirs;
                    try { subDirs = Directory.GetDirectories(gameFolder); }
                    catch { continue; }

                    foreach (var subDir in subDirs)
                    {
                        ct.ThrowIfCancellationRequested();
                        var subName = Path.GetFileName(subDir);
                        if (!_supplementaryFolderNames.Contains(subName)) continue;

                        var lowerSub = subName.ToLowerInvariant();
                        string defaultType = lowerSub.Contains("dlc") && !lowerSub.Contains("update") && !lowerSub.Contains("patch")
                            ? "DLC"
                            : "Patch";

                        await LinkInGameSupplementaryAsync(game, subDir, defaultType, gameFolder, ct);
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log($"[Supplementary] In-game scan error in '{platformFolderPath}': {ex.Message}", LogLevel.Warning);
            }
        }

        private async Task LinkInGameSupplementaryAsync(Game parent, string supplementaryDir, string defaultType, string gameFolder, System.Threading.CancellationToken ct)
        {
            var linked = new List<GameFile>();

            // loose files directly inside (Battlefield Vietnam/Patches/*.exe)
            try
            {
                foreach (var fi in new DirectoryInfo(supplementaryDir).EnumerateFiles())
                {
                    ct.ThrowIfCancellationRequested();
                    if (fi.Name.StartsWith(".")) continue;
                    var info = _titleCleaner.ClassifySupplementaryContent(fi.Name);
                    if (info.FileType == "Main") info.FileType = defaultType;

                    linked.Add(new GameFile
                    {
                        GameId = parent.Id,
                        RelativePath = GameFilePaths.StoredPathIn(gameFolder, fi.FullName),
                        Size = fi.Length,
                        DateAdded = DateTime.UtcNow,
                        FileType = info.FileType,
                        Version = info.Version,
                        ContentName = info.ContentName ?? fi.Name,
                        TitleId = info.TitleId,
                        Serial = info.Serial
                    });
                }
            }
            catch { }

            // bundled subfolders (Imperator Rome/Patch/Update v1.2.0/...)
            try
            {
                foreach (var bundleDir in Directory.GetDirectories(supplementaryDir))
                {
                    ct.ThrowIfCancellationRequested();
                    var bundleName = Path.GetFileName(bundleDir);
                    var bundleInfo = _titleCleaner.ClassifySupplementaryContent(bundleName);
                    if (bundleInfo.FileType == "Main") bundleInfo.FileType = defaultType;

                    foreach (var fi in new DirectoryInfo(bundleDir).EnumerateFiles("*", SearchOption.AllDirectories))
                    {
                        if (fi.Name.StartsWith(".")) continue;
                        linked.Add(new GameFile
                        {
                            GameId = parent.Id,
                            RelativePath = GameFilePaths.StoredPathIn(gameFolder, fi.FullName),
                            Size = fi.Length,
                            DateAdded = DateTime.UtcNow,
                            FileType = bundleInfo.FileType,
                            Version = bundleInfo.Version,
                            ContentName = bundleName,
                            TitleId = bundleInfo.TitleId,
                            Serial = bundleInfo.Serial
                        });
                    }
                }
            }
            catch { }

            if (linked.Count == 0) return;

            try
            {
                await _gameRepository.UpsertGameFilesAsync(parent.Id, linked);
                Log($"[Supplementary] Linked {linked.Count} in-game file(s) under '{Path.GetFileName(supplementaryDir)}' -> '{parent.Title}'");
            }
            catch (Exception ex)
            {
                Log($"[Supplementary] Sync failed for '{parent.Title}': {ex.Message}", LogLevel.Warning);
            }
        }

        // platformGames: the games of the scanned platform (the library when it is none); serials: what their names
        // gave so far
        private Game? FindParentGame(TitleCleanerService.SupplementaryContentInfo info, List<Game> platformGames, Dictionary<Game, string?> serials)
        {
            // Strategy 1: Serial match (PS3/PS4/PS5 - highest confidence)
            if (!string.IsNullOrEmpty(info.Serial))
            {
                // Check if any existing game has this serial in its path or GameFiles
                foreach (var game in platformGames)
                {
                    if (!string.IsNullOrEmpty(game.Path) &&
                        game.Path.Contains(info.Serial, StringComparison.OrdinalIgnoreCase))
                    {
                        return game;
                    }
                }

                // Also try serial extracted from the game's own title cleaning
                foreach (var game in platformGames)
                {
                    if (!serials.TryGetValue(game, out var gameSerial))
                        serials[game] = gameSerial = _titleCleaner.CleanGameTitle(Path.GetFileName(game.Path ?? game.Title)).Serial;
                    if (!string.IsNullOrEmpty(gameSerial) &&
                        gameSerial.Equals(info.Serial, StringComparison.OrdinalIgnoreCase))
                    {
                        return game;
                    }
                }
            }

            // Strategy 2: Switch TitleID match (by the base game's TitleID)
            if (!string.IsNullOrEmpty(info.BaseTitleId))
            {
                foreach (var game in platformGames)
                {
                    // A game folder named without the TitleID has it in its game file
                    if ((game.Path?.Contains(info.BaseTitleId, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (game.ExecutablePath?.Contains(info.BaseTitleId, StringComparison.OrdinalIgnoreCase) ?? false))
                    {
                        return game;
                    }
                }
            }

            // Strategy 3: Fuzzy title match
            if (!string.IsNullOrEmpty(info.CleanParentTitle) && info.CleanParentTitle.Length >= 3)
            {
                Game? bestMatch = null;
                double bestScore = 0;
                // "Doom Eternal Ancient Gods" names Doom and Doom Eternal: the title closest in length is meant
                int bestApart = 0;

                foreach (var game in platformGames)
                {
                    var score = ParentTitleScore(info.CleanParentTitle, game.Title);
                    var apart = Math.Abs(info.CleanParentTitle.Length - game.Title.Length);
                    if (score > bestScore || (score == bestScore && apart < bestApart))
                    {
                        bestScore = score;
                        bestMatch = game;
                        bestApart = apart;
                    }
                }

                if (bestMatch != null && bestScore >= 0.75)
                {
                    return bestMatch;
                }
            }

            return null;
        }

        // A title within the other counts as one only as whole words: "Doom" is not in "Doomsday Hunters"
        internal static double ParentTitleScore(string name, string title)
        {
            var (part, whole) = name.Length < title.Length ? (name, title) : (title, name);
            return whole.Contains(part, StringComparison.OrdinalIgnoreCase)
                && !Regex.IsMatch(whole, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(part)}(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                ? (double)part.Length / whole.Length
                : TitleCleanerService.ComputeSimilarity(name, title);
        }

        private async Task CleanupAndResyncPlatformAsync(string platformFolderPath, string platformKey, List<Game> existingGames, System.Threading.CancellationToken ct)
        {
            int platformId = 0;
            var platDef = PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.MatchesFolderName(platformKey));
            if (platDef != null) platformId = platDef.Id;
            if (platformId == 0) return;

            var normalizedFolder = Path.GetFullPath(platformFolderPath).TrimEnd(Path.DirectorySeparatorChar);

            var platformGames = new List<Game>();
            foreach (var game in existingGames)
            {
                if (game.PlatformId != platformId || string.IsNullOrEmpty(game.Path)) continue;

                // Only process games whose paths are under this platform folder
                string gamePath;
                try { gamePath = Path.GetFullPath(game.Path); }
                catch { continue; }

                if (gamePath.StartsWith(normalizedFolder, StringComparison.OrdinalIgnoreCase))
                    platformGames.Add(game);
            }

            var libraryContent = LibraryContent(existingGames);
            // A game added by this scan wasn't there yet
            var results = platformGames
                .Select(g => (Game: g, Content: libraryContent.TryGetValue(g.Id, out var c) ? c : CheckContent(g, Roots)))
                .ToList();

            var (flagged, cleared, promoted, resynced, unknown, _) = await ApplyContentToGamesAsync(results, existingGames, ct);

            if (flagged > 0 || cleared > 0 || promoted > 0 || resynced > 0 || unknown > 0)
                Log($"[Cleanup] Platform '{platformKey}': flagged {flagged}, cleared {cleared}, promoted {promoted}, resynced {resynced}, unknown {unknown}");
        }

        // Stores what was found on disk for each game on the current row. A loss is checked once more
        // right before it is stored, and only lands while the row still points at the checked path,
        // so an import that landed meanwhile wins. Rows are written even when the scan's copy looks
        // unchanged, because that copy may be stale. With the scan's list, resync, the games' files are read again too.
        private async Task<(int Flagged, int Cleared, int Promoted, int Resynced, int Unknown, List<int> GoneIds)> ApplyContentToGamesAsync(
            List<(Game Game, GameContent Content)> results, List<Game>? resync, System.Threading.CancellationToken ct)
        {
            var roots = Roots;
            int flagged = 0, cleared = 0, promoted = 0, resynced = 0, unknown = 0;
            var goneIds = new List<int>();
            // Each folder is read once for the file sets of all the games in it
            var listings = new Dictionary<string, ILookup<string, string>>(StringComparer.Ordinal);
            var now = DateTime.UtcNow;

            foreach (var (game, found) in results)
            {
                ct.ThrowIfCancellationRequested();

                var content = found == GameContent.Present || found == GameContent.Unknown ? found : CheckContent(game, roots);
                if (content == GameContent.Unknown)
                {
                    unknown++;
                }
                else
                {
                    var stored = await _gameRepository.ApplyContentStateAsync(game.Id, content, now, game.Path);
                    if (stored == null) continue;
                    var (changed, status, since) = stored.Value;
                    if (changed && status == GameStatus.Missing) flagged++;
                    else if (changed && game.MissingSince != null) cleared++;
                    else if (changed) promoted++;
                    game.Status = status;
                    game.MissingSince = since;
                }

                if (content == GameContent.Gone)
                {
                    goneIds.Add(game.Id);
                }
                else if (resync != null && content != GameContent.Unknown)
                {
                    var others = OthersIn(game, resync, listings);
                    await SyncGameFilesFromDisk(game.Id, game.Path, listings, others);
                    resynced++;
                    // It must not keep the other games' files from being deleted or moved with them. A file that is
                    // missing or outside the folder may be its own.
                    var runs = game.ExecutablePath;
                    if (others?.Count > 0 && Within(runs, game.Path) && (AtOrBelow(Path.GetFullPath(runs!), others)
                        || (File.Exists(runs) && !RunsAGame(game, _gamePaths.GetValue(resync, games => new GamePaths(games))))))
                    {
                        Log($"[Cleanup] '{game.Title}' has all of {game.Path} and no longer runs {runs}, which is no game of its own");
                        await UpdateGameAsync(game, resync, g => { if (g.ExecutablePath == runs) g.ExecutablePath = null; });
                    }
                }
            }

            return (flagged, cleared, promoted, resynced, unknown, goneIds);
        }

        // For a game that still has a whole platform folder or container: the other games in there, with the files each takes along
        private static HashSet<string>? OthersIn(Game game, List<Game> existingGames, Dictionary<string, ILookup<string, string>> listings)
        {
            if (!Directory.Exists(game.Path) || !IsShared(game.Path)) return null;
            return existingGames.Where(g => Within(g.Path, game.Path) && !SamePath(g.Path, game.Path))
                .SelectMany(g => File.Exists(g.Path) ? FileSetResolver.Resolve(g.Path, listings).AllFiles : new List<string> { g.Path! })
                .Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p))).ToHashSet(PathComparer);
        }

        private List<(Game Game, GameContent Content)> CheckAllLogged(IReadOnlyList<Game> games)
        {
            var held = new List<string>();
            var results = CheckAll(games, Roots, held);
            foreach (var entry in held)
                Log($"[Cleanup] {entry} games look missing at once; nothing flagged. Check that the library is mounted.", LogLevel.Warning);
            return results;
        }

        // Walks every DB row, compares stored PlatformId against what the path
        // says, and fixes mismatches. Returns (healed, dupesDropped, dropped-set).
        // Split out from the full orphan sweep so it can be called ad-hoc
        // without touching the Missing-flag lifecycle.
        public async Task<(int healed, int dupesDropped, int mergedDuplicates)> HealWrongPlatformsAsync(System.Threading.CancellationToken ct = default)
        {
            // The columns the heal reads, once: the pruned rows are left out of what follows
            var all = await _gameRepository.GetProblemRowsAsync();

            // first sweep: drop rows pointing inside .psvita / .ps4 etc.
            int prunedOrphans = 0;
            var pruned = new HashSet<int>();
            try
            {
                var roots = Roots;
                foreach (var g in all)
                {
                    ct.ThrowIfCancellationRequested();
                    // Only below a library root: a folder above it that is named like a container is not one
                    if (!TitleCleanerService.IsContainerOrphanPath(LibraryPaths.BelowRoot(g.Path, roots))) continue;
                    try
                    {
                        await _gameRepository.DeleteAsync(g.Id);
                        pruned.Add(g.Id);
                        prunedOrphans++;
                        Log($"[Heal] Pruned container orphan id={g.Id} path='{g.Path}'");
                    }
                    catch (Exception ex) { Log($"[Heal] Prune failed id={g.Id}: {ex.Message}", LogLevel.Warning); }
                }
                if (prunedOrphans > 0) Log($"[Heal] Container orphan pass: pruned {prunedOrphans}");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Log($"[Heal] Container orphan pass skipped: {ex.Message}", LogLevel.Warning); }
            all.RemoveAll(g => pruned.Contains(g.Id));

            int healed = 0;
            int dupesDropped = prunedOrphans;

            var live = new Dictionary<(string, int, string), HashSet<int>>();
            foreach (var g in all)
            {
                var key = (g.Title?.ToLowerInvariant() ?? string.Empty, g.PlatformId, RegionKey(g.Region));
                if (!live.TryGetValue(key, out var set)) { set = new HashSet<int>(); live[key] = set; }
                set.Add(g.Id);
            }
            var igdbIds = all.Where(g => g.IgdbId != null).Select(g => (g.IgdbId!.Value, g.PlatformId)).ToHashSet();
            // Rows whose title or IGDB id the right platform has (unique indexes): the merge below takes them as rows of it
            var waiting = new Dictionary<int, int>();

            foreach (var g in all)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(g.Path)) continue;

                // The path is looked at only when it names another platform
                var pathPlatform = PlatformDefinitions.ResolvePlatformFromPath(g.Path);
                if (pathPlatform == null || pathPlatform.Id == g.PlatformId) continue;

                bool pathExists;
                try { pathExists = Directory.Exists(g.Path) || File.Exists(g.Path); }
                catch { continue; }
                if (!pathExists) continue;

                var titleKey = g.Title?.ToLowerInvariant() ?? string.Empty;
                var regionKey = RegionKey(g.Region);
                var hasLiveCollision = (live.TryGetValue((titleKey, pathPlatform.Id, regionKey), out var set)
                    && set.Any(id => id != g.Id))
                    || (g.IgdbId != null && igdbIds.Contains((g.IgdbId.Value, pathPlatform.Id)));

                if (!hasLiveCollision)
                {
                    Log($"[Heal] Correcting platform for '{g.Title}' (id={g.Id}): {g.PlatformId} → {pathPlatform.Id} ({pathPlatform.Name}) based on path '{g.Path}'");
                    try
                    {
                        if (await _gameRepository.UpdateFieldsAsync(g.Id, x => x.PlatformId = pathPlatform.Id) != null)
                        {
                            healed++;
                            if (live.TryGetValue((titleKey, g.PlatformId, regionKey), out var oldSet)) oldSet.Remove(g.Id);
                            if (!live.TryGetValue((titleKey, pathPlatform.Id, regionKey), out var newSet))
                            { newSet = new HashSet<int>(); live[(titleKey, pathPlatform.Id, regionKey)] = newSet; }
                            newSet.Add(g.Id);
                            if (g.IgdbId != null)
                            {
                                igdbIds.Remove((g.IgdbId.Value, g.PlatformId));
                                igdbIds.Add((g.IgdbId.Value, pathPlatform.Id));
                            }
                        }
                    }
                    catch (Exception ex) { Log($"[Heal] Update failed id={g.Id}: {ex.Message}", LogLevel.Warning); }
                }
                else
                {
                    Log($"[Heal] '{g.Title}' (id={g.Id}, platform={g.PlatformId}) belongs on platform {pathPlatform.Id}, which has an entry of its title or IGDB id");
                    waiting[g.Id] = pathPlatform.Id;
                }
            }

            if (healed > 0 || dupesDropped > 0)
                Log($"[Heal] Platform heal pass: healed {healed}, duplicates dropped {dupesDropped}");
            // Same-platform duplicates (cue/bin pairs etc.) skip the loop
            // above. Catch them via path-stem / title / igdb clustering.
            int mergedDuplicates = 0;
            if (_mergeService != null)
            {
                try
                {
                    var mergeResult = await _mergeService.MergeAsync(waiting, ct);
                    mergedDuplicates = mergeResult.RowsMerged;
                    if (mergeResult.RowsMerged > 0)
                        Log($"[Heal] Merged {mergeResult.RowsMerged} duplicate game row(s) across {mergeResult.ClustersFound} cluster(s).");
                }
                catch (OperationCanceledException) { throw; }
                catch (System.Exception ex) { Log($"[Heal] Duplicate merge skipped: {ex.Message}", LogLevel.Warning); }
            }

            return (healed, dupesDropped, mergedDuplicates);
        }

        private async Task GlobalOrphanSweepAsync(Configuration.MediaSettings settings, System.Threading.CancellationToken ct)
        {
            try
            {
                // Platform heal runs first so the Missing pass sees corrected rows.
                var (healed, dupesDropped, _) = await HealWrongPlatformsAsync(ct);

                var all = (await _gameRepository.GetAllLightAsync()).Where(g => !string.IsNullOrEmpty(g.Path)).ToList();
                var (flagged, cleared, promoted, _, unknown, goneIds) = await ApplyContentToGamesAsync(CheckAllLogged(all), resync: null, ct);

                // Only unmonitored rows whose path is gone in this pass; a monitored game stays wanted.
                int purged = 0;
                if (settings.MissingRetentionDays > 0)
                {
                    var threshold = DateTime.UtcNow.AddDays(-settings.MissingRetentionDays);
                    purged = await _gameRepository.DeleteMissingOlderThanAsync(threshold, goneIds);
                }

                if (flagged > 0 || cleared > 0 || promoted > 0 || purged > 0 || healed > 0 || dupesDropped > 0)
                    Log($"[OrphanSweep] flagged {flagged}, cleared {cleared}, promoted {promoted}, unknown {unknown}, purged {purged}, healed {healed}, duplicates dropped {dupesDropped} (retention={settings.MissingRetentionDays}d)");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log($"[OrphanSweep] skipped: {ex.Message}", LogLevel.Warning);
            }
        }

        private List<(string FolderPath, Platform Platform)> DetectPlatformSubfolders(string libraryPath)
        {
            var result = new List<(string, Platform)>();
            
            try
            {
                if (!Directory.Exists(libraryPath))
                {
                    return result;
                }

                var directories = Directory.GetDirectories(libraryPath);
                var allPlatforms = PlatformDefinitions.AllPlatforms;

                foreach (var dir in directories)
                {
                    var folderName = Path.GetFileName(dir);
                    
                    // Check if folder name matches a platform FolderName or Slug
                    var matchedPlatform = allPlatforms.FirstOrDefault(p => 
                        p.MatchesFolderName(folderName));
                    
                    if (matchedPlatform != null)
                    {
                        result.Add((dir, matchedPlatform));
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"[AutoPlatform] Error detecting platform subfolders: {ex.Message}");
            }

            return result;
        }
    }
}
