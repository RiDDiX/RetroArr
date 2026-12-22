using Microsoft.AspNetCore.Mvc;
using RetroArr.Core.Prowlarr;
using RetroArr.Core.Configuration;
using RetroArr.Core.MetadataSource;
using RetroArr.Core.MetadataSource.Igdb;
using RetroArr.Core.MetadataSource.ScreenScraper;
using RetroArr.Core.MetadataSource.Gog;
using RetroArr.Core.Jackett;
using RetroArr.Core.MetadataSource.Steam;
using RetroArr.Core.Games;
using System.Linq;
using System.Threading.Tasks;
using System.Collections.Generic;
using System;
using System.IO;
using System.Diagnostics.CodeAnalysis;
using static RetroArr.Api.V3.Settings.SecretMask;

namespace RetroArr.Api.V3.Settings
{
    [ApiController]
    [Route("api/v3/settings")]
    [Route("api/v3/metadata/igdb")]
    [SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes")]
    [SuppressMessage("Microsoft.Design", "CA1002:DoNotExposeGenericLists")]
    [SuppressMessage("Microsoft.Performance", "CA1869:CacheAndReuseJsonSerializerOptions")]
    public class SettingsController : ControllerBase
    {
        private static readonly NLog.Logger _logger = NLog.LogManager.GetLogger(RetroArr.Core.Logging.AppLoggerService.Configuration);
        private readonly ProwlarrSettings _prowlarrSettings;
        private readonly JackettSettings _jackettSettings;
        private readonly ConfigurationService _configService;
        private readonly IGameMetadataServiceFactory _metadataServiceFactory;
        private readonly SteamClient _steamClient;
        private readonly IGameRepository _gameRepository;
        private readonly GogDownloadTracker _gogDownloadTracker;

        public SettingsController(
            ProwlarrSettings prowlarrSettings, 
            JackettSettings jackettSettings, 
            ConfigurationService configService, 
            IGameMetadataServiceFactory metadataServiceFactory,
            SteamClient steamClient,
            IGameRepository gameRepository,
            GogDownloadTracker gogDownloadTracker)
        {
            _prowlarrSettings = prowlarrSettings;
            _jackettSettings = jackettSettings;
            _configService = configService;
            _metadataServiceFactory = metadataServiceFactory;
            _steamClient = steamClient;
            _gameRepository = gameRepository;
            _gogDownloadTracker = gogDownloadTracker;
        }

        [HttpPost("prowlarr")]
        public IActionResult SaveProwlarrSettings([FromBody] ProwlarrSettings request)
        {
            // Merge: keep existing secret if the request sends the masked placeholder
            var existing = _configService.LoadProwlarrSettings();
            if (!TryFillIn(request.ApiKey, existing.ApiKey, SameServer(request.Url, existing.Url), out var apiKey))
                return BadRequest(new { success = false, message = "The Prowlarr address changed, re-enter the API key." });
            request.ApiKey = apiKey;

            _logger.Info($"[Settings] Saving Prowlarr Settings. ENABLED = {request.Enabled}");

            // Save to persistent storage; throws when that fails, and then nothing changed
            _configService.SaveProwlarrSettings(request);

            // Update the injected singleton so other services see the change immediately
            _prowlarrSettings.Url = request.Url;
            _prowlarrSettings.ApiKey = request.ApiKey;
            _prowlarrSettings.Enabled = request.Enabled;

            return Ok(new { success = true });
        }

        [HttpGet("prowlarr")]
        public ActionResult GetProwlarrSettings()
        {
            var settings = _configService.LoadProwlarrSettings();
            return Ok(new
            {
                settings.Url,
                ApiKey = MaskSecret(settings.ApiKey),
                settings.Enabled,
                settings.IsConfigured
            });
        }

        [HttpPost("jackett")]
        public IActionResult SaveJackettSettings([FromBody] JackettSettings request)
        {
            // Merge: keep existing secret if the request sends the masked placeholder
            var existing = _configService.LoadJackettSettings();
            if (!TryFillIn(request.ApiKey, existing.ApiKey, SameServer(request.Url, existing.Url), out var apiKey))
                return BadRequest(new { success = false, message = "The Jackett address changed, re-enter the API key." });
            request.ApiKey = apiKey;

            _logger.Info($"[Settings] Saving Jackett Settings. ENABLED = {request.Enabled}");

            // Save to persistent storage; throws when that fails, and then nothing changed
            _configService.SaveJackettSettings(request);

            // Update the injected singleton so other services see the change immediately
            _jackettSettings.Url = request.Url;
            _jackettSettings.ApiKey = request.ApiKey;
            _jackettSettings.Enabled = request.Enabled;

            return Ok(new { success = true });
        }

        [HttpGet("jackett")]
        public ActionResult GetJackettSettings()
        {
            var settings = _configService.LoadJackettSettings();
            return Ok(new
            {
                settings.Url,
                ApiKey = MaskSecret(settings.ApiKey),
                settings.Enabled,
                settings.IsConfigured
            });
        }

        [HttpGet("searchcategories")]
        public ActionResult GetSearchCategorySettings()
        {
            return Ok(_configService.LoadSearchCategorySettings());
        }

        [HttpPost("searchcategories")]
        public IActionResult SaveSearchCategorySettings([FromBody] SearchCategorySettings request)
        {
            _configService.SaveSearchCategorySettings(request);
            return Ok(new { success = true });
        }

        [HttpPost("/api/v3/metadata/igdb")]
        public IActionResult SaveIgdbSettings([FromBody] IgdbSettings request)
        {
            // Merge: keep existing secret if the request sends the masked placeholder
            if (IsMaskedOrEmpty(request.ClientSecret))
            {
                var existing = _configService.LoadIgdbSettings();
                request.ClientSecret = existing.ClientSecret;
            }

            // Save to persistent storage
            _configService.SaveIgdbSettings(request);
            
            // Refresh the IGDB service with new configuration
            _metadataServiceFactory.RefreshConfiguration();

            return Ok(new { success = true, message = "IGDB settings saved and configuration refreshed." });
        }

        [HttpGet("igdb")]
        public ActionResult GetIgdbSettings()
        {
            var settings = _configService.LoadIgdbSettings();
            return Ok(new
            {
                settings.ClientId,
                ClientSecret = MaskSecret(settings.ClientSecret),
                settings.IsConfigured
            });
        }

        [HttpPost("steam")]
        public IActionResult SaveSteamSettings([FromBody] SteamSettings request)
        {
            // Merge: keep existing secret if the request sends the masked placeholder
            if (IsMaskedOrEmpty(request.ApiKey))
            {
                var existing = _configService.LoadSteamSettings();
                request.ApiKey = existing.ApiKey;
            }

            // Save to persistent storage
            _configService.SaveSteamSettings(request);
            
            return Ok(new { success = true, message = "Steam settings saved." });
        }

        [HttpGet("steam")]
        public ActionResult GetSteamSettings()
        {
            var settings = _configService.LoadSteamSettings();
            return Ok(new
            {
                ApiKey = MaskSecret(settings.ApiKey),
                settings.SteamId,
                settings.IsConfigured
            });
        }

        [HttpDelete("steam")]
        public async Task<IActionResult> DeleteSteamSettings()
        {
            var emptySettings = new SteamSettings { ApiKey = "", SteamId = "" };
            _configService.SaveSteamSettings(emptySettings);
            
            var deletedCount = await _gameRepository.DeleteSteamGamesAsync();
            return Ok(new { success = true, message = $"Steam settings cleared and {deletedCount} games removed." });
        }

        [HttpDelete("igdb")]
        public IActionResult DeleteIgdbSettings()
        {
            var emptySettings = new IgdbSettings { ClientId = "", ClientSecret = "" };
            _configService.SaveIgdbSettings(emptySettings);
            _metadataServiceFactory.RefreshConfiguration();
            return Ok(new { success = true, message = "IGDB settings cleared." });
        }

        [HttpPost("steam/test")]
        public async Task<IActionResult> TestSteamSettings([FromBody] SteamSettings request)
        {
            // Resolve masked API key from saved config
            var apiKey = request.ApiKey;
            if (IsMaskedOrEmpty(apiKey))
            {
                apiKey = _configService.LoadSteamSettings().ApiKey;
            }

            try
            {
                var tempClient = new SteamClient(apiKey);
                var profile = await tempClient.GetPlayerProfileAsync(request.SteamId);
                
                if (profile == null)
                {
                    return BadRequest(new { success = false, message = "Connection failed: Invalid API Key or Steam ID. Profile could not be retrieved." });
                }

                var userName = profile.PersonaName;
                return Ok(new { success = true, message = $"Connected as {userName}", userName = userName });
            }
            catch (Exception ex)
            {
                return BadRequest(new { success = false, message = ex.Message });
            }
        }

        // ==================== Steam Sync (background job) ====================

        private static readonly object _steamSyncLock = new();
        private static volatile bool _isSyncingSteam;
        private static volatile bool _steamSyncCancellationRequested;
        private static int _steamSyncTotal;
        private static int _steamSyncProgress;
        private static int _steamSyncAdded;
        private static int _steamSyncLinked;
        private static int _steamSyncSkipped;
        private static int _steamSyncFailed;
        private static string? _steamSyncCurrentGame;
        private static string? _steamSyncError;

        [HttpPost("steam/sync")]
        public async Task<IActionResult> SyncSteamLibrary()
        {
            var settings = _configService.LoadSteamSettings();
            if (!settings.IsConfigured)
                return BadRequest(new { success = false, message = "Steam not configured" });

            // Claimed before the first await, so a second click during the fetch can't start a second run
            lock (_steamSyncLock)
            {
                if (_isSyncingSteam)
                    return Conflict(new { success = false, message = "A Steam sync is already in progress." });
                _isSyncingSteam = true;
            }

            // Pre-fetch Steam library (fast, single API call) before going background
            List<SteamUserGame> steamGames;
            try
            {
                var client = new SteamClient(settings.ApiKey);
                steamGames = await client.GetOwnedGamesAsync(settings.SteamId);
            }
            catch (Exception ex)
            {
                _isSyncingSteam = false;
                return BadRequest(new { success = false, message = $"Failed to fetch Steam library: {ex.Message}" });
            }

            if (steamGames.Count == 0)
            {
                _isSyncingSteam = false;
                return Ok(new { success = true, message = "Steam returned no games: the library is empty, or the game details of the profile are private. Nothing to sync.", count = 0 });
            }

            // Reset progress and start background processing
            _steamSyncCancellationRequested = false;
            _steamSyncTotal = steamGames.Count;
            _steamSyncProgress = 0;
            _steamSyncAdded = 0;
            _steamSyncLinked = 0;
            _steamSyncSkipped = 0;
            _steamSyncFailed = 0;
            _steamSyncCurrentGame = null;
            _steamSyncError = null;

            // Capture references for the background task
            var gameRepository = _gameRepository;
            var metadataServiceFactory = _metadataServiceFactory;

            _ = Task.Run(async () =>
            {
                try
                {
                    var findExisting = SteamMatcher(await gameRepository.GetSteamRowsAsync());
                    var metadataService = metadataServiceFactory.CreateService();

                    foreach (var steamGame in steamGames)
                    {
                        if (_steamSyncCancellationRequested)
                        {
                            _logger.Info("[SteamSync] Cancelled by user.");
                            break;
                        }

                        _steamSyncProgress++;
                        _steamSyncCurrentGame = steamGame.Name;

                        try
                        {
                            var existingGame = findExisting(steamGame.AppId, steamGame.Name);

                            if (existingGame != null)
                            {
                                if (!existingGame.SteamId.HasValue || existingGame.SteamId != steamGame.AppId)
                                {
                                    await gameRepository.UpdateFieldsAsync(existingGame.Id, g => g.SteamId = steamGame.AppId);
                                    _steamSyncLinked++;
                                    _logger.Info($"[SteamSync] Linked '{existingGame.Title}' to Steam AppID: {steamGame.AppId}");
                                }
                                else
                                {
                                    _steamSyncSkipped++;
                                }
                            }
                            else
                            {
                                var newGame = new Game
                                {
                                    Title = steamGame.Name,
                                    SteamId = steamGame.AppId,
                                    Added = DateTime.UtcNow,
                                    Status = GameStatus.Announced,
                                    Monitored = true,
                                    PlatformId = PlatformDefinitions.SteamPlatformId,
                                    IsExternal = true
                                };

                                try
                                {
                                    var searchResults = await metadataService.SearchGamesAsync(steamGame.Name);
                                    var match = searchResults.FirstOrDefault();
                                    if (match != null)
                                    {
                                        newGame.IgdbId = match.IgdbId;
                                        newGame.Overview = match.Overview;
                                        newGame.Images = match.Images;
                                        newGame.Genres = match.Genres;
                                        newGame.Developer = match.Developer;
                                        newGame.Publisher = match.Publisher;
                                        newGame.ReleaseDate = match.ReleaseDate;
                                        newGame.Year = match.Year;
                                        newGame.Rating = match.Rating;
                                    }
                                    await Task.Delay(150);
                                }
                                catch (Exception)
                                {
                                    // Enrichment failure is non-fatal; game is still added without metadata
                                }

                                // Enrich with ProtonDB tier
                                try
                                {
                                    var protonClient = new ProtonDbClient();
                                    var tier = await protonClient.GetTierAsync(steamGame.AppId);
                                    if (!string.IsNullOrEmpty(tier))
                                        newGame.ProtonDbTier = tier;
                                }
                                catch (Exception)
                                {
                                    // ProtonDB enrichment failure is non-fatal
                                }

                                await gameRepository.AddAsync(newGame);
                                _steamSyncAdded++;
                            }
                        }
                        catch (Exception ex)
                        {
                            _steamSyncFailed++;
                            _logger.Error($"[SteamSync] Error processing '{steamGame.Name}': {ex.Message}");
                        }
                    }

                    _logger.Info($"[SteamSync] Complete. Total: {steamGames.Count}, Added: {_steamSyncAdded}, Linked: {_steamSyncLinked}, Skipped: {_steamSyncSkipped}, Failed: {_steamSyncFailed}");
                }
                catch (Exception ex)
                {
                    _steamSyncError = ex.Message;
                    _logger.Error($"[SteamSync] Fatal error: {ex}");
                }
                finally
                {
                    _isSyncingSteam = false;
                }
            });

            return Ok(new { success = true, message = $"Steam sync started for {steamGames.Count} games. Check status for progress." });
        }

        [HttpGet("steam/sync/status")]
        public IActionResult GetSteamSyncStatus()
        {
            return Ok(new
            {
                isSyncing = _isSyncingSteam,
                total = _steamSyncTotal,
                progress = _steamSyncProgress,
                added = _steamSyncAdded,
                linked = _steamSyncLinked,
                skipped = _steamSyncSkipped,
                failed = _steamSyncFailed,
                currentGame = _steamSyncCurrentGame,
                error = _steamSyncError
            });
        }

        [HttpPost("steam/sync/cancel")]
        public IActionResult CancelSteamSync()
        {
            if (!_isSyncingSteam)
                return Ok(new { message = "No Steam sync is running." });

            _steamSyncCancellationRequested = true;
            _logger.Info("[SteamSync] Cancellation requested.");
            return Ok(new { message = "Cancellation requested." });
        }

        // The row an owned app belongs to: the one with its AppID on any platform, else the same title on the
        // Steam or PC platform (a same-named game elsewhere, a PS2 "Doom", is another game). The first row by id wins.
        public static Func<int, string?, GameListDto?> SteamMatcher(IEnumerable<GameListDto> rows)
        {
            var bySteamId = new Dictionary<int, GameListDto>();
            var byTitle = new Dictionary<string, GameListDto>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                if (row.SteamId is int steamId) bySteamId.TryAdd(steamId, row);
                if (row.PlatformId is PlatformDefinitions.SteamPlatformId or PlatformDefinitions.PcPlatformId) byTitle.TryAdd(row.Title, row);
            }
            return (appId, name) => bySteamId.GetValueOrDefault(appId) ?? (name == null ? null : byTitle.GetValueOrDefault(name));
        }

        [HttpGet("screenscraper")]
        public ActionResult GetScreenScraperSettings()
        {
            var settings = _configService.LoadScreenScraperSettings();
            return Ok(new
            {
                settings.Username,
                Password = MaskSecret(settings.Password),
                settings.Enabled,
                settings.IsConfigured
            });
        }

        [HttpPost("screenscraper")]
        public IActionResult SaveScreenScraperSettings([FromBody] ScreenScraperSettings request)
        {
            // Merge: keep existing secret if the request sends the masked placeholder
            var existing = _configService.LoadScreenScraperSettings();
            if (IsMaskedOrEmpty(request.Password)) request.Password = existing.Password;

            // Dev credentials are app-level - never accept from frontend, always keep existing/env values
            request.DevId = existing.DevId;
            request.DevPassword = existing.DevPassword;

            _configService.SaveScreenScraperSettings(request);
            _metadataServiceFactory.RefreshConfiguration();
            _logger.Info($"[Settings] Saving ScreenScraper Settings. ENABLED = {request.Enabled}");
            return Ok(new { success = true, message = "ScreenScraper settings saved." });
        }

        [HttpPost("screenscraper/test")]
        public async Task<IActionResult> TestScreenScraperSettings([FromBody] ScreenScraperSettings request)
        {
            try
            {
                var existingSettings = _configService.LoadScreenScraperSettings();
                var devId = existingSettings.DevId;
                var devPassword = existingSettings.DevPassword;
                var password = IsMaskedOrEmpty(request.Password) ? existingSettings.Password : request.Password;

                using var httpClient = new System.Net.Http.HttpClient();
                var client = new RetroArr.Core.MetadataSource.ScreenScraper.ScreenScraperClient(
                    httpClient, request.Username, password, devId, devPassword);
                
                var (status, results) = await client.SearchGamesByNameAsync("Super Mario World", 4); // SNES system ID

                if (status == RetroArr.Core.MetadataSource.ScreenScraper.ScreenScraperStatus.QuotaExceeded)
                    return Ok(new { success = false, message = "Daily ScreenScraper quota reached" });
                if (status == RetroArr.Core.MetadataSource.ScreenScraper.ScreenScraperStatus.AuthFailed)
                    return Ok(new { success = false, message = "Login failed, check username and password" });
                if (status == RetroArr.Core.MetadataSource.ScreenScraper.ScreenScraperStatus.Unconfigured)
                    return Ok(new { success = false, message = "ScreenScraper dev credentials are not configured in this build" });
                if (status == RetroArr.Core.MetadataSource.ScreenScraper.ScreenScraperStatus.NetworkError)
                    return Ok(new { success = false, message = "Network error talking to ScreenScraper" });
                if (results.Count > 0)
                    return Ok(new { success = true, message = $"Connection successful! Found: {results[0].GetName()}" });
                return Ok(new { success = true, message = "Connection successful (API responded, no results for test query)" });
            }
            catch (Exception ex)
            {
                return BadRequest(new { success = false, error = $"Connection failed: {ex.Message}" });
            }
        }

        [HttpDelete("screenscraper")]
        public IActionResult DeleteScreenScraperSettings()
        {
            var emptySettings = new ScreenScraperSettings { Username = "", Password = "", Enabled = false };
            _configService.SaveScreenScraperSettings(emptySettings);
            _metadataServiceFactory.RefreshConfiguration();
            return Ok(new { success = true, message = "ScreenScraper settings cleared." });
        }

        // ==================== Proxy Settings ====================

        [HttpGet("proxy")]
        public ActionResult GetProxySettings()
        {
            var settings = _configService.LoadProxySettings();
            return Ok(new
            {
                settings.Enabled,
                settings.Type,
                settings.Host,
                settings.Port,
                settings.Username,
                Password = MaskSecret(settings.Password),
                settings.BypassLocal,
                settings.BypassList,
                settings.IsConfigured
            });
        }

        [HttpPost("proxy")]
        public IActionResult SaveProxySettings([FromBody] RetroArr.Core.Configuration.ProxySettings request)
        {
            var existing = _configService.LoadProxySettings();
            var sameServer = string.IsNullOrWhiteSpace(request.Host)
                || (string.Equals(request.Type, existing.Type, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(request.Host, existing.Host, StringComparison.OrdinalIgnoreCase) && request.Port == existing.Port);
            if (!TryFillIn(request.Password, existing.Password, sameServer, out var password))
                return BadRequest(new { success = false, message = "The proxy address changed, re-enter the password." });
            request.Password = password;

            _configService.SaveProxySettings(request);
            RetroArr.Core.Configuration.ProxyConfigurator.Instance.Update(request);
            _logger.Info($"[Settings] Saving Proxy Settings. Enabled = {request.Enabled}, Type = {request.Type}");
            return Ok(new { success = true, message = "Proxy settings saved." });
        }

        // ==================== TheGamesDB Settings ====================

        [HttpGet("thegamesdb")]
        public ActionResult GetTheGamesDbSettings()
        {
            var settings = _configService.LoadTheGamesDbSettings();
            return Ok(new
            {
                ApiKey = MaskSecret(settings.ApiKey),
                settings.Enabled,
                settings.IsConfigured
            });
        }

        [HttpPost("thegamesdb")]
        public IActionResult SaveTheGamesDbSettings([FromBody] TheGamesDbSettings request)
        {
            var existing = _configService.LoadTheGamesDbSettings();
            if (IsMaskedOrEmpty(request.ApiKey)) request.ApiKey = existing.ApiKey;

            _configService.SaveTheGamesDbSettings(request);
            _metadataServiceFactory.RefreshConfiguration();
            _logger.Info($"[Settings] Saving TheGamesDB Settings. ENABLED = {request.Enabled}");
            return Ok(new { success = true, message = "TheGamesDB settings saved." });
        }

        [HttpPost("thegamesdb/test")]
        public async Task<IActionResult> TestTheGamesDbSettings([FromBody] TheGamesDbSettings request)
        {
            try
            {
                var existing = _configService.LoadTheGamesDbSettings();
                var apiKey = IsMaskedOrEmpty(request.ApiKey) ? existing.ApiKey : request.ApiKey;
                if (string.IsNullOrWhiteSpace(apiKey))
                    return Ok(new { success = false, message = "Enter an API key first" });

                using var httpClient = new System.Net.Http.HttpClient();
                var client = new RetroArr.Core.MetadataSource.TheGamesDb.TheGamesDbClient(httpClient, apiKey);
                var (status, games, _) = await client.SearchGamesByNameAsync("super mario world");

                if (status == RetroArr.Core.MetadataSource.TheGamesDb.TheGamesDbStatus.QuotaExceeded)
                    return Ok(new { success = false, message = "TheGamesDB monthly allowance exceeded" });
                if (status == RetroArr.Core.MetadataSource.TheGamesDb.TheGamesDbStatus.AuthFailed)
                    return Ok(new { success = false, message = "Login failed, check your API key" });
                if (status == RetroArr.Core.MetadataSource.TheGamesDb.TheGamesDbStatus.NetworkError)
                    return Ok(new { success = false, message = "Network error talking to TheGamesDB" });
                if (games.Count > 0)
                    return Ok(new { success = true, message = $"Connection successful, found: {games[0].GameTitle}" });
                return Ok(new { success = true, message = "Connection successful (API responded, no results for test query)" });
            }
            catch (Exception ex)
            {
                return BadRequest(new { success = false, error = $"Connection failed: {ex.Message}" });
            }
        }

        [HttpDelete("thegamesdb")]
        public IActionResult DeleteTheGamesDbSettings()
        {
            var emptySettings = new TheGamesDbSettings { ApiKey = "", Enabled = false };
            _configService.SaveTheGamesDbSettings(emptySettings);
            _metadataServiceFactory.RefreshConfiguration();
            return Ok(new { success = true, message = "TheGamesDB settings cleared." });
        }

        // ==================== SteamGridDB Settings ====================

        [HttpGet("steamgriddb")]
        public ActionResult GetSteamGridDbSettings()
        {
            var settings = _configService.LoadSteamGridDbSettings();
            return Ok(new
            {
                ApiKey = MaskSecret(settings.ApiKey),
                settings.Enabled,
                settings.IsConfigured
            });
        }

        [HttpPost("steamgriddb")]
        public IActionResult SaveSteamGridDbSettings([FromBody] SteamGridDbSettings request)
        {
            var existing = _configService.LoadSteamGridDbSettings();
            if (IsMaskedOrEmpty(request.ApiKey)) request.ApiKey = existing.ApiKey;

            _configService.SaveSteamGridDbSettings(request);
            _metadataServiceFactory.RefreshConfiguration();
            _logger.Info($"[Settings] Saving SteamGridDB Settings. ENABLED = {request.Enabled}");
            return Ok(new { success = true, message = "SteamGridDB settings saved." });
        }

        [HttpPost("steamgriddb/test")]
        public async Task<IActionResult> TestSteamGridDbSettings([FromBody] SteamGridDbSettings request)
        {
            try
            {
                var existing = _configService.LoadSteamGridDbSettings();
                var apiKey = IsMaskedOrEmpty(request.ApiKey) ? existing.ApiKey : request.ApiKey;
                if (string.IsNullOrWhiteSpace(apiKey))
                    return Ok(new { success = false, message = "Enter an API key first" });

                using var httpClient = new System.Net.Http.HttpClient();
                var client = new RetroArr.Core.MetadataSource.SteamGridDb.SteamGridDbClient(httpClient, apiKey);
                var (status, games) = await client.SearchGamesAsync("super mario world");

                if (status == RetroArr.Core.MetadataSource.SteamGridDb.SteamGridDbStatus.AuthFailed)
                    return Ok(new { success = false, message = "Login failed, check your API key" });
                if (status == RetroArr.Core.MetadataSource.SteamGridDb.SteamGridDbStatus.NetworkError)
                    return Ok(new { success = false, message = "Network error talking to SteamGridDB" });
                if (games.Count > 0)
                    return Ok(new { success = true, message = $"Connection successful, found: {games[0].Name}" });
                return Ok(new { success = true, message = "Connection successful (API responded, no results for test query)" });
            }
            catch (Exception ex)
            {
                return BadRequest(new { success = false, error = $"Connection failed: {ex.Message}" });
            }
        }

        [HttpDelete("steamgriddb")]
        public IActionResult DeleteSteamGridDbSettings()
        {
            var emptySettings = new SteamGridDbSettings { ApiKey = "", Enabled = false };
            _configService.SaveSteamGridDbSettings(emptySettings);
            _metadataServiceFactory.RefreshConfiguration();
            return Ok(new { success = true, message = "SteamGridDB settings cleared." });
        }

        // ==================== Epic Store (anonymous metadata provider) ====================

        [HttpGet("epicstore")]
        public ActionResult GetEpicStoreSettings()
        {
            var settings = _configService.LoadEpicMetadataSettings();
            return Ok(new { settings.Enabled, settings.Locale, settings.Country });
        }

        [HttpPost("epicstore")]
        public IActionResult SaveEpicStoreSettings([FromBody] EpicMetadataSettings request)
        {
            var safe = request ?? new EpicMetadataSettings();
            if (string.IsNullOrWhiteSpace(safe.Locale)) safe.Locale = "en-US";
            if (string.IsNullOrWhiteSpace(safe.Country)) safe.Country = "US";
            _configService.SaveEpicMetadataSettings(safe);
            _metadataServiceFactory.RefreshConfiguration();
            return Ok(new { success = true, message = "Epic Store settings saved." });
        }

        [HttpPost("epicstore/test")]
        public async Task<IActionResult> TestEpicStoreSettings()
        {
            try
            {
                using var httpClient = new System.Net.Http.HttpClient();
                httpClient.Timeout = TimeSpan.FromSeconds(20);
                var client = new RetroArr.Core.MetadataSource.Epic.EpicMetadataClient(httpClient);
                var (status, elements) = await client.SearchAsync("fortnite");
                if (status == RetroArr.Core.MetadataSource.Epic.EpicMetadataStatus.NetworkError)
                    return Ok(new { success = false, message = "Could not reach Epic Store. Check scanner__metadata.log for the exact HTTP response." });
                if (elements.Count > 0)
                    return Ok(new { success = true, message = $"Connection successful, found: {elements[0].Title}" });
                return Ok(new { success = true, message = "Connection successful (no results for test query)" });
            }
            catch (Exception ex)
            {
                return BadRequest(new { success = false, error = $"Connection failed: {ex.GetType().Name}: {ex.Message}" });
            }
        }

        [HttpDelete("epicstore")]
        public IActionResult DeleteEpicStoreSettings()
        {
            _configService.SaveEpicMetadataSettings(new EpicMetadataSettings { Enabled = false });
            _metadataServiceFactory.RefreshConfiguration();
            return Ok(new { success = true, message = "Epic Store metadata disabled." });
        }

        // ==================== GOG Settings ====================

        [HttpGet("gog")]
        public ActionResult GetGogSettings()
        {
            var settings = _configService.LoadGogSettings();
            return Ok(new
            {
                settings.UserId,
                settings.Username,
                settings.IsConfigured,
                IsAuthenticated = !string.IsNullOrWhiteSpace(settings.RefreshToken)
            });
        }

        [HttpPost("gog")]
        public IActionResult SaveGogSettings([FromBody] GogSettings request)
        {
            // Merge: if tokens are not provided, keep existing values
            var existing = _configService.LoadGogSettings();
            if (string.IsNullOrWhiteSpace(request.RefreshToken) && request.RefreshToken != null)
                request.RefreshToken = null; // Explicit clear
            else if (request.RefreshToken == null)
                request.RefreshToken = existing.RefreshToken;
            if (string.IsNullOrWhiteSpace(request.AccessToken) && request.AccessToken != null)
                request.AccessToken = null;
            else if (request.AccessToken == null)
                request.AccessToken = existing.AccessToken;

            _configService.SaveGogSettings(request);
            return Ok(new { success = true, message = "GOG settings saved." });
        }

        [HttpDelete("gog")]
        public async Task<IActionResult> DeleteGogSettings()
        {
            var emptySettings = new GogSettings { RefreshToken = null, AccessToken = null };
            _configService.SaveGogSettings(emptySettings);
            
            var deletedCount = await _gameRepository.DeleteGogGamesAsync();
            return Ok(new { success = true, message = $"GOG settings cleared and {deletedCount} games removed." });
        }

        [HttpGet("gog/downloads/{gogId}")]
        public async Task<IActionResult> GetGogGameDownloads(string gogId)
        {
            try
            {
                var settings = _configService.LoadGogSettings();
                if (!settings.IsConfigured || string.IsNullOrEmpty(settings.RefreshToken))
                    return BadRequest(new { success = false, message = "GOG not configured. Please authenticate in Settings -> GOG." });

                _logger.Info($"[GOG] Fetching downloads for game ID: {gogId}");
                
                // Create client with refresh token
                var client = new GogClient(settings.RefreshToken);
                
                // Always refresh the access token before API calls (tokens expire quickly)
                _logger.Info("[GOG] Refreshing access token...");
                var refreshed = await client.RefreshTokenAsync(GogClient.GalaxyClientId, GogClient.GalaxyClientSecret);
                if (!refreshed)
                {
                    _logger.Error("[GOG] Failed to refresh access token");
                    return BadRequest(new { success = false, message = "Failed to authenticate with GOG. Please re-authenticate in Settings -> GOG." });
                }
                _configService.SaveGogRefreshToken(client.RefreshToken);
                _logger.Info("[GOG] access token refreshed");

                var downloads = await client.GetGameDownloadsAsync(gogId);
                _logger.Info($"[GOG] Found {downloads.Count} downloads for game ID: {gogId}");
                
                return Ok(new { success = true, downloads });
            }
            catch (Exception ex)
            {
                _logger.Error($"[GOG] Error fetching downloads: {ex.Message}");
                return BadRequest(new { success = false, message = ex.Message });
            }
        }

        [HttpGet("gog/download-status")]
        public IActionResult GetGogDownloadStatus()
        {
            var downloads = _gogDownloadTracker.GetAll();
            return Ok(downloads.Select(d => new
            {
                d.Id,
                d.GameTitle,
                d.FileName,
                d.FilePath,
                d.TotalBytes,
                d.BytesDownloaded,
                d.ProgressPercent,
                State = d.State.ToString(),
                d.ErrorMessage,
                d.StartedAt,
                d.CompletedAt
            }));
        }

        [HttpDelete("gog/download-status/{trackId}")]
        public IActionResult RemoveGogDownloadStatus(string trackId)
        {
            _gogDownloadTracker.Remove(trackId);
            return Ok(new { message = "Removed" });
        }
    }
}
