using Microsoft.AspNetCore.Mvc;
using RetroArr.Core.Configuration;
using RetroArr.Core.Games;
using RetroArr.Core.MetadataSource;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Diagnostics.CodeAnalysis;

namespace RetroArr.Api.V3.Settings
{
    [ApiController]
    [Route("api/v3/[controller]")]
    [SuppressMessage("Microsoft.Design", "CA1034:NestedTypesShouldNotBeVisible")]
    public class MediaController : ControllerBase
    {
        private static readonly NLog.Logger _logger = NLog.LogManager.GetLogger(RetroArr.Core.Logging.AppLoggerService.ScannerMedia);
        private readonly ConfigurationService _configService;
        private readonly MediaScannerService _scannerService;
        private readonly IGameRepository _gameRepository;
        private readonly IGameMetadataServiceFactory _metadataServiceFactory;
        private readonly LocalMediaExportService _localMediaExport;

        public MediaController(ConfigurationService configService, MediaScannerService scannerService, IGameRepository gameRepository, IGameMetadataServiceFactory metadataServiceFactory, LocalMediaExportService localMediaExport)
        {
            _configService = configService;
            _scannerService = scannerService;
            _gameRepository = gameRepository;
            _metadataServiceFactory = metadataServiceFactory;
            _localMediaExport = localMediaExport;
        }

        [HttpGet]
        public IActionResult GetSettings()
        {
            return Ok(_configService.LoadMediaSettings());
        }

        // Each settings tab sends only its own fields, the rest stays as it is
        [HttpPost]
        public IActionResult SaveSettings([FromBody] Newtonsoft.Json.Linq.JObject body)
        {
            var before = _configService.LoadMediaSettings();
            var settings = _configService.LoadMediaSettings();
            try
            {
                Newtonsoft.Json.JsonConvert.PopulateObject(body?.ToString() ?? "{}", settings);
            }
            catch (Newtonsoft.Json.JsonException ex)
            {
                return BadRequest(new { message = $"Invalid media settings: {ex.Message}" });
            }
            var trashProblem = TrashPathProblem(before, settings);
            if (trashProblem != null) return BadRequest(new { message = trashProblem });
            _configService.SaveMediaSettings(settings);
            // Best-effort mkdir for every configured rooted path so a fresh
            // setup doesn't fail at the first download or scan.
            foreach (var p in new[] { settings.FolderPath, settings.DownloadPath, settings.DestinationPath, settings.BiosPath, settings.TrashPath })
            {
                if (string.IsNullOrWhiteSpace(p) || !System.IO.Path.IsPathRooted(p)) continue;
                try { System.IO.Directory.CreateDirectory(p); }
                catch (Exception ex) { _logger.Warn($"[Media] Could not create '{p}': {ex.Message}"); }
            }
            return Ok(new { message = "Media settings saved" });
        }

        // Emptying the trash and restores work inside the trash folder, so it can't be a system folder or sit in or
        // around the library or the download folder. Checked when one of those paths changes.
        private static string? TrashPathProblem(MediaSettings before, MediaSettings after)
        {
            if (before.TrashPath == after.TrashPath && before.FolderPath == after.FolderPath
                && before.DestinationPath == after.DestinationPath && before.DownloadPath == after.DownloadPath)
                return null;

            var trash = after.TrashPath;
            if (string.IsNullOrWhiteSpace(trash)) return null;
            if (!System.IO.Path.IsPathRooted(trash)) return $"The trash folder '{trash}' must be a full path.";
            if (RetroArr.Api.V3.Games.GameController.IsCriticalPath(trash)) return $"The trash folder can't be the system folder '{trash}'.";
            foreach (var (name, path) in new[] { ("library", after.FolderPath), ("library", after.DestinationPath), ("download", after.DownloadPath) })
            {
                if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathRooted(path)) continue;
                if (RetroArr.Api.V3.Games.GameController.IsSubPath(trash, path) || RetroArr.Api.V3.Games.GameController.IsSubPath(path, trash))
                    return $"The trash folder '{trash}' can't be the {name} folder '{path}', lie inside it or hold it.";
            }
            return null;
        }

        [HttpGet("permissions")]
        public IActionResult CheckPermissions()
        {
            var settings = _configService.LoadMediaSettings();
            var report = new RetroArr.Core.IO.PathPermissionsReport
            {
                ProcessUid = RetroArr.Core.IO.PathPermissionChecker.CurrentUid(),
                ProcessGid = RetroArr.Core.IO.PathPermissionChecker.CurrentGid(),
                PuidEnv = Environment.GetEnvironmentVariable("PUID"),
                PgidEnv = Environment.GetEnvironmentVariable("PGID")
            };

            report.Checks.Add(RetroArr.Core.IO.PathPermissionChecker.Check("FolderPath", settings.FolderPath));
            report.Checks.Add(RetroArr.Core.IO.PathPermissionChecker.Check("DownloadPath", settings.DownloadPath));
            report.Checks.Add(RetroArr.Core.IO.PathPermissionChecker.Check("DestinationPath", settings.DestinationPath));
            report.Checks.Add(RetroArr.Core.IO.PathPermissionChecker.Check("BiosPath", settings.BiosPath));
            report.Checks.Add(RetroArr.Core.IO.PathPermissionChecker.Check("TrashPath", settings.TrashPath));

            return Ok(report);
        }

        public class ScanRequest
        {
            [System.Text.Json.Serialization.JsonPropertyName("folderPath")]
            public string? FolderPath { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("platform")]
            public string? Platform { get; set; }

            // Scan the Wine prefix as an external library
            [System.Text.Json.Serialization.JsonPropertyName("external")]
            public bool External { get; set; }
        }

        [HttpPost("scan")]
        public IActionResult TriggerScan([FromBody] ScanRequest? request = null)
        {
            // Validate IGDB credentials before starting
            var igdbSettings = _configService.LoadIgdbSettings();
            if (!igdbSettings.IsConfigured)
            {
                return BadRequest(new { 
                    success = false, 
                    errorCode = "IGDB_NOT_CONFIGURED",
                    message = "IGDB credentials are required for scanning. Please configure them in the Metadata section." 
                });
            }

            if (request?.External == true)
            {
                var wine = _configService.LoadMediaSettings().WinePrefixPath;
                if (string.IsNullOrWhiteSpace(wine))
                    return BadRequest(new { message = "No Wine prefix is set." });
                if (!System.IO.Directory.Exists(wine))
                    return BadRequest(new { message = $"The Wine prefix '{wine}' does not exist." });
            }

            // The scanner would skip it, and "scan started" would be wrong
            if (_scannerService.IsScanning)
                return Conflict(new { message = MediaScannerService.ScanRunningMessage });
            // Not a 409: the UI answers that with its own text for a running scan
            if (_scannerService.ScanHold is { } hold)
                return StatusCode(503, new { message = hold });

            _logger.Info($"TriggerScan received. FolderPath: '{request?.FolderPath}', Platform: '{request?.Platform}', External: {request?.External == true}");
            // Run scan in background to avoid timeouts
            Task.Run(async () => 
            {
                try
                {
                    if (request?.External == true)
                        await _scannerService.ScanExternalAsync();
                    else
                        await _scannerService.ScanAsync(request?.FolderPath, request?.Platform);
                }
                catch (Exception ex)
                {
                    _logger.Error($"Background scan error: {ex}");
                }
            });

            return Ok(new { message = "Scan started in background. Check library in a few minutes." });
        }

        [HttpPost("scan/stop")]
        public IActionResult StopScan()
        {
            _scannerService.StopScan();
            return Ok(new { message = "Scan stopping. Check status bar." });
        }

        [HttpDelete("clean")]
        public async Task<IActionResult> CleanLibrary()
        {
            await _scannerService.CleanLibraryAsync();
            return Ok(new { message = "Library cleaned." });
        }

        [HttpGet("scan/status")]
        public IActionResult GetScanStatus()
        {
            return Ok(new
            {
                isScanning = _scannerService.IsScanning,
                lastGameFound = _scannerService.LastGameFound,
                gamesAddedCount = _scannerService.GamesAddedCount
            });
        }

        // Ad-hoc platform reconciliation. Fixes wrong PlatformId rows, drops
        // duplicates, then merges same-platform duplicates (cue/bin pairs etc.).
        [HttpPost("heal-platforms")]
        public async Task<IActionResult> HealPlatforms()
        {
            (int, int, int)? result;
            try { result = await _scannerService.HealPlatformsAsync(); }
            catch (OperationCanceledException)
            {
                // Stopped from the scan banner, as it holds the scan slot
                return Conflict(new { message = "Heal stopped - the rows fixed until then stay fixed." });
            }
            if (result == null)
                return Conflict(new { message = _scannerService.ScanHold ?? "A scan is already running - heal will run at the end of it." });
            var (healed, dupesDropped, mergedDuplicates) = result.Value;
            return Ok(new { healed, dupesDropped, mergedDuplicates });
        }

        // ==================== Metadata Rescan ====================

        private static volatile bool _isRescanningMetadata;
        private static volatile bool _rescanCancellationRequested;
        private static readonly object _rescanLock = new();
        public static bool IsRescanningMetadata => _isRescanningMetadata;

        private static int _metadataRescanTotal;
        private static int _metadataRescanProgress;
        private static int _metadataRescanUpdated;
        private static string? _metadataRescanCurrentGame;
        private static DateTime? _rescanStartedAt;

        public class MetadataRescanRequest
        {
            [System.Text.Json.Serialization.JsonPropertyName("platformId")]
            public int? PlatformId { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("missingOnly")]
            public bool MissingOnly { get; set; } = true;

            [System.Text.Json.Serialization.JsonPropertyName("preferredSource")]
            public string PreferredSource { get; set; } = "igdb";
        }

        [HttpPost("metadata/rescan")]
        public IActionResult TriggerMetadataRescan([FromBody] MetadataRescanRequest? request = null)
        {
            var igdbSettings = _configService.LoadIgdbSettings();
            // Claimed here, not in the background task, so a second click before it starts can't start a second run
            lock (_rescanLock)
            {
                if (_isRescanningMetadata)
                {
                    return Conflict(new { message = "A metadata rescan is already in progress." });
                }

                if (!igdbSettings.IsConfigured)
                {
                    return BadRequest(new
                    {
                        success = false,
                        errorCode = "IGDB_NOT_CONFIGURED",
                        message = "IGDB credentials are required for metadata rescan."
                    });
                }
                _isRescanningMetadata = true;
            }
            _rescanCancellationRequested = false;
            _metadataRescanProgress = 0;
            _metadataRescanUpdated = 0;
            _metadataRescanCurrentGame = null;
            _rescanStartedAt = DateTime.UtcNow;

            Task.Run(async () =>
            {
                try
                {
                    // Only the columns the selection reads: the run lasts hours to days on a big library
                    IEnumerable<GameMetadataRow> targetGames = await _gameRepository.GetMetadataRowsAsync(request?.PlatformId);

                    if (request?.MissingOnly == true)
                    {
                        var preferredSourceOverride = request?.PreferredSource;
                        targetGames = targetGames.Where(g =>
                        {
                            // A confirmed match stays with its source
                            if (g.Incomplete || g.MetadataConfirmedByUser)
                                return g.Incomplete;

                            var effectiveSrc = !string.IsNullOrEmpty(preferredSourceOverride)
                                ? preferredSourceOverride
                                : (g.PlatformId > 0 ? PlatformService.GetMetadataSource(g.PlatformId) : PlatformService.MetadataSourceIgdb);
                            var currentSrc = g.MetadataSource ?? "IGDB";
                            return !currentSrc.Equals(effectiveSrc, StringComparison.OrdinalIgnoreCase);
                        });
                    }

                    var gamesList = targetGames.ToList();
                    _metadataRescanTotal = gamesList.Count;
                    _logger.Info($"[MetadataRescan] Starting rescan for {gamesList.Count} games (platformId={request?.PlatformId}, missingOnly={request?.MissingOnly})");

                    var metadataService = _metadataServiceFactory.CreateService();
                    var titleCleaner = new TitleCleanerService();
                    var globalPreferredSource = request?.PreferredSource;

                    foreach (var game in gamesList)
                    {
                        if (_rescanCancellationRequested)
                        {
                            _logger.Info("[MetadataRescan] Cancelled by user.");
                            break;
                        }
                        _metadataRescanProgress++;
                        _metadataRescanCurrentGame = game.Title;
                        try
                        {
                            if (game.MetadataConfirmedByUser)
                            {
                                if (await RefreshConfirmedAsync(game, metadataService)) await Task.Delay(300);
                                continue;
                            }

                            string? platformKey = null;
                            if (game.PlatformId > 0)
                            {
                                var platform = PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.Id == game.PlatformId);
                                platformKey = platform?.FolderName;
                            }

                            var effectiveSource = !string.IsNullOrEmpty(globalPreferredSource)
                                ? globalPreferredSource
                                : (game.PlatformId > 0 ? PlatformService.GetMetadataSource(game.PlatformId) : PlatformService.MetadataSourceIgdb);
                            var useScreenScraperFirst = effectiveSource.Equals("screenscraper", StringComparison.OrdinalIgnoreCase);

                            var (cleanTitle, _) = titleCleaner.CleanGameTitle(game.Title);
                            var variants = titleCleaner.GenerateSearchVariants(cleanTitle);
                            if (variants.Count == 0) variants.Add(cleanTitle);

                            // Fix stored title if the cleaner improved it (e.g. stripped PS serial prefix), unless it was edited since
                            Action<Game> clean = _ => { };
                            bool titleCleaned = false;
                            if (!cleanTitle.Equals(game.Title, StringComparison.Ordinal) && !string.IsNullOrEmpty(cleanTitle))
                            {
                                _logger.Info($"[MetadataRescan] Title cleaned: '{game.Title}' → '{cleanTitle}'");
                                clean = g => { if (g.Title == game.Title) g.Title = cleanTitle; };
                                titleCleaned = true;
                            }

                            bool updated = false;

                            if (useScreenScraperFirst)
                            {
                                // ScreenScraper primary, IGDB fallback
                                var ssResults = await metadataService.SearchScreenScraperAsync(variants.First(), platformKey);
                                if (ssResults.Count > 0)
                                {
                                    var best = ssResults.First();
                                    await SaveMetadataAsync(game, g => { clean(g); ApplyMetadataToGame(g, best, "ScreenScraper"); });
                                    updated = true;
                                }

                                if (!updated)
                                {
                                    updated = await TryIgdbRescan(game, clean, metadataService, variants, platformKey);
                                }
                            }
                            else
                            {
                                // IGDB primary, ScreenScraper fallback
                                updated = await TryIgdbRescan(game, clean, metadataService, variants, platformKey);

                                if (!updated)
                                {
                                    var ssResults = await metadataService.SearchScreenScraperAsync(variants.First(), platformKey);
                                    if (ssResults.Count > 0)
                                    {
                                        var best = ssResults.First();
                                        await SaveMetadataAsync(game, g => { clean(g); ApplyMetadataToGame(g, best, "ScreenScraper"); });
                                    }
                                }
                            }

                            // Persist cleaned title even when no metadata was found
                            if (!updated && titleCleaned)
                            {
                                await _gameRepository.UpdateFieldsAsync(game.Id, clean);
                            }

                            await Task.Delay(300);
                        }
                        catch (Exception ex)
                        {
                            _logger.Error($"[MetadataRescan] Error for '{game.Title}': {ex.Message}");
                        }
                    }

                    _logger.Info($"[MetadataRescan] Complete. Updated {_metadataRescanUpdated}/{gamesList.Count} games.");
                }
                catch (Exception ex)
                {
                    _logger.Error($"[MetadataRescan] Fatal error: {ex}");
                }
                finally
                {
                    _isRescanningMetadata = false;
                }
            });

            return Ok(new { message = "Metadata rescan started in background." });
        }

        [HttpGet("metadata/rescan/status")]
        public IActionResult GetMetadataRescanStatus()
        {
            return Ok(new
            {
                isRescanning = _isRescanningMetadata,
                total = _metadataRescanTotal,
                progress = _metadataRescanProgress,
                updated = _metadataRescanUpdated,
                currentGame = _metadataRescanCurrentGame,
                startedAt = _rescanStartedAt?.ToString("o")
            });
        }

        [HttpPost("metadata/rescan/cancel")]
        public IActionResult CancelMetadataRescan()
        {
            if (!_isRescanningMetadata)
                return Ok(new { message = "No rescan is running." });

            _rescanCancellationRequested = true;
            _logger.Info("[MetadataRescan] Cancellation requested.");
            return Ok(new { message = "Cancellation requested." });
        }

        // The run reads the library once at its start and lasts hours to days, so each write goes to the row as it is
        // now and sets only the metadata: a move, a missing flag or an edit made since then stays. A game renamed or
        // matched by the user since then keeps that, not the match found for the title it had at the start.
        private async Task SaveMetadataAsync(GameMetadataRow start, Action<Game> apply)
        {
            var applied = false;
            var saved = await _gameRepository.UpdateFieldsAsync(start.Id, g =>
            {
                if (g.Title != start.Title || g.IgdbId != start.IgdbId || (g.MetadataConfirmedByUser && !start.MetadataConfirmedByUser)) return;
                apply(g);
                applied = true;
            });
            if (saved == null) return;
            if (!applied)
            {
                _logger.Info($"[MetadataRescan] '{start.Title}' was renamed or matched during the run, left as it is.");
                return;
            }
            try { await _localMediaExport.ExportMediaForGameAsync(saved); } catch (Exception mex) { _logger.Error($"[MetadataRescan] Media export error: {mex.Message}"); }
            _metadataRescanUpdated++;
        }

        // A match the user confirmed is never searched again: its data is read anew by its IGDB id, title and id stay.
        // Without one of its own (ScreenScraper, skipped in the review) the game is left as it is. An id whose title is
        // another may be left from the match before, so it is not trusted. False when nothing was asked.
        private async Task<bool> RefreshConfirmedAsync(GameMetadataRow start, GameMetadataService metadataService)
        {
            if (start.IgdbId is not > 0 || !(start.MetadataSource ?? "IGDB").Equals("IGDB", StringComparison.OrdinalIgnoreCase)) return false;

            var fresh = await metadataService.GetGameMetadataAsync(start.IgdbId.Value);
            if (fresh == null) return true;
            if (!string.Equals(fresh.Title, start.Title, StringComparison.OrdinalIgnoreCase))
            {
                _logger.Info($"[MetadataRescan] '{start.Title}' is confirmed, but its IGDB id {start.IgdbId} is '{fresh.Title}': left as it is.");
                return true;
            }
            await SaveMetadataAsync(start, game => ApplyIgdb(game, fresh));
            return true;
        }

        private static void ApplyIgdb(Game game, Game fullMeta)
        {
            game.Overview = fullMeta.Overview;
            game.Storyline = fullMeta.Storyline;
            game.Developer = fullMeta.Developer;
            game.Publisher = fullMeta.Publisher;
            game.Rating = fullMeta.Rating;
            game.RatingCount = fullMeta.RatingCount;
            game.Year = fullMeta.Year;
            game.ReleaseDate = fullMeta.ReleaseDate;
            game.Genres = fullMeta.Genres;
            game.Images = fullMeta.Images;
            game.NeedsMetadataReview = false;
            game.MetadataSource = "IGDB";
        }

        private async Task<bool> TryIgdbRescan(GameMetadataRow start, Action<Game> clean, GameMetadataService metadataService, List<string> variants, string? platformKey)
        {
            var searchResults = await metadataService.SearchGamesAsync(variants.First(), platformKey);
            if (searchResults.Count > 0)
            {
                var best = searchResults.First();
                if (best.IgdbId > 0)
                {
                    var fullMeta = await metadataService.GetGameMetadataAsync(best.IgdbId.Value);
                    if (fullMeta != null)
                    {
                        await SaveMetadataAsync(start, game =>
                        {
                            clean(game);
                            game.IgdbId = fullMeta.IgdbId;
                            game.Title = fullMeta.Title;
                            ApplyIgdb(game, fullMeta);
                        });
                        return true;
                    }
                }
            }
            return false;
        }

        private static void ApplyMetadataToGame(Game game, Game source, string metadataSource)
        {
            if (!string.IsNullOrEmpty(source.Title)) game.Title = source.Title;
            if (!string.IsNullOrEmpty(source.Overview)) game.Overview = source.Overview;
            if (source.Year > 0) game.Year = source.Year;
            if (!string.IsNullOrEmpty(source.Developer)) game.Developer = source.Developer;
            if (!string.IsNullOrEmpty(source.Publisher)) game.Publisher = source.Publisher;
            if (source.Rating.HasValue) game.Rating = source.Rating;
            if (source.Genres != null && source.Genres.Count > 0) game.Genres = source.Genres;
            if (source.Images != null)
            {
                if (!string.IsNullOrEmpty(source.Images.CoverUrl)) game.Images.CoverUrl = source.Images.CoverUrl;
                if (!string.IsNullOrEmpty(source.Images.CoverLargeUrl)) game.Images.CoverLargeUrl = source.Images.CoverLargeUrl;
                if (!string.IsNullOrEmpty(source.Images.BackgroundUrl)) game.Images.BackgroundUrl = source.Images.BackgroundUrl;
                if (!string.IsNullOrEmpty(source.Images.BannerUrl)) game.Images.BannerUrl = source.Images.BannerUrl;
                if (!string.IsNullOrEmpty(source.Images.BoxBackUrl)) game.Images.BoxBackUrl = source.Images.BoxBackUrl;
                if (!string.IsNullOrEmpty(source.Images.VideoUrl)) game.Images.VideoUrl = source.Images.VideoUrl;
                if (source.Images.Screenshots != null && source.Images.Screenshots.Count > 0)
                    game.Images.Screenshots = source.Images.Screenshots;
            }
            game.NeedsMetadataReview = false;
            game.MetadataSource = metadataSource;
        }
    }
}
