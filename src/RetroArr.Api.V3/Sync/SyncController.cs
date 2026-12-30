using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using RetroArr.Core.Configuration;
using RetroArr.Core.Data;
using RetroArr.Core.Games;
using RetroArr.Core.IO;
using RetroArr.Core.Sync;

namespace RetroArr.Api.V3.Sync
{
    // What a paired device may do: docs/DEVICE_SYNC_API.md. The API key is not asked for here and opens nothing.
    // Without [ApiController], whose own 400 answers have no code.
    [Route("api/v3/sync/v1")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class SyncController : ControllerBase
    {
        private const int ApiVersion = 1;
        private const int MaxPage = 200;

        private static readonly NLog.Logger _logger = NLog.LogManager.GetLogger(RetroArr.Core.Logging.AppLoggerService.General);
        // Of the BIOS files, which are few and small
        private static readonly ConcurrentDictionary<(string Path, long Size, long ChangedTicks), string> _biosHashes = new();

        private readonly RetroArrDbContext _context;
        private readonly ConfigurationService _configService;
        private readonly ApiKeyService _apiKeyService;
        private readonly FileHashService _hashes;
        private readonly PairingAttempts _attempts;
        private readonly MediaScannerService _scanner;
        private readonly BiosFiles _bios;

        public SyncController(RetroArrDbContext context, ConfigurationService configService, ApiKeyService apiKeyService, FileHashService hashes, PairingAttempts attempts, MediaScannerService scanner)
        {
            _context = context;
            _configService = configService;
            _apiKeyService = apiKeyService;
            _hashes = hashes;
            _attempts = attempts;
            _scanner = scanner;
            _bios = new BiosFiles(configService);
        }

        private ObjectResult Refuse(int status, string code, string error) => StatusCode(status, new { code, error });

        [HttpPost("pair")]
        [RequestSizeLimit(1024)]
        public async Task<ActionResult> Pair([FromBody] PairRequest? request)
        {
            if (_attempts.Take(HttpContext.Connection.RemoteIpAddress) is { } wait)
            {
                Response.Headers.RetryAfter = Math.Ceiling(wait.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                return Refuse(StatusCodes.Status429TooManyRequests, "too_many_attempts", "Too many attempts. Wait a moment.");
            }
            // The new access would be lost with the old database, and the one it replaces would be back
            if (_scanner.ScanHold != null)
                return Refuse(StatusCodes.Status503ServiceUnavailable, "server_busy", "The library is moving to another database. Pair again after RetroArr was restarted.");

            var check = DeviceSecrets.CheckCode(request?.Code ?? string.Empty, _apiKeyService.GetApiKey());
            var token = DeviceSecrets.NewToken();
            var tokenCheck = DeviceSecrets.CheckToken(token);
            var now = DateTime.UtcNow;
            // One statement, so of two devices with the same code only one gets in
            var paired = await _context.SyncDevices.Where(d => d.PairingCodeHash == check && d.PairingExpiresAt > now)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.PairingCodeHash, (string?)null).SetProperty(d => d.PairingExpiresAt, (DateTime?)null)
                    .SetProperty(d => d.TokenHash, tokenCheck).SetProperty(d => d.PairedAt, now).SetProperty(d => d.LastSeenAt, now));
            if (paired == 0) return Refuse(StatusCodes.Status400BadRequest, "invalid_code", "The code is wrong, was used or has expired.");

            var device = await _context.SyncDevices.AsNoTracking().FirstOrDefaultAsync(d => d.TokenHash == tokenCheck);
            // Revoked or deleted right after
            if (device == null) return Refuse(StatusCodes.Status400BadRequest, "invalid_code", "The code is wrong, was used or has expired.");
            _logger.Info($"[Sync] Device {device.Id} paired");
            return Ok(new { apiVersion = ApiVersion, deviceId = device.Id, deviceName = device.Name, token });
        }

        // The device the token belongs to. Asked on every request, so a withdrawn access ends at once.
        private async Task<SyncDevice?> DeviceAsync(CancellationToken ct)
        {
            const string bearer = "Bearer ";
            var header = Request.Headers.Authorization.ToString();
            if (!header.StartsWith(bearer, StringComparison.OrdinalIgnoreCase)) return null;
            var check = DeviceSecrets.CheckToken(header[bearer.Length..].Trim());
            var device = await _context.SyncDevices.AsNoTracking().FirstOrDefaultAsync(d => d.TokenHash == check, ct);
            if (device == null) return null;

            var now = DateTime.UtcNow;
            if (device.LastSeenAt == null || now - device.LastSeenAt >= TimeSpan.FromMinutes(1))
                await NoteContactAsync(device.Id, now, ct);
            return device;
        }

        // A database that is busy or can't be written must not refuse a request that only reads
        private async Task NoteContactAsync(int deviceId, DateTime now, CancellationToken ct)
        {
            var timeout = _context.Database.GetCommandTimeout();
            _context.Database.SetCommandTimeout(2);
            try
            {
                await _context.SyncDevices.Where(d => d.Id == deviceId).ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenAt, now), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.Debug($"[Sync] Last contact of device {deviceId} not noted: {ex.Message}");
            }
            finally
            {
                _context.Database.SetCommandTimeout(timeout);
            }
        }

        private ObjectResult Unknown()
        {
            Response.Headers.WWWAuthenticate = "Bearer";
            return Refuse(StatusCodes.Status401Unauthorized, "device_unauthorized", "This device is not paired, or its access was withdrawn.");
        }

        private IQueryable<Game> AssignedTo(int deviceId) => _context.Games.AsNoTracking()
            .Where(g => _context.CollectionGames.Any(cg => cg.GameId == g.Id
                && _context.SyncDeviceCollections.Any(dc => dc.DeviceId == deviceId && dc.CollectionId == cg.CollectionId)));

        private GameSetBuilder Sets() => new(LibraryPaths.Roots(_configService.LoadMediaSettings()), _bios.PrivateFiles());

        [HttpGet("manifest")]
        public async Task<ActionResult> GetManifest([FromQuery] string? limit, [FromQuery] string? cursor, [FromQuery] string? gameIds, CancellationToken ct)
        {
            var device = await DeviceAsync(ct);
            if (device == null) return Unknown();

            var size = 100;
            if (limit != null && (!int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out size) || size is < 1 or > MaxPage))
                return Refuse(StatusCodes.Status400BadRequest, "invalid_request", $"limit is a number from 1 to {MaxPage}.");
            HashSet<int>? chosen = null;
            if (gameIds != null)
            {
                var ids = gameIds.Split(',').Select(i => int.TryParse(i, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0).ToList();
                if (ids.Contains(0) || ids.Count > MaxPage)
                    return Refuse(StatusCodes.Status400BadRequest, "invalid_request", $"gameIds is a list of up to {MaxPage} numbers.");
                chosen = ids.ToHashSet();
            }

            var collections = await _context.SyncDeviceCollections.AsNoTracking().Where(dc => dc.DeviceId == device.Id)
                .OrderBy(dc => dc.CollectionId).Select(dc => new { Id = dc.CollectionId, dc.Collection!.Name }).ToListAsync(ct);
            var members = (await _context.CollectionGames.AsNoTracking()
                    .Where(cg => _context.SyncDeviceCollections.Any(dc => dc.DeviceId == device.Id && dc.CollectionId == cg.CollectionId))
                    .Select(cg => new { cg.GameId, cg.CollectionId }).Distinct().ToListAsync(ct))
                .OrderBy(m => m.CollectionId).ToLookup(m => m.GameId, m => m.CollectionId);
            var games = await AssignedTo(device.Id).OrderBy(g => g.Id)
                .Select(g => new { g.Id, g.Title, g.Year, g.Region, g.PlatformId, g.Path, g.ExecutablePath }).ToListAsync(ct);
            var naming = _configService.LoadMediaSettings().FolderNamingMode;

            // Everything the pages are made from, so a change between two of them shows
            var revision = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { collections, games, naming, members = games.Select(g => members[g.Id]) })))[..16].ToLowerInvariant();

            var after = 0;
            if (chosen == null && cursor != null)
            {
                var parts = cursor.Split('.');
                if (parts.Length != 2 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out after))
                    return Refuse(StatusCodes.Status400BadRequest, "invalid_cursor", "The cursor can't be read. Start again at the first page.");
                if (parts[0] != revision)
                    return Refuse(StatusCodes.Status409Conflict, "manifest_changed", "The library changed. Start again at the first page.");
            }
            var page = (chosen != null ? games.Where(g => chosen.Contains(g.Id)) : games.Where(g => g.Id > after).Take(size)).ToList();

            var pageIds = page.Select(g => g.Id).ToList();
            var extras = (await _context.GameFiles.Where(f => pageIds.Contains(f.GameId) && f.FileType != "Main").Select(f => f.GameId).Distinct().ToListAsync(ct)).ToHashSet();
            var builder = Sets();
            var sets = page.Select(g => (GameId: g.Id, Set: builder.Build(new SyncGame(g.Id, g.PlatformId, g.Path, g.ExecutablePath, extras.Contains(g.Id))))).ToList();
            await _hashes.FillAsync(sets, first: chosen != null, ct);

            return Ok(new
            {
                apiVersion = ApiVersion,
                revision,
                device = new { id = device.Id, name = device.Name },
                collections = collections.Select(c => new { id = c.Id, name = c.Name }),
                total = chosen != null ? page.Count : games.Count,
                nextCursor = chosen == null && page.Count > 0 && page[^1].Id != games[^1].Id ? $"{revision}.{page[^1].Id}" : null,
                items = page.Zip(sets, (g, s) => new
                {
                    gameId = g.Id,
                    setId = $"{g.Id}-main",
                    title = g.Title,
                    year = g.Year > 0 ? g.Year : (int?)null,
                    region = string.IsNullOrEmpty(g.Region) ? null : g.Region,
                    platform = PlatformOf(g.PlatformId, naming),
                    collectionIds = members[g.Id],
                    type = Name(s.Set.Type),
                    state = Name(s.Set.State),
                    version = s.Set.Version(),
                    entryPoint = s.Set.Files.LastOrDefault()?.Path,
                    size = s.Set.Files.Sum(f => f.Size),
                    files = s.Set.Files.Select(f => new { id = $"{g.Id}-{f.Key}", path = f.Path, size = f.Size, sha256 = f.Sha256 }),
                    problems = s.Set.Problems.Count == 0 ? null : s.Set.Problems.Select(p => new { code = p.Code, message = p.Message, file = p.File })
                })
            });
        }

        private static string Name(Enum value) => value.ToString().ToLowerInvariant();

        private static object PlatformOf(int id, string naming)
        {
            var platform = PlatformDefinitions.PlatformDictionary.GetValueOrDefault(id) ?? PlatformDefinitions.PlatformDictionary[PlatformDefinitions.UnknownPlatformId];
            var folder = platform.GetEffectiveFolderName(naming);
            return new
            {
                id = platform.Id,
                slug = platform.Slug,
                name = platform.Name,
                folder,
                folderNames = new[] { folder, platform.FolderName, platform.RetroBatFolderName, platform.BatoceraFolderName, platform.Slug }
                    .Concat(platform.FolderAliases ?? Array.Empty<string>())
                    .Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase)
            };
        }

        // The id is the game's and the file's key. Whether the device may have it is decided anew each time.
        [HttpGet("files/{id}")]
        public async Task<ActionResult> DownloadFile(string id, CancellationToken ct)
        {
            var device = await DeviceAsync(ct);
            if (device == null) return Unknown();

            var dash = id.IndexOf('-', StringComparison.Ordinal);
            var game = dash > 0 && int.TryParse(id[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out var gameId)
                ? await AssignedTo(device.Id).Where(g => g.Id == gameId).Select(g => new SyncGame(g.Id, g.PlatformId, g.Path, g.ExecutablePath, false)).FirstOrDefaultAsync(ct)
                : null;
            var set = game == null ? null : Sets().Build(game);
            var file = set?.Files.FirstOrDefault(f => f.Key == id[(dash + 1)..]);
            if (file == null) return NoFile();
            if (set!.State != SyncState.Ready) return NotReady();

            var hash = await _context.SyncFileHashes.AsNoTracking().FirstOrDefaultAsync(h => h.GameId == game!.Id && h.FileKey == file.Key, ct);
            if (hash == null || hash.Size != file.Size || hash.ChangedTicks != file.ChangedTicks) return NotReady();
            return Send(file.FullPath, file.Size, file.ChangedTicks, hash.Sha256);
        }

        private ObjectResult NoFile() => Refuse(StatusCodes.Status404NotFound, "file_not_found", "This device has no such file.");

        private ObjectResult NotReady() => Refuse(StatusCodes.Status409Conflict, "file_not_ready", "The file changed or has no checksum yet. Read the manifest again.");

        // The unchanged file: an ETag names exactly one content, so a transfer can go on where it stopped
        private ActionResult Send(string path, long size, long changedTicks, string sha256)
        {
            FileStream file;
            try
            {
                file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.Warn($"[Sync] Can't open {path}: {ex.Message}");
                return Refuse(StatusCodes.Status503ServiceUnavailable, "file_unavailable", "The file can't be read right now.");
            }
            if (!FileHashService.Is(file, size, changedTicks))
            {
                file.Dispose();
                return NotReady();
            }
            Response.Headers.CacheControl = "no-store, no-transform";
            return File(file, "application/octet-stream", lastModified: null, new EntityTagHeaderValue($"\"{sha256}\""), enableRangeProcessing: true);
        }

        [HttpGet("bios")]
        public async Task<ActionResult> GetBiosFiles(CancellationToken ct)
        {
            var device = await DeviceAsync(ct);
            if (device == null) return Unknown();
            var files = new List<object>();
            foreach (var (id, name, info) in await ReleasedBiosAsync(device.Id, ct))
            {
                try { files.Add(new { id, name, size = info.Length, sha256 = await BiosHashAsync(info, ct) }); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.Warn($"[Sync] Can't read {info.FullName}: {ex.Message}"); }
            }
            return Ok(new { apiVersion = ApiVersion, files });
        }

        [HttpGet("bios/{id}")]
        public async Task<ActionResult> DownloadBios(string id, CancellationToken ct)
        {
            var device = await DeviceAsync(ct);
            if (device == null) return Unknown();
            var info = (await ReleasedBiosAsync(device.Id, ct)).FirstOrDefault(f => f.Id == id).File;
            if (info == null) return NoFile();
            try
            {
                return Send(info.FullName, info.Length, FileChange.Ticks(info.FullName), await BiosHashAsync(info, ct));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Refuse(StatusCodes.Status503ServiceUnavailable, "file_unavailable", "The file can't be read right now.");
            }
        }

        // Released for the device by name, and there
        private async Task<List<(string Id, string Name, FileInfo File)>> ReleasedBiosAsync(int deviceId, CancellationToken ct)
        {
            var names = await _context.SyncDeviceBiosFiles.AsNoTracking().Where(f => f.DeviceId == deviceId).OrderBy(f => f.FileName).Select(f => f.FileName).ToListAsync(ct);
            if (names.Count == 0) return new();
            var folders = _bios.ReadFolders(_bios.Directories());
            return names.Where(BiosFiles.Known.Contains).Select(name => (Name: name, File: BiosFiles.Find(folders, name))).Where(f => f.File != null)
                .Select(f => ("bios-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(f.Name.ToLowerInvariant())))[..32].ToLowerInvariant(), f.Name, new FileInfo(ServedFiles.RealPath(f.File!)))).ToList();
        }

        private static async Task<string> BiosHashAsync(FileInfo info, CancellationToken ct)
        {
            var key = (info.FullName, info.Length, FileChange.Ticks(info.FullName));
            if (_biosHashes.TryGetValue(key, out var known)) return known;
            using var file = info.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return _biosHashes[key] = Convert.ToHexString(await SHA256.HashDataAsync(file, ct)).ToLowerInvariant();
        }
    }

    public class PairRequest
    {
        public string? Code { get; set; }
    }
}
