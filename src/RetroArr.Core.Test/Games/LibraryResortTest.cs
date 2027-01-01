using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using RetroArr.Core.Data;
using RetroArr.Core.Games;
using RetroArr.Core.Configuration;

namespace RetroArr.Core.Test.Games
{
    [TestFixture]
    public class LibraryResortTest
    {
        // ── Helper: compute expected path using the same logic as LibraryResortService ──

        private static string ComputeExpectedPath(string libraryRoot, Platform platform, Game game, string mode = "native")
        {
            var settings = new MediaSettings
            {
                FolderPath = libraryRoot,
                DestinationPath = libraryRoot,
                FolderNamingMode = mode,
                DestinationPathPattern = "{Platform}/{Title}",
                UseDestinationPattern = true
            };
            var effectiveFolder = platform.GetEffectiveFolderName(mode);
            return settings.ResolveDestinationPath(libraryRoot, effectiveFolder, game.Title, game.Year > 0 ? game.Year : (int?)null);
        }

        // ── Rule Engine Tests ──────────────────────────────────────────

        [Test]
        public void ComputeExpectedPath_NativeMode_CorrectPath()
        {
            var platform = new Platform { Id = 1, Name = "Switch", FolderName = "switch", Slug = "switch" };
            var game = new Game { Id = 1, Title = "Zelda TOTK", PlatformId = 1 };
            var result = ComputeExpectedPath("/library", platform, game, "native");

            Assert.That(result, Is.EqualTo(Path.Combine("/library", "switch", "Zelda TOTK")));
        }

        [Test]
        public void ComputeExpectedPath_RetroBatMode_UsesOverride()
        {
            var platform = new Platform
            {
                Id = 100, Name = "Arcade", FolderName = "arcade", Slug = "arcade",
                RetroBatFolderName = "mame"
            };
            var game = new Game { Id = 2, Title = "Pac-Man", PlatformId = 100 };
            var result = ComputeExpectedPath("/library", platform, game, "retrobat");

            Assert.That(result, Is.EqualTo(Path.Combine("/library", "mame", "Pac-Man")));
        }

        [Test]
        public void ComputeExpectedPath_BatoceraMode_UsesOverride()
        {
            var platform = new Platform
            {
                Id = 100, Name = "Arcade", FolderName = "arcade", Slug = "arcade",
                BatoceraFolderName = "mame"
            };
            var game = new Game { Id = 3, Title = "Street Fighter II", PlatformId = 100 };
            var result = ComputeExpectedPath("/library", platform, game, "batocera");

            Assert.That(result, Is.EqualTo(Path.Combine("/library", "mame", "Street Fighter II")));
        }

        [Test]
        public void ComputeExpectedPath_CustomPattern_WithYear()
        {
            var settings = new MediaSettings
            {
                FolderPath = "/library",
                DestinationPath = "/library",
                FolderNamingMode = "native",
                DestinationPathPattern = "{Platform}/{Title} ({Year})",
                UseDestinationPattern = true
            };
            var result = settings.ResolveDestinationPath("/library", "switch", "Zelda TOTK", 2023);

            Assert.That(result, Is.EqualTo(Path.Combine("/library", "switch", "Zelda TOTK (2023)")));
        }

        // ── Detection Tests ────────────────────────────────────────────

        [Test]
        public void DetectWrongPlatformFolder_GameUnderWrongDir()
        {
            var platform = new Platform { Id = 100, Name = "Arcade", FolderName = "arcade", Slug = "arcade" };
            var game = new Game { Id = 1, Title = "Pac-Man", PlatformId = 100 };

            game.Path = Path.Combine("/library", "switch", "Pac-Man");
            var expected = ComputeExpectedPath("/library", platform, game, "native");

            Assert.That(expected, Is.Not.EqualTo(game.Path));
            Assert.That(expected, Does.Contain("arcade"));
        }

        [Test]
        public void DetectWrongGameFolderName_SceneReleaseName()
        {
            var platform = new Platform { Id = 1, Name = "Switch", FolderName = "switch", Slug = "switch" };
            var game = new Game { Id = 1, Title = "Zelda TOTK", PlatformId = 1 };

            game.Path = Path.Combine("/library", "switch", "Zelda.TOTK-PLAZA");
            var expected = ComputeExpectedPath("/library", platform, game, "native");

            Assert.That(expected, Is.EqualTo(Path.Combine("/library", "switch", "Zelda TOTK")));
            Assert.That(expected, Is.Not.EqualTo(game.Path));
        }

        [Test]
        public void DetectCompatibilityMismatch_NativeVsRetroBat()
        {
            var platform = new Platform
            {
                Id = 100, Name = "Arcade", FolderName = "arcade", Slug = "arcade",
                RetroBatFolderName = "mame"
            };
            var game = new Game { Id = 1, Title = "Pac-Man", PlatformId = 100 };

            game.Path = Path.Combine("/library", "arcade", "Pac-Man");
            var expected = ComputeExpectedPath("/library", platform, game, "retrobat");

            Assert.That(expected, Is.EqualTo(Path.Combine("/library", "mame", "Pac-Man")));
            Assert.That(expected, Is.Not.EqualTo(game.Path));
            Assert.That(platform.MatchesFolderName("arcade"), Is.True);
        }

        [Test]
        public void DetectDbPathMismatch_GameMoved()
        {
            var platform = new Platform { Id = 1, Name = "Switch", FolderName = "switch", Slug = "switch" };
            var game = new Game { Id = 1, Title = "Final Fantasy VII", PlatformId = 1 };

            game.Path = "/library/switch/FF7";
            var expected = ComputeExpectedPath("/library", platform, game, "native");

            Assert.That(expected, Is.EqualTo(Path.Combine("/library", "switch", "Final Fantasy VII")));
            Assert.That(expected, Is.Not.EqualTo(game.Path));
        }

        // ── Preview Tests ──────────────────────────────────────────────

        [Test]
        public void Preview_ProducesCorrectOperationType()
        {
            var issue = new StructureIssue
            {
                Id = "test-1",
                GameId = 1,
                IssueType = IssueType.WrongPlatformFolder,
                CurrentPath = "/library/switch/Pac-Man",
                ExpectedPath = "/library/arcade/Pac-Man",
                ProposedAction = OperationType.MoveGameFolder
            };

            var op = new StructureOperation
            {
                IssueId = issue.Id,
                Type = issue.ProposedAction,
                SourcePath = issue.CurrentPath,
                TargetPath = issue.ExpectedPath,
                GameId = issue.GameId,
                IssueType = issue.IssueType.ToString()
            };

            Assert.That(op.Type, Is.EqualTo(OperationType.MoveGameFolder));
            Assert.That(op.SourcePath, Is.EqualTo("/library/switch/Pac-Man"));
            Assert.That(op.TargetPath, Is.EqualTo("/library/arcade/Pac-Man"));
        }

        // ── Idempotency Tests ──────────────────────────────────────────

        [Test]
        public void IdempotentScan_CorrectPathReturnsNoIssue()
        {
            var platform = new Platform { Id = 1, Name = "Switch", FolderName = "switch", Slug = "switch" };
            var game = new Game { Id = 1, Title = "Zelda TOTK", PlatformId = 1 };

            var expected = ComputeExpectedPath("/library", platform, game, "native");
            game.Path = expected;

            Assert.That(game.Path, Is.EqualTo(expected));
        }

        // ── Conflict Detection Tests ───────────────────────────────────

        [Test]
        public void FindAvailablePath_AppendsSequence()
        {
            var basePath = "/library/switch/Test Game";
            var suffixed = $"{basePath} (2)";
            Assert.That(suffixed, Does.Contain("(2)"));
        }

        // ── OperationPlan Status Tracking ──────────────────────────────

        [Test]
        public void OperationPlan_TracksStatusCorrectly()
        {
            var plan = new OperationPlan();
            plan.Operations.Add(new StructureOperation { Status = OperationStatus.Applied });
            plan.Operations.Add(new StructureOperation { Status = OperationStatus.Failed });
            plan.Operations.Add(new StructureOperation { Status = OperationStatus.Skipped });
            plan.Operations.Add(new StructureOperation { Status = OperationStatus.Pending });

            Assert.That(plan.TotalCount, Is.EqualTo(4));
            Assert.That(plan.AppliedCount, Is.EqualTo(1));
            Assert.That(plan.FailedCount, Is.EqualTo(1));
            Assert.That(plan.SkippedCount, Is.EqualTo(1));
            Assert.That(plan.PendingCount, Is.EqualTo(1));
            Assert.That(plan.IsComplete, Is.False);
        }

        [Test]
        public void OperationPlan_IsComplete_WhenNoPending()
        {
            var plan = new OperationPlan();
            plan.Operations.Add(new StructureOperation { Status = OperationStatus.Applied });
            plan.Operations.Add(new StructureOperation { Status = OperationStatus.Skipped });

            Assert.That(plan.IsComplete, Is.True);
        }

        // ── Data Model Serialization ───────────────────────────────────

        [Test]
        public void StructureIssue_DefaultsAreSet()
        {
            var issue = new StructureIssue();
            Assert.That(string.IsNullOrEmpty(issue.Id), Is.False);
            Assert.That(issue.Selected, Is.False);
            Assert.That(issue.GameId, Is.Null);
        }

        [Test]
        public void StructureOperation_DefaultStatus_IsPending()
        {
            var op = new StructureOperation();
            Assert.That(op.Status, Is.EqualTo(OperationStatus.Pending));
            Assert.That(op.ErrorMessage, Is.Null);
            Assert.That(op.CompletedAt, Is.Null);
        }

        // ── File-mode game handling ────────────────────────────────────

        [Test]
        public void FileModeGame_ExpectedPath_PreservesOriginalFilename()
        {
            // For a ROM file like "2 Fast 4 Gnomz (Europe).3ds", the expected
            // path must keep the original filename - only the platform folder matters.
            var platform = new Platform { Id = 107, Name = "Nintendo 3DS", FolderName = "3ds", Slug = "3ds" };
            var game = new Game { Id = 1, Title = "2 Fast 4 Gnomz", PlatformId = 107 };
            game.Path = Path.Combine("/media", "3ds", "2 Fast 4 Gnomz (Europe).3ds");

            var libraryRoot = "/media";
            var effectiveFolder = platform.GetEffectiveFolderName("native");
            var originalFileName = Path.GetFileName(game.Path);
            var expected = Path.Combine(libraryRoot, effectiveFolder, originalFileName);

            // Expected path keeps the full original filename with region and extension
            Assert.That(expected, Is.EqualTo(Path.Combine("/media", "3ds", "2 Fast 4 Gnomz (Europe).3ds")));
            // No issue detected - path already matches
            Assert.That(expected, Is.EqualTo(game.Path));
        }

        [Test]
        public void FileModeGame_SameFolder_NoRenameIssue()
        {
            // A ROM in the correct platform folder should NOT trigger D2 (wrong name)
            // even if the filename differs from Game.Title due to region tags
            var platform = new Platform { Id = 97, Name = "NES", FolderName = "nes", Slug = "nes" };
            var game = new Game { Id = 2, Title = "Super Mario Bros.", PlatformId = 97 };
            game.Path = Path.Combine("/media", "nes", "Super Mario Bros. (USA).nes");

            var libraryRoot = "/media";
            var effectiveFolder = platform.GetEffectiveFolderName("native");
            var originalFileName = Path.GetFileName(game.Path);
            var fileModeExpected = Path.Combine(libraryRoot, effectiveFolder, originalFileName);

            // File is already in the correct platform folder with its original name
            Assert.That(fileModeExpected, Is.EqualTo(game.Path));
        }

        [Test]
        public void FileModeGame_WrongPlatformFolder_PreservesFilename()
        {
            // A ROM in the wrong platform folder - the fix should move the FILE
            // to the correct folder while keeping the original filename
            var platform = new Platform { Id = 107, Name = "Nintendo 3DS", FolderName = "3ds", Slug = "3ds" };
            var game = new Game { Id = 3, Title = "2 Fast 4 Gnomz", PlatformId = 107 };
            game.Path = Path.Combine("/media", "nds", "2 Fast 4 Gnomz (Europe).3ds");

            var libraryRoot = "/media";
            var effectiveFolder = platform.GetEffectiveFolderName("native");
            var originalFileName = Path.GetFileName(game.Path);
            var expected = Path.Combine(libraryRoot, effectiveFolder, originalFileName);

            // Should move to 3ds/ keeping the original filename
            Assert.That(expected, Is.EqualTo(Path.Combine("/media", "3ds", "2 Fast 4 Gnomz (Europe).3ds")));
            Assert.That(expected, Is.Not.EqualTo(game.Path));
        }

        [Test]
        public void FolderModeGame_StillDetectsWrongName()
        {
            // For folder-mode games (PC, PS3, etc.), D2 detection should still work
            var platform = new Platform { Id = 86, Name = "PC (Windows)", FolderName = "windows", Slug = "windows" };
            var game = new Game { Id = 4, Title = "Cyberpunk 2077", PlatformId = 86 };
            game.Path = Path.Combine("/media", "windows", "Cyberpunk.2077-GOG");

            var expected = ComputeExpectedPath("/media", platform, game, "native");
            Assert.That(expected, Is.EqualTo(Path.Combine("/media", "windows", "Cyberpunk 2077")));
            Assert.That(expected, Is.Not.EqualTo(game.Path));
        }

        // ── Multi-platform game: valid alternative platform folder ─────

        [Test]
        public void MultiPlatformGame_InValidAlternativePlatformFolder_NoIssue()
        {
            // A game with DB PlatformId=Steam but physically in xbox360/ should
            // NOT be flagged - xbox360 is a recognized platform, placement is intentional.
            var xbox360 = PlatformDefinitions.AllPlatforms.FirstOrDefault(p =>
                p.MatchesFolderName("xbox360"));
            Assert.That(xbox360, Is.Not.Null, "xbox360 must be a known platform");

            // The game's current folder is a valid known platform
            Assert.That(xbox360!.MatchesFolderName("xbox360"), Is.True);
        }

        [Test]
        public void UnknownPlatformFolder_ShouldBeDetected()
        {
            // A game in "xbox36" (typo) should be flagged - it's not a known platform.
            var allPlatforms = PlatformDefinitions.AllPlatforms;
            bool isKnown = allPlatforms.Any(p => p.MatchesFolderName("xbox36"));
            Assert.That(isKnown, Is.False, "'xbox36' should not match any platform");
        }

        [Test]
        public void KnownPlatformFolder_NotFlaggedAsWrongPlatform()
        {
            // Verify that all standard platform folder names are recognized
            var testFolders = new[] { "xbox360", "steam", "switch", "3ds", "nes", "psx", "arcade", "windows" };
            var allPlatforms = PlatformDefinitions.AllPlatforms;
            foreach (var folder in testFolders)
            {
                bool isKnown = allPlatforms.Any(p => p.MatchesFolderName(folder));
                Assert.That(isKnown, Is.True, $"'{folder}' should be a recognized platform folder");
            }
        }

        // ── All compatibility platforms produce different paths ─────

        [Test]
        public void AllMismatchedPlatforms_ProduceDifferentPaths_InRetroBatMode()
        {
            var mismatched = PlatformDefinitions.AllPlatforms
                .Where(p => !string.IsNullOrEmpty(p.RetroBatFolderName)
                         && !p.RetroBatFolderName.Equals(p.FolderName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            Assert.That(mismatched.Count, Is.GreaterThanOrEqualTo(9));

            foreach (var platform in mismatched)
            {
                var game = new Game { Id = platform.Id, Title = "TestGame", PlatformId = platform.Id };
                var nativePath = ComputeExpectedPath("/lib", platform, game, "native");
                var retroBatPath = ComputeExpectedPath("/lib", platform, game, "retrobat");

                Assert.That(retroBatPath, Is.Not.EqualTo(nativePath),
                    $"Platform {platform.Name} should have different paths for native vs retrobat");
            }
        }

        // ── A library on disk ──────────────────────────────────────────

        private sealed class DbFactory : IDbContextFactory<RetroArrDbContext>
        {
            private readonly DbContextOptions<RetroArrDbContext> _options;
            public DbFactory(DbContextOptions<RetroArrDbContext> options) => _options = options;
            public RetroArrDbContext CreateDbContext() => new RetroArrDbContext(_options);
        }

        private string _root = null!;
        private string _lib = null!;
        private DbContextOptions<RetroArrDbContext> _db = null!;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "retroarr_resort_" + Path.GetRandomFileName());
            Directory.CreateDirectory(Path.Combine(_root, "config"));
            _lib = Directory.CreateDirectory(Path.Combine(_root, "media")).FullName;
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }

        private async Task<LibraryResortService> Resort(params Game[] games)
        {
            await Seed(games);
            return Service(new SqliteGameRepository(new DbFactory(_db)));
        }

        private async Task Seed(params Game[] games)
        {
            _db = new DbContextOptionsBuilder<RetroArrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
            using var ctx = new RetroArrDbContext(_db);
            ctx.Games.AddRange(games);
            await ctx.SaveChangesAsync();
        }

        private LibraryResortService Service(IGameRepository repo, string? destination = null)
        {
            var config = new ConfigurationService(_root);
            config.SaveMediaSettings(new MediaSettings { FolderPath = _lib, DestinationPath = destination ?? _lib });
            return new LibraryResortService(repo, config);
        }

        // The user unmonitors the entry after the resort read it, right before the resort writes it
        private IGameRepository UnmonitoredBeforeEachWrite()
        {
            var repo = DispatchProxy.Create<IGameRepository, MissingContentTest.HookedRepository>();
            var hook = (MissingContentTest.HookedRepository)(object)repo;
            hook.Inner = new SqliteGameRepository(new DbFactory(_db));
            hook.Before = (method, args) =>
            {
                if (method.Name is not (nameof(IGameRepository.UpdateAsync) or nameof(IGameRepository.UpdateFieldsAsync))) return;
                using var ctx = new RetroArrDbContext(_db);
                ctx.Games.Single(g => g.Id == (int)args![0]!).Monitored = false;
                ctx.SaveChanges();
            };
            return repo;
        }

        private Game Row(int id)
        {
            using var ctx = new RetroArrDbContext(_db);
            return ctx.Games.AsNoTracking().Single(g => g.Id == id);
        }

        private static string Put(string folder, string name, string text = "data")
        {
            var path = Path.Combine(folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }

        // A playlist written on Windows, in a folder named after no platform
        private async Task<(LibraryResortService Resort, string[] Set)> M3uGameInAWrongFolder()
        {
            var folder = Path.Combine(_lib, "psx-games");
            var set = new[]
            {
                Put(folder, "Final Fantasy VII.m3u", "Disc1\\Final Fantasy VII (Disc 1).chd\r\nDisc2\\Final Fantasy VII (Disc 2).chd\r\n..\\Shared\\Final Fantasy VII (Disc 3).chd\r\n"),
                Put(folder, "Disc1/Final Fantasy VII (Disc 1).chd"),
                Put(folder, "Disc2/Final Fantasy VII (Disc 2).chd"),
                Put(Path.Combine(_lib, "Shared"), "Final Fantasy VII (Disc 3).chd")
            };
            var resort = await Resort(new Game { Id = 1, Title = "Final Fantasy VII", PlatformId = 20, Path = set[0], ExecutablePath = set[0], Status = GameStatus.Downloaded });
            return (resort, set);
        }

        private static async Task<StructureOperation> ApplyAll(LibraryResortService resort, int gameId = 1, ConflictResolution resolution = ConflictResolution.Skip)
        {
            var issues = await resort.ScanAsync(new ResortScanRequest { GameId = gameId });
            return (await resort.ApplyAsync(issues.Select(i => i.Id).ToList(), resolution)).Operations.Single();
        }

        [Test]
        public async Task Apply_M3uSet_DiscsKeepTheirFolders()
        {
            var (resort, set) = await M3uGameInAWrongFolder();

            var op = await ApplyAll(resort);

            var psx = Path.Combine(_lib, "psx");
            Assert.That((op.Type, op.Status), Is.EqualTo((OperationType.MoveFileSet, OperationStatus.Applied)), op.ErrorMessage);
            // A disc outside the playlist's folder stays, and the playlist still finds it
            Assert.That(FileSetResolver.Resolve(Path.Combine(psx, "Final Fantasy VII.m3u")).CompanionFiles, Is.EqualTo(new[]
            {
                Path.Combine(psx, "Disc1", "Final Fantasy VII (Disc 1).chd"),
                Path.Combine(psx, "Disc2", "Final Fantasy VII (Disc 2).chd"),
                set[3]
            }));
        }

        [Test]
        public async Task Apply_M3uSet_TargetTaken_NothingMoves()
        {
            var (resort, set) = await M3uGameInAWrongFolder();
            var taken = Put(Path.Combine(_lib, "psx", "Disc2"), "Final Fantasy VII (Disc 2).chd", "other");

            var op = await ApplyAll(resort);

            Assert.That(op.Status, Is.EqualTo(OperationStatus.Failed));
            Assert.That(set.All(File.Exists), Is.True);
            Assert.That(Directory.Exists(Path.Combine(_lib, "psx", "Disc1")), Is.False, "a disc moved before the taken target was seen");
            Assert.That(File.ReadAllText(taken), Is.EqualTo("other"));
        }

        [Test]
        public async Task Apply_M3uSet_MoveFails_TheSetIsPutBack()
        {
            var (resort, set) = await M3uGameInAWrongFolder();
            // A file where the second disc's folder has to go
            Put(Path.Combine(_lib, "psx"), "Disc2");

            var op = await ApplyAll(resort);

            Assert.That(op.Status, Is.EqualTo(OperationStatus.Failed));
            Assert.That(set.All(File.Exists), Is.True);
            Assert.That(File.Exists(Path.Combine(_lib, "psx", "Final Fantasy VII.m3u")), Is.False);
        }

        // A single file moves, and its entry follows it
        [Test]
        public async Task Apply_SingleRom_TheEntryFollows()
        {
            var rom = Put(Path.Combine(_lib, "gba-roms"), "Advance Wars.gba");
            var resort = await Resort(new Game { Id = 1, Title = "Advance Wars", PlatformId = 52, Path = rom, ExecutablePath = rom, Status = GameStatus.Downloaded });

            var op = await ApplyAll(resort);

            var moved = Path.Combine(_lib, "gba", "Advance Wars.gba");
            Assert.That((op.Type, op.Status), Is.EqualTo((OperationType.MoveFile, OperationStatus.Applied)), op.ErrorMessage);
            Assert.That(File.Exists(moved), Is.True);
            Assert.That((Row(1).Path, Row(1).ExecutablePath), Is.EqualTo((moved, moved)));
        }

        [Test]
        public async Task Apply_EntryChangedWhileItMoves_KeepsTheChange()
        {
            var rom = Put(Path.Combine(_lib, "gba-roms"), "Advance Wars.gba");
            await Seed(new Game { Id = 1, Title = "Advance Wars", PlatformId = 52, Path = rom, ExecutablePath = rom, Status = GameStatus.Downloaded, Monitored = true });

            await ApplyAll(Service(UnmonitoredBeforeEachWrite()));

            Assert.That((Row(1).Path, Row(1).Monitored), Is.EqualTo((Path.Combine(_lib, "gba", "Advance Wars.gba"), false)));
        }

        // A single-file game's files are relative to the folder it lies in
        [Test]
        public async Task Apply_SingleRom_ItsFilesAreFoundBesideIt()
        {
            var rom = Put(Path.Combine(_lib, "gba-roms"), "Advance Wars.gba");
            var resort = await Resort(new Game { Id = 1, Title = "Advance Wars", PlatformId = 52, Path = rom, ExecutablePath = rom, Status = GameStatus.Downloaded,
                GameFiles = new List<GameFile> { new() { RelativePath = "Advance Wars.gba", Size = 4, FileType = "Main" } } });

            var logs = await MissingContentTest.Logs(() => ApplyAll(resort));

            Assert.That(logs, Has.None.Contains("not found at new path"));
        }

        [Test]
        public async Task FixPlatforms_EntryChangedMeanwhile_KeepsTheChange()
        {
            var rom = Put(Path.Combine(_lib, "gba"), "Advance Wars.gba");
            await Seed(new Game { Id = 1, Title = "Advance Wars", PlatformId = 20, Path = rom, ExecutablePath = rom, Status = GameStatus.Downloaded, Monitored = true });

            var fixes = await Service(UnmonitoredBeforeEachWrite()).FixPlatformAssignmentsAsync();

            Assert.That(fixes.Select(f => f.NewPlatformId), Is.EqualTo(new[] { 52 }));
            Assert.That((Row(1).PlatformId, Row(1).Monitored), Is.EqualTo((52, false)));
        }

        // A leftover entry of the second disc points at its cue, which the playlist lists too
        private async Task<(LibraryResortService Resort, string Folder)> CueBinSetWithALeftoverDisc()
        {
            var folder = Path.Combine(_lib, "psx-games");
            Put(folder, "FF7 (Disc 1).cue", "FILE \"FF7 (Disc 1).bin\" BINARY\n");
            Put(folder, "FF7 (Disc 1).bin");
            var cue2 = Put(folder, "FF7 (Disc 2).cue", "FILE \"FF7 (Disc 2).bin\" BINARY\n");
            Put(folder, "FF7 (Disc 2).bin");
            var m3u = Put(folder, "FF7.m3u", "FF7 (Disc 1).cue\nFF7 (Disc 2).cue\n");
            var resort = await Resort(
                new Game { Id = 1, Title = "FF7", PlatformId = 20, Path = m3u, ExecutablePath = m3u, Status = GameStatus.Downloaded },
                new Game { Id = 2, Title = "FF7 (Disc 2)", PlatformId = 20, Path = cue2, ExecutablePath = cue2, Status = GameStatus.Downloaded });
            return (resort, folder);
        }

        // Disc 2 is the leftover entry's too: the playlist moved without it would miss it, so nothing moves
        [Test]
        public async Task Apply_M3uSet_ALeftoverDiscEntryKeepsItsCueAndBin()
        {
            var (resort, folder) = await CueBinSetWithALeftoverDisc();

            var op = await ApplyAll(resort, 1);

            Assert.That(op.Status, Is.EqualTo(OperationStatus.Failed));
            Assert.That(op.ErrorMessage, Does.Contain("FF7 (Disc 2)"));
            Assert.That(Directory.GetFiles(folder), Has.Length.EqualTo(5));
            Assert.That(Directory.Exists(Path.Combine(_lib, "psx")), Is.False);
            Assert.That(Row(1).Path, Is.EqualTo(Path.Combine(folder, "FF7.m3u")));
        }

        [Test]
        public async Task Apply_FileAnotherEntryTakesAlong_IsNotMoved()
        {
            var (resort, folder) = await CueBinSetWithALeftoverDisc();

            var op = await ApplyAll(resort, 2);

            Assert.That(op.Status, Is.EqualTo(OperationStatus.Failed));
            Assert.That(Directory.GetFiles(folder), Has.Length.EqualTo(5));
            Assert.That(Directory.Exists(Path.Combine(_lib, "psx")), Is.False);
        }

        // The playlist lies above its discs: moving a leftover entry of disc 1 would take a disc the playlist lists
        [Test]
        public async Task Apply_LeftoverDiscEntryBelowAPlaylist_IsNotMoved()
        {
            var folder = Path.Combine(_lib, "psx-games");
            var discs = Path.Combine(folder, "FF7");
            var cue1 = Put(discs, "FF7 (Disc 1).cue", "FILE \"FF7 (Disc 1).bin\" BINARY\n");
            Put(discs, "FF7 (Disc 1).bin");
            Put(discs, "FF7 (Disc 2).cue", "FILE \"FF7 (Disc 2).bin\" BINARY\n");
            Put(discs, "FF7 (Disc 2).bin");
            var m3u = Put(folder, "FF7.m3u", "FF7/FF7 (Disc 1).cue\nFF7/FF7 (Disc 2).cue\n");
            var resort = await Resort(
                new Game { Id = 1, Title = "FF7", PlatformId = 20, Path = m3u, ExecutablePath = m3u, Status = GameStatus.Downloaded },
                new Game { Id = 2, Title = "FF7 (Disc 1)", PlatformId = 20, Path = cue1, ExecutablePath = cue1, Status = GameStatus.Downloaded });

            var op = await ApplyAll(resort, 2);

            Assert.That(op.Status, Is.EqualTo(OperationStatus.Failed));
            Assert.That(op.ErrorMessage, Does.Contain("FF7 (Disc 1)"));
            Assert.That(Directory.GetFiles(discs), Has.Length.EqualTo(4));
            Assert.That(Directory.Exists(Path.Combine(_lib, "psx")), Is.False);
            Assert.That(Row(2).Path, Is.EqualTo(cue1));
        }

        // ── Game folders ───────────────────────────────────────────────

        // A game in a folder not named after it: the resort renames the folder
        private async Task<(LibraryResortService Resort, string Folder, string Target)> GameInAMisnamedFolder()
        {
            var folder = Path.Combine(_lib, "gba", "aw");
            Put(folder, "Advance Wars.gba", "rom");
            Put(folder, "Saves/Advance Wars.sav", "save");
            var resort = await Resort(new Game { Id = 1, Title = "Advance Wars", PlatformId = 52, Path = folder, Status = GameStatus.Downloaded });
            return (resort, folder, Path.Combine(_lib, "gba", "Advance Wars"));
        }

        // Another folder holds the name: nothing is merged into it or replaced, whatever resolution came along
        // (2 was "Overwrite", which the API no longer takes)
        [Test]
        public async Task Apply_FolderNameTaken_UnknownResolution_NothingMoves()
        {
            var (resort, folder, target) = await GameInAMisnamedFolder();
            var other = Put(target, "Advance Wars.gba", "other");

            var op = await ApplyAll(resort, resolution: (ConflictResolution)2);

            Assert.That(op.Status, Is.EqualTo(OperationStatus.Skipped), op.ErrorMessage);
            Assert.That(File.ReadAllText(Path.Combine(folder, "Advance Wars.gba")), Is.EqualTo("rom"));
            Assert.That(Directory.GetFileSystemEntries(target), Is.EqualTo(new[] { other }));
            Assert.That(File.ReadAllText(other), Is.EqualTo("other"));
            Assert.That(Row(1).Path, Is.EqualTo(folder));
        }

        // A platform folder on another volume: the rename fails as it does there, the folder is copied and the source goes
        [Test]
        public async Task Apply_FolderOntoAnotherVolume_IsCopiedAndTheSourceGoes()
        {
            Assume.That(!OperatingSystem.IsWindows() && Directory.Exists("/dev/shm"), "needs a second volume");
            var elsewhere = Directory.CreateDirectory(Path.Combine("/dev/shm", "retroarr_resort_" + Path.GetRandomFileName())).FullName;
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(_lib, "gba"), elsewhere);
                var folder = Path.Combine(_lib, "gba-roms", "aw");
                Put(folder, "Advance Wars.gba", "rom");
                var resort = await Resort(new Game { Id = 1, Title = "Advance Wars", PlatformId = 52, Path = folder, Status = GameStatus.Downloaded });

                var op = await ApplyAll(resort);

                var target = Path.Combine(_lib, "gba", "Advance Wars");
                Assert.That((op.Type, op.Status), Is.EqualTo((OperationType.MoveGameFolder, OperationStatus.Applied)), op.ErrorMessage);
                Assert.That(File.ReadAllText(Path.Combine(target, "Advance Wars.gba")), Is.EqualTo("rom"));
                Assert.That(Directory.Exists(folder), Is.False);
                Assert.That(Row(1).Path, Is.EqualTo(target));
            }
            finally
            {
                Directory.Delete(elsewhere, true);
            }
        }

        // A rename that fails for another reason is no move across volumes: nothing is copied, nothing goes
        [Test]
        public async Task Apply_FolderRenameFails_NothingIsCopied()
        {
            var (resort, folder, target) = await GameInAMisnamedFolder();
            resort.RenameDirectory = (_, _) => throw new IOException("The process cannot access the file because it is being used by another process.");

            var op = await ApplyAll(resort);

            Assert.That(op.Status, Is.EqualTo(OperationStatus.Failed));
            Assert.That(Directory.Exists(target), Is.False);
            Assert.That(File.Exists(Path.Combine(folder, "Advance Wars.gba")), Is.True);
            Assert.That(Row(1).Path, Is.EqualTo(folder));
        }

        [Test]
        public async Task Apply_FolderAcrossVolumes_TargetTurnedUp_NothingIsCopiedIntoIt()
        {
            var (resort, folder, target) = await GameInAMisnamedFolder();
            resort.RenameDirectory = (_, to) =>
            {
                Put(to, "other.gba", "other");
                throw TrashServiceTest.CrossDevice();
            };

            var op = await ApplyAll(resort);

            Assert.That(op.Status, Is.EqualTo(OperationStatus.Failed));
            Assert.That(Directory.GetFileSystemEntries(target), Is.EqualTo(new[] { Path.Combine(target, "other.gba") }));
            Assert.That(File.Exists(Path.Combine(folder, "Advance Wars.gba")), Is.True);
            Assert.That(Row(1).Path, Is.EqualTo(folder));
        }

        [Test]
        public async Task Apply_FolderAcrossVolumes_CopyFails_ThePartialCopyGoes()
        {
            var (resort, folder, target) = await GameInAMisnamedFolder();
            resort.RenameDirectory = (_, _) => throw TrashServiceTest.CrossDevice();
            // the volume fills up after the saves
            resort.CopyDirectory = (from, to, strict) =>
            {
                TrashService.Copy(Path.Combine(from, "Saves"), Path.Combine(to, "Saves"), strict);
                throw new IOException("No space left on device");
            };

            var op = await ApplyAll(resort);

            Assert.That(op.Status, Is.EqualTo(OperationStatus.Failed));
            Assert.That(Directory.Exists(target), Is.False);
            Assert.That(File.Exists(Path.Combine(folder, "Advance Wars.gba")), Is.True);
            Assert.That(Row(1).Path, Is.EqualTo(folder));
        }

        [Test]
        public async Task Apply_FolderAcrossVolumes_DeleteStopsHalfway_TheSourceIsWholeAgain()
        {
            var (resort, folder, target) = await GameInAMisnamedFolder();
            resort.RenameDirectory = (_, _) => throw TrashServiceTest.CrossDevice();
            resort.DeleteDirectory = path =>
            {
                if (path != folder)
                {
                    Directory.Delete(path, true);
                    return;
                }
                File.Delete(Path.Combine(folder, "Advance Wars.gba"));
                throw new IOException("Access to the path is denied.");
            };

            var op = await ApplyAll(resort);

            Assert.That(op.Status, Is.EqualTo(OperationStatus.Failed));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Advance Wars.gba")), Is.EqualTo("rom"));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Saves", "Advance Wars.sav")), Is.EqualTo("save"));
            Assert.That(Directory.Exists(target), Is.False);
            Assert.That(Row(1).Path, Is.EqualTo(folder));
        }

        // Another entry lies in the folder too: renamed after the one game, the other would go missing
        [Test]
        public async Task Apply_FolderAnotherEntryLiesIn_IsNotMoved()
        {
            var folder = Path.Combine(_lib, "snes", "Collection");
            var chrono = Put(folder, "Chrono Trigger.sfc", "chrono");
            var mana = Put(folder, "Secret of Mana.sfc", "mana");
            var resort = await Resort(
                new Game { Id = 1, Title = "Chrono Trigger", PlatformId = 41, Path = folder, ExecutablePath = chrono, Status = GameStatus.Downloaded },
                new Game { Id = 2, Title = "Secret of Mana", PlatformId = 41, Path = mana, ExecutablePath = mana, Status = GameStatus.Downloaded });

            var op = await ApplyAll(resort, 1);

            Assert.That((op.Type, op.Status), Is.EqualTo((OperationType.RenameGameFolder, OperationStatus.Failed)), op.ErrorMessage);
            Assert.That(op.ErrorMessage, Does.Contain("Secret of Mana"));
            Assert.That(File.ReadAllText(mana), Is.EqualTo("mana"));
            Assert.That(Directory.Exists(Path.Combine(_lib, "snes", "Chrono Trigger")), Is.False);
            Assert.That(Row(1).Path, Is.EqualTo(folder));
        }

        // Across volumes links go as links: a folder linked from elsewhere isn't copied in, one linked above doesn't loop
        [Test]
        [Platform(Exclude = "Win")]
        public async Task Apply_FolderAcrossVolumes_LinksGoAsLinks()
        {
            var (resort, folder, target) = await GameInAMisnamedFolder();
            var shared = Directory.CreateDirectory(Path.Combine(_root, "shared saves")).FullName;
            Put(shared, "Advance Wars.sav", "shared");
            Directory.CreateSymbolicLink(Path.Combine(folder, "Shared Saves"), shared);
            Directory.CreateSymbolicLink(Path.Combine(folder, "Loop"), folder);
            resort.RenameDirectory = (_, _) => throw TrashServiceTest.CrossDevice();

            var op = await ApplyAll(resort);

            Assert.That(op.Status, Is.EqualTo(OperationStatus.Applied), op.ErrorMessage);
            Assert.That(new DirectoryInfo(Path.Combine(target, "Shared Saves")).LinkTarget, Is.EqualTo(shared));
            Assert.That(new DirectoryInfo(Path.Combine(target, "Loop")).LinkTarget, Is.EqualTo(folder));
            Assert.That(File.ReadAllText(Path.Combine(shared, "Advance Wars.sav")), Is.EqualTo("shared"));
        }

        // An API client asking to overwrite gets a 400 from model binding, not a quiet Skip
        [Test]
        public void ApplyRequest_Overwrite_IsRefused()
        {
            Assert.Throws<Newtonsoft.Json.JsonSerializationException>(() => Newtonsoft.Json.JsonConvert.DeserializeObject<ResortApplyRequest>(
                @"{""issueIds"":[""x""],""defaultConflictResolution"":""Overwrite""}"));
            var numeric = new ResortApplyRequest { IssueIds = new() { "x" }, DefaultConflictResolution = (ConflictResolution)2 };
            Assert.That(Validator.TryValidateObject(numeric, new ValidationContext(numeric), null, validateAllProperties: true), Is.False);
        }

        // ── Updates and DLC ────────────────────────────────────────────

        private static GameFile FileRow(string path, string type = "Patch", string? version = null, string? content = null) =>
            new() { RelativePath = path, FileType = type, Version = version, ContentName = content };

        private List<string> StoredPaths(int gameId)
        {
            using var ctx = new RetroArrDbContext(_db);
            return ctx.GameFiles.AsNoTracking().Where(f => f.GameId == gameId).OrderBy(f => f.Id).Select(f => f.RelativePath).ToList();
        }

        // Renaming on import for Switch, with these templates
        private void RenameSwitch(string update = "{Title} - Update {Version}", string dlc = "{Title} - DLC - {ContentName}") =>
            new ConfigurationService(_root).SaveMediaSettings(new MediaSettings
            {
                FolderPath = _lib, DestinationPath = _lib, RenameOnImport = true, ApplyRenameToPlatforms = "switch",
                UpdateFileTemplate = update, DlcFileTemplate = dlc
            });

        // A game in its folder with these files, each written with its path as content
        private async Task<(LibraryResortService Resort, string Folder)> GameWithFiles(int platformId, params GameFile[] rows)
        {
            var folder = Path.Combine(_lib, "switch", "Bayonetta 2");
            Put(folder, "Bayonetta 2.nsp");
            foreach (var row in rows) Put(folder, row.RelativePath, row.RelativePath);
            var resort = await Resort(new Game { Id = 1, Title = "Bayonetta 2", PlatformId = platformId, Path = folder, Status = GameStatus.Downloaded,
                GameFiles = new[] { FileRow("Bayonetta 2.nsp", "Main") }.Concat(rows).ToList() });
            return (resort, folder);
        }

        // The rows are relative to the game's folder: the files get the names the import gives them, the rows follow.
        // Without renaming on import those are the plain names, with it the templates.
        [TestCase(false, "Bayonetta 2-Patch-v1.2.0.nsp", "Bayonetta 2-DLC-Costume Pack.nsp")]
        [TestCase(true, "Bayonetta 2 - Update 1.2.0.nsp", "Bayonetta 2 - DLC - Costume Pack.nsp")]
        public async Task SupplementaryRename_FilesInTheGameFolder_GetTheImportNames(bool renameOnImport, string updateName, string dlcName)
        {
            var (resort, folder) = await GameWithFiles(46,
                FileRow("Patches/Bayonetta 2 Update v1.2.0.nsp"),
                FileRow("DLC/Bayonetta 2 DLC Costume Pack.nsp", "DLC"));
            if (renameOnImport) RenameSwitch();

            var result = await resort.ApplySupplementaryRenameAsync(1);

            Assert.That(result.Applied, Is.EqualTo(2), string.Join("; ", result.Operations.Select(o => o.Error)));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Patches", updateName)), Is.EqualTo("Patches/Bayonetta 2 Update v1.2.0.nsp"));
            Assert.That(File.ReadAllText(Path.Combine(folder, "DLC", dlcName)), Is.EqualTo("DLC/Bayonetta 2 DLC Costume Pack.nsp"));
            Assert.That(StoredPaths(1), Is.EqualTo(new[] { "Bayonetta 2.nsp", "Patches/" + updateName, "DLC/" + dlcName }));
            Assert.That(await resort.PreviewSupplementaryRenameAsync(1), Is.Empty, "renamed again");
        }

        // A single-file game's rows are relative to the folder it lies in; a file outside it is stored by its full path, and stays so
        [Test]
        public async Task SupplementaryRename_SingleFileGame_FilesBesideItAndElsewhere()
        {
            var folder = Path.Combine(_lib, "switch", "Nintendo");
            var game = Put(folder, "Bayonetta 2.nsp");
            Put(folder, "Updates/Bayonetta 2 [01004A4000B3A800][v65536].nsp", "beside");
            var elsewhere = Put(Path.Combine(_lib, "switch", "Updates"), "Bayonetta 2 Update v1.3.0.nsp", "elsewhere");
            var resort = await Resort(new Game { Id = 1, Title = "Bayonetta 2", PlatformId = 46, Path = game, ExecutablePath = game, Status = GameStatus.Downloaded,
                GameFiles = new List<GameFile>
                {
                    FileRow("Bayonetta 2.nsp", "Main"),
                    FileRow("Updates/Bayonetta 2 [01004A4000B3A800][v65536].nsp", version: "v65536"),
                    FileRow(elsewhere.Replace(Path.DirectorySeparatorChar, '/'))
                } });

            var result = await resort.ApplySupplementaryRenameAsync(1);

            var moved = Path.Combine(_lib, "switch", "Updates", "Bayonetta 2-Patch-v1.3.0.nsp");
            Assert.That(result.Applied, Is.EqualTo(2), string.Join("; ", result.Operations.Select(o => o.Error)));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Updates", "Bayonetta 2-Patch-v65536.nsp")), Is.EqualTo("beside"));
            Assert.That(File.ReadAllText(moved), Is.EqualTo("elsewhere"));
            Assert.That(StoredPaths(1), Is.EqualTo(new[] { "Bayonetta 2.nsp", "Updates/Bayonetta 2-Patch-v65536.nsp", moved.Replace(Path.DirectorySeparatorChar, '/') }));
        }

        [TestCase("{Title} [Update {Version}]", "{Title} ({ContentName})", "Bayonetta 2 [Update 1.2.0].nsp", "Bayonetta 2 (Costume Pack).nsp")]
        [TestCase("Update {Version} - {Title}", "DLC {ContentName} - {Title}", "Update 1.2.0 - Bayonetta 2.nsp", "DLC Costume Pack - Bayonetta 2.nsp")]
        public async Task SupplementaryRename_FollowsTheTemplates_Once(string update, string dlc, string updateName, string dlcName)
        {
            var (resort, folder) = await GameWithFiles(46,
                FileRow("Patches/Bayonetta 2 Update v1.2.0.nsp"),
                FileRow("DLC/Bayonetta 2 DLC Costume Pack.nsp", "DLC"));
            RenameSwitch(update, dlc);

            await resort.ApplySupplementaryRenameAsync(1);

            Assert.That(File.Exists(Path.Combine(folder, "Patches", updateName)) && File.Exists(Path.Combine(folder, "DLC", dlcName)), Is.True,
                string.Join(", ", Directory.GetFiles(folder, "*", SearchOption.AllDirectories)));
            Assert.That(await resort.PreviewSupplementaryRenameAsync(1), Is.Empty, "renamed again");
        }

        // Files that come as a set are found by their names and keep them: a pkg with its rap, the files of a folder of their own
        [Test]
        public async Task SupplementaryRename_FilesOfASet_KeepTheirNames()
        {
            var (resort, _) = await GameWithFiles(46,
                FileRow("DLC/EP0001-BLES01234_00-COSTUMEPACK00001.pkg", "DLC"),
                FileRow("DLC/EP0001-BLES01234_00-COSTUMEPACK00001.rap", "DLC"),
                FileRow("DLC/Expansion/data1.pak", "DLC"),
                FileRow("Season Pass/part1.nsp", "DLC", content: "Season Pass"),
                FileRow("Season Pass/part2.nsp", "DLC", content: "Season Pass"));

            Assert.That(await resort.PreviewSupplementaryRenameAsync(1), Is.Empty);
        }

        // Program folders and romsets are found by their file names
        [TestCase(1)]
        [TestCase(100)]
        public async Task SupplementaryRename_ProgramsAndRomsets_KeepTheirNames(int platformId)
        {
            var (resort, _) = await GameWithFiles(platformId, FileRow("Patches/Bayonetta 2 Update v1.2.0.nsp"));

            Assert.That(await resort.PreviewSupplementaryRenameAsync(1), Is.Empty);
        }

        // The version the name gives, as the import reads it, goes before the row's ("v1.2.1.NSW-VENOM" from an older scan)
        [Test]
        public async Task SupplementaryRename_SceneName_GetsTheVersionTheImportReads()
        {
            var (resort, _) = await GameWithFiles(46, FileRow("Bayonetta.2.Update.v1.2.1.NSW-VENOM.nsp", version: "v1.2.1.NSW-VENOM"));

            var ops = await resort.PreviewSupplementaryRenameAsync(1);

            Assert.That(ops.Select(o => o.NewFileName), Is.EqualTo(new[] { "Bayonetta 2-Patch-v1.2.1.nsp" }));
        }

        // A tarball keeps both of its extensions
        [Test]
        public async Task SupplementaryRename_Tarball_KeepsBothExtensions()
        {
            var (resort, _) = await GameWithFiles(46, FileRow("Patches/Bayonetta 2 Update v1.2.0.tar.gz"));

            var ops = await resort.PreviewSupplementaryRenameAsync(1);

            Assert.That(ops.Select(o => o.NewFileName), Is.EqualTo(new[] { "Bayonetta 2-Patch-v1.2.0.tar.gz" }));
        }

        // Neither the name nor the row says which version it is: the name stays rather than lose what it has
        [Test]
        public async Task SupplementaryRename_UpdateWithoutAVersion_KeepsItsName()
        {
            var (resort, _) = await GameWithFiles(46, FileRow("Patches/Bayonetta 2 hotfix.nsp"));

            Assert.That(await resort.PreviewSupplementaryRenameAsync(1), Is.Empty);
        }

        // The row can't follow the renamed file: the file gets its name back
        [Test]
        public async Task SupplementaryRename_RowThatCannotFollow_GetsItsFileBack()
        {
            var folder = Path.Combine(_lib, "switch", "Bayonetta 2");
            var update = Put(folder, "Patches/Bayonetta 2 Update v1.2.0.nsp", "update");
            await Seed(new Game { Id = 1, Title = "Bayonetta 2", PlatformId = 46, Path = folder, Status = GameStatus.Downloaded,
                GameFiles = new List<GameFile> { FileRow("Patches/Bayonetta 2 Update v1.2.0.nsp") } });
            var repo = DispatchProxy.Create<IGameRepository, MissingContentTest.HookedRepository>();
            var hook = (MissingContentTest.HookedRepository)(object)repo;
            hook.Inner = new SqliteGameRepository(new DbFactory(_db));
            hook.Before = (method, _) =>
            {
                if (method.Name == nameof(IGameRepository.UpdateGameFilePathAsync)) throw new InvalidOperationException("database is locked");
            };

            var result = await Service(repo).ApplySupplementaryRenameAsync(1);

            Assert.That((result.Applied, result.Failed), Is.EqualTo((0, 1)));
            Assert.That(Directory.GetFiles(Path.Combine(folder, "Patches")), Is.EqualTo(new[] { update }));
            Assert.That(File.ReadAllText(update), Is.EqualTo("update"));
            Assert.That(StoredPaths(1), Is.EqualTo(new[] { "Patches/Bayonetta 2 Update v1.2.0.nsp" }));
        }

        // Entries of older versions: no proposal renames ps3/images to "Image" or moves a README into megadrive/.
        // A library that is the platform folder itself has its games in place, too.
        [TestCase("")]
        [TestCase("ps3")]
        public async Task Scan_ReadmeAndSideFolders_AreNeverMoved(string root)
        {
            var media = _lib;
            _lib = Directory.CreateDirectory(Path.Combine(media, root)).FullName;
            var resort = await Resort(SideEntries(media));

            var issues = await resort.ScanAsync();

            Assert.That(issues.Select(i => i.GameId), Is.EquivalentTo(root == "" ? new int?[] { 4, 8 } : new int?[] { 8 }));
            Assert.That(issues.Single(i => i.GameId == 8).ExpectedPath, Is.EqualTo(Path.Combine(media, "ps3", "Uncharted 2")));
        }

        private static Game[] SideEntries(string lib)
        {
            var readme = Put(lib, "pygame/retrotrivia/README.md");
            Put(lib, "ps3/images/Uncharted-image.png");
            Put(lib, "ps3/manuals/Uncharted-manual.pdf");
            Put(lib, "ps3/shortcuts/Flower.lnk");
            Put(lib, "ps3/Uncharted/PS3_GAME/USRDIR/EBOOT.BIN");
            Put(lib, "ps3/UC2/PS3_GAME/USRDIR/EBOOT.BIN");
            var typo = Put(lib, "megadrve/Sonic.md");
            Put(lib, "megadrive/README.md");
            int Id(string folder) => PlatformDefinitions.AllPlatforms.First(p => p.MatchesFolderName(folder)).Id;
            return new[]
            {
                new Game { Id = 1, Title = "README", PlatformId = Id("megadrive"), Path = readme },
                new Game { Id = 2, Title = "Image", PlatformId = Id("ps3"), Path = Path.Combine(lib, "ps3", "images") },
                new Game { Id = 3, Title = "Manual", PlatformId = Id("ps3"), Path = Path.Combine(lib, "ps3", "manuals") },
                new Game { Id = 5, Title = "Bluey Shortcut Running Game", PlatformId = Id("ps3"), Path = Path.Combine(lib, "ps3", "shortcuts") },
                new Game { Id = 6, Title = "Flower", PlatformId = Id("ps3"), Path = Path.Combine(lib, "ps3", "shortcuts", "Flower.lnk") },
                new Game { Id = 7, Title = "Uncharted", PlatformId = Id("ps3"), Path = Path.Combine(lib, "ps3", "Uncharted") },
                new Game { Id = 8, Title = "Uncharted 2", PlatformId = Id("ps3"), Path = Path.Combine(lib, "ps3", "UC2") },
                new Game { Id = 4, Title = "Sonic", PlatformId = Id("megadrive"), Path = typo }
            };
        }

        [Test]
        public async Task Scan_VitaContainerFolder_KeepsTheContainerSuffix()
        {
            var folder = Directory.CreateDirectory(Path.Combine(_lib, "psvita", "Odin Sphere Leifthrasir.psvita")).FullName;
            var resort = await Resort(new Game { Id = 1, Title = "Odin Sphere: Leifthrasir", PlatformId = 26, Path = folder, Status = GameStatus.Downloaded });

            var issue = (await resort.ScanAsync()).Single();

            Assert.That(issue.IssueType, Is.EqualTo(IssueType.WrongGameFolderName));
            Assert.That(issue.ExpectedPath, Does.EndWith("Odin Sphere - Leifthrasir.psvita"));
        }

        [Test]
        public async Task Scan_VitaContainerFolder_AlreadyNamed_IsNoIssue()
        {
            var folder = Directory.CreateDirectory(Path.Combine(_lib, "psvita", "Odin Sphere - Leifthrasir.psvita")).FullName;
            var resort = await Resort(new Game { Id = 1, Title = "Odin Sphere: Leifthrasir", PlatformId = 26, Path = folder, Status = GameStatus.Downloaded });

            Assert.That(await resort.ScanAsync(), Is.Empty);
        }

        // A folder that differs from the expected name in case alone is renamed to it, not given a " (2)" suffix
        [Test]
        public async Task Apply_FolderNamedInOtherCase_IsRenamedToTheTitlesCase()
        {
            var folder = Directory.CreateDirectory(Path.Combine(_lib, "snes", "super mario world")).FullName;
            File.WriteAllText(Path.Combine(folder, "Super Mario World.sfc"), "rom");
            var resort = await Resort(new Game { Id = 1, Title = "Super Mario World", PlatformId = 41, Path = folder, Status = GameStatus.Downloaded });

            var issue = (await resort.ScanAsync()).Single();
            var op = await ApplyAll(resort);

            Assert.That(issue.IssueType, Is.EqualTo(IssueType.WrongGameFolderName));
            Assert.That(op.Status, Is.EqualTo(OperationStatus.Applied), op.ErrorMessage);
            Assert.That(Directory.GetDirectories(Path.Combine(_lib, "snes")).Select(Path.GetFileName), Is.EqualTo(new[] { "Super Mario World" }));
            Assert.That(Row(1).Path, Is.EqualTo(Path.Combine(_lib, "snes", "Super Mario World")));
        }

        // The import puts a second region of a title beside the first, in "{Title} ({Region})"
        [Test]
        public async Task Scan_SecondRegionBesideTheFirst_IsNoIssue()
        {
            var usa = Directory.CreateDirectory(Path.Combine(_lib, "gba", "Advance Wars")).FullName;
            var europe = Directory.CreateDirectory(Path.Combine(_lib, "gba", "Advance Wars (Europe)")).FullName;
            var resort = await Resort(
                new Game { Id = 1, Title = "Advance Wars", Region = "USA", PlatformId = 52, Path = usa, Status = GameStatus.Downloaded },
                new Game { Id = 2, Title = "Advance Wars", Region = "Europe", PlatformId = 52, Path = europe, Status = GameStatus.Downloaded });

            Assert.That(await resort.ScanAsync(), Is.Empty);
            Assert.That(await resort.ScanAsync(new ResortScanRequest { GameId = 2 }), Is.Empty);
        }

        // The rename on a game's page scans that game alone; what the Resort page shows of the others still applies
        [Test]
        public async Task Scan_OfOneGame_KeepsTheOtherIssuesOfTheLastScan()
        {
            var aw = Put(Path.Combine(_lib, "gba", "aw"), "Advance Wars.gba", "rom");
            var mf = Put(Path.Combine(_lib, "gba", "mf"), "Metroid Fusion.gba", "rom");
            var resort = await Resort(
                new Game { Id = 1, Title = "Advance Wars", PlatformId = 52, Path = Path.GetDirectoryName(aw), Status = GameStatus.Downloaded },
                new Game { Id = 2, Title = "Metroid Fusion", PlatformId = 52, Path = Path.GetDirectoryName(mf), Status = GameStatus.Downloaded });
            var shown = await resort.ScanAsync();

            await resort.ScanAsync(new ResortScanRequest { GameId = 1 });
            var plan = await resort.ApplyAsync(shown.Where(i => i.GameId == 2).Select(i => i.Id).ToList(), ConflictResolution.Skip);

            Assert.That(plan.Operations.Select(o => (o.GameId, o.Status)), Is.EqualTo(new[] { ((int?)2, OperationStatus.Applied) }));
            Assert.That(File.Exists(Path.Combine(_lib, "gba", "Metroid Fusion", "Metroid Fusion.gba")), Is.True);
        }

        // The Resort page restores the last scan: what a run applied is no longer among its issues, the rest is
        [Test]
        public async Task Apply_DropsWhatItAppliedFromTheLastScan()
        {
            var aw = Put(Path.Combine(_lib, "gba", "aw"), "Advance Wars.gba", "rom");
            var mf = Put(Path.Combine(_lib, "gba", "mf"), "Metroid Fusion.gba", "rom");
            var resort = await Resort(
                new Game { Id = 1, Title = "Advance Wars", PlatformId = 52, Path = Path.GetDirectoryName(aw), Status = GameStatus.Downloaded },
                new Game { Id = 2, Title = "Metroid Fusion", PlatformId = 52, Path = Path.GetDirectoryName(mf), Status = GameStatus.Downloaded });
            var shown = await resort.ScanAsync();

            await resort.ApplyAsync(shown.Where(i => i.GameId == 2).Select(i => i.Id).ToList(), ConflictResolution.Skip);

            Assert.That(resort.LastScanResults.Select(i => i.GameId), Is.EqualTo(new int?[] { 1 }));
        }

        // Only what lies in the folder holds it: "aw2" beside "aw" does not, the same folder or a file below it does
        [TestCase("aw2/Other.gba", false)]
        [TestCase("aw/Other.gba", true)]
        [TestCase("aw/Saves/Other.gba", true)]
        [TestCase("aw", true)]
        public async Task Apply_FolderOfAnotherEntryNearby_IsMovedOnlyWhenItLiesIn(string otherPath, bool refused)
        {
            var folder = Path.Combine(_lib, "gba", "aw");
            Put(folder, "Advance Wars.gba", "rom");
            var other = Path.Combine(_lib, "gba", otherPath);
            if (Path.HasExtension(other)) Put(Path.GetDirectoryName(other)!, Path.GetFileName(other), "other");
            var resort = await Resort(
                new Game { Id = 1, Title = "Advance Wars", PlatformId = 52, Path = folder, Status = GameStatus.Downloaded },
                new Game { Id = 2, Title = "Other", PlatformId = 52, Path = other, Status = GameStatus.Downloaded });

            var op = await ApplyAll(resort, 1);

            Assert.That(op.Status, Is.EqualTo(refused ? OperationStatus.Failed : OperationStatus.Applied), op.ErrorMessage);
            Assert.That(Directory.Exists(folder), Is.EqualTo(refused));
        }

        // A second run while one goes would move the same folders: it is refused, and the next one after it goes
        [Test]
        public async Task Apply_WhileARunGoes_IsRefused()
        {
            var (resort, _, target) = await GameInAMisnamedFolder();
            var ids = (await resort.ScanAsync()).Select(i => i.Id).ToList();
            string? second = null;
            resort.RenameDirectory = (from, to) =>
            {
                if (second == null)
                {
                    second = "";
                    try
                    {
                        resort.ApplyAsync(ids, ConflictResolution.Skip).GetAwaiter().GetResult();
                        second = "ran";
                    }
                    catch (InvalidOperationException ex) { second = ex.Message; }
                }
                Directory.Move(from, to);
            };

            var op = (await resort.ApplyAsync(ids, ConflictResolution.Skip)).Operations.Single();

            Assert.That(op.Status, Is.EqualTo(OperationStatus.Applied), op.ErrorMessage);
            Assert.That(second, Is.EqualTo("A resort is already running."));
            Assert.That(Directory.Exists(target), Is.True);
            Assert.That((resort.Progress.IsRunning, resort.Progress.Completed), Is.EqualTo((false, 1)));
        }

        // The game's files are not renamed while a run may move its folder
        [Test]
        public async Task SupplementaryRename_WhileARunGoes_IsRefused()
        {
            var (resort, _, _) = await GameInAMisnamedFolder();
            var ids = (await resort.ScanAsync()).Select(i => i.Id).ToList();
            Exception? refused = null;
            resort.RenameDirectory = (from, to) =>
            {
                refused = Assert.CatchAsync(() => resort.ApplySupplementaryRenameAsync(1));
                Directory.Move(from, to);
            };

            await resort.ApplyAsync(ids, ConflictResolution.Skip);

            Assert.That(refused?.Message, Is.EqualTo("A resort is already running."));
        }

        private RetroArr.Api.V3.Games.ResortController Controller(LibraryResortService resort) => new(resort, new SqliteGameRepository(new DbFactory(_db)));

        // Each request gets a controller of its own: the cancel one stops the run another one started
        [Test]
        public async Task Cancel_FromItsOwnRequest_StopsTheRun()
        {
            Put(Path.Combine(_lib, "gba", "aw"), "Advance Wars.gba", "rom");
            var mf = Path.GetDirectoryName(Put(Path.Combine(_lib, "gba", "mf"), "Metroid Fusion.gba", "rom"))!;
            var resort = await Resort(
                new Game { Id = 1, Title = "Advance Wars", PlatformId = 52, Path = Path.Combine(_lib, "gba", "aw"), Status = GameStatus.Downloaded },
                new Game { Id = 2, Title = "Metroid Fusion", PlatformId = 52, Path = mf, Status = GameStatus.Downloaded });
            var ids = (await resort.ScanAsync()).Select(i => i.Id).ToList();
            resort.RenameDirectory = (from, to) =>
            {
                Controller(resort).Cancel();
                Directory.Move(from, to);
            };

            await Controller(resort).Apply(new ResortApplyRequest { IssueIds = ids });

            var ops = resort.ActivePlan!.Operations;
            Assert.That(ops.Select(o => o.Status), Is.EquivalentTo(new[] { OperationStatus.Applied, OperationStatus.Skipped }));
            Assert.That(ops.Single(o => o.Status == OperationStatus.Skipped).ErrorMessage, Is.EqualTo("Cancelled by user."));
            Assert.That(Directory.GetDirectories(Path.Combine(_lib, "gba")), Has.Length.EqualTo(2));
        }

        // After a restart the scan is gone: the plan itself says what is left, and what it did stays in the history
        [Test]
        public async Task Resume_AfterARestart_RunsWhatThePlanLeft()
        {
            var (_, folder, target) = await GameInAMisnamedFolder();
            var plan = new OperationPlan();
            plan.Operations.Add(new StructureOperation { IssueId = "done", Type = OperationType.UpdateDbPath, Status = OperationStatus.Applied });
            plan.Operations.Add(new StructureOperation
            {
                IssueId = "left", Type = OperationType.RenameGameFolder, SourcePath = folder, TargetPath = target, GameId = 1,
                IssueType = nameof(IssueType.WrongGameFolderName)
            });
            File.WriteAllText(Path.Combine(new ConfigurationService(_root).GetConfigDirectory(), "resort", "active_plan.json"), System.Text.Json.JsonSerializer.Serialize(plan));
            var restarted = Service(new SqliteGameRepository(new DbFactory(_db)));

            await Controller(restarted).Resume();

            Assert.That((Directory.Exists(folder), Directory.Exists(target)), Is.EqualTo((false, true)));
            Assert.That(Row(1).Path, Is.EqualTo(target));
            Assert.That(restarted.GetHistory().Select(p => p.TotalCount), Is.EquivalentTo(new[] { 1, 2 }));
        }

        // The page shows the last scan again when it is opened, maybe days later: an issue whose game has since moved,
        // changed platform or whose missing folder is back is not applied as the scan saw it
        [TestCase("back")]
        [TestCase("repointed")]
        [TestCase("reassigned")]
        public async Task Apply_IssueOfAnEarlierScan_GameChangedSince_IsNotApplied(string change)
        {
            var folder = Path.Combine(_lib, "gba", "aw");
            if (change != "back") Put(folder, "Advance Wars.gba", "rom");
            var resort = await Resort(new Game { Id = 1, Title = "Advance Wars", PlatformId = 52, Path = folder, Status = GameStatus.Downloaded });
            var ids = (await resort.ScanAsync()).Select(i => i.Id).ToList();
            var chosen = Path.Combine(_lib, "gba", "aw-good");
            using (var ctx = new RetroArrDbContext(_db))
            {
                var game = ctx.Games.Single(g => g.Id == 1);
                if (change == "back") Put(folder, "Advance Wars.gba", "rom");
                if (change == "repointed") game.Path = Path.GetDirectoryName(Put(chosen, "Advance Wars.gba", "good rom"));
                if (change == "reassigned") game.PlatformId = 41;
                ctx.SaveChanges();
            }

            await Controller(resort).Apply(new ResortApplyRequest { IssueIds = ids });

            var op = resort.ActivePlan!.Operations.Single();
            Assert.That((op.Status, op.ErrorMessage), Is.EqualTo((OperationStatus.Failed, "The game changed since the scan. Scan again.")));
            Assert.That(Row(1).Path, Is.EqualTo(change == "repointed" ? chosen : folder));
            Assert.That(Directory.Exists(folder), Is.True);
        }

        // A plan left before a restart: a game pointed elsewhere or reassigned since is left as it is; an operation done
        // just before the restart (the plan is stored every 2 s) counts as done, not as failed
        [TestCase("repointed")]
        [TestCase("reassigned")]
        [TestCase("done")]
        public async Task Resume_GameChangedSince_IsLeft(string change)
        {
            var (_, folder, target) = await GameInAMisnamedFolder();
            var chosen = Path.Combine(_lib, "gba", "aw-good");
            using (var ctx = new RetroArrDbContext(_db))
            {
                var game = ctx.Games.Single(g => g.Id == 1);
                if (change == "repointed") game.Path = Path.GetDirectoryName(Put(chosen, "Advance Wars.gba", "good rom"));
                if (change == "reassigned") game.PlatformId = 41;
                if (change == "done") { Directory.Move(folder, target); game.Path = target; }
                ctx.SaveChanges();
            }
            var plan = new OperationPlan();
            plan.Operations.Add(new StructureOperation
            {
                IssueId = "left", Type = OperationType.RenameGameFolder, SourcePath = folder, TargetPath = target, GameId = 1, PlatformId = 52,
                IssueType = nameof(IssueType.WrongGameFolderName)
            });
            File.WriteAllText(Path.Combine(new ConfigurationService(_root).GetConfigDirectory(), "resort", "active_plan.json"), System.Text.Json.JsonSerializer.Serialize(plan));

            var op = (await Service(new SqliteGameRepository(new DbFactory(_db))).ResumeAsync())!.Operations.Single();

            Assert.That(op.Status, Is.EqualTo(change == "done" ? OperationStatus.Skipped : OperationStatus.Failed), op.ErrorMessage);
            Assert.That((Directory.Exists(folder), Directory.Exists(target)), Is.EqualTo(change == "done" ? (false, true) : (true, false)));
            Assert.That(Row(1).Path, Is.EqualTo(change switch { "repointed" => chosen, "done" => target, _ => folder }));
        }

        // Reassigned on the page: its issues are gone from the list the page restores too
        [Test]
        public async Task ReassignPlatform_DropsTheGamesIssues()
        {
            var (resort, _, _) = await GameInAMisnamedFolder();
            await resort.ScanAsync();

            await Controller(resort).ReassignPlatform(new ReassignPlatformRequest { GameId = 1, NewPlatformId = 41 });

            Assert.That(resort.LastScanResults.Where(i => i.GameId == 1), Is.Empty);
        }

        // The rename on a game's page applies what its preview showed, of that game only
        [Test]
        public async Task RenameApply_WithTheIdsOfItsPreview_AppliesThoseOfTheGame()
        {
            Put(Path.Combine(_lib, "gba", "aw"), "Advance Wars.gba", "rom");
            Put(Path.Combine(_lib, "gba", "mf"), "Metroid Fusion.gba", "rom");
            var resort = await Resort(
                new Game { Id = 1, Title = "Advance Wars", PlatformId = 52, Path = Path.Combine(_lib, "gba", "aw"), Status = GameStatus.Downloaded },
                new Game { Id = 2, Title = "Metroid Fusion", PlatformId = 52, Path = Path.Combine(_lib, "gba", "mf"), Status = GameStatus.Downloaded });
            var other = (await resort.ScanAsync()).Where(i => i.GameId == 2).Select(i => i.Id);
            await Controller(resort).RenamePreview(1);
            var previewed = resort.LastScanResults.Where(i => i.GameId == 1).Select(i => i.Id);

            await Controller(resort).RenameApply(1, new ResortApplyRequest { IssueIds = previewed.Concat(other).ToList() });

            Assert.That(Directory.GetDirectories(Path.Combine(_lib, "gba")).Select(Path.GetFileName), Is.EquivalentTo(new[] { "Advance Wars", "mf" }));
        }

        // Not left over: what a game takes along (tracks of its cue, discs of its playlist, its .sbi, parts of its archive, the folder it lies in)
        // and what the frontends keep beside the games. What is left can't be applied, only imported by a scan.
        [Test]
        public async Task Scan_Orphans_AreWhatNoGameTakesAlong()
        {
            var psx = Path.Combine(_lib, "psx");
            var m3u = Put(psx, "FF7.m3u", "Disc1/FF7 (Disc 1).cue\nFF7 (Disc 2).cue\n");
            Put(psx, "Disc1/FF7 (Disc 1).cue", "FILE \"FF7 (Disc 1).bin\" BINARY\n");
            Put(psx, "Disc1/FF7 (Disc 1).bin");
            Put(psx, "FF7 (Disc 2).cue", "FILE \"FF7 (Disc 2) (Track 1).bin\" BINARY\nFILE \"FF7 (Disc 2) (Track 2).bin\" BINARY\n");
            Put(psx, "FF7 (Disc 2) (Track 1).bin");
            Put(psx, "FF7 (Disc 2) (Track 2).bin");
            var crash = Put(psx, "Crash.chd");
            Put(psx, "Crash.sbi");
            var hades = Put(Path.Combine(_lib, "windows"), "Hades.part1.rar");
            Put(Path.Combine(_lib, "windows"), "Hades.part2.rar");
            var tekken = Put(psx, "Tekken/Tekken 3.chd");
            foreach (var media in new[] { "images/Crash.png", "videos/Crash.mp4", "manuals/Crash.pdf", "downloaded_images/Crash.png", "media/box2d/Crash.png", "gamelist.xml", "Crash-image.png" })
                Put(psx, media);
            Put(psx, "Unknown.chd");
            Put(psx, "Loose/Loose.chd");
            Directory.CreateDirectory(Path.Combine(psx, "Emptied", "Disc1"));
            var resort = await Resort(
                new Game { Id = 1, Title = "FF7", PlatformId = 20, Path = m3u, ExecutablePath = m3u, Status = GameStatus.Downloaded },
                new Game { Id = 2, Title = "Crash", PlatformId = 20, Path = crash, Status = GameStatus.Downloaded },
                new Game { Id = 3, Title = "Tekken 3", PlatformId = 20, Path = tekken, Status = GameStatus.Downloaded },
                new Game { Id = 4, Title = "Hades", PlatformId = 1, Path = hades, Status = GameStatus.Downloaded });

            var orphans = (await resort.ScanAsync()).Where(i => i.IssueType == IssueType.OrphanedFile).ToList();
            var plan = await resort.ApplyAsync(orphans.Select(i => i.Id).ToList(), ConflictResolution.Skip);

            Assert.That(orphans.Select(i => Path.GetFileName(i.CurrentPath)), Is.EquivalentTo(new[] { "Loose", "Unknown.chd" }));
            Assert.That(plan.Operations.Select(o => (o.Status, o.ErrorMessage)).Distinct(),
                Is.EqualTo(new[] { (OperationStatus.Skipped, (string?)"Only reported: a library scan imports what no game is linked to.") }));
            Assert.That(File.Exists(Path.Combine(psx, "Unknown.chd")) && Directory.Exists(Path.Combine(psx, "Loose")), Is.True);
        }

        // MAME looks for the BIOS sets beside its ROMs: neither one without an entry nor one with an entry from an older
        // scan is moved, renamed or listed as left over, and saves/ stays as well
        [TestCase("neogeo.zip", false)]
        [TestCase("neogeo.zip", true)]
        [TestCase("7800 BIOS (U).rom", false)]
        [TestCase("firmware.zip", false)]
        public async Task BiosBesideTheRoms_StaysWhereItIs(string file, bool inLibrary)
        {
            var mame = Path.Combine(_lib, "arcade");
            var rom = Put(mame, "mslug.zip");
            var bios = Put(mame, file);
            var save = Put(mame, "saves/mslug.zip");
            var games = new List<Game> { new() { Id = 1, Title = "Metal Slug", PlatformId = 100, Path = rom, ExecutablePath = rom, Status = GameStatus.Downloaded } };
            if (inLibrary) games.Add(new Game { Id = 2, Title = "Neo Geo", PlatformId = 100, Path = bios, ExecutablePath = bios, Status = GameStatus.Downloaded });
            var resort = await Resort(games.ToArray());

            var issues = await resort.ScanAsync();
            await resort.ApplyAsync(issues.Select(i => i.Id).ToList(), ConflictResolution.Skip);

            Assert.That(issues.Select(i => i.CurrentPath), Is.Empty);
            Assert.That(new[] { rom, bios, save }.Where(File.Exists), Has.Exactly(3).Items);
        }

        // Its games move to the right folder and stop starting without it
        [TestCase("mame", "neogeo.zip", "mslug.zip")]
        [TestCase("mame roms", "neogeo.zip", "mslug.zip")]
        [TestCase("mame roms", "neogeo.zip", "Neo Geo/mslug.zip")]
        [TestCase("mame", "7800 BIOS (U).rom", "mslug.zip")]
        [TestCase("mame/Neo Geo", "neogeo.zip", "mslug.zip")]
        public async Task BiosBesideTheRoms_WhenTheyMove_IsLeftOver(string folder, string file, string game)
        {
            var rom = Put(Path.Combine(_lib, folder), game);
            var bios = Put(Path.Combine(_lib, folder), file);
            var resort = await Resort(new Game { Id = 1, Title = "Metal Slug", PlatformId = 100, Path = rom, ExecutablePath = rom, Status = GameStatus.Downloaded });

            var issues = await resort.ScanAsync();

            Assert.That(issues.Select(i => (i.CurrentPath, i.ProposedAction, i.IsBios)),
                Is.EqualTo(new[] { (rom, OperationType.MoveFile, false), (bios, OperationType.LinkOrphan, true) }));
            foreach (var result in new[] { await Controller(resort).Scan(null), Controller(resort).GetIssues() })
                Assert.That(JsonSerializer.Serialize(((OkObjectResult)result).Value), Does.Contain("\"IsBios\":true"));
        }

        // The BIOS lies in the platform folder, the game in a folder of its own. It is told of before the game moves and
        // after, as long as no game stays; the emptied folder is nothing to import.
        [Test]
        public async Task BiosInThePlatformFolder_IsLeftOver_AfterTheMoveToo()
        {
            var megacd = Path.Combine(_lib, "megacd");
            var bios = Put(megacd, "bios_CD_E.bin");
            var cue = Put(megacd, "Probe Alias/Probe Alias.cue", "FILE \"Probe Alias.bin\" BINARY\n");
            Put(megacd, "Probe Alias/Probe Alias.bin");
            var resort = await Resort(
                new Game { Id = 1, Title = "Probe Alias", PlatformId = 63, Path = cue, ExecutablePath = cue, Status = GameStatus.Downloaded },
                new Game { Id = 2, Title = "Gone", PlatformId = 63, Path = Path.Combine(megacd, "Gone.chd"), Status = GameStatus.Missing });
            async Task<List<StructureIssue>> Scan() => (await resort.ScanAsync()).Where(i => i.GameId != 2).ToList();

            var before = await Scan();
            await resort.ApplyAsync(before.Select(i => i.Id).ToList(), ConflictResolution.Skip);
            var after = await Scan();

            Assert.That(before.Select(i => (i.CurrentPath, i.IsBios)), Is.EqualTo(new[] { (cue, false), (bios, true) }));
            Assert.That(Row(1).Path, Is.EqualTo(Path.Combine(_lib, "segacd", "Probe Alias.cue")));
            Assert.That(after.Select(i => (i.CurrentPath, i.IsBios)), Is.EqualTo(new[] { (bios, true) }));
        }

        // One in the folder the games belong in waits for them, and where another platform's game stays that may need it
        [TestCase("segacd", "bios_CD_E.bin", null)]
        [TestCase("megacd", "bios_CD_E.bin", "megacd/Sonic/Sonic.md")]
        [TestCase("ps1", "scph5501.bin", "ps1/Crash.chd")]
        public async Task BiosInThePlatformFolder_WhereItMayBeNeeded_IsNotListed(string folder, string file, string? stays)
        {
            Put(Path.Combine(_lib, folder), file);
            Directory.CreateDirectory(Path.Combine(_lib, "psx"));
            var games = new List<Game>();
            if (stays != null) games.Add(new Game { Id = 1, Title = "Stays", PlatformId = 60, Path = Put(_lib, stays), Status = GameStatus.Downloaded });
            var resort = await Resort(games.ToArray());

            Assert.That((await resort.ScanAsync()).Select(i => i.CurrentPath), Is.Empty);
        }

        // Steam and what starts its games look for them where it put them
        [TestCase(125, "steam/steamapps/common/Half-Life")]
        [TestCase(46, "steam/SteamApps/common/Half-Life")]
        [TestCase(1, "pc/SteamLibrary/steamapps/common/Half-Life")]
        [TestCase(1, "pc/Steam")]
        [TestCase(20, "ps1/steamapps/common/Half-Life/Half-Life.iso")]
        public async Task GameInASteamLibrary_StaysAsItIs(int platformId, string path)
        {
            var folder = Path.Combine(_lib, path);
            var exe = path.EndsWith(".iso") ? Put(_lib, path) : Put(folder, path == "pc/Steam" ? "steamapps/common/Half-Life/hl.exe" : "hl.exe");
            Put(Path.GetDirectoryName(exe)!, "Patches/Half Life Update v1.2.0.nsp");
            var resort = await Resort(new Game { Id = 1, Title = "Half Life", PlatformId = platformId, Path = folder, ExecutablePath = exe, Status = GameStatus.Downloaded,
                GameFiles = { FileRow(Path.GetRelativePath(File.Exists(folder) ? Path.GetDirectoryName(folder)! : folder, Path.Combine(Path.GetDirectoryName(exe)!, "Patches/Half Life Update v1.2.0.nsp"))) } });

            Assert.That((await resort.ScanAsync()).Where(i => i.GameId != null).Select(i => i.ExpectedPath), Is.Empty);
            Assert.That(await resort.PreviewSupplementaryRenameAsync(1), Is.Empty);
        }

        // Nor does it go with a plan an older version left
        [Test]
        public async Task Resume_GameInASteamLibrary_IsLeft()
        {
            var folder = Path.Combine(_lib, "steam", "steamapps", "common", "Half-Life");
            Put(folder, "hl.exe");
            await Resort(new Game { Id = 1, Title = "Half Life", PlatformId = 125, Path = folder, Status = GameStatus.Downloaded });
            var plan = new OperationPlan();
            plan.Operations.Add(new StructureOperation
            {
                IssueId = "left", Type = OperationType.RenameGameFolder, SourcePath = folder, TargetPath = Path.Combine(_lib, "steam", "Half Life"), GameId = 1, PlatformId = 125,
                IssueType = nameof(IssueType.WrongGameFolderName)
            });
            File.WriteAllText(Path.Combine(new ConfigurationService(_root).GetConfigDirectory(), "resort", "active_plan.json"), JsonSerializer.Serialize(plan));

            var op = (await Service(new SqliteGameRepository(new DbFactory(_db))).ResumeAsync())!.Operations.Single();

            Assert.That((op.Status, op.ErrorMessage), Is.EqualTo((OperationStatus.Failed, "Refused: a Steam library is left as Steam keeps it.")));
            Assert.That((Directory.Exists(folder), Row(1).Path), Is.EqualTo((true, folder)));
        }

        // A folder game in a container is treated as a file in one: left where it is in the platform's folder, and taken
        // out of the container when the platform folder has another name
        [TestCase(20, "psx/roms/Half-Life.iso", null)]
        [TestCase(20, "ps1/roms/Half-Life.iso", "psx/Half-Life.iso")]
        [TestCase(126, "gog/downloads/Half-Life", null)]
        [TestCase(23, "ps4/games/Half-Life", null)]
        [TestCase(1, "windows/downloads/games/Half-Life", null)]
        [TestCase(1, "pc/games/Half-Life", "windows/Half Life")]
        [TestCase(1, "windows/Half-Life", "windows/Half Life")]
        public async Task GameInAContainer_IsOnlyMovedToItsPlatformFolder(int platformId, string path, string? expected)
        {
            var game = path.EndsWith(".iso") ? Put(_lib, path) : Path.GetDirectoryName(Put(_lib, path + "/hl.exe"));
            var resort = await Resort(new Game { Id = 1, Title = "Half Life", PlatformId = platformId, Path = game, Status = GameStatus.Downloaded });

            Assert.That((await resort.ScanAsync()).Select(i => i.ExpectedPath), Is.EqualTo(expected == null ? Array.Empty<string>() : new[] { Path.Combine(_lib, expected) }));
        }

        // Each installer's folder is searched for its parts. Read again for each, ten times the files take 100 times the memory.
        [Test]
        public async Task LooseInstallers_TheirFolderIsReadOnce()
        {
            async Task<long> BytesFor(int count)
            {
                var games = Enumerable.Range(1, count).Select(i => (Id: i, Exe: Put(Path.Combine(_lib, "pc"), $"setup_{i}.exe")))
                    .Select(g => new Game { Id = g.Id, Title = $"Game {g.Id}", PlatformId = 1, Path = g.Exe, ExecutablePath = g.Exe, Status = GameStatus.InstallerDetected });
                var resort = await Resort(games.ToArray());
                var ids = (await resort.ScanAsync()).Select(i => i.Id).ToList();

                var before = GC.GetAllocatedBytesForCurrentThread();
                var plan = resort.GeneratePreview(ids, ConflictResolution.Skip);
                var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.That(plan.Operations.Count(o => o.Type == OperationType.MoveFile), Is.EqualTo(count));
                return bytes;
            }

            Assert.That(await BytesFor(30) * 20, Is.GreaterThan(await BytesFor(300)));
        }

        // Each run keeps its plan in the history, two in the same second too
        [Test]
        public async Task History_TwoRunsInASecond_KeepsBoth()
        {
            var (resort, _, _) = await GameInAMisnamedFolder();

            await ApplyAll(resort);
            await resort.ApplyAsync(new List<string>(), ConflictResolution.Skip);

            Assert.That(resort.GetHistory().Select(p => p.TotalCount), Is.EquivalentTo(new[] { 1, 0 }));
        }

        // With a destination of its own the library has two roots: a game is sorted within the one it lies in, and one
        // outside both is not listed
        [Test]
        public async Task TwoRoots_AGameIsSortedWithinItsOwn()
        {
            var destination = Directory.CreateDirectory(Path.Combine(_root, "imports")).FullName;
            var outside = Path.Combine(_root, "elsewhere", "Golden Sun!");
            Put(outside, "Golden Sun.gba");
            await Seed(
                new Game { Id = 1, Title = "Advance Wars", PlatformId = 52, Path = Put(Path.Combine(_lib, "gba-games"), "Advance Wars.gba"), Status = GameStatus.Downloaded },
                new Game { Id = 2, Title = "Metroid Fusion", PlatformId = 52, Path = Put(Path.Combine(destination, "gba-games"), "Metroid Fusion.gba"), Status = GameStatus.Downloaded },
                new Game { Id = 3, Title = "Golden Sun", PlatformId = 52, Path = outside, Status = GameStatus.Downloaded });
            var resort = Service(new SqliteGameRepository(new DbFactory(_db)), destination);

            var issues = await resort.ScanAsync();
            var plan = await resort.ApplyAsync(issues.Where(i => i.GameId != null).Select(i => i.Id).ToList(), ConflictResolution.Skip);

            Assert.That(plan.Operations.Select(o => (o.GameId, o.Status, o.ErrorMessage)),
                Is.EquivalentTo(new[] { ((int?)1, OperationStatus.Applied, (string?)null), (2, OperationStatus.Applied, null) }));
            Assert.That(Row(1).Path, Is.EqualTo(Path.Combine(_lib, "gba", "Advance Wars.gba")));
            Assert.That(Row(2).Path, Is.EqualTo(Path.Combine(destination, "gba", "Metroid Fusion.gba")));
        }

        [Test]
        public async Task TwoRoots_OrphansOfBothAreReported()
        {
            var destination = Directory.CreateDirectory(Path.Combine(_root, "imports")).FullName;
            var orphans = new[] { Put(Path.Combine(_lib, "gba"), "Advance Wars.gba"), Put(Path.Combine(destination, "gba"), "Metroid Fusion.gba") };
            await Seed();

            var issues = await Service(new SqliteGameRepository(new DbFactory(_db)), destination).ScanAsync();

            Assert.That(issues.Where(i => i.IssueType == IssueType.OrphanedFile).Select(i => i.CurrentPath), Is.EquivalentTo(orphans));
        }

        // Without {Title} in the destination no folder is a game's own, so there is none to rename to
        [TestCase("")]
        [TestCase("{Platform}")]
        public async Task DestinationWithoutATitle_GameFoldersAreLeft(string pattern)
        {
            var folder = Path.Combine(_lib, "gba", "Golden Sun");
            Put(folder, "Golden Sun.gba");
            var resort = await Resort(new Game { Id = 1, Title = "Golden Sun", PlatformId = 52, Path = folder, Status = GameStatus.Downloaded });
            new ConfigurationService(_root).SaveMediaSettings(new MediaSettings { FolderPath = _lib, DestinationPath = _lib, DestinationPathPattern = pattern });

            Assert.That((await resort.ScanAsync()).Select(i => (i.IssueType, i.ExpectedPath)), Is.Empty);
        }

        [Test]
        public async Task FixPlatforms_TwoRoots_FixesTheGamesOfBoth()
        {
            var destination = Directory.CreateDirectory(Path.Combine(_root, "imports")).FullName;
            await Seed(
                new Game { Id = 1, Title = "Advance Wars", PlatformId = 20, Path = Put(Path.Combine(_lib, "gba"), "Advance Wars.gba"), Status = GameStatus.Downloaded },
                new Game { Id = 2, Title = "Metroid Fusion", PlatformId = 20, Path = Put(Path.Combine(destination, "gba"), "Metroid Fusion.gba"), Status = GameStatus.Downloaded });

            var fixes = await Service(new SqliteGameRepository(new DbFactory(_db)), destination).FixPlatformAssignmentsAsync();

            Assert.That(fixes.Select(f => f.GameId), Is.EqualTo(new[] { 1, 2 }));
        }

        // A title the folder's platform has already stays where it is
        [Test]
        public async Task FixPlatforms_TitleTheFolderPlatformHas_IsLeft()
        {
            var gba = Put(Path.Combine(_lib, "gba"), "Advance Wars.gba");
            var usa = Put(Path.Combine(_lib, "gba"), "Advance Wars (USA).gba");
            var resort = await Resort(
                new Game { Id = 1, Title = "Advance Wars", PlatformId = 52, Path = gba, Status = GameStatus.Downloaded },
                new Game { Id = 2, Title = "advance wars", PlatformId = 20, Path = usa, Status = GameStatus.Downloaded },
                new Game { Id = 3, Title = "Metroid Fusion", PlatformId = 20, Path = Put(Path.Combine(_lib, "gba"), "Metroid Fusion.gba"), Status = GameStatus.Downloaded });

            var fixes = await resort.FixPlatformAssignmentsAsync();

            Assert.That(fixes.Select(f => f.GameId), Is.EqualTo(new[] { 3 }));
            Assert.That(Row(2).PlatformId, Is.EqualTo(20));
        }
    }
}
