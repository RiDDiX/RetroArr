using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using NUnit.Framework;
using RetroArr.Api.V3.LanCache;
using RetroArr.Api.V3.Steam;
using RetroArr.Core.Configuration;
using RetroArr.Core.LanCache;
using RetroArr.Core.MetadataSource.Steam;

namespace RetroArr.Core.Test.MetadataSource
{
    [TestFixture]
    public class SteamClientTest
    {
        private IWebProxy _proxy = null!;
        private string _root = null!;

        [SetUp]
        public void SetUp()
        {
            // Nothing listens there: a client the controllers build themselves cannot reach Steam
            _proxy = HttpClient.DefaultProxy;
            HttpClient.DefaultProxy = new WebProxy("http://127.0.0.1:1");
            _root = Path.Combine(Path.GetTempPath(), "retroarr_steam_" + Path.GetRandomFileName());
            Directory.CreateDirectory(Path.Combine(_root, "config"));
        }

        [TearDown]
        public void TearDown()
        {
            HttpClient.DefaultProxy = _proxy;
            Directory.Delete(_root, true);
        }

        private sealed class Answer : HttpMessageHandler
        {
            private readonly HttpStatusCode _status;
            private readonly string _body;
            public Answer(HttpStatusCode status, string body) => (_status, _body) = (status, body);
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(_status) { Content = new StringContent(_body) });
        }

        private static SteamClient Client(HttpStatusCode status, string body)
        {
            var client = new SteamClient("secret-key");
            typeof(SteamClient).GetField("_httpClient", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(client, new HttpClient(new Answer(status, body)));
            return client;
        }

        // A private profile answers with an empty response; both are a library without games, not a failure
        [TestCase("{\"response\":{}}", 0)]
        [TestCase("{\"response\":{\"game_count\":0}}", 0)]
        [TestCase("{\"response\":{\"game_count\":1,\"games\":[{\"appid\":10,\"name\":\"Counter-Strike\"}]}}", 1)]
        public async Task OwnedGames_Answer_IsTheLibrary(string body, int count)
        {
            Assert.That(await Client(HttpStatusCode.OK, body).GetOwnedGamesAsync("1"), Has.Count.EqualTo(count));
        }

        [TestCase(HttpStatusCode.Unauthorized, "", "HTTP 401")]
        [TestCase(HttpStatusCode.InternalServerError, "", "HTTP 500")]
        [TestCase(HttpStatusCode.OK, "<html>maintenance</html>", "something other")]
        [TestCase(HttpStatusCode.OK, "{}", "something other")]
        public void OwnedGames_Failure_IsThrown(HttpStatusCode status, string body, string message)
        {
            var ex = Assert.ThrowsAsync<HttpRequestException>(() => Client(status, body).GetOwnedGamesAsync("1"));
            Assert.That(ex!.Message, Does.Contain(message).And.Not.Contain("secret-key"));
        }

        [Test]
        public async Task LibraryStats_SteamNotReachable_IsAnError()
        {
            var config = new ConfigurationService(_root);
            config.SaveSteamSettings(new SteamSettings { ApiKey = "secret-key", SteamId = "1" });

            var result = await new SteamController(config).GetLibraryStats();

            Assert.That((result as ObjectResult)?.StatusCode, Is.EqualTo(500));
        }

        // A family-shared title (20) is not in the owned list, so the selection has to hold without asking Steam
        [Test]
        public void PrefillSelection_AnUntickedSharedTitle_IsDropped()
        {
            var config = new ConfigurationService(_root);
            config.SaveSteamSettings(new SteamSettings { ApiKey = "secret-key", SteamId = "1" });
            var before = Environment.GetEnvironmentVariable("RETROARR_STEAMPREFILL_BIN");
            Environment.SetEnvironmentVariable("RETROARR_STEAMPREFILL_BIN", Path.Combine(_root, "SteamPrefill"));
            try
            {
                var prefill = new LanCachePrefillService(config);
                prefill.SetSelectedAppIds("steam", new uint[] { 10, 20 });

                var result = new LanCacheController(config, null!, prefill)
                    .SetSteamApps(new LanCacheController.SteamAppsSelectionRequest { AppIds = new List<uint> { 10, 30 } });

                Assert.That((result as ObjectResult)?.StatusCode, Is.EqualTo(200));
                Assert.That(prefill.GetSelectedAppIds("steam"), Is.EquivalentTo(new uint[] { 10, 30 }));
            }
            finally
            {
                Environment.SetEnvironmentVariable("RETROARR_STEAMPREFILL_BIN", before);
            }
        }
    }
}
