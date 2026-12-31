using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using RetroArr.Core.Configuration;
using RetroArr.Core.Data;
using RetroArr.Core.Download;
using RetroArr.Core.Games;
using RetroArr.Core.IO;
using RetroArr.Core.Rename;
using RetroArr.Core.Test.Games;

namespace RetroArr.Core.Test.Download
{
    [TestFixture]
    public class RenameOnImportTest
    {
        private string _root = null!;
        private DbContextOptions<RetroArrDbContext> _db = null!;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "retroarr_rename_" + Path.GetRandomFileName());
            Directory.CreateDirectory(Path.Combine(_root, "config"));
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }

        private string Library => Path.Combine(_root, "library");

        private static MediaSettings Rename(string scope, string template = "{Title}", string conflict = "Skip") =>
            new MediaSettings { RenameOnImport = true, ApplyRenameToPlatforms = scope, MainFileTemplate = template, FileConflictBehavior = conflict };

        // A game on the platform with its folder in the library; returns the processor and the game folder
        private async Task<(PostDownloadProcessor Processor, string Folder)> SetUpAsync(string title, int platformId, MediaSettings? settings = null,
            IFileMoverService? mover = null, Action<Game>? seed = null, bool torrent = false)
        {
            var config = new ConfigurationService(_root);
            var platform = PlatformDefinitions.AllPlatforms.Single(p => p.Id == platformId);
            var folder = Directory.CreateDirectory(Path.Combine(Library, platform.FolderName, title)).FullName;
            settings ??= new MediaSettings();
            settings.FolderPath = Library;
            settings.DestinationPath = Library;
            config.SaveMediaSettings(settings);
            config.SavePostDownloadSettings(new PostDownloadSettings { EnableAutoMove = true, EnableAutoExtract = false, EnableDeepClean = false });
            if (torrent) config.SaveDownloadClients(new List<DownloadClient> { new DownloadClient { Id = 1, Name = "client", Implementation = "qBittorrent" } });

            _db = new DbContextOptionsBuilder<RetroArrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
            using (var ctx = new RetroArrDbContext(_db))
            {
                var game = new Game { Id = 1, Title = title, PlatformId = platformId, Path = folder };
                seed?.Invoke(game);
                ctx.Games.Add(game);
                await ctx.SaveChangesAsync();
            }

            var processor = new PostDownloadProcessor(config, mover ?? new FileMoverService(),
                new SqliteGameRepository(new DbFactory(_db)), null!, new ArchiveService(), new TitleCleanerService(),
                new FileRenamer(new TemplateRenderer()));
            return (processor, folder);
        }

        private Game GameRow(int id = 1)
        {
            using var ctx = new RetroArrDbContext(_db);
            return ctx.Games.Single(g => g.Id == id);
        }

        private string Downloads => Directory.CreateDirectory(Path.Combine(_root, "downloads")).FullName;

        private Task<PostDownloadResult> ImportFileAsync(PostDownloadProcessor processor, string fileName, string content,
            string? release = null, string? platformFolder = null)
        {
            var file = Path.Combine(Downloads, fileName);
            File.WriteAllText(file, content);
            return processor.ProcessCompletedDownloadAsync(new DownloadStatus
            {
                Id = fileName, Name = release ?? Path.GetFileNameWithoutExtension(fileName), DownloadPath = file, GameId = 1,
                PlatformFolder = platformFolder, State = DownloadState.Completed
            });
        }

        private string MakeRelease(string release, params (string Name, byte[] Content)[] files)
        {
            var folder = Directory.CreateDirectory(Path.Combine(Downloads, release)).FullName;
            foreach (var (name, content) in files)
            {
                var path = Path.Combine(folder, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, content);
            }
            return folder;
        }

        private Task<PostDownloadResult> ImportFolderAsync(PostDownloadProcessor processor, string release, params (string Name, string Content)[] files) =>
            ImportFolderAsync(processor, release, false, null, files.Select(f => (f.Name, Encoding.UTF8.GetBytes(f.Content))).ToArray());

        private Task<PostDownloadResult> ImportFolderAsync(PostDownloadProcessor processor, string release, bool torrent, string? subfolder, params (string Name, byte[] Content)[] files)
        {
            var folder = MakeRelease(release, files);
            return processor.ProcessCompletedDownloadAsync(new DownloadStatus
            {
                Id = release, ClientId = torrent ? 1 : 0, Name = release, DownloadPath = folder, GameId = 1,
                ImportSubfolder = subfolder, State = DownloadState.Completed
            });
        }

        private static string[] Names(string folder) =>
            Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/')).OrderBy(n => n, StringComparer.Ordinal).ToArray();

        // Track data is bigger than its descriptor, so the descriptor has to win ExecutablePath on rank
        private static string Big(string tag) => tag + new string('.', 4096);

        private static string Cue(params string[] bins) =>
            string.Concat(bins.Select((b, i) => $"FILE \"{b}\" BINARY\n  TRACK {i + 1:00} MODE2/2352\n    INDEX 01 00:00:00\n"));

        // ── Single files ────────────────────────────────────────────────

        [TestCase("Skip")]
        [TestCase("Suffix")]
        [TestCase("Overwrite")]
        public async Task Disc1ThenDisc2_KeepTheirDiscTokens(string conflict)
        {
            var (processor, folder) = await SetUpAsync("Final Fantasy VII", 20, Rename("ps1", conflict: conflict));

            var one = await ImportFileAsync(processor, "Final Fantasy VII (USA) (Disc 1).chd", "disc1");
            var two = await ImportFileAsync(processor, "Final Fantasy VII (USA) (Disc 2).chd", "disc2");

            Assert.That(one.Success && two.Success, Is.True, one.Reason + two.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "Final Fantasy VII (Disc 1).chd", "Final Fantasy VII (Disc 2).chd" }));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Final Fantasy VII (Disc 1).chd")), Is.EqualTo("disc1"));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Final Fantasy VII (Disc 2).chd")), Is.EqualTo("disc2"));
        }

        [Test]
        public async Task OtherRegion_LabelledFromTheFile_NotFromTheGame()
        {
            var (processor, folder) = await SetUpAsync("Advance Wars", 52, Rename("gba", "{Title} ({Region})"), seed: g => g.Region = "USA");

            await ImportFileAsync(processor, "Advance Wars (USA).gba", "usa");
            await ImportFileAsync(processor, "Advance Wars (Europe).gba", "eur");

            Assert.That(Names(folder), Is.EqualTo(new[] { "Advance Wars (Europe).gba", "Advance Wars (USA).gba" }));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Advance Wars (USA).gba")), Is.EqualTo("usa"));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Advance Wars (Europe).gba")), Is.EqualTo("eur"));
        }

        [Test]
        public async Task EmptyTokens_LeaveNoEmptyBrackets()
        {
            var (processor, folder) = await SetUpAsync("Advance Wars", 52, Rename("gba", "{Title} ({Region}) [{Languages}]"));

            await ImportFileAsync(processor, "aw.gba", "rom");

            Assert.That(Names(folder), Is.EqualTo(new[] { "Advance Wars.gba" }));
        }

        [Test]
        public async Task IdenticalReimport_IsAlreadyThere()
        {
            var (processor, folder) = await SetUpAsync("Advance Wars", 52, Rename("gba", "{Title} ({Region})"));
            await ImportFileAsync(processor, "Advance Wars (USA).gba", "usa");
            var file = Path.Combine(folder, "Advance Wars (USA).gba");
            var stamp = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(file, stamp);

            var again = await ImportFileAsync(processor, "Advance Wars (USA).gba", "usa");

            Assert.That(again.Success, Is.True, again.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "Advance Wars (USA).gba" }));
            Assert.That(File.GetLastWriteTimeUtc(file), Is.EqualTo(stamp), "library file was replaced");
            Assert.That(File.Exists(Path.Combine(Downloads, "Advance Wars (USA).gba")), Is.False, "source was kept");
        }

        [TestCase("Skip")]
        [TestCase("Suffix")]
        [TestCase("Overwrite")]
        public async Task SameNameOtherContent(string conflict)
        {
            var (processor, folder) = await SetUpAsync("Advance Wars", 52, Rename("gba", conflict: conflict));
            await ImportFileAsync(processor, "Advance Wars.gba", "one");

            var second = await ImportFileAsync(processor, "Advance Wars.gba", "two");

            Assert.That(File.ReadAllText(Path.Combine(folder, "Advance Wars.gba")), Is.EqualTo("one"));
            if (conflict != "Suffix")
            {
                Assert.That(second.Success, Is.False);
                Assert.That(second.Reason, Does.Contain("not overwriting"));
                Assert.That(File.Exists(Path.Combine(Downloads, "Advance Wars.gba")), Is.True, "source was removed");
                Assert.That(Names(folder), Is.EqualTo(new[] { "Advance Wars.gba" }));
            }
            else
            {
                Assert.That(second.Success, Is.True, second.Reason);
                Assert.That(File.ReadAllText(Path.Combine(folder, "Advance Wars (1).gba")), Is.EqualTo("two"));
            }
        }

        [Test]
        public async Task Suffix_TagAlreadyInTheName_IsNotRepeated()
        {
            var (processor, folder) = await SetUpAsync("Advance Wars", 52, Rename("gba", "{Title} ({Region})", "Suffix"));

            await ImportFileAsync(processor, "Advance Wars (USA).gba", "one");
            var second = await ImportFileAsync(processor, "Advance Wars (USA).gba", "two");

            Assert.That(second.Success, Is.True, second.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "Advance Wars (USA) (1).gba", "Advance Wars (USA).gba" }));
        }

        [TestCase("Super Mario World", "Super Mario World.gba", "Super Mario World", "Super Mario World.gba")]
        [TestCase("Advance Wars", "aw.gba", "Advance Wars (Europe)", "Advance Wars (Europe).gba")]
        public async Task Region_FromBracketTags_OfTheFileElseTheRelease(string title, string file, string release, string expected)
        {
            var (processor, folder) = await SetUpAsync(title, 52, Rename("gba", "{Title} ({Region})"));

            await ImportFileAsync(processor, file, "rom", release);

            Assert.That(Names(folder), Is.EqualTo(new[] { expected }));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task TwoUnversionedPatches_BothKept(bool rename)
        {
            var (processor, folder) = await SetUpAsync("Hades", 1, rename ? Rename("pc") : null);

            var a = await ImportFileAsync(processor, "Hades Update.zip", "patchA");
            var b = await ImportFileAsync(processor, "Hades Hotfix.zip", "patchB");

            Assert.That(a.Success && b.Success, Is.True, a.Reason + b.Reason);
            var patches = Directory.GetFiles(Path.Combine(folder, "Patches")).Select(File.ReadAllText);
            Assert.That(patches, Is.EquivalentTo(new[] { "patchA", "patchB" }));
        }

        // A game that is a single file keeps its path: a folder with nothing but the update in it
        // looks emptied, and the game would count as missing and be searched again
        [Test]
        public async Task UpdateForASingleFileGame_KeepsItsPath()
        {
            var rom = Path.Combine(Library, "gba", "Advance Wars.gba");
            var (processor, folder) = await SetUpAsync("Advance Wars", 52, seed: g =>
            {
                File.WriteAllText(rom, "rom");
                g.Path = rom;
                g.ExecutablePath = rom;
                g.Status = GameStatus.Downloaded;
            });

            var result = await ImportFileAsync(processor, "Advance Wars Update v1.1.ips", "ips");

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "Patches/Advance Wars-Patch-v1.1.ips" }));
            Assert.That(GameRow().Path, Is.EqualTo(rom));
            Assert.That(MediaScannerService.CheckContent(GameRow(), new[] { Library }), Is.EqualTo(GameContent.Present));
        }

        // A game that moves into a folder of its own runs from there: an exe left on a library file outside it would
        // have the scan take the game back and leave the folder behind. An installed game outside the library keeps its exe.
        [TestCase("loose")]
        [TestCase("platform")]
        [TestCase("installed")]
        public async Task GameMovingIntoItsOwnFolder_RunsFromThere(string before)
        {
            string? exe = null;
            var (processor, folder) = await SetUpAsync("Wipeout", 20, seed: g =>
            {
                var platformFolder = Path.GetDirectoryName(g.Path)!;
                exe = before == "installed" ? Path.Combine(_root, "installed", "Wipeout.exe") : Path.Combine(platformFolder, "Wipeout (USA).bin");
                Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
                File.WriteAllText(exe, "old");
                g.Path = before switch { "loose" => exe, "platform" => platformFolder, _ => null };
                g.ExecutablePath = exe;
            });

            var result = await ImportFileAsync(processor, "Wipeout (Europe).bin", "new");

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(GameRow().Path, Is.EqualTo(folder));
            Assert.That(GameRow().ExecutablePath, Is.EqualTo(before == "installed" ? exe : Path.Combine(folder, "Wipeout.bin")));
        }

        [TestCase("Hades.Update.v1.2-RUNE", "Patches/Hades - Update 1.2 [RUNE].zip")]
        [TestCase("Hades DLC Soundtrack", "DLC/Hades - DLC - Soundtrack.zip")]
        public async Task PatchAndDlc_NamedByTheirTemplates(string release, string expected)
        {
            var settings = Rename("pc");
            settings.IncludeReleaseGroupInFilename = true;
            var (processor, folder) = await SetUpAsync("Hades", 1, settings);

            var result = await ImportFolderAsync(processor, release, ("hades.zip", "content"));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { expected }));
        }

        // A tarball keeps both of its extensions under every name it can get
        [TestCase("hades-1.38.tar.gz", "Hades.tar.gz")]
        [TestCase("Hades Update v1.38.tar.gz", "Patches/Hades-Patch-v1.38.tar.gz")]
        [TestCase("Hades DLC Soundtrack.tar.xz", "DLC/Hades-DLC-Soundtrack.tar.xz")]
        public async Task Tarball_KeepsItsDoubleExtension(string file, string expected)
        {
            var (processor, folder) = await SetUpAsync("Hades", 1);

            var result = await ImportFileAsync(processor, file, "tar", file);

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { expected }));
        }

        // Mapped as the main game, a release named like an update is the game and lands in its folder
        [Test]
        public async Task MappedAsMain_IsTheGame()
        {
            var (processor, folder) = await SetUpAsync("Advance Wars", 52);

            var result = await ImportFolderAsync(processor, "Advance Wars Update v1.1", false, "Main", ("Advance Wars Update v1.1.gba", Encoding.ASCII.GetBytes("rom")));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "Advance Wars.gba" }));
            Assert.That(GameRow().ExecutablePath, Is.EqualTo(Path.Combine(folder, "Advance Wars.gba")));
            Assert.That(GameRow().Status, Is.EqualTo(GameStatus.Downloaded));
        }

        // A subfolder is Main, Patches or DLC. Anything else, a path above all, is ignored and the import goes by what the
        // release is: nothing lands outside the game's folder.
        [TestCase("../x")]
        [TestCase("Patches/../..")]
        [TestCase("absolute")]
        [TestCase("Extras")]
        public async Task UnknownSubfolder_IsIgnored(string subfolder)
        {
            var (processor, folder) = await SetUpAsync("Advance Wars", 52);
            var outside = Path.Combine(_root, "outside");

            var result = await ImportFolderAsync(processor, "Advance Wars (USA)", false, subfolder == "absolute" ? outside : subfolder,
                ("Advance Wars (USA).gba", Encoding.ASCII.GetBytes("rom")));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "Advance Wars.gba" }));
            Assert.That(Directory.GetFileSystemEntries(Path.Combine(Library, "gba")).Select(Path.GetFileName), Is.EqualTo(new[] { "Advance Wars" }));
            Assert.That(Directory.Exists(outside), Is.False);
        }

        // An update or DLC is linked to the game as the scan links one, relative to the folder its files are counted from.
        // Beside a game that is one file in its platform folder nothing else would ever read the Patches folder.
        [TestCase(true, "Advance Wars Update v1.1.ips", "Patch", "Advance Wars/Patches/Advance Wars-Patch-v1.1.ips", "1.1", null)]
        [TestCase(true, "Advance Wars DLC Maps.ips", "DLC", "Advance Wars/DLC/Advance Wars-DLC-Maps.ips", null, "Maps")]
        [TestCase(false, "Advance Wars Update v1.1.ips", "Patch", "Patches/Advance Wars-Patch-v1.1.ips", "1.1", null)]
        public async Task UpdateOrDlc_IsLinkedToTheGame(bool singleFile, string file, string type, string relative, string? version, string? contentName)
        {
            var rom = Path.Combine(Library, "gba", "Advance Wars.gba");
            var (processor, folder) = await SetUpAsync("Advance Wars", 52, seed: g =>
            {
                if (!singleFile) return;
                File.WriteAllText(rom, "rom");
                g.Path = rom;
                g.ExecutablePath = rom;
            });

            var result = await ImportFileAsync(processor, file, "content");

            Assert.That(result.Success, Is.True, result.Reason);
            using var ctx = new RetroArrDbContext(_db);
            var linked = ctx.GameFiles.Where(f => f.GameId == 1).ToList();
            Assert.That(linked.Select(f => (f.RelativePath, f.FileType, f.Version, f.ContentName)), Is.EqualTo(new[] { (relative, type, version, contentName) }));
            Assert.That(File.Exists(Path.Combine(singleFile ? Path.GetDirectoryName(rom)! : folder, relative)), Is.True);
        }

        // A Switch update without a dotted version keeps the one in its brackets: two updates never share a name
        [Test]
        public async Task SwitchUpdate_KeepsItsVersion()
        {
            var (processor, folder) = await SetUpAsync("Metroid Dread", 46);

            var result = await ImportFileAsync(processor, "Metroid Dread [010093801237C800][v131072].nsp", "update");

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "Patches/Metroid Dread-Patch-v131072.nsp" }));
        }

        [TestCase(100, true)]
        [TestCase(100, false)]
        [TestCase(68, true)]
        [TestCase(68, false)]
        [TestCase(72, true)]
        [TestCase(72, false)]
        [TestCase(76, true)]
        [TestCase(76, false)]
        public async Task ArcadeRomset_KeepsItsName(int platformId, bool rename)
        {
            var (processor, folder) = await SetUpAsync("Metal Slug", platformId, rename ? Rename("arcade,naomi,chihiro,hikaru") : null);

            var result = await ImportFileAsync(processor, "mslug.zip", "set");

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "mslug.zip" }));
        }

        [TestCase(52, "Advance Wars", "Advance Wars (USA).gba", "Advance Wars.gba")]
        [TestCase(20, "Final Fantasy IX", "Final Fantasy IX (USA) (Disc 2).chd", "Final Fantasy IX (Disc 2).chd")]
        public async Task RenameOff_NamesAsBefore(int platformId, string title, string file, string expected)
        {
            var settings = new MediaSettings { RenameOnImport = false, ApplyRenameToPlatforms = "gba,ps1", MainFileTemplate = "{Title} ({Region})" };
            var (processor, folder) = await SetUpAsync(title, platformId, settings);

            await ImportFileAsync(processor, file, "rom");

            Assert.That(Names(folder), Is.EqualTo(new[] { expected }));
        }

        [Test]
        public async Task RenameOn_PlatformOutOfScope_NamesAsBefore()
        {
            var (processor, folder) = await SetUpAsync("Advance Wars", 52, Rename("pc", "{Title} ({Region})"));

            await ImportFileAsync(processor, "aw (USA).gba", "rom");

            Assert.That(Names(folder), Is.EqualTo(new[] { "Advance Wars.gba" }));
        }

        [Test]
        public async Task DiscToken_InTheTemplate_IsNotRepeated()
        {
            var (processor, folder) = await SetUpAsync("Final Fantasy VII", 20, Rename("ps1", "{Title} ({Disc})"));

            await ImportFileAsync(processor, "Final Fantasy VII (USA) (Disc 1).chd", "disc1");

            Assert.That(Names(folder), Is.EqualTo(new[] { "Final Fantasy VII (Disc 1).chd" }));
        }

        [Test]
        public async Task ReleaseGroupSuffix_OnImport()
        {
            var settings = Rename("pc");
            settings.IncludeReleaseGroupInFilename = true;
            var (processor, folder) = await SetUpAsync("Hades", 1, settings);

            var result = await ImportFolderAsync(processor, "Hades [FitGirl Repack]", ("hades.iso", "iso"));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "Hades [FitGirl].iso" }));
        }

        [Test]
        public async Task CaseOnlyDifference_NeverReplaces()
        {
            var (processor, folder) = await SetUpAsync("Advance Wars", 52);
            File.WriteAllText(Path.Combine(folder, "advance wars.gba"), "old");

            var result = await ImportFileAsync(processor, "Advance Wars (USA).gba", "new");

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Directory.GetFiles(folder).Select(File.ReadAllText), Is.EquivalentTo(new[] { "old", "new" }));
        }

        [TestCase(GameStatus.Missing, GameStatus.Downloaded)]
        [TestCase(GameStatus.Downloaded, GameStatus.Downloaded)]
        [TestCase(GameStatus.InstallerDetected, GameStatus.InstallerDetected)]
        public async Task MainImport_ClearsMissingSince(GameStatus before, GameStatus after)
        {
            var (processor, _) = await SetUpAsync("Advance Wars", 52, seed: g =>
            {
                g.Status = before;
                g.MissingSince = DateTime.UtcNow.AddDays(-3);
            });

            var result = await ImportFileAsync(processor, "Advance Wars (USA).gba", "rom");

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(GameRow().Status, Is.EqualTo(after));
            Assert.That(GameRow().MissingSince, Is.Null);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task ExtrasOnly_AreNotTheGame(bool folderRelease)
        {
            var (processor, folder) = await SetUpAsync("Advance Wars", 52, seed: g => g.Status = GameStatus.Missing);

            var result = folderRelease
                ? await ImportFolderAsync(processor, "AW Manual", ("manual.pdf", "pdf"), ("readme.txt", "r"))
                : await ImportFileAsync(processor, "manual.pdf", "pdf");

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Directory.GetFiles(folder), Is.Not.Empty);
            Assert.That(GameRow().ExecutablePath, Is.Null);
            Assert.That(GameRow().Status, Is.EqualTo(GameStatus.Missing));
        }

        // "worse" points at a file of the release that now lands with its cue, "other" at a file that is not part of the import
        [TestCase("missing")]
        [TestCase("nfo")]
        [TestCase("worse")]
        [TestCase("other")]
        [TestCase("equal")]
        public async Task ExecutablePath_Repointing(string before)
        {
            string? current = null;
            var (processor, folder) = await SetUpAsync("Final Fantasy VII", 20, Rename("ps1"), seed: g =>
            {
                var dir = g.Path!;
                current = before switch
                {
                    "missing" => Path.Combine(dir, "gone.chd"),
                    "nfo" => Path.Combine(dir, "info.nfo"),
                    "worse" => Path.Combine(dir, "Final Fantasy VII.bin"),
                    _ => Path.Combine(dir, "old.chd")
                };
                if (before != "missing") File.WriteAllText(current, "x");
                g.ExecutablePath = current;
            });

            var result = before switch
            {
                "worse" => await ImportFolderAsync(processor, "ff7", ("ff7.cue", Cue("ff7.bin")), ("ff7.bin", "x")),
                "other" => await ImportFileAsync(processor, "ff7.cue", "FILE \"ff7.bin\" BINARY"),
                _ => await ImportFileAsync(processor, "ff7.chd", "rom")
            };

            Assert.That(result.Success, Is.True, result.Reason);
            var expected = before switch
            {
                "worse" => Path.Combine(folder, "Final Fantasy VII.cue"),
                "other" or "equal" => current,
                _ => Path.Combine(folder, "Final Fantasy VII.chd")
            };
            Assert.That(GameRow().ExecutablePath, Is.EqualTo(expected));
        }

        // "outside": installed outside the library and without a path yet, so the import gives it its folder
        [TestCase(false)]
        [TestCase(true)]
        public async Task InstalledGame_KeepsItsExe_WhenAnInstallerIsImported(bool outside)
        {
            string? exe = null;
            var (processor, _) = await SetUpAsync("Hades", 1, seed: g =>
            {
                exe = outside ? Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "installed")).FullName, "Hades.exe") : Path.Combine(g.Path!, "Hades.exe");
                File.WriteAllText(exe, "game");
                if (outside) g.Path = null;
                g.ExecutablePath = exe;
                g.Status = GameStatus.Downloaded;
            });

            var result = await ImportFileAsync(processor, "setup_hades_1.38_(64bit)_(48493).exe", "installer", "Hades v1.38 GOG");

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(GameRow().ExecutablePath, Is.EqualTo(exe));
            Assert.That(GameRow().Status, Is.EqualTo(GameStatus.Downloaded), "the installed game lost its Play button");
        }

        private sealed class NoMetadata : RetroArr.Core.MetadataSource.IGameMetadataServiceFactory
        {
            public RetroArr.Core.MetadataSource.GameMetadataService CreateService() => null!;
            public void RefreshConfiguration() { }
        }

        // "other" and "same" are separate downloads of another or the same file, "itself" is the library file
        // and "folder" the library game folder
        [TestCase("other")]
        [TestCase("same")]
        [TestCase("itself")]
        [TestCase("folder")]
        public async Task GenericImport_NeverReplacesOrDeletesALibraryFile(string download)
        {
            var config = new ConfigurationService(_root);
            config.SaveMediaSettings(new MediaSettings { FolderPath = Library, DestinationPath = Library });
            config.SavePostDownloadSettings(new PostDownloadSettings { EnableAutoMove = true, EnableAutoExtract = false, EnableDeepClean = false });
            var existing = Path.Combine(Directory.CreateDirectory(Path.Combine(Library, "gba", "Advance Wars")).FullName, "Advance Wars.gba");
            File.WriteAllText(existing, "old");
            var source = Path.Combine(Downloads, "Advance Wars.gba");
            File.WriteAllText(source, download == "other" ? "new" : "old");
            _db = new DbContextOptionsBuilder<RetroArrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
            var processor = new PostDownloadProcessor(config, new FileMoverService(),
                new SqliteGameRepository(new DbFactory(_db)), new NoMetadata(), new ArchiveService(), new TitleCleanerService(), new FileRenamer(new TemplateRenderer()));

            var result = await processor.ProcessCompletedDownloadAsync(new DownloadStatus
            {
                Id = "x", Name = "Advance Wars", PlatformFolder = "gba", State = DownloadState.Completed,
                DownloadPath = download switch { "itself" => existing, "folder" => Path.GetDirectoryName(existing), _ => source }
            });

            Assert.That(File.ReadAllText(existing), Is.EqualTo("old"));
            Assert.That(Directory.GetFiles(Path.GetDirectoryName(existing)!), Has.Length.EqualTo(1));
            switch (download)
            {
                case "other":
                    Assert.That(result.Success, Is.False);
                    Assert.That(File.ReadAllText(source), Is.EqualTo("new"), "source was removed");
                    break;
                case "same":
                    Assert.That(result.Success, Is.True, result.Reason);
                    Assert.That(File.Exists(source), Is.False, "source was kept");
                    break;
                default:
                    Assert.That(result.Success, Is.True, result.Reason);
                    break;
            }
        }

        // A download folder that holds the library (a wrong path mapping) is refused: nothing imported, nothing deleted
        [Test]
        public async Task GenericImport_DownloadFolderHoldingTheLibrary_IsRefused()
        {
            var data = Directory.CreateDirectory(Path.Combine(_root, "data")).FullName;
            var library = Path.Combine(data, "library");
            var libraryFile = Path.Combine(Directory.CreateDirectory(Path.Combine(library, "gba", "Advance Wars")).FullName, "Advance Wars.gba");
            File.WriteAllText(libraryFile, "rom");
            var loose = Path.Combine(data, "Golden Sun.gba");
            File.WriteAllText(loose, "new");
            var config = new ConfigurationService(_root);
            config.SaveMediaSettings(new MediaSettings { FolderPath = library, DestinationPath = library });
            config.SavePostDownloadSettings(new PostDownloadSettings { EnableAutoMove = true, EnableAutoExtract = false, EnableDeepClean = false });
            _db = new DbContextOptionsBuilder<RetroArrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
            var processor = new PostDownloadProcessor(config, new FileMoverService(),
                new SqliteGameRepository(new DbFactory(_db)), new NoMetadata(), new ArchiveService(), new TitleCleanerService());

            var result = await processor.ProcessCompletedDownloadAsync(new DownloadStatus
            {
                Id = "x", Name = "data", PlatformFolder = "gba", DownloadPath = data, State = DownloadState.Completed
            });

            Assert.That(result.Success, Is.False);
            Assert.That(result.Reason, Does.Contain("overlaps the library"));
            Assert.That(File.ReadAllText(libraryFile), Is.EqualTo("rom"));
            Assert.That(File.ReadAllText(loose), Is.EqualTo("new"));
            Assert.That(Directory.GetDirectories(Path.Combine(library, "gba")).Select(Path.GetFileName), Is.EqualTo(new[] { "Advance Wars" }));
        }

        // A torrent that completes into the library: what extraction added there is imported where it lies and stays
        [Test]
        public async Task GenericImport_TorrentInTheLibrary_FilesExtractedThere_Stay()
        {
            var config = new ConfigurationService(_root);
            config.SaveMediaSettings(new MediaSettings { FolderPath = Library, DestinationPath = Library });
            config.SavePostDownloadSettings(new PostDownloadSettings { EnableAutoMove = true, EnableAutoExtract = true, EnableDeepClean = false });
            config.SaveDownloadClients(new List<DownloadClient> { new DownloadClient { Id = 1, Name = "client", Implementation = "qBittorrent" } });
            _db = new DbContextOptionsBuilder<RetroArrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
            var processor = new PostDownloadProcessor(config, new FileMoverService(),
                new SqliteGameRepository(new DbFactory(_db)), new NoMetadata(), new ArchiveService(), new TitleCleanerService());
            var release = Directory.CreateDirectory(Path.Combine(Library, "gba", "Golden Sun")).FullName;
            using (var zip = System.IO.Compression.ZipFile.Open(Path.Combine(release, "gs.zip"), System.IO.Compression.ZipArchiveMode.Create))
            using (var writer = new StreamWriter(zip.CreateEntry("Golden Sun.gba").Open()))
            {
                writer.Write("rom");
            }

            var result = await processor.ProcessCompletedDownloadAsync(new DownloadStatus
            {
                Id = "x", ClientId = 1, Name = "Golden Sun", PlatformFolder = "gba", DownloadPath = release, State = DownloadState.Completed
            });

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(release), Is.EqualTo(new[] { "Golden Sun.gba", "gs.zip" }));
        }

        // Compressed Switch dumps and Switch 2 packages are game files, a download of nothing else is imported
        [TestCase("Super Mario Odyssey.nsz")]
        [TestCase("Super Mario Odyssey.xcz")]
        [TestCase("Super Mario Odyssey.nup")]
        public async Task GenericImport_TakesCompressedSwitchDumps(string file)
        {
            var config = new ConfigurationService(_root);
            config.SaveMediaSettings(new MediaSettings { FolderPath = Library, DestinationPath = Library });
            config.SavePostDownloadSettings(new PostDownloadSettings { EnableAutoMove = true, EnableAutoExtract = false, EnableDeepClean = false });
            _db = new DbContextOptionsBuilder<RetroArrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
            var processor = new PostDownloadProcessor(config, new FileMoverService(),
                new SqliteGameRepository(new DbFactory(_db)), new NoMetadata(), new ArchiveService(), new TitleCleanerService());
            var release = MakeRelease("Super.Mario.Odyssey.NSW-VENOM", (file, Encoding.ASCII.GetBytes("dump")));

            var result = await processor.ProcessCompletedDownloadAsync(new DownloadStatus
            {
                Id = "x", Name = "Super.Mario.Odyssey.NSW-VENOM", PlatformFolder = "switch", DownloadPath = release, State = DownloadState.Completed
            });

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Directory.GetFiles(Path.Combine(Library, "switch"), file, SearchOption.AllDirectories), Has.Length.EqualTo(1));
        }

        // So are tarballs of every kind, a Linux build of a PC game
        [TestCase("Hades.tar.xz")]
        [TestCase("Hades.tar.bz2")]
        [TestCase("Hades.tar.zst")]
        [TestCase("Hades.tgz")]
        [TestCase("Hades.tbz2")]
        [TestCase("Hades.txz")]
        public async Task GenericImport_TakesTarballs(string file)
        {
            var config = new ConfigurationService(_root);
            config.SaveMediaSettings(new MediaSettings { FolderPath = Library, DestinationPath = Library });
            config.SavePostDownloadSettings(new PostDownloadSettings { EnableAutoMove = true, EnableAutoExtract = false, EnableDeepClean = false });
            _db = new DbContextOptionsBuilder<RetroArrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
            var processor = new PostDownloadProcessor(config, new FileMoverService(),
                new SqliteGameRepository(new DbFactory(_db)), new NoMetadata(), new ArchiveService(), new TitleCleanerService());
            var release = MakeRelease("Hades.Linux-GRP", (file, Encoding.ASCII.GetBytes("tar")));

            var result = await processor.ProcessCompletedDownloadAsync(new DownloadStatus
            {
                Id = "x", Name = "Hades.Linux-GRP", PlatformFolder = "windows", DownloadPath = release, State = DownloadState.Completed
            });

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Directory.GetFiles(Path.Combine(Library, "windows"), file, SearchOption.AllDirectories), Has.Length.EqualTo(1));
        }

        [Test]
        public async Task GenericImport_OfAWantedGame_KeepsWhatChangedMeanwhile()
        {
            var config = new ConfigurationService(_root);
            config.SaveMediaSettings(new MediaSettings { FolderPath = Library, DestinationPath = Library });
            config.SavePostDownloadSettings(new PostDownloadSettings { EnableAutoMove = true, EnableAutoExtract = false, EnableDeepClean = false });
            _db = new DbContextOptionsBuilder<RetroArrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
            using (var ctx = new RetroArrDbContext(_db))
            {
                ctx.Games.Add(new Game { Id = 1, Title = "Advance Wars", PlatformId = 52, Monitored = true });
                await ctx.SaveChangesAsync();
            }
            // The game is unmonitored after the import read it, right before it is written
            var repo = DispatchProxy.Create<IGameRepository, MissingContentTest.HookedRepository>();
            var hook = (MissingContentTest.HookedRepository)(object)repo;
            hook.Inner = new SqliteGameRepository(new DbFactory(_db));
            hook.Before = (method, _) =>
            {
                if (!method.Name.StartsWith("Update", StringComparison.Ordinal)) return;
                using var ctx = new RetroArrDbContext(_db);
                ctx.Games.Single().Monitored = false;
                ctx.SaveChanges();
            };
            var processor = new PostDownloadProcessor(config, new FileMoverService(), repo, new NoMetadata(), new ArchiveService(), new TitleCleanerService());
            var source = Path.Combine(Downloads, "Advance Wars.gba");
            File.WriteAllText(source, "rom");

            var result = await processor.ProcessCompletedDownloadAsync(new DownloadStatus
            {
                Id = "x", Name = "Advance Wars", PlatformFolder = "gba", DownloadPath = source, State = DownloadState.Completed
            });

            Assert.That(result.Success, Is.True, result.Reason);
            var game = GameRow();
            Assert.That(game.Monitored, Is.False, "the import wrote back the game it read before");
            Assert.That(game.ExecutablePath, Is.EqualTo(Path.Combine(Library, "gba", "Advance Wars", "Advance Wars.gba")));
        }

        // A generic import that finds the wanted game marks it downloaded, as a targeted import does, so the monitor stops
        // searching for it now and not at the next scan. A game whose path points elsewhere is the scan's to check.
        [TestCase(false)]
        [TestCase(true)]
        public async Task GenericImport_OfAWantedGame_MarksItDownloaded(bool pathElsewhere)
        {
            var config = new ConfigurationService(_root);
            config.SaveMediaSettings(new MediaSettings { FolderPath = Library, DestinationPath = Library });
            config.SavePostDownloadSettings(new PostDownloadSettings { EnableAutoMove = true, EnableAutoExtract = false, EnableDeepClean = false });
            _db = new DbContextOptionsBuilder<RetroArrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
            using (var ctx = new RetroArrDbContext(_db))
            {
                ctx.Games.Add(new Game
                {
                    Id = 1, Title = "Advance Wars", PlatformId = 52, Monitored = true, Status = GameStatus.Missing, MissingSince = DateTime.UtcNow.AddDays(-2),
                    Path = pathElsewhere ? Path.Combine(_root, "elsewhere", "Advance Wars") : null
                });
                await ctx.SaveChangesAsync();
            }
            var processor = new PostDownloadProcessor(config, new FileMoverService(),
                new SqliteGameRepository(new DbFactory(_db)), new NoMetadata(), new ArchiveService(), new TitleCleanerService());
            var source = Path.Combine(Downloads, "Advance Wars.gba");
            File.WriteAllText(source, "rom");

            var result = await processor.ProcessCompletedDownloadAsync(new DownloadStatus
            {
                Id = "x", Name = "Advance Wars", PlatformFolder = "gba", DownloadPath = source, State = DownloadState.Completed
            });

            Assert.That(result.Success, Is.True, result.Reason);
            var game = GameRow();
            Assert.That(File.Exists(game.ExecutablePath), Is.True, game.ExecutablePath);
            Assert.That(game.Status, Is.EqualTo(pathElsewhere ? GameStatus.Missing : GameStatus.Downloaded));
            Assert.That(game.MissingSince, pathElsewhere ? Is.Not.Null : Is.Null);
        }

        // ── Multi-file releases ─────────────────────────────────────────

        [Test]
        public async Task PcRepack_KeepsItsLayout()
        {
            var (processor, folder) = await SetUpAsync("Hades", 1, Rename("windows,pc,linux,macintosh"));

            var result = await ImportFolderAsync(processor, "Hades [FitGirl Repack]",
                ("setup.exe", "exe"), ("setup-fitgirl-01.bin", "one"), ("setup-fitgirl-02.bin", "two"), ("MD5/fitgirl-bins.md5", "md5"));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "MD5/fitgirl-bins.md5", "setup-fitgirl-01.bin", "setup-fitgirl-02.bin", "setup.exe" }));
            Assert.That(GameRow().ExecutablePath, Is.EqualTo(Path.Combine(folder, "setup.exe")));
            Assert.That(GameRow().Status, Is.EqualTo(GameStatus.InstallerDetected));
        }

        [TestCase("crlf")]
        [TestCase("bom")]
        public async Task CueBinTracks_RenamedAsSet(string kind)
        {
            var (processor, folder) = await SetUpAsync("Wipeout", 20, Rename("ps1"), torrent: true);
            var text = "REM GENRE \"Caf\u00e9\"\nFILE \"Wipeout (Europe) (Track 1).bin\" BINARY\n  TRACK 01 MODE1/2352\n    INDEX 01 00:00:00\n"
                     + "FILE \"Wipeout (Europe) (Track 2).bin\" BINARY\n  TRACK 02 AUDIO\n    INDEX 01 00:00:00\n";
            // one cue in Latin1 with CRLF (the é is a lone 0xE9 byte), one in UTF-8 with a BOM
            var cue = kind == "crlf"
                ? Encoding.Latin1.GetBytes(text.Replace("\n", "\r\n"))
                : Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(text)).ToArray();

            var result = await ImportFolderAsync(processor, "Wipeout (Europe)", true, null,
                ("Wipeout (Europe).cue", cue), ("Wipeout (Europe) (Track 1).bin", Encoding.ASCII.GetBytes(Big("t1"))), ("Wipeout (Europe) (Track 2).bin", Encoding.ASCII.GetBytes(Big("t2"))));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "Wipeout (Track 01).bin", "Wipeout (Track 02).bin", "Wipeout.cue" }));
            var expected = Encoding.Latin1.GetBytes(Encoding.Latin1.GetString(cue)
                .Replace("Wipeout (Europe) (Track 1).bin", "Wipeout (Track 01).bin")
                .Replace("Wipeout (Europe) (Track 2).bin", "Wipeout (Track 02).bin"));
            Assert.That(File.ReadAllBytes(Path.Combine(folder, "Wipeout.cue")), Is.EqualTo(expected));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Wipeout (Track 02).bin")), Is.EqualTo(Big("t2")));
            Assert.That(GameRow().ExecutablePath, Is.EqualTo(Path.Combine(folder, "Wipeout.cue")));
            Assert.That(File.ReadAllBytes(Path.Combine(Downloads, "Wipeout (Europe)", "Wipeout (Europe).cue")), Is.EqualTo(cue), "the seeded cue was changed");
        }

        [Test]
        public async Task SingleTrackCue_BinGetsTheCueStem()
        {
            var (processor, folder) = await SetUpAsync("Crash Bandicoot", 20, Rename("ps1"));

            var result = await ImportFolderAsync(processor, "Crash (USA)",
                ("Crash (USA).cue", Cue("Crash (USA).bin")), ("Crash (USA).bin", "bin"), ("Crash (USA).nfo", "nfo"));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "Crash Bandicoot.bin", "Crash Bandicoot.cue", "Crash Bandicoot.nfo" }));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Crash Bandicoot.cue")), Is.EqualTo(Cue("Crash Bandicoot.bin")));
        }

        [Test]
        public async Task M3uWithCues_RenamedAndRewritten()
        {
            var (processor, folder) = await SetUpAsync("Final Fantasy VII", 20, Rename("ps1"));

            var result = await ImportFolderAsync(processor, "FF7 (USA)",
                ("FF7 (USA).m3u", "#EXTM3U\n# discs\nFF7 (USA) (Disc 1).cue\nFF7 (USA) (Disc 2).cue\n"),
                ("FF7 (USA) (Disc 1).cue", Cue("FF7 (USA) (Disc 1).bin")), ("FF7 (USA) (Disc 1).bin", Big("d1")),
                ("FF7 (USA) (Disc 2).cue", Cue("FF7 (USA) (Disc 2).bin")), ("FF7 (USA) (Disc 2).bin", Big("d2")));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[]
            {
                "Final Fantasy VII (Disc 1).bin", "Final Fantasy VII (Disc 1).cue", "Final Fantasy VII (Disc 2).bin",
                "Final Fantasy VII (Disc 2).cue", "Final Fantasy VII.m3u"
            }));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Final Fantasy VII.m3u")),
                Is.EqualTo("#EXTM3U\n# discs\nFinal Fantasy VII (Disc 1).cue\nFinal Fantasy VII (Disc 2).cue\n"));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Final Fantasy VII (Disc 2).cue")), Is.EqualTo(Cue("Final Fantasy VII (Disc 2).bin")));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Final Fantasy VII (Disc 2).bin")), Is.EqualTo(Big("d2")));
            Assert.That(GameRow().ExecutablePath, Is.EqualTo(Path.Combine(folder, "Final Fantasy VII.m3u")));
        }

        [Test]
        public async Task M3uEntriesWithoutDiscTokens_GetDiscIndex()
        {
            var (processor, folder) = await SetUpAsync("Final Fantasy VII", 20, Rename("ps1"));

            var result = await ImportFolderAsync(processor, "ff7", ("ff7.m3u", "a.chd\r\n  b.chd  \r\n"), ("a.chd", "a"), ("b.chd", "b"));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "Final Fantasy VII (Disc 1).chd", "Final Fantasy VII (Disc 2).chd", "Final Fantasy VII.m3u" }));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Final Fantasy VII.m3u")), Is.EqualTo("Final Fantasy VII (Disc 1).chd\r\n  Final Fantasy VII (Disc 2).chd  \r\n"));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Final Fantasy VII (Disc 2).chd")), Is.EqualTo("b"));
        }

        [Test]
        public async Task Gdi_RenamedAsSet()
        {
            var (processor, folder) = await SetUpAsync("Shenmue", 67, Rename("dreamcast"));

            var result = await ImportFolderAsync(processor, "Shenmue (USA)",
                ("Shenmue (USA).gdi", "3\r\n1 0 4 2352 \"Shenmue (USA) (Track 1).bin\" 0\r\n2 756 0 2352 track02.raw 0\r\n3 45000 4 2352 track03.bin 0\r\n"),
                ("Shenmue (USA) (Track 1).bin", Big("t1")), ("track02.raw", Big("t2")), ("track03.bin", Big("t3")));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "Shenmue (Track 01).bin", "Shenmue (Track 02).raw", "Shenmue (Track 03).bin", "Shenmue.gdi" }));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Shenmue.gdi")),
                Is.EqualTo("3\r\n1 0 4 2352 \"Shenmue (Track 01).bin\" 0\r\n2 756 0 2352 \"Shenmue (Track 02).raw\" 0\r\n3 45000 4 2352 \"Shenmue (Track 03).bin\" 0\r\n"));
            Assert.That(GameRow().ExecutablePath, Is.EqualTo(Path.Combine(folder, "Shenmue.gdi")));
        }

        [TestCase("x.cue", "FILE \"missing.bin\" BINARY\n", "x.bin")]
        [TestCase("x.cue", "FILE \"x.bin\"\n", "x.bin")]
        [TestCase("x.cue", "FILE x y.bin BINARY\n", "x y.bin")]
        [TestCase("x.gdi", "2\n1 0 4 2352 x.bin 0\nnot a track\n", "x.bin")]
        public async Task UnparsableSet_KeepsNames(string descriptor, string text, string data)
        {
            var (processor, folder) = await SetUpAsync("Wipeout", 20, Rename("ps1"));

            var result = await ImportFolderAsync(processor, "Wipeout (Europe)", (descriptor, text), (data, "data"));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EquivalentTo(new[] { descriptor, data }));
            Assert.That(File.ReadAllText(Path.Combine(folder, descriptor)), Is.EqualTo(text));
        }

        [Test]
        public async Task TwoCuesNamingOneBin_KeepNames()
        {
            var (processor, folder) = await SetUpAsync("Wipeout", 20, Rename("ps1"));

            var result = await ImportFolderAsync(processor, "Wipeout", ("a (Disc 1).cue", Cue("x.bin")), ("b (Disc 2).cue", Cue("x.bin")), ("x.bin", "x"));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "a (Disc 1).cue", "b (Disc 2).cue", "x.bin" }));
        }

        [TestCase(20, "Game (Disc 1).chd", "Extra/Game (Disc 2).chd")]
        [TestCase(52, "Sub/AW (USA).gba", "readme.txt")]
        [TestCase(20, "game.7z.001", "game.7z.002")]
        [TestCase(52, "AW (USA).gba", "AW (Europe).gba")]
        [TestCase(20, "x.cue", "x.bin", "x.rar", "x.r00")]
        public async Task SubfolderVolumeOrFlatRomRelease_KeepsNames(int platformId, params string[] files)
        {
            var (processor, folder) = await SetUpAsync("Some Game", platformId, Rename("ps1,gba"));

            var result = await ImportFolderAsync(processor, "Some.Game-GRP", files.Select(f => (f, f.EndsWith(".cue") ? Cue("x.bin") : f)).ToArray());

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EquivalentTo(files));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task SingleMainFilePlusExtras_IsRenamed(bool rename)
        {
            var (processor, folder) = await SetUpAsync("Advance Wars", 52, rename ? Rename("gba") : null);

            var result = await ImportFolderAsync(processor, "AW (USA)", ("AW (USA).gba", "rom"), ("readme.txt", "r"), ("AW (USA).nfo", "nfo"), ("README", "r2"));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EquivalentTo(rename
                ? new[] { "Advance Wars.gba", "readme.txt", "Advance Wars.nfo", "README" }
                : new[] { "AW (USA).gba", "readme.txt", "AW (USA).nfo", "README" }));
        }

        [Test]
        public async Task DownloadPathWithTrailingSeparator_IsRenamed()
        {
            var (processor, folder) = await SetUpAsync("Advance Wars", 52, Rename("gba"));
            var release = MakeRelease("AW (USA)", ("AW (USA).gba", Encoding.ASCII.GetBytes("rom")), ("readme.txt", Encoding.ASCII.GetBytes("r")));

            var result = await processor.ProcessCompletedDownloadAsync(new DownloadStatus
            {
                Id = "x", Name = "AW (USA)", DownloadPath = release + Path.DirectorySeparatorChar, GameId = 1, State = DownloadState.Completed
            });

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "Advance Wars.gba", "readme.txt" }));
        }

        [Test]
        public async Task TwoRegionDiscImagesInOneRelease_GetTheirTags()
        {
            var (processor, folder) = await SetUpAsync("Final Fantasy VII", 20, Rename("ps1"));

            var result = await ImportFolderAsync(processor, "FF7", ("FF7 (USA).chd", "usa"), ("FF7 (Europe).chd", "eur"));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EquivalentTo(new[] { "Final Fantasy VII (USA).chd", "Final Fantasy VII (Europe).chd" }));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Final Fantasy VII (Europe).chd")), Is.EqualTo("eur"));
        }

        [Test]
        public async Task TwoDiscImages_PrimaryIsDiscOne()
        {
            var (processor, folder) = await SetUpAsync("Final Fantasy VII", 20, Rename("ps1"));

            var result = await ImportFolderAsync(processor, "FF7", ("FF7 (Disc 1).chd", "d1"), ("FF7 (Disc 2).chd", "disc two is bigger"), ("README", "r"));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "Final Fantasy VII (Disc 1).chd", "Final Fantasy VII (Disc 2).chd", "README" }));
            Assert.That(GameRow().ExecutablePath, Is.EqualTo(Path.Combine(folder, "Final Fantasy VII (Disc 1).chd")));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task IdenticalDiscSetReimport_IsAlreadyThere(bool binDeleted)
        {
            var (processor, folder) = await SetUpAsync("Wipeout", 20, Rename("ps1"));
            (string, string)[] Set() => new[] { ("Wipeout (Europe).cue", Cue("Wipeout (Europe).bin")), ("Wipeout (Europe).bin", "eur") };
            await ImportFolderAsync(processor, "Wipeout (Europe)", Set());
            if (binDeleted) File.Delete(Path.Combine(folder, "Wipeout.bin"));

            var again = await ImportFolderAsync(processor, "Wipeout (Europe)", Set());

            Assert.That(again.Success, Is.True, again.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "Wipeout.bin", "Wipeout.cue" }));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Wipeout.bin")), Is.EqualTo("eur"));
        }

        [Test]
        public async Task SetCollidesWithLibrary()
        {
            var (processor, folder) = await SetUpAsync("Wipeout", 20, Rename("ps1"));

            var usa = await ImportFolderAsync(processor, "Wipeout (USA)", ("Wipeout (USA).cue", Cue("Wipeout (USA).bin")), ("Wipeout (USA).bin", "usa"));
            var eur = await ImportFolderAsync(processor, "WO (Europe)", ("WO (Europe).cue", Cue("WO (Europe).bin")), ("WO (Europe).bin", "eur"));
            var third = await ImportFolderAsync(processor, "Wipeout (Europe) v2", ("Wipeout (Europe).cue", Cue("Wipeout (Europe).bin")), ("Wipeout (Europe).bin", "eur2"));

            Assert.That(usa.Success && eur.Success && third.Success, Is.True, usa.Reason + eur.Reason + third.Reason);
            Assert.That(Names(folder), Is.EquivalentTo(new[]
            {
                "Wipeout.cue", "Wipeout.bin", "Wipeout (Europe).cue", "Wipeout (Europe).bin",
                "Wipeout (Europe) v2/Wipeout (Europe).cue", "Wipeout (Europe) v2/Wipeout (Europe).bin"
            }));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Wipeout.bin")), Is.EqualTo("usa"));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Wipeout.cue")), Is.EqualTo(Cue("Wipeout.bin")));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Wipeout (Europe).bin")), Is.EqualTo("eur"));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Wipeout (Europe).cue")), Is.EqualTo(Cue("Wipeout (Europe).bin")));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Wipeout (Europe) v2", "Wipeout (Europe).bin")), Is.EqualTo("eur2"));
        }

        // Fails the given call to ImportFile
        private sealed class FailingMover : IFileMoverService
        {
            private readonly FileMoverService _inner = new();
            private readonly int _failOn;
            private int _calls;
            public FailingMover(int failOn) => _failOn = failOn;
            public bool ImportFile(string sourceFile, string destinationFile) => ImportFile(sourceFile, destinationFile, out _);
            public bool ImportFile(string sourceFile, string destinationFile, out string? failureReason)
            {
                if (++_calls == _failOn)
                {
                    failureReason = "disk full";
                    return false;
                }
                return _inner.ImportFile(sourceFile, destinationFile, out failureReason);
            }
        }

        // Track 1 lands first. When it is in the library already, the mover fails on its first call, track 2.
        [TestCase(false)]
        [TestCase(true)]
        public async Task SetLandingFailure_RollsBack(bool trackOneThere)
        {
            var (processor, folder) = await SetUpAsync("Wipeout", 20, Rename("ps1"), new FailingMover(trackOneThere ? 1 : 2));
            File.WriteAllText(Path.Combine(folder, "notes.txt"), "mine");
            if (trackOneThere) File.WriteAllText(Path.Combine(folder, "Wipeout (Track 01).bin"), "t1");
            var before = Names(folder);

            var result = await ImportFolderAsync(processor, "Wipeout (Europe)",
                ("Wipeout (Europe).cue", Cue("Wipeout (Europe) (Track 1).bin", "Wipeout (Europe) (Track 2).bin")),
                ("Wipeout (Europe) (Track 1).bin", "t1"), ("Wipeout (Europe) (Track 2).bin", "t2"));

            Assert.That(result.Success, Is.False);
            Assert.That(result.Reason, Does.Contain("disk full"));
            Assert.That(Names(folder), Is.EqualTo(before));
            Assert.That(Names(Path.Combine(Downloads, "Wipeout (Europe)")), Has.Length.EqualTo(3), "source was touched");
        }

        // Kept names land one by one. When a disc fails, the ones that landed go again: the game stays wanted,
        // the source stays in place and the retry lands them all.
        [Test]
        public async Task PartialImport_Fails_AndTheRetryCompletesIt()
        {
            var since = DateTime.UtcNow.AddDays(-3);
            var (processor, folder) = await SetUpAsync("Final Fantasy VII", 20, mover: new FailingMover(2), seed: g =>
            {
                g.Status = GameStatus.Missing;
                g.MissingSince = since;
            });
            var release = MakeRelease("FF7 (USA)", ("FF7 (Disc 1).chd", Encoding.ASCII.GetBytes("d1")),
                ("FF7 (Disc 2).chd", Encoding.ASCII.GetBytes("d2")), ("FF7 (Disc 3).chd", Encoding.ASCII.GetBytes("d3")));
            Task<PostDownloadResult> Import() => processor.ProcessCompletedDownloadAsync(new DownloadStatus
            {
                Id = "ff7", Name = "FF7 (USA)", DownloadPath = release, GameId = 1, State = DownloadState.Completed
            });

            var partial = await Import();

            Assert.That(partial.Success, Is.False);
            Assert.That(partial.Reason, Does.Contain("Partial import").And.Contain("disk full"));
            Assert.That(Names(folder), Is.Empty);
            Assert.That(Names(release), Has.Length.EqualTo(3), "source was touched");
            Assert.That(GameRow().Status, Is.EqualTo(GameStatus.Missing));
            Assert.That(GameRow().MissingSince, Is.EqualTo(since));
            Assert.That(GameRow().ExecutablePath, Is.Null);

            var retry = await Import();

            Assert.That(retry.Success, Is.True, retry.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "FF7 (Disc 1).chd", "FF7 (Disc 2).chd", "FF7 (Disc 3).chd" }));
            Assert.That(Directory.Exists(release), Is.False, "usenet source was kept");
            Assert.That(GameRow().Status, Is.EqualTo(GameStatus.Downloaded));
            Assert.That(GameRow().MissingSince, Is.Null);
        }

        // A wanted game's folder is there before its files. Half a release in it would pass for the game,
        // the monitor would stop searching and the missing disc never come.
        [Test]
        public async Task PartialImport_IntoTheWantedGamesFolder_LeavesItEmpty()
        {
            var (processor, folder) = await SetUpAsync("Final Fantasy VII", 20, mover: new FailingMover(2), seed: g =>
            {
                g.Status = GameStatus.Released;
                g.Monitored = true;
            });
            var release = MakeRelease("FF7 (USA)", ("Disc 1/FF7.chd", Encoding.ASCII.GetBytes("d1")), ("Disc 2/FF7.chd", Encoding.ASCII.GetBytes("d2")));
            Task<PostDownloadResult> Import() => processor.ProcessCompletedDownloadAsync(new DownloadStatus
            {
                Id = "ff7", Name = "FF7 (USA)", DownloadPath = release, GameId = 1, State = DownloadState.Completed
            });

            var partial = await Import();

            Assert.That(partial.Success, Is.False);
            Assert.That(partial.Reason, Does.Contain("disk full"));
            Assert.That(Directory.GetFileSystemEntries(folder), Is.Empty);
            Assert.That(Names(release), Is.EqualTo(new[] { "Disc 1/FF7.chd", "Disc 2/FF7.chd" }), "source was touched");
            Assert.That(GameRow().Status, Is.EqualTo(GameStatus.Released));
            Assert.That(GameRow().ExecutablePath, Is.Null);

            var retry = await Import();

            Assert.That(retry.Success, Is.True, retry.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "Disc 1/FF7.chd", "Disc 2/FF7.chd" }));
            Assert.That(GameRow().Status, Is.EqualTo(GameStatus.Downloaded));
        }

        // Undoing an import removes what it created. A link to the source that it replaced with the file was there before.
        [Test]
        [Platform(Exclude = "Win")]
        public async Task PartialImport_KeepsWhatWasThereBefore()
        {
            var (processor, folder) = await SetUpAsync("Final Fantasy VII", 20, mover: new FailingMover(2));
            var release = MakeRelease("FF7 (USA)", ("FF7 (Disc 1).chd", Encoding.ASCII.GetBytes("d1")), ("FF7 (Disc 2).chd", Encoding.ASCII.GetBytes("d2")));
            var link = Path.Combine(folder, "FF7 (Disc 1).chd");
            File.CreateSymbolicLink(link, Path.Combine(release, "FF7 (Disc 1).chd"));

            var partial = await processor.ProcessCompletedDownloadAsync(new DownloadStatus
            {
                Id = "ff7", Name = "FF7 (USA)", DownloadPath = release, GameId = 1, State = DownloadState.Completed
            });

            Assert.That(partial.Success, Is.False);
            Assert.That(Names(folder), Is.EqualTo(new[] { "FF7 (Disc 1).chd" }));
            Assert.That(File.ReadAllText(link), Is.EqualTo("d1"));
        }

        // An import that stops before a file lands leaves no folders behind. Here the disk refuses the game folder's name.
        [Test]
        public async Task ImportFolderThatCannotBeMade_LeavesNoFolders()
        {
            var (processor, folder) = await SetUpAsync("Advance Wars", 52, seed: g =>
            {
                g.Title = new string('x', 300);
                g.Path = null;
            });
            var platformFolder = Path.GetDirectoryName(folder)!;
            Directory.Delete(platformFolder, true);

            var result = await ImportFileAsync(processor, "Advance Wars (USA).gba", "rom");

            Assert.That(result.Success, Is.False);
            Assert.That(result.Reason, Does.Contain("Cannot create import folder"));
            Assert.That(Directory.Exists(platformFolder), Is.False);
            Assert.That(File.Exists(Path.Combine(Downloads, "Advance Wars (USA).gba")), Is.True, "source was removed");
        }

        // Root may write anywhere, so the folder is made unwritable by length: it fits into the 4095 characters
        // a Linux path may have, the write probe's file in it doesn't
        [Test]
        [Platform("Linux")]
        public async Task ImportFolderThatIsNotWritable_LeavesNoFolders()
        {
            var library = _root;
            while (library.Length < 3805) library = Path.Combine(library, new string('d', Math.Min(200, 3805 - library.Length)));
            Directory.CreateDirectory(library);
            var config = new ConfigurationService(_root);
            config.SaveMediaSettings(new MediaSettings { FolderPath = library, DestinationPath = library });
            config.SavePostDownloadSettings(new PostDownloadSettings { EnableAutoMove = true, EnableAutoExtract = false, EnableDeepClean = false });
            _db = new DbContextOptionsBuilder<RetroArrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
            using (var ctx = new RetroArrDbContext(_db))
            {
                ctx.Games.Add(new Game { Id = 1, Title = new string('x', 4060 - library.Length - "/gba/".Length), PlatformId = 52 });
                await ctx.SaveChangesAsync();
            }
            var processor = new PostDownloadProcessor(config, new FileMoverService(), new SqliteGameRepository(new DbFactory(_db)), null!, new ArchiveService(), new TitleCleanerService());

            var result = await ImportFileAsync(processor, "Advance Wars (USA).gba", "rom");

            Assert.That(result.Success, Is.False);
            Assert.That(result.Reason, Does.Contain("Cannot write to"));
            Assert.That(Directory.Exists(Path.Combine(library, "gba")), Is.False);
        }

        // A file where the import folder goes is not the import's to remove
        [Test]
        public async Task FileWhereTheImportFolderGoes_IsLeftAlone()
        {
            var (processor, folder) = await SetUpAsync("Hades", 1);
            var patches = Path.Combine(folder, "Patches");
            File.WriteAllText(patches, "mine");

            var result = await ImportFileAsync(processor, "Hades Update v1.2.zip", "patch");

            Assert.That(result.Success, Is.False);
            Assert.That(result.Reason, Does.Contain("Cannot create import folder"));
            Assert.That(File.ReadAllText(patches), Is.EqualTo("mine"));
        }

        [Test]
        public async Task EmptyDownload_LeavesNoFolders()
        {
            var (processor, folder) = await SetUpAsync("Hades", 1, seed: g => g.Path = null);
            Directory.Delete(folder);

            var result = await ImportFolderAsync(processor, "Hades-RUNE");

            Assert.That(result.Success, Is.False);
            Assert.That(Directory.Exists(folder), Is.False);
        }

        // With the release's own names a file's extension says nothing: an HTML or RPG Maker game runs on its png and
        // html files. One that fails undoes the release, and the source stays for the retry.
        [Test]
        public async Task KeptNames_FileThatFailsToLand_UndoesTheRelease()
        {
            var (processor, folder) = await SetUpAsync("RPG Game", 1, mover: new FailingMover(2));

            var result = await ImportFolderAsync(processor, "RPG.Game-GRP", ("Game.exe", "exe"), ("www/img/title.png", "png"), ("www/index.html", "html"));

            Assert.That(result.Success, Is.False);
            Assert.That(result.Reason, Does.Contain("disk full"));
            Assert.That(Names(folder), Is.Empty);
            Assert.That(Names(Path.Combine(Downloads, "RPG.Game-GRP")), Has.Length.EqualTo(3), "source was touched");
            Assert.That(GameRow().Status, Is.Not.EqualTo(GameStatus.Downloaded));
        }

        // A disc set lands whole, a readme in it included
        [Test]
        public async Task DiscSet_ExtraThatFailsToLand_UndoesTheSet()
        {
            var (processor, folder) = await SetUpAsync("Wipeout", 20, Rename("ps1"), new FailingMover(2));

            var result = await ImportFolderAsync(processor, "Wipeout (Europe)",
                ("Wipeout (Europe).cue", Cue("Wipeout (Europe).bin")), ("Wipeout (Europe).bin", "bin"), ("readme.txt", "readme"));

            Assert.That(result.Success, Is.False);
            Assert.That(Names(folder), Is.Empty);
            Assert.That(Names(Path.Combine(Downloads, "Wipeout (Europe)")), Has.Length.EqualTo(3), "source was touched");
        }

        // Beside a single renamed file an extra is optional: one that can't be copied (a name the share refuses) is
        // left out, and the source stays, it holds the only copy
        [Test]
        public async Task SingleRenamedFile_ExtraThatFailsToLand_IsLeftOut_AndTheSourceStays()
        {
            var (processor, folder) = await SetUpAsync("Advance Wars", 52, Rename("gba"), new FailingMover(2));

            var result = await ImportFolderAsync(processor, "Advance Wars (USA)", ("Advance Wars (USA).gba", "rom"), ("manual.pdf", "pdf"));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "Advance Wars.gba" }));
            Assert.That(GameRow().ExecutablePath, Is.EqualTo(Path.Combine(folder, "Advance Wars.gba")));
            Assert.That(File.ReadAllText(Path.Combine(Downloads, "Advance Wars (USA)", "manual.pdf")), Is.EqualTo("pdf"), "the only copy of the manual went with the source");
        }

        [TestCase(null)]
        [TestCase("Patches")]
        public async Task SecondMultiFileRelease_SameInnerNames_LandsInReleaseFolder(string? subfolder)
        {
            var (processor, folder) = await SetUpAsync("Hades", 1);
            var target = subfolder == null ? folder : Path.Combine(folder, subfolder);

            Task<PostDownloadResult> Import(string release, string exe, string bin) =>
                ImportFolderAsync(processor, release, false, subfolder, ("setup.exe", Encoding.ASCII.GetBytes(exe)), ("setup-1.bin", Encoding.ASCII.GetBytes(bin)));

            var a = await Import("Hades.v1.0-GRP", "a1", "a2");
            var b = await Import("Hades.v1.1-GRP", "b1", "b2");
            Assert.That(Directory.Exists(Path.Combine(Downloads, "Hades.v1.1-GRP")), Is.False, "usenet source was kept");
            // the same release again is already there, another one of that name gets a numbered folder
            var again = await Import("Hades.v1.1-GRP", "b1", "b2");
            var c = await Import("Hades.v1.1-GRP", "c1", "c2");

            Assert.That(a.Success && b.Success && again.Success && c.Success, Is.True, a.Reason + b.Reason + again.Reason + c.Reason);
            Assert.That(Names(target), Is.EqualTo(new[]
            {
                "Hades.v1.1-GRP (2)/setup-1.bin", "Hades.v1.1-GRP (2)/setup.exe", "Hades.v1.1-GRP/setup-1.bin", "Hades.v1.1-GRP/setup.exe",
                "setup-1.bin", "setup.exe"
            }));
            Assert.That(File.ReadAllText(Path.Combine(target, "setup.exe")), Is.EqualTo("a1"));
            Assert.That(File.ReadAllText(Path.Combine(target, "setup-1.bin")), Is.EqualTo("a2"));
            Assert.That(File.ReadAllText(Path.Combine(target, "Hades.v1.1-GRP", "setup.exe")), Is.EqualTo("b1"));
            Assert.That(File.ReadAllText(Path.Combine(target, "Hades.v1.1-GRP", "setup-1.bin")), Is.EqualTo("b2"));
            Assert.That(File.ReadAllText(Path.Combine(target, "Hades.v1.1-GRP (2)", "setup.exe")), Is.EqualTo("c1"));
        }

        // An extra whose name another file has comes in under the release's tags, else numbered: its content is kept.
        // The same content under that name is already there.
        [TestCase("FF7 (Europe)", "other", "readme (Europe).txt")]
        [TestCase("FF7-GRP", "other", "readme (1).txt")]
        [TestCase("FF7 (Europe)", "same", null)]
        public async Task ExtraWhoseNameIsTaken_KeepsItsContent(string release, string content, string? expected)
        {
            var (processor, folder) = await SetUpAsync("Final Fantasy VII", 20);
            File.WriteAllText(Path.Combine(folder, "readme.txt"), "same");

            var result = await ImportFolderAsync(processor, release, ("FF7.chd", "disc"), ("readme.txt", content));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(File.ReadAllText(Path.Combine(folder, "readme.txt")), Is.EqualTo("same"));
            Assert.That(Names(folder), Is.EquivalentTo(expected == null ? new[] { "FF7.chd", "readme.txt" } : new[] { "FF7.chd", "readme.txt", expected }));
            if (expected != null) Assert.That(File.ReadAllText(Path.Combine(folder, expected)), Is.EqualTo("other"));
            Assert.That(Directory.Exists(Path.Combine(Downloads, release)), Is.False, "usenet source was kept");
        }

        // No name left for it: the source stays, it holds the only copy
        [Test]
        public async Task ExtraWithNoNameLeft_KeepsTheSource()
        {
            var (processor, folder) = await SetUpAsync("Final Fantasy VII", 20);
            File.WriteAllText(Path.Combine(folder, "readme.txt"), "mine");
            for (var i = 1; i <= 99; i++) File.WriteAllText(Path.Combine(folder, $"readme ({i}).txt"), "mine");

            var result = await ImportFolderAsync(processor, "FF7-GRP", ("FF7.chd", "disc"), ("readme.txt", "theirs"));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(File.ReadAllText(Path.Combine(folder, "FF7.chd")), Is.EqualTo("disc"));
            Assert.That(File.ReadAllText(Path.Combine(Downloads, "FF7-GRP", "readme.txt")), Is.EqualTo("theirs"), "the readme exists nowhere any more");
        }

        // Two extras of one release on one name, as "Manual.pdf" and "MANUAL.pdf" are on a disk that ignores case:
        // the second finds the name taken when it lands and comes in under another
        [Test]
        public async Task ExtrasOfOneReleaseOnOneName_BothLand()
        {
            var (processor, folder) = await SetUpAsync("Advance Wars", 52, Rename("gba"));

            var result = await ImportFolderAsync(processor, "Advance Wars (USA)",
                ("Advance Wars (USA).gba", "rom"), ("Advance Wars (USA).txt", "notes of the dump"), ("Advance Wars.txt", "other notes"));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "Advance Wars (USA).txt", "Advance Wars.gba", "Advance Wars.txt" }));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Advance Wars.txt")), Is.EqualTo("notes of the dump"));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Advance Wars (USA).txt")), Is.EqualTo("other notes"));
            Assert.That(Directory.Exists(Path.Combine(Downloads, "Advance Wars (USA)")), Is.False, "usenet source was kept");
        }

        // A PC program reads its "extras" by name: one whose name is taken sends the release to a folder of its own,
        // as a taken program file does
        [Test]
        public async Task Software_TakenExtra_SendsTheReleaseToItsOwnFolder()
        {
            var (processor, folder) = await SetUpAsync("RPG Game", 1);
            Directory.CreateDirectory(Path.Combine(folder, "www", "img"));
            File.WriteAllText(Path.Combine(folder, "www", "img", "title.png"), "old title");

            var result = await ImportFolderAsync(processor, "RPG.Game-GRP", ("Game.exe", "exe"), ("www/img/title.png", "new title"), ("www/index.html", "html"));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "RPG.Game-GRP/Game.exe", "RPG.Game-GRP/www/img/title.png", "RPG.Game-GRP/www/index.html", "www/img/title.png" }));
            Assert.That(File.ReadAllText(Path.Combine(folder, "www", "img", "title.png")), Is.EqualTo("old title"));
            Assert.That(File.ReadAllText(Path.Combine(folder, "RPG.Game-GRP", "www", "img", "title.png")), Is.EqualTo("new title"));

            // The release folder holds another title.png by now, so the next one gets a numbered folder
            var again = await ImportFolderAsync(processor, "RPG.Game-GRP", ("Game.exe", "exe"), ("www/img/title.png", "newer title"), ("www/index.html", "html"));

            Assert.That(again.Success, Is.True, again.Reason);
            Assert.That(File.ReadAllText(Path.Combine(folder, "RPG.Game-GRP (2)", "www", "img", "title.png")), Is.EqualTo("newer title"));
            Assert.That(File.ReadAllText(Path.Combine(folder, "RPG.Game-GRP", "www", "img", "title.png")), Is.EqualTo("new title"));
        }

        // Two of the program's files that land on one name (a disk that ignores case, here a linked folder) undo the
        // release: a file the program reads by name is never renamed
        [Test]
        [Platform(Exclude = "Win")]
        public async Task Software_TwoFilesOnOneName_UndoTheRelease()
        {
            var (processor, folder) = await SetUpAsync("RPG Game", 1);
            var img = Directory.CreateDirectory(Path.Combine(folder, "www", "img")).FullName;
            Directory.CreateSymbolicLink(Path.Combine(folder, "www", "IMG"), img);

            var result = await ImportFolderAsync(processor, "RPG.Game-GRP", ("Game.exe", "exe"), ("www/IMG/title.png", "b"), ("www/img/title.png", "a"));

            Assert.That(result.Success, Is.False);
            Assert.That(File.Exists(Path.Combine(folder, "Game.exe")), Is.False);
            Assert.That(Directory.GetFiles(img), Is.Empty);
            Assert.That(Names(Path.Combine(Downloads, "RPG.Game-GRP")), Has.Length.EqualTo(3), "source was touched");
        }

        [TestCase("off")]
        [TestCase("set")]
        [TestCase("single")]
        public async Task SharedExtra_DoesNotBlock(string mode)
        {
            var platformId = mode == "single" ? 52 : 20;
            var (processor, folder) = await SetUpAsync("Final Fantasy VII", platformId, mode == "off" ? null : Rename("ps1,gba"));
            (string, string)[] Release(string region, string content) => mode switch
            {
                "set" => new[] { ($"FF7 ({region}).cue", Cue($"FF7 ({region}).bin")), ($"FF7 ({region}).bin", content), ("readme.txt", "readme " + region) },
                "single" => new[] { ($"FF7 ({region}).gba", content), ("readme.txt", "readme " + region) },
                _ => new[] { ($"FF7 ({region}).chd", content), ("readme.txt", "readme " + region) }
            };

            var first = await ImportFolderAsync(processor, "FF7 (USA)", Release("USA", "usa"));
            var second = await ImportFolderAsync(processor, "FF7 (Europe)", Release("Europe", "eur"));

            Assert.That(first.Success && second.Success, Is.True, first.Reason + second.Reason);
            Assert.That(File.ReadAllText(Path.Combine(folder, "readme.txt")), Is.EqualTo("readme USA"));
            // The second readme comes in under the release's tags: nothing is lost, and the usenet source goes
            Assert.That(File.ReadAllText(Path.Combine(folder, "readme (Europe).txt")), Is.EqualTo("readme Europe"));
            Assert.That(Directory.Exists(Path.Combine(Downloads, "FF7 (Europe)")), Is.False, "usenet source was kept");
            Assert.That(Names(folder), Is.EquivalentTo(mode switch
            {
                "set" => new[] { "Final Fantasy VII.cue", "Final Fantasy VII.bin", "Final Fantasy VII (Europe).cue", "Final Fantasy VII (Europe).bin", "readme.txt", "readme (Europe).txt" },
                "single" => new[] { "Final Fantasy VII.gba", "Final Fantasy VII (Europe).gba", "readme.txt", "readme (Europe).txt" },
                _ => new[] { "FF7 (USA).chd", "FF7 (Europe).chd", "readme.txt", "readme (Europe).txt" }
            }));
            Assert.That(Directory.GetFiles(folder).Select(File.ReadAllText), Does.Contain("eur"));
        }

        [TestCase("A")]
        [TestCase("B")]
        [TestCase("C")]
        [TestCase("D")]
        public async Task DownloadFolderOverlap(string scenario)
        {
            var (processor, folder) = await SetUpAsync("Advance Wars", 52, Rename("gba"));
            File.WriteAllText(Path.Combine(folder, "aw (USA).gba"), "rom");
            if (scenario == "B") File.WriteAllText(Path.Combine(folder, "aw (Europe).gba"), "eur");
            var before = Names(folder);

            var result = await processor.ProcessCompletedDownloadAsync(new DownloadStatus
            {
                Id = "x", Name = "Advance Wars", GameId = 1, State = DownloadState.Completed,
                DownloadPath = scenario == "C" ? Path.GetDirectoryName(folder) : folder,
                ImportSubfolder = scenario == "D" ? "Patches" : null
            });

            Assert.That(Directory.Exists(folder), Is.True);
            switch (scenario)
            {
                case "A":
                    Assert.That(result.Success, Is.True, result.Reason);
                    Assert.That(Names(folder), Is.EqualTo(new[] { "Advance Wars.gba" }));
                    Assert.That(File.ReadAllText(Path.Combine(folder, "Advance Wars.gba")), Is.EqualTo("rom"));
                    break;
                case "B":
                    Assert.That(result.Success, Is.True, result.Reason);
                    Assert.That(Names(folder), Is.EqualTo(before));
                    break;
                default:
                    Assert.That(result.Success, Is.False);
                    Assert.That(result.Reason, Does.Contain("overlaps the library"));
                    Assert.That(Names(folder), Is.EqualTo(before));
                    break;
            }
        }

        // The client completed into the game folder, or into a folder inside it
        [TestCase(false)]
        [TestCase(true)]
        public async Task DownloadInTheGameFolder_LibraryDiscsKeepTheirNames(bool inside)
        {
            var (processor, folder) = await SetUpAsync("Final Fantasy VII", 20, Rename("ps1"));
            var download = inside ? Directory.CreateDirectory(Path.Combine(folder, "incoming")).FullName : folder;
            File.WriteAllText(Path.Combine(download, "FF7 CD1 (my dump).chd"), "d1");
            File.WriteAllText(Path.Combine(download, "ff7 (Disc 2).chd"), "d2");

            var result = await processor.ProcessCompletedDownloadAsync(new DownloadStatus
            {
                Id = "x", Name = "ff7 (Disc 2)", DownloadPath = download, GameId = 1, State = DownloadState.Completed
            });

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(inside
                ? new[] { "FF7 CD1 (my dump).chd", "ff7 (Disc 2).chd", "incoming/FF7 CD1 (my dump).chd", "incoming/ff7 (Disc 2).chd" }
                : new[] { "FF7 CD1 (my dump).chd", "ff7 (Disc 2).chd" }));
        }

        [TestCase(1, true, true)]
        [TestCase(1, true, false)]
        [TestCase(1, false, true)]
        [TestCase(1, false, false)]
        [TestCase(126, true, true)]
        [TestCase(126, true, false)]
        [TestCase(126, false, true)]
        [TestCase(126, false, false)]
        public async Task GogInstallerParts_KeepNames(int platformId, bool rename, bool exeFirst)
        {
            var (processor, _) = await SetUpAsync("Hades", platformId, rename ? Rename("gog,pc") : null);
            var exe = "setup_hades_1.38_(64bit)_(48493).exe";
            var parts = new[] { exe, "setup_hades_1.38_(64bit)_(48493)-1.bin", "setup_hades_1.38_(64bit)_(48493)-2.bin" };
            foreach (var part in exeFirst ? parts : Enumerable.Reverse(parts))
            {
                var result = await ImportFileAsync(processor, part, part, platformFolder: "gog");
                Assert.That(result.Success, Is.True, result.Reason);
            }

            using var ctx = new RetroArrDbContext(_db);
            var gog = ctx.Games.Single(g => g.PlatformId == 126);
            Assert.That(Names(gog.Path!), Is.EquivalentTo(parts));
            Assert.That(gog.ExecutablePath, Is.EqualTo(Path.Combine(gog.Path!, exe)));
            // Its name alone doesn't tell the game page it is an installer, so no Play button launches it
            Assert.That(gog.Status, Is.EqualTo(GameStatus.InstallerDetected));
        }

        [TestCase(121, "GAME.EXE", "GAME.DAT")]
        [TestCase(120, "SKY.DSK", "SKY.DNR")]
        [TestCase(121, "GAME.EXE", "GAME.CUE", "GAME.BIN")]
        public async Task SoftwareMultiFile_KeepsNames(int platformId, params string[] files)
        {
            var (processor, folder) = await SetUpAsync("Beneath a Steel Sky", platformId, Rename("dosbox,scummvm"));

            var result = await ImportFolderAsync(processor, "Beneath.a.Steel.Sky-GRP",
                files.Select(f => (f, f.EndsWith(".CUE") ? "FILE \"GAME.BIN\" BINARY\n" : f)).ToArray());

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EquivalentTo(files));
        }

        // A DOS game runs its GAME.COM or GAME.BAT: SETUP.EXE beside it is the sound setup, however big, and no installer
        [TestCase(3, "GAME.COM")]
        [TestCase(3, "GAME.BAT")]
        [TestCase(121, "GAME.COM")]
        public async Task DosGame_RunsItsProgram_NotTheSoundSetup(int platformId, string program)
        {
            var (processor, folder) = await SetUpAsync("Commander Keen", platformId);

            var result = await ImportFolderAsync(processor, "Commander.Keen-GRP",
                ("SETUP.EXE", "the sound setup, bigger than the game"), (program, "keen"), ("GAME.DAT", "data"));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(GameRow().ExecutablePath, Is.EqualTo(Path.Combine(folder, program)));
            Assert.That(GameRow().Status, Is.EqualTo(GameStatus.Downloaded));
        }

        [Test]
        public async Task PortableRelease_ExecutablePathSkipsJunk()
        {
            var (processor, folder) = await SetUpAsync("Hades", 1, Rename("pc"));

            var result = await ImportFolderAsync(processor, "Hades-Portable",
                ("Game.exe", "x"), ("UnityCrashHandler64.exe", "a much larger file"), ("Game_Data/x.assets", "the largest file of the release"),
                ("Game/Binaries/Win64/Game-Win64-Shipping.exe", "a larger exe further down"));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(GameRow().ExecutablePath, Is.EqualTo(Path.Combine(folder, "Game.exe")));
        }

        // A file without an extension beside an .msi is a README, or the larger program of a Linux release
        [TestCase("Hades.msi", "README", true)]
        [TestCase("oalinst.msi", "a larger Linux program", false)]
        public async Task Msi_BesideAFileWithoutExtension(string msi, string content, bool installer)
        {
            var (processor, folder) = await SetUpAsync("Hades", 1);

            var result = await ImportFolderAsync(processor, "Hades", (msi, "the installer"), ("hades", content));

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(GameRow().ExecutablePath, Is.EqualTo(Path.Combine(folder, installer ? msi : "hades")));
            Assert.That(GameRow().Status, Is.EqualTo(installer ? GameStatus.InstallerDetected : GameStatus.Downloaded));
        }

        // A setup.exe is the installer to run only with its parts beside it. Without them it is the program's settings
        // dialog, however big: the game would show as an installer and never get a Play button.
        [TestCase(false)]
        [TestCase(true)]
        public async Task SetupExe_IsTheExecutableOnlyWithItsParts(bool parts)
        {
            var (processor, folder) = await SetUpAsync("Hades", 1);
            var files = new List<(string, string)> { ("Game.exe", "x"), ("Setup.exe", "a much larger settings dialog"), ("Game_Data/level-1.bin", "data") };
            if (parts) files.Add(("setup-1.bin", "installer data"));

            var result = await ImportFolderAsync(processor, "Hades", files.ToArray());

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(GameRow().ExecutablePath, Is.EqualTo(Path.Combine(folder, parts ? "Setup.exe" : "Game.exe")));
            Assert.That(GameRow().Status, Is.EqualTo(parts ? GameStatus.InstallerDetected : GameStatus.Downloaded));
        }

        [Test]
        [Platform(Exclude = "Win")]
        public async Task LinkToAnIdenticalFile_IsAlreadyThere()
        {
            var (processor, folder) = await SetUpAsync("Advance Wars", 52);
            var elsewhere = Path.Combine(_root, "elsewhere.gba");
            File.WriteAllText(elsewhere, "rom");
            var link = Path.Combine(folder, "Advance Wars.gba");
            File.CreateSymbolicLink(link, elsewhere);

            var result = await ImportFileAsync(processor, "Advance Wars (USA).gba", "rom");

            Assert.That(result.Success, Is.True, result.Reason);
            Assert.That(Names(folder), Is.EqualTo(new[] { "Advance Wars.gba" }));
            Assert.That(new FileInfo(link).LinkTarget, Is.EqualTo(elsewhere));
        }

        // Holds the first ImportFile call until released, so a second import of the same game could run meanwhile
        private sealed class GatedMover : IFileMoverService
        {
            private readonly FileMoverService _inner = new();
            private int _calls;
            public readonly System.Threading.SemaphoreSlim Entered = new(0);
            public readonly System.Threading.SemaphoreSlim Release = new(0);
            public bool ImportFile(string sourceFile, string destinationFile) => ImportFile(sourceFile, destinationFile, out _);
            public bool ImportFile(string sourceFile, string destinationFile, out string? failureReason)
            {
                var n = System.Threading.Interlocked.Increment(ref _calls);
                Entered.Release();
                if (n == 1) Release.Wait(TimeSpan.FromSeconds(10));
                return _inner.ImportFile(sourceFile, destinationFile, out failureReason);
            }
        }

        [Test]
        public async Task ImportsOfOneGame_AreSerialized()
        {
            var mover = new GatedMover();
            var (processor, folder) = await SetUpAsync("Advance Wars", 52, null, mover);
            var usa = Path.Combine(Downloads, "Advance Wars (USA).gba");
            var eur = Path.Combine(Downloads, "Advance Wars (Europe).gba");
            File.WriteAllText(usa, "usa");
            File.WriteAllText(eur, "eur");
            Task<PostDownloadResult> Import(string file) => Task.Run(() => processor.ProcessCompletedDownloadAsync(new DownloadStatus
            {
                Id = file, Name = Path.GetFileNameWithoutExtension(file), DownloadPath = file, GameId = 1, State = DownloadState.Completed
            }));

            var first = Import(usa);
            Assert.That(await mover.Entered.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
            var second = Import(eur);
            var overlapped = await mover.Entered.WaitAsync(TimeSpan.FromMilliseconds(500));
            mover.Release.Release();
            var results = await Task.WhenAll(first, second);

            Assert.That(overlapped, Is.False, "the second import ran while the first was landing");
            Assert.That(results.All(r => r.Success), Is.True, string.Join(" ", results.Select(r => r.Reason)));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Advance Wars.gba")), Is.EqualTo("usa"));
            Assert.That(File.ReadAllText(Path.Combine(folder, "Advance Wars (Europe).gba")), Is.EqualTo("eur"));
        }

        [Test]
        public async Task Import_KeepsWhatChangedWhileTheFilesLanded()
        {
            var mover = new GatedMover();
            var (processor, folder) = await SetUpAsync("Advance Wars", 52, null, mover, g =>
            {
                g.Path = null;
                g.Monitored = true;
            });
            var file = Path.Combine(Downloads, "Advance Wars (USA).gba");
            File.WriteAllText(file, "usa");
            var import = Task.Run(() => processor.ProcessCompletedDownloadAsync(new DownloadStatus
            {
                Id = "x", Name = "Advance Wars (USA)", DownloadPath = file, GameId = 1, State = DownloadState.Completed
            }));

            Assert.That(await mover.Entered.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
            using (var ctx = new RetroArrDbContext(_db))
            {
                ctx.Games.Single().Monitored = false;
                await ctx.SaveChangesAsync();
            }
            mover.Release.Release();
            var result = await import;

            Assert.That(result.Success, Is.True, result.Reason);
            var game = GameRow();
            Assert.That(game.Monitored, Is.False, "the import wrote back the game it read before the files landed");
            Assert.That(game.Path, Is.EqualTo(folder));
            Assert.That(game.ExecutablePath, Is.EqualTo(Path.Combine(folder, "Advance Wars.gba")));
            Assert.That(game.Status, Is.EqualTo(GameStatus.Downloaded));
        }

        // ── Naming helpers ──────────────────────────────────────────────

        [TestCase("Rune Factory 4 Special (USA)", null)]
        [TestCase("Hades-RUNE", "RUNE")]
        [TestCase("Hades [FitGirl Repack]", "FitGirl")]
        [TestCase("Game [No-Intro].zip", "No-Intro")]
        [TestCase("The Matrix Reloaded (USA)", null)]
        [TestCase("The.Matrix.Reloaded-RELOADED", "RELOADED")]
        public void ExtractReleaseGroup_IsATokenMatch(string name, string? expected)
        {
            Assert.That(TitleCleanerService.ExtractReleaseGroup(name), Is.EqualTo(expected));
        }

        [Test]
        public void Scope_MatchesSlugOrFolder()
        {
            var ps1 = PlatformDefinitions.AllPlatforms.Single(p => p.Id == 20);
            var mac = PlatformDefinitions.AllPlatforms.Single(p => p.Id == 2);
            Assert.That(FileRenamer.Applies(ps1, Rename("psx")), Is.True);
            Assert.That(FileRenamer.Applies(ps1, Rename("ps1")), Is.True);
            Assert.That(FileRenamer.Applies(mac, Rename("windows,pc,linux,macintosh")), Is.True);
            Assert.That(FileRenamer.Applies(ps1, new MediaSettings { RenameOnImport = false, ApplyRenameToPlatforms = "ps1" }), Is.False);
            Assert.That(FileRenamer.Applies(ps1, Rename("")), Is.False);
        }

        // Both extensions of a tarball count everywhere a name is built: an extra named like it follows its rename, and one in a
        // disc set keeps them
        [Test]
        public void Tarball_KeepsBothExtensions_InEveryName()
        {
            Assert.That(FileRenamer.ExtraName(Path.Combine(Downloads, "hades-1.38.nfo"), new[] { (Path.Combine(Downloads, "hades-1.38.tar.gz"), "Hades") }),
                Is.EqualTo("Hades.nfo"));

            var set = MakeRelease("Wipeout", ("wipeout.cue", Encoding.ASCII.GetBytes(Cue("wipeout.bin"))), ("wipeout.bin", Encoding.ASCII.GetBytes("track")),
                ("bonus.tar.gz", Encoding.ASCII.GetBytes("tar")));
            var planned = FileRenamer.PlanDiscRelease(set, Directory.GetFiles(set), (name, disc) => "Wipeout");
            Assert.That(planned!.Select(p => p.Name), Is.EquivalentTo(new[] { "Wipeout.cue", "Wipeout.bin", "Wipeout.tar.gz" }));
        }

        [Test]
        public void TemplateRenderer_EmptyGroupsAndDisc()
        {
            var renderer = new TemplateRenderer();
            Assert.That(renderer.RenderStem("{Title} ({Region}, {Languages})", new Dictionary<string, string?> { ["Title"] = "X", ["Region"] = "", ["Languages"] = null }), Is.EqualTo("X"));
            Assert.That(renderer.RenderStem("{Title} - DLC - {ContentName}", new Dictionary<string, string?> { ["Title"] = "X", ["ContentName"] = "" }), Is.EqualTo("X - DLC"));
            Assert.That(TemplateRenderer.KnownTokens, Does.Contain("Disc"));
        }

        private sealed class DbFactory : IDbContextFactory<RetroArrDbContext>
        {
            private readonly DbContextOptions<RetroArrDbContext> _options;
            public DbFactory(DbContextOptions<RetroArrDbContext> options) => _options = options;
            public RetroArrDbContext CreateDbContext() => new RetroArrDbContext(_options);
        }
    }
}
