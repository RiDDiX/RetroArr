using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using RetroArr.Api.V3.Settings;
using RetroArr.Core.Configuration;
using RetroArr.Core.Jackett;
using RetroArr.Core.Prowlarr;

namespace RetroArr.Core.Test.Configuration
{
    // A settings file that can't be written (full or read-only disk) must not end in "saved"
    [TestFixture]
    public class ConfigurationSaveTest
    {
        private string _root = null!;
        private ConfigurationService _config = null!;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "retroarr_save_" + Path.GetRandomFileName());
            Directory.CreateDirectory(Path.Combine(_root, "config"));
            _config = new ConfigurationService(_root);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }

        // a directory where the file belongs makes the final move fail, also as root
        private void Block(string file) => Directory.CreateDirectory(Path.Combine(_root, "config", file));

        private static readonly (string File, Action<ConfigurationService> Save)[] Saves =
        {
            ("prowlarr.json", c => c.SaveProwlarrSettings(new ProwlarrSettings())),
            ("jackett.json", c => c.SaveJackettSettings(new JackettSettings())),
            ("igdb.json", c => c.SaveIgdbSettings(new IgdbSettings())),
            ("downloadclients.json", c => c.SaveDownloadClients(new())),
            ("media.json", c => c.SaveMediaSettings(new MediaSettings())),
            ("steam.json", c => c.SaveSteamSettings(new SteamSettings())),
            ("lancache.json", c => c.SaveLanCacheSettings(new LanCacheSettings())),
            ("postdownload.json", c => c.SavePostDownloadSettings(new PostDownloadSettings())),
            ("hydra.json", c => c.SaveHydraIndexers(new())),
            ("screenscraper.json", c => c.SaveScreenScraperSettings(new ScreenScraperSettings())),
            ("thegamesdb.json", c => c.SaveTheGamesDbSettings(new TheGamesDbSettings())),
            ("steamgriddb.json", c => c.SaveSteamGridDbSettings(new SteamGridDbSettings())),
            ("gog.json", c => c.SaveGogSettings(new GogSettings())),
            ("epic.json", c => c.SaveEpicSettings(new EpicSettings())),
            ("epic_metadata.json", c => c.SaveEpicMetadataSettings(new EpicMetadataSettings())),
            ("database.json", c => c.SaveDatabaseSettings(new DatabaseSettings())),
            ("logging.json", c => c.SaveLoggingSettings(new LoggingSettings())),
            ("cache.json", c => c.SaveCacheSettings(new CacheSettings())),
            ("proxy.json", c => c.SaveProxySettings(new ProxySettings())),
            ("monitor.json", c => c.SaveMonitorSettings(MonitorSettings.CreateDefault())),
        };

        [Test]
        public void Save_WriteFails_Throws()
        {
            Assert.Multiple(() =>
            {
                foreach (var (file, save) in Saves)
                {
                    Block(file);
                    Assert.That(() => save(_config), Throws.InstanceOf<IOException>().With.Message.Contains(file), file);
                }
            });
        }

        [Test]
        public void SaveGogRefreshToken_WriteFails_GoesOn()
        {
            Block("gog.json");
            Assert.That(() => _config.SaveGogRefreshToken("t1"), Throws.Nothing);
        }

        [Test]
        public void Indexers_WriteFails_LeaveTheRunningSettingsAlone()
        {
            Block("prowlarr.json");
            Block("jackett.json");
            var prowlarr = new ProwlarrSettings { Url = "http://old:9696", ApiKey = "old", Enabled = true };
            var jackett = new JackettSettings { Url = "http://old:9117", ApiKey = "old", Enabled = true };
            var controller = new SettingsController(prowlarr, jackett, _config, null!, null!, null!, null!);

            Assert.That(() => controller.SaveProwlarrSettings(new ProwlarrSettings { Url = "http://new:9696", ApiKey = "new", Enabled = false }), Throws.InstanceOf<IOException>());
            Assert.That(() => controller.SaveJackettSettings(new JackettSettings { Url = "http://new:9117", ApiKey = "new", Enabled = false }), Throws.InstanceOf<IOException>());

            Assert.That((prowlarr.Url, prowlarr.ApiKey, prowlarr.Enabled), Is.EqualTo(("http://old:9696", "old", true)));
            Assert.That((jackett.Url, jackett.ApiKey, jackett.Enabled), Is.EqualTo(("http://old:9117", "old", true)));
        }

        [Test]
        public void Filter_AnswersAFailedSave_WithAMessage_AndLeavesOtherErrorsAlone()
        {
            ExceptionContext Run(Exception ex)
            {
                var context = new ExceptionContext(new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor()), new List<IFilterMetadata>()) { Exception = ex };
                new ConfigurationSaveExceptionFilter().OnException(context);
                return context;
            }

            var failed = Run(new ConfigurationSaveException("Could not save proxy.json: disk full", new IOException()));
            Assert.That(failed.ExceptionHandled, Is.True);
            Assert.That(((ObjectResult)failed.Result!).StatusCode, Is.EqualTo(500));
            // the frontend shows "message"
            Assert.That((string?)JObject.FromObject(((ObjectResult)failed.Result).Value!)["message"], Is.EqualTo("Could not save proxy.json: disk full"));

            Assert.That(Run(new IOException("secret path")).ExceptionHandled, Is.False);
        }
    }
}
