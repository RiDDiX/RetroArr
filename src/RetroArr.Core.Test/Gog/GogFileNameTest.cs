using System.IO;
using NUnit.Framework;
using RetroArr.Api.V3.Games;

namespace RetroArr.Core.Test.Gog
{
    [TestFixture]
    public class GogFileNameTest
    {
        private static string Resolve(string url, string? name = "Hades", string? platform = "windows") =>
            GameController.ResolveGogFileName(new GogGameDownloadRequest { ManualUrl = "/downlink/hades/en1installer0", FileName = name, Platform = platform }, url);

        // Every language and part of a game has the game's title as its GOG name: the CDN name tells them apart
        [TestCase("https://gog-cdn.example/secure/hades/setup_hades_1.38290_(64bit)_(48143).exe?token=abc&expires=1", "setup_hades_1.38290_(64bit)_(48143).exe")]
        [TestCase("https://gog-cdn.example/secure/hades/setup_hades_1.38290_(64bit)_(48143)-1.bin", "setup_hades_1.38290_(64bit)_(48143)-1.bin")]
        [TestCase("https://gog-cdn.example/secure/hades/setup%20hades%20%28deutsch%29.exe", "setup hades (deutsch).exe")]
        public void TheCdnNameWins(string url, string expected)
        {
            Assert.That(Resolve(url), Is.EqualTo(expected));
        }

        [TestCase("https://gog-cdn.example/a/..%2F..%2Fevil.exe")]
        [TestCase("https://gog-cdn.example/a/..%5C..%5Cevil.exe")]
        [TestCase("https://gog-cdn.example/a/%2E%2E")]
        public void NoNameLeavesTheStagingFolder(string url)
        {
            var name = Resolve(url);

            Assert.That(name, Does.Not.Contain("/").And.Not.Contain("\\").And.Not.StartWith(".."));
            Assert.That(Path.GetDirectoryName(Path.GetFullPath(Path.Combine("/staging", name))), Is.EqualTo(Path.GetFullPath("/staging")));
        }

        // Without a usable name in the URL: the GOG name with the platform's extension, as before
        [TestCase("https://gog-cdn.example/download/12345", "Hades", "windows", "Hades.exe")]
        [TestCase("https://gog-cdn.example/download/12345", "Hades", "linux", "Hades.sh")]
        [TestCase("https://gog-cdn.example/", null, "mac", "gog_setup.dmg")]
        [TestCase("not a url", null, null, "gog_setup.bin")]
        public void Fallback(string url, string? name, string? platform, string expected)
        {
            Assert.That(Resolve(url, name, platform), Is.EqualTo(expected));
        }
    }
}
