using System.IO;
using System.Linq;
using Newtonsoft.Json;
using NUnit.Framework;
using RetroArr.Core.Configuration;

namespace RetroArr.Core.Test.Configuration
{
    [TestFixture]
    public class SearchCategorySettingsTest
    {
        private string _root = null!;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "retroarr_searchcats_" + Path.GetRandomFileName());
            Directory.CreateDirectory(Path.Combine(_root, "config"));
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }

        // Binds the body the way POST /api/v3/settings/searchcategories does (Newtonsoft, settings from Program.cs).
        private static SearchCategorySettings Bind(string json) =>
            JsonConvert.DeserializeObject<SearchCategorySettings>(json, new JsonSerializerSettings
            {
                ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
                NullValueHandling = NullValueHandling.Ignore
            })!;

        [Test]
        public void NoFile_DefaultsToPlatformDefaults()
        {
            var loaded = new ConfigurationService(_root).LoadSearchCategorySettings();

            Assert.That(loaded.Mode, Is.EqualTo("default"));
            Assert.That(loaded.Categories, Is.Empty);
        }

        [Test]
        public void Custom_RoundTrips()
        {
            var config = new ConfigurationService(_root);
            config.SaveSearchCategorySettings(Bind("{\"mode\":\"custom\",\"categories\":[1000,4000]}"));

            var loaded = config.LoadSearchCategorySettings();
            Assert.That(loaded.Mode, Is.EqualTo("custom"));
            Assert.That(loaded.Categories, Is.EqualTo(new[] { 1000, 4000 }));
        }

        [Test]
        public void Save_DropsInvalidAndDuplicateIds()
        {
            var config = new ConfigurationService(_root);
            config.SaveSearchCategorySettings(Bind("{\"mode\":\"custom\",\"categories\":[1000,0,-5,1000,4050]}"));

            Assert.That(config.LoadSearchCategorySettings().Categories, Is.EqualTo(new[] { 1000, 4050 }));
        }

        [Test]
        public void Save_CapsCategoriesAtFifty()
        {
            var config = new ConfigurationService(_root);
            config.SaveSearchCategorySettings(new SearchCategorySettings { Mode = "custom", Categories = Enumerable.Range(1, 200).ToList() });

            Assert.That(config.LoadSearchCategorySettings().Categories, Has.Count.EqualTo(50));
        }

        [TestCase("{\"mode\":\"everything\"}")]
        [TestCase("{\"mode\":\"\"}")]
        [TestCase("{\"mode\":null}")]
        [TestCase("{}")]
        public void Save_UnknownMode_FallsBackToDefault(string json)
        {
            var config = new ConfigurationService(_root);
            config.SaveSearchCategorySettings(Bind(json));

            Assert.That(config.LoadSearchCategorySettings().Mode, Is.EqualTo("default"));
        }

        [Test]
        public void Save_WriteFails_Throws()
        {
            // a directory where the file belongs makes the final move fail, also as root
            Directory.CreateDirectory(Path.Combine(_root, "config", "searchcategories.json"));
            var config = new ConfigurationService(_root);

            Assert.That(() => config.SaveSearchCategorySettings(Bind("{\"mode\":\"custom\",\"categories\":[1000]}")), Throws.InstanceOf<IOException>().Or.InstanceOf<System.UnauthorizedAccessException>());
        }

        [Test]
        public void Off_RoundTrips()
        {
            var config = new ConfigurationService(_root);
            config.SaveSearchCategorySettings(Bind("{\"mode\":\"off\",\"categories\":[1000]}"));

            Assert.That(config.LoadSearchCategorySettings().Mode, Is.EqualTo("off"));
        }
    }
}
