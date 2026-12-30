using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using NUnit.Framework;
using RetroArr.Api.V3.Games;
using RetroArr.Core.Launcher;

namespace RetroArr.Core.Test.Launcher
{
    [TestFixture]
    [Platform(Include = "Linux")]
    public class NativeLaunchStrategyTest
    {
        private string _home = null!;
        private string? _oldHome;

        [SetUp]
        public void SetUp()
        {
            _home = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "retroarr_launch_" + Path.GetRandomFileName())).FullName;
            _oldHome = Environment.GetEnvironmentVariable("HOME");
            Environment.SetEnvironmentVariable("HOME", _home);
        }

        [TearDown]
        public void TearDown()
        {
            Environment.SetEnvironmentVariable("HOME", _oldHome);
            Directory.Delete(_home, true);
        }

        private string InstallProton()
        {
            var proton = Path.Combine(_home, ".steam", "steam", "steamapps", "common", "Proton 9.0 (Beta)", "proton");
            Directory.CreateDirectory(Path.GetDirectoryName(proton)!);
            File.WriteAllText(proton, "");
            return proton;
        }

        // The path is one argument: a file name may hold quotes
        [TestCase("wine", "a\" b.exe", new string[0])]
        [TestCase("wine", "a\" b.msi", new[] { "msiexec", "/i" })]
        [TestCase("wine", "a.bat", new string[0])]
        [TestCase("wine", "a.CMD", new string[0])]
        [TestCase("proton", "a\" b.exe", new[] { "run" })]
        [TestCase("proton", "a\" b.msi", new[] { "run", "msiexec", "/i" })]
        public void WindowsProgram_RunsThroughTheRunner(string runner, string file, string[] before)
        {
            var proton = InstallProton();
            var path = Path.Combine(_home, file);

            var start = new ProcessStartInfo();
            NativeLaunchStrategy.ConfigureLinuxLaunch(start, path, runner);

            Assert.That((start.FileName, start.Arguments), Is.EqualTo((runner == "proton" ? proton : "wine", "")));
            Assert.That(start.ArgumentList, Is.EqualTo(new List<string>(before) { path }));
        }

        // Proton stops when the folder of its prefix is missing. What an installer put into a prefix runs in that one.
        [TestCase("Hades/setup.exe", "Hades/pfx")]
        [TestCase("Hades/pfx/pfx/drive_c/GOG Games/Hades/Hades.exe", "Hades/pfx")]
        public void Proton_GetsAnExistingPrefix(string file, string prefix)
        {
            InstallProton();

            var start = new ProcessStartInfo();
            NativeLaunchStrategy.ConfigureLinuxLaunch(start, Path.Combine(_home, file), "proton");

            Assert.That(start.Environment["STEAM_COMPAT_DATA_PATH"], Is.EqualTo(Path.Combine(_home, prefix)));
            Assert.That(Path.Combine(_home, prefix), Does.Exist);
        }

        // Installed with Wine: in Proton's own prefix it would miss its registry, saves and uninstall entry
        [TestCase(null, ".wine/drive_c/GOG Games/Hades/unins000.exe", "wine", ".wine")]
        [TestCase("auto", "Hades/drive_c/Hades.msi", "wine", "Hades")]
        [TestCase("wine", ".wine/drive_c/Hades.exe", "wine", ".wine")]
        [TestCase("proton", ".wine/drive_c/Hades.exe", "proton", null)]
        [TestCase(null, "Hades/pfx/pfx/drive_c/Hades.exe", "proton", null)]
        [TestCase("wine", "Hades/pfx/pfx/drive_c/Hades.exe", "wine", null)]
        [TestCase("wine", "Hades/Hades.exe", "wine", null)]
        public void GameInAWinePrefix_RunsInIt(string? runner, string file, string expected, string? prefix)
        {
            InstallProton();

            var start = new ProcessStartInfo();
            start.Environment.Remove("WINEPREFIX");
            NativeLaunchStrategy.ConfigureLinuxLaunch(start, Path.Combine(_home, file), runner);

            start.Environment.TryGetValue("WINEPREFIX", out var wine);
            Assert.That((Path.GetFileName(start.FileName), wine), Is.EqualTo((expected, prefix == null ? null : Path.Combine(_home, prefix))));
        }

        // As the game itself starts. The silent switches are Inno Setup's and go last: a script or msiexec does not know them.
        [TestCase("wine", "setup_a.exe", "wine setup_a.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-")]
        [TestCase("proton", "setup_a.exe", "proton run setup_a.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-")]
        [TestCase(null, "setup_a.exe", "proton run setup_a.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-")]
        [TestCase("proton", "install.exe", "proton run install.exe")]
        [TestCase("proton", "setup_a.msi", "proton run msiexec /i setup_a.msi")]
        [TestCase("proton", "setup_a.bat", "proton run setup_a.bat")]
        [TestCase("proton", "setup_a.sh", "setup_a.sh")]
        public void Installer_RunsThroughTheRunnerOfItsGame(string? runner, string file, string expected)
        {
            InstallProton();

            var start = GameController.InstallerStartInfo(Path.Combine(_home, file), windows: false, runner);

            Assert.That((start.Arguments, start.UseShellExecute, start.WorkingDirectory), Is.EqualTo(("", false, _home)));
            var parts = new List<string> { Path.GetFileName(start.FileName) };
            foreach (var arg in start.ArgumentList) parts.Add(arg.Replace(_home + "/", ""));
            Assert.That(string.Join(' ', parts), Is.EqualTo(expected));
        }

        [Test]
        public void ProtonIsMissing_WineRunsIt()
        {
            var start = new ProcessStartInfo();
            NativeLaunchStrategy.ConfigureLinuxLaunch(start, "/games/a.msi", "proton");

            Assert.That(start.FileName, Is.EqualTo("wine"));
            Assert.That(start.ArgumentList, Is.EqualTo(new[] { "msiexec", "/i", "/games/a.msi" }));
        }

        [Test]
        public void NativeProgram_RunsOnItsOwn()
        {
            var start = new ProcessStartInfo();
            NativeLaunchStrategy.ConfigureLinuxLaunch(start, "/games/a.sh", null);

            Assert.That((start.FileName, start.ArgumentList.Count), Is.EqualTo(("/games/a.sh", 0)));
        }
    }
}
