using NUnit.Framework;
using RetroArr.Core.Launcher;

namespace RetroArr.Core.Test.Security
{
    [TestFixture]
    public class BrowserLauncherTest
    {
        [TestCase("file:///C:/Windows/System32/calc.exe")]
        [TestCase("C:\\Windows\\System32\\calc.exe")]
        [TestCase("javascript:alert(1)")]
        [TestCase("ms-settings:privacy")]
        [TestCase("/api/v3/game")]
        [TestCase("--help")]
        [TestCase("")]
        public void AnythingButHttpOrMagnet_IsRefused(string url)
        {
            Assert.That(BrowserLauncher.StartInfo(url, windows: true, macOS: false), Is.Null);
            Assert.That(BrowserLauncher.StartInfo(url, windows: false, macOS: false), Is.Null);
        }

        [Test]
        public void Windows_OpensTheUrlItself_NotAShellWithIt()
        {
            var info = BrowserLauncher.StartInfo("https://example.com/?a=1&calc.exe", windows: true, macOS: false)!;
            Assert.That((info.FileName, info.Arguments, info.UseShellExecute), Is.EqualTo(("https://example.com/?a=1&calc.exe", "", true)));
        }

        [Test]
        public void MagnetLink_IsOpened()
        {
            const string magnet = "magnet:?xt=urn:btih:c12fe1c06bba254a9dc9f519b335aa7c1367a88a&dn=a";
            Assert.That(BrowserLauncher.StartInfo(magnet, windows: true, macOS: false)!.FileName, Is.EqualTo(magnet));
        }

        [TestCase(true, "open")]
        [TestCase(false, "xdg-open")]
        public void Elsewhere_TheUrlIsOneArgument(bool macOS, string program)
        {
            var info = BrowserLauncher.StartInfo("http://example.com/a b\" -x", windows: false, macOS: macOS)!;
            Assert.That(info.FileName, Is.EqualTo(program));
            Assert.That(info.ArgumentList, Is.EqualTo(new[] { "http://example.com/a%20b%22%20-x" }));
        }
    }
}
