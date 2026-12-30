using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using RetroArr.Api.V3.Auth;
using RetroArr.Core.Configuration;
using RetroArr.Core.Data;
using RetroArr.Core.Games;

namespace RetroArr.Api.V3.Emulator
{
    [ApiController]
    [Route("api/v3/[controller]")]
    public class EmulatorController : ControllerBase
    {
        private static readonly NLog.Logger _logger = NLog.LogManager.GetLogger(RetroArr.Core.Logging.AppLoggerService.General);
        private readonly RetroArrDbContext _context;

        // Supported extensions for web emulation
        private static readonly string[] SupportedExtensions = new[]
        {
            // Nintendo
            ".nes", ".fds", ".sfc", ".smc", ".z64", ".n64", ".v64",
            ".gb", ".gbc", ".gba", ".nds", ".vb",
            // Sega
            ".sms", ".md", ".gen", ".smd", ".gg", ".32x",
            // Sony
            ".cue", ".bin", ".iso", ".pbp", ".cso", ".chd",
            // Atari
            ".a26", ".a52", ".a78", ".lnx", ".j64",
            // Other
            ".pce", ".zip", ".7z"
        };

        // PlatformDefinitions.Id to EmulatorJS core mapping
        // IMPORTANT: Keys are internal Platform IDs from PlatformDefinitions, NOT IGDB IDs
        private static readonly System.Collections.Generic.Dictionary<int, string> PlatformIdToCore = new()
        {
            // Nintendo
            { 40, "nes" },      // NES (PlatformDefinitions.Id=40)
            { 41, "snes" },     // SNES (PlatformDefinitions.Id=41)
            { 42, "n64" },      // N64 (PlatformDefinitions.Id=42)
            { 48, "nes" },      // Famicom Disk System (PlatformDefinitions.Id=48, uses NES core)
            { 49, "snes" },     // Super Famicom (PlatformDefinitions.Id=49, uses SNES core)
            { 50, "gb" },       // Game Boy (PlatformDefinitions.Id=50)
            { 51, "gb" },       // Game Boy Color (PlatformDefinitions.Id=51, uses GB core)
            { 52, "gba" },      // Game Boy Advance (PlatformDefinitions.Id=52)
            { 53, "nds" },      // Nintendo DS (PlatformDefinitions.Id=53)
            { 55, "vb" },       // Virtual Boy (PlatformDefinitions.Id=55)
            // Sega
            { 61, "segaMS" },   // Master System (PlatformDefinitions.Id=61)
            { 62, "segaMD" },   // Mega Drive / Genesis (PlatformDefinitions.Id=62)
            { 63, "segaCD" },   // Sega CD (PlatformDefinitions.Id=63)
            { 64, "sega32x" },  // 32X (PlatformDefinitions.Id=64)
            { 65, "segaGG" },   // Game Gear (PlatformDefinitions.Id=65)
            { 66, "segaSaturn" }, // Saturn (PlatformDefinitions.Id=66)
            // Sony
            { 20, "psx" },      // PlayStation 1 (PlatformDefinitions.Id=20)
            { 25, "psp" },      // PSP (PlatformDefinitions.Id=25)
            // Atari
            { 80, "atari2600" }, // Atari 2600 (PlatformDefinitions.Id=80)
            { 81, "atari5200" }, // Atari 5200 (PlatformDefinitions.Id=81)
            { 82, "atari7800" }, // Atari 7800 (PlatformDefinitions.Id=82)
            { 83, "jaguar" },   // Atari Jaguar (PlatformDefinitions.Id=83)
            { 85, "lynx" },     // Atari Lynx (PlatformDefinitions.Id=85)
            // Arcade / Other
            { 100, "arcade" },  // Arcade MAME (PlatformDefinitions.Id=100)
            { 90, "pce" },      // PC Engine / TurboGrafx-16 (PlatformDefinitions.Id=90)
        };

        private readonly ConfigurationService _configService;

        // BIOS files by PlatformDefinitions.Id, under the names the platform's core opens
        private static readonly Dictionary<int, string[]> PlatformBiosFiles = new()
        {
            { 20, new[] { "scph5500.bin", "scph5501.bin", "scph5502.bin", "scph7001.bin", "scph1001.bin", "scph101.bin", "psxonpsp660.bin", "ps1_rom.bin" } },
            { 48, new[] { "disksys.rom" } },
            { 50, new[] { "gb_bios.bin" } },
            { 51, new[] { "gbc_bios.bin" } },
            { 52, new[] { "gba_bios.bin" } },
            { 53, new[] { "bios7.bin", "bios9.bin", "firmware.bin" } },
            { 63, new[] { "bios_CD_U.bin", "bios_CD_E.bin", "bios_CD_J.bin" } },
            { 66, new[] { "saturn_bios.bin", "sega_101.bin", "mpr-17933.bin" } },
            { 81, new[] { "5200.rom" } },
            { 82, new[] { "7800 BIOS (U).rom", "7800 BIOS (E).rom" } },
            { 85, new[] { "lynxboot.img" } },
            { 90, new[] { "syscard3.pce" } },
            { 100, new[] { "neogeo.zip" } },
        };

        // Games that do not start without one of these files. Taken from the cores' own loading code: their info files
        // call every BIOS optional, because the same cores also run systems without one.
        private static bool NeedsBios(int platformId, string romPath) => platformId switch
        {
            48 or 63 => true,
            90 => Path.GetExtension(romPath).ToLower() is ".cue" or ".chd", // only the CD games
            _ => false
        };

        // Whitelist of BIOS filenames that can be served. Anything else is rejected.
        private static readonly HashSet<string> KnownBiosFiles = new(PlatformBiosFiles.Values.SelectMany(f => f), StringComparer.OrdinalIgnoreCase)
        {
            // No core of the player opens these
            "sgb_bios.bin", "mpr-18811-mx1.bin", "mpr-19367-mx1.bin",
            "3do_bios.bin", "PSP_bios.bin", "pcfx.rom", "pce-cd-bios.bin"
        };

        private readonly ApiKeyService _apiKeyService;

        public EmulatorController(RetroArrDbContext context, ConfigurationService configService, ApiKeyService apiKeyService)
        {
            _context = context;
            _configService = configService;
            _apiKeyService = apiKeyService;
        }

        // The configured folder first; older versions reported the one below emulatorjs
        private string[] BiosDirectories()
        {
            var mediaSettings = _configService.LoadMediaSettings();
            var biosDir = string.IsNullOrWhiteSpace(mediaSettings.BiosPath)
                ? Path.Combine(_configService.GetConfigDirectory(), "bios")
                : mediaSettings.BiosPath;
            return new[] { biosDir, Path.Combine(EmulatorJsPath, "bios") }.Distinct().ToArray();
        }

        // The BIOS files of each folder, read once per request
        private List<string[]> ReadBiosFolders(string[] dirs)
        {
            var isPrivate = PrivateFiles();
            return dirs.Select(dir =>
            {
                try
                {
                    return Directory.GetFiles(dir).Where(f => KnownBiosFiles.Contains(Path.GetFileName(f)) && IsInsideLibrary(f, dir)
                        && MayServe(f, new[] { Path.GetExtension(f) }, isPrivate)).ToArray();
                }
                catch (DirectoryNotFoundException) { return Array.Empty<string>(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.Warn($"[EmulatorJS] Could not read the BIOS folder {dir}: {ex.Message}");
                    return Array.Empty<string>();
                }
            }).ToList();
        }

        // Dumps are often named in capitals. In one folder the exact name wins.
        private static string? FindBios(List<string[]> folders, string filename) =>
            folders.Select(files => files
                    .Where(f => Path.GetFileName(f).Equals(filename, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(f => Path.GetFileName(f) == filename).FirstOrDefault())
                .FirstOrDefault(f => f != null);

        // With the name the core asks for, whatever case the file has
        private List<(string Name, string File)> FindPlatformBios(int platformId)
        {
            var folders = ReadBiosFolders(BiosDirectories());
            return PlatformBiosFiles.GetValueOrDefault(platformId, Array.Empty<string>())
                .Select(name => (Name: name, File: FindBios(folders, name)!)).Where(bios => bios.File != null).ToList();
        }

        // Signed like the ROM link, null when the platform has no BIOS file here
        private string? BiosUrl(Game game)
        {
            var files = FindPlatformBios(game.PlatformId);
            if (files.Count == 0) return null;
            var key = _apiKeyService.GetApiKey();
            // The player caches by URL for days, so changed files need another one
            var version = SignedUrl.Compute("bios:" + string.Join('|', files.Select(f => f.File + System.IO.File.GetLastWriteTimeUtc(f.File).Ticks)), key);
            return SignedUrl.Sign($"/api/v3/emulator/{game.Id}/bios?v={version}", key, DateTimeOffset.UtcNow, TimeSpan.FromDays(1));
        }

        [HttpGet("bios")]
        public ActionResult ListBios()
        {
            var dirs = BiosDirectories();
            var biosDir = dirs[0];

            try { Directory.CreateDirectory(biosDir); } catch { }
            var folders = ReadBiosFolders(dirs);

            var items = KnownBiosFiles
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Select(filename => new
                {
                    filename,
                    present = FindBios(folders, filename) != null
                })
                .ToList();

            return Ok(new { biosDirectory = biosDir, files = items });
        }

        [HttpGet("bios/{filename}")]
        public ActionResult GetBios(string filename)
        {
            if (string.IsNullOrWhiteSpace(filename) || !KnownBiosFiles.Contains(filename))
            {
                return NotFound(new { message = "Unknown BIOS filename." });
            }

            var dirs = BiosDirectories();
            var file = FindBios(ReadBiosFolders(dirs), filename);
            if (file == null)
            {
                return NotFound(new { message = "BIOS file not present in configured folder.", biosDirectory = dirs[0] });
            }

            var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            return File(stream, "application/octet-stream", filename, enableRangeProcessing: true);
        }

        // What the player loads as EJS_biosUrl: all files of the platform, the core picks the one for the disc's region
        [HttpGet("{gameId}/bios")]
        public async Task<ActionResult> GetGameBios(int gameId)
        {
            var game = await _context.Games.FindAsync(gameId);
            var files = FindPlatformBios(game?.PlatformId ?? 0);
            if (files.Count == 0)
            {
                return NotFound(new { error = "No BIOS file for this game" });
            }

            // The arcade core opens neogeo.zip itself, and the player leaves it packed for that core
            if (Path.GetExtension(files[0].Name) == ".zip")
            {
                return File(System.IO.File.OpenRead(files[0].File), GetMimeType(".zip"), files[0].Name);
            }
            return await SendZip("bios.zip", files.Select(f => (f.Name, (Stream)System.IO.File.OpenRead(f.File))));
        }

        [HttpGet("{gameId}/playable")]
        public async Task<ActionResult> IsPlayable(int gameId)
        {
            var game = await _context.Games.FindAsync(gameId);
            if (game == null)
            {
                return NotFound(new { playable = false, message = "Game not found" });
            }

            var romPath = FindRom(game);
            var isPlayable = IsGamePlayable(game, romPath);
            var core = GetCoreForPlatform(game.PlatformId);
            var biosUrl = isPlayable ? BiosUrl(game) : null;

            return Ok(new
            {
                playable = isPlayable,
                core = core,
                platformId = game.PlatformId,
                romPath = game.Path,
                // The emulator fetches the ROM without our headers, so it gets a signed link
                romUrl = isPlayable ? SignedUrl.Sign($"/api/v3/emulator/{gameId}/rom", _apiKeyService.GetApiKey(), DateTimeOffset.UtcNow, TimeSpan.FromDays(1)) : null,
                biosUrl,
                missingBios = isPlayable && biosUrl == null && NeedsBios(game.PlatformId, romPath!)
                    ? new { files = PlatformBiosFiles[game.PlatformId], directory = BiosDirectories()[0] }
                    : null,
                message = isPlayable ? "Game can be played in browser" : "Platform not supported for web emulation"
            });
        }

        // Single source of truth consumed by both backend and frontend.
        [HttpGet("cores/mapping")]
        public ActionResult GetCoreMapping()
        {
            var platforms = _context.Platforms.ToList();
            var mapping = new List<object>();

            foreach (var kvp in PlatformIdToCore)
            {
                var platform = platforms.FirstOrDefault(p => p.Id == kvp.Key);
                if (platform != null)
                {
                    mapping.Add(new
                    {
                        platformId = kvp.Key,
                        slug = platform.Slug,
                        name = platform.Name,
                        core = kvp.Value
                    });
                }
            }

            return Ok(mapping);
        }

        [HttpGet("{gameId}/rom")]
        public async Task<ActionResult> GetRom(int gameId)
        {
            var game = await _context.Games.FindAsync(gameId);
            if (game == null)
            {
                return NotFound(new { error = "Game not found" });
            }

            if (string.IsNullOrEmpty(game.Path))
            {
                return NotFound(new { error = "Game has no file path" });
            }

            var romPath = FindRom(game);
            if (romPath == null)
            {
                return NotFound(new { error = "ROM file not found" });
            }

            // Keep the served path inside the library root. Skip when the root
            // isn't configured yet so fresh installs still work.
            var mediaSettings = _configService.LoadMediaSettings();
            if (!string.IsNullOrWhiteSpace(mediaSettings.FolderPath)
                && !IsInsideLibrary(romPath, mediaSettings.FolderPath))
            {
                _logger.Warn($"Rejected /rom request for game {gameId}: path '{romPath}' is outside library root '{mediaSettings.FolderPath}'.");
                return NotFound(new { error = "ROM file not found" });
            }
            var isPrivate = PrivateFiles();
            if (!MayServe(romPath, SupportedExtensions, isPrivate))
            {
                _logger.Warn($"Rejected /rom request for game {gameId}: '{romPath}' is no ROM file or links to one that may not be served.");
                return NotFound(new { error = "ROM file not found" });
            }

            var extension = Path.GetExtension(romPath).ToLower();
            if (extension == ".cue") return await SendCueZip(romPath, mediaSettings.FolderPath, isPrivate);
            var mimeType = GetMimeType(extension);

            var fileStream = new FileStream(romPath, FileMode.Open, FileAccess.Read);
            return File(fileStream, mimeType, Path.GetFileName(romPath), enableRangeProcessing: true);
        }

        private static string? FindRom(Game game)
        {
            if (System.IO.File.Exists(game.Path)) return game.Path;
            if (!Directory.Exists(game.Path)) return null;

            var files = Directory.GetFiles(game.Path, "*.*", SearchOption.TopDirectoryOnly)
                .Where(f => !Path.GetFileName(f).StartsWith('.') && SupportedExtensions.Contains(Path.GetExtension(f).ToLower()))
                .OrderByDescending(f => new FileInfo(f).Length)
                .ToList();
            // A lone .bin has no track layout; the lowest name is disc 1
            return files.Where(f => Path.GetExtension(f).ToLower() == ".cue").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault()
                ?? files.FirstOrDefault();
        }

        // Every FILE line of a cue: the name quoted, or one word
        private static readonly System.Text.RegularExpressions.Regex CueFile =
            new(@"(?<=^|[\r\n])([ \t]*FILE[ \t]+)(?:""([^""\r\n]+)""|(\S+))", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // What a cue names besides the types a game can have
        private static readonly string[] TrackExtensions = SupportedExtensions.Concat(new[] { ".img", ".raw", ".wav", ".ogg", ".mp3", ".flac" }).ToArray();

        // The cores need the tracks beside the cue, so both go out as one zip the player unpacks. All files lie
        // side by side in there and the cue is changed to match.
        private async Task<ActionResult> SendCueZip(string cuePath, string libraryRoot, Func<string, bool> isPrivate)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(cuePath))!;
            var companions = FileSetResolver.Resolve(cuePath).CompanionFiles;
            var tracks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string? refused = null;
            var cue = CueFile.Replace(await System.IO.File.ReadAllTextAsync(cuePath), m =>
            {
                var reference = m.Groups[2].Value + m.Groups[3].Value;
                // GetFullPath throws on a NUL, and no file has one in its name
                var path = reference.Contains('\0') ? null : Path.GetFullPath(Path.Combine(dir, reference.Replace('\\', Path.DirectorySeparatorChar)));
                var file = companions.FirstOrDefault(c => c.Equals(path, StringComparison.OrdinalIgnoreCase));
                if (file == null || !IsInsideLibrary(file, libraryRoot) || !MayServe(file, TrackExtensions, isPrivate))
                {
                    refused ??= reference;
                    return m.Value;
                }
                var name = Path.GetFileName(file);
                // Two folders can hold tracks of the same name
                while (!tracks.TryAdd(name, file) && tracks[name] != file) name = "_" + name;
                return $"{m.Groups[1].Value}\"{name}\"";
            });
            if (refused != null || tracks.Count == 0)
            {
                var error = refused == null ? "The cue file lists no tracks" : $"Track file missing, outside the library or not a track: {refused}";
                _logger.Warn($"Rejected '{cuePath}': {error}");
                return NotFound(new { error });
            }

            return await SendZip(Path.GetFileNameWithoutExtension(cuePath) + ".zip", tracks.Select(t => (t.Key, (Stream)System.IO.File.OpenRead(t.Value)))
                .Prepend((Path.GetFileName(cuePath), new MemoryStream(System.Text.Encoding.UTF8.GetBytes(cue)))));
        }

        // Uncompressed. The files are opened one after the other, while they are sent.
        private async Task<ActionResult> SendZip(string zipName, IEnumerable<(string Name, Stream Content)> files)
        {
            var disposition = new ContentDispositionHeaderValue("attachment");
            disposition.SetHttpFileName(zipName);
            Response.Headers.ContentDisposition = disposition.ToString();
            Response.ContentType = GetMimeType(".zip");

            // Written straight to the response: the player gives up after 30 seconds without an answer, less than
            // copying a disc to a temp file can take
            try
            {
                using var zip = new ZipArchive(Response.BodyWriter.AsStream(leaveOpen: true), ZipArchiveMode.Create);
                foreach (var (name, content) in files)
                {
                    using var source = content;
                    using var entry = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                    await source.CopyToAsync(entry, HttpContext.RequestAborted);
                }
            }
            catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested) { } // the player was closed
            return new EmptyResult();
        }

        // A link may lead to another disk, but only to a file of a right type that is not private
        private static bool MayServe(string path, IEnumerable<string> extensions, Func<string, bool> isPrivate)
        {
            try
            {
                var real = RealPath(path);
                return System.IO.File.Exists(real) && extensions.Contains(Path.GetExtension(real), StringComparer.OrdinalIgnoreCase) && !isPrivate(real);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        // Tells whether a real path is in the config folder. The BIOS folders and a library in there are open.
        private Func<string, bool> PrivateFiles()
        {
            var config = RealPath(_configService.GetConfigDirectory());
            var open = BiosDirectories().Append(_configService.LoadMediaSettings().FolderPath)
                .Where(Directory.Exists).Select(dir => RealPath(dir)).Where(dir => IsInsideLibrary(dir, config)).ToList();
            return file => IsInsideLibrary(file, config) && !open.Any(dir => IsInsideLibrary(file, dir));
        }

        // The full path with every link on the way followed, one name at a time as the system does it
        private static string RealPath(string path)
        {
            var links = 0;
            return Follow(Path.GetFullPath(path));

            string Follow(string path)
            {
                var real = Path.GetPathRoot(path)!;
                foreach (var name in path[real.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                {
                    var parent = real;
                    real = Path.GetFullPath(Path.Combine(parent, name));
                    if (new FileInfo(real).LinkTarget is not { } target) continue;
                    if (++links > 40) throw new IOException($"Too many links: {path}"); // the limit of Linux, a circle never ends
                    real = Follow(Path.Combine(parent, target));
                }
                return real;
            }
        }

        private static string NormalizeVersion(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var trimmed = raw.Trim();
            if (trimmed.Length > 0 && (trimmed[0] == 'v' || trimmed[0] == 'V'))
            {
                trimmed = trimmed.Substring(1);
            }
            return trimmed;
        }

        private static bool IsInsideLibrary(string filePath, string? libraryRoot)
        {
            if (string.IsNullOrWhiteSpace(libraryRoot)) return false;
            try
            {
                var fullFile = Path.GetFullPath(filePath);
                var fullRoot = Path.GetFullPath(libraryRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                return fullFile.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)
                    || fullFile.Equals(fullRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        [HttpGet("{gameId}/config")]
        public async Task<ActionResult> GetEmulatorConfig(int gameId)
        {
            var game = await _context.Games.FindAsync(gameId);
            if (game == null)
            {
                return NotFound(new { error = "Game not found" });
            }

            var core = GetCoreForPlatform(game.PlatformId);
            if (core == null)
            {
                return BadRequest(new { error = "Platform not supported for web emulation" });
            }

            return Ok(new
            {
                gameId = game.Id,
                title = game.Title,
                core = core,
                romUrl = $"/api/v3/emulator/{gameId}/rom",
                platformId = game.PlatformId
            });
        }

        [HttpGet("supported-platforms")]
        public ActionResult GetSupportedPlatforms()
        {
            var platforms = PlatformIdToCore.Select(kvp => new
            {
                platformId = kvp.Key,
                core = kvp.Value,
                platformName = PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.Id == kvp.Key)?.Name ?? "Unknown"
            }).ToList();

            return Ok(platforms);
        }

        // Next to the program where that folder exists (the Docker volume /app/savestates, older installs).
        // An installed app can't create it there, so a new one goes to the config folder.
        private string SaveStatesPath
        {
            get
            {
                var fromEnv = Environment.GetEnvironmentVariable("RetroArr_SAVESTATES_PATH");
                if (fromEnv != null) return fromEnv;
                var besideProgram = Path.Combine(AppContext.BaseDirectory, "savestates");
                return Directory.Exists(besideProgram) ? besideProgram : Path.Combine(_configService.GetConfigDirectory(), "savestates");
            }
        }

        private string EmulatorJsPath => Environment.GetEnvironmentVariable("RetroArr_EMULATORJS_PATH")
            ?? Path.Combine(_configService.GetConfigDirectory(), "emulatorjs");

        // GitHub refuses requests without a User-Agent
        private static readonly HttpClient _httpClient = new HttpClient { DefaultRequestHeaders = { { "User-Agent", "RetroArr/1.0" } } };

        // EmulatorJS CDN base for the on-demand asset proxy and the install endpoint.
        // Overridable via env for pinning; defaults to the "latest" channel (the
        // "stable" channel is deprecated). Cores are named by their libretro core
        // (e.g. cores/fceumm-wasm.data), which EmulatorJS resolves at runtime.
        private static string EmulatorJsCdnBase =>
            (Environment.GetEnvironmentVariable("RETROARR_EMULATORJS_CDN")?.TrimEnd('/'))
            ?? "https://cdn.emulatorjs.org/latest/data";
        private const string EmulatorJsGitHubApi = "https://api.github.com/repos/EmulatorJS/EmulatorJS/releases/latest";
        // We use GitHub's zipball URL which provides source code as standard zip

        [HttpGet("{gameId}/state")]
        public Task<ActionResult> GetSaveState(int gameId)
        {
            var savePath = Path.Combine(SaveStatesPath, $"{gameId}.state");
            if (!System.IO.File.Exists(savePath))
            {
                return Task.FromResult<ActionResult>(NotFound(new { error = "No save state found" }));
            }

            var fileStream = new FileStream(savePath, FileMode.Open, FileAccess.Read);
            return Task.FromResult<ActionResult>(File(fileStream, "application/octet-stream", $"{gameId}.state"));
        }

        [HttpPost("{gameId}/state")]
        public async Task<ActionResult> SaveState(int gameId)
        {
            try
            {
                Directory.CreateDirectory(SaveStatesPath);
                var savePath = Path.Combine(SaveStatesPath, $"{gameId}.state");
                
                using var memoryStream = new MemoryStream();
                await Request.Body.CopyToAsync(memoryStream);
                await System.IO.File.WriteAllBytesAsync(savePath, memoryStream.ToArray());
                
                return Ok(new { message = "State saved", path = savePath });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { error = $"Failed to save state: {ex.Message}" });
            }
        }

        [HttpGet("{gameId}/save")]
        public Task<ActionResult> GetSave(int gameId)
        {
            var savePath = Path.Combine(SaveStatesPath, $"{gameId}.sav");
            if (!System.IO.File.Exists(savePath))
            {
                return Task.FromResult<ActionResult>(NotFound(new { error = "No save found" }));
            }

            var fileStream = new FileStream(savePath, FileMode.Open, FileAccess.Read);
            return Task.FromResult<ActionResult>(File(fileStream, "application/octet-stream", $"{gameId}.sav"));
        }

        [HttpPost("{gameId}/save")]
        public async Task<ActionResult> SaveSram(int gameId)
        {
            try
            {
                Directory.CreateDirectory(SaveStatesPath);
                var savePath = Path.Combine(SaveStatesPath, $"{gameId}.sav");

                using var memoryStream = new MemoryStream();
                await Request.Body.CopyToAsync(memoryStream);
                await System.IO.File.WriteAllBytesAsync(savePath, memoryStream.ToArray());

                return Ok(new { message = "Save stored", path = savePath });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { error = $"Failed to save: {ex.Message}" });
            }
        }

        // ── Multi-slot save state management ───────────────────────────────

        private static bool IsValidSlot(int slot) => slot >= 0 && slot <= 32;

        private bool TryGetSlotPath(int gameId, int slot, out string fullPath)
        {
            fullPath = string.Empty;
            if (gameId <= 0 || !IsValidSlot(slot)) return false;

            string rootFull;
            try
            {
                Directory.CreateDirectory(SaveStatesPath);
                rootFull = Path.GetFullPath(SaveStatesPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                fullPath = Path.GetFullPath(Path.Combine(rootFull, $"{gameId}_slot{slot}.state"));
            }
            catch
            {
                return false;
            }
            return fullPath.StartsWith(rootFull, StringComparison.Ordinal);
        }

        [HttpGet("{gameId}/states")]
        public ActionResult ListSaveStates(int gameId)
        {
            if (gameId <= 0) return BadRequest(new { error = "Invalid game id." });

            try { Directory.CreateDirectory(SaveStatesPath); } catch { }

            var entries = new List<object>();
            if (Directory.Exists(SaveStatesPath))
            {
                var pattern = $"{gameId}_slot*.state";
                foreach (var file in Directory.EnumerateFiles(SaveStatesPath, pattern))
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    var slotToken = name.Substring(name.IndexOf("_slot", StringComparison.Ordinal) + 5);
                    if (!int.TryParse(slotToken, out var slot)) continue;

                    var info = new FileInfo(file);
                    entries.Add(new
                    {
                        slot,
                        size = info.Length,
                        modified = info.LastWriteTimeUtc
                    });
                }
            }

            return Ok(entries.OrderBy(e => ((dynamic)e).slot));
        }

        [HttpGet("{gameId}/states/{slot:int}")]
        public ActionResult GetSaveStateSlot(int gameId, int slot)
        {
            if (!TryGetSlotPath(gameId, slot, out var savePath))
                return BadRequest(new { error = "Invalid slot or path." });
            if (!System.IO.File.Exists(savePath))
                return NotFound(new { error = "Slot is empty." });

            var stream = new FileStream(savePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return File(stream, "application/octet-stream", Path.GetFileName(savePath));
        }

        // Save states from modern cores (PS2, Dreamcast) can push past Kestrel's
        // 30 MB default. 128 MB covers everything realistic without opening
        // the endpoint to abuse.
        private const long SaveStateMaxBytes = 128L * 1024 * 1024;

        [HttpPost("{gameId}/states/{slot:int}")]
        [RequestSizeLimit(SaveStateMaxBytes)]
        public async Task<ActionResult> PutSaveStateSlot(int gameId, int slot)
        {
            if (!TryGetSlotPath(gameId, slot, out var savePath))
                return BadRequest(new { error = "Invalid slot or path." });

            if (Request.ContentLength is long cl && cl > SaveStateMaxBytes)
            {
                return StatusCode(StatusCodes.Status413PayloadTooLarge, new
                {
                    error = $"Save state exceeds {SaveStateMaxBytes / (1024 * 1024)} MB limit.",
                    maxBytes = SaveStateMaxBytes,
                });
            }

            try
            {
                Directory.CreateDirectory(SaveStatesPath);
                using var memoryStream = new MemoryStream();
                await Request.Body.CopyToAsync(memoryStream);
                await System.IO.File.WriteAllBytesAsync(savePath, memoryStream.ToArray());
                return Ok(new { slot, size = memoryStream.Length });
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return StatusCode(StatusCodes.Status413PayloadTooLarge, new
                {
                    error = $"Save state exceeds {SaveStateMaxBytes / (1024 * 1024)} MB limit.",
                    maxBytes = SaveStateMaxBytes,
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { error = $"Failed to save slot: {ex.Message}" });
            }
        }

        [HttpDelete("{gameId}/states/{slot:int}")]
        public ActionResult DeleteSaveStateSlot(int gameId, int slot)
        {
            if (!TryGetSlotPath(gameId, slot, out var savePath))
                return BadRequest(new { error = "Invalid slot or path." });
            if (!System.IO.File.Exists(savePath))
                return NotFound(new { error = "Slot is empty." });

            try { System.IO.File.Delete(savePath); return NoContent(); }
            catch (Exception ex) { return StatusCode(500, new { error = ex.Message }); }
        }

        private static bool IsGamePlayable(Game game, string? romPath) =>
            romPath != null && PlatformIdToCore.ContainsKey(game.PlatformId) && SupportedExtensions.Contains(Path.GetExtension(romPath).ToLower());

        private string? GetCoreForPlatform(int platformId)
        {
            return PlatformIdToCore.TryGetValue(platformId, out var core) ? core : null;
        }

        private string GetMimeType(string extension)
        {
            return extension switch
            {
                ".zip" => "application/zip",
                ".iso" => "application/octet-stream",
                ".bin" => "application/octet-stream",
                ".chd" => "application/octet-stream",
                _ => "application/octet-stream"
            };
        }

        // ============== EmulatorJS Self-Hosting Endpoints ==============

        // Cores that need SharedArrayBuffer (multi-threaded WASM)
        private static readonly HashSet<string> ThreadedCores = new(StringComparer.OrdinalIgnoreCase)
        {
            "psp", "nds", "n64", "segaSaturn", "3do"
        };

        private static readonly System.Text.RegularExpressions.Regex PlayerRom =
            new(@"^/api/v3/emulator/[0-9]+/rom(\?[A-Za-z0-9._~%&=-]*)?\z");
        private static readonly System.Text.RegularExpressions.Regex PlayerBios =
            new(@"^/api/v3/emulator/[0-9]+/bios(\?[A-Za-z0-9._~%&=-]*)?\z");
        private static readonly System.Text.RegularExpressions.Regex PlayerCore =
            new(@"^[A-Za-z0-9_-]{1,32}\z");
        // Anonymous and cached under the requested name: no '#', '?' or '%' variants of one CDN file
        private static readonly System.Text.RegularExpressions.Regex AssetPath =
            new(@"^[A-Za-z0-9_][A-Za-z0-9._/-]*\z", System.Text.RegularExpressions.RegexOptions.Compiled);

        // COOP/COEP headers so SharedArrayBuffer works for threaded cores (PSP, NDS, etc.)
        [HttpGet("player")]
        public async Task<ActionResult> GetEmulatorPlayer(
            [FromQuery] string rom,
            [FromQuery] string core,
            [FromQuery] string title = "Game",
            [FromQuery] string? bios = null)
        {
            if (string.IsNullOrEmpty(rom) || string.IsNullOrEmpty(core))
                return BadRequest(new { error = "rom and core are required" });

            // Force rom to a site-relative path. Guards against an old
            // frontend (or a cached bundle) sending "http://..." here, which
            // would reintroduce mixed-content errors behind a tls proxy.
            if (rom.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || rom.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(rom, UriKind.Absolute, out var uri))
                    return BadRequest(new { error = "invalid rom" });
                rom = uri.PathAndQuery;
            }
            if (!rom.StartsWith('/')) rom = "/" + rom;

            // The values end up inside a <script> block; only accept what the app sends
            if (!PlayerRom.IsMatch(rom))
                return BadRequest(new { error = "invalid rom" });
            if (!PlayerCore.IsMatch(core))
                return BadRequest(new { error = "invalid core" });
            if (!string.IsNullOrEmpty(bios) && !PlayerBios.IsMatch(bios))
                return BadRequest(new { error = "invalid bios" });
            title ??= "Game";

            var needsThreads = ThreadedCores.Contains(core);
            var htmlTitle = System.Net.WebUtility.HtmlEncode(title);
            var htmlCore = System.Net.WebUtility.HtmlEncode(core);
            // JSON string literals; the default encoder also escapes < > & ' and non-ASCII
            var jsTitle = JsonSerializer.Serialize(title);
            var jsRom = JsonSerializer.Serialize(rom);
            var jsCore = JsonSerializer.Serialize(core);
            var biosLine = string.IsNullOrEmpty(bios) ? "" : $"\n        EJS_biosUrl = {JsonSerializer.Serialize(bios)};";
            var nonce = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

            // Browsers only honour COOP/COEP (and expose SharedArrayBuffer) on
            // "secure contexts": HTTPS or localhost. Over plain http on a LAN
            // IP, threaded cores (psp, nds, n64) cannot work - fail early with
            // a clear message instead of letting EmulatorJS crash cryptically.
            var host = Request.Host.Host;
            var isSecure = Request.IsHttps
                || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
                || host == "127.0.0.1"
                || host == "::1";

            if (needsThreads && !isSecure)
            {
                var errorHtml = $@"<!DOCTYPE html>
<html><head><meta charset=""UTF-8""><title>{htmlTitle}</title>
<style>
body {{ background:#1e1e2e; color:#cdd6f4; font-family:system-ui,sans-serif; padding:2rem; line-height:1.5; }}
h1 {{ color:#f38ba8; margin-bottom:1rem; }}
code {{ background:#313244; padding:0.1rem 0.4rem; border-radius:3px; }}
a {{ color:#89b4fa; }}
</style></head><body>
<h1>This core needs a secure connection</h1>
<p>The <code>{htmlCore}</code> core uses multi-threaded WebAssembly, which requires
<code>SharedArrayBuffer</code>. Browsers only expose that on HTTPS or localhost.</p>
<p>You're connected over plain HTTP on a LAN IP, so it can't run here. Options:</p>
<ul>
<li>Access RetroArr via <code>http://localhost:2727</code> (only works on the host machine)</li>
<li>Put RetroArr behind an HTTPS reverse proxy (Caddy, Traefik, nginx)</li>
<li>Use a non-threaded platform for now (NES, SNES, GB/GBA, Genesis, PS1, etc.)</li>
</ul>
</body></html>";
                Response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'";
                return Content(errorHtml, "text/html");
            }

            var threadsBlocker = needsThreads
                ? @"
    <script nonce=""" + nonce + @""">
        // If the browser didn't expose SharedArrayBuffer, EmulatorJS would
        // throw a cryptic console error. Show a readable banner instead.
        if (typeof SharedArrayBuffer === 'undefined' || !self.crossOriginIsolated) {
            document.addEventListener('DOMContentLoaded', function() {
                var div = document.createElement('div');
                div.style.cssText = 'position:fixed;inset:0;background:#1e1e2e;color:#cdd6f4;padding:2rem;font-family:system-ui,sans-serif;line-height:1.5;overflow:auto;z-index:9999;';
                div.innerHTML =
                    '<h2 style=""color:#f38ba8;margin-bottom:1rem;"">This core needs a fully trusted secure context</h2>' +
                    '<p>crossOriginIsolated: <code>' + self.crossOriginIsolated + '</code></p>' +
                    '<p>SharedArrayBuffer: <code>' + (typeof SharedArrayBuffer === 'undefined' ? 'undefined' : 'available') + '</code></p>' +
                    '<p>isSecureContext: <code>' + self.isSecureContext + '</code></p>' +
                    '<p style=""margin-top:1rem;"">Browsers only expose <code>SharedArrayBuffer</code> when:</p>' +
                    '<ul style=""margin-left:1.5rem;margin-top:0.5rem;"">' +
                    '<li>the connection is <strong>HTTPS with a trusted cert</strong>, or <code>localhost</code></li>' +
                    '<li>the page is sent with <code>Cross-Origin-Opener-Policy: same-origin</code> and <code>Cross-Origin-Embedder-Policy: credentialless</code> (or <code>require-corp</code>)</li>' +
                    '</ul>' +
                    '<p style=""margin-top:1rem;"">Self-signed certs work in Firefox after the exception, and in Chrome if you import the cert into the OS trust store. Or put RetroArr behind a reverse proxy with a proper cert (Caddy / SWAG / Traefik).</p>' +
                    '<p style=""margin-top:1rem;"">Non-threaded cores (NES, SNES, GB, GBA, Genesis, PS1, ...) work over plain HTTP on a LAN IP.</p>';
                document.body.appendChild(div);
            });
        }
    </script>"
                : "";

            var html = $@"<!DOCTYPE html>
<html>
<head>
    <meta charset=""UTF-8"">
    <meta name=""viewport"" content=""width=device-width, initial-scale=1.0"">
    <title>{htmlTitle}</title>
    <style>
        * {{ margin: 0; padding: 0; box-sizing: border-box; }}
        body {{ background: #1e1e2e; overflow: hidden; }}
        #game {{ width: 100vw; height: 100vh; }}
    </style>
</head>
<body>
    <div id=""game""></div>
    <script nonce=""{nonce}"">
        EJS_player = '#game';
        EJS_gameUrl = {jsRom};{biosLine}
        EJS_core = {jsCore};
        EJS_gameName = {jsTitle};
        EJS_pathtodata = '/api/v3/emulator/assets/';
        EJS_startOnLoaded = true;
        EJS_color = '#89b4fa';
        EJS_backgroundColor = '#1e1e2e';
        EJS_language = 'en-US';
        EJS_threads = {(needsThreads ? "true" : "false")};
        EJS_AdUrl = '';
    </script>{threadsBlocker}
    <script nonce=""{nonce}"" src=""/api/v3/emulator/assets/loader.js""></script>
</body>
</html>";

            // credentialless matches the host page so the iframe inherits
            // the isolation context (same setting on both sides).
            Response.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
            Response.Headers["Cross-Origin-Embedder-Policy"] = "credentialless";
            Response.Headers["Cross-Origin-Resource-Policy"] = "cross-origin";
            Response.Headers["Cache-Control"] = "no-store";
            // Only our own scripts run here: the inline config (nonce), EmulatorJS from
            // /api/v3/emulator/assets, and the cores it unpacks into blob: URLs. EmulatorJS
            // evaluates strings itself, so it needs 'unsafe-eval'; injected inline script
            // still has no nonce and is blocked.
            Response.Headers["Content-Security-Policy"] =
                $"script-src 'self' 'nonce-{nonce}' blob: 'unsafe-eval' 'wasm-unsafe-eval'; object-src 'none'; base-uri 'none'";
            return Content(html, "text/html; charset=utf-8");
        }

        // COOP/COEP on assets too; falls back to CDN for on-demand core downloads
        [HttpGet("assets/{**path}")]
        public async Task<ActionResult> GetEmulatorAsset(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return BadRequest(new { error = "Path is required" });
            }
            if (!AssetPath.IsMatch(path))
            {
                return BadRequest(new { error = "Invalid path" });
            }

            var filePath = Path.Combine(EmulatorJsPath, path);
            
            // Security: prevent directory traversal
            var fullPath = Path.GetFullPath(filePath);
            var basePath = Path.GetFullPath(EmulatorJsPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!fullPath.StartsWith(basePath, StringComparison.Ordinal))
            {
                return BadRequest(new { error = "Invalid path" });
            }

            // These files need no key; a BIOS does
            if (fullPath.StartsWith(basePath + "bios" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return NotFound(new { error = $"Asset not found: {path}" });
            }

            // Match the main app's COEP mode so igdb/steam images keep loading.
            Response.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
            Response.Headers["Cross-Origin-Embedder-Policy"] = "credentialless";
            Response.Headers["Cross-Origin-Resource-Policy"] = "cross-origin";

            // Serve from local file if exists
            if (System.IO.File.Exists(fullPath))
            {
                var contentType = GetAssetContentType(path);
                var fileStream = new FileStream(fullPath, FileMode.Open, FileAccess.Read);
                return File(fileStream, contentType);
            }

            // Fallback to CDN for missing files (cores, etc.)
            try
            {
                var cdnUrl = $"{EmulatorJsCdnBase}/{path}";
                _logger.Info($"[EmulatorJS] Proxying from CDN: {path}");
                
                var response = await _httpClient.GetAsync(cdnUrl);
                if (response.IsSuccessStatusCode)
                {
                    var content = await response.Content.ReadAsByteArrayAsync();
                    
                    // Cache the file locally for future requests
                    var dir = Path.GetDirectoryName(fullPath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                    // Under a name of its own first: a write that stops halfway must not be served from then on
                    var tmp = $"{fullPath}.{Guid.NewGuid():N}.tmp";
                    try
                    {
                        await System.IO.File.WriteAllBytesAsync(tmp, content);
                        System.IO.File.Move(tmp, fullPath, true);
                    }
                    finally
                    {
                        System.IO.File.Delete(tmp);
                    }
                    _logger.Info($"[EmulatorJS] Cached: {path} ({content.Length} bytes)");
                    
                    var contentType = GetAssetContentType(path);
                    return File(content, contentType);
                }
            }
            catch (Exception ex)
            {
                _logger.Error($"[EmulatorJS] CDN proxy failed for {path}: {ex.Message}");
            }

            return NotFound(new { error = $"Asset not found: {path}" });
        }

        [HttpGet("status")]
        public ActionResult GetEmulatorStatus()
        {
            // Check for loader.js which is the main EmulatorJS file
            var installed = System.IO.File.Exists(Path.Combine(EmulatorJsPath, "loader.js"));
            string? version = null;
            
            var versionFile = Path.Combine(EmulatorJsPath, "version.txt");
            if (System.IO.File.Exists(versionFile))
            {
                version = System.IO.File.ReadAllText(versionFile).Trim();
            }

            return Ok(new
            {
                installed,
                version,
                path = EmulatorJsPath,
                assetsUrl = "/api/v3/emulator/assets/"
            });
        }

        // reports loader status, cached cores, and BIOS files
        [HttpGet("health")]
        public ActionResult GetEmulatorHealth()
        {
            var loaderExists = System.IO.File.Exists(Path.Combine(EmulatorJsPath, "loader.js"));
            var coresDir = Path.Combine(EmulatorJsPath, "cores");

            // List cached cores
            var cachedCores = new List<string>();
            if (Directory.Exists(coresDir))
            {
                cachedCores = Directory.GetFiles(coresDir, "*.*", SearchOption.TopDirectoryOnly)
                    .Select(f => Path.GetFileNameWithoutExtension(f))
                    .Distinct()
                    .ToList();
            }

            // Detect BIOS files (common BIOS filenames for RetroArch / EmulatorJS cores)
            var knownBios = new Dictionary<string, string>
            {
                { "scph5500.bin", "PlayStation (JP)" },
                { "scph5501.bin", "PlayStation (US)" },
                { "scph5502.bin", "PlayStation (EU)" },
                { "bios_CD_U.bin", "Sega CD (US)" },
                { "bios_CD_E.bin", "Sega CD (EU)" },
                { "bios_CD_J.bin", "Sega CD (JP)" },
                { "disksys.rom", "Famicom Disk System" },
                { "gba_bios.bin", "Game Boy Advance" },
                { "gb_bios.bin", "Game Boy" },
                { "gbc_bios.bin", "Game Boy Color" },
                { "sgb_bios.bin", "Super Game Boy" },
                { "saturn_bios.bin", "Sega Saturn" },
                { "sega_101.bin", "Sega Saturn (JP)" },
                { "mpr-17933.bin", "Sega Saturn (US/EU)" },
                { "lynxboot.img", "Atari Lynx" },
                { "3do_bios.bin", "3DO" },
                { "syscard3.pce", "PC Engine CD" },
            };

            var biosDirs = BiosDirectories();
            var biosFolders = ReadBiosFolders(biosDirs);
            var biosStatus = knownBios.Select(kvp => new { file = kvp.Key, system = kvp.Value, found = FindBios(biosFolders, kvp.Key) != null }).ToList();

            return Ok(new
            {
                healthy = loaderExists,
                loaderPresent = loaderExists,
                cachedCores,
                totalSupportedCores = PlatformIdToCore.Values.Distinct().Count(),
                bios = biosStatus,
                biosDirectory = biosDirs[0]
            });
        }

        [HttpGet("check-update")]
        public async Task<ActionResult> CheckForUpdate()
        {
            try
            {
                var response = await _httpClient.GetStringAsync(EmulatorJsGitHubApi);
                var json = JsonDocument.Parse(response);
                var latestVersion = json.RootElement.GetProperty("tag_name").GetString();

                string? currentVersion = null;
                var versionFile = Path.Combine(EmulatorJsPath, "version.txt");
                if (System.IO.File.Exists(versionFile))
                {
                    currentVersion = System.IO.File.ReadAllText(versionFile).Trim();
                }

                // GitHub tags carry a 'v' prefix, the local version.txt doesn't.
                var updateAvailable = !string.Equals(
                    NormalizeVersion(currentVersion),
                    NormalizeVersion(latestVersion),
                    StringComparison.OrdinalIgnoreCase);

                return Ok(new
                {
                    currentVersion,
                    latestVersion,
                    updateAvailable
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { error = $"Failed to check for updates: {ex.Message}" });
            }
        }

        [HttpPost("install")]
        public async Task<ActionResult> InstallEmulatorJs([FromQuery] string? version = null)
        {
            var installDir = EmulatorJsPath;
            var backupPath = installDir + ".backup";
            var staging = installDir + ".new";
            try
            {
                // An install that was killed between its two moves left only the backup
                if (!Directory.Exists(installDir) && Directory.Exists(backupPath)) Directory.Move(backupPath, installDir);

                // Get version from CDN
                var cdnBase = EmulatorJsCdnBase;
                var versionJson = await _httpClient.GetStringAsync($"{cdnBase}/version.json");
                var versionInfo = JsonDocument.Parse(versionJson);
                version = versionInfo.RootElement.GetProperty("version").GetString() ?? "unknown";
                
                _logger.Info($"[EmulatorJS] Installing version {version} from CDN");

                // Built beside the installed one, which stays in place until everything is there
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
                Directory.CreateDirectory(Path.Combine(staging, "cores"));
                Directory.CreateDirectory(Path.Combine(staging, "localization"));

                // The player can't start without these; everything else is fetched on demand by the asset proxy
                foreach (var file in new[] { "loader.js", "emulator.min.js", "emulator.min.css", "version.json" })
                {
                    byte[] content;
                    try { content = await _httpClient.GetByteArrayAsync($"{cdnBase}/{file}"); }
                    catch (Exception ex) { throw new IOException($"could not download {file}: {ex.Message}", ex); }
                    await System.IO.File.WriteAllBytesAsync(Path.Combine(staging, file), content);
                    _logger.Info($"[EmulatorJS] Downloaded: {file}");
                }

                // Download common localization files
                var localizations = new[] { "en-US.json", "de-DE.json", "es-ES.json", "fr-FR.json", "it-IT.json", "ja-JP.json", "pt-BR.json", "zh-CN.json" };
                foreach (var loc in localizations)
                {
                    try
                    {
                        var content = await _httpClient.GetByteArrayAsync($"{cdnBase}/localization/{loc}");
                        await System.IO.File.WriteAllBytesAsync(Path.Combine(staging, "localization", loc), content);
                        _logger.Info($"[EmulatorJS] Downloaded localization: {loc}");
                    }
                    catch
                    {
                        // Localization file not found, skip
                    }
                }

                // Save version info
                await System.IO.File.WriteAllTextAsync(Path.Combine(staging, "version.txt"), version);

                if (Directory.Exists(installDir))
                {
                    KeepFiles(installDir, staging, sameVersion: CdnVersion(installDir) == version);
                    if (Directory.Exists(backupPath)) Directory.Delete(backupPath, true);
                    Directory.Move(installDir, backupPath);
                }
                try { Directory.Move(staging, installDir); }
                catch
                {
                    if (Directory.Exists(backupPath)) Directory.Move(backupPath, installDir);
                    throw;
                }

                // Remove backup on success
                if (Directory.Exists(backupPath))
                {
                    try { Directory.Delete(backupPath, true); }
                    catch (Exception ex) { _logger.Warn($"[EmulatorJS] Could not remove {backupPath}: {ex.Message}"); }
                }

                // Log what was installed
                var installedFiles = Directory.GetFiles(installDir, "*.*", SearchOption.AllDirectories).Length;
                _logger.Info($"[EmulatorJS] Installed: {installedFiles} files");

                return Ok(new
                {
                    message = $"EmulatorJS {version} installed. Cores download on demand.",
                    version,
                    path = installDir,
                    files = installedFiles,
                    note = "Emulator cores are downloaded automatically when needed from CDN"
                });
            }
            catch (Exception ex)
            {
                _logger.Error($"[EmulatorJS] Install failed: {ex.Message}");

                // The installed one was never touched
                try { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
                catch (Exception cleanupEx) { _logger.Warn($"[EmulatorJS] Could not remove {staging}: {cleanupEx.Message}"); }

                return StatusCode(500, new { error = $"Failed to install EmulatorJS: {ex.Message}" });
            }
        }

        [HttpDelete("uninstall")]
        public ActionResult UninstallEmulatorJs()
        {
            try
            {
                if (Directory.Exists(EmulatorJsPath))
                {
                    Directory.Delete(EmulatorJsPath, true);
                }

                return Ok(new { message = "EmulatorJS uninstalled" });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { error = $"Failed to uninstall EmulatorJS: {ex.Message}" });
            }
        }

        private string GetAssetContentType(string path)
        {
            var ext = Path.GetExtension(path).ToLower();
            return ext switch
            {
                ".js" => "application/javascript",
                ".wasm" => "application/wasm",
                ".json" => "application/json",
                ".css" => "text/css",
                ".html" => "text/html",
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".gif" => "image/gif",
                ".svg" => "image/svg+xml",
                ".woff" => "font/woff",
                ".woff2" => "font/woff2",
                ".ttf" => "font/ttf",
                _ => "application/octet-stream"
            };
        }

        // version.txt says "stable" in the Docker image, version.json is the CDN's own
        private static string? CdnVersion(string dir)
        {
            try
            {
                using var json = JsonDocument.Parse(System.IO.File.ReadAllText(Path.Combine(dir, "version.json")));
                return json.RootElement.GetProperty("version").GetString();
            }
            catch { return null; }
        }

        // Folders the asset proxy fills from the CDN; a core only runs with the version it came with
        private static readonly string[] CdnFolders = { "cores", "compression", "localization", "src" };
        private static readonly string[] CdnRootExtensions = { ".js", ".css", ".json", ".wasm", ".data" };

        // Copies what the update did not bring itself: files the user added (a bios folder), and for the
        // same version the cached CDN files as well
        private static void KeepFiles(string from, string to, bool sameVersion)
        {
            foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(from, file);
                var parts = relative.Split(Path.DirectorySeparatorChar);
                var fromCdn = parts.Length > 1
                    ? CdnFolders.Contains(parts[0])
                    : CdnRootExtensions.Contains(Path.GetExtension(file).ToLowerInvariant());
                if ((fromCdn && !sameVersion) || file.EndsWith(".tmp", StringComparison.Ordinal)) continue;

                var target = Path.Combine(to, relative);
                if (System.IO.File.Exists(target)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                System.IO.File.Copy(file, target);
            }
        }
    }
}
