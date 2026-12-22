using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using RetroArr.Core.Download.History;
using RetroArr.Core.Games;
using RetroArr.Core.Notifications;

namespace RetroArr.Core.Download.TrackedDownloads
{
    /// <summary>
    /// Two-phase completed download handler.
    /// Phase 1 (Check): Validates path, category, platform - sets ImportPending, ImportBlocked, or Unmapped.
    /// Phase 2 (Import): Runs PostDownloadProcessor, flushes result to History DB, enforces Blacklist.
    /// </summary>
    [SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes")]
    public class CompletedDownloadService
    {
        private readonly PostDownloadProcessor _postDownloadProcessor;
        private readonly DownloadPlatformTracker _platformTracker;
        private readonly TrackedDownloadService _trackedDownloadService;
        private readonly DownloadHistoryRepository _historyRepo;
        private readonly DownloadBlacklistRepository _blacklistRepo;
        private readonly IGameRepository _gameRepository;
        private readonly ILogger<CompletedDownloadService> _logger;
        private readonly WebhookQueue? _webhooks;

        public CompletedDownloadService(
            PostDownloadProcessor postDownloadProcessor,
            DownloadPlatformTracker platformTracker,
            TrackedDownloadService trackedDownloadService,
            DownloadHistoryRepository historyRepo,
            DownloadBlacklistRepository blacklistRepo,
            IGameRepository gameRepository,
            ILogger<CompletedDownloadService> logger,
            WebhookQueue? webhooks = null)
        {
            _postDownloadProcessor = postDownloadProcessor;
            _platformTracker = platformTracker;
            _trackedDownloadService = trackedDownloadService;
            _historyRepo = historyRepo;
            _blacklistRepo = blacklistRepo;
            _gameRepository = gameRepository;
            _logger = logger;
            _webhooks = webhooks;
        }

        /// <summary>
        /// Phase 1: Validate the completed download and determine if it's ready for import.
        /// </summary>
        public async Task CheckAsync(TrackedDownload trackedDownload, DownloadClient clientConfig)
        {
            if (trackedDownload.State != TrackedDownloadState.ImportPending &&
                trackedDownload.State != TrackedDownloadState.ImportBlocked)
            {
                return;
            }

            // Blacklist enforcement
            if (await _blacklistRepo.IsBlacklistedAsync(trackedDownload.DownloadId, trackedDownload.Title))
            {
                trackedDownload.MarkIgnored();
                trackedDownload.Warn("This download is blacklisted and will not be processed.");
                _trackedDownloadService.Save();
                // Its grab is dead, so it no longer holds back the monitor's next search for the game
                _platformTracker.MarkProcessed(trackedDownload.Title);
                _logger.LogInformation("[CompletedDownload] '{Title}' is blacklisted - skipping.", trackedDownload.Title);
                return;
            }

            // A client can list a job again long after its import (an old SABnzbd history row, a pruned
            // tracker entry) when its files are already gone. ImportAsync would skip it anyway.
            if (await SkipIfImportedAsync(trackedDownload, LocalPath(trackedDownload.OutputPath, clientConfig)))
            {
                _trackedDownloadService.Save();
                return;
            }

            // Resolve platform folder from tracker if not already set
            if (string.IsNullOrEmpty(trackedDownload.PlatformFolder))
            {
                trackedDownload.PlatformFolder = _platformTracker.LookupByName(trackedDownload.Title);
            }

            // Validate output path
            if (!ValidatePath(trackedDownload, clientConfig))
            {
                return;
            }

            // Unmapped detection: path is valid but no platform assigned
            if (string.IsNullOrEmpty(trackedDownload.PlatformFolder))
            {
                // If GameId is set, resolve platform from the game entry
                if (trackedDownload.GameId.HasValue)
                {
                    var game = await _gameRepository.GetByIdAsync(trackedDownload.GameId.Value);
                    if (game != null && game.PlatformId > 0)
                    {
                        var platform = PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.Id == game.PlatformId);
                        if (platform != null)
                        {
                            trackedDownload.PlatformFolder = platform.FolderName;
                            _logger.LogInformation("[CompletedDownload] Resolved platform '{Platform}' from game '{Title}' (ID: {GameId})",
                                platform.FolderName, game.Title, game.Id);
                        }
                    }
                }

                // Still no platform after game lookup → mark as unmapped
                if (string.IsNullOrEmpty(trackedDownload.PlatformFolder))
                {
                    trackedDownload.Warn("Platform not detected. Assign a platform manually from the Unmapped tab.");
                    trackedDownload.State = TrackedDownloadState.ImportBlocked;
                    trackedDownload.IsUnmapped = true;
                    _logger.LogInformation("[CompletedDownload] '{Title}' has no platform - marked as unmapped.", trackedDownload.Title);
                    return;
                }
            }

            // Path is valid and platform assigned - ready for import
            trackedDownload.ClearWarnings();
            trackedDownload.IsUnmapped = false;
            trackedDownload.State = TrackedDownloadState.ImportPending;
            _logger.LogInformation("[CompletedDownload] '{Title}' is ready for import at '{Path}'",
                trackedDownload.Title, trackedDownload.OutputPath);
        }

        /// <summary>
        /// Phase 2: Actually import the completed download and flush result to History DB.
        /// </summary>
        public async Task ImportAsync(TrackedDownload trackedDownload)
        {
            if (trackedDownload.State != TrackedDownloadState.ImportPending)
            {
                return;
            }

            if (string.IsNullOrEmpty(trackedDownload.OutputPath))
            {
                trackedDownload.Warn(trackedDownload.ClientMessage ?? "Download path is empty, cannot import.");
                trackedDownload.State = TrackedDownloadState.ImportBlocked;
                return;
            }

            // Guard: skip if already successfully imported (prevents overwriting Imported→Failed on retry)
            if (await SkipIfImportedAsync(trackedDownload, trackedDownload.OutputPath))
            {
                return;
            }

            trackedDownload.MarkImporting();
            _logger.LogInformation("[CompletedDownload] Importing '{Title}' from '{Path}' (Platform: {Platform})",
                trackedDownload.Title, trackedDownload.OutputPath, trackedDownload.PlatformFolder ?? "unknown");

            try
            {
                var downloadStatus = new DownloadStatus
                {
                    Id = trackedDownload.DownloadId,
                    ClientId = trackedDownload.DownloadClientId,
                    Name = trackedDownload.Title,
                    DownloadPath = trackedDownload.OutputPath,
                    PlatformFolder = trackedDownload.PlatformFolder,
                    GameId = trackedDownload.GameId,
                    ImportSubfolder = trackedDownload.ImportSubfolder,
                    Size = trackedDownload.Size,
                    Progress = trackedDownload.Progress,
                    State = DownloadState.Completed,
                    ClientName = trackedDownload.DownloadClientName,
                    Category = trackedDownload.Category
                };

                var result = await _postDownloadProcessor.ProcessCompletedDownloadAsync(downloadStatus);

                if (result.Success)
                {
                    trackedDownload.MarkImported();
                    _platformTracker.MarkProcessed(trackedDownload.Title);
                    _logger.LogInformation("[CompletedDownload] imported '{Title}' -> '{Dest}'",
                        trackedDownload.Title, result.DestinationPath);
                    _webhooks?.Post(WebhookEvents.OnDownloadCompleted, new
                    {
                        title = trackedDownload.Title,
                        client = trackedDownload.DownloadClientName,
                        platform = trackedDownload.PlatformFolder,
                        gameId = trackedDownload.GameId,
                        size = trackedDownload.Size,
                        path = result.DestinationPath
                    });

                    await FlushToHistoryAsync(trackedDownload, DownloadHistoryState.Imported,
                        null, result.DestinationPath);
                }
                else
                {
                    trackedDownload.MarkFailed(result.Reason ?? "Import failed without specific reason.");
                    _logger.LogWarning("[CompletedDownload] Import of '{Title}' failed: {Reason}",
                        trackedDownload.Title, result.Reason);

                    await FlushToHistoryAsync(trackedDownload, DownloadHistoryState.ImportFailed,
                        result.Reason, null);
                }

                _trackedDownloadService.Save();
            }
            catch (Exception ex)
            {
                trackedDownload.MarkFailed($"Import error: {ex.Message}");
                _trackedDownloadService.Save();
                _logger.LogError(ex, "[CompletedDownload] Failed to import '{Title}': {Message}",
                    trackedDownload.Title, ex.Message);

                await FlushToHistoryAsync(trackedDownload, DownloadHistoryState.ImportFailed,
                    ex.Message, null);
            }
        }

        /// <summary>
        /// Files deleted from the library come back from a download that is still on disk, once per Missing flag.
        /// </summary>
        public async Task ReopenForMissingGamesAsync(IReadOnlyCollection<TrackedDownload> trackedDownloads, IReadOnlyCollection<DownloadClient> clients)
        {
            var candidates = trackedDownloads
                .Where(t => t.State == TrackedDownloadState.Imported && t.GameId.HasValue
                    && OnDisk(LocalPath(t.OutputPath, clients.FirstOrDefault(c => c.Id == t.DownloadClientId))))
                .ToList();
            if (candidates.Count == 0) return;

            var missing = (await _gameRepository.GetMissingAsync(candidates.Select(t => t.GameId!.Value).ToList()))
                .Where(IsWantedAgain).ToDictionary(g => g.Id, g => g.MissingSince);
            var reopened = 0;
            foreach (var trackedDownload in candidates)
            {
                if (!missing.TryGetValue(trackedDownload.GameId!.Value, out var since) || trackedDownload.ReimportedFor == since) continue;

                trackedDownload.ReimportedFor = since;
                trackedDownload.MarkImportPending();
                reopened++;
                _logger.LogInformation("[CompletedDownload] '{Title}' is imported again: its game's files were deleted from the library.", trackedDownload.Title);
            }
            if (reopened > 0) _trackedDownloadService.Save();
        }

        private async Task<bool> SkipIfImportedAsync(TrackedDownload trackedDownload, string? localPath)
        {
            var existingHistory = await _historyRepo.FindByDownloadIdAsync(trackedDownload.DownloadId,
                trackedDownload.DownloadClientId, trackedDownload.Title, trackedDownload.Size);
            if (existingHistory == null || existingHistory.State != DownloadHistoryState.Imported)
            {
                return false;
            }

            // The game's files were deleted from the library since, and this download still has them. A download mapped by
            // hand keeps its game, no game included, whatever an earlier import recorded.
            var gameId = trackedDownload.GameSetByHand ? trackedDownload.GameId : trackedDownload.GameId ?? existingHistory.GameId;
            if (gameId.HasValue && OnDisk(localPath))
            {
                var game = await _gameRepository.GetByIdAsync(gameId.Value);
                if (game != null && IsWantedAgain(game))
                {
                    trackedDownload.GameId = game.Id;
                    trackedDownload.ReimportedFor = game.MissingSince;
                    _logger.LogInformation("[CompletedDownload] '{Title}' was imported before, but '{Game}' is missing from the library - importing it again.",
                        trackedDownload.Title, game.Title);
                    return false;
                }
            }

            trackedDownload.ClearWarnings();
            trackedDownload.IsUnmapped = false;
            // Not imported again after all (a cached copy of the game may still say Downloaded), so the
            // next reopen for the game's flag is not skipped
            trackedDownload.ReimportedFor = null;
            trackedDownload.MarkImported();
            // Nothing new came of this grab, so it no longer holds back the monitor's next search for the game
            _platformTracker.MarkProcessed(trackedDownload.Title);
            _logger.LogInformation("[CompletedDownload] '{Title}' was already imported - skipping re-import.", trackedDownload.Title);
            return true;
        }

        private static bool IsWantedAgain(Game game) =>
            game.Monitored && game.MissingSince != null && game.Status == GameStatus.Missing;

        private static bool OnDisk(string? path) =>
            !string.IsNullOrEmpty(path) && (File.Exists(path) || Directory.Exists(path));

        // The client's path as seen here, or null when a remote path mapping is set and the path is outside it.
        // A tracked path can be mapped already: it stays as it is, unless the remote folder has one of that name too.
        private static string? LocalPath(string? outputPath, DownloadClient? clientConfig)
        {
            if (clientConfig == null) return null;
            if (string.IsNullOrEmpty(outputPath) || string.IsNullOrEmpty(clientConfig.RemotePathMapping) || string.IsNullOrEmpty(clientConfig.LocalPathMapping))
                return outputPath;
            string? mapped = null;
            if (outputPath.StartsWith(clientConfig.RemotePathMapping, StringComparison.OrdinalIgnoreCase))
            {
                var relative = outputPath.Substring(clientConfig.RemotePathMapping.Length).TrimStart('/', '\\');
                mapped = Path.Combine(clientConfig.LocalPathMapping, relative);
            }
            var local = clientConfig.LocalPathMapping.TrimEnd('/', '\\');
            var isLocal = outputPath.StartsWith(local, StringComparison.Ordinal) && (outputPath.Length == local.Length || outputPath[local.Length] is '/' or '\\');
            return isLocal && !OnDisk(mapped) ? outputPath : mapped;
        }

        // Sorting or a post-processing script can leave a Usenet job in a folder that holds others as well. The import
        // takes and deletes every file in it, so the folder must be the job's own. A torrent's files are never deleted.
        private bool IsSharedFolder(TrackedDownload trackedDownload, DownloadClient clientConfig)
        {
            if (PostDownloadProcessor.IsTorrentClient(clientConfig.Implementation) || !Directory.Exists(trackedDownload.OutputPath)) return false;

            var folder = PostDownloadProcessor.FullDir(trackedDownload.OutputPath);
            bool Holds(string? path) => !string.IsNullOrEmpty(path) && PostDownloadProcessor.IsUnder(PostDownloadProcessor.FullDir(path), folder);
            bool Is(string? path) => !string.IsNullOrEmpty(path) && PostDownloadProcessor.SamePath(path, folder);

            if (string.Equals(Path.GetFileName(folder), clientConfig.Category, StringComparison.OrdinalIgnoreCase)
                || Is(clientConfig.LocalPathMapping) || Holds(clientConfig.LocalPathMapping)) return true;
            return _trackedDownloadService.GetTrackedDownloads().Any(other =>
            {
                if (other.DownloadClientId == trackedDownload.DownloadClientId && other.DownloadId == trackedDownload.DownloadId) return false;
                var path = other.DownloadClientId == clientConfig.Id ? LocalPath(other.OutputPath, clientConfig) : other.OutputPath;
                // The same folder again is a retry or, once the other one is done with it, another release sorted under the same name
                return Holds(path) || (Is(path) && !string.Equals(other.Title, trackedDownload.Title, StringComparison.OrdinalIgnoreCase)
                    && other.State is not (TrackedDownloadState.Imported or TrackedDownloadState.Ignored or TrackedDownloadState.DownloadFailed));
            });
        }

        // Upsert on DownloadId so a retried terminal state doesn't double-row.
        private async Task FlushToHistoryAsync(TrackedDownload tracked, DownloadHistoryState state,
            string? reason, string? destinationPath)
        {
            try
            {
                var entry = new DownloadHistoryEntry
                {
                    DownloadId = tracked.DownloadId,
                    ClientId = tracked.DownloadClientId,
                    ClientName = tracked.DownloadClientName,
                    Title = tracked.Title,
                    Platform = tracked.PlatformFolder,
                    Size = tracked.Size,
                    State = state,
                    Reason = reason,
                    SourcePath = tracked.OutputPath,
                    DestinationPath = destinationPath,
                    ImportedAt = DateTime.UtcNow,
                    AddedAt = tracked.Added,
                    GameId = tracked.GameId
                };

                await _historyRepo.UpsertAsync(entry);
                _logger.LogDebug("[CompletedDownload] History flushed for '{Title}' as {State}", tracked.Title, state);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[CompletedDownload] Failed to flush history for '{Title}': {Message}",
                    tracked.Title, ex.Message);
            }
        }

        /// <summary>
        /// Validates the download path, applies remote path mapping, and checks accessibility.
        /// Returns true if path is valid and accessible.
        /// </summary>
        private bool ValidatePath(TrackedDownload trackedDownload, DownloadClient clientConfig)
        {
            // Check if path is empty - client may still be post-processing
            if (string.IsNullOrEmpty(trackedDownload.OutputPath))
            {
                trackedDownload.Warn(trackedDownload.ClientMessage ?? "Download path is empty. The download client may still be post-processing. Will retry.");
                trackedDownload.State = TrackedDownloadState.ImportBlocked;
                return false;
            }

            // Apply remote path mapping
            var mappedPath = LocalPath(trackedDownload.OutputPath, clientConfig);
            if (mappedPath == null)
            {
                trackedDownload.Warn($"Download path '{trackedDownload.OutputPath}' does not match remote mapping '{clientConfig.RemotePathMapping}'. Check Remote Path Mapping in download client settings.");
                trackedDownload.State = TrackedDownloadState.ImportBlocked;
                return false;
            }
            if (mappedPath != trackedDownload.OutputPath)
            {
                _logger.LogDebug("[CompletedDownload] Path mapping: '{Original}' -> '{Mapped}'",
                    trackedDownload.OutputPath, mappedPath);
                trackedDownload.OutputPath = mappedPath;
            }

            // Check path accessibility
            if (!Directory.Exists(trackedDownload.OutputPath) && !File.Exists(trackedDownload.OutputPath))
            {
                trackedDownload.Warn($"Path not accessible: '{trackedDownload.OutputPath}'. Ensure the path is mounted in the container or check Remote Path Mapping.");
                trackedDownload.State = TrackedDownloadState.ImportBlocked;
                return false;
            }

            if (IsSharedFolder(trackedDownload, clientConfig))
            {
                trackedDownload.Warn($"'{trackedDownload.OutputPath}' also holds other downloads, so RetroArr can't tell which files belong to this one and won't import it. Give each job a folder of its own in the download client's sorting or script.");
                trackedDownload.State = TrackedDownloadState.ImportBlocked;
                return false;
            }

            return true;
        }
    }
}
