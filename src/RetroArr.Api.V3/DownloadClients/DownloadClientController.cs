using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using RetroArr.Core.Download;
using RetroArr.Core.Download.TrackedDownloads;
using RetroArr.Core.Configuration;
using RetroArr.Core.Download.History;
using RetroArr.Core.Logging;
using System.Diagnostics.CodeAnalysis;

namespace RetroArr.Api.V3.DownloadClients
{
    [ApiController]
    [Route("api/v3/downloadclient")]
    [SuppressMessage("Microsoft.Performance", "CA1860:AvoidUsingAnyWhenUseCount")]
    [SuppressMessage("Microsoft.Maintainability", "CA1508:AvoidDeadConditionalCode")]
    [SuppressMessage("Microsoft.Design", "CA1056:UriPropertiesShouldNotBeStrings")]
    public class DownloadClientController : ControllerBase
    {
        private static readonly NLog.Logger _logger = NLog.LogManager.GetLogger(RetroArr.Core.Logging.AppLoggerService.DownloadClient);
        private readonly List<DownloadClient> _clients;
        private readonly ConfigurationService _configService;
        private readonly ImportStatusService _importStatus;
        private readonly DownloadPlatformTracker _platformTracker;
        private readonly TrackedDownloadService _trackedDownloadService;
        private readonly CompletedDownloadService _completedDownloadService;
        private readonly DownloadHistoryRepository _historyRepo;
        private readonly DownloadBlacklistRepository _blacklistRepo;
        private readonly RetroArr.Core.Games.IGameRepository _gameRepository;

        public DownloadClientController(
            ConfigurationService configService,
            ImportStatusService importStatus,
            DownloadPlatformTracker platformTracker,
            TrackedDownloadService trackedDownloadService,
            CompletedDownloadService completedDownloadService,
            DownloadHistoryRepository historyRepo,
            DownloadBlacklistRepository blacklistRepo,
            RetroArr.Core.Games.IGameRepository gameRepository)
        {
            _configService = configService;
            _importStatus = importStatus;
            _platformTracker = platformTracker;
            _trackedDownloadService = trackedDownloadService;
            _completedDownloadService = completedDownloadService;
            _historyRepo = historyRepo;
            _blacklistRepo = blacklistRepo;
            _gameRepository = gameRepository;
            _clients = _configService.LoadDownloadClients();
        }

        [HttpGet]
        public ActionResult<List<DownloadClient>> GetAll()
        {
            return Ok(_clients.Select(WithoutSecrets).ToList());
        }

        [HttpGet("{id}")]
        public ActionResult<DownloadClient> GetById(int id)
        {
            var client = _clients.FirstOrDefault(c => c.Id == id);
            if (client == null)
            {
                return NotFound();
            }
            return Ok(WithoutSecrets(client));
        }

        [HttpPost]
        public async Task<ActionResult<DownloadClient>> Create([FromBody] DownloadClient client)
        {
            // History and tracking keep a deleted client's downloads under its id. NZBGet job numbers only
            // count per client, so a new client taking over the id would find its jobs already imported.
            client.Id = _clients.Select(c => c.Id)
                .Concat(_trackedDownloadService.GetTrackedDownloads().Select(t => t.DownloadClientId))
                .Append(await _historyRepo.MaxClientIdAsync())
                .Max() + 1;
            client.Password = KeepSecret(client.Password, null);
            client.ApiKey = KeepSecret(client.ApiKey, null);
            _clients.Add(client);
            _configService.SaveDownloadClients(_clients);
            return CreatedAtAction(nameof(GetById), new { id = client.Id }, WithoutSecrets(client));
        }

        [HttpPut("{id}")]
        public ActionResult<DownloadClient> Update(int id, [FromBody] DownloadClient client)
        {
            var existingClient = _clients.FirstOrDefault(c => c.Id == id);
            if (existingClient == null)
            {
                return NotFound();
            }
            if (SendsStoredSecretElsewhere(existingClient, client.Password, client.ApiKey, client.Host, client.Port, client.UrlBase, client.UseSsl))
            {
                return BadRequest(new { message = AddressChangedMessage });
            }

            existingClient.Name = client.Name;
            existingClient.Implementation = client.Implementation;
            existingClient.Host = client.Host;
            existingClient.Port = client.Port;
            existingClient.UseSsl = client.UseSsl;
            existingClient.Username = client.Username;
            existingClient.Password = KeepSecret(client.Password, existingClient.Password);
            existingClient.Category = client.Category;
            existingClient.UrlBase = client.UrlBase;
            existingClient.ApiKey = KeepSecret(client.ApiKey, existingClient.ApiKey);
            existingClient.Enable = client.Enable;
            existingClient.Priority = client.Priority;
            existingClient.RemotePathMapping = client.RemotePathMapping;
            existingClient.LocalPathMapping = client.LocalPathMapping;

            _configService.SaveDownloadClients(_clients);

            return Ok(WithoutSecrets(existingClient));
        }

        // The stored password and API key never go back to the browser. The form gets a
        // placeholder and sends it back unchanged when the secret wasn't edited.
        public const string SecretPlaceholder = "\u2022\u2022\u2022\u2022\u2022\u2022\u2022\u2022";

        public static DownloadClient WithoutSecrets(DownloadClient client)
        {
            var copy = client.Clone();
            if (!string.IsNullOrEmpty(copy.Password)) copy.Password = SecretPlaceholder;
            if (!string.IsNullOrEmpty(copy.ApiKey)) copy.ApiKey = SecretPlaceholder;
            return copy;
        }

        public static string? KeepSecret(string? sent, string? stored) => sent == SecretPlaceholder ? stored : sent;

        private const string AddressChangedMessage = "The address changed, re-enter the password or API key.";

        // The placeholders only stand for the stored secrets while they still go to the stored
        // address, or any host could collect them
        private static bool SendsStoredSecretElsewhere(DownloadClient stored, string? password, string? apiKey, string host, int port, string? urlBase, bool useSsl) =>
            (password == SecretPlaceholder || apiKey == SecretPlaceholder)
            && !(string.Equals(stored.Host, host, StringComparison.OrdinalIgnoreCase) && stored.Port == port
                && (stored.UrlBase ?? "") == (urlBase ?? "") && stored.UseSsl == useSsl);

        [HttpDelete("{id}")]
        public ActionResult Delete(int id)
        {
            var client = _clients.FirstOrDefault(c => c.Id == id);
            if (client == null)
            {
                return NotFound();
            }

            _clients.Remove(client);
            _configService.SaveDownloadClients(_clients);
            return NoContent();
        }

        private static readonly TimeSpan QueueClientTimeout = TimeSpan.FromSeconds(30);

        [HttpGet("queue")]
        public async Task<ActionResult<List<DownloadStatus>>> GetQueue()
        {
            // The clients are asked side by side, one that does not answer must not hold up the queue
            async Task<List<DownloadStatus>> FetchAsync(DownloadClient config)
            {
                try
                {
                    IDownloadClient? client = null;
                    if (config.Implementation.Equals("qBittorrent", StringComparison.OrdinalIgnoreCase))
                    {
                        client = new QBittorrentClient(config.Host, config.Port, config.Username ?? "", config.Password ?? "", config.UrlBase, config.Category);
                    }
                    else if (config.Implementation.Equals("Transmission", StringComparison.OrdinalIgnoreCase))
                    {
                        client = new TransmissionClient(config.Host, config.Port, config.Username ?? "", config.Password ?? "", config.Category);
                    }
                    else if (config.Implementation.Equals("SABnzbd", StringComparison.OrdinalIgnoreCase))
                    {
                        client = new SabnzbdClient(config.Host, config.Port, config.ApiKey ?? "", config.UrlBase, config.Category);
                    }
                    else if (config.Implementation.Equals("NZBGet", StringComparison.OrdinalIgnoreCase))
                    {
                        client = new NzbgetClient(config.Host, config.Port, config.Username ?? "", config.Password ?? "", config.UrlBase);
                    }
                    else if (config.Implementation.Equals("Deluge", StringComparison.OrdinalIgnoreCase))
                    {
                        client = new DelugeClient(config.Host, config.Port, config.Password ?? "", config.UseSsl, config.Category, config.AllowSelfSignedCert);
                    }

                    if (client != null)
                    {
                        var downloads = await client.GetDownloadsAsync().WaitAsync(QueueClientTimeout);
                        foreach (var d in downloads) 
                        {
                            d.ClientId = config.Id;
                            d.ClientName = config.Name;
                            d.PlatformFolder = _platformTracker.LookupByName(d.Name);
                            d.GameId = _platformTracker.LookupGameId(d.Name);
                            if (_importStatus.IsImporting(config.Id, d.Id))
                            {
                                d.State = DownloadState.Importing;
                            }

                            // Enrich with tracked download state
                            var tracked = _trackedDownloadService.Find(config.Id, d.Id);
                            if (tracked != null)
                            {
                                // a mapping made for this download wins over the name lookup
                                if (!string.IsNullOrEmpty(tracked.PlatformFolder))
                                    d.PlatformFolder = tracked.PlatformFolder;
                                d.TrackedState = tracked.State.ToString();
                                d.StatusMessages = tracked.StatusMessages;
                                if (tracked.GameId.HasValue && !d.GameId.HasValue)
                                    d.GameId = tracked.GameId;
                            }
                        }

                        // Filter by configured category so only RetroArr-managed downloads are shown
                        if (!string.IsNullOrEmpty(config.Category))
                        {
                            downloads = downloads.Where(d =>
                                !string.IsNullOrEmpty(d.Category) &&
                                d.Category.Equals(config.Category, StringComparison.OrdinalIgnoreCase)
                            ).ToList();
                        }

                        return downloads;
                    }
                }
                catch (TimeoutException)
                {
                    _logger.Error($"Download client {config.Name} did not answer within {QueueClientTimeout.TotalSeconds:0} seconds, its downloads are left out of the queue");
                }
                catch (Exception ex)
                {
                    _logger.Error($"Error fetching downloads for client {config.Name}: {ex.Message}");
                }
                return new List<DownloadStatus>();
            }

            var allDownloads = (await Task.WhenAll(_clients.Where(c => c.Enable).Select(FetchAsync))).SelectMany(d => d).ToList();

            // Resolve game titles from DB, in one query: a client lists every seeding torrent, NZBGet its whole history
            var games = (await _gameRepository.GetListItemsAsync(allDownloads.Where(d => d.GameId.HasValue).Select(d => d.GameId!.Value).ToHashSet()))
                .ToDictionary(g => g.Id);
            foreach (var d in allDownloads)
            {
                if (!d.GameId.HasValue || !games.TryGetValue(d.GameId.Value, out var game)) continue;
                d.GameTitle = game.Title;
                // Also set platform from game if not already detected
                if (string.IsNullOrEmpty(d.PlatformFolder) && game.PlatformId > 0)
                {
                    var platform = RetroArr.Core.Games.PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.Id == game.PlatformId);
                    if (platform != null) d.PlatformFolder = platform.FolderName;
                }
            }

            return Ok(allDownloads);
        }

        [HttpDelete("queue/{clientId}/{downloadId}")]
        public async Task<ActionResult> DeleteDownload(int clientId, string downloadId, [FromQuery] bool deleteFiles = false)
        {
            var config = _clients.FirstOrDefault(c => c.Id == clientId);
            if (config == null) return NotFound("Client not found");

            var client = CreateClient(config, config.Category);
            if (client == null) return BadRequest("Unsupported client implementation");

            try 
            {
                // Decode URL encoded ID (especially for SABnzbd/Transmission which might have funky chars, although unlikely for IDs)
                var decodedId = Uri.UnescapeDataString(downloadId);
                var managed = await FindManagedAsync(config, client, decodedId);
                if (managed == null)
                    return NotFound($"Download '{decodedId}' is not in the queue of this client");
                var managedId = managed.Id;
                var result = await client.RemoveDownloadAsync(managedId, deleteFiles);
                if (!result) return BadRequest("Failed to delete download from client.");
                // A removed download is no pending grab for the monitor anymore
                _platformTracker.MarkProcessed(managed.Name);
                return Ok();
            }
            catch (Exception ex)
            {
                return StatusCode(500, $"Error deleting download: {ex.Message}");
            }
        }

        [HttpPost("queue/{clientId}/{downloadId}/pause")]
        public async Task<ActionResult> PauseDownload(int clientId, string downloadId)
        {
            var result = await HandleDownloadAction(clientId, downloadId, (client, id) => client.PauseDownloadAsync(id));
            if (result) return Ok();
            return BadRequest("Failed to pause download.");
        }

        [HttpPost("queue/{clientId}/{downloadId}/resume")]
        public async Task<ActionResult> ResumeDownload(int clientId, string downloadId)
        {
            var result = await HandleDownloadAction(clientId, downloadId, (client, id) => client.ResumeDownloadAsync(id));
            if (result) return Ok();
            return BadRequest("Failed to resume download.");
        }

        [HttpPost("queue/map-platform")]
        public ActionResult MapPlatform([FromBody] MapPlatformRequest request)
        {
            if (string.IsNullOrEmpty(request.DownloadName) || string.IsNullOrEmpty(request.PlatformFolder))
                return BadRequest("DownloadName and PlatformFolder are required.");
            if (!string.IsNullOrEmpty(request.ImportSubfolder) && PostDownloadProcessor.ImportSubfolderName(request.ImportSubfolder) == null)
                return BadRequest("ImportSubfolder must be Main, Patches or DLC.");

            // With its ids the mapping goes onto that download. A mapping by name reaches every download of that
            // name (older builds named every NZBGet job 'RetroArr_download'), so with ids it's only stored when no
            // other tracked download has the name.
            var byId = request.ClientId.HasValue && !string.IsNullOrEmpty(request.DownloadId);
            var tracked = byId ? _trackedDownloadService.Find(request.ClientId!.Value, request.DownloadId!) : null;
            // The games it was linked to before: its own, and the one its grab or a mapping gives the name
            var linked = new[] { tracked?.GameId, _platformTracker.LookupGameId(request.DownloadName) };
            if (tracked != null)
            {
                tracked.PlatformFolder = request.PlatformFolder;
                // 0 is "no game": the download is no grab of the game it was linked to. Nothing sent keeps the game.
                if (request.GameId.HasValue)
                {
                    tracked.GameId = request.GameId > 0 ? request.GameId : null;
                    tracked.GameSetByHand = true;
                }
                // "Main" takes back a subfolder set before, nothing sent keeps it
                if (!string.IsNullOrEmpty(request.ImportSubfolder)) tracked.ImportSubfolder = request.ImportSubfolder;
                _trackedDownloadService.Save();
            }

            var nameShared = byId && _trackedDownloadService.GetTrackedDownloads()
                .Any(t => t != tracked && string.Equals(t.Title, request.DownloadName, StringComparison.OrdinalIgnoreCase));
            if (!nameShared)
                _platformTracker.SetPlatformForDownload(request.DownloadName, request.PlatformFolder, request.GameId, request.ImportSubfolder);
            else if (tracked == null)
                return NotFound($"Download '{request.DownloadId}' is not tracked");
            // Mapped to another game or to none, it is no grab of the one it was linked to: that one is searched for again.
            // Not while another download has the name, the grab may be that one's.
            if (!nameShared && request.GameId.HasValue)
            {
                foreach (var old in linked.Where(g => g > 0 && g != request.GameId).Distinct())
                    _platformTracker.Unlink(request.DownloadName, old!.Value);
            }

            _logger.Info($"[DownloadClient] Manual platform mapping: '{request.DownloadName}' ({request.ClientId}/{request.DownloadId}) -> '{request.PlatformFolder}' (gameId={request.GameId}, subfolder={request.ImportSubfolder})");
            return Ok(new { message = $"Platform mapped to {request.PlatformFolder}" });
        }

        // Where the import would put a download with the game and platform picked for it, by the import's own rules
        [HttpGet("queue/import-subfolder")]
        public async Task<ActionResult> SuggestImportSubfolder([FromQuery] string title, [FromQuery] int? gameId = null, [FromQuery] string? platform = null)
        {
            var game = gameId.HasValue ? await _gameRepository.GetByIdAsync(gameId.Value) : null;
            var platforms = RetroArr.Core.Games.PlatformDefinitions.AllPlatforms;
            var picked = platforms.FirstOrDefault(p => p.MatchesFolderName(platform ?? "")) ?? platforms.FirstOrDefault(p => p.Id == game?.PlatformId);
            return Ok(new { importSubfolder = PostDownloadProcessor.ImportSubfolderFor(title, game?.Title, picked) ?? "Main" });
        }

        [HttpPost("queue/{clientId}/{downloadId}/import")]
        public async Task<ActionResult> ManualImport(int clientId, string downloadId)
        {
            var config = _clients.FirstOrDefault(c => c.Id == clientId);
            if (config == null) return NotFound("Client not found");

            IDownloadClient? client = CreateClient(config);
            if (client == null) return BadRequest("Unsupported client implementation");

            try
            {
                var downloads = await client.GetDownloadsAsync();
                var decodedId = Uri.UnescapeDataString(downloadId);
                var download = downloads.FirstOrDefault(d => d.Id == decodedId);
                // The queue lists the category-scoped view, which can hold items the plain list doesn't
                // (SABnzbd's history window counts only that category there)
                if (download == null && !string.IsNullOrEmpty(config.Category) && CreateClient(config, config.Category) is { } scoped)
                {
                    download = (await scoped.GetDownloadsAsync()).FirstOrDefault(d => d.Id == decodedId);
                }
                if (download == null || !InCategory(config, download)) return NotFound($"Download '{decodedId}' not found in client");

                // Track it (creates or updates) with the platform, game and subfolder its grab was sent with, but keep a
                // mapping made for this download
                var tracked = _trackedDownloadService.TrackDownload(download, clientId, config.Name ?? config.Implementation, _platformTracker);

                // Claimed before the state changes, so the monitor doesn't import it at the same time
                if (!_importStatus.MarkImporting(tracked.DownloadClientId, tracked.DownloadId))
                    return Conflict(new { error = "Import already running." });
                try
                {
                    var wasFailed = tracked.State == TrackedDownloadState.DownloadFailed;
                    // Force state to ImportPending for manual import
                    tracked.ClearWarnings();
                    tracked.State = TrackedDownloadState.ImportPending;

                    // Phase 1: Check (validates path, applies remote mapping, blacklist, unmapped)
                    await _completedDownloadService.CheckAsync(tracked, config);

                    // If Check blocked import, return the reason
                    if (tracked.State == TrackedDownloadState.ImportBlocked)
                    {
                        var reason = tracked.StatusMessages.Count > 0 ? string.Join("; ", tracked.StatusMessages) : "Import blocked (unknown reason)";
                        return BadRequest(new { message = reason });
                    }

                    // A failed job imported by hand must not leave its grab marked failed
                    if (wasFailed) _platformTracker.ClearFailed(download.Name, tracked.GameId);

                    // Phase 2: Import
                    await _completedDownloadService.ImportAsync(tracked);

                    if (tracked.State == TrackedDownloadState.Imported)
                    {
                        return Ok(new { message = $"Imported: {tracked.Title}" });
                    }
                    else
                    {
                        var reason = tracked.StatusMessages.Count > 0 ? string.Join("; ", tracked.StatusMessages) : "Import did not finish";
                        return BadRequest(new { message = reason });
                    }
                }
                finally
                {
                    _importStatus.MarkFinished(tracked.DownloadClientId, tracked.DownloadId);
                }
            }
            catch (Exception ex)
            {
                _logger.Error($"[DownloadClient] Manual import error: {ex.Message}");
                return StatusCode(500, new { message = $"Import failed: {ex.Message}" });
            }
        }

        private IDownloadClient? CreateClient(DownloadClient config, string? category = null)
        {
            if (config.Implementation.Equals("qBittorrent", StringComparison.OrdinalIgnoreCase))
                return new QBittorrentClient(config.Host, config.Port, config.Username ?? "", config.Password ?? "", config.UrlBase, category);
            if (config.Implementation.Equals("Transmission", StringComparison.OrdinalIgnoreCase))
                return new TransmissionClient(config.Host, config.Port, config.Username ?? "", config.Password ?? "", category);
            if (config.Implementation.Equals("SABnzbd", StringComparison.OrdinalIgnoreCase))
                return new SabnzbdClient(config.Host, config.Port, config.ApiKey ?? "", config.UrlBase, category);
            if (config.Implementation.Equals("NZBGet", StringComparison.OrdinalIgnoreCase))
                return new NzbgetClient(config.Host, config.Port, config.Username ?? "", config.Password ?? "", config.UrlBase);
            if (config.Implementation.Equals("Deluge", StringComparison.OrdinalIgnoreCase))
                return new DelugeClient(config.Host, config.Port, config.Password ?? "", config.UseSsl, category, config.AllowSelfSignedCert);
            return null;
        }

        private async Task<bool> HandleDownloadAction(int clientId, string downloadId, Func<IDownloadClient, string, Task<bool>> action)
        {
            var config = _clients.FirstOrDefault(c => c.Id == clientId);
            if (config == null) return false;

            var client = CreateClient(config, config.Category);
            if (client == null) return false;

            try 
            {
                var managedId = await FindManagedIdAsync(config, client, Uri.UnescapeDataString(downloadId));
                if (managedId == null) return false;
                return await action(client, managedId);
            }
            catch { return false; }
        }

        // The queue only lists the configured category, and only those downloads can be paused,
        // resumed or removed through it; the rest of a shared client belongs to other apps.
        // Returns the client's own id for it, so values like qBittorrent's "all" or "a|b" never
        // reach the client.
        public static async Task<string?> FindManagedIdAsync(DownloadClient config, IDownloadClient client, string downloadId) =>
            (await FindManagedAsync(config, client, downloadId))?.Id;

        private static async Task<DownloadStatus?> FindManagedAsync(DownloadClient config, IDownloadClient client, string downloadId)
        {
            var downloads = await client.GetDownloadsAsync();
            return downloads.FirstOrDefault(d => d.Id.Equals(downloadId, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrEmpty(config.Category)
                    || (!string.IsNullOrEmpty(d.Category) && d.Category.Equals(config.Category, StringComparison.OrdinalIgnoreCase))));
        }

        private static bool InCategory(DownloadClient config, DownloadStatus download) =>
            string.IsNullOrEmpty(config.Category)
            || (!string.IsNullOrEmpty(download.Category) && download.Category.Equals(config.Category, StringComparison.OrdinalIgnoreCase));

        [HttpPost("test")]
        public async Task<ActionResult> TestConnection([FromBody] TestDownloadClientRequest request)
        {
            try
            {
                bool isConnected = false;
                string version = string.Empty;

                _logger.Info($"[DownloadClient] Testing {request.Implementation} at {request.Host}:{request.Port}");

                // Testing a saved client from its edit form sends the placeholders back
                var stored = request.Id.HasValue ? _clients.FirstOrDefault(c => c.Id == request.Id.Value) : null;
                if (stored != null && SendsStoredSecretElsewhere(stored, request.Password, request.ApiKey, request.Host, request.Port, request.UrlBase, request.UseSsl))
                {
                    return BadRequest(new { message = AddressChangedMessage });
                }
                request.Password = KeepSecret(request.Password, stored?.Password);
                request.ApiKey = KeepSecret(request.ApiKey, stored?.ApiKey);

                if (request.Implementation.Equals("qBittorrent", StringComparison.OrdinalIgnoreCase))
                {
                    var qbClient = new QBittorrentClient(
                        request.Host,
                        request.Port,
                        request.Username ?? string.Empty,
                        request.Password ?? string.Empty,
                        request.UrlBase
                    );

                    isConnected = await qbClient.TestConnectionAsync();
                    if (isConnected)
                    {
                        version = await qbClient.GetVersionAsync();
                    }
                }
                else if (request.Implementation.Equals("Transmission", StringComparison.OrdinalIgnoreCase))
                {
                    var transmissionClient = new TransmissionClient(
                        request.Host,
                        request.Port,
                        request.Username ?? string.Empty,
                        request.Password ?? string.Empty
                    );

                    isConnected = await transmissionClient.TestConnectionAsync();
                    if (isConnected)
                    {
                        version = await transmissionClient.GetVersionAsync();
                    }
                }
                else if (request.Implementation.Equals("SABnzbd", StringComparison.OrdinalIgnoreCase))
                {
                    var sabClient = new SabnzbdClient(
                        request.Host,
                        request.Port,
                        request.ApiKey ?? string.Empty,
                        request.UrlBase
                    );

                    isConnected = await sabClient.TestConnectionAsync();
                    if (isConnected)
                    {
                        version = await sabClient.GetVersionAsync();
                    }
                }
                else if (request.Implementation.Equals("NZBGet", StringComparison.OrdinalIgnoreCase))
                {
                    var nzbClient = new NzbgetClient(
                        request.Host,
                        request.Port,
                        request.Username ?? string.Empty,
                        request.Password ?? string.Empty,
                        request.UrlBase
                    );

                    isConnected = await nzbClient.TestConnectionAsync();
                    if (isConnected)
                    {
                        version = await nzbClient.GetVersionAsync();
                    }
                }
                else if (request.Implementation.Equals("Deluge", StringComparison.OrdinalIgnoreCase))
                {
                    var delugeClient = new DelugeClient(
                        request.Host,
                        request.Port,
                        request.Password ?? string.Empty,
                        request.UseSsl,
                        allowSelfSignedCert: stored?.AllowSelfSignedCert == true
                    );

                    isConnected = await delugeClient.TestConnectionAsync();
                    if (isConnected)
                    {
                        version = await delugeClient.GetVersionAsync();
                    }
                }
                else
                {
                    return BadRequest(new { message = $"Unsupported download client: {request.Implementation}" });
                }

                return Ok(new
                {
                    connected = isConnected,
                    version = version,
                    message = isConnected ? "Connection successful" : "Connection failed"
                });
            }
            catch (Exception ex)
            {
                return Ok(new
                {
                    connected = false,
                    message = $"Connection failed: {ex.Message}"
                });
            }
        }

        [HttpPost("add")]
        public async Task<ActionResult> AddTorrent([FromBody] AddTorrentRequest request)
        {
            if (!string.IsNullOrEmpty(request.ImportSubfolder) && PostDownloadProcessor.ImportSubfolderName(request.ImportSubfolder) == null)
                return BadRequest(new { message = "ImportSubfolder must be Main, Patches or DLC." });
            // A GOG installer link is no torrent or NZB, no download client can fetch it
            if (string.Equals(request.Protocol, "gog", StringComparison.OrdinalIgnoreCase))
                return BadRequest(new { message = "Owned GOG files are not sent to a download client. Download them with the game's GOG download." });
            try
            {
                // The URL carries the indexer's API key (Prowlarr/Jackett apikey=, tracker passkeys)
                _logger.Info($"[DownloadClient] Attempting to add torrent: {LogRedactor.DescribeDownloadUrl(request.Url)} (Platform: {request.PlatformFolder ?? "unset"}, GameId: {request.GameId?.ToString() ?? "none"})");
                
                // Track platform folder, game ID and patch flag for post-download processing.
                // Without a folder, take the game's own platform so the import never depends on a later lookup.
                // Without a subfolder, the release title decides with the import's own rules.
                var platformFolder = request.PlatformFolder;
                var importSubfolder = request.ImportSubfolder;
                var deriveSubfolder = string.IsNullOrEmpty(importSubfolder) && !string.IsNullOrEmpty(request.ReleaseTitle);
                if (request.GameId.HasValue && (string.IsNullOrEmpty(platformFolder) || deriveSubfolder))
                {
                    var game = await _gameRepository.GetByIdAsync(request.GameId.Value);
                    var gamePlatform = game == null ? null : RetroArr.Core.Games.PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.Id == game.PlatformId);
                    if (game != null && string.IsNullOrEmpty(platformFolder))
                        platformFolder = gamePlatform?.FolderName;
                    if (game != null && deriveSubfolder)
                        importSubfolder = PostDownloadProcessor.ImportSubfolderFor(request.ReleaseTitle!, game.Title, gamePlatform);
                }
                
                DownloadClient? client = null;
                
                // Smart Selection based on Protocol (Passed from Frontend) or URL extension
                bool isNzb = false;
                
                if (!string.IsNullOrEmpty(request.Protocol))
                {
                    isNzb = request.Protocol.Equals("nzb", StringComparison.OrdinalIgnoreCase)
                         || request.Protocol.Equals("usenet", StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    // Fallback to URL check
                    isNzb = request.Url.EndsWith(".nzb", StringComparison.OrdinalIgnoreCase);
                }
                
                _logger.Info($"[DownloadClient] Request Protocol: '{request.Protocol}', IsNZB: {isNzb}");
                
                if (isNzb)
                {
                    // Prioritize Usenet clients
                     client = _clients
                        .Where(c => c.Enable && (c.Implementation.Equals("SABnzbd", StringComparison.OrdinalIgnoreCase) || c.Implementation.Equals("NZBGet", StringComparison.OrdinalIgnoreCase)))
                        .OrderBy(c => c.Priority).ThenBy(c => c.Id)
                        .FirstOrDefault();
                }
                else
                {
                    // Prioritize Torrent clients (default)
                     client = _clients
                        .Where(c => c.Enable && !c.Implementation.Equals("SABnzbd", StringComparison.OrdinalIgnoreCase) && !c.Implementation.Equals("NZBGet", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(c => c.Priority).ThenBy(c => c.Id)
                        .FirstOrDefault();
                }

                if (client == null)
                {
                    _logger.Info($"[DownloadClient] No enabled download client found for {(isNzb ? "NZB" : "Torrent")}");
                    return BadRequest(new { message = $"No enabled {(isNzb ? "Usenet" : "Torrent")} download client found." });
                }
                
                // Tracked once a client exists for it; an add that client then refuses still leaves the entry
                if (!string.IsNullOrEmpty(platformFolder) || request.GameId.HasValue)
                {
                    _platformTracker.Track(request.Url, platformFolder, request.GameId, importSubfolder, request.ReleaseTitle);
                }

                if (client.Implementation.Equals("qBittorrent", StringComparison.OrdinalIgnoreCase))
                {
                    var qbClient = new QBittorrentClient(
                        client.Host,
                        client.Port,
                        client.Username ?? string.Empty,
                        client.Password ?? string.Empty,
                        client.UrlBase
                    );

                    bool success = await qbClient.AddTorrentAsync(request.Url, client.Category ?? string.Empty);
                    if (success)
                    {
                        _logger.Info("[DownloadClient] torrent added to qBittorrent");
                        return Ok(new { message = "Torrent added to qBittorrent" });
                    }
                    else
                    {
                        _logger.Error("[DownloadClient] Failed to add torrent to qBittorrent. It might be an NZB. Attempting failover...");
                        
                        // Failover: Try adding to Usenet client
                        var usenetClient = _clients
                            .Where(c => c.Enable && (c.Implementation.Equals("SABnzbd", StringComparison.OrdinalIgnoreCase) || c.Implementation.Equals("NZBGet", StringComparison.OrdinalIgnoreCase)))
                            .OrderBy(c => c.Priority).ThenBy(c => c.Id)
                            .FirstOrDefault();
                            
                        if (usenetClient != null)
                        {
                            _logger.Error($"[DownloadClient] Failover: Found Usenet client {usenetClient.Implementation}. Trying...");
                            if (usenetClient.Implementation.Equals("SABnzbd", StringComparison.OrdinalIgnoreCase))
                            {
                                var sabClient = new SabnzbdClient(usenetClient.Host, usenetClient.Port, usenetClient.ApiKey ?? string.Empty, usenetClient.UrlBase);
                                if (await sabClient.AddNzbAsync(request.Url, usenetClient.Category ?? string.Empty))
                                    return Ok(new { message = "Added to SABnzbd (Failover from Torrent)" });
                            }
                            else if (usenetClient.Implementation.Equals("NZBGet", StringComparison.OrdinalIgnoreCase))
                            {
                                var nzbClient = new NzbgetClient(usenetClient.Host, usenetClient.Port, usenetClient.Username ?? string.Empty, usenetClient.Password ?? string.Empty, usenetClient.UrlBase);
                                if (await nzbClient.AddNzbAsync(request.Url, usenetClient.Category ?? string.Empty))
                                    return Ok(new { message = "Added to NZBGet (Failover from Torrent)" });
                            }
                        }
                        
                        return StatusCode(500, new { message = "Failed to add torrent to qBittorrent and Failover failed." });
                    }
                }
                else if (client.Implementation.Equals("Transmission", StringComparison.OrdinalIgnoreCase))
                {
                    var transmissionClient = new TransmissionClient(
                        client.Host,
                        client.Port,
                        client.Username ?? string.Empty,
                        client.Password ?? string.Empty
                    );

                    bool success = await transmissionClient.AddTorrentAsync(request.Url, client.Category ?? string.Empty);
                    if (success)
                    {
                        _logger.Info("[DownloadClient] torrent added to Transmission");
                        return Ok(new { message = "Torrent added to Transmission" });
                    }
                    else
                    {
                        _logger.Error("[DownloadClient] Failed to add torrent to Transmission");
                        return StatusCode(500, new { message = "Failed to add torrent to Transmission" });
                    }
                }
                else if (client.Implementation.Equals("SABnzbd", StringComparison.OrdinalIgnoreCase))
                {
                    var sabClient = new SabnzbdClient(
                        client.Host,
                        client.Port,
                        client.ApiKey ?? string.Empty,
                        client.UrlBase
                    );
                    
                    bool success = await sabClient.AddNzbAsync(request.Url, client.Category ?? string.Empty);
                    if (success)
                    {
                        _logger.Info("[DownloadClient] NZB added to SABnzbd");
                        return Ok(new { message = "NZB added to SABnzbd" });
                    }
                    else
                    {
                         return StatusCode(500, new { message = "Failed to add NZB to SABnzbd" });
                    }
                }
                else if (client.Implementation.Equals("NZBGet", StringComparison.OrdinalIgnoreCase))
                {
                    var nzbClient = new NzbgetClient(
                        client.Host,
                        client.Port,
                        client.Username ?? string.Empty,
                        client.Password ?? string.Empty,
                        client.UrlBase
                    );
                    
                    bool success = await nzbClient.AddNzbAsync(request.Url, client.Category ?? string.Empty);
                    if (success)
                    {
                        _logger.Info("[DownloadClient] NZB added to NZBGet");
                        return Ok(new { message = "NZB added to NZBGet" });
                    }
                    else
                    {
                         return StatusCode(500, new { message = "Failed to add NZB to NZBGet" });
                    }
                }
                else if (client.Implementation.Equals("Deluge", StringComparison.OrdinalIgnoreCase))
                {
                    var delugeClient = new DelugeClient(
                        client.Host,
                        client.Port,
                        client.Password ?? string.Empty,
                        client.UseSsl,
                        allowSelfSignedCert: client.AllowSelfSignedCert
                    );
                    
                    bool success = await delugeClient.AddTorrentAsync(request.Url, client.Category ?? string.Empty);
                    if (success)
                    {
                        _logger.Info("[DownloadClient] torrent added to Deluge");
                        return Ok(new { message = "Torrent added to Deluge" });
                    }
                    else
                    {
                        _logger.Error("[DownloadClient] Failed to add torrent to Deluge");
                        return StatusCode(500, new { message = "Failed to add torrent to Deluge" });
                    }
                }
                
                return BadRequest(new { message = $"Unsupported download client: {client.Implementation}" });
            }
            catch (Exception ex)
            {
                _logger.Error($"[DownloadClient] Error adding torrent: {ex.Message}");
                return StatusCode(500, new { message = $"Error adding torrent: {ex.Message}" });
            }
        }
    }

    #region History / Failed / Blacklist / Unmapped / Counts endpoints

    [ApiController]
    [Route("api/v3/downloadclient/history")]
    [SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes")]
    public class DownloadHistoryController : ControllerBase
    {
        private readonly DownloadHistoryRepository _historyRepo;
        private readonly DownloadBlacklistRepository _blacklistRepo;
        private readonly TrackedDownloadService _trackedDownloadService;
        private readonly DownloadPlatformTracker _platformTracker;

        public DownloadHistoryController(
            DownloadHistoryRepository historyRepo,
            DownloadBlacklistRepository blacklistRepo,
            TrackedDownloadService trackedDownloadService,
            DownloadPlatformTracker platformTracker)
        {
            _historyRepo = historyRepo;
            _blacklistRepo = blacklistRepo;
            _trackedDownloadService = trackedDownloadService;
            _platformTracker = platformTracker;
        }

        [HttpGet]
        public async Task<ActionResult> Search(
            [FromQuery] string? query = null,
            [FromQuery] string? platform = null,
            [FromQuery] string? state = null,
            [FromQuery] DateTime? fromDate = null,
            [FromQuery] DateTime? toDate = null,
            [FromQuery] string sortBy = "importedAt",
            [FromQuery] bool sortDescending = true,
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 25)
        {
            // as GameController.GetPaged; page 0 gave a negative OFFSET
            if (page < 1) page = 1;
            if (pageSize < 1) pageSize = 25;
            if (pageSize > 1000) pageSize = 1000;
            var (items, totalCount) = await _historyRepo.SearchAsync(
                query, platform, state, fromDate, toDate, sortBy, sortDescending, page, pageSize);

            return Ok(new
            {
                items,
                totalCount,
                page,
                pageSize,
                totalPages = (int)Math.Ceiling((double)totalCount / pageSize)
            });
        }

        [HttpGet("failed")]
        public async Task<ActionResult> GetFailed()
        {
            var failed = await _historyRepo.GetFailedAsync();
            return Ok(failed);
        }

        [HttpPost("{id}/dismiss")]
        public async Task<ActionResult> Dismiss(int id)
        {
            await _historyRepo.UpdateStateAsync(id, DownloadHistoryState.Ignored, "Dismissed by user");
            return Ok(new { message = "Dismissed" });
        }

        [HttpPost("{id}/blacklist")]
        public async Task<ActionResult> BlacklistFromHistory(int id, [FromBody] BlacklistReasonRequest? request = null)
        {
            var entry = await _historyRepo.GetByIdAsync(id);
            if (entry == null) return NotFound();

            await _blacklistRepo.AddAsync(new DownloadBlacklistEntry
            {
                DownloadId = entry.DownloadId,
                Title = entry.Title,
                Platform = entry.Platform,
                Reason = request?.Reason ?? "Blacklisted by user",
                BlacklistedAt = DateTime.UtcNow,
                ClientName = entry.ClientName
            });

            await _historyRepo.UpdateStateAsync(id, DownloadHistoryState.Ignored, "Moved to blacklist");
            // A blacklisted grab is dead, so it no longer holds back the monitor's next search for the game
            _platformTracker.MarkProcessed(entry.Title);
            return Ok(new { message = "Blacklisted" });
        }

        [HttpDelete("{id}")]
        public async Task<ActionResult> Delete(int id)
        {
            var deleted = await _historyRepo.DeleteAsync(id);
            if (!deleted) return NotFound();
            return Ok(new { message = "Deleted" });
        }
    }

    [ApiController]
    [Route("api/v3/downloadclient/blacklist")]
    [SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes")]
    public class DownloadBlacklistController : ControllerBase
    {
        private readonly DownloadBlacklistRepository _blacklistRepo;

        public DownloadBlacklistController(DownloadBlacklistRepository blacklistRepo)
        {
            _blacklistRepo = blacklistRepo;
        }

        [HttpGet]
        public async Task<ActionResult> GetAll([FromQuery] string? query = null)
        {
            var items = await _blacklistRepo.GetAllAsync(query);
            return Ok(items);
        }

        [HttpPost]
        public async Task<ActionResult> Add([FromBody] AddBlacklistRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.Title))
                return BadRequest("Title is required.");

            await _blacklistRepo.AddAsync(new DownloadBlacklistEntry
            {
                DownloadId = request.DownloadId,
                Title = request.Title,
                Platform = request.Platform,
                Reason = request.Reason ?? "Manually blacklisted",
                BlacklistedAt = DateTime.UtcNow,
                ClientName = request.ClientName
            });

            return Ok(new { message = "Added to blacklist" });
        }

        [HttpDelete("{id}")]
        public async Task<ActionResult> Delete(int id)
        {
            var deleted = await _blacklistRepo.DeleteAsync(id);
            if (!deleted) return NotFound();
            return Ok(new { message = "Removed from blacklist" });
        }
    }

    [ApiController]
    [Route("api/v3/downloadclient/unmapped")]
    public class DownloadUnmappedController : ControllerBase
    {
        private readonly TrackedDownloadService _trackedDownloadService;
        private readonly RetroArr.Core.Games.IGameRepository _gameRepository;

        public DownloadUnmappedController(TrackedDownloadService trackedDownloadService, RetroArr.Core.Games.IGameRepository gameRepository)
        {
            _trackedDownloadService = trackedDownloadService;
            _gameRepository = gameRepository;
        }

        [HttpGet]
        public async Task<ActionResult> GetUnmapped()
        {
            var tracked = _trackedDownloadService.GetTrackedDownloads()
                .Where(t => t.IsUnmapped ||
                    (string.IsNullOrEmpty(t.PlatformFolder) &&
                     (t.State == TrackedDownloadState.ImportPending || t.State == TrackedDownloadState.ImportBlocked)))
                .ToList();

            var games = (await _gameRepository.GetListItemsAsync(tracked.Where(t => t.GameId.HasValue).Select(t => t.GameId!.Value).ToHashSet()))
                .ToDictionary(g => g.Id);
            var unmapped = new List<object>();
            foreach (var t in tracked)
            {
                string? gameTitle = null;
                string? gamePlatform = null;
                if (t.GameId.HasValue)
                {
                    if (games.TryGetValue(t.GameId.Value, out var game))
                    {
                        gameTitle = game.Title;
                        var plat = RetroArr.Core.Games.PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.Id == game.PlatformId);
                        gamePlatform = plat?.FolderName;
                    }
                }
                unmapped.Add(new
                {
                    t.DownloadId,
                    t.DownloadClientId,
                    t.DownloadClientName,
                    t.Title,
                    t.Size,
                    t.OutputPath,
                    t.Added,
                    State = t.State.ToString(),
                    t.StatusMessages,
                    t.GameId,
                    GameTitle = gameTitle,
                    GamePlatform = gamePlatform
                });
            }

            return Ok(unmapped);
        }
    }

    [ApiController]
    [Route("api/v3/downloadclient/counts")]
    public class DownloadCountsController : ControllerBase
    {
        private readonly TrackedDownloadService _trackedDownloadService;
        private readonly DownloadHistoryRepository _historyRepo;
        private readonly DownloadBlacklistRepository _blacklistRepo;

        public DownloadCountsController(
            TrackedDownloadService trackedDownloadService,
            DownloadHistoryRepository historyRepo,
            DownloadBlacklistRepository blacklistRepo)
        {
            _trackedDownloadService = trackedDownloadService;
            _historyRepo = historyRepo;
            _blacklistRepo = blacklistRepo;
        }

        [HttpGet]
        public async Task<ActionResult> GetCounts()
        {
            var tracked = _trackedDownloadService.GetTrackedDownloads();

            var active = tracked.Count(t =>
                t.State == TrackedDownloadState.Downloading ||
                t.State == TrackedDownloadState.ImportPending ||
                t.State == TrackedDownloadState.ImportBlocked ||
                t.State == TrackedDownloadState.Importing ||
                t.State == TrackedDownloadState.DownloadFailed);

            var failed = tracked.Count(t => t.State == TrackedDownloadState.ImportFailed);

            var unmapped = tracked.Count(t => t.IsUnmapped ||
                (string.IsNullOrEmpty(t.PlatformFolder) &&
                 (t.State == TrackedDownloadState.ImportPending || t.State == TrackedDownloadState.ImportBlocked)));

            var blacklisted = await _blacklistRepo.GetCountAsync();

            return Ok(new { active, failed, unmapped, blacklisted });
        }
    }

    #endregion

    #region Request/Response Models

    public class BlacklistReasonRequest
    {
        public string? Reason { get; set; }
    }

    public class AddBlacklistRequest
    {
        public string? DownloadId { get; set; }
        public string Title { get; set; } = string.Empty;
        public string? Platform { get; set; }
        public string? Reason { get; set; }
        public string? ClientName { get; set; }
    }

    [SuppressMessage("Microsoft.Design", "CA1056:UriPropertiesShouldNotBeStrings")]
    public class AddTorrentRequest
    {
        public string Url { get; set; } = string.Empty;
        public string? Protocol { get; set; } // "torrent", "nzb"
        public string? PlatformFolder { get; set; } // e.g. "windows", "switch", "psx"
        public int? GameId { get; set; } // Link download to a specific game for targeted import
        public string? ImportSubfolder { get; set; } // "Patches", "DLC", or null (main game)
        public string? ReleaseTitle { get; set; } // The indexer's title, sets ImportSubfolder when none is sent
    }

    [SuppressMessage("Microsoft.Design", "CA1056:UriPropertiesShouldNotBeStrings")]
    public class TestDownloadClientRequest
    {
        public int? Id { get; set; }
        public string Implementation { get; set; } = string.Empty;
        public string Host { get; set; } = string.Empty;
        public int Port { get; set; }
        public string? Username { get; set; }
        public string? Password { get; set; }
        public string? UrlBase { get; set; }
        public string? ApiKey { get; set; }
        public bool UseSsl { get; set; }
    }

    public class MapPlatformRequest
    {
        public string DownloadName { get; set; } = string.Empty;
        public string PlatformFolder { get; set; } = string.Empty;
        public int? GameId { get; set; } // 0 for no game, null to keep the one it has
        public string? ImportSubfolder { get; set; } // "Main", "Patches", "DLC", or null to keep the one it has
        public int? ClientId { get; set; }
        public string? DownloadId { get; set; }
    }

    #endregion
}
