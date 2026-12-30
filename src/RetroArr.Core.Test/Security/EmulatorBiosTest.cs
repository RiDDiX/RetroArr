using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using RetroArr.Api.V3.Auth;
using RetroArr.Api.V3.Emulator;
using RetroArr.Core.Configuration;
using RetroArr.Core.Data;
using RetroArr.Core.Games;

namespace RetroArr.Core.Test.Security
{
    [TestFixture]
    public class EmulatorBiosTest
    {
        private string _root = null!;
        private string _bios = null!;
        private string _oldBios = null!;
        private SqliteConnection _connection = null!;
        private RetroArrDbContext _db = null!;
        private ConfigurationService _config = null!;
        private ApiKeyService _keys = null!;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "retroarr_bios_" + Path.GetRandomFileName());
            _bios = Path.Combine(_root, "my bios");
            _oldBios = Path.Combine(_root, "config", "emulatorjs", "bios");
            Directory.CreateDirectory(_bios);
            Directory.CreateDirectory(_oldBios);
            _config = new ConfigurationService(_root);
            _config.SaveMediaSettings(new MediaSettings { FolderPath = _root, DownloadPath = _root, DestinationPath = _root, BiosPath = _bios });
            _keys = new ApiKeyService(_config);
            _connection = new SqliteConnection("DataSource=:memory:");
            _connection.Open();
            _db = new RetroArrDbContext(new DbContextOptionsBuilder<RetroArrDbContext>().UseSqlite(_connection).Options);
            _db.Database.EnsureCreated();
        }

        [TearDown]
        public void TearDown()
        {
            _db.Dispose();
            _connection.Dispose();
            Directory.Delete(_root, recursive: true);
        }

        private EmulatorController Controller() =>
            new(_db, _config, _keys) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

        private void AddGame(int platformId, string name = "game.zip")
        {
            var rom = Path.Combine(_root, name);
            File.WriteAllText(rom, "rom");
            _db.Platforms.Add(new Platform { Id = platformId, Name = "P", Slug = "p" });
            _db.Games.Add(new Game { Id = 1, Title = "Game", PlatformId = platformId, Path = rom });
            _db.SaveChanges();
        }

        private async Task<JObject> Playable() => JObject.FromObject(((ObjectResult)await Controller().IsPlayable(1)).Value!);

        private async Task<string?> BiosUrl() => (string?)(await Playable())["biosUrl"];

        private async Task<(ActionResult Result, byte[] Body)> GameBios()
        {
            var controller = Controller();
            var body = new MemoryStream();
            controller.Response.Body = body;
            var result = await controller.GetGameBios(1);
            await controller.Response.CompleteAsync();
            return (result, body.ToArray());
        }

        [TestCase(20, "scph5500.bin,scph5501.bin,scph5502.bin,scph7001.bin,scph1001.bin,scph101.bin,psxonpsp660.bin,ps1_rom.bin")]
        [TestCase(48, "disksys.rom")]
        [TestCase(50, "gb_bios.bin")]
        [TestCase(51, "gbc_bios.bin")]
        [TestCase(52, "gba_bios.bin")]
        [TestCase(53, "bios7.bin,bios9.bin,firmware.bin")]
        [TestCase(63, "bios_CD_U.bin,bios_CD_E.bin,bios_CD_J.bin")]
        [TestCase(66, "saturn_bios.bin,sega_101.bin,mpr-17933.bin")]
        [TestCase(81, "5200.rom")]
        [TestCase(82, "7800 BIOS (U).rom,7800 BIOS (E).rom")]
        [TestCase(85, "lynxboot.img")]
        [TestCase(90, "syscard3.pce")]
        public async Task Platform_GetsItsBiosFiles_InOneZip(int platformId, string names)
        {
            AddGame(platformId);
            File.WriteAllText(Path.Combine(_bios, "neogeo.zip"), "another platform");
            Assert.That(await BiosUrl(), Is.Null);
            Assert.That((await GameBios()).Result, Is.InstanceOf<NotFoundObjectResult>());

            foreach (var name in names.Split(',')) File.WriteAllText(Path.Combine(_bios, name), "bios " + name);

            Assert.That(await BiosUrl(), Does.StartWith("/api/v3/emulator/1/bios?"));
            using var zip = new ZipArchive(new MemoryStream((await GameBios()).Body));
            Assert.That(zip.Entries.Select(e => e.FullName), Is.EqualTo(names.Split(',')));
            foreach (var entry in zip.Entries)
            {
                using var reader = new StreamReader(entry.Open());
                Assert.That(reader.ReadToEnd(), Is.EqualTo("bios " + entry.FullName));
                // The settings page lists it and serves it by name too
                Assert.That(Listed(entry.FullName), Is.True);
            }
        }

        [Test]
        public async Task Snes_NeedsNoBios()
        {
            AddGame(41);
            File.WriteAllText(Path.Combine(_bios, "scph5501.bin"), "bios");
            Assert.That(await BiosUrl(), Is.Null);
        }

        [Test]
        public async Task Arcade_GetsNeoGeoZip_AsItIs()
        {
            AddGame(100);
            File.WriteAllText(Path.Combine(_bios, "NEOGEO.zip"), "packed");

            var file = (FileStreamResult)(await GameBios()).Result;

            using var reader = new StreamReader(file.FileStream);
            Assert.That(file.FileDownloadName, Is.EqualTo("neogeo.zip"));
            Assert.That(reader.ReadToEnd(), Is.EqualTo("packed"));
        }

        [Test]
        public async Task BiosUrl_IsSigned_AndChangesWithTheFiles()
        {
            AddGame(63);
            var file = Path.Combine(_bios, "bios_CD_U.bin");
            File.WriteAllText(file, "us");
            var url = (await BiosUrl())!;

            Assert.That(await Status(url), Is.EqualTo(200));
            Assert.That(await Status(url.Split('?')[0]), Is.EqualTo(401));
            Assert.That(await Status(url.Replace("/1/", "/2/")), Is.EqualTo(401));

            Assert.That(await BiosUrl(), Is.EqualTo(url));
            File.SetLastWriteTimeUtc(file, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            var replaced = await BiosUrl();
            Assert.That(replaced, Is.Not.EqualTo(url));
            File.WriteAllText(Path.Combine(_bios, "bios_CD_J.bin"), "jp");
            Assert.That(await BiosUrl(), Is.Not.EqualTo(replaced));
        }

        private async Task<int> Status(string url)
        {
            var context = new DefaultHttpContext();
            context.Request.Method = "GET";
            context.Request.Path = url.Split('?')[0];
            context.Request.QueryString = new QueryString(url.Contains('?') ? url[url.IndexOf('?')..] : "");
            await new ApiKeyAuthMiddleware(_ => Task.CompletedTask, _keys).Invoke(context);
            return context.Response.StatusCode;
        }

        private bool Listed(string name)
        {
            var list = JObject.FromObject(((ObjectResult)Controller().ListBios()).Value!);
            Assert.That((string)list["biosDirectory"]!, Is.EqualTo(_bios));
            return (bool)list["files"]!.Single(f => (string)f["filename"]! == name)["present"]!;
        }

        private bool Healthy(string name)
        {
            var health = JObject.FromObject(((ObjectResult)Controller().GetEmulatorHealth()).Value!);
            Assert.That((string)health["biosDirectory"]!, Is.EqualTo(_bios));
            return (bool)health["bios"]!.Single(f => (string)f["file"]! == name)["found"]!;
        }

        private string? Served(string name)
        {
            if (Controller().GetBios(name) is not FileStreamResult file) return null;
            using var reader = new StreamReader(file.FileStream);
            return reader.ReadToEnd();
        }

        [Test]
        public async Task FolderBelowEmulatorJs_StillCounts_AfterTheConfiguredOne()
        {
            AddGame(66);
            Assert.That(Listed("saturn_bios.bin") || Healthy("saturn_bios.bin"), Is.False);

            File.WriteAllText(Path.Combine(_oldBios, "saturn_bios.bin"), "old");
            Assert.That(Listed("saturn_bios.bin") && Healthy("saturn_bios.bin"), Is.True);
            Assert.That(Served("saturn_bios.bin"), Is.EqualTo("old"));
            Assert.That(await BiosUrl(), Is.Not.Null);

            File.WriteAllText(Path.Combine(_bios, "saturn_bios.bin"), "new");
            File.Delete(Path.Combine(_oldBios, "saturn_bios.bin"));
            Assert.That(Listed("saturn_bios.bin") && Healthy("saturn_bios.bin"), Is.True);
            File.WriteAllText(Path.Combine(_oldBios, "saturn_bios.bin"), "old");
            Assert.That(Served("saturn_bios.bin"), Is.EqualTo("new"));
        }

        [Test]
        public async Task NameInAnotherCase_IsFound_AndSentUnderTheNameTheCoreAsksFor()
        {
            AddGame(66);
            File.WriteAllText(Path.Combine(_bios, "SATURN_BIOS.BIN"), "capitals");
            File.WriteAllText(Path.Combine(_oldBios, "saturn_bios.bin"), "old");

            Assert.That(Listed("saturn_bios.bin") && Healthy("saturn_bios.bin"), Is.True);
            Assert.That(Served("saturn_bios.bin"), Is.EqualTo("capitals"));
            Assert.That(await BiosUrl(), Is.Not.Null);
            using var zip = new ZipArchive(new MemoryStream((await GameBios()).Body));
            Assert.That(zip.Entries.Select(e => e.FullName), Is.EqualTo(new[] { "saturn_bios.bin" }));
        }

        [Test]
        [Platform(Include = "Linux", Reason = "Needs names that differ only in case")]
        public void ExactName_WinsOverAnotherCase_InOneFolder()
        {
            foreach (var name in new[] { "BIOS_CD_U.BIN", "bios_CD_U.bin", "bios_cd_u.bin" }) File.WriteAllText(Path.Combine(_bios, name), name);
            Assert.That(Served("bios_CD_U.bin"), Is.EqualTo("bios_CD_U.bin"));
        }

        [Test]
        public async Task MissingFolder_CountsAsNoBios()
        {
            AddGame(66);
            Directory.Delete(_bios);
            Directory.Delete(_oldBios);
            Assert.That(await BiosUrl(), Is.Null);
        }

        [TestCase(63, "Game.cue", "bios_CD_U.bin,bios_CD_E.bin,bios_CD_J.bin")]
        [TestCase(63, "Game.zip", "bios_CD_U.bin,bios_CD_E.bin,bios_CD_J.bin")]
        [TestCase(48, "Game.fds", "disksys.rom")]
        [TestCase(90, "Game.cue", "syscard3.pce")]
        [TestCase(90, "Game.CHD", "syscard3.pce")]
        public async Task CoreThatNeedsABios_NamesTheMissingFiles(int platformId, string rom, string names)
        {
            AddGame(platformId, rom);
            var missing = (await Playable())["missingBios"]!;
            Assert.That(missing["files"]!.Values<string>(), Is.EqualTo(names.Split(',')));
            Assert.That((string?)missing["directory"], Is.EqualTo(_bios));

            File.WriteAllText(Path.Combine(_bios, names.Split(',')[^1]), "bios");
            Assert.That((await Playable())["missingBios"]!.Type, Is.EqualTo(JTokenType.Null));
        }

        [TestCase(20, "Game.cue")]
        [TestCase(50, "Game.gb")]
        [TestCase(51, "Game.gbc")]
        [TestCase(52, "Game.gba")]
        [TestCase(53, "Game.nds")]
        [TestCase(66, "Game.cue")]
        [TestCase(81, "Game.a52")]
        [TestCase(82, "Game.a78")]
        [TestCase(85, "Game.lnx")]
        [TestCase(90, "Game.pce")]
        [TestCase(100, "Game.zip")]
        [TestCase(63, "Game.txt")]
        public async Task GameThatStartsWithoutABios_ReportsNone(int platformId, string rom)
        {
            AddGame(platformId, rom);
            Assert.That((await Playable())["missingBios"]!.Type, Is.EqualTo(JTokenType.Null));
        }

        [Test]
        [Platform(Exclude = "Win", Reason = "Links need extra rights on Windows")]
        public async Task LinkedBios_WorksFromAnotherDisk_ButOnlyWithItsOwnType_AndNotFromTheConfigFolder()
        {
            AddGame(66);
            var link = Path.Combine(_bios, "saturn_bios.bin");
            foreach (var (target, works) in new[]
            {
                ("disk2/dump.BIN", true), ("config/emulatorjs/bios/dump.bin", true),
                ("disk2/passwd", false), ("disk2/dump.zip", false), ("config/dump.bin", false), ("config/emulatorjs/dump.bin", false),
            })
            {
                var file = Path.Combine(_root, target);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, target);
                File.CreateSymbolicLink(link, file);

                Assert.That(Served("saturn_bios.bin"), Is.EqualTo(works ? target : null), target);
                Assert.That((await GameBios()).Result, works ? Is.InstanceOf<EmptyResult>() : Is.InstanceOf<NotFoundObjectResult>(), target);
                Assert.That(await BiosUrl(), works ? Is.Not.Null : Is.Null, target);
                Assert.That(Listed("saturn_bios.bin") && Healthy("saturn_bios.bin"), Is.EqualTo(works), target);
                File.Delete(link);
            }
        }

        [TestCase("other.bin")]
        [TestCase("../config/apikey.json")]
        [TestCase("")]
        public void UnknownName_IsRefused(string name)
        {
            File.WriteAllText(Path.Combine(_bios, "other.bin"), "not a bios");
            _keys.GetApiKey();
            Assert.That(Controller().GetBios(name), Is.InstanceOf<NotFoundObjectResult>());
        }

        [TestCase("bios/scph5501.bin")]
        [TestCase("BIOS/scph5501.bin")]
        [TestCase("cores/../bios/scph5501.bin")]
        public async Task BiosBelowEmulatorJs_IsNoPublicAsset(string path)
        {
            File.WriteAllText(Path.Combine(_oldBios, "scph5501.bin"), "bios");
            Assert.That(await Controller().GetEmulatorAsset(path), Is.InstanceOf<NotFoundObjectResult>());
        }

        private async Task<ActionResult> Page(string? bios) =>
            await Controller().GetEmulatorPlayer("/api/v3/emulator/1/rom", "segaCD", "Game", bios);

        [Test]
        public async Task Page_SetsTheBiosUrl_OnlyWhenThereIsOne()
        {
            static string Html(ActionResult page) => Regex.Replace(((ContentResult)page).Content!, "nonce=\"[^\"]+\"", "nonce");
            const string bios = "/api/v3/emulator/1/bios?v=Ab-_9&exp=1790000000&sig=Ab-_9z";

            var without = Html(await Page(null));
            var with = Html(await Page(bios));

            Assert.That(without, Does.Not.Contain("EJS_biosUrl"));
            var line = Regex.Match(with, @"\n +EJS_biosUrl = (.*);");
            Assert.That(System.Text.Json.JsonSerializer.Deserialize<string>(line.Groups[1].Value), Is.EqualTo(bios));
            Assert.That(with.Replace(line.Value, ""), Is.EqualTo(without));
        }

        [TestCase("https://evil.example/bios.zip")]
        [TestCase("/api/v3/emulator/1/bios</script>")]
        [TestCase("/api/v3/emulator/1/bios';alert(1)//")]
        [TestCase("/api/v3/emulator/1/rom")]
        [TestCase("/api/v3/emulator/1/bios\n")]
        public async Task UnexpectedBiosUrl_IsRefused(string bios)
        {
            Assert.That(await Page(bios), Is.InstanceOf<BadRequestObjectResult>());
        }
    }
}
