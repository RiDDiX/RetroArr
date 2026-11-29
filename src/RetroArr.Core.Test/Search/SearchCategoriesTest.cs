using System.Collections.Generic;
using NUnit.Framework;
using RetroArr.Core.Configuration;
using RetroArr.Core.Games;
using RetroArr.Core.Search;

namespace RetroArr.Core.Test.Search
{
    [TestFixture]
    public class SearchCategoriesTest
    {
        private static Platform ById(int id) => PlatformDefinitions.PlatformDictionary[id];
        private static Platform ByName(string name) => PlatformDefinitions.AllPlatforms.Find(p => p.Name == name)!;

        private static SearchCategorySettings Mode(string mode, params int[] categories) =>
            new() { Mode = mode, Categories = new List<int>(categories) };

        [Test]
        public void Off_SendsNoFilter()
        {
            Assert.That(SearchCategories.Resolve(Mode("off"), ById(PlatformDefinitions.PcPlatformId)), Is.Null);
        }

        [Test]
        public void Off_Psp_SendsNoFilter()
        {
            Assert.That(SearchCategories.Resolve(Mode("off"), ByName("PlayStation Portable")), Is.Null);
        }

        [TestCase("PC (Windows)")]
        [TestCase("Super Nintendo (SNES)")]
        [TestCase("PC Engine / TurboGrafx-16")]
        public void Custom_UsesTheListForEveryPlatform(string platform)
        {
            Assert.That(SearchCategories.Resolve(Mode("custom", 1000, 1010), ByName(platform)), Is.EqualTo(new[] { 1000, 1010 }));
        }

        [Test]
        public void Custom_EmptyList_SendsNoFilter()
        {
            Assert.That(SearchCategories.Resolve(Mode("custom"), ById(PlatformDefinitions.PcPlatformId)), Is.Null);
        }

        [Test]
        public void Custom_NullList_SendsNoFilter()
        {
            var settings = new SearchCategorySettings { Mode = "custom", Categories = null! };

            Assert.That(SearchCategories.Resolve(settings, ById(PlatformDefinitions.PcPlatformId)), Is.Null);
        }

        [TestCase(PlatformDefinitions.PcPlatformId)]
        [TestCase(PlatformDefinitions.SteamPlatformId)]
        [TestCase(PlatformDefinitions.GogPlatformId)]
        public void Default_PcPlatform_UsesPcCategories(int id)
        {
            Assert.That(SearchCategories.Resolve(new SearchCategorySettings(), ById(id)), Is.EqualTo(new[] { 4000, 4010, 4050 }));
        }

        [TestCase("Nintendo Switch")]
        [TestCase("PlayStation 4")]
        public void Default_CurrentConsole_UsesConsoleParentOnly(string platform)
        {
            var cats = SearchCategories.Resolve(new SearchCategorySettings(), ByName(platform));

            Assert.That(cats, Is.EqualTo(new[] { 1000 }));
            Assert.That(cats, Does.Not.Contain(1030).And.Not.Contain(1080));
        }

        // PSP used to send no filter and got 0 results from Prowlarr
        [Test]
        public void Default_Psp_UsesConsoleParent()
        {
            Assert.That(SearchCategories.Resolve(new SearchCategorySettings(), ByName("PlayStation Portable")), Is.EqualTo(new[] { 1000 }));
        }

        [TestCase("Nintendo DS")]
        [TestCase("Nintendo Wii")]
        [TestCase("Xbox")]
        [TestCase("Xbox 360")]
        [TestCase("PlayStation 3")]
        [TestCase("Nintendo 3DS")]
        [TestCase("PlayStation Vita")]
        [TestCase("Nintendo Wii U")]
        public void Default_NewznabConsoleSubcategory_UsesConsoleParentOnly(string platform)
        {
            Assert.That(SearchCategories.Resolve(new SearchCategorySettings(), ByName(platform)), Is.EqualTo(new[] { 1000 }));
        }

        [TestCase("PC Engine / TurboGrafx-16")]
        [TestCase("PC-FX")]
        [TestCase("NEC PC-8800")]
        [TestCase("NEC PC-9800")]
        [TestCase("Amstrad CPC")]
        [TestCase("Super Nintendo (SNES)")]
        [TestCase("PlayStation 2")]
        public void Default_OtherPlatform_SendsNoFilter(string platform)
        {
            Assert.That(SearchCategories.Resolve(new SearchCategorySettings(), ByName(platform)), Is.Null);
        }

        [Test]
        public void Default_NoPlatform_SendsNoFilter()
        {
            Assert.That(SearchCategories.Resolve(new SearchCategorySettings(), null), Is.Null);
        }

        [TestCase("1000, 1030", new[] { 1000, 1030 })]
        [TestCase(" 4000 ,,4010 ", new[] { 4000, 4010 })]
        [TestCase("1000&indexerIds=5", new int[0])]
        [TestCase("1000,-5,0,abc", new[] { 1000 })]
        [TestCase("", new int[0])]
        [TestCase(null, new int[0])]
        public void Parse_KeepsOnlyPositiveIds(string? csv, int[] expected)
        {
            Assert.That(SearchCategories.Parse(csv), Is.EqualTo(expected));
        }
    }
}
