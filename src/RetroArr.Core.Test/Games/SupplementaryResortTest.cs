using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using RetroArr.Core.Configuration;
using RetroArr.Core.Data;
using RetroArr.Core.Games;
using RetroArr.Core.MetadataSource;
using RetroArr.Core.MetadataSource.Igdb;
using RetroArr.Core.MetadataSource.Steam;

namespace RetroArr.Core.Test.Games
{
    // Updates and DLC in a folder of their own beside the Switch games ("switch/Patches+DLCs") go into the folders of their games
    [TestFixture]
    public class SupplementaryResortTest
    {
        private const int Switch = 46;
        private const int Switch2 = 47;
        private const string AotDlc = "aot2_additional_costume_christa_queen_historia_dlc_0100f6c00641d055.nsp";
        private const string BayonettaUpdate = "v-bayonetta_3_v65536.nsp";

        private sealed class DbFactory : IDbContextFactory<RetroArrDbContext>
        {
            private readonly DbContextOptions<RetroArrDbContext> _options;
            public DbFactory(DbContextOptions<RetroArrDbContext> options) => _options = options;
            public RetroArrDbContext CreateDbContext() => new RetroArrDbContext(_options);
        }

        private sealed class NoMetadata : IGameMetadataServiceFactory
        {
            public GameMetadataService CreateService() => new(new IgdbClient("", ""), new SteamClient());
            public void RefreshConfiguration() { }
        }

        private string _root = null!;
        private string _lib = null!;
        private string _switch = null!;
        private string _extras = null!;
        private SqliteConnection _connection = null!;
        private DbContextOptions<RetroArrDbContext> _db = null!;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "retroarr_supplementary_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(_root, "config"));
            _lib = Directory.CreateDirectory(Path.Combine(_root, "media")).FullName;
            _switch = Path.Combine(_lib, "switch");
            _extras = Directory.CreateDirectory(Path.Combine(_switch, "Patches+DLCs")).FullName;
            _connection = new SqliteConnection("DataSource=:memory:");
            _connection.Open();
            _db = new DbContextOptionsBuilder<RetroArrDbContext>().UseSqlite(_connection).Options;
            using var ctx = new RetroArrDbContext(_db);
            ctx.Database.EnsureCreated();
            ctx.Platforms.AddRange(PlatformDefinitions.AllPlatforms.Select(p => p.Clone()));
            ctx.SaveChanges();
        }

        [TearDown]
        public void TearDown()
        {
            _connection.Dispose();
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }

        private SqliteGameRepository Repo() => new(new DbFactory(_db));

        private ConfigurationService Config(string? pattern = null)
        {
            var config = new ConfigurationService(_root);
            var settings = new MediaSettings { FolderPath = _lib, DestinationPath = _lib };
            if (pattern != null) settings.DestinationPathPattern = pattern;
            config.SaveMediaSettings(settings);
            return config;
        }

        private LibraryResortService Resort(IGameRepository? repo = null, string? pattern = null) => new(repo ?? Repo(), Config(pattern));

        private Task<int> ScanLibrary() => new MediaScannerService(Config(), new NoMetadata(), Repo(), new TitleCleanerService()).ScanAsync();

        private IGameRepository Failing(string method)
        {
            var repo = DispatchProxy.Create<IGameRepository, MissingContentTest.HookedRepository>();
            var hook = (MissingContentTest.HookedRepository)(object)repo;
            hook.Inner = Repo();
            hook.Before = (m, _) => { if (m.Name == method) throw new InvalidOperationException("database is locked"); };
            return repo;
        }

        private static string Put(string folder, string name, string text = "data") => Put(folder, name, Encoding.UTF8.GetBytes(text));

        private static string Put(string folder, string name, byte[] content)
        {
            var path = Path.Combine(folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, content);
            return path;
        }

        private async Task<Game> Add(int id, string title, string path, int platformId = Switch, string? runs = null)
        {
            var game = new Game { Id = id, Title = title, PlatformId = platformId, Path = path, ExecutablePath = runs, Status = GameStatus.Downloaded };
            using var ctx = new RetroArrDbContext(_db);
            ctx.Games.Add(game);
            await ctx.SaveChangesAsync();
            return game;
        }

        // A single file, as the scan adds it, and one with a folder, as the import does
        private Task<Game> AddFile(int id, string title, string file, string content = "game") => Add(id, title, Put(_switch, file, content));

        private Task<Game> AddFolder(int id, string title, string folder, string? file = null)
        {
            var main = Put(Path.Combine(_switch, folder), file ?? title + ".xci", "game");
            return Add(id, title, Path.Combine(_switch, folder), runs: main);
        }

        private List<Game> Games()
        {
            using var ctx = new RetroArrDbContext(_db);
            return ctx.Games.AsNoTracking().OrderBy(g => g.Id).ToList();
        }

        // Game, type, version, title id and full path of each update and DLC row
        private List<(int Game, string Type, string? Version, string? TitleId, string Path)> Rows()
        {
            using var ctx = new RetroArrDbContext(_db);
            var games = ctx.Games.AsNoTracking().ToDictionary(g => g.Id);
            return ctx.GameFiles.AsNoTracking().Where(f => f.FileType != "Main").AsEnumerable()
                .Select(f => (f.GameId, f.FileType, f.Version, f.TitleId, GameFilePaths.Resolve(games[f.GameId].Path, f.RelativePath)!)).OrderBy(r => r.Item5, StringComparer.Ordinal).ToList();
        }

        private static async Task<List<StructureIssue>> Misplaced(LibraryResortService resort) =>
            (await resort.ScanAsync()).Where(i => i.IssueType == IssueType.MisplacedPatchOrDlc).ToList();

        private static Task<OperationPlan> Apply(LibraryResortService resort, IEnumerable<StructureIssue> issues, ConflictResolution resolution = ConflictResolution.Skip) =>
            resort.ApplyAsync(issues.Select(i => i.Id).ToList(), resolution);

        private async Task<StructureIssue> Only(string file, string content = "update")
        {
            Put(_extras, file, content);
            return (await Misplaced(Resort())).Single();
        }

        private static byte[] Pfs0(params string[] names)
        {
            var strings = Encoding.ASCII.GetBytes(string.Concat(names.Select(n => n + "\0")));
            var stream = new MemoryStream();
            var writer = new BinaryWriter(stream);
            writer.Write("PFS0"u8);
            writer.Write(names.Length);
            writer.Write(strings.Length);
            writer.Write(0);
            var at = 0;
            foreach (var name in names)
            {
                writer.Write(0L);
                writer.Write(4L);
                writer.Write(at);
                writer.Write(0);
                at += name.Length + 1;
            }
            writer.Write(strings);
            writer.Write("data"u8);
            return stream.ToArray();
        }

        private static string Ticket(string titleId) => titleId.ToLowerInvariant() + "0000000000000011.tik";

        // ── The whole way: library scan, resort, library scan ───────────

        [TestCase("folders")]
        [TestCase("files")]
        [TestCase("files in folders")]
        public async Task TheTwoFiles_GoToTheirGames_AndStayThere(string games)
        {
            if (games == "folders")
            {
                await AddFolder(1, "Attack on Titan 2", "Attack on Titan 2", "Attack on Titan 2 [0100F6C00641C000][v0].nsp");
                await AddFolder(2, "Bayonetta 3", "Bayonetta 3", "bayonetta 3.nsp");
            }
            else
            {
                await AddFile(1, "Attack on Titan 2", (games == "files" ? "" : "Attack on Titan 2/") + "Attack on Titan 2 [0100F6C00641C000][v0].nsp");
                await AddFile(2, "Bayonetta 3", (games == "files" ? "" : "Bayonetta 3/") + "bayonetta 3.nsp");
            }
            Put(_extras, AotDlc, "costume");
            Put(_extras, BayonettaUpdate, "update");
            await ScanLibrary();
            var before = Rows();
            Assert.That(before.Select(r => r.Game), Is.EqualTo(new[] { 1, 2 }), "the library scan links both");
            var resort = Resort();

            var issues = await Misplaced(resort);
            var plan = await Apply(resort, issues);

            var dlc = Path.Combine(_switch, "Attack on Titan 2", "DLC", AotDlc);
            var update = Path.Combine(_switch, "Bayonetta 3", "Patches", BayonettaUpdate);
            Assert.That(issues.Select(i => (i.GameId, i.ExpectedPath, i.ProposedAction)), Is.EquivalentTo(new[]
                { ((int?)1, dlc, OperationType.MoveSupplementaryFile), (2, update, OperationType.MoveSupplementaryFile) }));
            Assert.That(issues.Single(i => i.GameId == 1).Description, Does.Contain("DLC of 'Attack on Titan 2', found by title id").And.Contain("0100F6C00641D055"));
            Assert.That(issues.Single(i => i.GameId == 2).Description, Does.Contain("Update of 'Bayonetta 3', found by title."));
            Assert.That(plan.Operations.Select(o => (o.Status, o.ErrorMessage)).Distinct(), Is.EqualTo(new[] { (OperationStatus.Applied, (string?)null) }));
            Assert.That((File.ReadAllText(dlc), File.ReadAllText(update)), Is.EqualTo(("costume", "update")));
            Assert.That(Directory.Exists(_extras), Is.False);

            var moved = Rows();
            var entries = Games().Select(g => (g.Id, g.Title, g.Path)).ToList();
            Assert.That(moved, Is.EqualTo(new[] { (1, "DLC", before[0].Version, "0100F6C00641D055", dlc), (2, "Patch", "v65536", (string?)null, update) }));

            await ScanLibrary();

            Assert.That(Rows(), Is.EqualTo(moved));
            Assert.That(Games().Select(g => (g.Id, g.Title, g.Path)), Is.EqualTo(entries));
            Assert.That(await Resort().ScanAsync(), Is.Empty);
        }

        // ── Type ────────────────────────────────────────────────────────

        [TestCase("Bayonetta 3 [01004A4000B3A800][v65536].nsp", "Patches")]
        [TestCase("Bayonetta 3 Update [01004A4000B3B001][v0].nsp", "DLC")]
        [TestCase("Bayonetta 3 [01004A4000B3B801][v65536].nsp", "DLC")]
        [TestCase("bayonetta_3_update.nsp", "Patches")]
        [TestCase("Bayonetta 3 DLC.nsz", "DLC")]
        [TestCase("Bayonetta 3 DLC.xci", null)]
        [TestCase("Bayonetta 3 (Update 1.2.0).xci", null)]
        [TestCase("Bayonetta 3 v131072.xcz", null)]
        [TestCase("Bayonetta 3 Update.nup", null)]
        [TestCase("Bayonetta 3 [01004A4000B3A800].nup", "Patches")]
        [TestCase("Bayonetta 3 [v131072].nsz", "Patches")]
        [TestCase("bayonetta_3_v65536.nsp", "Patches")]
        [TestCase("Bayonetta 3 [01004A4000B3A000][v65536].nsp", null)]
        [TestCase("Bayonetta 3 Update [01004A4000B3A000].nsp", null)]
        [TestCase("Bayonetta 3 [01004A4000B3A001].nsp", null)]
        [TestCase("bayonetta_3_v0.nsp", null)]
        [TestCase("bayonetta_3_v65537.nsp", null)]
        [TestCase("Bayonetta 3.nsp", null)]
        [TestCase("Bayonetta 3 + Update [v65536].nsp", null)]
        [TestCase("Bayonetta_3_incl_all_DLC_v65536.nsp", null)]
        public async Task Type_ComesFromTheIdThenTheNameThenTheVersion(string file, string? folder)
        {
            await AddFile(1, "Bayonetta 3", "Bayonetta 3.nsp");

            var issue = await Only(file);

            Assert.That(issue.ExpectedPath, Is.EqualTo(folder == null ? "" : Path.Combine(_switch, "Bayonetta 3", folder, file)));
            Assert.That((issue.ProposedAction, issue.GameId), Is.EqualTo(folder == null ? (OperationType.LinkOrphan, null) : (OperationType.MoveSupplementaryFile, (int?)1)));
            if (folder == null) Assert.That(issue.Description, Does.StartWith("Nothing says for certain"));
        }

        [TestCase("v-bayonetta_3_v65536.nsp", "bayonetta 3")]
        [TestCase("sxs-bayonetta_3_update.nsp", "bayonetta 3")]
        [TestCase("v-rally_4_v65536.nsp", "v rally 4")]
        [TestCase("V-Rally 4 Update v1.1.nsp", "V Rally 4")]
        public void ScenePrefix_IsNoPartOfTheTitle(string file, string title)
        {
            Assert.That(new TitleCleanerService().ClassifySupplementaryContent(file).CleanParentTitle, Is.EqualTo(title));
        }

        // The first 16 digits of a content hash are no title id
        [Test]
        public void TitleId_IsNotCutOutOfAHash()
        {
            Assert.That(new TitleCleanerService().ClassifySupplementaryContent("0100f6c00641d0550123456789abcdef.nca").TitleId, Is.Null);
        }

        // ── The header ──────────────────────────────────────────────────

        [Test]
        public void TitleIds_AreThoseOfTheTickets()
        {
            var file = Put(_extras, "a.nsp", Pfs0("0123456789abcdef0123456789abcdef.nca", Ticket("0100F6C00641D055"), "0123456789abcdef0123456789abcdef.cert"));

            Assert.That(SwitchPackage.Read(file).TitleIds, Is.EqualTo(new[] { "0100F6C00641D055" }));
        }

        [TestCase("empty")]
        [TestCase("magic only")]
        [TestCase("other magic")]
        [TestCase("four billion files")]
        [TestCase("negative names")]
        [TestCase("more files than bytes")]
        [TestCase("name outside the table")]
        [TestCase("name without an end")]
        [TestCase("missing")]
        public void TitleIds_OfAMalformedHeader_AreNone(string what)
        {
            var bytes = Pfs0(Ticket("0100F6C00641D055"));
            void Set(int at, uint value) => BitConverter.GetBytes(value).CopyTo(bytes, at);
            if (what == "empty") bytes = Array.Empty<byte>();
            if (what == "magic only") bytes = bytes[..4];
            if (what == "other magic") bytes[0] = (byte)'H';
            if (what == "four billion files") Set(4, uint.MaxValue);
            if (what == "negative names") Set(8, uint.MaxValue);
            if (what == "more files than bytes") Set(4, 16000);
            if (what == "name outside the table") Set(16 + 16, 0x7FFFFFFF);
            if (what == "name without an end") { bytes = bytes[..(16 + 24 + 20)]; Set(8, 20); }
            var file = Put(_extras, "a.nsp", bytes);
            if (what == "missing") File.Delete(file);

            Assert.That(SwitchPackage.Read(file).TitleIds, Is.Empty);
        }

        // Neither game says its id in its name: the tickets do, in a folder as well as in a file, and for the update itself
        [TestCase("something else [0100F6C00641D055].nsp", false, "DLC")]
        [TestCase("something else.nsp", true, "Patches")]
        public async Task Game_IsFoundByTheTicketInItsPackage(string file, bool idInTicket, string folder)
        {
            Put(Path.Combine(_switch, "Shingeki"), "base.nsp", Pfs0(Ticket("0100F6C00641C000")));
            await Add(1, "Shingeki no Kyojin", Path.Combine(_switch, "Shingeki"));
            Put(_switch, "other.nsp", Pfs0(Ticket("01004A4000B3A000")));
            await Add(2, "Something Else", Path.Combine(_switch, "other.nsp"));
            Put(_extras, file, idInTicket ? Pfs0(Ticket("0100F6C00641C800")) : Encoding.ASCII.GetBytes("dlc"));

            var issue = (await Misplaced(Resort())).Single();

            Assert.That(issue.Description, Does.Contain("found by title id"));
            Assert.That(issue.ExpectedPath, Is.EqualTo(Path.Combine(_switch, "Shingeki", folder, file)));
        }

        // ── Which game ──────────────────────────────────────────────────

        // The name fits, the title id of the game says it is another one
        [Test]
        public async Task GameWithAnotherTitleId_IsNotTheOne()
        {
            await AddFile(1, "Bayonetta 3", "Bayonetta 3 [01004A4000B3A000].nsp");

            var issue = await Only("Bayonetta 3 [0100F6C00641C800][v65536].nsp");

            Assert.That((issue.GameId, issue.ProposedAction), Is.EqualTo(((int?)null, OperationType.LinkOrphan)));
            Assert.That(issue.Description, Is.EqualTo("Update of a game that was not found in the library. Title id: 0100F6C00641C800."));
        }

        [TestCase("Bayonetta 2", "bayonetta_3_v65536.nsp")]
        [TestCase("Bayonetta", "bayonetta_3_v65536.nsp")]
        [TestCase("Bayonetta 3", "bayonetta_v65536.nsp")]
        [TestCase("Mega Man", "mega_man_x_update.nsp")]
        [TestCase("Mega Man X", "mega_man_update.nsp")]
        [TestCase("Final Fantasy VIII", "final_fantasy_vii_update.nsp")]
        public async Task AnotherPartOfTheSeries_IsNotTheGame(string title, string file)
        {
            await AddFile(1, title, "base.xci");

            Assert.That((await Only(file)).GameId, Is.Null);
        }

        [TestCase("Final Fantasy VII", "final_fantasy_7_update.nsp")]
        [TestCase("Pokémon: Let's Go, Eevee!", "pokemon_lets_go_eevee_v65536.nsp")]
        [TestCase("Super Mario 3D World + Bowser's Fury", "Super Mario 3D World + Bowser's Fury Update 1.1.nsp")]
        [TestCase("V-Rally 4", "v-rally_4_v65536.nsp")]
        [TestCase("V-Rally 4", "v-v-rally_4_v65536.nsp")]
        [TestCase("The Legend of Zelda: Tears of the Kingdom", "zelda tears of the kingdom update.nsp")]
        public async Task TitleWrittenInAnotherWay_IsTheGame(string title, string file)
        {
            await AddFile(1, title, "base.xci");

            var issue = await Only(file);

            Assert.That(issue.GameId, Is.EqualTo(1), issue.Description);
            Assert.That(issue.Description, Does.Contain("found by title"));
        }

        // Doom Eternal may not be in the library: the user has to see that the names differ
        [TestCase("doom_eternal_update.nsp", "found by title, not an exact match.")]
        [TestCase("doom_update.nsp", "found by title.")]
        public async Task NameThatOnlyStartsLikeTheGame_IsMarked(string file, string expected)
        {
            await AddFile(1, "DOOM", "base.xci");

            Assert.That((await Only(file)).Description, Does.Contain(expected));
        }

        [Test]
        public async Task TwoGamesThatFitEquallyWell_NothingIsProposed()
        {
            await AddFile(1, "The Legend of Zelda: Breath of the Wild", "botw.xci");
            await AddFile(2, "The Legend of Zelda: Tears of the Kingdom", "totk.xci");

            var issue = await Only("legend_of_zelda_update.nsp");

            Assert.That((issue.GameId, issue.ProposedAction, issue.ExpectedPath), Is.EqualTo(((int?)null, OperationType.LinkOrphan, "")));
            Assert.That(issue.Description, Does.Contain("fits several games equally well").And.Contain("Breath of the Wild").And.Contain("Tears of the Kingdom"));
        }

        // A subfolder has the files of its game, mixed: each goes to its own place, whatever its name is
        [Test]
        public async Task SubfolderNamedAsTheGame_ItsFilesAreSorted()
        {
            await AddFolder(1, "Bayonetta 3", "Bayonetta 3");
            await AddFolder(2, "Nurse Story", "Nurse Story");
            Put(_extras, "Bayonetta 3/update.nsp");
            Put(_extras, "Bayonetta 3/DLC/Nurse Costume DLC.nsp");
            Put(_extras, "Bayonetta 3/readme.txt");
            var resort = Resort();

            var issues = await Misplaced(resort);
            await Apply(resort, issues);

            Assert.That(issues.Select(i => i.Description), Is.All.EndsWith("of 'Bayonetta 3', found by folder name."));
            Assert.That(File.Exists(Path.Combine(_switch, "Bayonetta 3", "Patches", "update.nsp")), Is.True);
            Assert.That(File.Exists(Path.Combine(_switch, "Bayonetta 3", "DLC", "Nurse Costume DLC.nsp")), Is.True);
            Assert.That(Directory.GetFileSystemEntries(_extras, "*", SearchOption.AllDirectories).Select(Path.GetFileName), Is.EquivalentTo(new[] { "Bayonetta 3", "readme.txt" }));
        }

        // What the whole title says counts more than what is only alike, and a contradiction proposes nothing
        [TestCase("Mario/Mario Kart 8 Deluxe Update.nsp", "Mario Kart 8 Deluxe", "Super Mario Odyssey", 1)]
        [TestCase("Nintendo Switch/Hades Update.nsp", "Hades", "Nintendo Switch Sports", 1)]
        [TestCase("New/Hades Update.nsp", "Hades", "New Super Mario Bros. U Deluxe", 1)]
        [TestCase("Kirby/Kirby Fighters 2 DLC.nsp", "Kirby Fighters 2", "Kirby Star Allies", 1)]
        [TestCase("Final Fantasy/Final Fantasy VII Update.nsp", "Final Fantasy VII", "Final Fantasy Tactics", 1)]
        [TestCase("Zelda/Zelda II Update.nsp", "Zelda II", "The Legend of Zelda: Tears of the Kingdom", 1)]
        [TestCase("Hades/Hades II Update.nsp", "Hades II", "Hades", null)]
        [TestCase("Hades/Hades II Update.nsp", "Celeste", "Hades", null)]
        [TestCase("Mario Kart 8 Deluxe/mario_kart_8_deluxe_dlc_2.nsp", "Mario Kart 8 Deluxe", "Celeste", 1)]
        public async Task FolderAndName_TheWholeTitleCounts(string file, string title, string other, int? expected)
        {
            await AddFile(1, title, "a.xci");
            await AddFile(2, other, "b.xci");

            var issue = await Only(file);

            Assert.That((issue.GameId, issue.Uncertain), Is.EqualTo((expected, false)), issue.Description);
        }

        // Left out when all are applied: the right game may not be in the library
        [TestCase("Monster Hunter Stories", "Monster Hunter Rise Update.nsp")]
        [TestCase("Minecraft", "Minecraft Dungeons Update.nsp")]
        [TestCase("Dark Souls: Remastered", "Dark Souls Update.nsp")]
        [TestCase("Bayonetta 3", "Bayonetta 3 (Demo) Update.nsp")]
        [TestCase("Attack on Titan 2", AotDlc)]
        public async Task NameThatIsOnlyAlike_IsUncertain(string title, string file)
        {
            await AddFile(1, title, "a.xci");

            var issue = await Only(file);

            Assert.That((issue.GameId, issue.Uncertain), Is.EqualTo(((int?)1, true)), issue.Description);
        }

        [Test]
        public async Task RemasteredInBothNames_IsCertain()
        {
            await AddFile(1, "Dark Souls: Remastered", "a.xci");

            Assert.That((await Only("dark_souls_remastered_update.nsp")).Uncertain, Is.False);
        }

        // The ticket is the update's, the cartridge dump beside it has none
        [TestCase(1, 1, true)]
        [TestCase(2, 1, false)]
        [TestCase(2, 0, false)]
        [TestCase(2, 2, true)]
        public async Task PackageWithMoreContentsThanTickets_MayBeTheGame(int contents, int tickets, bool proposed)
        {
            await AddFile(1, "Bayonetta 3", "a.xci");
            Put(_extras, "Bayonetta 3 Update.nsp", Pfs0(Enumerable.Range(0, contents).Select(i => $"{i:x32}.cnmt.nca")
                .Concat(Enumerable.Range(1, tickets).Select(i => Ticket($"01004A4000B3B00{i}"))).ToArray()));

            Assert.That((await Misplaced(Resort())).Single().GameId, Is.EqualTo(proposed ? 1 : (int?)null));
        }

        [Test]
        public async Task GameFolderAmongTheUpdates_KeepsItsFiles()
        {
            await Add(1, "Hades", Path.Combine(_extras, "Hades"));
            Put(_extras, "Hades/Patches/hades_update.nsp");

            Assert.That(await Misplaced(Resort()), Is.Empty);
        }

        [TestCase("Attack on Titan 2", null, AotDlc, true)]
        [TestCase("Attack on Titan 2: Final Battle", null, AotDlc, true)]
        [TestCase("A.O.T. 2", null, AotDlc, true)]
        [TestCase("Attack on Titan 2", null, "aot 2 costume dlc.nsp", true)]
        [TestCase("Attack on Titan", null, AotDlc, false)]
        [TestCase("Attack on Titan 2", "Age of Time 2", AotDlc, false)]
        public async Task Initials_OnlyOfOneGame(string title, string? other, string file, bool found)
        {
            await AddFile(1, title, "a.xci");
            if (other != null) await AddFile(2, other, "b.xci");

            var issue = await Only(file);

            Assert.That(issue.GameId, Is.EqualTo(found ? 1 : (int?)null), issue.Description);
            Assert.That(issue.Description, Does.Contain(found ? "found by initials" : other != null ? "fits several games" : "not found in the library"));
        }

        // The upgrade pack of a Switch 2 Edition is a DLC of the Switch game. Names alike are no reason to change the platform.
        [TestCase("Upgrade Pack [01004A4000B3B001].nsp", true)]
        [TestCase("Bayonetta 3 DLC.nsp", false)]
        public async Task GameOnTheOtherSwitch_OnlyByTitleId(string file, bool found)
        {
            await AddFile(1, "Bayonetta 3", "Bayonetta 3 [01004A4000B3A000].nsp");
            Directory.Delete(_extras);
            var source = Put(Path.Combine(_lib, "switch2", "Patches+DLCs"), file);
            var resort = Resort();

            var issues = await Misplaced(resort);
            await Apply(resort, issues.Where(i => i.GameId != null));

            Assert.That((issues.Single().GameId, issues.Single().PlatformId), Is.EqualTo(found ? ((int?)1, Switch) : (null, Switch2)));
            Assert.That(File.Exists(found ? Path.Combine(_switch, "Bayonetta 3", "DLC", file) : source), Is.True);
        }

        // Only where a package stands alone: a .pkg and its .rap stay together
        [Test]
        public async Task OtherPlatforms_AreLeft()
        {
            var folder = Path.Combine(_lib, "ps3", "Updates+DLCs");
            Put(folder, "Skate 3 DLC.pkg");
            Put(Path.Combine(_lib, "ps3", "Skate 3"), "game.iso");
            await Add(1, "Skate 3", Path.Combine(_lib, "ps3", "Skate 3"), 22);

            Assert.That(await Misplaced(Resort()), Is.Empty);
        }

        [Test]
        public async Task ScanOfOneGame_DoesNotLookForUpdates_AndKeepsThoseFound()
        {
            await AddFile(1, "Bayonetta 3", "Bayonetta 3.nsp");
            Put(_extras, BayonettaUpdate);
            var resort = Resort();
            await resort.ScanAsync();

            Assert.That(await resort.ScanAsync(new ResortScanRequest { GameId = 1 }), Is.Empty);
            Assert.That(resort.LastScanResults.Select(i => i.IssueType), Is.EqualTo(new[] { IssueType.MisplacedPatchOrDlc }));
        }

        // Without {Title} a single file has no folder of its own, and one another game lies in is not its own either
        [TestCase("{Platform}", false)]
        [TestCase("{Platform}/{Title}", true)]
        public async Task GameWithoutAFolderOfItsOwn_NothingIsProposed(string pattern, bool taken)
        {
            await AddFile(1, "Bayonetta 3", "Bayonetta 3.nsp");
            if (taken) await AddFile(2, "Bayonetta Origins", "Bayonetta 3/origins.nsp");
            Put(_extras, BayonettaUpdate);

            var issue = (await Misplaced(Resort(pattern: pattern))).Single();

            Assert.That((issue.GameId, issue.ProposedAction), Is.EqualTo(((int?)null, OperationType.LinkOrphan)));
            Assert.That(issue.Description, Does.Contain("no folder of its own"));
        }

        [Test]
        public async Task FileThatIsALibraryEntry_IsLeft()
        {
            await AddFolder(1, "Bayonetta 3", "Bayonetta 3");
            await Add(2, "V Bayonetta 3", Put(_extras, BayonettaUpdate));

            var issue = (await Misplaced(Resort())).Single();

            Assert.That((issue.GameId, issue.ProposedAction), Is.EqualTo(((int?)null, OperationType.LinkOrphan)));
        }

        // ── Moving ──────────────────────────────────────────────────────

        // The game's folder is renamed in the same run, listed before its update: both end in the folder it has then
        [Test]
        public async Task GameFolderRenamedInTheSameRun_HasTheFileToo()
        {
            await AddFolder(1, "Bayonetta 3", "bayo3");
            Put(_extras, BayonettaUpdate, "update");
            await ScanLibrary();
            var resort = Resort();

            var plan = await Apply(resort, await resort.ScanAsync());

            var file = Path.Combine(_switch, "Bayonetta 3", "Patches", BayonettaUpdate);
            Assert.That(plan.Operations.Select(o => (o.Type, o.Status)), Is.EqualTo(new[]
                { (OperationType.MoveSupplementaryFile, OperationStatus.Applied), (OperationType.RenameGameFolder, OperationStatus.Applied) }));
            Assert.That(File.ReadAllText(file), Is.EqualTo("update"));
            Assert.That(Directory.Exists(Path.Combine(_switch, "bayo3")), Is.False);
            Assert.That(Rows().Select(r => (r.Game, r.Path)), Is.EqualTo(new[] { (1, file) }));
            Assert.That(await Resort().ScanAsync(), Is.Empty);
        }

        // The single file itself moves into the platform folder in the same run
        [Test]
        public async Task SingleFileMovedInTheSameRun_ItsUpdateIsInItsFolder()
        {
            await Add(1, "Bayonetta 3", Put(Path.Combine(_lib, "switchgames"), "Bayonetta 3.nsp", "game"));
            Put(_extras, BayonettaUpdate, "update");
            var resort = Resort();

            var plan = await Apply(resort, await resort.ScanAsync());

            Assert.That(plan.Operations.Select(o => o.Status), Is.All.EqualTo(OperationStatus.Applied));
            Assert.That(Games().Single().Path, Is.EqualTo(Path.Combine(_switch, "Bayonetta 3.nsp")));
            var file = Path.Combine(_switch, "Bayonetta 3", "Patches", BayonettaUpdate);
            Assert.That(Rows().Select(r => (r.Game, r.Path)), Is.EqualTo(new[] { (1, file) }));
            await ScanLibrary();
            Assert.That(Rows().Select(r => (r.Game, r.Path)), Is.EqualTo(new[] { (1, file) }));
        }

        [TestCase(ConflictResolution.Skip)]
        [TestCase(ConflictResolution.RenameSuffix)]
        public async Task TargetTaken_IsNeverReplaced(ConflictResolution resolution)
        {
            await AddFolder(1, "Bayonetta 3", "Bayonetta 3");
            var there = Put(Path.Combine(_switch, "Bayonetta 3"), "Patches/" + BayonettaUpdate, "the one there");
            var source = Put(_extras, BayonettaUpdate, "new");
            var resort = Resort();

            var op = (await Apply(resort, await Misplaced(resort), resolution)).Operations.Single();

            Assert.That(File.ReadAllText(there), Is.EqualTo("the one there"));
            Assert.That(op.Status, Is.EqualTo(resolution == ConflictResolution.Skip ? OperationStatus.Skipped : OperationStatus.Applied), op.ErrorMessage);
            Assert.That(File.ReadAllText(resolution == ConflictResolution.Skip ? source : Path.Combine(_switch, "Bayonetta 3", "Patches", "v-bayonetta_3_v65536 (2).nsp")), Is.EqualTo("new"));
        }

        [TestCase(ConflictResolution.Skip)]
        [TestCase(ConflictResolution.RenameSuffix)]
        public async Task TwoFilesOfOneNameInARun_BothAreKept(ConflictResolution resolution)
        {
            await AddFolder(1, "Bayonetta 3", "Bayonetta 3");
            Put(_extras, "Bayonetta 3/update.nsp", "one");
            var second = Put(_extras, "Bayonetta 3 [v131072]/update.nsp", "two");
            var resort = Resort();

            await Apply(resort, await Misplaced(resort), resolution);

            var left = Directory.GetFiles(_lib, "update*.nsp", SearchOption.AllDirectories).Select(File.ReadAllText);
            Assert.That(left, Is.EquivalentTo(new[] { "one", "two" }));
            Assert.That(Directory.Exists(_extras), Is.EqualTo(resolution == ConflictResolution.Skip));
        }

        // The scan had linked the file to a game it is none of: that row goes, the right game has it once
        [Test]
        public async Task RowOfAnotherGame_Goes()
        {
            await AddFolder(1, "Bayonetta 2", "Bayonetta 2");
            var source = Put(_extras, BayonettaUpdate);
            await ScanLibrary();
            Assert.That(Rows().Select(r => r.Game), Is.EqualTo(new[] { 1 }));
            await AddFolder(2, "Bayonetta 3", "Bayonetta 3");
            var resort = Resort();

            await Apply(resort, await Misplaced(resort));

            Assert.That(Rows(), Is.EqualTo(new[] { (2, "Patch", (string?)"v65536", (string?)null, Path.Combine(_switch, "Bayonetta 3", "Patches", BayonettaUpdate)) }));
            Assert.That(File.Exists(source), Is.False);
        }

        // With a row or without one: when it can't be saved the file is back where it was, and no folder is left behind
        [TestCase(true, nameof(IGameRepository.UpdateGameFilePathAsync))]
        [TestCase(true, nameof(IGameRepository.UpsertGameFilesAsync))]
        [TestCase(false, nameof(IGameRepository.UpsertGameFilesAsync))]
        public async Task RowThatCannotFollow_TheFileGoesBack(bool scanned, string method)
        {
            await AddFile(1, "Bayonetta 3", "Bayonetta 3.nsp");
            var source = Put(_extras, BayonettaUpdate, "update");
            if (scanned) await ScanLibrary();
            var rows = Rows();
            var resort = Resort(Failing(method));

            var op = (await Apply(resort, await Misplaced(resort))).Operations.Single();

            Assert.That((op.Status, op.ErrorMessage), Is.EqualTo((OperationStatus.Failed, "database is locked")));
            Assert.That(File.ReadAllText(source), Is.EqualTo("update"));
            Assert.That(Directory.Exists(Path.Combine(_switch, "Bayonetta 3")), Is.False);
            Assert.That(Rows(), Is.EqualTo(rows));
            Assert.That(rows, Has.Count.EqualTo(scanned ? 1 : 0));
        }

        // A rename refused because the game's folder is another volume: the file is copied, whole, and the source goes
        [Test]
        public async Task GameOnAnotherVolume_TheFileIsCopied()
        {
            await AddFolder(1, "Bayonetta 3", "Bayonetta 3");
            Put(_extras, BayonettaUpdate, "update");
            var resort = Resort();
            resort.RenameDirectory = (_, _) => throw new IOException("Invalid cross-device link", OperatingSystem.IsWindows() ? unchecked((int)0x80070011) : 18);

            var op = (await Apply(resort, await Misplaced(resort))).Operations.Single();

            Assert.That(op.Status, Is.EqualTo(OperationStatus.Applied), op.ErrorMessage);
            Assert.That(File.ReadAllText(op.TargetPath), Is.EqualTo("update"));
            Assert.That(Directory.Exists(_extras), Is.False);
        }

        [Test]
        public async Task LinkedFilesAndFolders_AreLeft()
        {
            if (OperatingSystem.IsWindows()) Assert.Ignore("needs the right to create links");
            await AddFolder(1, "Bayonetta 3", "Bayonetta 3");
            var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
            File.CreateSymbolicLink(Path.Combine(_extras, "bayonetta_3_update.nsp"), Put(outside, "real.nsp"));
            Put(outside, "extras/bayonetta_3_dlc.nsp");
            Directory.CreateSymbolicLink(Path.Combine(_switch, "Updates"), Path.Combine(outside, "extras"));
            var source = Put(_extras, BayonettaUpdate);
            Directory.CreateSymbolicLink(Path.Combine(_switch, "Bayonetta 3", "Patches"), outside);
            var resort = Resort();

            var issues = await Misplaced(resort);
            var op = (await Apply(resort, issues)).Operations.Single();

            Assert.That((op.SourcePath, op.Status), Is.EqualTo((source, OperationStatus.Failed)));
            Assert.That(op.ErrorMessage, Does.Contain("symlink"));
            Assert.That(File.Exists(source), Is.True);
        }

        [Test]
        public async Task Cancel_LeavesTheRest()
        {
            await AddFolder(1, "Bayonetta 3", "Bayonetta 3");
            Put(_extras, "a_bayonetta 3/update a.nsp");
            Put(_extras, "bayonetta 3/update b.nsp");
            var resort = Resort();
            resort.RenameDirectory = (from, to) => { resort.Cancel(); Directory.Move(from, to); };

            var plan = await Apply(resort, await Misplaced(resort));

            Assert.That(plan.Operations.Select(o => o.Status), Is.EqualTo(new[] { OperationStatus.Applied, OperationStatus.Skipped }));
            Assert.That(plan.Operations.Select(o => File.Exists(o.SourcePath)), Is.EqualTo(new[] { false, true }));
        }

        // The game was renamed, moved or given to another platform since the scan: what it showed is not what would happen
        [TestCase("moved")]
        [TestCase("reassigned")]
        [TestCase("deleted")]
        public async Task GameChangedSinceTheScan_IsRefused(string change)
        {
            await AddFolder(1, "Bayonetta 3", "Bayonetta 3");
            var source = Put(_extras, BayonettaUpdate);
            var resort = Resort();
            var issues = await Misplaced(resort);
            using (var ctx = new RetroArrDbContext(_db))
            {
                var game = ctx.Games.Single();
                if (change == "moved") { Directory.Move(game.Path!, Path.Combine(_switch, "Bayo")); game.Path = Path.Combine(_switch, "Bayo"); }
                if (change == "reassigned") game.PlatformId = Switch2;
                if (change == "deleted") ctx.Games.Remove(game);
                ctx.SaveChanges();
            }

            var op = (await Apply(resort, issues)).Operations.Single();

            Assert.That((op.Status, op.ErrorMessage), Is.EqualTo((OperationStatus.Failed, "The game changed since the scan. Scan again.")));
            Assert.That(File.Exists(source), Is.True);
        }

        // After a restart: one file not moved yet, one moved whose row was not saved. Both end with their game.
        [TestCase(false)]
        [TestCase(true)]
        public async Task Resume_AfterARestart(bool moved)
        {
            await AddFile(1, "Bayonetta 3", "Bayonetta 3.nsp");
            var source = Put(_extras, BayonettaUpdate, "update");
            await ScanLibrary();
            var target = Path.Combine(_switch, "Bayonetta 3", "Patches", BayonettaUpdate);
            var plan = new OperationPlan();
            plan.Operations.Add(new StructureOperation
            {
                IssueId = "left", Type = OperationType.MoveSupplementaryFile, SourcePath = source, TargetPath = target, GameId = 1, PlatformId = Switch,
                IssueType = nameof(IssueType.MisplacedPatchOrDlc)
            });
            if (moved)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(source, target);
            }
            var folder = Directory.CreateDirectory(Path.Combine(Config().GetConfigDirectory(), "resort")).FullName;
            File.WriteAllText(Path.Combine(folder, "active_plan.json"), System.Text.Json.JsonSerializer.Serialize(plan));

            var op = (await Resort().ResumeAsync())!.Operations.Single();

            Assert.That(op.Status, Is.EqualTo(moved ? OperationStatus.Skipped : OperationStatus.Applied), op.ErrorMessage);
            Assert.That(File.ReadAllText(target), Is.EqualTo("update"));
            Assert.That(Games().Single().Path, Is.EqualTo(Path.Combine(_switch, "Bayonetta 3.nsp")));
            Assert.That(Rows().Select(r => (r.Game, r.Type, r.Path)), Is.EqualTo(new[] { (1, "Patch", target) }));
            Assert.That(Directory.Exists(_extras), Is.False);
        }

        // The plan on disk says what went into a folder before that folder moves, so a resume doesn't look for it there again
        [Test]
        public async Task PlanIsStored_BeforeTheGamesFolderMoves()
        {
            await AddFolder(1, "Bayonetta 3", "bayo3");
            Put(_extras, BayonettaUpdate);
            var resort = Resort();
            OperationPlan? stored = null;
            resort.RenameDirectory = (from, to) =>
            {
                if (from.EndsWith("bayo3", StringComparison.Ordinal))
                    stored = System.Text.Json.JsonSerializer.Deserialize<OperationPlan>(File.ReadAllText(Path.Combine(Config().GetConfigDirectory(), "resort", "active_plan.json")));
                Directory.Move(from, to);
            };

            await Apply(resort, await resort.ScanAsync());

            Assert.That(stored!.Operations.Select(o => (o.Type, o.Status)), Is.EqualTo(new[]
                { (OperationType.MoveSupplementaryFile, OperationStatus.Applied), (OperationType.RenameGameFolder, OperationStatus.Pending) }));
        }

        [Test]
        public async Task SteamLibrary_IsLeft()
        {
            var game = Path.Combine(_switch, "Bayonetta 3");
            Put(game, "steamapps/game.nsp");
            await Add(1, "Bayonetta 3", game);

            Assert.That((await Only(BayonettaUpdate)).ProposedAction, Is.EqualTo(OperationType.LinkOrphan));
        }
    }
}
