using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using RetroArr.Api.V3.Emulator;
using RetroArr.Core.Configuration;

namespace RetroArr.Core.Test.Security
{
    [TestFixture]
    public class EmulatorInstallTest
    {
        private const string PathVariable = "RetroArr_EMULATORJS_PATH";
        private const string CdnVariable = "RETROARR_EMULATORJS_CDN";

        private string _root = null!;
        private string _dir = null!;
        private HttpListener _cdn = null!;
        private readonly Dictionary<string, string> _files = new();
        private readonly List<string> _userAgents = new();

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "retroarr_emulator_" + Path.GetRandomFileName());
            _dir = Path.Combine(_root, "config", "emulatorjs");
            Directory.CreateDirectory(Path.Combine(_root, "config"));

            _files.Clear();
            _userAgents.Clear();
            foreach (var file in new[] { "loader.js", "emulator.min.js", "emulator.min.css" }) _files[file] = "new " + file;
            _files["version.json"] = "{\"version\":\"4.2.3\"}";
            _files["cores/snes9x-wasm.data"] = "new core";

            var free = new TcpListener(IPAddress.Loopback, 0);
            free.Start();
            var address = $"http://127.0.0.1:{((IPEndPoint)free.LocalEndpoint).Port}/";
            free.Stop();
            _cdn = new HttpListener { Prefixes = { address } };
            _cdn.Start();
            _ = Serve(_cdn);
            Environment.SetEnvironmentVariable(CdnVariable, address);
            Environment.SetEnvironmentVariable(PathVariable, _dir);
        }

        [TearDown]
        public void TearDown()
        {
            Environment.SetEnvironmentVariable(CdnVariable, null);
            Environment.SetEnvironmentVariable(PathVariable, null);
            _cdn.Close();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }

        private async Task Serve(HttpListener cdn)
        {
            while (true)
            {
                HttpListenerContext context;
                try { context = await cdn.GetContextAsync(); }
                catch { return; }
                _userAgents.Add(context.Request.UserAgent);
                if (_files.TryGetValue(context.Request.Url!.AbsolutePath.TrimStart('/'), out var text))
                    context.Response.OutputStream.Write(Encoding.UTF8.GetBytes(text));
                else
                    context.Response.StatusCode = 404;
                context.Response.Close();
            }
        }

        private EmulatorController Controller() =>
            new(null!, new ConfigurationService(_root), null!) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

        private void Installed(string file, string text)
        {
            var path = Path.Combine(_dir, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        private string? Text(string file) => File.Exists(Path.Combine(_dir, file)) ? File.ReadAllText(Path.Combine(_dir, file)) : null;

        private void InstallOld(string version)
        {
            Installed("loader.js", "old loader");
            Installed("version.json", $"{{\"version\":\"{version}\"}}");
            Installed("version.txt", "stable");
            Installed("cores/snes9x-wasm.data", "old core");
            Installed("compression/extract7z.js", "old helper");
            Installed("bios/scph5501.bin", "bios");
            Installed("gba_bios.bin", "bios");
        }

        private void AssertNothingLeftBehind() =>
            Assert.That(Directory.GetDirectories(Path.Combine(_root, "config")).Select(Path.GetFileName), Is.EqualTo(new[] { "emulatorjs" }));

        [TestCase("loader.js")]
        [TestCase("emulator.min.js")]
        [TestCase("emulator.min.css")]
        public async Task Install_AnEssentialFileFails_KeepsTheOldInstall(string missing)
        {
            InstallOld("4.2.2");
            _files.Remove(missing);

            var result = (ObjectResult)await Controller().InstallEmulatorJs();

            Assert.That(result.StatusCode, Is.EqualTo(500));
            Assert.That((string?)JObject.FromObject(result.Value!)["error"], Does.Contain(missing));
            Assert.That((Text("loader.js"), Text("version.txt"), Text("cores/snes9x-wasm.data"), Text("bios/scph5501.bin")),
                Is.EqualTo(("old loader", "stable", "old core", "bios")));
            AssertNothingLeftBehind();
        }

        [Test]
        public async Task Install_NewVersion_DropsTheOldCores_AndKeepsTheUsersFiles()
        {
            InstallOld("4.2.2");

            Assert.That(await Controller().InstallEmulatorJs(), Is.InstanceOf<OkObjectResult>());

            Assert.That((Text("loader.js"), Text("version.txt")), Is.EqualTo(("new loader.js", "4.2.3")));
            Assert.That((Text("cores/snes9x-wasm.data"), Text("compression/extract7z.js")), Is.EqualTo(((string?)null, (string?)null)));
            Assert.That((Text("bios/scph5501.bin"), Text("gba_bios.bin")), Is.EqualTo(("bios", "bios")));
            AssertNothingLeftBehind();
        }

        [Test]
        public async Task Install_SameVersion_KeepsTheCores()
        {
            InstallOld("4.2.3");

            Assert.That(await Controller().InstallEmulatorJs(), Is.InstanceOf<OkObjectResult>());

            Assert.That((Text("loader.js"), Text("version.txt")), Is.EqualTo(("new loader.js", "4.2.3")));
            Assert.That((Text("cores/snes9x-wasm.data"), Text("bios/scph5501.bin")), Is.EqualTo(("old core", "bios")));
            AssertNothingLeftBehind();
        }

        [Test]
        public async Task UserAgent_DoesNotGrowWithEachRequest()
        {
            await Controller().InstallEmulatorJs();
            await Controller().InstallEmulatorJs();
            Assert.That(_userAgents.Distinct(), Is.EqualTo(new[] { "RetroArr/1.0" }));
        }

        [Test]
        public async Task Asset_IsCached_AndLeavesNoTemporaryFile()
        {
            var result = await Controller().GetEmulatorAsset("cores/snes9x-wasm.data");

            Assert.That(Encoding.UTF8.GetString(((FileContentResult)result).FileContents), Is.EqualTo("new core"));
            Assert.That(Directory.GetFiles(Path.Combine(_dir, "cores")).Select(Path.GetFileName), Is.EqualTo(new[] { "snes9x-wasm.data" }));
            Assert.That(Text("cores/snes9x-wasm.data"), Is.EqualTo("new core"));
        }

        [Test]
        public async Task Asset_GetsItsFinalNameOnlyOnceItIsComplete()
        {
            const string name = "snes9x-wasm.data";
            Directory.CreateDirectory(Path.Combine(_dir, "cores"));
            using var watcher = new FileSystemWatcher(Path.Combine(_dir, "cores"));
            var appeared = new TaskCompletionSource<WatcherChangeTypes>();
            watcher.Created += (_, e) => { if (e.Name == name) appeared.TrySetResult(e.ChangeType); };
            watcher.Renamed += (_, e) => { if (e.Name == name) appeared.TrySetResult(e.ChangeType); };
            watcher.EnableRaisingEvents = true;

            await Controller().GetEmulatorAsset("cores/" + name);

            Assert.That(await appeared.Task.WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(WatcherChangeTypes.Renamed));
        }

        [Test]
        public async Task Asset_WriteFails_LeavesNoTemporaryFile()
        {
            Directory.CreateDirectory(Path.Combine(_dir, "cores", "snes9x-wasm.data"));

            Assert.That(await Controller().GetEmulatorAsset("cores/snes9x-wasm.data"), Is.InstanceOf<NotFoundObjectResult>());
            Assert.That(Directory.GetFiles(Path.Combine(_dir, "cores")), Is.Empty);
        }

        [Test]
        public async Task DefaultFolders_AreInTheConfigFolder()
        {
            Environment.SetEnvironmentVariable(PathVariable, null);
            var controller = Controller();
            Assert.That((string?)JObject.FromObject(((OkObjectResult)controller.GetEmulatorStatus()).Value!)["path"], Is.EqualTo(_dir));

            controller.Request.Body = new MemoryStream(new byte[] { 1, 2, 3 });
            Assert.That(await controller.SaveState(7), Is.InstanceOf<OkObjectResult>());
            Assert.That(File.ReadAllBytes(Path.Combine(_root, "config", "savestates", "7.state")), Is.EqualTo(new byte[] { 1, 2, 3 }));
        }
    }
}
