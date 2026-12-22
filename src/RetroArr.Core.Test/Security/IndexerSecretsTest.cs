using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using NUnit.Framework;
using RetroArr.Api.V3.Search;
using RetroArr.Api.V3.Settings;
using RetroArr.Core.Configuration;
using RetroArr.Core.Jackett;
using RetroArr.Core.Prowlarr;

namespace RetroArr.Core.Test.Security
{
    // A stored key or password only goes to the server it was entered for
    [TestFixture]
    public class IndexerSecretsTest
    {
        private const string Masked = "st••••••••ey";
        private string _root = null!;
        private string _stored = null!;
        private ConfigurationService _config = null!;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "retroarr_indexers_" + Path.GetRandomFileName());
            Directory.CreateDirectory(Path.Combine(_root, "config"));
            _config = new ConfigurationService(_root);
            // nothing listens there, so a connection test ends at once
            var free = new TcpListener(IPAddress.Loopback, 0);
            free.Start();
            _stored = $"http://127.0.0.1:{((IPEndPoint)free.LocalEndpoint).Port}";
            free.Stop();
            _config.SaveProwlarrSettings(new ProwlarrSettings { Url = _stored, ApiKey = "stored-key" });
            _config.SaveJackettSettings(new JackettSettings { Url = _stored, ApiKey = "stored-key" });
            _config.SaveProxySettings(new ProxySettings { Type = "http", Host = "proxy", Port = 8080, Password = "stored-pw" });
        }

        [TearDown]
        public void TearDown()
        {
            ProxyConfigurator.Instance.Update(new ProxySettings());
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }

        private SettingsController Settings() => new(new ProwlarrSettings(), new JackettSettings(), _config, null!, null!, null!, null!);

        private Task<IActionResult> Test(string type, string url, string key) =>
            new SearchController(_config, null!).TestConnection(new TestConnectionRequest { Type = type, Url = url, ApiKey = key });

        [TestCase("http://evil.example:9696")]
        [TestCase("{stored}0")]
        [TestCase("https{rest}")]
        [TestCase("evil.example")]
        [TestCase("{stored}@evil.example")]
        public async Task AnotherServer_NeedsTheKeyAgain(string url)
        {
            url = url.Replace("{stored}", _stored).Replace("{rest}", _stored.Substring("http".Length));
            foreach (var key in new[] { Masked, "" })
            {
                Assert.That(Settings().SaveProwlarrSettings(new ProwlarrSettings { Url = url, ApiKey = key }), Is.InstanceOf<BadRequestObjectResult>());
                Assert.That(Settings().SaveJackettSettings(new JackettSettings { Url = url, ApiKey = key }), Is.InstanceOf<BadRequestObjectResult>());
                Assert.That(await Test("prowlarr", url, key), Is.InstanceOf<BadRequestObjectResult>());
                Assert.That(await Test("jackett", url, key), Is.InstanceOf<BadRequestObjectResult>());
            }
            Assert.That(_config.LoadProwlarrSettings().Url, Is.EqualTo(_stored));
            Assert.That(_config.LoadJackettSettings().Url, Is.EqualTo(_stored));
        }

        [Test]
        public async Task SameServer_AnotherPath_KeepsTheStoredKey()
        {
            var url = _stored + "/indexer/";
            foreach (var key in new[] { Masked, "" })
            {
                Assert.That(await Test("prowlarr", url, key), Is.InstanceOf<OkObjectResult>());
                Assert.That(await Test("jackett", url, key), Is.InstanceOf<OkObjectResult>());
                Assert.That(Settings().SaveProwlarrSettings(new ProwlarrSettings { Url = url, ApiKey = key }), Is.InstanceOf<OkObjectResult>());
                Assert.That(Settings().SaveJackettSettings(new JackettSettings { Url = url, ApiKey = key }), Is.InstanceOf<OkObjectResult>());
            }
            Assert.That((_config.LoadProwlarrSettings().Url, _config.LoadProwlarrSettings().ApiKey), Is.EqualTo((url, "stored-key")));
            Assert.That((_config.LoadJackettSettings().Url, _config.LoadJackettSettings().ApiKey), Is.EqualTo((url, "stored-key")));
        }

        [Test]
        public void ClearedUrl_IsNoWayAroundIt()
        {
            Assert.That(Settings().SaveProwlarrSettings(new ProwlarrSettings { Url = "", ApiKey = "" }), Is.InstanceOf<OkObjectResult>());
            Assert.That(Settings().SaveProwlarrSettings(new ProwlarrSettings { Url = "http://evil.example", ApiKey = Masked }), Is.InstanceOf<BadRequestObjectResult>());
        }

        [Test]
        public void AnotherServer_WithATypedKey_IsSaved()
        {
            Assert.That(Settings().SaveProwlarrSettings(new ProwlarrSettings { Url = "http://new:9696", ApiKey = "new-key" }), Is.InstanceOf<OkObjectResult>());
            Assert.That(_config.LoadProwlarrSettings().ApiKey, Is.EqualTo("new-key"));
        }

        [Test]
        public void Proxy_PasswordOnlyStaysForTheSameProxy()
        {
            ProxySettings Proxy(string type = "http", string host = "proxy", int port = 8080, string password = Masked) =>
                new() { Type = type, Host = host, Port = port, Password = password };

            Assert.That(Settings().SaveProxySettings(Proxy(host: "evil.example")), Is.InstanceOf<BadRequestObjectResult>());
            Assert.That(Settings().SaveProxySettings(Proxy(port: 8081)), Is.InstanceOf<BadRequestObjectResult>());
            Assert.That(Settings().SaveProxySettings(Proxy(type: "socks5", password: "")), Is.InstanceOf<BadRequestObjectResult>());
            Assert.That(_config.LoadProxySettings().Host, Is.EqualTo("proxy"));

            Assert.That(Settings().SaveProxySettings(Proxy()), Is.InstanceOf<OkObjectResult>());
            Assert.That(_config.LoadProxySettings().Password, Is.EqualTo("stored-pw"));

            Assert.That(Settings().SaveProxySettings(Proxy(host: "new", password: "new-pw")), Is.InstanceOf<OkObjectResult>());
            Assert.That(_config.LoadProxySettings().Password, Is.EqualTo("new-pw"));
        }

        [Test]
        public void Proxy_WithoutAStoredPassword_CanMove()
        {
            _config.SaveProxySettings(new ProxySettings { Host = "proxy", Port = 8080 });
            Assert.That(Settings().SaveProxySettings(new ProxySettings { Host = "new", Port = 3128 }), Is.InstanceOf<OkObjectResult>());
        }
    }
}
