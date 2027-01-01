using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using RetroArr.Core.Configuration;
using RetroArr.Core.Download;
using RetroArr.Core.IO;
using RetroArr.Core.Rename;

namespace RetroArr.Core.Games
{
    public class LibraryResortService
    {
        private static readonly NLog.Logger _logger = NLog.LogManager.GetLogger(Logging.AppLoggerService.LibraryOverview);
        private readonly IGameRepository _gameRepository;
        private readonly ConfigurationService _configService;
        private readonly object _lock = new();
        private List<StructureIssue> _lastScanResults = new();
        private List<Game> _lastScanLibrary = new();
        private OperationPlan? _activePlan;
        private ResortProgress _progress = new();
        // Here, not in the controller: each request gets a controller of its own, the cancel one too
        private CancellationTokenSource? _applyCts;
        private int _scans;
        private bool _scanned;
        private int _renames;
        private readonly string _planPersistDir;

        public LibraryResortService(IGameRepository gameRepository, ConfigurationService configService)
        {
            _gameRepository = gameRepository;
            _configService = configService;
            _planPersistDir = Path.Combine(configService.GetConfigDirectory(), "resort");
            Directory.CreateDirectory(_planPersistDir);
            TryLoadPendingPlan();
        }

        public IReadOnlyList<StructureIssue> LastScanResults
        {
            get { lock (_lock) { return _lastScanResults.ToList(); } }
        }

        // A reassigned game's issues are gone from the list the page restores, as from the page
        public void Forget(int gameId)
        {
            lock (_lock) { _lastScanResults = _lastScanResults.Where(i => i.GameId != gameId).ToList(); }
        }

        public OperationPlan? ActivePlan
        {
            get { lock (_lock) { return _activePlan; } }
        }

        public ResortProgress Progress
        {
            get { lock (_lock) { return _progress; } }
        }

        // A scan of the library goes: the Resort page opened meanwhile waits for it rather than start another
        public bool Scanning => Volatile.Read(ref _scans) > 0;

        // The last scan results are of the library, not only of games whose rename was previewed since the start
        public bool Scanned
        {
            get { lock (_lock) { return _scanned; } }
        }

        public void Cancel()
        {
            lock (_lock) { _applyCts?.Cancel(); }
        }

        // ── BATCH PLATFORM FIX ────────────────────────────────────────────

        public async Task<List<(int GameId, string Title, int OldPlatformId, int NewPlatformId, string NewPlatformName)>> FixPlatformAssignmentsAsync()
        {
            var settings = _configService.LoadMediaSettings();
            var libraryRoot = ResolveLibraryRoot(settings);
            if (string.IsNullOrEmpty(libraryRoot) || !Directory.Exists(libraryRoot))
                return new();
            var roots = LibraryPaths.Roots(settings);

            var allGames = await _gameRepository.GetAllLightAsync();
            var byTitle = allGames.ToLookup(g => g.Title, StringComparer.OrdinalIgnoreCase);
            var allPlatforms = PlatformDefinitions.AllPlatforms;
            var fixes = new List<(int GameId, string Title, int OldPlatformId, int NewPlatformId, string NewPlatformName)>();

            foreach (var game in allGames)
            {
                if (string.IsNullOrEmpty(game.Path)) continue;

                var folderName = ExtractPlatformFolder(game.Path, MediaScannerService.RootOf(game.Path, roots));
                if (string.IsNullOrEmpty(folderName)) continue;

                var detectedPlatform = allPlatforms.FirstOrDefault(p => p.MatchesFolderName(folderName));
                if (detectedPlatform == null) continue;

                if (detectedPlatform.Id != game.PlatformId)
                {
                    // Check that changing platform won't violate the UNIQUE(Title, PlatformId) constraint
                    bool wouldCollide = byTitle[game.Title].Any(g =>
                        g.Id != game.Id &&
                        g.PlatformId == detectedPlatform.Id);
                    if (wouldCollide) continue;

                    var oldId = game.PlatformId;
                    var moved = false;
                    try
                    {
                        // Decided again on the row as stored now; nothing else of it is written
                        await _gameRepository.UpdateFieldsAsync(game.Id, g =>
                        {
                            var folder = string.IsNullOrEmpty(g.Path) ? null : ExtractPlatformFolder(g.Path, MediaScannerService.RootOf(g.Path, roots));
                            if (g.PlatformId == detectedPlatform.Id || string.IsNullOrEmpty(folder) || !detectedPlatform.MatchesFolderName(folder)) return;
                            oldId = g.PlatformId;
                            g.PlatformId = detectedPlatform.Id;
                            moved = true;
                        });
                    }
                    catch { moved = false; }
                    if (!moved) continue;
                    game.PlatformId = detectedPlatform.Id;
                    fixes.Add((game.Id, game.Title, oldId, detectedPlatform.Id, detectedPlatform.Name));
                }
            }

            return fixes;
        }

        // ── SCAN ────────────────────────────────────────────────────────

        public async Task<List<StructureIssue>> ScanAsync(ResortScanRequest? request = null)
        {
            if (request?.GameId != null) return await Scan(request);
            Interlocked.Increment(ref _scans);
            try { return await Scan(request); }
            finally { Interlocked.Decrement(ref _scans); }
        }

        private async Task<List<StructureIssue>> Scan(ResortScanRequest? request)
        {
            var settings = _configService.LoadMediaSettings();
            var libraryRoot = ResolveLibraryRoot(settings);
            if (string.IsNullOrEmpty(libraryRoot) || !Directory.Exists(libraryRoot))
            {
                return new List<StructureIssue>();
            }
            var roots = LibraryPaths.Roots(settings);

            var allGames = await _gameRepository.GetAllLightAsync();
            var library = allGames;
            var byTitle = library.ToLookup(g => g.Title, StringComparer.OrdinalIgnoreCase);
            var issues = new List<StructureIssue>();

            // Filter by request
            if (request?.GameId.HasValue == true)
            {
                allGames = allGames.Where(g => g.Id == request.GameId.Value).ToList();
            }
            if (request?.PlatformId.HasValue == true)
            {
                allGames = allGames.Where(g => g.PlatformId == request.PlatformId.Value).ToList();
            }

            var allPlatforms = PlatformDefinitions.AllPlatforms;

            foreach (var game in allGames)
            {
                var platform = allPlatforms.FirstOrDefault(p => p.Id == game.PlatformId);
                if (platform == null) continue;

                var expectedPath = ComputeExpectedGamePath(settings, libraryRoot, platform, game, byTitle);

                // D7: Missing game folder
                if (!string.IsNullOrEmpty(game.Path) && !Directory.Exists(game.Path) && !File.Exists(game.Path))
                {
                    issues.Add(new StructureIssue
                    {
                        GameId = game.Id,
                        GameTitle = game.Title,
                        PlatformId = game.PlatformId,
                        PlatformName = platform.Name,
                        IssueType = IssueType.MissingGameFolder,
                        RuleFailed = "R5",
                        Description = $"Game path no longer exists on disk.",
                        CurrentPath = game.Path,
                        ExpectedPath = expectedPath,
                        CurrentFolder = ExtractPlatformFolder(game.Path, libraryRoot),
                        ProposedAction = OperationType.UpdateDbPath
                    });
                    continue;
                }

                if (string.IsNullOrEmpty(game.Path)) continue;

                // Sorted within the root it lies in; a game outside every root stays where it is
                var gameRoot = MediaScannerService.RootOf(game.Path, roots);
                if (gameRoot.Length == 0) continue;
                // A library that is the platform folder itself (/media/ps3) has its games right below it
                if (platform.MatchesFolderName(Path.GetFileName(gameRoot)) && !platform.MatchesFolderName(ExtractPlatformFolder(game.Path, gameRoot)))
                    gameRoot = Path.GetDirectoryName(gameRoot)!;
                expectedPath = ComputeExpectedGamePath(settings, gameRoot, platform, game, byTitle);

                var currentPath = NormalizePath(game.Path);
                bool isFileMode = File.Exists(game.Path);

                var expectedPlatformFolder = platform.GetEffectiveFolderName(settings.FolderNamingMode);
                var platformDir = NormalizePath(Path.Combine(gameRoot, expectedPlatformFolder));

                // Guard: if game.Path IS the platform directory itself, it's bad data
                if (currentPath.Equals(platformDir, PathComparison))
                {
                    issues.Add(new StructureIssue
                    {
                        GameId = game.Id,
                        GameTitle = game.Title,
                        PlatformId = game.PlatformId,
                        PlatformName = platform.Name,
                        IssueType = IssueType.DbPathMismatch,
                        RuleFailed = "R5",
                        Description = $"Game path points to the platform directory itself, not a specific game.",
                        CurrentPath = game.Path,
                        ExpectedPath = expectedPath,
                        CurrentFolder = expectedPlatformFolder,
                        ProposedAction = OperationType.UpdateDbPath
                    });
                    continue;
                }

                // Entries of older versions: a README, images/ or the folder of shortcuts is never moved or renamed
                if (MediaScannerService.IsNoGame(currentPath, !isFileMode, platform)
                    || Path.GetFileName(currentPath).Equals("shortcuts", StringComparison.OrdinalIgnoreCase)) continue;

                // For file-mode games (single ROM files), the expected path keeps
                // the original filename - ROM names carry region/revision metadata
                // that must not be stripped. Only the platform folder is checked.
                string effectiveExpected;
                if (isFileMode)
                {
                    var originalFileName = Path.GetFileName(game.Path);
                    effectiveExpected = Path.Combine(gameRoot, expectedPlatformFolder, originalFileName);
                }
                else
                {
                    // For folder-mode games with container extensions (.ps3 etc.),
                    // preserve the container extension in the expected path.
                    var currentFolderName = Path.GetFileName(currentPath.TrimEnd(Path.DirectorySeparatorChar));
                    var containerExt = Path.GetExtension(currentFolderName);
                    if (TitleCleanerService.IsContainerExtension(containerExt))
                    {
                        var expectedTitle = Path.GetFileName(NormalizePath(expectedPath).TrimEnd(Path.DirectorySeparatorChar));
                        // Strip trailing platform suffix that matches the container ext
                        // e.g. title "Game ps3" + ext ".ps3" → "Game.ps3" (not "Game ps3.ps3")
                        var platformSuffix = " " + containerExt.TrimStart('.');
                        if (expectedTitle.EndsWith(platformSuffix, StringComparison.OrdinalIgnoreCase))
                        {
                            expectedTitle = expectedTitle.Substring(0, expectedTitle.Length - platformSuffix.Length);
                        }
                        effectiveExpected = Path.Combine(gameRoot, expectedPlatformFolder, expectedTitle + containerExt);
                    }
                    else
                    {
                        effectiveExpected = expectedPath;
                    }
                }

                // Without a destination pattern the expected folder is the destination itself, which is another root
                if (!WithinOneRoot(game.Path, effectiveExpected, roots)) continue;
                // Without {Title} in the pattern it is a folder of many games, no game folder can be renamed to it
                if (!isFileMode && (MediaScannerService.SamePath(effectiveExpected, gameRoot) || MediaScannerService.SamePath(effectiveExpected, platformDir))) continue;

                var normalizedExpected = NormalizePath(effectiveExpected);

                // D5: DB path mismatch - game exists on disk but path differs from expected
                if (!currentPath.Equals(normalizedExpected, PathComparison) && !InSteamLibrary(currentPath))
                {
                    // Determine sub-type: wrong platform folder (D1/D8) vs wrong game name (D2)
                    var currentPlatformFolder = ExtractPlatformFolder(currentPath, gameRoot);

                    if (!string.IsNullOrEmpty(currentPlatformFolder) &&
                        !currentPlatformFolder.Equals(expectedPlatformFolder, StringComparison.OrdinalIgnoreCase))
                    {
                        // Check if the current folder is a recognized platform folder
                        // (any platform, not just the one in the DB). If it is, the game
                        // was intentionally placed there - multi-platform titles often
                        // exist on disk under a different platform than their DB entry.
                        bool currentFolderIsKnownPlatform = allPlatforms.Any(p => p.MatchesFolderName(currentPlatformFolder));

                        if (currentFolderIsKnownPlatform)
                        {
                            // The game is in a valid platform folder that differs from
                            // its DB PlatformId. This is a DB metadata mismatch, not a
                            // filesystem problem. D8 only applies when the SAME platform
                            // has a different naming convention for the active mode.
                            bool isCompatMismatch = platform.MatchesFolderName(currentPlatformFolder);

                            if (isCompatMismatch)
                            {
                                issues.Add(new StructureIssue
                                {
                                    GameId = game.Id,
                                    GameTitle = game.Title,
                                    PlatformId = game.PlatformId,
                                    PlatformName = platform.Name,
                                    IssueType = IssueType.CompatibilityModeMismatch,
                                    RuleFailed = "R1",
                                    Description = $"Platform folder '{currentPlatformFolder}' doesn't match current mode '{settings.FolderNamingMode}' (expected '{expectedPlatformFolder}').",
                                    CurrentPath = game.Path,
                                    ExpectedPath = effectiveExpected,
                                    CurrentFolder = currentPlatformFolder,
                                    ProposedAction = isFileMode ? OperationType.MoveFile : OperationType.MoveGameFolder
                                });
                            }
                            // else: game is in a different but valid platform folder
                            // (e.g. DB says Steam but file is in xbox360/) - skip,
                            // the filesystem placement is intentional.
                        }
                        else
                        {
                            // Current folder is NOT any known platform (e.g. typo like
                            // "xbox36" or "nintendoswitch"). Flag as wrong platform.
                            issues.Add(new StructureIssue
                            {
                                GameId = game.Id,
                                GameTitle = game.Title,
                                PlatformId = game.PlatformId,
                                PlatformName = platform.Name,
                                IssueType = IssueType.WrongPlatformFolder,
                                RuleFailed = "R1",
                                Description = $"Game is under '{currentPlatformFolder}' which is not a recognized platform folder.",
                                CurrentPath = game.Path,
                                ExpectedPath = effectiveExpected,
                                CurrentFolder = currentPlatformFolder,
                                ProposedAction = isFileMode ? OperationType.MoveFile : OperationType.MoveGameFolder
                            });
                        }
                    }
                    else if (!isFileMode && !InContainer(currentPath, gameRoot))
                    {
                        // D2: Wrong game folder name - only for folder-mode games.
                        // File-mode games (ROMs) keep their original filenames because
                        // they contain region, revision, and format metadata.
                        // Either stays in a container of its platform folder ("gog/downloads").
                        var currentGameFolder = Path.GetFileName(currentPath.TrimEnd(Path.DirectorySeparatorChar));
                        var expectedGameFolder = Path.GetFileName(normalizedExpected.TrimEnd(Path.DirectorySeparatorChar));

                        // For container-format folders (.ps3 etc.), compare base names
                        // without the container extension. The extension is emulator-required.
                        var currentBase = currentGameFolder;
                        var expectedBase = expectedGameFolder;
                        var currentContainerExt = Path.GetExtension(currentGameFolder);
                        if (TitleCleanerService.IsContainerExtension(currentContainerExt))
                        {
                            currentBase = Path.GetFileNameWithoutExtension(currentGameFolder);
                        }
                        var expectedContainerExt = Path.GetExtension(expectedGameFolder);
                        if (TitleCleanerService.IsContainerExtension(expectedContainerExt))
                        {
                            expectedBase = Path.GetFileNameWithoutExtension(expectedGameFolder);
                            // Also strip trailing platform suffix from expected base
                            // e.g. "Game ps3" → "Game" when container is .ps3
                            var extName = expectedContainerExt.TrimStart('.');
                            if (expectedBase.EndsWith(" " + extName, StringComparison.OrdinalIgnoreCase))
                            {
                                expectedBase = expectedBase.Substring(0, expectedBase.Length - extName.Length - 1);
                            }
                        }

                        if (!currentBase.Equals(expectedBase, PathComparison))
                        {
                            issues.Add(new StructureIssue
                            {
                                GameId = game.Id,
                                GameTitle = game.Title,
                                PlatformId = game.PlatformId,
                                PlatformName = platform.Name,
                                IssueType = IssueType.WrongGameFolderName,
                                RuleFailed = "R2",
                                Description = $"Game folder '{currentGameFolder}' doesn't match expected name '{expectedGameFolder}'.",
                                CurrentPath = game.Path,
                                ExpectedPath = effectiveExpected,
                                CurrentFolder = ExtractPlatformFolder(currentPath, gameRoot),
                                ProposedAction = OperationType.RenameGameFolder
                            });
                        }
                    }
                }
            }

            // D6: Orphaned files - scan library folders for items not linked to any game.
            // Skipped when the caller is asking about a single game (rename preview etc.).
            // Orphans are platform-wide noise that has nothing to do with the active game.
            if (request?.GameId.HasValue != true)
            {
                // Of every platform: a game may lie in another platform's folder
                var places = Places(library);
                var mainsIn = places.Paths.Distinct(PathComparer).ToLookup(p => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(p)), PathComparer);
                // "snes" is Super Nintendo's folder and Super Famicom's RetroBat one: read once
                var looked = new HashSet<string>(PathComparer);

                foreach (var root in roots)
                foreach (var platformDef in allPlatforms)
                {
                    var effectiveFolder = platformDef.GetEffectiveFolderName(settings.FolderNamingMode);
                    if (!Directory.Exists(Path.Combine(root, effectiveFolder))) continue;

                    foreach (var name in GetAllFolderNames(platformDef).Prepend(effectiveFolder))
                    {
                        var platformDir = Path.Combine(root, name);
                        if (Directory.Exists(platformDir))
                            CheckOrphansInDir(platformDir, platformDef, places, mainsIn, looked, issues, request);
                    }
                }

                // The games need the BIOS files beside them and in their platform folder, which stay behind when they move
                var left = new HashSet<string>(PathComparer);
                var moves = issues.Where(i => i.ProposedAction is OperationType.MoveFile or OperationType.MoveGameFolder).ToList();
                var moving = moves.Select(i => i.GameId).ToHashSet();
                foreach (var moved in moves)
                foreach (var dir in new[] { Path.GetDirectoryName(NormalizePath(moved.CurrentPath))!, Path.Combine(MediaScannerService.RootOf(moved.CurrentPath, roots), moved.CurrentFolder) })
                    CheckOrphansInDir(dir, allPlatforms.First(p => p.Id == moved.PlatformId), places, mainsIn, left, issues, request, moving);

                // The games of a platform folder of another naming mode may have moved before
                var current = allPlatforms.Select(p => p.GetEffectiveFolderName(settings.FolderNamingMode)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var dir in roots.Where(Directory.Exists).SelectMany(r => Directory.EnumerateDirectories(r, "*", new EnumerationOptions())))
                foreach (var platformDef in allPlatforms.Where(p => !current.Contains(Path.GetFileName(dir)) && p.MatchesFolderName(Path.GetFileName(dir))))
                    CheckOrphansInDir(dir, platformDef, places, mainsIn, left, issues, request, moving);

                CheckSupplementaryFolders(settings, roots, library, places, byTitle, issues, request);
            }

            lock (_lock)
            {
                // A scan of one game (the rename on its page) keeps the issues the Resort page shows of the others, and
                // its misplaced updates, which it doesn't look for
                _lastScanResults = request?.GameId is int gameId
                    ? _lastScanResults.Where(i => i.GameId != gameId || i.IssueType == IssueType.MisplacedPatchOrDlc).Concat(issues).ToList()
                    : issues;
                _scanned |= request?.GameId == null;
                _lastScanLibrary = library;
            }

            return issues;
        }

        // ── PREVIEW ─────────────────────────────────────────────────────

        public OperationPlan GeneratePreview(List<string> issueIds, ConflictResolution defaultResolution)
        {
            List<Game> library;
            lock (_lock)
            {
                library = _lastScanLibrary;
            }
            return GeneratePreview(Selected(issueIds), defaultResolution, library, _configService.LoadMediaSettings());
        }

        private List<StructureIssue> Selected(List<string> issueIds)
        {
            var wanted = issueIds.ToHashSet();
            lock (_lock)
            {
                return _lastScanResults.Where(i => wanted.Contains(i.Id)).ToList();
            }
        }

        private static OperationPlan GeneratePreview(List<StructureIssue> selectedIssues, ConflictResolution defaultResolution, List<Game> library, MediaSettings settings)
        {
            var plan = new OperationPlan();
            var roots = LibraryPaths.Roots(settings);
            ILookup<string, Game>? byTitle = null;
            var planned = new HashSet<string>(PathComparer);
            var ownersByFolder = new Dictionary<string, Dictionary<string, HashSet<int>>>(PathComparer);
            // Each folder is read once for the file sets of everything in it
            var listings = new Dictionary<string, ILookup<string, string>>(StringComparer.Ordinal);
            (string[] Paths, Game[] Games)? places = null;
            Dictionary<int, Game>? byId = null;

            // Updates and DLC go first, into the folder their game has now: when that is moved or renamed after, they go along
            foreach (var issue in selectedIssues.OrderBy(i => i.ProposedAction != OperationType.MoveSupplementaryFile))
            {
                var effectiveType = issue.ProposedAction;
                var companionFiles = new List<string>();
                string? refused = null;

                // The page and a resume bring back issues of an earlier scan: one whose game has since moved, changed
                // platform, or whose missing path is back is not applied as the scan saw it
                byId ??= library.ToDictionary(g => g.Id);
                if (effectiveType == OperationType.MoveSupplementaryFile)
                {
                    places ??= Places(library);
                    byTitle ??= library.ToLookup(g => g.Title, StringComparer.OrdinalIgnoreCase);
                    if (!byId.TryGetValue(issue.GameId ?? 0, out var owner) || owner.PlatformId != issue.PlatformId
                        || !MediaScannerService.SamePath(SupplementaryTarget(settings, roots, owner, issue.CurrentPath, byTitle, places.Value),
                            Path.GetDirectoryName(Path.GetDirectoryName(issue.ExpectedPath))))
                        refused = "The game changed since the scan. Scan again.";
                    else if (EntryIn(places.Value, issue.CurrentPath, null) is { } entry)
                        refused = $"Refused: {entry.Title} is this file.";
                }
                else if (issue.GameId is int gameId && (!byId.TryGetValue(gameId, out var game)
                    // already done (an interrupted run stores its plan every 2 s): the idempotency check below takes it
                    || !(MediaScannerService.SamePath(game.Path, issue.CurrentPath) || (MediaScannerService.SamePath(game.Path, issue.ExpectedPath)
                        && !Directory.Exists(issue.CurrentPath) && !File.Exists(issue.CurrentPath)))
                    || (issue.PlatformId != 0 && game.PlatformId != issue.PlatformId)
                    || (issue.IssueType == IssueType.MissingGameFolder && (Directory.Exists(issue.CurrentPath) || File.Exists(issue.CurrentPath)))))
                {
                    refused = "The game changed since the scan. Scan again.";
                }
                else if (effectiveType == OperationType.MoveFile && File.Exists(issue.CurrentPath))
                {
                    // A set with a file another entry takes along (the bin of a leftover entry's cue) stays as it is:
                    // moved without that file, the rest would miss it
                    var folder = Path.GetDirectoryName(Path.GetFullPath(issue.CurrentPath))!;
                    if (!ownersByFolder.TryGetValue(folder, out var owners))
                        ownersByFolder[folder] = owners = FileOwners(library, folder, listings);
                    bool TakenByOthers(string file) => owners.TryGetValue(Path.GetFullPath(file), out var ids) && ids.Any(id => id != issue.GameId);

                    var set = FileSetResolver.Resolve(issue.CurrentPath, listings).CompanionFiles;
                    var taken = new[] { issue.CurrentPath }.Concat(set).FirstOrDefault(TakenByOthers);
                    if (taken != null)
                    {
                        refused = $"Refused: {Path.GetFileName(taken)} belongs to another library entry too.";
                    }
                    else
                    {
                        companionFiles = set;
                        if (companionFiles.Count > 0) effectiveType = OperationType.MoveFileSet;
                    }
                }
                else if (effectiveType is OperationType.MoveGameFolder or OperationType.RenameGameFolder && Directory.Exists(issue.CurrentPath))
                {
                    // A folder another entry lies in too ("snes/Collection") stays: moved, that entry would go missing
                    places ??= Places(library);
                    var other = EntryIn(places.Value, issue.CurrentPath, g => g.Id == issue.GameId);
                    if (other != null)
                        refused = $"Refused: {other.Title} lies in this folder too.";
                }

                var op = new StructureOperation
                {
                    IssueId = issue.Id,
                    Type = effectiveType,
                    SourcePath = issue.CurrentPath,
                    TargetPath = issue.ExpectedPath,
                    GameId = issue.GameId,
                    PlatformId = issue.PlatformId,
                    IssueType = issue.IssueType.ToString(),
                    CompanionFiles = companionFiles
                };
                if (refused != null)
                {
                    op.Status = OperationStatus.Failed;
                    op.ErrorMessage = refused;
                }

                // Conflict detection: a target that differs only in case is checked when it is applied
                if (!string.IsNullOrEmpty(op.TargetPath) && !string.Equals(op.SourcePath, op.TargetPath, StringComparison.OrdinalIgnoreCase))
                {
                    // Two folders may hold an "update.nsp" for the same game
                    bool targetExists = Directory.Exists(op.TargetPath) || File.Exists(op.TargetPath)
                        || (op.Type == OperationType.MoveSupplementaryFile && !planned.Add(op.TargetPath));
                    if (targetExists)
                    {
                        op.Conflict = defaultResolution;
                        if (defaultResolution == ConflictResolution.RenameSuffix)
                        {
                            op.TargetPath = FindAvailablePath(op.TargetPath);
                        }
                    }
                }

                plan.Operations.Add(op);
            }

            return plan;
        }

        // ── APPLY ───────────────────────────────────────────────────────

        public Task<OperationPlan> ApplyAsync(
            List<string> issueIds,
            ConflictResolution defaultResolution,
            CancellationToken ct = default)
        {
            return RunAsync(Selected(issueIds), defaultResolution, ct);
        }

        // What an interrupted run left, from its plan: after a restart the scan it came from is gone. Each operation is
        // previewed again against the library as it is now, as the run would have done.
        public async Task<OperationPlan?> ResumeAsync()
        {
            List<StructureIssue> left;
            lock (_lock)
            {
                if (_activePlan == null || _activePlan.IsComplete) return null;
                if (_progress.IsRunning) throw new InvalidOperationException("A resort is already running.");
                left = _activePlan.Operations.Where(o => o.Status == OperationStatus.Pending).Select(o => new StructureIssue
                {
                    Id = o.IssueId,
                    GameId = o.GameId,
                    PlatformId = o.PlatformId,
                    IssueType = Enum.TryParse(o.IssueType, out IssueType type) ? type : default,
                    CurrentPath = o.SourcePath,
                    ExpectedPath = o.TargetPath,
                    ProposedAction = o.Type == OperationType.MoveFileSet ? OperationType.MoveFile : o.Type
                }).ToList();
            }
            return await RunAsync(left, ConflictResolution.Skip, default);
        }

        private async Task<OperationPlan> RunAsync(List<StructureIssue> issues, ConflictResolution defaultResolution, CancellationToken ct)
        {
            var plan = GeneratePreview(issues, defaultResolution, await _gameRepository.GetAllLightAsync(), _configService.LoadMediaSettings());
            OperationPlan? interrupted;

            lock (_lock)
            {
                // A second run would move the same folders and write over this one's plan
                if (_progress.IsRunning) throw new InvalidOperationException("A resort is already running.");
                if (_renames > 0) throw new InvalidOperationException("Files of a game are being renamed. Try again in a moment.");
                // What an interrupted run did and left goes to the history, not lost under this plan
                interrupted = _activePlan is { IsComplete: false } ? _activePlan : null;
                _activePlan = plan;
                _progress = new ResortProgress
                {
                    IsRunning = true,
                    Total = plan.TotalCount
                };
                _applyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                ct = _applyCts.Token;
            }

            try
            {
                if (interrupted != null) ArchivePlan(interrupted);
                PersistPlan(plan);
                // The whole plan is written each time, so not after every one of many thousand operations
                var persisted = Stopwatch.StartNew();

                var bulkSettings = _configService.LoadMediaSettings();
                var bulkRoots = LibraryPaths.Roots(bulkSettings);
                var supplementaryRows = new Lazy<Task<ILookup<string, GameFile>>>(SupplementaryRowsAsync);
                OperationType? last = null;

                foreach (var op in plan.Operations)
                {
                    // Stored as done before a game's folder moves with what went into it: a resume would look for it at the old place
                    if (last == OperationType.MoveSupplementaryFile && op.Type != last) PersistPlan(plan);
                    last = op.Type;

                    if (ct.IsCancellationRequested)
                    {
                        op.Status = OperationStatus.Skipped;
                        op.ErrorMessage = "Cancelled by user.";
                        continue;
                    }

                    lock (_lock)
                    {
                        _progress.CurrentOperation = $"{op.Type}: {Path.GetFileName(op.SourcePath)}";
                    }

                    try
                    {
                        await ExecuteOperation(op, bulkRoots, supplementaryRows);
                    }
                    catch (Exception ex)
                    {
                        op.Status = OperationStatus.Failed;
                        op.ErrorMessage = ex.Message;
                        _logger.Error($"[Resort] Operation failed: {op.Type} {op.SourcePath} -> {ex.Message}");
                    }

                    op.CompletedAt = DateTime.UtcNow;
                    if (persisted.ElapsedMilliseconds >= 2000)
                    {
                        PersistPlan(plan);
                        persisted.Restart();
                    }

                    lock (_lock)
                    {
                        _progress.Completed++;
                        if (op.Status == OperationStatus.Failed) _progress.Failed++;
                    }
                }
            }
            finally
            {
                lock (_lock)
                {
                    _progress.IsRunning = false;
                    _progress.CurrentOperation = null;
                    _applyCts?.Dispose();
                    _applyCts = null;
                    // The Resort page restores this list: what was applied is no longer open
                    var applied = plan.Operations.Where(o => o.Status == OperationStatus.Applied).Select(o => o.IssueId).ToHashSet();
                    _lastScanResults = _lastScanResults.Where(i => !applied.Contains(i.Id)).ToList();
                }
            }

            ArchivePlan(plan);

            return plan;
        }

        // ── HISTORY ─────────────────────────────────────────────────────

        // The latest plans only: there is one for every run, each with up to an operation per game
        public List<OperationPlan> GetHistory(int limit = 20)
        {
            var historyDir = Path.Combine(_planPersistDir, "history");
            if (!Directory.Exists(historyDir)) return new List<OperationPlan>();

            var plans = new List<OperationPlan>();
            foreach (var file in Directory.GetFiles(historyDir, "*.json").OrderByDescending(f => f).Take(limit))
            {
                try
                {
                    var json = File.ReadAllText(file);
                    var plan = JsonSerializer.Deserialize<OperationPlan>(json);
                    if (plan != null) plans.Add(plan);
                }
                catch { }
            }
            return plans;
        }

        // ── PRIVATE: Execution ──────────────────────────────────────────

        private async Task ExecuteOperation(StructureOperation op, List<string> roots, Lazy<Task<ILookup<string, GameFile>>> supplementaryRows)
        {
            // Refused by the preview
            if (op.Status == OperationStatus.Failed) return;

            if (op.Type == OperationType.MoveGameFolder
                || op.Type == OperationType.RenameGameFolder
                || op.Type == OperationType.MoveFile
                || op.Type == OperationType.MoveFileSet
                || op.Type == OperationType.MoveSupplementaryFile)
            {
                if (roots.Count == 0)
                {
                    op.Status = OperationStatus.Failed;
                    op.ErrorMessage = "Library root is not configured.";
                    return;
                }
                if (!WithinOneRoot(op.SourcePath, op.TargetPath, roots))
                {
                    op.Status = OperationStatus.Failed;
                    op.ErrorMessage = "Refused: operation would leave the library root.";
                    _logger.Warn($"[Resort] Refused {op.Type}: {op.SourcePath} -> {op.TargetPath} (escape from {string.Join(", ", roots)})");
                    return;
                }
                // Planned by an older version
                if (InSteamLibrary(op.SourcePath) || (op.Type == OperationType.MoveSupplementaryFile && InSteamLibrary(op.TargetPath)))
                {
                    op.Status = OperationStatus.Failed;
                    op.ErrorMessage = "Refused: a Steam library is left as Steam keeps it.";
                    return;
                }
                // Through a link the update would leave the library
                var link = op.Type == OperationType.MoveSupplementaryFile
                    ? new[] { Path.GetDirectoryName(op.TargetPath)!, Path.GetDirectoryName(Path.GetDirectoryName(op.TargetPath))! }.FirstOrDefault(IsSymlink) : null;
                if (link != null)
                {
                    op.Status = OperationStatus.Failed;
                    op.ErrorMessage = $"Refused: {link} is a symlink or reparse point.";
                    return;
                }
                if (IsSymlink(op.SourcePath))
                {
                    op.Status = OperationStatus.Failed;
                    op.ErrorMessage = "Refused: source is a symlink or reparse point.";
                    _logger.Warn($"[Resort] Refused {op.Type} on symlinked source: {op.SourcePath}");
                    return;
                }
            }

            // Idempotency: if source is gone and target exists, it's already done
            bool sourceExists = Directory.Exists(op.SourcePath) || File.Exists(op.SourcePath);
            bool targetExists = Directory.Exists(op.TargetPath) || File.Exists(op.TargetPath);

            if (!sourceExists && targetExists)
            {
                op.Status = OperationStatus.Skipped;
                op.ErrorMessage = "Already completed (source gone, target exists).";
                // Still update DB path if needed
                if (op.Type == OperationType.MoveSupplementaryFile)
                {
                    await FollowSupplementaryFile(op, await supplementaryRows.Value);
                    RemoveEmptied(op.SourcePath, roots);
                }
                else if (op.GameId.HasValue)
                {
                    await UpdateGamePath(op.GameId.Value, op.TargetPath);
                }
                return;
            }

            if (!sourceExists && !targetExists)
            {
                op.Status = OperationStatus.Failed;
                op.ErrorMessage = "Source path does not exist.";
                return;
            }

            // Handle conflict: a target that is there is never replaced. One that differs only in case is the
            // source itself where the file system ignores case; MoveDirectory tells the two apart.
            bool caseOnly = !string.Equals(op.SourcePath, op.TargetPath, StringComparison.Ordinal)
                && string.Equals(op.SourcePath, op.TargetPath, StringComparison.OrdinalIgnoreCase);
            if (targetExists && !caseOnly)
            {
                if (op.Conflict != ConflictResolution.RenameSuffix)
                {
                    op.Status = OperationStatus.Skipped;
                    op.ErrorMessage = "Target already exists (conflict skipped).";
                    return;
                }
                op.TargetPath = FindAvailablePath(op.TargetPath);
            }

            switch (op.Type)
            {
                case OperationType.MoveGameFolder:
                case OperationType.RenameGameFolder:
                    MoveDirectory(op.SourcePath, op.TargetPath);
                    if (op.GameId.HasValue)
                    {
                        await UpdateGamePath(op.GameId.Value, op.TargetPath);
                    }
                    op.Status = OperationStatus.Applied;
                    break;

                case OperationType.MoveFile:
                case OperationType.MoveFileSet:
                    MoveFileSet(op);
                    if (op.GameId.HasValue)
                    {
                        await UpdateGamePath(op.GameId.Value, op.TargetPath);
                    }
                    op.Status = OperationStatus.Applied;
                    break;

                case OperationType.MoveSupplementaryFile:
                    await MoveSupplementaryFile(op, await supplementaryRows.Value);
                    RemoveEmptied(op.SourcePath, roots);
                    op.Status = OperationStatus.Applied;
                    break;

                case OperationType.UpdateDbPath:
                    if (op.GameId.HasValue)
                    {
                        await UpdateGamePath(op.GameId.Value, op.TargetPath);
                    }
                    op.Status = OperationStatus.Applied;
                    break;

                case OperationType.DeleteEmptyDir:
                    if (Directory.Exists(op.SourcePath) && !Directory.EnumerateFileSystemEntries(op.SourcePath).Any())
                    {
                        Directory.Delete(op.SourcePath);
                    }
                    op.Status = OperationStatus.Applied;
                    break;

                case OperationType.LinkOrphan:
                    op.Status = OperationStatus.Skipped;
                    op.ErrorMessage = "Only reported: a library scan imports what no game is linked to.";
                    break;

                default:
                    op.Status = OperationStatus.Skipped;
                    op.ErrorMessage = $"Unsupported operation type: {op.Type}";
                    break;
            }
        }

        // ── PRIVATE: Updates and DLC beside the games ───────────────────

        private static void CheckSupplementaryFolders(MediaSettings settings, IReadOnlyList<string> roots, List<Game> library,
            (string[] Paths, Game[] Games) places, ILookup<string, Game> byTitle, List<StructureIssue> issues, ResortScanRequest? request)
        {
            var matcher = new SupplementaryMatcher(library, roots);
            var looked = new HashSet<string>(PathComparer);
            // What is a link is left alone
            var entries = new EnumerationOptions { AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint };
            var below = new EnumerationOptions { AttributesToSkip = entries.AttributesToSkip, RecurseSubdirectories = true };

            foreach (var platform in SupplementaryMatcher.Platforms.Where(p => request?.PlatformId is not int id || id == p.Id))
            foreach (var platformDir in roots.SelectMany(r => GetAllFolderNames(platform).Prepend(platform.GetEffectiveFolderName(settings.FolderNamingMode)).Select(n => Path.Combine(r, n))))
            {
                if (!Directory.Exists(platformDir) || !looked.Add(platformDir) || InSteamLibrary(platformDir)) continue;
                try
                {
                    foreach (var folder in Directory.EnumerateDirectories(platformDir, "*", entries).Where(d => MediaScannerService.IsSupplementaryFolder(Path.GetFileName(d))))
                    foreach (var file in Directory.EnumerateFiles(folder, "*", below).Where(SwitchPackage.IsPackage).OrderBy(f => f, StringComparer.Ordinal))
                        // One in the folder of a game that lies in here itself is where it belongs
                        if (!LiesInGameFolder(file, folder, places.Paths)) issues.Add(SupplementaryIssue(settings, roots, platform, folder, file, matcher, places, byTitle));
                }
                catch (UnauthorizedAccessException) { }
                catch (IOException) { }
            }
        }

        private static bool LiesInGameFolder(string file, string below, string[] gamePaths)
        {
            for (var dir = Path.GetDirectoryName(file)!; dir.Length > below.Length; dir = Path.GetDirectoryName(dir)!)
                if (Array.BinarySearch(gamePaths, FullPath(dir), PathComparer) >= 0) return true;
            return false;
        }

        private static StructureIssue SupplementaryIssue(MediaSettings settings, IReadOnlyList<string> roots, Platform platform, string folder, string file,
            SupplementaryMatcher matcher, (string[] Paths, Game[] Games) places, ILookup<string, Game> byTitle)
        {
            var issue = new StructureIssue
            {
                GameTitle = Path.GetFileNameWithoutExtension(file),
                PlatformId = platform.Id,
                PlatformName = platform.Name,
                IssueType = IssueType.MisplacedPatchOrDlc,
                CurrentPath = file,
                CurrentFolder = Path.GetFileName(Path.GetDirectoryName(folder)!),
                ProposedAction = OperationType.LinkOrphan
            };
            if (EntryIn(places, file, null) is { } entry)
            {
                issue.Description = $"The library has this file as the game '{entry.Title}'. Nothing is proposed.";
                return issue;
            }

            var match = matcher.Find(file, folder, platform.Id);
            var kind = match.Type == "DLC" ? "DLC" : "Update";
            var id = match.TitleId != null ? $" Title id: {match.TitleId}." : "";
            if (match.Type == null)
                issue.Description = $"Nothing says for certain that this is an update or DLC, it may be a game. Nothing is proposed.{id}";
            else if (match.By == null)
                issue.Description = match.Games.Count == 0 ? $"{kind} of a game that was not found in the library.{id}"
                    : $"{kind} that fits several games equally well: {string.Join(", ", match.Games.Take(5).Select(g => g.Title))}. Nothing is proposed.{id}";
            else
            {
                var game = match.Games[0];
                var target = SupplementaryTarget(settings, roots, game, file, byTitle, places);
                issue.Description = $"{kind} of '{game.Title}', found by {match.By}.{id}";
                if (target == null)
                {
                    issue.Description += " The game is missing, lies in another library folder or has no folder of its own. Nothing is proposed.";
                    return issue;
                }
                issue.GameId = game.Id;
                issue.GameTitle = game.Title;
                issue.PlatformId = game.PlatformId;
                issue.PlatformName = SupplementaryMatcher.Platforms.First(p => p.Id == game.PlatformId).Name;
                issue.ExpectedPath = Path.Combine(target, match.Type == "DLC" ? "DLC" : "Patches", Path.GetFileName(file));
                issue.ProposedAction = OperationType.MoveSupplementaryFile;
                issue.Uncertain = !match.Sure;
            }
            return issue;
        }

        // The folder an import would put an update of the game in: the game's own, or the one its title gets when it is a
        // single file. Null when there is none in the file's library root that is the game's alone.
        private static string? SupplementaryTarget(MediaSettings settings, IReadOnlyList<string> roots, Game game, string file,
            ILookup<string, Game> byTitle, (string[] Paths, Game[] Games) places)
        {
            var path = FullPath(game.Path);
            if (path == null || !(Directory.Exists(path) || File.Exists(path))) return null;
            if (!Directory.Exists(path) || MediaScannerService.IsSharedFolder(NormalizePath(path), roots))
            {
                if (!PostDownloadProcessor.TitledPattern(settings)) return null;
                var platform = SupplementaryMatcher.Platforms.FirstOrDefault(p => p.Id == game.PlatformId);
                if (platform == null) return null;
                path = ComputeExpectedGamePath(settings, MediaScannerService.RootOf(file, roots), platform, game, byTitle);
                if (EntryIn(places, path, g => g.Id == game.Id) != null) return null;
            }
            return WithinOneRoot(file, path, roots) && !InSteamLibrary(path) ? path : null;
        }

        // The update and DLC rows of the Switch games by the file they point at, read before a run moves any of the games
        private async Task<ILookup<string, GameFile>> SupplementaryRowsAsync()
        {
            var folders = (await _gameRepository.GetAllLightAsync()).Where(g => SupplementaryMatcher.Platforms.Any(p => p.Id == g.PlatformId))
                .ToDictionary(g => g.Id, g => GameFilePaths.FilesFolder(FullPath(g.Path)));
            return (await _gameRepository.GetSupplementaryFilesAsync(folders.Keys))
                .Select(row => (Row: row, Path: FullPath(Path.Combine(folders[row.GameId] ?? "", row.RelativePath))))
                .Where(r => r.Path != null).ToLookup(r => r.Path!, r => r.Row, PathComparer);
        }

        private async Task MoveSupplementaryFile(StructureOperation op, ILookup<string, GameFile> rows)
        {
            var folder = Path.GetDirectoryName(op.TargetPath)!;
            var created = new[] { folder, Path.GetDirectoryName(folder)! }.Where(d => !Directory.Exists(d)).ToList();
            try
            {
                Directory.CreateDirectory(folder);
                MoveToFolder(op.SourcePath, op.TargetPath);
                // A file whose row can't follow goes back
                try { await FollowSupplementaryFile(op, rows); }
                catch
                {
                    MoveToFolder(op.TargetPath, op.SourcePath);
                    throw;
                }
            }
            catch
            {
                try { foreach (var dir in created) Directory.Delete(dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
        }

        // The game's row goes to where the file is now and keeps what it knows, without one it gets one as from a scan. Rows
        // of other games the scan had linked the file to go.
        private async Task FollowSupplementaryFile(StructureOperation op, ILookup<string, GameFile> rows)
        {
            var game = await _gameRepository.GetByIdAsync(op.GameId!.Value) ?? throw new InvalidOperationException("The game is gone.");
            var stored = GameFilePaths.StoredPath(game.Path, op.TargetPath);
            var linked = rows[FullPath(op.SourcePath)!].ToList();
            var own = linked.FirstOrDefault(r => r.GameId == game.Id);
            var file = new GameFile
            {
                RelativePath = stored,
                Size = new FileInfo(op.TargetPath).Length,
                DateAdded = DateTime.UtcNow,
                FileType = Path.GetFileName(Path.GetDirectoryName(op.TargetPath)) == "DLC" ? "DLC" : "Patch"
            };
            if (own == null)
            {
                var info = new TitleCleanerService().ClassifySupplementaryContent(Path.GetFileName(op.SourcePath));
                (file.Version, file.ContentName, file.Serial) = (info.Version, info.ContentName, info.Serial);
                file.TitleId = info.TitleId ?? SwitchPackage.Read(op.TargetPath).TitleIds.FirstOrDefault();
            }
            else
            {
                // A row left from a file that was there before
                var stale = (await _gameRepository.GetGameFilesAsync(game.Id)).Where(f => f.RelativePath == stored && f.Id != own.Id).Select(f => f.Id).ToList();
                if (stale.Count > 0) await _gameRepository.RemoveGameFilesAsync(stale);
                if (!await _gameRepository.UpdateGameFilePathAsync(own.Id, stored)) throw new InvalidOperationException("The file's row is gone.");
            }

            try
            {
                await _gameRepository.UpsertGameFilesAsync(game.Id, new List<GameFile> { file });
            }
            catch
            {
                if (own != null) await _gameRepository.UpdateGameFilePathAsync(own.Id, own.RelativePath);
                throw;
            }

            var others = linked.Where(r => r != own).Select(r => r.Id).ToList();
            try { if (others.Count > 0) await _gameRepository.RemoveGameFilesAsync(others); }
            catch (Exception ex) { _logger.Warn($"[Resort] {op.SourcePath} moved, but other games still list it until the next scan: {ex.Message}"); }
        }

        // A rename, which never replaces a target. To another volume it is a copy under another name that only a whole file
        // gets its own from, and the source goes last.
        private void MoveToFolder(string source, string target)
        {
            try
            {
                RenameDirectory(source, target);
                return;
            }
            catch (IOException ex) when (TrashService.IsCrossDevice(ex, source, target)) { }

            if (!new FileMoverService().ImportFile(source, target, out var reason)) throw new IOException(reason);
            try { File.Delete(source); }
            catch when (File.Exists(source))
            {
                File.Delete(target);
                throw;
            }
        }

        // The folders a move emptied, up to the update folder in the platform folder. One that still holds anything stays.
        private static void RemoveEmptied(string moved, IReadOnlyList<string> roots)
        {
            var root = MediaScannerService.RootOf(moved, roots);
            try
            {
                for (var dir = Path.GetDirectoryName(moved)!; Path.GetRelativePath(root, dir).Split(Path.DirectorySeparatorChar).Length >= 2
                    && !Directory.EnumerateFileSystemEntries(dir).Any(); dir = Path.GetDirectoryName(dir)!)
                    Directory.Delete(dir);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // For the entries whose main file lies in the folder or below it, or is a playlist or cue in a folder above
        // that lists files from here, the entries taking each file along: the main file and what it resolves to
        private static Dictionary<string, HashSet<int>> FileOwners(IEnumerable<Game> library, string folder, Dictionary<string, ILookup<string, string>> listings)
        {
            var owners = new Dictionary<string, HashSet<int>>(PathComparer);
            foreach (var game in library)
            {
                foreach (var main in new[] { game.Path, game.ExecutablePath })
                {
                    if (string.IsNullOrEmpty(main)) continue;
                    var listsFromAbove = Path.GetExtension(main).ToLowerInvariant() is ".m3u" or ".cue" or ".gdi"
                        && IsPathWithinRoot(folder, Path.GetDirectoryName(Path.GetFullPath(main))!);
                    if ((!IsPathWithinRoot(main, folder) && !listsFromAbove) || !File.Exists(main)) continue;
                    foreach (var file in FileSetResolver.Resolve(Path.GetFullPath(main), listings).AllFiles)
                    {
                        var key = Path.GetFullPath(file);
                        if (!owners.TryGetValue(key, out var ids)) owners[key] = ids = new HashSet<int>();
                        ids.Add(game.Id);
                    }
                }
            }
            return owners;
        }

        // Every entry's main places as full paths, sorted, so the ones in a folder are one run
        private static (string[] Paths, Game[] Games) Places(IEnumerable<Game> library)
        {
            var places = library.SelectMany(g => new[] { g.Path, g.ExecutablePath }.Select(p => (Path: FullPath(p), Game: g)))
                .Where(p => p.Path != null).ToList();
            var paths = places.Select(p => p.Path!).ToArray();
            var games = places.Select(p => p.Game).ToArray();
            Array.Sort(paths, games, PathComparer);
            return (paths, games);
        }

        // An entry, none of the excepted ones, whose path is the folder or lies below it
        private static Game? EntryIn((string[] Paths, Game[] Games) places, string folder, Func<Game, bool>? except)
        {
            var root = FullPath(folder)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (root == null) return null;
            // The first path not sorted before the folder
            int i = 0, end = places.Paths.Length;
            while (i < end)
            {
                var mid = (i + end) / 2;
                if (PathComparer.Compare(places.Paths[mid], root) < 0) i = mid + 1; else end = mid;
            }
            for (; i < places.Paths.Length && places.Paths[i].StartsWith(root, PathComparison); i++)
            {
                var path = places.Paths[i];
                if ((path.Length == root.Length || path[root.Length] == Path.DirectorySeparatorChar) && except?.Invoke(places.Games[i]) != true)
                    return places.Games[i];
            }
            return null;
        }

        private static string? FullPath(string? path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            try { return Path.GetFullPath(path); }
            catch { return null; }
        }

        // Companions keep their place beside the primary file (Disc1\ of a playlist); one outside its folder
        // stays where it is. Nothing moves while a target is taken, and a move that fails puts back the rest.
        private static void MoveFileSet(StructureOperation op)
        {
            var sourceDir = Path.GetDirectoryName(Path.GetFullPath(op.SourcePath))!;
            var targetDir = Path.GetDirectoryName(Path.GetFullPath(op.TargetPath))!;
            var moves = new List<(string From, string To)> { (op.SourcePath, op.TargetPath) };
            foreach (var companion in op.CompanionFiles.Where(File.Exists))
            {
                if (!IsPathWithinRoot(companion, sourceDir))
                {
                    _logger.Warn($"[Resort] Left {companion} in place: it lies outside {sourceDir}");
                    continue;
                }
                moves.Add((companion, Path.Combine(targetDir, Path.GetRelativePath(sourceDir, Path.GetFullPath(companion)))));
            }

            var taken = moves.Skip(1).Select(m => m.To).FirstOrDefault(t => File.Exists(t) || Directory.Exists(t));
            if (taken != null) throw new IOException($"Target already exists: {taken}");

            var moved = new List<(string From, string To)>();
            try
            {
                foreach (var (from, to) in moves)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Move(from, to);
                    moved.Add((from, to));
                }
            }
            catch
            {
                moved.Reverse();
                foreach (var (from, to) in moved) File.Move(to, from);
                throw;
            }
        }

        // internal for unit tests: a rename that fails as it does across volumes, a copy or delete that stops halfway
        internal Action<string, string> RenameDirectory = Directory.Move;
        internal Action<string, string, bool> CopyDirectory = TrashService.Copy;
        internal Action<string> DeleteDirectory = path => Directory.Delete(path, recursive: true);

        // A rename, which never replaces a target. Only across volumes it is a copy and a delete, as the trash does it:
        // links go as links, the copy never goes into a folder that is there, one that fails is taken away again, and
        // when the delete stops halfway the source gets back what it lost before the copy goes.
        private void MoveDirectory(string source, string target)
        {
            var targetParent = Path.GetDirectoryName(target);
            if (targetParent != null) Directory.CreateDirectory(targetParent);

            // Only the case changes and the target is found: through a temporary name, and when the target is
            // still there with the source gone it is another folder, so the source goes back
            if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase) && Directory.Exists(target))
            {
                var temp = target + ".tmp-case";
                RenameDirectory(source, temp);
                try
                {
                    if (Directory.Exists(target)) throw new IOException($"Target already exists: {target}");
                    RenameDirectory(temp, target);
                }
                catch
                {
                    RenameDirectory(temp, source);
                    throw;
                }
                _logger.Info($"[Resort] Renamed directory: {source} -> {target}");
                return;
            }

            // Same volume: instant rename
            try
            {
                RenameDirectory(source, target);
                _logger.Info($"[Resort] Moved directory: {source} -> {target}");
                return;
            }
            catch (IOException ex) when (TrashService.IsCrossDevice(ex, source, target))
            {
                _logger.Info($"[Resort] Cross-volume move (copy+delete): {source} -> {target}");
            }

            if (Directory.Exists(target) || File.Exists(target))
                throw new IOException($"Target already exists: {target}");
            try
            {
                CopyDirectory(source, target, true);
            }
            catch
            {
                try { DeleteDirectory(target); } catch { }
                throw;
            }

            try
            {
                DeleteDirectory(source);
            }
            catch (Exception ex)
            {
                CopyDirectory(target, source, false);
                DeleteDirectory(target);
                throw new IOException($"Could not remove {source} after copying it, it stays where it was: {ex.Message}", ex);
            }
            _logger.Info($"[Resort] Cross-volume move complete: {source} -> {target}");
        }

        // Writes only the path on the row as stored now, so an edit made meanwhile survives
        private async Task UpdateGamePath(int gameId, string newPath)
        {
            string? oldPath = null;
            var saved = await _gameRepository.UpdateFieldsAsync(gameId, g =>
            {
                oldPath = g.Path;
                // The main file moved with the game
                if (!string.IsNullOrEmpty(oldPath) && !string.IsNullOrEmpty(g.ExecutablePath) && IsPathWithinRoot(g.ExecutablePath, oldPath))
                    g.ExecutablePath = Path.GetFullPath(Path.Combine(newPath, Path.GetRelativePath(oldPath, g.ExecutablePath)));
                g.Path = newPath;
            });
            if (saved == null) return;

            var folder = GameFilePaths.FilesFolder(newPath);
            foreach (var gf in await _gameRepository.GetGameFilesAsync(gameId))
            {
                if (!string.IsNullOrEmpty(gf.RelativePath) && !File.Exists(GameFilePaths.ResolveIn(folder, gf.RelativePath)))
                    _logger.Warn($"[Resort] Warning: GameFile '{gf.RelativePath}' not found at new path for game {gameId}.");
            }

            _logger.Info($"[Resort] Updated DB path for game {gameId}: {oldPath} -> {newPath}");
        }

        // ── PRIVATE: Path Helpers ───────────────────────────────────────

        // A second region of a title goes to "{Title} ({Region})" while another game of the title holds "{Title}",
        // as the import puts it
        private static string ComputeExpectedGamePath(
            MediaSettings settings, string libraryRoot, Platform platform, Game game, ILookup<string, Game> byTitle)
        {
            var effectiveFolder = platform.GetEffectiveFolderName(settings.FolderNamingMode);
            var year = game.Year > 0 ? game.Year : (int?)null;
            var expected = settings.ResolveDestinationPath(libraryRoot, effectiveFolder, game.Title, year);
            if (!string.IsNullOrWhiteSpace(game.Region) && byTitle[game.Title].Any(g => g.Id != game.Id && g.PlatformId == game.PlatformId
                    && MediaScannerService.SamePath(g.Path, expected)))
                expected = settings.ResolveDestinationPath(libraryRoot, effectiveFolder, $"{game.Title} ({game.Region})", year);
            return expected;
        }

        private static string ResolveLibraryRoot(MediaSettings settings)
        {
            if (!string.IsNullOrEmpty(settings.DestinationPath) && Directory.Exists(settings.DestinationPath))
                return settings.DestinationPath;
            return settings.FolderPath;
        }

        // Below its platform folder in one of the folders that only hold games: "gog/downloads/Game"
        private static bool InContainer(string path, string root) =>
            Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar).Skip(1).SkipLast(1).Any(MediaScannerService.IsContainer);

        // Steam finds its games only where it put them
        private static bool InSteamLibrary(string path) =>
            path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains("steamapps", StringComparer.OrdinalIgnoreCase)
            || Directory.Exists(Path.Combine(path, "steamapps"));

        private static string NormalizePath(string path)
        {
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static string ExtractPlatformFolder(string gamePath, string libraryRoot)
        {
            if (string.IsNullOrEmpty(gamePath) || string.IsNullOrEmpty(libraryRoot))
                return string.Empty;

            string fullLib, fullGame;
            try
            {
                fullLib = Path.GetFullPath(libraryRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                fullGame = Path.GetFullPath(gamePath);
            }
            catch
            {
                return string.Empty;
            }

            if (!fullGame.StartsWith(fullLib, PathComparison))
                return string.Empty;

            var relative = fullGame.Substring(fullLib.Length);
            var sepIndex = relative.IndexOf(Path.DirectorySeparatorChar);
            return sepIndex >= 0 ? relative.Substring(0, sepIndex) : relative;
        }

        // Both lie in the same library root, the deepest one of each
        private static bool WithinOneRoot(string source, string target, IReadOnlyList<string> roots)
        {
            var root = MediaScannerService.RootOf(source, roots);
            return IsPathWithinRoot(source, root) && IsPathWithinRoot(target, root) && MediaScannerService.RootOf(target, roots) == root;
        }

        private static bool IsPathWithinRoot(string candidate, string root)
        {
            if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(root))
                return false;
            try
            {
                var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                var fullPath = Path.GetFullPath(candidate);
                return fullPath.StartsWith(fullRoot, PathComparison) || fullPath.Equals(fullRoot.TrimEnd(Path.DirectorySeparatorChar), PathComparison);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsSymlink(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    var di = new DirectoryInfo(path);
                    return (di.Attributes & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint;
                }
                if (File.Exists(path))
                {
                    var fi = new FileInfo(path);
                    return (fi.Attributes & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint;
                }
            }
            catch { }
            return false;
        }

        private static IEnumerable<string> GetAllFolderNames(Platform platform)
        {
            yield return platform.FolderName;
            if (!string.IsNullOrEmpty(platform.Slug) && !platform.Slug.Equals(platform.FolderName, StringComparison.OrdinalIgnoreCase))
                yield return platform.Slug;
            if (!string.IsNullOrEmpty(platform.RetroBatFolderName))
                yield return platform.RetroBatFolderName;
            if (!string.IsNullOrEmpty(platform.BatoceraFolderName))
                yield return platform.BatoceraFolderName;
        }

        // moving: the games that are about to move, to look for the BIOS files they leave behind instead
        private static void CheckOrphansInDir(
            string platformDir,
            Platform platform,
            (string[] Paths, Game[] Games) places,
            ILookup<string?, string> mainsIn,
            HashSet<string> looked,
            List<StructureIssue> issues,
            ResortScanRequest? request,
            HashSet<int?>? moving = null)
        {
            if (request?.PlatformId.HasValue == true && request.PlatformId.Value != platform.Id)
                return;
            var dir = FullPath(platformDir);
            if (dir == null || !looked.Add(dir)) return;
            var bios = moving != null;

            try
            {
                // What no game is or lies in, and that is no media, metadata, update or empty folder (images/, gamelist.xml), nor
                // one with updates only: the import makes it for a game that is a single file beside it
                var loose = Directory.GetDirectories(platformDir).Select(e => (Path: e, IsFolder: true))
                    .Concat(Directory.GetFiles(platformDir).Select(e => (Path: e, IsFolder: false)))
                    .Where(e => (bios ? !e.IsFolder && MediaScannerService.IsBios(e.Path) : !MediaScannerService.IsNoGame(e.Path, e.IsFolder, platform))
                        && EntryIn(places, e.Path, null) == null
                        && (!e.IsFolder || Directory.EnumerateFiles(e.Path, "*", new EnumerationOptions { RecurseSubdirectories = true }).Any(f => !MediaScannerService.InSupplementaryFolder(f, e.Path))))
                    .ToList();
                if (loose.Count == 0) return;
                if (moving != null && EntryIn(places, dir, g => moving.Contains(g.Id) || !(File.Exists(g.Path) || Directory.Exists(g.Path))) != null) return;

                // Nor what a game lying here takes along: files named as it (the bin of its cue, its .sbi), the tracks of
                // its cue, the discs of its playlist (Disc1/) and the parts of its archive. Only descriptors are read, and only when it matters.
                var mains = mainsIn[dir].ToList();
                var stems = mains.Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
                loose.RemoveAll(e => !e.IsFolder && stems.Contains(Path.GetFileNameWithoutExtension(e.Path)));
                if (loose.Count > 0)
                {
                    var taken = new HashSet<string>(PathComparer);
                    var listings = new Dictionary<string, ILookup<string, string>>(StringComparer.Ordinal);
                    foreach (var main in mains.Where(m => Path.GetExtension(m).ToLowerInvariant() is ".cue" or ".gdi" or ".m3u" or ".rar"))
                    {
                        foreach (var file in FileSetResolver.Resolve(main, listings).CompanionFiles)
                        {
                            var rest = IsPathWithinRoot(file, dir) ? Path.GetRelativePath(dir, file) : null;
                            if (!string.IsNullOrEmpty(rest) && rest != ".")
                                taken.Add(Path.Combine(dir, rest.Split(Path.DirectorySeparatorChar)[0]));
                        }
                    }
                    loose.RemoveAll(e => taken.Contains(FullPath(e.Path)!));
                }

                foreach (var (entry, isFolder) in loose)
                {
                    issues.Add(new StructureIssue
                    {
                        GameId = null,
                        GameTitle = isFolder ? Path.GetFileName(entry) : Path.GetFileNameWithoutExtension(entry),
                        PlatformId = platform.Id,
                        PlatformName = platform.Name,
                        IssueType = IssueType.OrphanedFile,
                        RuleFailed = "",
                        Description = bios ? "No game stays in this folder. The games may need this BIOS file, but it does not move with them. Move it by hand."
                            : $"{(isFolder ? "Folder" : "File")} exists in '{platform.Name}' library but is not linked to any game.",
                        CurrentPath = entry,
                        ExpectedPath = string.Empty,
                        CurrentFolder = Path.GetFileName(platformDir),
                        ProposedAction = OperationType.LinkOrphan,
                        IsBios = bios
                    });
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }

        private static string FindAvailablePath(string path)
        {
            if (!Directory.Exists(path) && !File.Exists(path))
                return path;

            var dir = Path.GetDirectoryName(path) ?? string.Empty;
            var name = Path.GetFileNameWithoutExtension(path);
            var ext = Path.GetExtension(path);
            bool isDir = Directory.Exists(path);

            for (int i = 2; i < 100; i++)
            {
                var candidate = isDir
                    ? Path.Combine(dir, $"{name} ({i})")
                    : Path.Combine(dir, $"{name} ({i}){ext}");
                if (!Directory.Exists(candidate) && !File.Exists(candidate))
                    return candidate;
            }

            return Path.Combine(dir, $"{name} ({Guid.NewGuid().ToString().Substring(0, 8)}){ext}");
        }

        // ── PRIVATE: Plan Persistence ───────────────────────────────────

        private void PersistPlan(OperationPlan plan)
        {
            try
            {
                var path = Path.Combine(_planPersistDir, "active_plan.json");
                var json = JsonSerializer.Serialize(plan, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(path, json);
            }
            catch (Exception ex)
            {
                _logger.Warn($"[Resort] Warning: Could not persist plan: {ex.Message}");
            }
        }

        private void ArchivePlan(OperationPlan plan)
        {
            try
            {
                var historyDir = Path.Combine(_planPersistDir, "history");
                Directory.CreateDirectory(historyDir);
                var archivePath = Path.Combine(historyDir, $"plan_{plan.CreatedAt:yyyyMMdd_HHmmss}_{plan.Id}.json");
                var json = JsonSerializer.Serialize(plan, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(archivePath, json);

                // Remove active plan
                var activePath = Path.Combine(_planPersistDir, "active_plan.json");
                if (File.Exists(activePath)) File.Delete(activePath);
            }
            catch (Exception ex)
            {
                _logger.Warn($"[Resort] Warning: Could not archive plan: {ex.Message}");
            }
        }

        private void TryLoadPendingPlan()
        {
            try
            {
                var path = Path.Combine(_planPersistDir, "active_plan.json");
                if (!File.Exists(path)) return;

                var json = File.ReadAllText(path);
                var plan = JsonSerializer.Deserialize<OperationPlan>(json);
                if (plan != null && !plan.IsComplete)
                {
                    lock (_lock)
                    {
                        _activePlan = plan;
                    }
                    _logger.Info($"[Resort] Loaded pending plan with {plan.PendingCount} remaining operations.");
                }
                else
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                _logger.Warn($"[Resort] Warning: Could not load pending plan: {ex.Message}");
            }
        }

        // ── SUPPLEMENTARY FILE RENAME ────────────────────────────────────

        private static readonly FileRenamer _renamer = new(new TemplateRenderer());

        // Updates and DLC get the names the import gives them: from the templates where renaming applies, else as it
        // named them before. What is found by its name keeps it, as on import: program folders, romsets, and files
        // that come as a set - a pkg with its rap, the files of a folder of their own ("DLC/Expansion", an unpacked update).
        public async Task<List<SupplementaryRenameOp>> PreviewSupplementaryRenameAsync(int gameId)
        {
            var game = await _gameRepository.GetByIdAsync(gameId);
            if (game == null) return new();

            var platform = PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.Id == game.PlatformId);
            if (platform == null || FileRenamer.IsRomsetPlatform(platform) || FileRenamer.IsSoftwarePlatform(platform)) return new();
            var settings = _configService.LoadMediaSettings();
            var renaming = FileRenamer.Applies(platform, settings);

            var folder = GameFilePaths.FilesFolder(game.Path);
            var files = (game.GameFiles ?? new())
                .Where(gf => gf.FileType != "Main" && !string.IsNullOrEmpty(gf.RelativePath))
                .Select(gf => (Row: gf, Path: GameFilePaths.ResolveIn(folder, gf.RelativePath) ?? ""))
                .Where(f => f.Path.Length > 0)
                .ToList();
            bool InASet(GameFile gf, string path) =>
                (!Path.IsPathRooted(gf.RelativePath) && gf.RelativePath.Count(c => c == '/' || c == Path.DirectorySeparatorChar) > 1)
                || files.Any(o => o.Row != gf && string.Equals(Path.GetDirectoryName(o.Path), Path.GetDirectoryName(path), PathComparison)
                    && (string.Equals(FileRenamer.Stem(o.Path), FileRenamer.Stem(path), PathComparison)
                        || (gf.ContentName != null && o.Row.ContentName == gf.ContentName)));

            var ops = new List<SupplementaryRenameOp>();

            foreach (var (gf, currentFullPath) in files)
            {
                if (InASet(gf, currentFullPath) || InSteamLibrary(currentFullPath)) continue;

                var currentFileName = Path.GetFileName(currentFullPath);
                var stem = FileRenamer.Stem(currentFileName);
                var update = gf.FileType == "Patch";
                var suffix = renaming ? _renamer.GroupSuffix(currentFileName, "", settings) : "";
                string Name(string? value) => RetroArr.Core.IO.FileNameSanitizer.Sanitize((renaming, update) switch
                {
                    (true, true) => _renamer.Render(settings.UpdateFileTemplate, game, platform, currentFileName, "", null, value, null),
                    (true, false) => _renamer.Render(settings.DlcFileTemplate, game, platform, currentFileName, "", null, null, value),
                    (false, true) => PostDownloadProcessor.BuildPatchFileName(game.Title, value, ""),
                    _ => PostDownloadProcessor.BuildDlcFileName(game.Title, value, "")
                } + suffix, "unknown");

                // A name its template made stays, whatever stands in for the version or content name
                var token = update ? "{Version}" : "{ContentName}";
                var shape = Name(token).Split(token);
                if (shape.Length == 2 && stem.Length > shape[0].Length + shape[1].Length
                    && stem.StartsWith(shape[0], PathComparison) && stem.EndsWith(shape[1], PathComparison))
                    continue;

                // What the name says, as the import reads a release name, else the row's values. The rows of an
                // update folder carry no version; an update without one keeps its name rather than lose it.
                var named = PostDownloadProcessor.DetectContentType(stem, game.Title, platform);
                var value = update ? named.Version ?? gf.Version : named.ContentName ?? DlcName(gf.ContentName ?? stem, game.Title);
                if (update && string.IsNullOrEmpty(value)) continue;
                // The import reads "1.02" out of "v1.02"; the plain name puts its own v in front
                if (update) value = Regex.Replace(value!, @"^v(?=\d)", "", RegexOptions.IgnoreCase);
                var expectedFileName = Name(value) + FileRenamer.Extension(currentFileName);

                if (currentFileName.Equals(expectedFileName, PathComparison))
                    continue;

                var newFullPath = Path.Combine(Path.GetDirectoryName(currentFullPath)!, expectedFileName);

                ops.Add(new SupplementaryRenameOp
                {
                    GameFileId = gf.Id,
                    FileType = gf.FileType,
                    Version = gf.Version,
                    ContentName = gf.ContentName,
                    CurrentPath = currentFullPath,
                    CurrentFileName = currentFileName,
                    NewFileName = expectedFileName,
                    NewPath = newFullPath,
                    NewRelativePath = GameFilePaths.StoredPathIn(folder, newFullPath),
                    // One that differs only in case is the file itself where the file system ignores case
                    Conflict = File.Exists(newFullPath) && !currentFullPath.Equals(newFullPath, StringComparison.OrdinalIgnoreCase)
                });
            }

            return ops;
        }

        // A DLC's own name, without the game's title and the DLC marker in front: "Hades - DLC - Soundtrack" is "Soundtrack"
        private static string? DlcName(string name, string title)
        {
            foreach (var t in new[] { title, RetroArr.Core.IO.FileNameSanitizer.Sanitize(title, "") })
            {
                if (t.Length > 0 && name.StartsWith(t, StringComparison.OrdinalIgnoreCase))
                {
                    name = name.Substring(t.Length);
                    break;
                }
            }
            name = Regex.Replace(name, @"^[\s._-]*(?:dlc\b[\s._-]*)?", "", RegexOptions.IgnoreCase);
            return name.Length > 0 ? name : null;
        }

        public async Task<SupplementaryRenameResult> ApplySupplementaryRenameAsync(int gameId)
        {
            lock (_lock)
            {
                // The run may be moving the game's folder right now
                if (_progress.IsRunning) throw new InvalidOperationException("A resort is already running.");
                _renames++;
            }
            try { return await RenameSupplementary(gameId); }
            finally { lock (_lock) { _renames--; } }
        }

        private async Task<SupplementaryRenameResult> RenameSupplementary(int gameId)
        {
            var ops = await PreviewSupplementaryRenameAsync(gameId);
            var result = new SupplementaryRenameResult();

            foreach (var op in ops)
            {
                if (op.Conflict)
                {
                    op.Status = "Skipped";
                    op.Error = "Target file already exists.";
                    result.Skipped++;
                    continue;
                }

                try
                {
                    if (File.Exists(op.CurrentPath))
                    {
                        var targetDir = Path.GetDirectoryName(op.NewPath);
                        if (targetDir != null) Directory.CreateDirectory(targetDir);
                        MoveFile(op.CurrentPath, op.NewPath);
                    }
                    else
                    {
                        op.Status = "Skipped";
                        op.Error = "Source file not found on disk.";
                        result.Skipped++;
                        continue;
                    }

                    // A row that can't follow gets its file back
                    try
                    {
                        if (!await _gameRepository.UpdateGameFilePathAsync(op.GameFileId, op.NewRelativePath))
                            throw new InvalidOperationException("The file's row is gone.");
                    }
                    catch
                    {
                        MoveFile(op.NewPath, op.CurrentPath);
                        throw;
                    }
                    op.Status = "Applied";
                    result.Applied++;
                }
                catch (Exception ex)
                {
                    op.Status = "Failed";
                    op.Error = ex.Message;
                    result.Failed++;
                }
            }

            result.Operations = ops;
            return result;
        }

        // As MoveDirectory: only the case changes and the target is found, so through a temporary name, and when the
        // target is still there with the source gone it is another file, so the source goes back
        private static void MoveFile(string source, string target)
        {
            if (!string.Equals(source, target, StringComparison.OrdinalIgnoreCase) || !File.Exists(target))
            {
                File.Move(source, target);
                return;
            }
            var temp = target + ".tmp-case";
            File.Move(source, temp);
            try
            {
                if (File.Exists(target)) throw new IOException($"Target already exists: {target}");
                File.Move(temp, target);
            }
            catch
            {
                File.Move(temp, source);
                throw;
            }
        }

        // ── Platform comparison ─────────────────────────────────────────

        private static readonly StringComparison PathComparison =
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

        private static readonly StringComparer PathComparer =
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;
    }
}
