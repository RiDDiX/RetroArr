using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using RetroArr.Api.V3.Emulator;
using RetroArr.Core.Configuration;
using RetroArr.Core.Data;
using RetroArr.Core.Games;

namespace RetroArr.Core.Test.Security
{
    [TestFixture]
    public class EmulatorCueTest
    {
        private const string TwoTracks = "FILE \"Game (Track 1).bin\" BINARY\r\n  TRACK 01 MODE2/2352\r\n    INDEX 01 00:00:00\r\n"
            + "FILE \"Game (Track 2).bin\" BINARY\r\n  TRACK 02 AUDIO\r\n    INDEX 00 00:00:00\r\n    INDEX 01 00:02:00\r\n";

        private string _root = null!;
        private string _library = null!;
        private string _dir = null!;
        private ConfigurationService _config = null!;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "retroarr_cue_" + Path.GetRandomFileName());
            Directory.CreateDirectory(Path.Combine(_root, "config"));
            _library = Path.Combine(_root, "library");
            _dir = Path.Combine(_library, "psx", "Game");
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_root, "secret.bin"), "secret");
            _config = new ConfigurationService(_root);
            _config.SaveMediaSettings(new MediaSettings { FolderPath = _library, DownloadPath = _library, DestinationPath = _library });
        }

        [TearDown]
        public void TearDown() => Directory.Delete(_root, recursive: true);

        private string Write(string name, string content)
        {
            var path = Path.Combine(_dir, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            return path;
        }

        private async Task<T> With<T>(string gamePath, Func<EmulatorController, Task<T>> act, int platformId = 20)
        {
            using var connection = new SqliteConnection("DataSource=:memory:");
            connection.Open();
            using var db = new RetroArrDbContext(new DbContextOptionsBuilder<RetroArrDbContext>().UseSqlite(connection).Options);
            db.Database.EnsureCreated();
            db.Platforms.Add(new Platform { Id = platformId, Name = "CD", Slug = "cd" });
            db.Games.Add(new Game { Id = 1, Title = "Game", PlatformId = platformId, Path = gamePath });
            db.SaveChanges();
            return await act(new EmulatorController(db, _config, new ApiKeyService(_config)) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } });
        }

        private Task<(ActionResult Result, byte[] Body, string Name)> Rom(string gamePath) => With(gamePath, async c =>
        {
            var body = new MemoryStream();
            c.Response.Body = body;
            var result = await c.GetRom(1);
            await c.Response.CompleteAsync();
            return (result, body.ToArray(), c.Response.Headers.ContentDisposition.ToString());
        });

        private async Task<ZipArchive> Zip(string gamePath)
        {
            var (result, body, _) = await Rom(gamePath);
            Assert.That(result, Is.InstanceOf<EmptyResult>(), (result as ObjectResult)?.Value?.ToString());
            return new ZipArchive(new MemoryStream(body));
        }

        private async Task AssertRefused(string gamePath, string reference)
        {
            var (result, body, _) = await Rom(gamePath);
            Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
            Assert.That(((NotFoundObjectResult)result).Value!.ToString(), Does.Contain(reference));
            Assert.That(body, Is.Empty);
        }

        private static string Text(ZipArchive zip, string name)
        {
            using var reader = new StreamReader(zip.GetEntry(name)!.Open());
            return reader.ReadToEnd();
        }

        [TestCase(20)]
        [TestCase(63)]
        [TestCase(66)]
        public async Task Cue_IsPlayable(int platformId)
        {
            var result = (ObjectResult)await With(Write("Game.cue", TwoTracks), c => c.IsPlayable(1), platformId);
            Assert.That((bool)JObject.FromObject(result.Value!)["playable"]!, Is.True);
        }

        [Test]
        public async Task Cue_IsServedWithItsTracks_AsAStoredZip()
        {
            var cue = Write("Game.cue", TwoTracks);
            var track = new byte[300_000];
            new Random(1).NextBytes(track);
            File.WriteAllBytes(Path.Combine(_dir, "Game (Track 1).bin"), track);
            Write("Game (Track 2).bin", "audio");
            Write("notes.txt", "not part of the disc");

            var (_, body, name) = await Rom(cue);
            using var zip = new ZipArchive(new MemoryStream(body));

            Assert.That(name, Does.Contain("filename=Game.zip"));
            Assert.That(zip.Entries.Select(e => e.FullName), Is.EqualTo(new[] { "Game.cue", "Game (Track 1).bin", "Game (Track 2).bin" }));
            Assert.That(zip.Entries.Select(e => e.CompressedLength), Is.EqualTo(zip.Entries.Select(e => e.Length)));
            Assert.That(Text(zip, "Game.cue"), Is.EqualTo(TwoTracks));
            Assert.That(Text(zip, "Game (Track 2).bin"), Is.EqualTo("audio"));
            using var copy = new MemoryStream();
            zip.GetEntry("Game (Track 1).bin")!.Open().CopyTo(copy);
            Assert.That(copy.ToArray(), Is.EqualTo(track));
        }

        [Test]
        public async Task TracksInOtherFolders_GetPlainNames_InZipAndCue()
        {
            Write("sub/track1.bin", "one");
            Write("Other/track1.bin", "two");
            Write("../shared/track3.bin", "three");
            var cue = Write("Game.cue", "FILE \"sub/track1.bin\" BINARY\n TRACK 01 MODE1/2352\nFILE OTHER\\TRACK1.BIN BINARY\n TRACK 02 AUDIO\nfile \"../shared/track3.bin\" BINARY\n");

            using var zip = await Zip(cue);

            Assert.That(zip.Entries.Select(e => e.FullName), Is.EqualTo(new[] { "Game.cue", "track1.bin", "_track1.bin", "track3.bin" }));
            Assert.That(Text(zip, "_track1.bin"), Is.EqualTo("two"));
            Assert.That(Text(zip, "Game.cue"), Is.EqualTo("FILE \"track1.bin\" BINARY\n TRACK 01 MODE1/2352\nFILE \"_track1.bin\" BINARY\n TRACK 02 AUDIO\nfile \"track3.bin\" BINARY\n"));
        }

        [Test]
        public async Task Folder_ServesTheCueOfDiscOne_NotTheLargestFile()
        {
            Write("Game (Disc 2).cue", "FILE \"Game (Disc 2).bin\" BINARY\r\n  TRACK 01 MODE2/2352\r\n");
            Write("Game (Disc 2).bin", new string('2', 5000));
            Write("Game (Disc 1).cue", "FILE \"Game (Disc 1).bin\" BINARY\r\n");
            Write("._Game (Disc 1).cue", "what macOS puts beside a file");
            Write("Game (Disc 1).bin", new string('1', 4000));

            using var zip = await Zip(_dir);

            Assert.That(zip.Entries.Select(e => e.FullName), Is.EqualTo(new[] { "Game (Disc 1).cue", "Game (Disc 1).bin" }));
        }

        [Test]
        public async Task TrackOutsideTheLibrary_IsRefused()
        {
            Write("Game.bin", "track");
            foreach (var reference in new[] { Path.Combine(_root, "secret.bin"), "../../../secret.bin", @"..\..\..\secret.bin" })
                await AssertRefused(Write("Game.cue", $"FILE \"Game.bin\" BINARY\nFILE \"{reference}\" BINARY\n"), reference);
        }

        // A file or folder in the library, linked to one outside
        private string Link(string name, string target)
        {
            var path = Path.Combine(_dir, name);
            if (Directory.Exists(target)) Directory.CreateSymbolicLink(path, target);
            else File.CreateSymbolicLink(path, target);
            return path;
        }

        private string Outside(string name, string content)
        {
            var path = Path.Combine(_root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            return path;
        }

        private async Task<string?> Served(string gamePath)
        {
            if ((await Rom(gamePath)).Result is not FileStreamResult file) return null;
            using var reader = new StreamReader(file.FileStream);
            return file.FileDownloadName + ": " + reader.ReadToEnd();
        }

        [Test]
        [Platform(Exclude = "Win", Reason = "Links need extra rights on Windows")]
        public async Task LinkToARomOnAnotherDisk_Works()
        {
            var rom = Outside("disk2/real.SFC", "rom");
            Assert.That(await Served(Link("Game.sfc", rom)), Is.EqualTo("Game.sfc: rom"));
            Assert.That(await Served(_dir), Is.EqualTo("Game.sfc: rom"));
            Link("folder", Path.GetDirectoryName(rom)!);
            Assert.That(await Served(Path.Combine(_dir, "folder", "real.SFC")), Is.EqualTo("real.SFC: rom"));

            Link("Track 1.bin", Outside("disk2/a.bin", "data"));
            Link("Track 2.wav", Outside("disk2/b.wav", "audio"));
            using var zip = await Zip(Link("Game.cue", Outside("disk2/Game.cue", "FILE \"Track 1.bin\" BINARY\nFILE \"Track 2.wav\" WAVE\n")));
            Assert.That(Text(zip, "Track 1.bin") + Text(zip, "Track 2.wav"), Is.EqualTo("dataaudio"));
        }

        [TestCase("passwd", "root:x:0:0")]
        [TestCase("config/apikey.json", "key")]
        [TestCase("config/backup.zip", "backup")]
        [TestCase("config/trash/old.bin", "private too")]
        [Platform(Exclude = "Win", Reason = "Links need extra rights on Windows")]
        public async Task LinkToAFileThatIsNoRom_OrInTheConfigFolder_IsRefused(string target, string content)
        {
            Outside(target, content);
            Link("folder", Path.GetDirectoryName(Path.Combine(_root, target))!);
            Link("Track.bin", Path.Combine(_root, target));
            foreach (var reference in new[] { "Track.bin", "folder/" + Path.GetFileName(target) })
                await AssertRefused(Write("Game.cue", $"FILE \"{reference}\" BINARY\n"), reference);
            File.Delete(Path.Combine(_dir, "Track.bin"));

            Write("Game.cue", "");
            foreach (var name in new[] { "Game.sfc", "Game.cue" })
            {
                File.Delete(Path.Combine(_dir, "Game.cue"));
                await AssertRefused(Link(name, Path.Combine(_root, target)), "ROM file not found");
                await AssertRefused(_dir, "ROM file not found");
            }
            await AssertRefused(Path.Combine(_dir, "folder", Path.GetFileName(target)), "ROM file not found");
        }

        [Test]
        [Platform(Exclude = "Win", Reason = "Links need extra rights on Windows")]
        public async Task Links_AreFollowedAsTheSystemDoes()
        {
            Outside("config/save.bin", "private");
            Outside("config/deep/x", "");
            Link("deep", Path.Combine(_root, "config", "deep"));
            // Read as text the target is the file in the game folder
            Write("save.bin", "track");
            Link("dots.bin", "deep/../save.bin");
            Link("chain.bin", "dots.bin");
            Link("circle.bin", "round.bin");
            Link("round.bin", "circle.bin");
            Link("dead.bin", "gone.bin");

            foreach (var name in new[] { "dots.bin", "chain.bin", "circle.bin", "dead.bin" })
            {
                await AssertRefused(Path.Combine(_dir, name), "ROM file not found");
                await AssertRefused(Write("Game.cue", $"FILE \"{name}\" BINARY\n"), name);
            }
        }

        [Test]
        public async Task LibraryInsideTheConfigFolder_StillPlays()
        {
            _config.SaveMediaSettings(new MediaSettings { FolderPath = Path.Combine(_root, "config", "games"), DownloadPath = _library, DestinationPath = _library });
            Assert.That(await Served(Outside("config/games/Game.sfc", "rom")), Is.EqualTo("Game.sfc: rom"));
        }

        [Test]
        [Platform(Exclude = "Win", Reason = "Links need extra rights on Windows")]
        public async Task PlatformFolderOnAnotherDisk_StillPlays()
        {
            Write("Game.cue", "FILE \"Game.bin\" BINARY\n");
            Write("Game.bin", "track");
            var disk = Path.Combine(_root, "disk2");
            Directory.Move(Path.Combine(_library, "psx"), disk);
            Directory.CreateSymbolicLink(Path.Combine(_library, "psx"), disk);

            using var zip = await Zip(Path.Combine(_dir, "Game.cue"));

            Assert.That(Text(zip, "Game.bin"), Is.EqualTo("track"));
        }

        [Test]
        public async Task MissingTrack_IsAnError_NotAnIncompleteDisc()
        {
            Write("Game (Track 1).bin", "track");
            await AssertRefused(Write("Game.cue", TwoTracks), "Game (Track 2).bin");

            // Same stem, but not what the cue names
            Write("Other.jpg", "cover");
            await AssertRefused(Write("Other.cue", "FILE \"Lost.bin\" BINARY\n"), "Lost.bin");
            await AssertRefused(Write("Other.cue", "FILE \"Lo\0st.bin\" BINARY\n"), "Lo\0st.bin");
            await AssertRefused(Write("Other.cue", "REM empty\n"), "no tracks");
        }

        [Test]
        public async Task ClosedPlayer_StopsTheCopy_WithoutAnError()
        {
            var cue = Write("Game.cue", "FILE \"Game.bin\" BINARY\n");
            File.WriteAllBytes(Path.Combine(_dir, "Game.bin"), new byte[20_000_000]);

            var sent = await With(cue, async c =>
            {
                using var gone = new CancellationTokenSource();
                using var body = new ClosingBody(gone);
                c.HttpContext.RequestAborted = gone.Token;
                c.Response.Body = body;
                Assert.That(await c.GetRom(1), Is.InstanceOf<EmptyResult>());
                return body.Length;
            });

            Assert.That(sent, Is.LessThan(5_000_000));
            using var free = new FileStream(Path.Combine(_dir, "Game.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }

        // Hangs up after the first megabyte
        private sealed class ClosingBody(CancellationTokenSource gone) : MemoryStream
        {
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                Write(buffer.Span);
                if (Length > 1_000_000) gone.Cancel();
                return ValueTask.CompletedTask;
            }
        }
    }
}
