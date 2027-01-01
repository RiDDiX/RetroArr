using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Collections.Generic;
using RetroArr.Core.Configuration;
using RetroArr.Core.IO;
using RetroArr.Core.Games;
using RetroArr.Core.Rename;
using System.Diagnostics.CodeAnalysis;
using SharpCompress.Archives;
using SharpCompress.Archives.Rar;
using SharpCompress.Common;
using System.Text.RegularExpressions;
using RetroArr.Core.MetadataSource;
using RetroArr.Core.Notifications;

namespace RetroArr.Core.Download
{
    [SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes")]
    [SuppressMessage("Microsoft.Performance", "CA1822:MarkMembersAsStatic")]
    public class PostDownloadProcessor
    {
        private static readonly NLog.Logger _logger = NLog.LogManager.GetLogger(Logging.AppLoggerService.DownloadsImport);
        private readonly ConfigurationService _configService;
        private readonly IFileMoverService _fileMover;
        private readonly IGameRepository _gameRepository;
        private readonly IGameMetadataServiceFactory _metadataFactory;
        private readonly IArchiveService _archiveService;
        private readonly TitleCleanerService _titleCleaner;
        private readonly FileRenamer? _fileRenamer;
        private readonly WebhookQueue? _webhooks;

        public PostDownloadProcessor(
            ConfigurationService configService,
            IFileMoverService fileMover,
            IGameRepository gameRepository,
            IGameMetadataServiceFactory metadataFactory,
            IArchiveService archiveService,
            TitleCleanerService titleCleaner,
            FileRenamer? fileRenamer = null,
            WebhookQueue? webhooks = null)
        {
            _configService = configService;
            _fileMover = fileMover;
            _gameRepository = gameRepository;
            _metadataFactory = metadataFactory;
            _archiveService = archiveService;
            _titleCleaner = titleCleaner;
            _fileRenamer = fileRenamer;
            _webhooks = webhooks;
        }

        public async System.Threading.Tasks.Task<PostDownloadResult> ProcessCompletedDownloadAsync(DownloadStatus download)
        {
            if (string.IsNullOrEmpty(download.DownloadPath) || !Directory.Exists(download.DownloadPath))
            {
                if (!File.Exists(download.DownloadPath))
                {
                    _logger.Info($"[PostDownload] Skip: Path not found or empty for {download.Name}");
                    return PostDownloadResult.Fail($"Path not found: '{download.DownloadPath}'");
                }
            }

            var settings = _configService.LoadPostDownloadSettings();
            _logger.Info($"[PostDownload] Processing completed download: {download.Name} at {download.DownloadPath}");

            // A torrent client keeps seeding from the download folder, so nothing in it
            // gets deleted. Files the cleanup would have removed are skipped on import instead.
            var keep = IsTorrentDownload(download) ? new HashSet<string>() : null;

            // 1. Auto-Extract
            List<string>? extractionFailures = null;
            HashSet<string>? extracted = null;
            if (settings.EnableAutoExtract && Directory.Exists(download.DownloadPath))
            {
                if (keep != null)
                {
                    extracted = new HashSet<string>(StringComparer.Ordinal);
                    RemoveStaleStaging(download.DownloadPath);
                }
                extractionFailures = ExtractArchives(download.DownloadPath, keep, extracted, FileRenamer.IsRomsetPlatform(await ImportPlatformAsync(download)));
                if (extractionFailures.Count > 0)
                {
                    // The retry extracts them again; it would take what stays for files the torrent ships
                    if (extracted != null) RemoveCreated(extracted);
                    var failedList = string.Join(", ", extractionFailures.Select(Path.GetFileName));
                    return PostDownloadResult.Fail($"Extraction failed after retries: {failedList}");
                }
            }

            // 2. Deep Clean
            if (settings.EnableDeepClean && Directory.Exists(download.DownloadPath))
            {
                DeepClean(download.DownloadPath, settings.UnwantedExtensions, keep);
            }

            // 3. Auto-Move / Import
            if (settings.EnableAutoMove)
            {
                var result = await AutoMoveToLibrary(download, keep, extracted);
                // Extracted files aren't part of the torrent and the library has its own copy by now
                if (extracted?.Count > 0)
                {
                    try { RemoveCreated(extracted); }
                    catch (Exception ex) { _logger.Warn($"[PostDownload] Could not clean up extracted files in {download.DownloadPath}: {ex.Message}"); }
                }
                return result;
            }

            return PostDownloadResult.Fail("Auto-move is disabled in post-download settings.");
        }

        // The platform the import goes to, as ImportToGameFolder picks it
        private async System.Threading.Tasks.Task<Platform?> ImportPlatformAsync(DownloadStatus download)
        {
            var game = download.GameId.HasValue ? await _gameRepository.GetByIdAsync(download.GameId.Value) : null;
            var gamePlatform = PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.Id == game?.PlatformId);
            return DownloadPlatform(download, gamePlatform) ?? gamePlatform;
        }

        // Grabs store the native folder name ("segacd"), the game's folder may be RetroBat's or Batocera's ("megacd"),
        // so the platforms are compared, the game's own first: a folder name can belong to more than one.
        // "unknown" is the release detector's no-match marker, not a platform choice.
        private static Platform? DownloadPlatform(DownloadStatus download, Platform? gamePlatform)
        {
            var folder = download.PlatformFolder ?? "";
            if (string.Equals(folder, "unknown", StringComparison.OrdinalIgnoreCase)) return null;
            return gamePlatform != null && gamePlatform.MatchesFolderName(folder)
                ? gamePlatform
                : PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.MatchesFolderName(folder));
        }

        private const string ExtractStagingPrefix = ".retroarr-extract-";

        // romsets: a zip or 7z is the game itself and stays packed. A set is never a rar, that is how the release came.
        private List<string> ExtractArchives(string path, HashSet<string>? keep, HashSet<string>? extracted, bool romsets)
        {
            // A torrent's own files have to stay as they are, so extract beside them and only add what's new
            var staging = extracted != null ? Path.Combine(path, ExtractStagingPrefix + Guid.NewGuid().ToString("N")) : null;
            var failed = new List<string>();
            var files = Directory.EnumerateFiles(path, "*.*", SearchOption.AllDirectories).ToList();
            var archives = files.Where(f => _archiveService.IsArchive(f) && (!romsets || f.EndsWith(".rar", StringComparison.OrdinalIgnoreCase))).ToList();

            const int maxAttempts = 3;

            foreach (var archivePath in archives)
            {
                if (IsMultiPartNotFirst(archivePath)) continue;

                bool success = false;
                for (int attempt = 1; attempt <= maxAttempts && !success; attempt++)
                {
                    var target = staging ?? path;
                    try
                    {
                        if (staging != null && Directory.Exists(staging)) Directory.Delete(staging, true);
                        var read = new List<string>();
                        if (_archiveService.Extract(archivePath, target, read))
                        {
                            // Only files the extractor really read on into, and only ones the download shipped.
                            // Something merely named like a later volume stays and is imported as it is.
                            var spanned = read.Select(Path.GetFullPath).ToHashSet();
                            var volumes = files.Where(f => f != archivePath && spanned.Contains(Path.GetFullPath(f))).ToList();
                            if (keep != null && staging != null && extracted != null)
                            {
                                var clashes = MergeExtracted(staging, path, extracted);
                                if (clashes == 0)
                                {
                                    _logger.Info($"[PostDownload] Extraction successful on attempt {attempt}. Keeping seeded archive: {archivePath}");
                                    keep.Add(archivePath);
                                    keep.UnionWith(volumes);
                                }
                                else
                                {
                                    _logger.Warn($"[PostDownload] {archivePath} holds {clashes} file(s) named like files already in the download, left those alone and import the archive as it is");
                                }
                            }
                            else
                            {
                                _logger.Info($"[PostDownload] Extraction successful on attempt {attempt}. Deleting archive: {archivePath}");
                                foreach (var volume in volumes.Prepend(archivePath))
                                {
                                    try { File.Delete(volume); } catch { }
                                }
                            }
                            success = true;
                        }
                        else
                        {
                            _logger.Warn($"[PostDownload] Extraction returned false for {archivePath} (attempt {attempt}/{maxAttempts})");
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.Warn($"[PostDownload] Extract attempt {attempt}/{maxAttempts} failed for {archivePath}: {ex.Message}");
                    }
                    finally
                    {
                        if (staging != null)
                        {
                            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
                        }
                    }

                    if (!success && attempt < maxAttempts)
                    {
                        var delayMs = 500 * (1 << (attempt - 1));
                        System.Threading.Thread.Sleep(delayMs);
                    }
                }

                if (!success)
                {
                    _logger.Error($"[PostDownload] Extraction failed after {maxAttempts} attempts for {archivePath} - leaving archive in place for manual recovery.");
                    failed.Add(archivePath);
                }
            }

            return failed;
        }

        // name.part2.rar and later (any padding) are read through name.part1.rar, not on their own.
        // Old style .r00/.s00 and split .001 volumes aren't archive extensions, so they never get here.
        private static readonly Regex _rarPart = new(@"^.+\.part(\d+)\.rar$", RegexOptions.IgnoreCase);

        private static bool IsMultiPartNotFirst(string path)
        {
            var m = _rarPart.Match(Path.GetFileName(path));
            return m.Success && m.Groups[1].Value.TrimStart('0') != "1";
        }

        private void DeepClean(string path, List<string> unwantedExtensions, HashSet<string>? keep)
        {
            var files = Directory.EnumerateFiles(path, "*.*", SearchOption.AllDirectories);
            foreach (var file in files)
            {
                var ext = Path.GetExtension(file).ToLower();
                if (unwantedExtensions.Contains(ext))
                {
                    if (keep != null)
                    {
                        keep.Add(file);
                        continue;
                    }
                    try
                    {
                        _logger.Info($"[PostDownload] Deleting unwanted file: {file}");
                        File.Delete(file);
                    }
                    catch { }
                }
            }
        }

        private static readonly string[] ValidExtensions = {
            // Nintendo
            ".nsp", ".nsz", ".xci", ".xcz", ".nup", ".cia", ".3ds", ".nds", ".gba", ".gbc", ".gb", ".nes", ".sfc", ".smc", ".n64", ".z64", ".v64", ".gcm", ".wbfs", ".wad",
            ".3dsx", ".z3dsx", ".zcci", ".zcxi", ".zcia", ".bcci", ".bcxi", ".bcia",
            // PlayStation
            ".pkg", ".iso", ".bin", ".cue", ".chd", ".pbp", ".cso",
            // PC / Windows
            ".exe", ".msi",
            // macOS
            ".dmg", ".app",
            // Linux
            ".appimage", ".sh",
            // Archives (may contain game files)
            ".zip", ".rar", ".7z", ".tar", ".gz", ".bz2", ".xz", ".zst", ".tgz", ".tbz2", ".txz",
            // Sega
            ".md", ".smd", ".gen", ".cdi", ".gdi",
            // Other
            ".rom", ".img"
        };

        // What a game-targeted import takes for a game file: any file with an extension that is not an extra
        private static bool IsGameFile(string path) => !FileRenamer.IsExtra(path) && Path.HasExtension(path);

        // extracted: what extraction added to the download. A file imported where it lies is the library's now and is taken out.
        private async System.Threading.Tasks.Task<PostDownloadResult> AutoMoveToLibrary(DownloadStatus download, HashSet<string>? keep, HashSet<string>? extracted = null)
        {
            var mediaSettings = _configService.LoadMediaSettings();
            // Match ResolveGameFolder: any rooted path is good enough, mkdir does the rest.
            var libraryRoot = !string.IsNullOrEmpty(mediaSettings.DestinationPath) && Path.IsPathRooted(mediaSettings.DestinationPath)
                ? mediaSettings.DestinationPath
                : !string.IsNullOrEmpty(mediaSettings.FolderPath) && Path.IsPathRooted(mediaSettings.FolderPath)
                    ? mediaSettings.FolderPath
                    : null;

            if (string.IsNullOrEmpty(libraryRoot))
            {
                _logger.Info("[PostDownload] Skip Auto-Move: Library path not configured.");
                return PostDownloadResult.Fail($"Library path not configured. FolderPath='{mediaSettings.FolderPath}', DestinationPath='{mediaSettings.DestinationPath}'.");
            }
            try { Directory.CreateDirectory(libraryRoot); }
            catch (Exception ex) { return PostDownloadResult.Fail($"Cannot create library root '{libraryRoot}': {ex.Message}"); }

            // Game-targeted import: if download is linked to a specific game, import directly to its folder
            if (download.GameId.HasValue)
            {
                return await ImportToGameFolder(download, mediaSettings, libraryRoot, keep, extracted);
            }

            var platformFolder = ResolvePlatformFolderName(download.PlatformFolder, mediaSettings.FolderNamingMode);
            var platform = PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.MatchesFolderName(download.PlatformFolder ?? ""));

            bool isDirectory = Directory.Exists(download.DownloadPath);
            
            // Resolve clean name via IGDB
            string containerName = download.Name; // Fallback
            var cleanName = CleanReleaseName(download.Name);
            bool shouldNest = false; // Only nest if we resolve a clean name

            _logger.Info($"[PostDownload] Resolving game name for: '{cleanName}' (Original: '{download.Name}', Platform: '{platformFolder ?? "unknown"}')");

            try 
            {
                var metadataService = _metadataFactory.CreateService();
                var searchResults = await metadataService.SearchGamesAsync(cleanName);
                if (searchResults.Any())
                {
                    containerName = SanitizeFileName(searchResults.First().Title);
                    shouldNest = true;
                    _logger.Info($"[PostDownload] Resolved game name: '{download.Name}' -> '{containerName}'");
                }
                else
                {
                    _logger.Info($"[PostDownload] No match found for '{cleanName}'. Using original name.");
                    containerName = SanitizeFileName(isDirectory ? new DirectoryInfo(download.DownloadPath!).Name : download.Name);
                }
            }
            catch (Exception ex)
            {
                _logger.Error($"[PostDownload] Error resolving game name: {ex.Message}. Using original.");
                containerName = SanitizeFileName(isDirectory ? new DirectoryInfo(download.DownloadPath!).Name : download.Name);
            }
            
            // Compute game folder using DestinationPathPattern (respects UseDestinationPattern)
            var gameFolder = mediaSettings.ResolveDestinationPath(libraryRoot, platformFolder ?? "unknown", containerName);
            if (isDirectory && OverlapsLibrary(download.DownloadPath!, gameFolder, mediaSettings))
            {
                _logger.Warn($"[PostDownload] Download folder {download.DownloadPath} contains the library or the game folder, not importing from it");
                return PostDownloadResult.Fail($"Download folder overlaps the library: {download.DownloadPath}");
            }
            // Without {Title} in the pattern the folder is shared, and only a release folder in it is the game's own
            var ownFolder = TitledPattern(mediaSettings);
            _logger.Info($"[PostDownload] Resolved game folder: {gameFolder}");
            Directory.CreateDirectory(gameFolder);

            if (isDirectory)
            {
                var files = GetImportFiles(download.DownloadPath!, keep);
                bool hasGameFile = files.Any(IsGameFile);

                if (!hasGameFile)
                {
                    // Also check for macOS .app bundles (directories ending in .app)
                    var appBundles = Directory.GetDirectories(download.DownloadPath!, "*.app", SearchOption.AllDirectories);
                    if (appBundles.Length == 0)
                    {
                        _logger.Info($"[PostDownload] No valid game files found in {download.DownloadPath}");
                        return PostDownloadResult.Fail($"No valid game files found in '{download.DownloadPath}', only extras such as nfo, text or image files.");
                    }
                    _logger.Info($"[PostDownload] Found {appBundles.Length} .app bundle(s) in {download.DownloadPath}");
                }

                var originalFolderName = new DirectoryInfo(download.DownloadPath!).Name;
                int failedCount = 0;
                var sourceInLibrary = false;
                var landed = new List<string>();

                foreach (var file in files)
                {
                    var relativePath = Path.GetRelativePath(download.DownloadPath!, file);
                    string destPath;
                    
                    if (shouldNest)
                    {
                        // {gameFolder}/OriginalReleaseName/File
                        destPath = Path.Combine(gameFolder, originalFolderName, relativePath);
                    }
                    else
                    {
                        // {gameFolder}/File (Fallback)
                        destPath = Path.Combine(gameFolder, relativePath);
                    }

                    _logger.Info($"[PostDownload] Moving to library: {relativePath} -> {destPath}");
                    Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                    // A file landing in the download itself, as when the download is the game folder, makes it part of the library
                    sourceInLibrary |= IsUnder(Path.GetFullPath(destPath), FullDir(download.DownloadPath!));

                    if (CheckTarget(destPath, file) == ImportTarget.AlreadyThere || _fileMover.ImportFile(file, destPath))
                    {
                        landed.Add(destPath);
                    }
                    else
                    {
                        failedCount++;
                    }
                }

                KeepImported(extracted, landed);
                // Anything that failed to import only exists in the download folder, and the game is not whole without it
                if (failedCount > 0)
                {
                    _logger.Warn($"[PostDownload] {failedCount} file(s) failed to import, keeping source: {download.DownloadPath}");
                    return PostDownloadResult.Fail($"{failedCount} file(s) failed to import into '{gameFolder}', the source stays for a retry.");
                }

                // The game runs the best game file that landed, picked as a game-targeted import picks it: not the first one
                // listed with setup or install in its name
                var candidates = landed.Where(p => !FileRenamer.IsExtra(p) && (FileRenamer.IsSoftwarePlatform(platform) || Path.HasExtension(p))).ToList();
                if (candidates.Count > 0)
                {
                    var primary = PickPrimary(candidates, gameFolder, platform);
                    var addError = await AddMovedGameToLibraryAsync(containerName, primary, ownFolder || shouldNest, _metadataFactory.CreateService(), download.PlatformFolder,
                        IsInstallerPick(primary, platform, candidates));
                    if (addError != null) return NotAdded(containerName, gameFolder, addError);
                }

                if (!sourceInLibrary)
                {
                    DeleteSource(download.DownloadPath, keep, files);
                }

                return PostDownloadResult.Ok(gameFolder);
            }
            else if (File.Exists(download.DownloadPath))
            {
                var file = download.DownloadPath!;
                if (IsGameFile(file))
                {
                    // For single files, we put them directly in the container or maybe nest?
                    var destPath = Path.Combine(gameFolder, Path.GetFileName(file));
                    _logger.Info($"[PostDownload] Moving to library: {Path.GetFileName(file)} -> {destPath}");
                    Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

                    if (CheckTarget(destPath, file) == ImportTarget.AlreadyThere || _fileMover.ImportFile(file, destPath))
                    {
                        var addError = await AddMovedGameToLibraryAsync(containerName, destPath, ownFolder, _metadataFactory.CreateService(), download.PlatformFolder,
                            IsInstallerPick(destPath, platform, new[] { destPath }));
                        if (addError != null) return NotAdded(containerName, destPath, addError);

                        if (!SamePath(file, destPath)) DeleteSource(file, keep);

                        return PostDownloadResult.Ok(destPath);
                    }
                    else
                    {
                        return PostDownloadResult.Fail($"File mover failed: '{file}' -> '{destPath}'");
                    }
                }
            }

            return PostDownloadResult.Fail($"No importable content found for '{download.Name}'");
        }

        /// <summary>
        /// Import downloaded files directly into an existing game's folder.
        /// Resolves the game's canonical folder from its Path or MediaSettings pattern.
        /// </summary>
        private async System.Threading.Tasks.Task<PostDownloadResult> ImportToGameFolder(DownloadStatus download, MediaSettings mediaSettings, string libraryRoot, HashSet<string>? keep,
            HashSet<string>? extracted)
        {
            var game = download.GameId.HasValue ? await _gameRepository.GetByIdAsync(download.GameId.Value) : null;
            if (game == null)
            {
                _logger.Info($"[PostDownload] GameId {download.GameId} not found in DB. Falling back to generic import.");
                download.GameId = null;
                return await AutoMoveToLibrary(download, keep, extracted);
            }

            // Determine effective platform: the user-selected download platform takes priority
            var gamePlatform = PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.Id == game.PlatformId);
            var folderMode = mediaSettings.FolderNamingMode;
            var gamePlatformFolder = gamePlatform?.GetEffectiveFolderName(folderMode);
            // "unknown" is the release detector's no-match marker, not a platform choice
            var downloadPlatformFolder = string.Equals(download.PlatformFolder, "unknown", StringComparison.OrdinalIgnoreCase)
                ? null
                : download.PlatformFolder;

            var downloadPlatformDef = DownloadPlatform(download, gamePlatform);

            // If download platform differs from game platform, look for a matching game entry on that platform
            if (downloadPlatformDef != null && downloadPlatformDef.Id != game.PlatformId)
            {
                // Try to find an existing game entry with the same title on the download's platform
                var match = (await _gameRepository.FindByTitleAsync(downloadPlatformDef.Id, game.Title)).MinBy(g => g.Id);
                var platformGame = match == null ? null : await _gameRepository.GetByIdAsync(match.Id);

                if (platformGame != null)
                {
                    _logger.Info($"[PostDownload] Multi-platform: found existing '{game.Title}' entry for {downloadPlatformFolder} (ID: {platformGame.Id})");
                    game = platformGame;
                    gamePlatform = downloadPlatformDef;
                    gamePlatformFolder = downloadPlatformDef.GetEffectiveFolderName(folderMode);
                }
                else
                {
                    // Create a new game entry for the download's platform
                    var newGame = new Games.Game
                    {
                        Title = game.Title,
                        AlternativeTitle = game.AlternativeTitle,
                        PlatformId = downloadPlatformDef.Id,
                        Year = game.Year,
                        Overview = game.Overview,
                        Images = new Games.GameImages
                        {
                            CoverUrl = game.Images?.CoverUrl,
                            CoverLargeUrl = game.Images?.CoverLargeUrl,
                            BackgroundUrl = game.Images?.BackgroundUrl,
                            BannerUrl = game.Images?.BannerUrl,
                        },
                        Rating = game.Rating,
                        IgdbId = game.IgdbId,
                        Status = game.Status,
                        IsExternal = false,
                        Added = DateTime.UtcNow,
                    };
                    var saved = await _gameRepository.AddAsync(newGame);
                    _logger.Info($"[PostDownload] Multi-platform: created new '{game.Title}' entry for {downloadPlatformFolder} (ID: {saved.Id})");
                    game = saved;
                    gamePlatform = downloadPlatformDef;
                    gamePlatformFolder = downloadPlatformDef.GetEffectiveFolderName(folderMode);
                }
            }

            var gate = _importLocks.GetOrAdd(game.Id, _ => new System.Threading.SemaphoreSlim(1, 1));
            await gate.WaitAsync();
            try
            {
                // An import of the same game may have finished while this one waited. Its writes drop the
                // game's cached detail.
                game = await _gameRepository.GetByIdAsync(game.Id) ?? game;
                return await ImportIntoGameFolderAsync(download, mediaSettings, libraryRoot, keep, extracted, game, gamePlatform, downloadPlatformDef?.GetEffectiveFolderName(folderMode) ?? downloadPlatformFolder ?? gamePlatformFolder ?? "windows");
            }
            finally
            {
                gate.Release();
            }
        }

        private async System.Threading.Tasks.Task<PostDownloadResult> ImportIntoGameFolderAsync(DownloadStatus download, MediaSettings mediaSettings, string libraryRoot, HashSet<string>? keep,
            HashSet<string>? extracted, Game game, Platform? gamePlatform, string effectivePlatformFolder)
        {
            // Resolve target folder: prefer download platform, fall back to game platform. A folder other games are in
            // as well (a library root, a platform folder, what a pattern without {Title} gives every game, another entry's
            // folder) is never a game's path: its file is, as the scan has it for loose ROMs.
            var roots = MediaScannerService.LibraryRoots(mediaSettings);
            string targetFolder;
            var shared = false;
            if (!string.IsNullOrEmpty(game.Path) && Directory.Exists(game.Path) && !IsLibraryFolder(game.Path, roots))
            {
                targetFolder = game.Path;
            }
            else
            {
                var year = game.Year > 0 ? game.Year : (int?)null;
                targetFolder = mediaSettings.ResolveDestinationPath(libraryRoot, effectivePlatformFolder, game.Title, year);
                var others = (await _gameRepository.GetPathRowsAsync()).Where(g => g.Id != game.Id && !string.IsNullOrEmpty(g.Path)).ToList();
                bool Owned(string folder) => others.Any(g => SamePath(g.Path!, folder));
                // Another region of the title has that folder already, this one gets its own: "Advance Wars (Europe)"
                if (!string.IsNullOrWhiteSpace(game.Region) && Owned(targetFolder))
                {
                    targetFolder = mediaSettings.ResolveDestinationPath(libraryRoot, effectivePlatformFolder, $"{game.Title} ({game.Region})", year);
                }
                shared = !TitledPattern(mediaSettings) || Owned(targetFolder);
            }

            // Auto-detect content type from download name for routing and rename
            var (contentType, detectedVersion, detectedDlcName) = DetectContentType(download.Name, game.Title, gamePlatform);

            // Route to subfolder: explicit ImportSubfolder takes priority over auto-detection. "Main" is the game's folder itself.
            var subfolder = ImportSubfolderName(download.ImportSubfolder);
            if (subfolder == null && !string.IsNullOrEmpty(download.ImportSubfolder))
                _logger.Warn($"[PostDownload] Ignoring import subfolder '{download.ImportSubfolder}', it is none of {string.Join(", ", ImportSubfolders)}");
            if (subfolder != null)
            {
                // The subfolder picked when the release was grabbed or mapped decides what it is
                contentType = subfolder switch { "Patches" => DownloadContentType.Patch, "DLC" => DownloadContentType.DLC, _ => DownloadContentType.MainGame };
                _logger.Info($"[PostDownload] Subfolder import ({subfolder})");
            }
            else if (contentType == DownloadContentType.Patch)
                _logger.Info($"[PostDownload] Auto-detected patch (v{detectedVersion ?? "?"})");
            else if (contentType == DownloadContentType.DLC)
                _logger.Info($"[PostDownload] Auto-detected DLC ({detectedDlcName ?? "?"})");
            var importFolder = contentType switch
            {
                DownloadContentType.Patch => Path.Combine(targetFolder, "Patches"),
                DownloadContentType.DLC => Path.Combine(targetFolder, "DLC"),
                _ => targetFolder
            };

            _logger.Info($"[PostDownload] Game-targeted import: '{game.Title}' (ID: {game.Id}) -> {importFolder} [Type: {contentType}]");
            bool isDirectory = Directory.Exists(download.DownloadPath);
            if (isDirectory && OverlapsLibrary(download.DownloadPath!, importFolder, mediaSettings))
            {
                _logger.Warn($"[PostDownload] Download folder {download.DownloadPath} contains the library or the game folder, not importing from it");
                return PostDownloadResult.Fail($"Download folder overlaps the library: {download.DownloadPath}");
            }
            // Files and folders this import creates, removed again if it fails
            var created = new List<string>();
            try { CreateFolder(importFolder, created); }
            catch (Exception ex)
            {
                RemoveCreated(created);
                return PostDownloadResult.Fail($"Cannot create import folder '{importFolder}': {ex.Message}");
            }

            // Pre-flight: bail early if the target dir is not writable so the
            // user gets a clean chown hint instead of "no files imported".
            var perm = RetroArr.Core.IO.PathPermissionChecker.Check("ImportFolder", importFolder);
            if (!perm.Writable)
            {
                RemoveCreated(created);
                return PostDownloadResult.Fail($"Cannot write to '{importFolder}'. {perm.Hint}");
            }

            var source = download.DownloadPath!;
            var files = isDirectory ? GetImportFiles(source, keep) : File.Exists(source) ? new[] { source } : Array.Empty<string>();
            var (plan, lastMoveError) = PlanImport(source, files, importFolder, download.Name, game, gamePlatform, contentType, detectedVersion, detectedDlcName, mediaSettings);
            if (lastMoveError != null) _logger.Warn($"[PostDownload] {lastMoveError}");

            var done = new List<ImportEntry>();
            var leftOut = false;
            var software = FileRenamer.IsSoftwarePlatform(gamePlatform);
            foreach (var planned in plan)
            {
                var entry = planned;
                // An extra whose name is taken, by an older file or by one this release just put there (a disk that ignores
                // case has "MANUAL.pdf" take "Manual.pdf"), comes in under another name. Not where the program reads it by name.
                if (entry.Extra && !software)
                {
                    var now = CheckTarget(entry.Dest, entry.Source);
                    var (dest, target) = now == ImportTarget.Taken
                        ? PickDestination(Path.GetDirectoryName(entry.Dest)!, entry.Source, OtherNames(entry.Dest, download.Name))
                        : (entry.Dest, now);
                    entry = entry with { Dest = dest, Target = target };
                }
                if (entry.Target == ImportTarget.Taken)
                {
                    // Its content is nowhere else
                    leftOut = true;
                    _logger.Info($"[PostDownload] Skipped {Path.GetFileName(entry.Source)}, {entry.Dest} is taken");
                    continue;
                }
                if (entry.Target == ImportTarget.AlreadyThere)
                {
                    done.Add(entry);
                    _logger.Info($"[PostDownload] Already in library: {entry.Dest}");
                    continue;
                }

                string? reason;
                bool ok, existed = false;
                try
                {
                    CreateFolder(Path.GetDirectoryName(entry.Dest)!, created);
                    // a link to the source that the file replaces was there before
                    existed = File.Exists(entry.Dest);
                    ok = entry.Content != null
                        ? WriteNew(entry.Dest, entry.Content, out reason)
                        : _fileMover.ImportFile(entry.Source, entry.Dest, out reason);
                }
                catch (Exception ex)
                {
                    (ok, reason) = (false, $"Could not import {entry.Source}: {ex.Message}");
                }
                if (ok)
                {
                    done.Add(entry);
                    if (!existed) created.Add(entry.Dest);
                    _logger.Info($"[PostDownload] Moved: {Path.GetFileName(entry.Source)} -> {entry.Dest}");
                }
                else if (entry.Optional)
                {
                    // No part of the game, so it is left out like one whose name is taken. Its only copy is the source.
                    leftOut = true;
                    _logger.Warn($"[PostDownload] Skipped {Path.GetFileName(entry.Source)}, it could not be imported: {reason}");
                }
                else
                {
                    lastMoveError = reason ?? $"Could not import {entry.Source}";
                    break;
                }
            }

            // A release lands whole or not at all: part of one is no game yet, but the scan would take it for one.
            // What this import put there goes again, the game stays as it is and the source stays for a retry.
            if (lastMoveError != null)
            {
                RemoveCreated(created);
                if (done.Count == 0) return PostDownloadResult.Fail($"No files imported for '{game.Title}'. {lastMoveError}");
                _logger.Warn($"[PostDownload] Some files failed to import ({lastMoveError}), removed the ones that landed, keeping source: {download.DownloadPath}");
                return PostDownloadResult.Fail($"Partial import of '{game.Title}' undone, the source stays for a retry. {lastMoveError}");
            }
            if (done.Count == 0)
            {
                RemoveCreated(created);
                return PostDownloadResult.Fail($"No files imported for '{game.Title}' (target: {importFolder}).");
            }

            // Point the game at the best file that landed. The file it points at now stays unless it is gone or an extra,
            // or ranks worse and is either part of this import or a GOG installer part whose exe came later.
            // Extras, and outside program folders a README without an extension, are not the game.
            var content = done.Select(e => e.Dest).Where(p => !FileRenamer.IsExtra(p) && (software || Path.HasExtension(p))).ToList();

            // The game's paths are saved before the source goes: if that fails, the retry finds the files already there
            string? newPath = null;
            var gamePath = game.Path;
            try
            {
                var primary = contentType == DownloadContentType.MainGame && content.Count > 0 ? PickPrimary(content, importFolder, gamePlatform) : null;
                var installer = primary != null && IsInstallerPick(primary, gamePlatform, content);
                bool Repoint(string? current) => primary != null
                    && (string.IsNullOrEmpty(current) || !(File.Exists(current) || Directory.Exists(current)) || FileRenamer.IsExtra(current)
                        || (Rank(primary, gamePlatform, content) < Rank(current, gamePlatform, content)
                            && (content.Any(p => SamePath(p, current))
                                || (software && FileRenamer.IsInstallerName(Path.GetFileName(current)) && !current.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))));
                // Update game.Path if not set, gone or a folder of many games. An update or DLC leaves a game
                // that is a single file where it is: the folder would hold nothing but the update.
                bool NeedsPath(string? path) => string.IsNullOrEmpty(path) || IsLibraryFolder(path, roots)
                    || !(Directory.Exists(path) || (contentType != DownloadContentType.MainGame && File.Exists(path)));
                // In a shared folder the game is the file in it that ExecutablePath points at, or else the one that landed
                string? PathFor(Game g) => !shared ? targetFolder
                    : !string.IsNullOrEmpty(g.ExecutablePath) && File.Exists(g.ExecutablePath) && IsUnder(Path.GetFullPath(g.ExecutablePath), FullDir(targetFolder))
                        ? g.ExecutablePath
                        : primary;
                if (Repoint(game.ExecutablePath) || NeedsPath(game.Path))
                {
                    await _gameRepository.UpdateFieldsAsync(game.Id, g =>
                    {
                        if (Repoint(g.ExecutablePath)) g.ExecutablePath = primary;
                        if (NeedsPath(g.Path) && PathFor(g) is { } path && path != g.Path)
                        {
                            g.Path = newPath = path;
                            // It runs from its new folder, not from a library file outside it: the scan would take the game back there.
                            // An installed game outside the library keeps its exe.
                            if (!shared && primary != null && !string.IsNullOrEmpty(g.ExecutablePath) && !IsUnder(Path.GetFullPath(g.ExecutablePath), FullDir(path))
                                && roots.Any(r => IsUnder(Path.GetFullPath(g.ExecutablePath), r)))
                            {
                                g.ExecutablePath = primary;
                            }
                        }
                        // An installer it runs now hides Play: GOG's setup_game_1.0.exe is not known as one by its name.
                        // The content state keeps the status.
                        if (installer && g.ExecutablePath == primary) g.Status = GameStatus.InstallerDetected;
                        gamePath = g.Path;
                    });
                    if (newPath != null) _logger.Info($"[PostDownload] Updated game path: '{game.Title}' -> {newPath}");
                }
            }
            catch (DuplicateGameException ex) when (ex.ConflictField == "Path")
            {
                // Another entry has that path, a retry would end the same way
                RemoveCreated(created);
                _logger.Warn($"[PostDownload] {newPath} is the path of another library entry, removed what landed for '{game.Title}', keeping source: {download.DownloadPath}");
                return PostDownloadResult.Fail($"'{game.Title}' was not imported: another library entry already has its path {newPath}.");
            }
            catch (Exception ex)
            {
                _logger.Warn($"[PostDownload] Imported '{game.Title}' but could not save its path ({ex.Message}), keeping source: {download.DownloadPath}");
                return PostDownloadResult.Fail($"Imported '{game.Title}' into {importFolder} but could not save its path, the source stays for a retry. {ex.Message}");
            }

            // The game is in the library now, so the monitor stops searching for it. Patches and DLC don't count,
            // and an installer the scanner found keeps its status. The files are in place either way.
            if (contentType == DownloadContentType.MainGame && content.Count > 0)
            {
                try
                {
                    await _gameRepository.ApplyContentStateAsync(game.Id, GameContent.Present, DateTime.UtcNow, targetFolder);
                }
                catch (Exception ex)
                {
                    _logger.Warn($"[PostDownload] Imported '{game.Title}' but could not mark it downloaded: {ex.Message}");
                }
            }
            // An update or DLC is linked to the game as the scan links one: nothing reads a Patches folder beside a game
            // that is one file in its platform folder. If that fails the source stays, the retry finds the files there.
            else if (content.Count > 0)
            {
                try
                {
                    var folder = GameFilePaths.FilesFolder(gamePath);
                    await _gameRepository.UpsertGameFilesAsync(game.Id, content.Select(p => new GameFile
                    {
                        RelativePath = GameFilePaths.StoredPathIn(folder, p),
                        Size = SizeOf(p),
                        DateAdded = DateTime.UtcNow,
                        FileType = contentType == DownloadContentType.Patch ? "Patch" : "DLC",
                        Version = contentType == DownloadContentType.Patch ? detectedVersion : null,
                        ContentName = contentType == DownloadContentType.DLC ? detectedDlcName : null
                    }).ToList());
                }
                catch (Exception ex)
                {
                    _logger.Warn($"[PostDownload] Imported into {importFolder} but could not link the files to '{game.Title}' ({ex.Message}), keeping source: {download.DownloadPath}");
                    return PostDownloadResult.Fail($"Imported into {importFolder} but could not link the files to '{game.Title}', the source stays for a retry. {ex.Message}");
                }
            }

            KeepImported(extracted, done.Select(e => e.Dest));
            if (leftOut) _logger.Warn($"[PostDownload] Not every file of {source} was imported, keeping it");
            else CleanUpSource(source, isDirectory, importFolder, done, keep, files);
            _logger.Info($"[PostDownload] Game-targeted import complete: {done.Count} file(s) -> {importFolder} [Type: {contentType}]");
            return PostDownloadResult.Ok(targetFolder);
        }

        // ownFolder: the file's folder holds this game only. A folder other games are in as well is no game's path,
        // the file is, as the scan has it for loose ROMs. installer: the file is an installer to run, not the game.
        // Returns why the game could not be added, null when it was.
        private async System.Threading.Tasks.Task<string?> AddMovedGameToLibraryAsync(string title, string path, bool ownFolder, GameMetadataService metadataService, string? platformFolder,
            bool installer)
        {
            try
            {
                // Only add if not already present
                if ((await _gameRepository.GetPathRowsAsync()).Any(g => g.ExecutablePath == path)) return null;
                var gamePath = ownFolder ? Path.GetDirectoryName(path) : path;

                // Resolve PlatformId from folder name
                int platformId = ResolvePlatformId(platformFolder);

                // Check for existing game with same title+platform to avoid unique constraint violation
                // The lowest id, as the library's row order gave it
                async System.Threading.Tasks.Task<bool> LinkExistingAsync(string name)
                {
                    var existingByTitlePlatform = (await _gameRepository.FindByTitleAsync(platformId, name)).MinBy(g => g.Id);
                    if (existingByTitlePlatform == null) return false;
                    var landedThere = false;
                    await _gameRepository.UpdateFieldsAsync(existingByTitlePlatform.Id, g =>
                    {
                        if (string.IsNullOrEmpty(g.Path)) g.Path = gamePath;
                        if (string.IsNullOrEmpty(g.ExecutablePath))
                        {
                            g.ExecutablePath = path;
                            if (installer) g.Status = GameStatus.InstallerDetected;
                        }
                        landedThere = g.Path != null && gamePath != null && SamePath(g.Path, gamePath);
                    });
                    // The game is in the library now, as after a targeted import, so the monitor stops searching for it. Only
                    // when its path is what landed: a path elsewhere is the scan's to check. An installer keeps its status.
                    if (landedThere) await _gameRepository.ApplyContentStateAsync(existingByTitlePlatform.Id, GameContent.Present, DateTime.UtcNow, gamePath);
                    _logger.Info($"[PostDownload] Updated existing game '{existingByTitlePlatform.Title}' (ID: {existingByTitlePlatform.Id}) with new paths.");
                    return true;
                }
                if (await LinkExistingAsync(title)) return null;

                // CLEAN TITLE for search using the same logic as the scanner
                var (cleanTitle, _) = _titleCleaner.CleanGameTitle(title);

                Game? game = null;
                try
                {
                    // Only IGDB's hits have an IGDB id, the other sources' come with their metadata
                    game = (await metadataService.SearchGamesAsync(cleanTitle)).FirstOrDefault();
                    if (game?.IgdbId != null) game = await metadataService.GetGameMetadataAsync(game.IgdbId.Value);
                }
                catch (Exception ex)
                {
                    game = null;
                    _logger.Warn($"[PostDownload] No metadata for '{cleanTitle}': {ex.Message}");
                }
                // The title as the metadata has it can be in the library already, the one above lost its ':' as a folder name
                if (game != null && await LinkExistingAsync(game.Title)) return null;

                bool unresolvedPlatform = platformId == Games.PlatformDefinitions.UnknownPlatformId;
                if (game != null)
                {
                    game.Path = gamePath;
                    game.ExecutablePath = path;
                    game.Added = DateTime.UtcNow;
                    game.PlatformId = platformId;
                    if (unresolvedPlatform)
                    {
                        game.NeedsMetadataReview = true;
                        if (string.IsNullOrEmpty(game.MetadataReviewReason))
                            game.MetadataReviewReason = "Platform unresolved: no folder match.";
                    }

                    if (installer) game.Status = GameStatus.InstallerDetected;
                    ApplyContentFound(game);

                    await _gameRepository.AddAsync(game);
                    _webhooks?.PostGame(WebhookEvents.OnGameAdded, game);
                    _logger.Info($"[PostDownload] added '{game.Title}' to library (Platform: {platformFolder}, PlatformId: {platformId}, IGDB: {game.IgdbId}).");
                }
                else
                {
                    // Fallback: add without metadata so the game at least appears in the library
                    var fallbackGame = new Game
                    {
                        Title = title,
                        Path = gamePath,
                        ExecutablePath = path,
                        Added = DateTime.UtcNow,
                        PlatformId = platformId,
                        Status = installer ? GameStatus.InstallerDetected : GameStatus.Released,
                        Overview = "Imported via download client. Metadata not found.",
                        NeedsMetadataReview = unresolvedPlatform,
                        MetadataReviewReason = unresolvedPlatform ? "Platform unresolved: no folder match." : null
                    };
                    ApplyContentFound(fallbackGame);
                    await _gameRepository.AddAsync(fallbackGame);
                    _webhooks?.PostGame(WebhookEvents.OnGameAdded, fallbackGame);
                    _logger.Info($"[PostDownload] Added '{title}' to library without metadata (Platform: {platformFolder}, PlatformId: {platformId}).");
                }
                return null;
            }
            catch (Exception ex)
            {
                _logger.Error($"[PostDownload] Error adding game to library: {ex.Message}");
                return ex.Message;
            }
        }

        private static PostDownloadResult NotAdded(string title, string destination, string error) =>
            PostDownloadResult.Fail($"Imported into {destination} but could not add '{title}' to the library, the source stays for a retry. {error}");

        // A new game whose files are there is in the library, as after a targeted import, and not a released game it lacks.
        // An installer keeps its status.
        private void ApplyContentFound(Game game)
        {
            if (MediaScannerService.CheckContent(game, MediaScannerService.LibraryRoots(_configService.LoadMediaSettings())) == GameContent.Present)
                game.ApplyContent(GameContent.Present, DateTime.UtcNow);
        }

        private static int ResolvePlatformId(string? platformFolder)
        {
            if (string.IsNullOrEmpty(platformFolder)) return Games.PlatformDefinitions.UnknownPlatformId;

            var match = Games.PlatformDefinitions.AllPlatforms
                .FirstOrDefault(p => p.MatchesFolderName(platformFolder));
            return match?.Id ?? Games.PlatformDefinitions.UnknownPlatformId;
        }

        internal string CleanReleaseName(string input)
        {
            if (string.IsNullOrEmpty(input)) return string.Empty;
            // Version fragments and a patch word at the end go first as well: cleaning drops the number and would leave
            // the word ("Hades Patch v1.2"), and it makes a word of the group ("Hades.Build-GRP")
            var (cleaned, _) = _titleCleaner.CleanGameTitle(_trailingPatchWordRegex.Replace(_hotfixRegex.Replace(input, " "), ""));

            // Additional import-time cleaning: strip platform suffixes and leftover version fragments
            cleaned = _platformSuffixRegex.Replace(cleaned, " ");
            cleaned = _hotfixRegex.Replace(cleaned, " ");
            cleaned = _trailingNumbersRegex.Replace(cleaned, "");
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\s+", " ").Trim();

            return cleaned;
        }

        // Platform suffixes to strip at import time
        private static readonly System.Text.RegularExpressions.Regex _platformSuffixRegex = new System.Text.RegularExpressions.Regex(
            @"\b(MacOS|Mac OS X|Mac OS|macOS|Windows|Win64|Win32|Linux|Android|iOS)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        // Leftover version fragments: "hotfix 2", "patch 3", "build 123". Without a number the word is the title's: "Patch Quest", "Fix-It Felix Jr."
        private static readonly System.Text.RegularExpressions.Regex _hotfixRegex = new System.Text.RegularExpressions.Regex(
            @"(?<![A-Za-z])(hotfix|patch|build|fix|rev)[\s._\-(\[]*v?\d+(\.\d+)*(?![A-Za-z0-9])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        // The same word at the end, or with nothing but a group or tags after it, is the release's: "Cyberpunk.2077.Hotfix-RUNE", "Hades Hotfix (USA)"
        private static readonly Regex _trailingPatchWordRegex = new(
            @"(?<=[^\s._\-])[\s._\-]+(hotfix|patch|build|fix|rev)(-[A-Za-z0-9]+)?(?=(\s*[\[(][^\[\]()]*[\])])*\s*$)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Trailing standalone numbers left after other cleaning (e.g. "7 Days to Die 5 2" -> "7 Days to Die")
        // Only strip trailing numbers that are clearly not part of the title (single/double digit at end)
        private static readonly System.Text.RegularExpressions.Regex _trailingNumbersRegex = new System.Text.RegularExpressions.Regex(
            @"(\s+\d{1,2})+\s*$",
            System.Text.RegularExpressions.RegexOptions.Compiled);

        private string SanitizeFileName(string name)
        {
            // Cross-platform-safe: strips the Windows-reserved set even on Linux so the
            // on-disk folder/file name survives on SMB/NTFS (no "DTWOE3~0" mangling).
            return RetroArr.Core.IO.FileNameSanitizer.Sanitize(name, "unknown");
        }

        // Map a download's platform hint (free-form string from indexer/queue) to
        // the canonical folder name for the active naming mode (native/retrobat/
        // batocera). Mirrors what ImportToGameFolder does for the GameId path so
        // both code paths land in the same on-disk folder for a given platform.
        private static string? ResolvePlatformFolderName(string? hint, string? folderMode)
        {
            if (string.IsNullOrWhiteSpace(hint)) return hint;
            var match = PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.MatchesFolderName(hint));
            return match?.GetEffectiveFolderName(folderMode) ?? hint;
        }

        // ── CONTENT TYPE DETECTION ───────────────────────────────────────

        internal enum DownloadContentType { MainGame, Patch, DLC }

        // Dots and underscores between words separate them, the ones inside a version number stay
        private static readonly Regex _separatorRegex = new(@"(?<!\d)[._]|[._](?!\d)", RegexOptions.Compiled);

        // A letter next to a keyword makes it part of another word ("Hotfix", "DLCs"), a digit doesn't
        private static readonly Regex _patchKeywordRegex = new(
            @"(?<![A-Za-z])(update|patch|hotfix|fix)(?![A-Za-z])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex _patchVersionRegex = new(
            @"(?:(?<![A-Za-z])(?:update|patch|hotfix|fix)\s*[v.]?\s*)(\d+(?:\.\d+)+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex _standaloneVersionRegex = new(
            @"\bv(\d+(?:\.\d+)+)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // A Switch update's version is the integer in its brackets, "[v65536]": kept as it is, v included
        private static readonly Regex _switchVersionRegex = new(@"\[(v\d+)\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex _dlcKeywordRegex = new(
            @"(?<![A-Za-z])(dlc|season\s*pass|expansion|add[- ]?on|bonus\s*content)(?![A-Za-z])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // A title id in brackets, on a Switch release: a hex id of another platform can start with 01 as well
        private static readonly Regex _switchTitleIdRegex = new(@"\[(01[0-9A-Fa-f]{14})\]", RegexOptions.Compiled);
        private static readonly Regex _switchMarkerRegex = new(@"(?<![A-Za-z0-9])(NSW2?|NS[PZ]|XC[IZ]|Switch)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Tags, scene and platform tokens a DLC's name ends in, a group on the last one included: "Pack [v0]", "Pack (USA) NSW-VENOM",
        // "Soundtrack Linux". A platform word inside the name is the name's: "Windows of Olympus".
        private static readonly Regex _dlcNameTailRegex = new(
            @"(\s*(\[[^\[\]]*\]|\([^()]*\)|(?<![A-Za-z0-9])(NSW2?|NS[PZ]|XC[IZ]|PS[345]|PSV|PSP|PAL|NTSC|MULTi\d*|eShop|Mac\s?OS(\s?X)?|Windows|Win(32|64)|Linux|Android|iOS)(-[A-Za-z0-9]+)?))+\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        internal static (DownloadContentType Type, string? Version, string? ContentName) DetectContentType(string downloadName, string? gameTitle = null, Platform? platform = null)
        {
            if (string.IsNullOrEmpty(downloadName))
                return (DownloadContentType.MainGame, null, null);

            // The extension of a single file is no part of the name: "Game (DLC).nsp", "Game DLC.tar.gz"
            var extension = ValidExtensions.Contains(Path.GetExtension(downloadName).ToLowerInvariant()) ? FileRenamer.Extension(downloadName) : "";
            var name = _separatorRegex.Replace(downloadName[..^extension.Length], " ");
            // A keyword in the game's own title is no marker: "Patch Quest", "Fix-It Felix Jr."
            var titleTokens = Regex.Split(gameTitle ?? "", @"[\W_]+").Where(t => t.Length > 0).Select(Regex.Escape).ToArray();
            if (titleTokens.Length > 0)
            {
                name = Regex.Replace(name, @"(?<![A-Za-z0-9])" + string.Join(@"[\W_]*", titleTokens) + @"(?![A-Za-z0-9])", " ",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }

            // A Switch title id says it outright: the base game has the low 13 bits clear, an update 0x800, DLC 0x1000
            var titleId = platform?.Type is PlatformType.Switch or PlatformType.Switch2 || _switchMarkerRegex.IsMatch(downloadName)
                ? _switchTitleIdRegex.Match(downloadName)
                : Match.Empty;
            var idBits = titleId.Success ? Convert.ToInt32(titleId.Groups[1].Value.Substring(12), 16) & 0x1FFF : -1;
            if (idBits == 0) return (DownloadContentType.MainGame, null, null);
            var idDlc = idBits > 0 && (idBits & 0x1000) != 0;
            var idUpdate = idBits > 0 && !idDlc && (idBits & 0x800) != 0;

            // 1. Patch: "Game Update v1.05", "Game Patch 1.02". [v0] is the first release of a game or DLC, never an update.
            // The markers are read as the scan reads them, the game coming with them included ("Base+Update", "+ All DLCs").
            var patchMatch = idDlc || downloadName.Contains("[v0]", StringComparison.OrdinalIgnoreCase) ? Match.Empty : _patchKeywordRegex.Match(name);
            var (marked, dlcPart, dlcMatch) = TitleCleanerService.ReadContentMarkers(name, patchMatch, _dlcKeywordRegex);
            if (idUpdate || marked == "Patch")
            {
                var vMatch = _patchVersionRegex.Match(name);
                if (!vMatch.Success) vMatch = _standaloneVersionRegex.Match(name);
                if (!vMatch.Success) vMatch = _switchVersionRegex.Match(name);
                return (DownloadContentType.Patch, vMatch.Success ? vMatch.Groups[1].Value : null, null);
            }

            // 2. DLC detection
            if (idDlc || marked == "DLC")
            {
                name = dlcPart;
                if (!dlcMatch.Success) return (DownloadContentType.DLC, null, null);
                // Extract DLC name: text after the DLC keyword, cleaned
                var afterKeyword = name.Substring(dlcMatch.Index + dlcMatch.Length).Trim();
                afterKeyword = Regex.Replace(afterKeyword, @"^[\s\-_.)\]]+", "");
                // Strip the release group, then the tags and tokens it came after: "Hades.DLC.Soundtrack.Linux-RUNE"
                var group = TitleCleanerService.ExtractReleaseGroup(downloadName);
                if (group != null) afterKeyword = Regex.Replace(afterKeyword, @"(^|[\s\-])" + Regex.Escape(group) + "$", "", RegexOptions.IgnoreCase);
                afterKeyword = _dlcNameTailRegex.Replace(afterKeyword, "");
                var dlcName = afterKeyword.Any(char.IsLetterOrDigit) ? afterKeyword : dlcMatch.Groups[1].Value;
                // Clean separators
                dlcName = dlcName.Replace('.', ' ').Replace('-', ' ').Replace('_', ' ');
                dlcName = Regex.Replace(dlcName, @"\s+", " ").Trim();
                // "Game Season Pass" is named after its keyword, a bare "DLC" names nothing
                return (DownloadContentType.DLC, null, dlcName.Equals("dlc", StringComparison.OrdinalIgnoreCase) ? null : dlcName);
            }

            return (DownloadContentType.MainGame, null, null);
        }

        // Where an import can be sent, "Main" is the game's folder itself
        private static readonly string[] ImportSubfolders = { "Main", "Patches", "DLC" };

        // The subfolder in its own spelling, null for anything else: a path in it would put the files outside the game's folder
        public static string? ImportSubfolderName(string? value) => ImportSubfolders.FirstOrDefault(s => s.Equals(value, StringComparison.OrdinalIgnoreCase));

        // Where a grab of the game lands, from the indexer's title: the name in the download client may not keep the marker
        public static string? ImportSubfolderFor(string releaseTitle, string? gameTitle, Platform? platform = null) => DetectContentType(releaseTitle, gameTitle, platform).Type switch
        {
            DownloadContentType.Patch => "Patches",
            DownloadContentType.DLC => "DLC",
            _ => null
        };

        internal static string BuildPatchFileName(string gameTitle, string? version, string extension)
        {
            // a Switch version has its v already: "v65536"
            var versionPart = string.IsNullOrEmpty(version) ? "" : version.StartsWith('v') || version.StartsWith('V') ? $"-{version}" : $"-v{version}";
            return RetroArr.Core.IO.FileNameSanitizer.Sanitize($"{gameTitle}-Patch{versionPart}", "unknown") + extension;
        }

        internal static string BuildDlcFileName(string gameTitle, string? dlcName, string extension)
        {
            var namePart = !string.IsNullOrEmpty(dlcName) ? $"-{dlcName}" : "";
            return RetroArr.Core.IO.FileNameSanitizer.Sanitize($"{gameTitle}-DLC{namePart}", "unknown") + extension;
        }

        private enum ImportTarget { Free, AlreadyThere, Taken }

        // Optional: may be left out when it can't be imported. Only the extras beside a single renamed file are;
        // elsewhere an extra is known by its extension only, and a PC or HTML game runs on its png and html files.
        private sealed record ImportEntry(string Source, string Dest, byte[]? Content, bool Extra, ImportTarget Target, bool Optional = false);

        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, System.Threading.SemaphoreSlim> _importLocks = new();

        // Decides where every file of a download lands before anything is written. The error is set when nothing may be imported.
        private (List<ImportEntry> Plan, string? Error) PlanImport(string source, string[] files, string importFolder, string release,
            Game game, Platform? platform, DownloadContentType type, string? version, string? dlcName, MediaSettings settings)
        {
            var renaming = _fileRenamer != null && FileRenamer.Applies(platform, settings);
            IEnumerable<string> Stems(string file) => Candidates(file, release, game, platform, type, version, dlcName, settings, renaming);

            if (files.Length == 0) return (new List<ImportEntry>(), null);
            if (files.Length == 1)
            {
                var (dest, target) = PickDestination(importFolder, files[0], Stems(files[0]));
                return target == ImportTarget.Taken
                    ? (new List<ImportEntry>(), $"Target exists, not overwriting: {dest}")
                    : (new List<ImportEntry> { new(files[0], dest, null, false, target) }, null);
            }
            files = files.OrderBy(f => f, StringComparer.Ordinal).ToArray();

            // Program folders, installers and romsets are found by their file names, so they keep them. So does a download
            // that sits in the game folder: its files can't be told apart from the ones that were there before.
            var dl = FullDir(source);
            var folder = FullDir(importFolder);
            var inGameFolder = string.Equals(dl, folder, StringComparison.OrdinalIgnoreCase) || IsUnder(dl, folder);
            if (renaming && !inGameFolder && !FileRenamer.IsRomsetPlatform(platform) && !FileRenamer.IsSoftwarePlatform(platform))
            {
                // a README without an extension is no more a game file than readme.txt
                var mains = files.Where(IsGameFile).ToList();
                if (mains.Count == 1 && SamePath(Path.GetDirectoryName(mains[0])!, dl))
                {
                    var main = mains[0];
                    var (dest, target) = PickDestination(importFolder, main, Stems(main));
                    if (target == ImportTarget.Taken) return (new List<ImportEntry>(), $"Target exists, not overwriting: {dest}");
                    var renamed = new[] { (main, FileRenamer.Stem(dest)) };
                    return (files.Select(f =>
                    {
                        if (f == main) return new ImportEntry(f, dest, null, false, target);
                        var extraDest = Path.Combine(importFolder, Path.GetDirectoryName(Path.GetRelativePath(source, f))!, FileRenamer.ExtraName(f, renamed));
                        return new ImportEntry(f, extraDest, null, true, CheckTarget(extraDest, f), true);
                    }).ToList(), null);
                }
                if (type == DownloadContentType.MainGame)
                {
                    var set = PlanDiscSet(source, files, importFolder, release, game, platform, settings);
                    if (set != null) return (set, null);
                }
            }
            return KeepNames(source, files, importFolder, release, FileRenamer.IsSoftwarePlatform(platform));
        }

        // Candidate stems for a file imported on its own, best first. The disc token always stays,
        // another release of the same game (a region, a revision) gets its tags instead of replacing a file.
        private IEnumerable<string> Candidates(string sourceFile, string release, Game game, Platform? platform,
            DownloadContentType type, string? version, string? dlcName, MediaSettings settings, bool renaming)
        {
            var fileName = Path.GetFileName(sourceFile);
            var stem = FileRenamer.Stem(sourceFile);
            if (FileRenamer.IsRomsetPlatform(platform) || (FileRenamer.IsSoftwarePlatform(platform) && FileRenamer.IsInstallerName(fileName)))
            {
                yield return stem;
                yield break;
            }

            var suffix = renaming ? _fileRenamer!.GroupSuffix(fileName, release, settings) : "";
            var disc = type == DownloadContentType.MainGame ? FileRenamer.DiscToken(stem) ?? FileRenamer.DiscToken(release) : null;
            var body = type switch
            {
                DownloadContentType.Patch => renaming
                    ? _fileRenamer!.Render(settings.UpdateFileTemplate, game, platform, fileName, release, null, version, null)
                    : BuildPatchFileName(game.Title, version, ""),
                DownloadContentType.DLC => renaming
                    ? _fileRenamer!.Render(settings.DlcFileTemplate, game, platform, fileName, release, null, null, dlcName)
                    : BuildDlcFileName(game.Title, dlcName, ""),
                _ => renaming
                    ? _fileRenamer!.Render(settings.MainFileTemplate, game, platform, fileName, release, disc, null, null)
                    : game.Title
            };
            var discPart = disc != null && !FileRenamer.HasDiscToken(body) ? $" ({disc})" : "";

            yield return body + discPart + suffix;
            yield return body + TagsFor(stem, release, body) + discPart + suffix;
            // an update without a version keeps its own name rather than replacing the last one
            if (type != DownloadContentType.MainGame) yield return stem;
            if (renaming && string.Equals(settings.FileConflictBehavior, "Suffix", StringComparison.OrdinalIgnoreCase))
            {
                for (var i = 1; i <= 999; i++) yield return $"{body}{discPart} ({i}){suffix}";
            }
        }

        // Other names for an extra whose own is taken: with the release's tags ("readme (Europe).txt"), then numbered
        private static IEnumerable<string> OtherNames(string dest, string release)
        {
            var stem = Path.GetFileNameWithoutExtension(dest);
            var tags = TagsFor(stem, release, stem);
            if (tags.Length > 0) yield return stem + tags;
            for (var i = 1; i <= 99; i++) yield return $"{stem} ({i})";
        }

        // The file's own bracket tags (else the release's) that the name doesn't carry yet, with a leading space
        private static string TagsFor(string stem, string release, string body)
        {
            var tags = FileRenamer.BracketTags(stem);
            if (tags.Length == 0) tags = FileRenamer.BracketTags(release);
            var missing = tags.Where(t => body.IndexOf(t, StringComparison.OrdinalIgnoreCase) < 0).ToArray();
            return missing.Length == 0 ? "" : " " + string.Join(" ", missing);
        }

        // The first stem whose name is free, or already holds this very file. Taken with the last name tried otherwise.
        private static (string Path, ImportTarget Target) PickDestination(string folder, string sourceFile, IEnumerable<string> stems)
        {
            var ext = FileRenamer.Extension(sourceFile);
            string? last = null;
            foreach (var stem in stems)
            {
                var dest = Path.Combine(folder, RetroArr.Core.IO.FileNameSanitizer.Sanitize(stem, "unknown") + ext);
                if (dest == last) continue;
                last = dest;
                var target = CheckTarget(dest, sourceFile);
                if (target != ImportTarget.Taken) return (dest, target);
            }
            return (last!, ImportTarget.Taken);
        }

        // A disc set is named as one: plain names first, then with the files' tags. Null keeps the release's names.
        private List<ImportEntry>? PlanDiscSet(string source, string[] files, string importFolder, string release, Game game, Platform? platform, MediaSettings settings)
        {
            foreach (var withTags in new[] { false, true })
            {
                string StemFor(string name, string? disc)
                {
                    var body = _fileRenamer!.Render(settings.MainFileTemplate, game, platform, name, release, disc, null, null);
                    var discPart = disc != null && !FileRenamer.HasDiscToken(body) ? $" ({disc})" : "";
                    var tags = withTags ? TagsFor(Path.GetFileNameWithoutExtension(name), release, body) : "";
                    return RetroArr.Core.IO.FileNameSanitizer.Sanitize(body + tags + discPart + _fileRenamer.GroupSuffix(name, release, settings), "unknown");
                }

                List<FileRenamer.PlannedFile>? planned;
                try { planned = FileRenamer.PlanDiscRelease(source, files, StemFor); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    _logger.Warn($"[PostDownload] Could not read the disc set in {source}, keeping its names: {ex.Message}");
                    return null;
                }
                if (planned == null) return null;

                var dests = planned.Select(p => Path.Combine(importFolder, p.Name)).ToList();
                if (dests.Distinct(StringComparer.OrdinalIgnoreCase).Count() < dests.Count) continue;
                var entries = planned.Select((p, i) => new ImportEntry(p.Source, dests[i], p.Content, FileRenamer.IsExtra(p.Source),
                    p.Content != null ? ContentTarget(dests[i], p.Content) : CheckTarget(dests[i], p.Source))).ToList();
                if (entries.Any(e => !e.Extra && e.Target == ImportTarget.Taken)) continue;
                return entries;
            }
            return null;
        }

        // Every file keeps its path inside the release. If one of them is taken by another file,
        // the whole release goes to a folder of its own instead, so nothing is replaced. An extra only counts on a
        // software platform, the program reads it by name; elsewhere it comes in under another name.
        private static (List<ImportEntry> Plan, string? Error) KeepNames(string source, string[] files, string importFolder, string release, bool software)
        {
            List<ImportEntry> At(string folder, bool check) => files.Select(f =>
            {
                var dest = Path.Combine(folder, Path.GetRelativePath(source, f));
                return new ImportEntry(f, dest, null, FileRenamer.IsExtra(f), check ? CheckTarget(dest, f) : ImportTarget.Free);
            }).ToList();

            var plan = At(importFolder, true);
            var taken = plan.FirstOrDefault(e => (software || !e.Extra) && e.Target == ImportTarget.Taken);
            if (taken == null) return (plan, null);

            var name = RetroArr.Core.IO.FileNameSanitizer.Sanitize(release, "release");
            for (var i = 1; i <= 99; i++)
            {
                var alt = Path.Combine(importFolder, i == 1 ? name : $"{name} ({i})");
                if (File.Exists(alt)) continue;
                // An earlier import of this very release is there already, or nothing in the folder is in the way
                var into = At(alt, Directory.Exists(alt));
                if (into.Any(e => (software || !e.Extra) && e.Target == ImportTarget.Taken)) continue;
                _logger.Info($"[PostDownload] {taken.Dest} is taken by another file, importing the release into {alt}");
                return (into, null);
            }
            return (new List<ImportEntry>(), $"Target exists, not overwriting: {taken.Dest}");
        }

        private static readonly Regex _junkExeRegex = new(@"unins|crash|redist|prereq|dxsetup|directx|dotnet|physx", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Lower is a better pick for ExecutablePath: set descriptors first, then an installer whose parts landed beside it,
        // then program files. A setup.exe without parts is a settings dialog or an installer of its own, after the program.
        // An .msi comes after everything that can start the game, beside an .iso or start.sh it is a redistributable, but
        // before the files it comes with.
        // A DOS program is a .com or .bat as well: SETUP.EXE, the sound setup beside GAME.COM, is not the game.
        private static int Rank(string path, Platform? platform, IReadOnlyCollection<string> landed)
        {
            if (Path.GetFileName(path).StartsWith('.')) return 10; // macOS puts a "._Game.cue" beside Game.cue
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".m3u": return 0;
                case ".cue": return 1;
                case ".gdi": return 2;
                case ".exe" when FileRenamer.IsSoftwarePlatform(platform):
                case ".com" or ".bat" when platform?.Type is PlatformType.DOS or PlatformType.DOSBox:
                    var stem = Path.GetFileNameWithoutExtension(path);
                    if (_junkExeRegex.IsMatch(stem)) return 9;
                    if (!stem.StartsWith("setup", StringComparison.OrdinalIgnoreCase) && !stem.StartsWith("install", StringComparison.OrdinalIgnoreCase)) return 4;
                    var dir = Path.GetDirectoryName(path);
                    return landed.Any(p => IsInstallerPart(p) && Path.GetDirectoryName(p) == dir) ? 3 : 5;
                case ".msi" when FileRenamer.IsSoftwarePlatform(platform):
                    // A file without an extension is a README, or a Linux program, which is larger
                    return _junkExeRegex.IsMatch(Path.GetFileNameWithoutExtension(path)) || landed.Any(p => !Path.HasExtension(p) && SizeOf(p) > SizeOf(path)) ? 9 : 7;
            }
            if (FileRenamer.IsExtra(path)) return 10;
            return FileRenamer.IsSoftwarePlatform(platform) && MediaScannerService.StartsAGame(path, platform!) ? 6 : 8;
        }

        // An installer's data: setup-fitgirl-01.bin, GOG's setup_game-1.bin
        private static bool IsInstallerPart(string path) =>
            path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) && FileRenamer.IsInstallerName(Path.GetFileName(path));

        // The pick is an installer to run: a setup.exe no program outranked, with its parts beside it or on its own, or an .msi
        private static bool IsInstallerPick(string pick, Platform? platform, IReadOnlyCollection<string> landed) => Rank(pick, platform, landed) is 3 or 5 or 7;

        private static string PickPrimary(IReadOnlyCollection<string> landed, string importFolder, Platform? platform) =>
            landed.OrderBy(p => Rank(p, platform, landed))
                  .ThenBy(p => Path.GetRelativePath(importFolder, p).Count(c => c == Path.DirectorySeparatorChar))
                  .ThenBy(DiscNumber)
                  .ThenByDescending(SizeOf)
                  .ThenBy(p => p, StringComparer.Ordinal)
                  .First();

        private static int DiscNumber(string path)
        {
            var m = Regex.Match(FileRenamer.DiscToken(Path.GetFileName(path)) ?? "", @"\d+");
            return m.Success && int.TryParse(m.Value, out var n) ? n : 0;
        }

        private static long SizeOf(string path)
        {
            try { return new FileInfo(path).Length; }
            catch (Exception) { return 0; }
        }

        // The source itself, a hardlink or a byte-identical copy of it is already there and is left alone.
        private static ImportTarget CheckTarget(string dest, string sourceFile)
        {
            if (!File.Exists(dest)) return ImportTarget.Free;
            // Exact match only: on a case-sensitive disk "game.gba" is another file, the content check below decides.
            if (Path.GetFullPath(dest) == Path.GetFullPath(sourceFile)) return ImportTarget.AlreadyThere;
            try
            {
                using (var a = File.OpenRead(dest))
                using (var b = File.OpenRead(sourceFile))
                {
                    if (a.Length != b.Length) return ImportTarget.Taken;
                    var bufA = new byte[81920];
                    var bufB = new byte[81920];
                    int read;
                    while ((read = a.ReadAtLeast(bufA, bufA.Length, throwOnEndOfStream: false)) > 0)
                    {
                        b.ReadExactly(bufB, 0, read);
                        if (!bufA.AsSpan(0, read).SequenceEqual(bufB.AsSpan(0, read))) return ImportTarget.Taken;
                    }
                }
                // A symlink to the source is replaced, the source may be deleted after the import. Any other link stays.
                return RetroArr.Core.IO.FileMoverService.LinksTo(dest, sourceFile) ? ImportTarget.Free : ImportTarget.AlreadyThere;
            }
            catch (Exception ex)
            {
                _logger.Warn($"[PostDownload] Could not compare {sourceFile} with existing {dest}: {ex.Message}");
                return ImportTarget.Taken;
            }
        }

        // For a descriptor written with new references: the same bytes are already there, or the name is taken
        private static ImportTarget ContentTarget(string dest, byte[] content)
        {
            if (!File.Exists(dest)) return ImportTarget.Free;
            try { return File.ReadAllBytes(dest).AsSpan().SequenceEqual(content) ? ImportTarget.AlreadyThere : ImportTarget.Taken; }
            catch (Exception ex)
            {
                _logger.Warn($"[PostDownload] Could not read existing {dest}: {ex.Message}");
                return ImportTarget.Taken;
            }
        }

        private static bool WriteNew(string dest, byte[] content, out string? reason)
        {
            reason = null;
            FileStream stream;
            try { stream = new FileStream(dest, FileMode.CreateNew, FileAccess.Write); }
            catch (Exception ex)
            {
                reason = $"Could not create {dest}: {ex.Message}";
                return false;
            }
            try
            {
                using (stream) stream.Write(content);
                return true;
            }
            catch (Exception ex)
            {
                reason = $"Could not write {dest}: {ex.Message}";
                try { File.Delete(dest); } catch { }
                return false;
            }
        }

        // A client that completes into the library, a platform folder or the game folder itself would have
        // its folder imported onto itself and then deleted.
        private static bool OverlapsLibrary(string downloadFolder, string importFolder, MediaSettings settings)
        {
            var dl = FullDir(downloadFolder);
            if (IsUnder(FullDir(importFolder), dl)) return true;
            foreach (var root in new[] { settings.FolderPath, settings.DestinationPath })
            {
                if (string.IsNullOrEmpty(root) || !Path.IsPathRooted(root)) continue;
                var r = FullDir(root);
                if (string.Equals(r, dl, StringComparison.OrdinalIgnoreCase) || IsUnder(r, dl)) return true;
            }
            return false;
        }

        internal static string FullDir(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

        // A library root or a platform folder in one: as a game's path, the content check can't tell anything from it
        private static bool IsLibraryFolder(string path, IReadOnlyList<string> roots)
        {
            var full = FullDir(path);
            var parent = Path.GetDirectoryName(full);
            return roots.Any(r => string.Equals(r, full, StringComparison.OrdinalIgnoreCase))
                || (parent != null && roots.Any(r => string.Equals(r, parent, StringComparison.OrdinalIgnoreCase))
                    && PlatformDefinitions.AllPlatforms.Any(p => p.MatchesFolderName(Path.GetFileName(full))));
        }

        // Only a pattern with {Title} gives each game a folder of its own
        internal static bool TitledPattern(MediaSettings settings) =>
            settings.UseDestinationPattern && settings.DestinationPathPattern?.Contains("{Title}", StringComparison.Ordinal) == true;

        internal static bool IsUnder(string path, string folder)
        {
            var prefix = Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar;
            return path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private static void CleanUpSource(string source, bool isDirectory, string importFolder, List<ImportEntry> done, HashSet<string>? keep, string[] files)
        {
            if (!isDirectory)
            {
                if (!SamePath(source, done[0].Dest)) DeleteSource(source, keep);
                return;
            }
            var dl = FullDir(source);
            var folder = FullDir(importFolder);
            if (keep != null || !(string.Equals(dl, folder, StringComparison.OrdinalIgnoreCase) || IsUnder(dl, folder)))
            {
                DeleteSource(source, keep, files);
            }
            else if (IsUnder(dl, folder))
            {
                _logger.Info($"[PostDownload] Download folder lies inside the game folder, leaving it in place: {source}");
            }
            else
            {
                // The download folder is the game folder: only the old names go
                foreach (var entry in done.Where(e => !SamePath(e.Source, e.Dest))) DeleteSource(entry.Source, null);
            }
        }

        // A file imported where it lies is the library's now: the cleanup of extracted files leaves it
        private static void KeepImported(HashSet<string>? extracted, IEnumerable<string> landed)
        {
            if (extracted == null) return;
            var paths = landed.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            extracted.RemoveWhere(x => paths.Contains(Path.GetFullPath(x)));
        }

        internal static bool SamePath(string a, string b) =>
            string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

        private static readonly string[] TorrentClients = { "qBittorrent", "Transmission", "Deluge" };

        private bool IsTorrentDownload(DownloadStatus download)
        {
            var implementation = _configService.LoadDownloadClients().FirstOrDefault(c => c.Id == download.ClientId)?.Implementation;
            return IsTorrentClient(implementation);
        }

        internal static bool IsTorrentClient(string? implementation) => TorrentClients.Contains(implementation, StringComparer.OrdinalIgnoreCase);

        // Moves nothing if any file would land on something that isn't ours (only files an earlier
        // archive of the same run put there may be replaced). 'extracted' collects the files and folders it creates.
        private static int MergeExtracted(string staging, string path, HashSet<string> extracted)
        {
            var moves = Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories)
                .Select(file => (File: file, Dest: Path.Combine(path, Path.GetRelativePath(staging, file))))
                .ToList();
            var clashes = moves.Count(m => Directory.Exists(m.Dest) || (File.Exists(m.Dest) && !extracted.Contains(m.Dest)) || ParentIsFile(m.Dest, path));
            if (clashes > 0) return clashes;

            foreach (var (file, dest) in moves)
            {
                CreateFolder(Path.GetDirectoryName(dest)!, extracted);
                // throws instead of replacing a file that showed up since the check
                File.Move(file, dest, overwrite: extracted.Contains(dest));
                extracted.Add(dest);
            }
            return 0;
        }

        private static bool ParentIsFile(string dest, string path)
        {
            // GetDirectoryName normalises separators, so compare against the download folder the same way
            var root = Path.GetDirectoryName(Path.Combine(path, "x"))!;
            for (var dir = Path.GetDirectoryName(dest); dir != null && dir.Length > root.Length; dir = Path.GetDirectoryName(dir))
            {
                if (File.Exists(dir)) return true;
            }
            return false;
        }

        // Creates the folder and notes the ones that weren't there yet. A file in the way isn't one of them, it stays.
        private static void CreateFolder(string folder, ICollection<string> created)
        {
            for (var dir = folder; dir != null && !Directory.Exists(dir); dir = Path.GetDirectoryName(dir))
            {
                if (!File.Exists(dir)) created.Add(dir);
            }
            Directory.CreateDirectory(folder);
        }

        // Files and folders a run created. A folder only goes once it is empty.
        private static void RemoveCreated(IEnumerable<string> created)
        {
            // deepest first, so a folder is empty once its files are gone
            foreach (var entry in created.OrderByDescending(e => e.Count(c => c == '/' || c == '\\')).ThenByDescending(e => e.Length))
            {
                try
                {
                    if (File.Exists(entry)) File.Delete(entry);
                    else if (Directory.Exists(entry) && !Directory.EnumerateFileSystemEntries(entry).Any()) Directory.Delete(entry);
                }
                catch (Exception ex) { _logger.Warn($"[PostDownload] Could not remove {entry}: {ex.Message}"); }
            }
        }

        // Left behind if RetroArr stopped mid-extraction. Only names RetroArr generates, never a folder the torrent ships.
        private static void RemoveStaleStaging(string path)
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(path, ExtractStagingPrefix + "*").ToList())
                {
                    var suffix = Path.GetFileName(dir).Substring(ExtractStagingPrefix.Length);
                    if (suffix.Length != 32 || !suffix.All(Uri.IsHexDigit)) continue;
                    Directory.Delete(dir, true);
                }
            }
            catch (Exception ex)
            {
                _logger.Warn($"[PostDownload] Could not remove leftover extraction folder in {path}: {ex.Message}");
            }
        }

        private static string[] GetImportFiles(string path, HashSet<string>? keep)
        {
            var files = Directory.GetFiles(path, "*.*", SearchOption.AllDirectories);
            return keep == null ? files : files.Where(f => !keep.Contains(f)).ToArray();
        }

        // files: what the import read of a folder. Anything else that is in it by now came from another download and stays.
        private static void DeleteSource(string? path, HashSet<string>? keep, string[]? files = null)
        {
            if (keep != null)
            {
                _logger.Info($"[PostDownload] Leaving source in place, the torrent client still seeds from it: {path}");
                return;
            }
            if (PathGuard.IsCriticalPath(path))
            {
                _logger.Info($"[PostDownload] BLOCKED: Refusing to delete critical path: {path}");
                return;
            }
            try
            {
                _logger.Info($"[PostDownload] Cleaning up source: {path}");
                if (Directory.Exists(path)) DeleteImported(path, files?.ToHashSet() ?? new HashSet<string>());
                else File.Delete(path!);
            }
            catch (Exception ex)
            {
                _logger.Warn($"[PostDownload] Warning: Could not delete source {path}: {ex.Message}");
            }
        }

        private static void DeleteImported(string folder, HashSet<string> files)
        {
            foreach (var file in Directory.GetFiles(folder).Where(files.Contains)) File.Delete(file);
            foreach (var sub in Directory.GetDirectories(folder))
            {
                // A link goes, the folder it points to stays
                if (new DirectoryInfo(sub).LinkTarget != null) Directory.Delete(sub);
                else DeleteImported(sub, files);
            }
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
    }
}
