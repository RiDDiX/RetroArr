using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using RetroArr.Core.MetadataSource.Gog;

namespace RetroArr.Core.Test.Gog
{
    [TestFixture]
    public class GogDownloadsTest
    {
        private sealed class FakeHandler : HttpMessageHandler
        {
            private readonly string _body;
            public FakeHandler(string body) => _body = body;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_body) });
        }

        private static GogClient Client(string body)
        {
            var client = new GogClient("refresh");
            typeof(GogClient).GetField("_httpClient", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(client, new HttpClient(new FakeHandler(body)));
            client.SetAccessToken("access", 3600);
            return client;
        }

        // GOG sends the size as text, the search table needs bytes to show and sort it
        [TestCase("\"1.2 GB\"", 1288490189L)]
        [TestCase("\"850 MB\"", 891289600L)]
        [TestCase("\"850mb\"", 891289600L)]
        [TestCase("\"1,5 GB\"", 1610612736L)]
        [TestCase("\"0 B\"", 0L)]
        [TestCase("\"2 KB\"", 2048L)]
        [TestCase("123456", 123456L)]
        [TestCase("\"1,25 GB\"", 1342177280L)]
        // A comma before three digits may be a thousands separator, two separators are no number GOG sends
        [TestCase("\"1,234 MB\"", null)]
        [TestCase("\"1,234.5 MB\"", null)]
        [TestCase("\"garbage\"", null)]
        [TestCase("\"1.2 XB\"", null)]
        [TestCase("\"\"", null)]
        [TestCase("-5", null)]
        [TestCase("null", null)]
        public void ParseSizeBytes(string json, long? expected)
        {
            Assert.That(GogClient.ParseSizeBytes(JsonDocument.Parse(json).RootElement), Is.EqualTo(expected));
        }

        [Test]
        public async Task Downloads_PlatformObject_KeepsLanguageAndBytes()
        {
            var client = Client("{\"downloads\":{"
                + "\"windows\":[[\"English\",{\"manualUrl\":\"/downlink/a/en1installer0\",\"name\":\"Game\",\"size\":\"850 MB\"}]],"
                + "\"linux\":[{\"manualUrl\":\"/downlink/a/en3installer0\",\"name\":\"Game\",\"size\":1024}]}}");

            var downloads = await client.GetGameDownloadsAsync("1");

            var windows = downloads.Single(d => d.Platform == "windows");
            Assert.That((windows.Language, windows.SizeBytes, windows.Size), Is.EqualTo(("English", (long?)891289600, "850 MB")));
            var linux = downloads.Single(d => d.Platform == "linux");
            Assert.That((linux.Language, linux.SizeBytes, linux.Size), Is.EqualTo(((string?)null, (long?)1024, (string?)null)));
        }

        [Test]
        public async Task Downloads_LanguageArray_KeepsLanguageAndBytes()
        {
            var client = Client("{\"downloads\":["
                + "[\"English\",{\"windows\":[{\"manualUrl\":\"/downlink/a/en1installer0\",\"name\":\"Game\",\"size\":\"1.2 GB\"}]}],"
                + "[\"Deutsch\",{\"windows\":[{\"manualUrl\":\"/downlink/a/de1installer0\",\"name\":\"Game\",\"size\":\"1,5 GB\"}]}]]}");

            var downloads = await client.GetGameDownloadsAsync("1");

            Assert.That(downloads.Select(d => (d.Platform, d.Language, d.SizeBytes, d.ManualUrl)), Is.EqualTo(new[]
            {
                ("windows", (string?)"English", (long?)1288490189, (string?)"/downlink/a/en1installer0"),
                ("windows", (string?)"Deutsch", (long?)1610612736, (string?)"/downlink/a/de1installer0"),
            }));
        }

        // Each file once, and only files that can be downloaded
        [Test]
        public async Task Downloads_DuplicatesAndFilesWithoutLink_AreDropped()
        {
            var client = Client("{\"downloads\":[[\"English\",{\"windows\":["
                + "{\"manualUrl\":\"/downlink/a/en1installer0\",\"name\":\"Game\",\"size\":\"1 GB\"},"
                + "{\"manualUrl\":\"/downlink/a/en1installer0\",\"name\":\"Game\",\"size\":\"1 GB\"},"
                + "{\"manualUrl\":\"/downlink/a/en1installer1\",\"name\":\"Game\",\"size\":\"1 GB\"},"
                + "{\"manual_url\":null,\"name\":\"Game\",\"size\":\"1 GB\"}]}],"
                + "[\"Deutsch\",{\"windows\":[{\"manualUrl\":\"/downlink/a/en1installer0\",\"name\":\"Game\",\"size\":\"1 GB\"}]}]]}");

            var downloads = await client.GetGameDownloadsAsync("1");

            Assert.That(downloads.Select(d => (d.Language, d.ManualUrl)), Is.EqualTo(new[]
            {
                ((string?)"English", (string?)"/downlink/a/en1installer0"),
                ("English", "/downlink/a/en1installer1"),
                ("Deutsch", "/downlink/a/en1installer0"),
            }));
        }
    }
}
