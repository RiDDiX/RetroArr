using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using RetroArr.Api.V3.Games;
using RetroArr.Api.V3.IO;
using RetroArr.Core.Configuration;
using RetroArr.Core.Data;
using RetroArr.Core.Games;

namespace RetroArr.Core.Test.Games
{
    [TestFixture]
    public class GameControllerTest
    {
        private const int Pc = 1;
        private const int Snes = 41;
        private const int Switch = 46;

        private sealed class DbFactory : IDbContextFactory<RetroArrDbContext>
        {
            private readonly DbContextOptions<RetroArrDbContext> _options;
            public DbFactory(DbContextOptions<RetroArrDbContext> options) => _options = options;
            public RetroArrDbContext CreateDbContext() => new RetroArrDbContext(_options);
        }

        private SqliteConnection _connection = null!;
        private DbContextOptions<RetroArrDbContext> _db = null!;
        private string _root = null!;
        private string _lib = null!;
        private ConfigurationService _config = null!;

        [SetUp]
        public void SetUp()
        {
            // SQLite, so the unique indexes are what an install has
            _connection = new SqliteConnection("DataSource=:memory:");
            _connection.Open();
            _db = new DbContextOptionsBuilder<RetroArrDbContext>().UseSqlite(_connection).Options;
            using var ctx = new RetroArrDbContext(_db);
            ctx.Database.EnsureCreated();
            ctx.Platforms.AddRange(
                new Platform { Id = Pc, Name = "PC", Slug = "pc", FolderName = "windows" },
                new Platform { Id = Snes, Name = "Super Nintendo", Slug = "snes", FolderName = "snes" },
                new Platform { Id = Switch, Name = "Nintendo Switch", Slug = "switch", FolderName = "switch" });
            ctx.SaveChanges();

            _root = Path.Combine(Path.GetTempPath(), "retroarr_gamectl_" + Path.GetRandomFileName());
            Directory.CreateDirectory(Path.Combine(_root, "config"));
            _lib = Directory.CreateDirectory(Path.Combine(_root, "library")).FullName;
            _config = new ConfigurationService(_root);
            _config.SaveMediaSettings(new MediaSettings { FolderPath = _lib, DestinationPath = _lib });
        }

        [TearDown]
        public void TearDown()
        {
            _connection.Dispose();
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }

        private GameController Controller(IGameRepository? repo = null) =>
            new(repo ?? new SqliteGameRepository(new DbFactory(_db)), null!, null!, null!, _config, null!, null!, null!, null!, null!, null!, null!,
                mergeService: new DuplicateGameMergeService(new DbFactory(_db), _config));

        private void Add(params Game[] games)
        {
            using var ctx = new RetroArrDbContext(_db);
            ctx.Games.AddRange(games);
            ctx.SaveChanges();
        }

        private Game Row(int id)
        {
            using var ctx = new RetroArrDbContext(_db);
            return ctx.Games.AsNoTracking().Single(g => g.Id == id);
        }

        private static string Put(string folder, string name)
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, name);
            File.WriteAllText(path, "data");
            return path;
        }

        private static object? Value(object body, string name) => body.GetType().GetProperty(name)!.GetValue(body);

        // An installer is not the game: GOG's setup_game_1.0_(123).exe beside its .bin parts, any setup or install
        // exe, and what was found as an installer
        [TestCase("setup_game_1.0_(123).exe", GameStatus.Downloaded, false)]
        [TestCase("Setup-Game.exe", GameStatus.Downloaded, false)]
        [TestCase("install_game.exe", GameStatus.Downloaded, false)]
        [TestCase("GameSetup.exe", GameStatus.Downloaded, false)]
        [TestCase("game.msi", GameStatus.Downloaded, false)]
        [TestCase("game.exe", GameStatus.InstallerDetected, false)]
        [TestCase("game.exe", GameStatus.Downloaded, true)]
        public async Task GetById_AnInstaller_CannotBePlayed(string exe, GameStatus status, bool canPlay)
        {
            var folder = Path.Combine(_lib, "windows", "Game");
            var file = Put(folder, exe);
            Put(folder, "setup_game_1.0_(123)-1.bin");
            Add(new Game { Id = 1, Title = "Game", PlatformId = Pc, Path = file, ExecutablePath = file, Status = status });

            var result = await Controller().GetById(1);

            Assert.That(Value(((OkObjectResult)result.Result!).Value!, "canPlay"), Is.EqualTo(canPlay));
        }

        [TestCase("windows/Hades")]
        [TestCase("windows/Hades/Hades.msi")]
        public async Task GetById_AnMsi_CanBeInstalled(string path)
        {
            var msi = Put(Path.Combine(_lib, "windows", "Hades"), "Hades.msi");
            Add(new Game { Id = 1, Title = "Hades", PlatformId = Pc, Path = Path.Combine(_lib, path), ExecutablePath = msi, Status = GameStatus.InstallerDetected });

            var game = ((OkObjectResult)(await Controller().GetById(1)).Result!).Value!;

            Assert.That((Value(game, "IsInstallable"), Value(game, "canPlay")), Is.EqualTo(((object?)true, (object?)false)));
        }

        [TestCase("Hades.msi", "Hades.msi", "vcredist_x64.exe", "PhysX.msi")]
        [TestCase("Disc/Hades.msi", "Disc/Hades.msi")]
        [TestCase("setup.exe", "setup.exe", "Hades.msi")]
        [TestCase("SETUP.EXE", "SETUP.EXE", "Hades.msi")]
        [TestCase(null, "play.exe", "Redist/Bonus.msi")]
        [TestCase("Hades.msi", "Hades.msi", "._Hades.msi", "._play.exe")]
        public void FindInstaller_AnMsi_OnlyWithoutAnExe(string? expected, params string[] files)
        {
            foreach (var file in files) Put(Path.GetDirectoryName(Path.Combine(_lib, file))!, Path.GetFileName(file));

            Assert.That(GameController.FindInstaller(_lib, "Hades"), Is.EqualTo(expected == null ? null : Path.Combine(_lib, expected)));
        }

        [Test]
        public void FileBrowser_ListsAnMsi()
        {
            Put(_lib, "Hades.msi");

            var items = (IEnumerable<FilesystemItem>)((OkObjectResult)new FilesystemController().List(_lib).Result!).Value!;

            Assert.That(items.Select(i => i.Name), Does.Contain("Hades.msi"));
        }

        // The listing of a folder game shows its updates and DLC already; only what is linked from outside is added
        [Test]
        public async Task GetGameFiles_UpdatesAndDlcInTheGamesFolder_AreListedOnce()
        {
            var switchFolder = Path.Combine(_lib, "switch");
            var folder = Path.Combine(switchFolder, "Zelda");
            Put(folder, "Zelda.nsp");
            Put(Path.Combine(folder, "Updates"), "Zelda [v65536].nsp");
            Put(Path.Combine(folder, "DLC"), "Zelda DLC.nsp");
            var outside = Put(switchFolder, "Zelda Expansion DLC.nsp");
            Add(new Game { Id = 1, Title = "Zelda", PlatformId = Switch, Path = folder, Status = GameStatus.Downloaded });
            using (var ctx = new RetroArrDbContext(_db))
            {
                ctx.GameFiles.AddRange(
                    new GameFile { GameId = 1, RelativePath = "Zelda.nsp", FileType = "Main" },
                    new GameFile { GameId = 1, RelativePath = "Updates/Zelda [v65536].nsp", FileType = "Patch" },
                    new GameFile { GameId = 1, RelativePath = "DLC/Zelda DLC.nsp", FileType = "DLC" },
                    new GameFile { GameId = 1, RelativePath = outside, FileType = "DLC" });
                ctx.SaveChanges();
            }

            var result = await Controller().GetGameFiles(1);

            var body = ((OkObjectResult)result).Value!;
            Assert.That(((IEnumerable)Value(body, "files")!).Cast<object>().Count(), Is.EqualTo(3));
            Assert.That(((IEnumerable)Value(body, "supplementaryFiles")!).Cast<object>().Select(f => Value(f, "relativePath")), Is.EqualTo(new[] { outside }));
        }

        // A wanted game mapped to its file runs from the file and is no longer searched. Its folder is its path,
        // unless the file lies in a folder of many games (a platform folder): then the file is.
        [TestCase(false)]
        [TestCase(true)]
        public async Task MapFile_WantedGame_TakesTheFileAndItsContentState(bool flat)
        {
            var snes = Path.Combine(_lib, "snes");
            var file = Put(flat ? snes : Path.Combine(snes, "Chrono Trigger"), "Chrono Trigger (USA).sfc");
            Add(new Game { Id = 1, Title = "Chrono Trigger", PlatformId = Snes, Status = GameStatus.Missing, Monitored = true });

            var result = await Controller().MapFileToGame(1, new MapFileRequest { FilePath = file });

            Assert.That(result, Is.InstanceOf<OkObjectResult>());
            var row = Row(1);
            Assert.That((row.Path, row.ExecutablePath, row.Status), Is.EqualTo((flat ? file : Path.GetDirectoryName(file), file, GameStatus.Downloaded)));
        }

        // A folder another entry's file or exe lies in holds more than this game: the game is its file there, and the
        // folder is no game's folder
        [TestCase("path")]
        [TestCase("exe")]
        [TestCase("folder")]
        public async Task MapFile_FolderWithAnotherEntrysFile_IsNotTheGamesPath(string kind)
        {
            var collection = Path.Combine(_lib, "snes", "Collection");
            var mine = Put(collection, "Chrono Trigger (USA).sfc");
            var other = Put(collection, "Secret of Mana (USA).sfc");
            Add(new Game { Id = 1, Title = "Chrono Trigger", PlatformId = Snes, Status = GameStatus.Missing, Monitored = true },
                new Game { Id = 2, Title = "Secret of Mana", PlatformId = Snes, Path = kind == "exe" ? null : other, ExecutablePath = kind == "exe" ? other : null });

            var result = await Controller().MapFileToGame(1, new MapFileRequest { FilePath = kind == "folder" ? collection : mine });

            if (kind == "folder")
            {
                Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
                Assert.That(Row(1).Path, Is.Null);
            }
            else
            {
                Assert.That(result, Is.InstanceOf<OkObjectResult>());
                Assert.That((Row(1).Path, Row(1).ExecutablePath), Is.EqualTo((mine, mine)));
            }
        }

        // Titles are compared whatever the case of letters beyond ASCII ("ŌKAMI" is "Ōkami"), which the database does not
        [Test]
        public async Task CreateFromFile_TitleWithCapitalsBeyondAscii_GoesToThatEntry()
        {
            var file = Put(Path.Combine(_lib, "snes"), "Okami.sfc");
            Add(new Game { Id = 1, Title = "ŌKAMI", PlatformId = Snes, Status = GameStatus.Missing, Monitored = true });

            var result = await Controller().CreateGameFromFile(new CreateGameFromFileRequest { FilePath = file, Title = "Ōkami", PlatformId = Snes });

            var body = ((OkObjectResult)result).Value!;
            Assert.That((Value(body, "created"), Value(body, "gameId")), Is.EqualTo(((object)false, (object)1)));
        }

        // A library root or a platform folder holds many games and is no game's folder
        [TestCase("")]
        [TestCase("snes")]
        public async Task MapFile_FolderOfManyGames_IsRefused(string folder)
        {
            var path = Directory.CreateDirectory(Path.Combine(_lib, folder)).FullName;
            Put(Path.Combine(_lib, "snes"), "Chrono Trigger (USA).sfc");
            Add(new Game { Id = 1, Title = "Chrono Trigger", PlatformId = Snes, Status = GameStatus.Missing, Monitored = true });

            var result = await Controller().MapFileToGame(1, new MapFileRequest { FilePath = path });

            Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
            Assert.That(Row(1).Path, Is.Null);
        }

        // The file's region is the one given, or else its name's ("(USA)"). The entry of the title (in any case) on the
        // platform in that region is the one, or else an untagged one (a wanted game, which takes the region); no entry
        // of another region. Found without loading every game with its files.
        [TestCase(null, "USA", true)]
        [TestCase(null, "", true)]
        [TestCase(null, "Europe", false)]
        [TestCase("Europe", "Europe", true)]
        public async Task CreateFromFile_EntryOfTheTitleInTheFilesRegion_IsTheOne(string? region, string entryRegion, bool linked)
        {
            var file = Put(Path.Combine(_lib, "snes"), "Chrono Trigger (USA).sfc");
            Add(new Game { Id = 1, Title = "Chrono Trigger", PlatformId = Snes, Region = entryRegion, Status = GameStatus.Missing, Monitored = true });
            var repo = DispatchProxy.Create<IGameRepository, MissingContentTest.HookedRepository>();
            var hook = (MissingContentTest.HookedRepository)(object)repo;
            hook.Inner = new SqliteGameRepository(new DbFactory(_db));
            hook.Before = (method, _) =>
            {
                if (method.Name is nameof(IGameRepository.GetAllLightAsync) or nameof(IGameRepository.GetAllPagedAsync))
                    throw new InvalidOperationException("every game of the library or the platform");
            };

            var result = await Controller(repo).CreateGameFromFile(new CreateGameFromFileRequest { FilePath = file, Title = "chrono trigger", PlatformId = Snes, Region = region });

            var body = ((OkObjectResult)result).Value!;
            Assert.That((Value(body, "created"), Value(body, "gameId")), Is.EqualTo(((object)!linked, (object)(linked ? 1 : 2))));
            Assert.That((Row(linked ? 1 : 2).Path, Row(linked ? 1 : 2).Region), Is.EqualTo((file, region ?? "USA")));
            Assert.That(Row(1).Path, Is.EqualTo(linked ? file : null));
        }

        // A file in the platform folder becomes a game of its own, or goes to the entry of its title (a wanted one)
        [TestCase(false)]
        [TestCase(true)]
        public async Task CreateFromFile_FileInAPlatformFolder_IsTheGamesPath(bool existing)
        {
            var file = Put(Path.Combine(_lib, "snes"), "Chrono Trigger (USA).sfc");
            if (existing) Add(new Game { Id = 1, Title = "Chrono Trigger", PlatformId = Snes, Status = GameStatus.Missing, Monitored = true });

            var result = await Controller().CreateGameFromFile(new CreateGameFromFileRequest { FilePath = file, Title = "Chrono Trigger", PlatformId = Snes });

            var body = ((OkObjectResult)result).Value!;
            var row = Row((int)Value(body, "gameId")!);
            Assert.That((Value(body, "created"), row.Path, row.ExecutablePath, row.Status), Is.EqualTo((!existing, file, file, GameStatus.Downloaded)));
        }

        private async Task<string[]> Problems(GameController controller)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(((OkObjectResult)(await controller.GetProblems()).Result!).Value);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            return doc.RootElement.EnumerateArray().Select(p => $"{p.GetProperty("id").GetInt32()}:{p.GetProperty("problemType").GetString()}").ToArray();
        }

        // A problem marked as resolved stays gone after a reload, and files that go missing after that show again
        [Test]
        public async Task ResolveProblem_StaysResolvedUntilTheFilesGoMissingAgain()
        {
            var snes = Path.Combine(_lib, "snes");
            Add(new Game { Id = 1, Title = "Movie", PlatformId = Snes, Path = Put(snes, "Movie.mkv"), IgdbId = 1 },
                new Game { Id = 2, Title = "Bare", PlatformId = Snes, Path = Put(snes, "Bare.sfc") },
                new Game { Id = 3, Title = "Gone", PlatformId = Snes, Path = Path.Combine(snes, "Gone.sfc"), IgdbId = 3, Status = GameStatus.Missing, MissingSince = DateTime.UtcNow.AddDays(-1) },
                new Game { Id = 4, Title = "Other", PlatformId = Snes, Path = Put(snes, "Other.sfc") });
            var controller = Controller();
            Assert.That(await Problems(controller), Is.EquivalentTo(new[] { "1:invalid_format", "2:no_metadata", "3:missing_file", "4:no_metadata" }));

            var repo = new SqliteGameRepository(new DbFactory(_db));
            var loadedBefore = await repo.GetAllLightAsync();
            foreach (var id in new[] { 1, 2, 3 }) Assert.That(await controller.ResolveProblem(id), Is.InstanceOf<OkObjectResult>());

            Assert.That(await Problems(controller), Is.EqualTo(new[] { "4:no_metadata" }));
            Assert.That(await controller.ResolveProblem(99), Is.InstanceOf<NotFoundResult>());

            // A job saving a copy it loaded before the click keeps it resolved
            foreach (var game in loadedBefore) await repo.UpdateAsync(game.Id, game);
            Assert.That(await Problems(controller), Is.EqualTo(new[] { "4:no_metadata" }));

            // Found again, then gone again
            await repo.ApplyContentStateAsync(3, GameContent.Present, DateTime.UtcNow, null);
            await repo.ApplyContentStateAsync(3, GameContent.Gone, DateTime.UtcNow, Path.Combine(snes, "Gone.sfc"));
            // Lost now, by a scan that started before the click
            await repo.ApplyContentStateAsync(2, GameContent.Gone, DateTime.UtcNow.AddHours(-1), Path.Combine(snes, "Bare.sfc"));
            Assert.That(await Problems(controller), Is.EquivalentTo(new[] { "2:missing_file", "3:missing_file", "4:no_metadata" }));
        }

        // One request for the whole selection: the rows go with what hangs on them, the files stay on disk
        [Test]
        public async Task DeleteMany_RemovesTheGamesButNotTheirFiles()
        {
            var snes = Path.Combine(_lib, "snes");
            var kept = Put(snes, "Kept.sfc");
            Add(new Game { Id = 1, Title = "One", PlatformId = Snes, Path = Put(snes, "One.sfc") },
                new Game { Id = 2, Title = "Two", PlatformId = Snes, Path = Put(snes, "Two.sfc") },
                new Game { Id = 3, Title = "Kept", PlatformId = Snes, Path = kept });
            using (var ctx = new RetroArrDbContext(_db))
            {
                ctx.GameFiles.AddRange(new GameFile { GameId = 1, RelativePath = "One.sfc" }, new GameFile { GameId = 3, RelativePath = "Kept.sfc" });
                ctx.Tags.Add(new Tag { Name = "Favs", GameTags = { new GameTag { GameId = 1 }, new GameTag { GameId = 3 } } });
                ctx.SaveChanges();
            }

            var result = await Controller().DeleteMany(new List<int> { 1, 2, 2, 99 });

            Assert.That((IEnumerable<int>)Value(((OkObjectResult)result).Value!, "deleted")!, Is.EquivalentTo(new[] { 1, 2 }));
            using var check = new RetroArrDbContext(_db);
            Assert.That(check.Games.Select(g => g.Id), Is.EqualTo(new[] { 3 }));
            Assert.That(check.GameFiles.Select(f => f.GameId), Is.EqualTo(new[] { 3 }));
            Assert.That(check.GameTags.Select(t => t.GameId), Is.EqualTo(new[] { 3 }));
            Assert.That(File.Exists(Path.Combine(snes, "One.sfc")) && File.Exists(Path.Combine(snes, "Two.sfc")), Is.True);
            Assert.That(await Controller().DeleteMany(new List<int>()), Is.InstanceOf<BadRequestObjectResult>());
        }

        // A repository that refuses to load the whole library
        private IGameRepository NoFullLoads()
        {
            var repo = DispatchProxy.Create<IGameRepository, MissingContentTest.HookedRepository>();
            var hook = (MissingContentTest.HookedRepository)(object)repo;
            hook.Inner = new SqliteGameRepository(new DbFactory(_db));
            hook.Before = (method, _) =>
            {
                if (method.Name == nameof(IGameRepository.GetAllLightAsync))
                    throw new InvalidOperationException("every game");
            };
            return repo;
        }

        // A folder is unmapped when no game path is it, lies in it or holds it (an entry of a whole platform folder);
        // a game in "Mario Kart" leaves "Mario" unmapped and the other way round. The discs folder of a playlist next to it
        // and the platform's media and NAS system folders (a file per game) are none
        [Test]
        public async Task UnmappedFiles_FoldersWithoutAGame_AreListed()
        {
            var snes = Path.Combine(_lib, "snes");
            Put(Path.Combine(snes, "images"), "Mario Kart-image.png");
            Put(Path.Combine(snes, "videos"), "Mario Kart-video.mp4");
            Put(Path.Combine(snes, "downloaded_images"), "Mario Kart.png");
            Put(Path.Combine(snes, ".hidden"), "Mario Kart.sfc");
            Put(Path.Combine(snes, "@eaDir"), "Mario Kart.sfc@SynoEAStream");
            Put(Path.Combine(snes, "FF7"), "FF7 (Disc 1).chd");
            var m3u = Put(snes, "FF7.m3u");
            Put(Path.Combine(snes, "Mario"), "Mario.sfc");
            Put(Path.Combine(snes, "Mario Kart"), "Mario Kart.sfc");
            Put(Path.Combine(snes, "Metroid"), "Metroid.sfc");
            Put(Path.Combine(snes, "Metroid Fusion"), "Metroid Fusion.sfc");
            var cue = Put(Path.Combine(snes, "Zelda", "Disc 1"), "Zelda.cue");
            var exe = Put(Path.Combine(_lib, "windows", "Doom"), "doom.exe");
            Put(Path.Combine(_lib, "psx", "Crash"), "Crash.bin");
            Directory.CreateDirectory(Path.Combine(snes, "Empty"));
            Add(new Game { Id = 1, Title = "Mario Kart", PlatformId = Snes, Path = Path.Combine(snes, "Mario Kart") },
                new Game { Id = 2, Title = "Metroid", PlatformId = Snes, Path = Path.Combine(snes, "Metroid") },
                new Game { Id = 3, Title = "Zelda", PlatformId = Snes, Path = cue },
                new Game { Id = 4, Title = "Doom", PlatformId = Pc, ExecutablePath = exe },
                new Game { Id = 5, Title = "Collection", PlatformId = Snes, Path = Path.Combine(_lib, "psx") },
                new Game { Id = 6, Title = "FF7", PlatformId = Snes, Path = m3u });

            var result = await Controller(NoFullLoads()).GetUnmappedFiles();

            var json = System.Text.Json.JsonSerializer.Serialize(((OkObjectResult)result).Value);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            Assert.That(doc.RootElement.EnumerateArray().Select(f => $"{f.GetProperty("folder").GetString()}/{f.GetProperty("fileName").GetString()}"),
                Is.EquivalentTo(new[] { "Mario/Mario.sfc", "Metroid Fusion/Metroid Fusion.sfc", "Empty/(empty folder)" }));
        }

        // Counted per platform by the database; a row without a known platform counts as 0
        [Test]
        public async Task PlatformCounts_AreCountedWithoutLoadingTheGames()
        {
            Add(new Game { Id = 1, Title = "One", PlatformId = Snes }, new Game { Id = 2, Title = "Two", PlatformId = Snes },
                new Game { Id = 3, Title = "Three", PlatformId = Pc });

            var result = await Controller(NoFullLoads()).GetPlatformCounts();

            Assert.That(((OkObjectResult)result.Result!).Value, Is.EquivalentTo(new Dictionary<string, int> { ["41"] = 2, ["1"] = 1, ["__total"] = 3 }));
        }

        // Clearing the library takes what hangs on the games with it; files stay
        [Test]
        public async Task DeleteAll_RemovesEveryGameAndWhatHangsOnIt()
        {
            var kept = Put(Path.Combine(_lib, "snes"), "One.sfc");
            Add(new Game { Id = 1, Title = "One", PlatformId = Snes, Path = kept, GameFiles = { new GameFile { RelativePath = "One.sfc" } } },
                new Game { Id = 2, Title = "Two", PlatformId = Snes });
            using (var ctx = new RetroArrDbContext(_db))
            {
                ctx.Tags.Add(new Tag { Name = "Favs", GameTags = { new GameTag { GameId = 1 }, new GameTag { GameId = 2 } } });
                ctx.SaveChanges();
            }

            Assert.That(await Controller(NoFullLoads()).DeleteAll(), Is.InstanceOf<NoContentResult>());

            using var check = new RetroArrDbContext(_db);
            Assert.That(check.Games.Count() + check.GameFiles.Count() + check.GameTags.Count(), Is.Zero);
            Assert.That(check.Tags.Count(), Is.EqualTo(1));
            Assert.That(File.Exists(kept), Is.True);
        }

        // Another entry of the title on the platform (in any case, also beyond ASCII) is found without loading every
        // game; one on another platform or of another region is none
        [TestCase(Snes, "", true)]
        [TestCase(Snes, "Europe", false)]
        [TestCase(Pc, "", false)]
        public async Task Update_TitleOfAnotherEntry_IsAConflict(int platformId, string region, bool conflict)
        {
            Add(new Game { Id = 1, Title = "ŌKAMI", PlatformId = platformId, Region = region },
                new Game { Id = 2, Title = "Okami Den", PlatformId = Snes, Region = "" });

            var result = await Controller(NoFullLoads()).Update(2, new Game { Title = "Ōkami" });

            Assert.That(result.Result, conflict ? Is.InstanceOf<ConflictObjectResult>() : Is.InstanceOf<OkObjectResult>());
            if (conflict) Assert.That(Value(((ConflictObjectResult)result.Result!).Value!, "otherGameId"), Is.EqualTo(1));
            Assert.That(Row(2).Title, Is.EqualTo(conflict ? "Okami Den" : "Ōkami"));
        }

        // The title on the platform of the path (in any case) is a conflict, found without loading every game
        [TestCase(Snes, true)]
        [TestCase(Switch, false)]
        public async Task FixPlatformFromPath_TitleOnThatPlatform_IsAConflict(int otherPlatform, bool conflict)
        {
            var file = Put(Path.Combine(_lib, "snes"), "Okami.sfc");
            Add(new Game { Id = 1, Title = "ŌKAMI", PlatformId = otherPlatform, Region = "Europe" },
                new Game { Id = 2, Title = "Ōkami", PlatformId = Pc, Path = file });

            var result = await Controller(NoFullLoads()).FixPlatformFromPath(2);

            Assert.That(result, conflict ? Is.InstanceOf<ConflictObjectResult>() : Is.InstanceOf<OkObjectResult>());
            Assert.That(Row(2).PlatformId, Is.EqualTo(conflict ? Pc : Snes));
        }

        // The stored row as another writer leaves it just before the named repository call of a request
        private IGameRepository ChangedBefore(string method, Action<Game> change)
        {
            var repo = DispatchProxy.Create<IGameRepository, MissingContentTest.HookedRepository>();
            var hook = (MissingContentTest.HookedRepository)(object)repo;
            hook.Inner = new SqliteGameRepository(new DbFactory(_db));
            hook.Before = (called, _) =>
            {
                if (called.Name != method) return;
                using var ctx = new RetroArrDbContext(_db);
                change(ctx.Games.Single(g => g.Id == 1));
                ctx.SaveChanges();
            };
            return repo;
        }

        // What a scan writes between the read and the save of a request stays
        [TestCase("ScreenScraper")]
        [TestCase(null)]
        public async Task Update_ScanMeanwhile_KeepsWhatItWrote(string? source)
        {
            Add(new Game { Id = 1, Title = "Zelda", PlatformId = Snes, Path = "/gone/zelda.sfc", Status = GameStatus.Missing, MissingSince = DateTime.UtcNow });
            var repo = ChangedBefore(nameof(IGameRepository.FindByTitleAsync), g => { g.Path = "/lib/zelda.sfc"; g.Status = GameStatus.Downloaded; g.MissingSince = null; });

            var result = await Controller(repo).Update(1, new Game { Title = "The Legend of Zelda", MetadataSource = source, Overview = "Link", Images = { CoverUrl = "/c.jpg" } });

            Assert.That(result.Result, Is.InstanceOf<OkObjectResult>());
            Assert.That((Row(1).Path, Row(1).Status, Row(1).MissingSince), Is.EqualTo(("/lib/zelda.sfc", GameStatus.Downloaded, (DateTime?)null)));
            Assert.That((Row(1).Title, Row(1).Overview, Row(1).Images.CoverUrl),
                Is.EqualTo(source == null ? ("The Legend of Zelda", null, null) : ("The Legend of Zelda", (string?)"Link", (string?)"/c.jpg")));
        }

        [Test]
        public async Task FixPlatformFromPath_ScanMeanwhile_KeepsWhatItWrote()
        {
            var file = Put(Path.Combine(_lib, "snes"), "Zelda.sfc");
            Add(new Game { Id = 1, Title = "Zelda", PlatformId = Pc, Path = file, Status = GameStatus.Missing });

            var result = await Controller(ChangedBefore(nameof(IGameRepository.FindByTitleAsync), g => g.Status = GameStatus.Downloaded)).FixPlatformFromPath(1);

            Assert.That(result, Is.InstanceOf<OkObjectResult>());
            Assert.That((Row(1).PlatformId, Row(1).Status), Is.EqualTo((Snes, GameStatus.Downloaded)));
        }

        private sealed class Extracts : RetroArr.Core.IO.IArchiveService
        {
            private readonly Action _meanwhile;
            public Extracts(Action meanwhile) => _meanwhile = meanwhile;
            public bool IsArchive(string filePath) => true;
            public bool Extract(string sourceFile, string destinationDirectory, ICollection<string>? volumes = null) { _meanwhile(); return true; }
        }

        [Test]
        public async Task Install_Archive_ScanDuringTheExtraction_KeepsWhatItWrote()
        {
            Add(new Game { Id = 1, Title = "Game", PlatformId = Pc, Path = Path.Combine(_lib, "windows", "Game.zip"), Status = GameStatus.Missing });
            var archive = new Extracts(() =>
            {
                using var ctx = new RetroArrDbContext(_db);
                ctx.Games.Single().Status = GameStatus.Downloaded;
                ctx.SaveChanges();
            });
            var controller = new GameController(new SqliteGameRepository(new DbFactory(_db)), null!, archive, null!, _config, null!, null!, null!, null!, null!, null!, null!);

            Assert.That(await controller.Install(1), Is.InstanceOf<OkObjectResult>());

            Assert.That((Row(1).Path, Row(1).Status), Is.EqualTo((Path.Combine(_lib, "windows", "Game"), GameStatus.Downloaded)));
        }

        // Loose ROMs lie in the platform folder: each keeps its file as its path, and its patches go where the import
        // puts them, not into one folder for all
        [Test]
        public async Task PatchesFolder_LooseRoms_IsEachGamesOwn()
        {
            var snes = Path.Combine(_lib, "snes");
            var mario = Put(snes, "Mario.sfc");
            var zelda = Put(snes, "Zelda.sfc");
            Add(new Game { Id = 1, Title = "Mario", PlatformId = Snes, Path = mario }, new Game { Id = 2, Title = "Zelda", PlatformId = Snes, Path = zelda });

            foreach (var id in new[] { 1, 2 })
            {
                Assert.That(await Controller().CreateGameFolder(id), Is.InstanceOf<OkObjectResult>());
                Assert.That(await Controller().CreatePatchesFolder(id), Is.InstanceOf<OkObjectResult>());
            }

            Assert.That((Row(1).Path, Row(2).Path), Is.EqualTo((mario, zelda)));
            Assert.That(Directory.Exists(Path.Combine(snes, "Patches")), Is.False);
            var listing = ((OkObjectResult)await Controller().GetPatches(1)).Value!;
            Assert.That((Value(listing, "patchesFolder"), Value(listing, "folderExists")), Is.EqualTo(((object)Path.Combine(snes, "Mario", "Patches"), (object)true)));
        }

        // A path that is not on disk may lie on a share that is offline
        [Test]
        public async Task CreateFolder_PathNotOnDisk_IsRefusedAndKept()
        {
            const string offline = "/mnt/offline/snes/Mario.sfc";
            Add(new Game { Id = 1, Title = "Mario", PlatformId = Snes, Path = offline });

            Assert.That(await Controller().CreateGameFolder(1), Is.InstanceOf<BadRequestObjectResult>());
            Assert.That(await Controller().CreatePatchesFolder(1), Is.InstanceOf<BadRequestObjectResult>());

            Assert.That(Row(1).Path, Is.EqualTo(offline));
            Assert.That(Directory.Exists(Path.Combine(_lib, "snes")), Is.False);
        }

        // A wanted game takes the folder created for it, unless the pattern gives every game the same one
        [TestCase("{Platform}/{Title}", true)]
        [TestCase("{Platform}", false)]
        public async Task CreateFolder_GameWithoutAPath_TakesOnlyAFolderOfItsOwn(string pattern, bool own)
        {
            _config.SaveMediaSettings(new MediaSettings { FolderPath = _lib, DestinationPath = _lib, UseDestinationPattern = true, DestinationPathPattern = pattern });
            Add(new Game { Id = 1, Title = "Mario", PlatformId = Snes }, new Game { Id = 2, Title = "Zelda", PlatformId = Snes });

            foreach (var id in new[] { 1, 2 }) Assert.That(await Controller().CreateGameFolder(id), Is.InstanceOf<OkObjectResult>());

            Assert.That((Row(1).Path, Row(2).Path), Is.EqualTo(own ? (Path.Combine(_lib, "snes", "Mario"), Path.Combine(_lib, "snes", "Zelda")) : ((string?)null, (string?)null)));
            Assert.That(await Controller().CreatePatchesFolder(1), own ? Is.InstanceOf<OkObjectResult>() : Is.InstanceOf<BadRequestObjectResult>());
        }

        [Test]
        public async Task GetGameFiles_Error_KeepsTheStackTraceOutOfTheAnswer()
        {
            Add(new Game { Id = 1, Title = "Mario", PlatformId = Snes });

            var result = (ObjectResult)await Controller(ChangedBefore(nameof(IGameRepository.GetByIdAsync), _ => throw new InvalidOperationException("broken"))).GetGameFiles(1);

            Assert.That(result.StatusCode, Is.EqualTo(500));
            Assert.That(result.Value!.GetType().GetProperties().Select(p => p.Name), Is.EqualTo(new[] { "error" }));
        }

        // A file name is data: PowerShell parses -Command, the others split a command line at quotes
        [Test]
        public void ProcessStart_PathWithQuotesAndDollars_IsPassedUnparsed()
        {
            const string iso = "/lib/windows/a\" $(calc) `b` 'c'.iso";
            var windows = GameController.MountIsoStartInfo(iso, windows: true);
            Assert.That(windows.ArgumentList.Concat(new[] { windows.Arguments }), Has.None.Contains("calc"));
            Assert.That(windows.ArgumentList[1], Does.Contain("-ImagePath $env:RETROARR_ISO_PATH "));
            Assert.That(windows.Environment["RETROARR_ISO_PATH"], Is.EqualTo(iso));

            var mac = GameController.MountIsoStartInfo(iso, windows: false);
            Assert.That((mac.Arguments, mac.ArgumentList.ToArray()), Is.EqualTo(("", new[] { "mount", iso })));

            const string exe = "/lib/windows/setup_a\" --b.exe";
            var installer = GameController.InstallerStartInfo(exe, OperatingSystem.IsWindows(), "wine");
            Assert.That(installer.Arguments, Is.Empty);
            Assert.That(installer.ArgumentList, OperatingSystem.IsWindows() ? Has.None.EqualTo(exe) : Has.One.EqualTo(exe));
            if (!OperatingSystem.IsMacOS()) Assert.That(installer.ArgumentList, Has.One.EqualTo("/VERYSILENT"));
        }

        // Named like a GOG installer, whose switches msiexec does not know
        [Test]
        public void InstallerStartInfo_Msi_RunsThroughMsiexec()
        {
            const string msi = "/lib/windows/setup_a\" b.msi";

            var windows = GameController.InstallerStartInfo(msi, windows: true, null);
            Assert.That((windows.FileName, windows.UseShellExecute), Is.EqualTo((msi, true)));
            Assert.That((windows.Arguments, windows.ArgumentList.Count), Is.EqualTo(("", 0)));

            Assume.That(OperatingSystem.IsLinux());
            var wine = GameController.InstallerStartInfo(msi, windows: false, "wine");
            Assert.That((wine.FileName, wine.Arguments), Is.EqualTo(("wine", "")));
            Assert.That(wine.ArgumentList, Is.EqualTo(new[] { "msiexec", "/i", msi }));
        }
    }
}
