using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using RetroArr.Core.Games;
using RetroArr.Core.MetadataSource;

namespace RetroArr.Core.Test.MetadataSource
{
    [TestFixture]
    public class LocalMediaExportServiceTest
    {
        private string _root = null!;

        [SetUp]
        public void SetUp() => _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "retroarr_media_" + Path.GetRandomFileName())).FullName;

        [TearDown]
        public void TearDown() => Directory.Delete(_root, true);

        // Sends the start of the file, then the connection breaks
        private sealed class Broken : MemoryStream
        {
            public Broken() : base(new byte[] { 1, 2, 3 }) { }
            public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken ct)
            {
                destination.Write(new byte[] { 1, 2, 3 });
                throw new IOException("connection reset");
            }
        }

        private sealed class Server : HttpMessageHandler
        {
            public bool Breaks { get; set; } = true;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = Breaks ? new StreamContent(new Broken()) : new ByteArrayContent(new byte[] { 1, 2, 3, 4, 5 })
                });
        }

        // A broken download leaves nothing behind that the next export takes for the file
        [Test]
        public async Task Export_ConnectionBreaks_IsDownloadedNextTime()
        {
            var rom = Path.Combine(_root, "Mario.sfc");
            File.WriteAllText(rom, "rom");
            var game = new Game { Title = "Mario", Path = rom, Images = { CoverUrl = "http://media/cover.png" } };
            var server = new Server();
            var service = new LocalMediaExportService(new HttpClient(server));
            var images = Path.Combine(_root, "images");

            await service.ExportMediaForGameAsync(game);
            Assert.That(Directory.GetFiles(images), Is.Empty);

            server.Breaks = false;
            await service.ExportMediaForGameAsync(game);
            Assert.That(Directory.GetFiles(images).Select(Path.GetFileName), Is.EqualTo(new[] { "Mario-thumb.png" }));
            Assert.That(new FileInfo(Path.Combine(images, "Mario-thumb.png")).Length, Is.EqualTo(5));
        }
    }
}
