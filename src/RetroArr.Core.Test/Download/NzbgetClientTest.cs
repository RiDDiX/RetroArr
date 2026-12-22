using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using RetroArr.Core.Data;
using RetroArr.Core.Download;
using RetroArr.Core.Download.History;
using RetroArr.Core.Download.TrackedDownloads;
using TrackedDownload = RetroArr.Core.Download.TrackedDownloads.TrackedDownload;

namespace RetroArr.Core.Test.Download
{
    [TestFixture]
    public class NzbgetClientTest
    {
        // Parses editqueue like NZBGet's XmlRpc.cpp: command, optional int offset, required string param, ids.
        // Also serves the NZB file itself, with a Content-Disposition header taken from the cd= query parameter
        // and the status code from status=.
        private sealed class FakeNzbget : IDisposable
        {
            private readonly HttpListener _listener = new();

            public int Port { get; }
            public Dictionary<int, string> Queue { get; } = new() { [1] = "QUEUED", [2] = "PAUSED" };
            public HashSet<int> History { get; } = new() { 3 };
            public string? ListGroupsJson { get; set; }
            public string? HistoryJson { get; set; }
            // The method that is refused, with this status and body
            public (string Method, int Status, string Body)? Refuse { get; set; }
            public List<string> Appended { get; } = new();
            public List<string> Calls { get; } = new();
            public List<string> RawBodies { get; } = new();
            public string NzbBody { get; set; } =
                "<?xml version=\"1.0\"?><nzb xmlns=\"http://www.newzbin.com/DTD/2003/nzb\"><file subject=\"game.7z\"><segments><segment number=\"1\">a@b</segment></segments></file></nzb>";

            public FakeNzbget()
            {
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                Port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();

                _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
                _listener.Start();
                _ = Task.Run(ServeAsync);
            }

            public string Url(string pathAndQuery) => $"http://127.0.0.1:{Port}{pathAndQuery}";

            private async Task ServeAsync()
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch { return; }

                    string body;
                    if (ctx.Request.HttpMethod == "GET")
                    {
                        var cd = ctx.Request.QueryString["cd"];
                        if (cd != null) ctx.Response.AddHeader("Content-Disposition", cd);
                        if (int.TryParse(ctx.Request.QueryString["status"], out var status)) ctx.Response.StatusCode = status;
                        body = NzbBody;
                    }
                    else
                    {
                        using var reader = new System.IO.StreamReader(ctx.Request.InputStream);
                        var raw = await reader.ReadToEndAsync();
                        lock (RawBodies) RawBodies.Add(raw);
                        using var doc = JsonDocument.Parse(raw);
                        var method = doc.RootElement.GetProperty("method").GetString()!;
                        var args = doc.RootElement.GetProperty("params").EnumerateArray().ToList();
                        lock (Calls) Calls.Add($"{method} {doc.RootElement.GetProperty("params").GetRawText()}");
                        // NZBGet before 26.3 steps over the closing ']' after DupeMode and takes a following "id" for a
                        // Parameters name; an array as the last param stops it
                        var idAfterParams = doc.RootElement.EnumerateObject().SkipWhile(p => p.Name != "params").Any(p => p.Name == "id");
                        body = method == "append" && idAfterParams && args[^1].ValueKind != JsonValueKind.Array
                            ? "{\"version\":\"1.1\",\"error\":{\"name\":\"JSONRPCError\",\"code\":2,\"message\":\"Invalid parameter (Parameters)\"}}"
                            : Handle(method, args);
                        if (Refuse is { } refuse && method == refuse.Method)
                        {
                            ctx.Response.StatusCode = refuse.Status;
                            body = refuse.Body;
                        }
                    }

                    var bytes = Encoding.UTF8.GetBytes(body);
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                }
            }

            private string Handle(string method, List<JsonElement> args)
            {
                switch (method)
                {
                    case "version":
                        return "{\"version\":\"1.1\",\"id\":1,\"result\":\"26.3\"}";
                    case "append":
                        lock (Appended) Appended.Add(args[0].GetString()!);
                        return "{\"result\":" + (100 + Appended.Count) + "}";
                    case "listgroups":
                        return "{\"result\":" + (ListGroupsJson ?? "[" + string.Join(",", Queue.Select(q =>
                            $"{{\"NZBID\":{q.Key},\"NZBName\":\"job{q.Key}\",\"FileSizeLo\":100,\"FileSizeHi\":0,\"RemainingSizeLo\":100,\"RemainingSizeHi\":0,\"Status\":\"{q.Value}\",\"Category\":\"retroarr\",\"DestDir\":\"/d/{q.Key}\"}}")) + "]") + "}";
                    case "history":
                        return "{\"result\":" + (HistoryJson ?? "[" + string.Join(",", History.Select(h =>
                            $"{{\"NZBID\":{h},\"NZBName\":\"job{h}\",\"FileSizeLo\":100,\"FileSizeHi\":0,\"Status\":\"SUCCESS/ALL\",\"Category\":\"retroarr\",\"DestDir\":\"/d/{h}\"}}")) + "]") + "}";
                    case "editqueue":
                        var i = 1;
                        if (args.Count > i && args[i].ValueKind == JsonValueKind.Number) i++;
                        if (args.Count <= i || args[i].ValueKind != JsonValueKind.String)
                            return "{\"version\":\"1.1\",\"error\":{\"name\":\"JSONRPCError\",\"code\":2,\"message\":\"Invalid parameter\"}}";
                        var ids = args.Skip(i + 1).SelectMany(a => a.ValueKind == JsonValueKind.Array ? a.EnumerateArray().ToArray() : new[] { a }).Select(a => a.GetInt32()).ToList();
                        return "{\"result\":" + (Edit(args[0].GetString()!, ids) ? "true" : "false") + "}";
                    default:
                        return "{\"result\":null}";
                }
            }

            private bool Edit(string command, List<int> ids)
            {
                var ok = false;
                foreach (var id in ids)
                {
                    if (command == "HistoryDelete") { ok |= History.Remove(id); continue; }
                    if (!Queue.ContainsKey(id)) continue;
                    ok = true;
                    if (command == "GroupPause") Queue[id] = "PAUSED";
                    else if (command == "GroupResume") Queue[id] = "QUEUED";
                    else if (command == "GroupDelete") { Queue.Remove(id); History.Add(id); }
                }
                return ok;
            }

            public void Dispose() => _listener.Close();
        }

        private static NzbgetClient Client(FakeNzbget nzbget) => new("127.0.0.1", nzbget.Port, "nzbget", "tegbzn6789");

        [Test]
        public async Task PauseResume_ActOnTheJob_AndReportWhetherItApplied()
        {
            using var nzbget = new FakeNzbget();
            var client = Client(nzbget);

            Assert.That(await client.PauseDownloadAsync("1"), Is.True);
            Assert.That(nzbget.Queue[1], Is.EqualTo("PAUSED"));
            Assert.That(await client.ResumeDownloadAsync("2"), Is.True);
            Assert.That(nzbget.Queue[2], Is.EqualTo("QUEUED"));

            Assert.That(await client.PauseDownloadAsync("42"), Is.False);
            Assert.That(await client.ResumeDownloadAsync("42"), Is.False);
            Assert.That(await client.PauseDownloadAsync("abc"), Is.False);
            // the offset stays for NZBGet < 18, which requires it
            Assert.That(nzbget.Calls, Has.Some.EqualTo("editqueue [\"GroupPause\",0,\"\",[1]]"));
        }

        [Test]
        public async Task Remove_DeletesQueuedAndHistoryJobs_FalseWhenNothingMatched()
        {
            using var nzbget = new FakeNzbget();
            var client = Client(nzbget);

            Assert.That(await client.RemoveDownloadAsync("1", deleteFiles: true), Is.True);
            Assert.That(await client.RemoveDownloadAsync("3", deleteFiles: false), Is.True);
            Assert.That(nzbget.Queue.Keys, Is.EquivalentTo(new[] { 2 }));
            Assert.That(nzbget.History, Is.Empty);

            Assert.That(await client.RemoveDownloadAsync("42", deleteFiles: true), Is.False);
        }

        [Test]
        public async Task History_CompoundStatusesMap()
        {
            using var nzbget = new FakeNzbget();
            nzbget.Queue.Clear();
            var statuses = new[]
            {
                "SUCCESS/ALL", "SUCCESS/UNPACK", "SUCCESS/HEALTH", "SUCCESS/MARK", "WARNING/SCRIPT",
                "WARNING/DAMAGED", "WARNING/PASSWORD", "FAILURE/HEALTH", "FAILURE/UNPACK", "DELETED/MANUAL", "DELETED/DUPE", "WHATEVER",
            };
            nzbget.HistoryJson = "[" + string.Join(",", statuses.Select((s, i) =>
                $"{{\"NZBID\":{i},\"NZBName\":\"{s}\",\"FileSizeLo\":1,\"FileSizeHi\":0,\"Status\":\"{s}\",\"Category\":\"retroarr\",\"DestDir\":\"/d\"}}")) + "]";

            var states = (await Client(nzbget).GetDownloadsAsync()).ToDictionary(d => d.Name, d => d.State);

            Assert.That(states, Is.EquivalentTo(new Dictionary<string, DownloadState>
            {
                ["SUCCESS/ALL"] = DownloadState.Completed,
                ["SUCCESS/UNPACK"] = DownloadState.Completed,
                ["SUCCESS/HEALTH"] = DownloadState.Completed,
                ["SUCCESS/MARK"] = DownloadState.Completed,
                ["WARNING/SCRIPT"] = DownloadState.Completed,
                ["WARNING/DAMAGED"] = DownloadState.Error,
                ["WARNING/PASSWORD"] = DownloadState.Error,
                ["FAILURE/HEALTH"] = DownloadState.Error,
                ["FAILURE/UNPACK"] = DownloadState.Error,
                ["DELETED/MANUAL"] = DownloadState.Deleted,
                ["DELETED/DUPE"] = DownloadState.Deleted,
                ["WHATEVER"] = DownloadState.Unknown,
            }));
        }

        // Queue states while NZBGet checks, repairs and unpacks a finished download
        [TestCase("DOWNLOADING", DownloadState.Downloading)]
        [TestCase("FETCHING", DownloadState.Queued)]
        [TestCase("PP_QUEUED", DownloadState.Checking)]
        [TestCase("LOADING_PARS", DownloadState.Checking)]
        [TestCase("VERIFYING_SOURCES", DownloadState.Checking)]
        [TestCase("REPAIRING", DownloadState.Checking)]
        [TestCase("VERIFYING_REPAIRED", DownloadState.Checking)]
        [TestCase("RENAMING", DownloadState.Checking)]
        [TestCase("UNPACKING", DownloadState.Checking)]
        [TestCase("MOVING", DownloadState.Checking)]
        [TestCase("EXECUTING_SCRIPT", DownloadState.Checking)]
        [TestCase("PP_FINISHED", DownloadState.Checking)]
        public async Task Queue_PostProcessingStates_AreMapped(string status, DownloadState expected)
        {
            using var nzbget = new FakeNzbget();
            nzbget.Queue.Clear();
            nzbget.Queue[1] = status;
            nzbget.History.Clear();

            var downloads = await Client(nzbget).GetDownloadsAsync();

            Assert.That(downloads.Single().State, Is.EqualTo(expected));
        }

        [Test]
        public async Task Sizes_CombineHiAndLo()
        {
            using var nzbget = new FakeNzbget();
            // 5,000,000,000 bytes = Hi 1, Lo 705032704; 1,000,000,000 remaining
            nzbget.ListGroupsJson = "[{\"NZBID\":1,\"NZBName\":\"big\",\"FileSizeLo\":705032704,\"FileSizeHi\":1,\"RemainingSizeLo\":1000000000,\"RemainingSizeHi\":0,\"Status\":\"DOWNLOADING\",\"Category\":\"retroarr\",\"DestDir\":\"/d\"}]";
            nzbget.HistoryJson = "[{\"NZBID\":2,\"NZBName\":\"bigdone\",\"FileSizeLo\":4294967295,\"FileSizeHi\":2,\"Status\":\"SUCCESS/ALL\",\"Category\":\"retroarr\",\"DestDir\":\"/d\"}]";

            var downloads = (await Client(nzbget).GetDownloadsAsync()).ToDictionary(d => d.Name);

            Assert.That(downloads["big"].Size, Is.EqualTo(5_000_000_000L));
            Assert.That(downloads["big"].Progress, Is.EqualTo(80f).Within(0.01f));
            Assert.That(downloads["bigdone"].Size, Is.EqualTo((3L << 32) - 1));
        }

        [Test]
        public async Task Sizes_OldSignedLoIsReadUnsigned()
        {
            using var nzbget = new FakeNzbget();
            nzbget.Queue.Clear();
            // 3,000,000,000 as a negative Lo, as NZBGet before 21.1 could send it
            nzbget.HistoryJson = "[{\"NZBID\":2,\"NZBName\":\"old\",\"FileSizeLo\":-1294967296,\"FileSizeHi\":0,\"Status\":\"SUCCESS/ALL\",\"Category\":\"retroarr\",\"DestDir\":\"/d\"}]";

            var downloads = await Client(nzbget).GetDownloadsAsync();

            Assert.That(downloads.Single().Size, Is.EqualTo(3_000_000_000L));
        }

        [Test]
        public async Task Add_NamesEachJobAfterItsRelease()
        {
            using var nzbget = new FakeNzbget();
            var client = Client(nzbget);
            var cd = Uri.EscapeDataString("attachment; filename=\"Super.Mario.World.SNES-GRP.nzb\"");

            Assert.That(await client.AddNzbAsync(nzbget.Url($"/1/download?cd={cd}&file=Other"), "retroarr"), Is.True);
            Assert.That(await client.AddNzbAsync(nzbget.Url("/2/download?apikey=x&link=abc&file=Zelda%20Link%27s%20Awakening%20GB"), "retroarr"), Is.True);
            Assert.That(await client.AddNzbAsync(nzbget.Url("/getnzb/Metroid.Fusion.GBA.nzb?i=1&r=2"), "retroarr"), Is.True);
            Assert.That(await client.AddNzbAsync(nzbget.Url("/api?t=get&id=1"), "retroarr"), Is.True);
            Assert.That(await client.AddNzbAsync(nzbget.Url("/api?t=get&id=2"), "retroarr"), Is.True);

            Assert.That(nzbget.Appended.Take(3), Is.EqualTo(new[]
            {
                "Super.Mario.World.SNES-GRP.nzb",
                "Zelda Link's Awakening GB.nzb",
                "Metroid.Fusion.GBA.nzb",
            }));
            // no usable name: still unique, so NZBGet's duplicate check can't drop the second one
            Assert.That(nzbget.Appended.Skip(3), Has.All.Match("^RetroArr_[0-9a-f]{32}\\.nzb$"));
            Assert.That(nzbget.Appended[3], Is.Not.EqualTo(nzbget.Appended[4]));
        }

        [TestCase(404)]
        [TestCase(500)]
        public async Task Add_WhenTheIndexerFails_ReturnsFalseAndAppendsNothing(int status)
        {
            using var nzbget = new FakeNzbget();

            Assert.That(await Client(nzbget).AddNzbAsync(nzbget.Url($"/1/download?status={status}&file=Some.Game"), "retroarr"), Is.False);
            Assert.That(nzbget.Calls, Has.None.StartsWith("append"));
        }

        // NZBGet 26.3 answers append with a job id for all of these and fails the job in history (FAILURE/SCAN)
        [TestCase("<?xml version=\"1.0\" encoding=\"UTF-8\"?><error code=\"100\" description=\"Incorrect user credentials\"/>")]
        [TestCase("")]
        [TestCase("<html><body>Login</body></html>")]
        [TestCase("<?xml version=\"1.0\"?><nzb xmlns=\"http://www.newzbin.com/DTD/2003/nzb\"></nzb>")]
        public async Task Add_WhenTheIndexerSendsNoNzb_ReturnsFalseAndAppendsNothing(string body)
        {
            using var nzbget = new FakeNzbget { NzbBody = body };

            Assert.That(await Client(nzbget).AddNzbAsync(nzbget.Url("/1/download?file=Some.Game"), "retroarr"), Is.False);
            Assert.That(nzbget.Calls, Has.None.StartsWith("append"));
        }

        // NZBGet 26.3 gives a duplicate a job id and puts it straight into history
        [TestCase("DELETED/COPY", false)]
        [TestCase("DELETED/DUPE", false)]
        [TestCase(null, true)]
        public async Task Add_WhenNzbgetDropsTheJob_ReturnsFalse(string? status, bool added)
        {
            using var nzbget = new FakeNzbget();
            // the first append gets id 101
            if (status != null)
                nzbget.HistoryJson = $"[{{\"NZBID\":101,\"NZBName\":\"Some.Game\",\"FileSizeLo\":1,\"FileSizeHi\":0,\"Status\":\"{status}\",\"Category\":\"retroarr\",\"DestDir\":\"/d\"}}]";

            Assert.That(await Client(nzbget).AddNzbAsync(nzbget.Url("/1/download?file=Some.Game"), "retroarr"), Is.EqualTo(added));
            Assert.That(nzbget.Appended, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task Add_NzbWithDoctype_IsSent()
        {
            using var nzbget = new FakeNzbget
            {
                NzbBody = "<?xml version=\"1.0\" encoding=\"iso-8859-1\" ?>\n" +
                          "<!DOCTYPE nzb PUBLIC \"-//newzBin//DTD NZB 1.1//EN\" \"http://www.newzbin.com/DTD/nzb/nzb-1.1.dtd\">\n" +
                          "<nzb xmlns=\"http://www.newzbin.com/DTD/2003/nzb\"><file subject=\"game.7z\"><segments><segment number=\"1\">a@b</segment></segments></file></nzb>"
            };

            Assert.That(await Client(nzbget).AddNzbAsync(nzbget.Url("/1/download?file=Some.Game"), "retroarr"), Is.True);
            Assert.That(nzbget.Appended, Is.EqualTo(new[] { "Some.Game.nzb" }));
        }

        // FinalDir is "" unless a post-processing script moved the files (checked against NZBGet 26.3)
        [Test]
        public async Task History_FilesMovedByAScript_AreFoundInFinalDir()
        {
            using var nzbget = new FakeNzbget();
            nzbget.Queue.Clear();
            nzbget.HistoryJson =
                "[{\"NZBID\":1,\"NZBName\":\"moved\",\"FileSizeLo\":1,\"FileSizeHi\":0,\"Status\":\"SUCCESS/ALL\",\"Category\":\"retroarr\",\"DestDir\":\"/downloads/completed/moved\",\"FinalDir\":\"/downloads/final/moved\"}," +
                "{\"NZBID\":2,\"NZBName\":\"kept\",\"FileSizeLo\":1,\"FileSizeHi\":0,\"Status\":\"SUCCESS/ALL\",\"Category\":\"retroarr\",\"DestDir\":\"/downloads/completed/kept\",\"FinalDir\":\"\"}]";

            var paths = (await Client(nzbget).GetDownloadsAsync()).ToDictionary(d => d.Name, d => d.DownloadPath);

            Assert.That(paths["moved"], Is.EqualTo("/downloads/final/moved"));
            Assert.That(paths["kept"], Is.EqualTo("/downloads/completed/kept"));
        }

        // A script that moves every job into one folder: NZBGet's completed folder or a category's
        [TestCase("/downloads/completed")]
        [TestCase("/downloads/completed/retroarr/")]
        [TestCase("/downloads")]
        public async Task History_FilesMovedIntoTheCompletedFolder_AreNotImportable(string finalDir)
        {
            using var nzbget = new FakeNzbget();
            nzbget.HistoryJson = "[{\"NZBID\":1,\"NZBName\":\"moved\",\"FileSizeLo\":1,\"FileSizeHi\":0,\"Status\":\"SUCCESS/ALL\",\"Category\":\"retroarr\"," +
                $"\"DestDir\":\"/downloads/completed/retroarr/moved\",\"FinalDir\":\"{finalDir}\"}}]";

            var moved = (await Client(nzbget).GetDownloadsAsync()).Single(d => d.Name == "moved");

            Assert.That(moved.DownloadPath, Is.Null);
            Assert.That(moved.StatusMessages.Single(), Does.Contain($"'{finalDir}'"));
        }

        // An empty list would say that every download is gone
        [TestCase("listgroups", 200, "{\"version\":\"1.1\",\"error\":{\"name\":\"JSONRPCError\",\"code\":1,\"message\":\"Invalid procedure\"}}", "Invalid procedure")]
        [TestCase("history", 200, "{\"result\":null}", "NZBGet")]
        [TestCase("listgroups", 401, "", "401")]
        [TestCase("history", 503, "", "503")]
        public void Downloads_WhenNzbgetRefuses_Throws(string method, int status, string body, string reason)
        {
            using var nzbget = new FakeNzbget { Refuse = (method, status, body) };
            using var client = Client(nzbget);

            Assert.That(async () => await client.GetDownloadsAsync(), Throws.Exception.With.Message.Contains(reason));
        }

        // The job is queued, only the check for a duplicate failed
        [Test]
        public async Task Add_WhenTheHistoryCannotBeRead_IsStillAdded()
        {
            using var nzbget = new FakeNzbget { Refuse = ("history", 503, "") };

            Assert.That(await Client(nzbget).AddNzbAsync(nzbget.Url("/1/download?file=Some.Game"), "retroarr"), Is.True);
        }

        [Test]
        public async Task TestConnection_ReportsTheServer()
        {
            using var nzbget = new FakeNzbget();
            var root = System.IO.Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "retroarr_nzbget_" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(root, "config"));
                var controller = new RetroArr.Api.V3.DownloadClients.DownloadClientController(new RetroArr.Core.Configuration.ConfigurationService(root),
                    null!, null!, null!, null!, null!, null!, null!);

                var result = await controller.TestConnection(new RetroArr.Api.V3.DownloadClients.TestDownloadClientRequest
                {
                    Implementation = "NZBGet", Host = "127.0.0.1", Port = nzbget.Port, Username = "nzbget", Password = "tegbzn6789"
                });

                var body = JsonSerializer.SerializeToElement(((Microsoft.AspNetCore.Mvc.OkObjectResult)result).Value);
                Assert.That(body.GetProperty("connected").GetBoolean(), Is.True);
                Assert.That(body.GetProperty("version").GetString(), Is.EqualTo("26.3"));
            }
            finally
            {
                System.IO.Directory.Delete(root, true);
            }
        }

        // A poll reads the games its downloads link to in one query, not the whole library
        [Test]
        public async Task Queue_ResolvesItsGames_WithoutLoadingTheLibrary()
        {
            using var nzbget = new FakeNzbget();
            var root = System.IO.Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "retroarr_nzbget_" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(root, "config"));
                var config = new RetroArr.Core.Configuration.ConfigurationService(root);
                config.SaveDownloadClients(new List<DownloadClient>
                {
                    new() { Id = 1, Name = "nzbget", Implementation = "NZBGet", Host = "127.0.0.1", Port = nzbget.Port, Username = "nzbget", Password = "tegbzn6789" }
                });
                var db = new DbContextOptionsBuilder<RetroArrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
                using (var ctx = new RetroArrDbContext(db))
                {
                    ctx.Games.Add(new RetroArr.Core.Games.Game { Id = 7, Title = "Advance Wars", PlatformId = 52 });
                    await ctx.SaveChangesAsync();
                }
                var tracker = new DownloadPlatformTracker(root);
                tracker.SetPlatformForDownload("job1", "", 7);
                tracker.SetPlatformForDownload("job2", "", 7);
                var calls = new List<string>();
                var controller = new RetroArr.Api.V3.DownloadClients.DownloadClientController(config, new ImportStatusService(), tracker,
                    new TrackedDownloadService(root), null!, null!, null!,
                    PostDownloadProcessorTest.WithoutLibraryLoads(new RetroArr.Core.Games.SqliteGameRepository(new DbFactory(db)), calls));

                var queue = (List<DownloadStatus>)((Microsoft.AspNetCore.Mvc.OkObjectResult)(await controller.GetQueue()).Result!).Value!;

                Assert.That(queue.Where(d => d.GameId.HasValue).Select(d => $"{d.Name} {d.GameTitle} {d.PlatformFolder}"),
                    Is.EquivalentTo(new[] { "job1 Advance Wars gba", "job2 Advance Wars gba" }));
                Assert.That(calls, Is.EqualTo(new[] { nameof(RetroArr.Core.Games.IGameRepository.GetListItemsAsync) }));
            }
            finally
            {
                System.IO.Directory.Delete(root, true);
            }
        }

        // Upgrade: NZBGet history still holds jobs from before release names, all called RetroArr_download
        [Test]
        public async Task History_LegacyJobName_IsLeftUnmapped_ReleaseNamesStillMap()
        {
            using var nzbget = new FakeNzbget();
            nzbget.Queue.Clear();
            var root = System.IO.Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "retroarr_nzbget_" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                var dest = JsonSerializer.Serialize(System.IO.Directory.CreateDirectory(System.IO.Path.Combine(root, "RetroArr_download")).FullName);
                var releaseDest = JsonSerializer.Serialize(System.IO.Directory.CreateDirectory(System.IO.Path.Combine(root, "Chrono Trigger (USA)")).FullName);
                nzbget.HistoryJson = $"[{{\"NZBID\":7,\"NZBName\":\"RetroArr_download\",\"FileSizeLo\":1,\"FileSizeHi\":0,\"Status\":\"SUCCESS/ALL\",\"Category\":\"retroarr\",\"DestDir\":{dest}}}," +
                                     $"{{\"NZBID\":8,\"NZBName\":\"Chrono Trigger (USA)\",\"FileSizeLo\":1,\"FileSizeHi\":0,\"Status\":\"SUCCESS/ALL\",\"Category\":\"retroarr\",\"DestDir\":{releaseDest}}}]";
                var tracker = new DownloadPlatformTracker(root);
                tracker.Track("http://prowlarr:9696/3/download?apikey=x&link=abc&file=Chrono+Trigger+(USA)", "snes", 42);
                var db = new DbContextOptionsBuilder<RetroArrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
                var trackedService = new TrackedDownloadService(root);
                var completed = new CompletedDownloadService(null!, tracker, trackedService, new DownloadHistoryRepository(new DbFactory(db)),
                    new DownloadBlacklistRepository(new DbFactory(db)), null!, NullLogger<CompletedDownloadService>.Instance);

                var tracked = new Dictionary<string, TrackedDownload>();
                foreach (var download in await Client(nzbget).GetDownloadsAsync())
                {
                    // as DownloadMonitorService resolves them
                    download.PlatformFolder = tracker.LookupByName(download.Name);
                    download.GameId = tracker.LookupGameId(download.Name);
                    var item = trackedService.TrackDownload(download, 1, "NZBGet");
                    item.PlatformFolder ??= download.PlatformFolder;
                    item.GameId ??= download.GameId;
                    await completed.CheckAsync(item, new DownloadClient());
                    tracked[download.Name] = item;
                }

                var legacy = tracked["RetroArr_download"];
                Assert.That(legacy.PlatformFolder, Is.Null);
                Assert.That(legacy.GameId, Is.Null);
                Assert.That(legacy.IsUnmapped, Is.True);
                Assert.That(legacy.State, Is.EqualTo(TrackedDownloadState.ImportBlocked));

                var release = tracked["Chrono Trigger (USA)"];
                Assert.That(release.PlatformFolder, Is.EqualTo("snes"));
                Assert.That(release.GameId, Is.EqualTo(42));
                Assert.That(release.State, Is.EqualTo(TrackedDownloadState.ImportPending));
            }
            finally
            {
                System.IO.Directory.Delete(root, true);
            }
        }

        private sealed class DbFactory : IDbContextFactory<RetroArrDbContext>
        {
            private readonly DbContextOptions<RetroArrDbContext> _options;
            public DbFactory(DbContextOptions<RetroArrDbContext> options) => _options = options;
            public RetroArrDbContext CreateDbContext() => new RetroArrDbContext(_options);
        }

        [Test]
        public async Task Requests_AreNotUnicodeEscaped()
        {
            using var nzbget = new FakeNzbget();
            var client = Client(nzbget);

            Assert.That(await client.AddNzbAsync(nzbget.Url("/1/download?cd=0&file=Zelda%20Link%27s%20Awakening"), "Games & Co+"), Is.True);
            Assert.That(await client.PauseDownloadAsync("1"), Is.True);

            // NZBGet before 25.0 mangles \uXXXX, e.g. every '+' of the base64 NZB
            Assert.That(nzbget.RawBodies, Has.None.Contains("\\u"));
            Assert.That(nzbget.RawBodies, Has.Some.Contains("\"Zelda Link's Awakening.nzb\"").And.Some.Contains("\"Games & Co+\""));
        }

        [TestCase("attachment; filename=\"../../etc/Evil.Game.nzb\"", "Evil.Game.nzb")]
        [TestCase("attachment; filename=\"C:\\\\x\\\\Win.Game\"", "Win.Game.nzb")]
        [TestCase("attachment; filename*=UTF-8''Pok%C3%A9mon%20Red.NZB", "Pokémon Red.nzb")]
        [TestCase("attachment; filename=\"   \"", "RetroArr_")]
        [TestCase("attachment; filename*=UTF-8''Evil%0A%0DGame%07%1B%00.nzb", "EvilGame.nzb")]
        public void Filename_IsSanitised(string header, string expected)
        {
            var name = NzbFile.BuildFilename("http://x/api?t=get", ContentDispositionHeaderValue.Parse(header));

            if (expected == "RetroArr_") Assert.That(name, Does.Match("^RetroArr_[0-9a-f]{32}\\.nzb$"));
            else Assert.That(name, Is.EqualTo(expected));
        }

        [TestCase('a', 300, 200)]
        [TestCase('ゲ', 100, 66)]
        public void Filename_LongNamesAreCutToBytes(char c, int length, int kept)
        {
            var name = NzbFile.BuildFilename("http://x/1/download?file=" + Uri.EscapeDataString(new string(c, length)), null);

            Assert.That(name, Is.EqualTo(new string(c, kept) + ".nzb"));
        }
    }
}
