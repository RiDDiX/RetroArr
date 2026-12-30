using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using RetroArr.Api.V3.Auth;
using RetroArr.Api.V3.Sync;
using RetroArr.Core.Configuration;
using RetroArr.Core.Data;
using RetroArr.Core.Games;
using RetroArr.Core.Sync;

namespace RetroArr.Core.Test.Sync
{
    // Over HTTP, with the key check in front as in Program.cs
    [TestFixture]
    public class DeviceSyncTest
    {
        // The files of a test are new, and are to count as settled
        private sealed class Ahead : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddMinutes(1);
        }

        private string _root = null!;
        private string _library = null!;
        private WebApplication _app = null!;
        private HttpClient _http = null!;
        private string _key = null!;

        [SetUp]
        public async Task SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "retroarr_sync_" + Path.GetRandomFileName());
            Directory.CreateDirectory(Path.Combine(_root, "config", "bios"));
            _library = Directory.CreateDirectory(Path.Combine(_root, "library")).FullName;
            var config = new ConfigurationService(_root);
            config.SaveMediaSettings(new MediaSettings { FolderPath = _library, DestinationPath = _library });
            var keys = new ApiKeyService(config);
            _key = keys.GetApiKey();

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = _root });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddControllers().AddApplicationPart(typeof(SyncController).Assembly)
                .AddNewtonsoftJson(o => o.SerializerSettings.NullValueHandling = NullValueHandling.Ignore);
            builder.Services.AddDbContextFactory<RetroArrDbContext>(o => o.UseSqlite($"DataSource={Path.Combine(_root, "test.db")};Pooling=False"));
            builder.Services.AddSingleton(config);
            builder.Services.AddSingleton(keys);
            builder.Services.AddSingleton<PairingAttempts>();
            builder.Services.AddSingleton(new MediaScannerService(config, null!, null!, new TitleCleanerService()));
            builder.Services.AddSingleton(sp => new FileHashService(sp.GetRequiredService<IDbContextFactory<RetroArrDbContext>>(), new Ahead()));
            builder.Services.AddHostedService(sp => sp.GetRequiredService<FileHashService>());
            _app = builder.Build();
            _app.UseRouting();
            _app.UseMiddleware<ApiKeyAuthMiddleware>();
            _app.MapControllers();

            Db(db =>
            {
                db.Database.EnsureCreated();
                db.Platforms.AddRange(PlatformDefinitions.PlatformDictionary[20].Clone(), PlatformDefinitions.PlatformDictionary[41].Clone());
                db.Collections.AddRange(new Collection { Id = 1, Name = "RP5 – Offline" }, new Collection { Id = 2, Name = "Other" });
                db.SaveChanges();
            });
            await _app.StartAsync();
            _http = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
        }

        [TearDown]
        public async Task TearDown()
        {
            _http.Dispose();
            await _app.DisposeAsync();
            Directory.Delete(_root, recursive: true);
        }

        private void Db(Action<RetroArrDbContext> act)
        {
            using var db = _app.Services.GetRequiredService<IDbContextFactory<RetroArrDbContext>>().CreateDbContext();
            act(db);
        }

        private string Put(string path, string content = "data")
        {
            var full = Path.Combine(_library, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
            return full;
        }

        private void AddGame(int id, string file, int collection = 1, string content = "data", int platformId = 20)
        {
            var path = Put(file, content);
            Db(db =>
            {
                db.Games.Add(new Game { Id = id, Title = "Game " + id, PlatformId = platformId, Path = path, ExecutablePath = path });
                db.CollectionGames.Add(new CollectionGame { CollectionId = collection, GameId = id });
                db.SaveChanges();
            });
        }

        private async Task<(HttpResponseMessage Response, JToken? Body)> Send(HttpMethod method, string url, object? body = null, string? token = null, string? key = null, Action<HttpRequestHeaders>? headers = null)
        {
            using var request = new HttpRequestMessage(method, url);
            if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (key != null) request.Headers.Add("X-Api-Key", key);
            headers?.Invoke(request.Headers);
            if (body != null) request.Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json");
            var response = await _http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            return (response, response.Content.Headers.ContentType?.MediaType == "application/json" && text.Length > 0 ? JToken.Parse(text) : null);
        }

        private async Task<JToken> Admin(HttpMethod method, string url, object? body = null, HttpStatusCode expected = HttpStatusCode.OK)
        {
            var (response, json) = await Send(method, "/api/v3/device" + url, body, key: _key);
            Assert.That(response.StatusCode, Is.EqualTo(expected), json?.ToString());
            return json ?? new JObject();
        }

        private async Task<int> AddDevice(string name = "Retroid Pocket 5", params int[] collections) =>
            (int)(await Admin(HttpMethod.Post, "", new { name, collectionIds = collections.Length > 0 ? collections : new[] { 1 } }))["id"]!;

        private async Task<string> Code(int device) => (string)(await Admin(HttpMethod.Post, $"/{device}/pairing-code"))["code"]!;

        private async Task<string> Pair(int device) =>
            (string)(await Send(HttpMethod.Post, "/api/v3/sync/v1/pair", new { code = await Code(device) })).Body!["token"]!;

        private async Task AssertRefused(string url, string? token, HttpStatusCode status, string code, HttpMethod? method = null, object? body = null)
        {
            var (response, json) = await Send(method ?? HttpMethod.Get, "/api/v3/sync/v1/" + url, body, token);
            Assert.That(response.StatusCode, Is.EqualTo(status), json?.ToString());
            Assert.That((string?)json?["code"], Is.EqualTo(code));
            Assert.That((string?)json["error"], Is.Not.Empty);
        }

        // As a device does it: again while checksums are missing
        private async Task<JToken> Manifest(string token, string query = "")
        {
            for (var i = 0; ; i++)
            {
                var (response, json) = await Send(HttpMethod.Get, "/api/v3/sync/v1/manifest" + query, token: token);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), json?.ToString());
                if (json!["items"]!.All(item => (string)item["state"]! != "hashing")) return json;
                Assert.That(i, Is.LessThan(200), "still hashing");
                await Task.Delay(20);
            }
        }

        private static string Sha(string content) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

        private static int[] Games(JToken manifest) => manifest["items"]!.Select(i => (int)i["gameId"]!).ToArray();

        [Test]
        public async Task A_code_pairs_one_device_once_and_nothing_secret_is_stored()
        {
            var device = await AddDevice();
            var answer = await Admin(HttpMethod.Post, $"/{device}/pairing-code");
            var code = (string)answer["code"]!;
            Assert.That(code, Does.Match("^[A-HJKMNP-Z2-9]{4}-[A-HJKMNP-Z2-9]{4}$"));
            Assert.That((DateTime)answer["expiresAt"]!, Is.EqualTo(DateTime.UtcNow.AddMinutes(10)).Within(TimeSpan.FromMinutes(1)));

            var (response, paired) = await Send(HttpMethod.Post, "/api/v3/sync/v1/pair", new { code = " " + code.ToLowerInvariant().Replace('-', ' ') });
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), paired?.ToString());
            Assert.That((int)paired!["apiVersion"]!, Is.EqualTo(1));
            Assert.That((int)paired["deviceId"]!, Is.EqualTo(device));
            Assert.That((string)paired["deviceName"]!, Is.EqualTo("Retroid Pocket 5"));
            Assert.That(response.Headers.CacheControl!.NoStore, Is.True);
            var token = (string)paired["token"]!;
            Assert.That(token, Has.Length.EqualTo(43));

            await AssertRefused("pair", null, HttpStatusCode.BadRequest, "invalid_code", HttpMethod.Post, new { code });
            await Manifest(token);

            var stored = string.Concat(Directory.GetFiles(_root, "test.db*").Select(f => Encoding.Latin1.GetString(File.ReadAllBytes(f))));
            Assert.That(stored, Does.Contain("Retroid Pocket 5"));
            Assert.That(stored, Does.Not.Contain(token).And.Not.Contain(code).And.Not.Contain(code.Replace("-", "")));
            var list = (await Admin(HttpMethod.Get, "")).ToString();
            Assert.That(list, Does.Not.Contain(token).And.Not.Contain(code));
            Assert.That(list, Does.Not.Contain("ash"));
        }

        [Test]
        public async Task An_expired_replaced_or_withdrawn_code_does_not_pair()
        {
            var device = await AddDevice();
            var first = await Code(device);
            var second = await Code(device);
            await AssertRefused("pair", null, HttpStatusCode.BadRequest, "invalid_code", HttpMethod.Post, new { code = first });

            Db(db => db.SyncDevices.ExecuteUpdate(s => s.SetProperty(d => d.PairingExpiresAt, DateTime.UtcNow.AddSeconds(-1))));
            await AssertRefused("pair", null, HttpStatusCode.BadRequest, "invalid_code", HttpMethod.Post, new { code = second });

            var third = await Code(device);
            await Admin(HttpMethod.Post, $"/{device}/revoke", expected: HttpStatusCode.NoContent);
            await AssertRefused("pair", null, HttpStatusCode.BadRequest, "invalid_code", HttpMethod.Post, new { code = third });
            await AssertRefused("pair", null, HttpStatusCode.BadRequest, "invalid_code", HttpMethod.Post, new { });
            Assert.That((await Admin(HttpMethod.Get, ""))[0]!["paired"]!.Value<bool>(), Is.False);
        }

        [Test]
        public async Task Of_many_devices_with_the_same_code_one_gets_in()
        {
            var code = await Code(await AddDevice());
            var answers = await Task.WhenAll(Enumerable.Range(0, PairingAttempts.PerAddress - 1).Select(_ => Send(HttpMethod.Post, "/api/v3/sync/v1/pair", new { code })));
            Assert.That(answers.Count(a => a.Response.StatusCode == HttpStatusCode.OK), Is.EqualTo(1));
            Assert.That(answers.Count(a => (string?)a.Body?["code"] == "invalid_code"), Is.EqualTo(PairingAttempts.PerAddress - 2));
        }

        [Test]
        public async Task Guessing_codes_is_stopped()
        {
            var code = await Code(await AddDevice());
            for (var i = 0; i < PairingAttempts.PerAddress; i++)
                await AssertRefused("pair", null, HttpStatusCode.BadRequest, "invalid_code", HttpMethod.Post, new { code = "AAAA-AAAA" });
            var (response, json) = await Send(HttpMethod.Post, "/api/v3/sync/v1/pair", new { code });
            Assert.That((int)response.StatusCode, Is.EqualTo(429));
            Assert.That((string?)json!["code"], Is.EqualTo("too_many_attempts"));
            Assert.That(response.Headers.RetryAfter!.Delta, Is.GreaterThan(TimeSpan.Zero).And.LessThanOrEqualTo(TimeSpan.FromMinutes(5)));
        }

        [Test]
        public void Guessing_from_many_addresses_is_stopped()
        {
            using var attempts = new PairingAttempts();
            for (var i = 0; i < PairingAttempts.InAll; i++) Assert.That(attempts.Take(new IPAddress(i)), Is.Null);
            Assert.That(attempts.Take(IPAddress.Loopback), Is.Not.Null);
        }

        [Test]
        public void The_addresses_of_one_IPv6_client_count_as_one()
        {
            using var attempts = new PairingAttempts();
            for (var i = 0; i < PairingAttempts.PerAddress; i++) Assert.That(attempts.Take(IPAddress.Parse($"2001:db8:1:2:{i}::1")), Is.Null);
            Assert.That(attempts.Take(IPAddress.Parse("2001:db8:1:2::9")), Is.Not.Null);
            Assert.That(attempts.Take(IPAddress.Parse("2001:db8:1:3::9")), Is.Null);
            // IPv4 clients of a socket for both don't share one count
            for (var i = 0; i < PairingAttempts.PerAddress; i++) Assert.That(attempts.Take(IPAddress.Parse("::ffff:192.0.2.1")), Is.Null);
            Assert.That(attempts.Take(IPAddress.Parse("192.0.2.1")), Is.Not.Null);
            Assert.That(attempts.Take(IPAddress.Parse("::ffff:192.0.2.2")), Is.Null);
        }

        [Test]
        public async Task A_large_pairing_request_is_not_read()
        {
            var (response, _) = await Send(HttpMethod.Post, "/api/v3/sync/v1/pair", new { code = new string('A', 5000) });
            Assert.That((int)response.StatusCode, Is.EqualTo(413));
        }

        [Test]
        public async Task While_the_library_moves_to_another_database_devices_stay_as_they_are()
        {
            AddGame(1, "a.bin");
            var device = await AddDevice();
            var token = await Pair(device);
            var code = await Code(device);
            _app.Services.GetRequiredService<MediaScannerService>().SetScanHold("moved");
            await AssertRefused("pair", null, HttpStatusCode.ServiceUnavailable, "server_busy", HttpMethod.Post, new { code });
            await Admin(HttpMethod.Post, "", new { name = "x" }, HttpStatusCode.Conflict);
            await Admin(HttpMethod.Put, $"/{device}", new { collectionIds = Array.Empty<int>() }, HttpStatusCode.Conflict);
            await Admin(HttpMethod.Post, $"/{device}/pairing-code", expected: HttpStatusCode.Conflict);
            var refused = await Admin(HttpMethod.Post, $"/{device}/revoke", expected: HttpStatusCode.Conflict);
            Assert.That((string?)refused["message"], Is.Not.Empty);
            await Admin(HttpMethod.Delete, $"/{device}", expected: HttpStatusCode.Conflict);
            foreach (var url in new[] { "/api/v3/collection/1/games/1", "/api/v3/collection/1" })
                Assert.That((await Send(HttpMethod.Delete, url, key: _key)).Response.StatusCode, Is.EqualTo(HttpStatusCode.Conflict), url);
            Assert.That(Games(await Manifest(token)), Is.EqualTo(new[] { 1 }));
        }

        [Test]
        public async Task Pairing_again_replaces_the_access_and_revoking_ends_it()
        {
            AddGame(1, "psx/Game.chd");
            var device = await AddDevice();
            var old = await Pair(device);
            var file = (string)(await Manifest(old))["items"]![0]!["files"]![0]!["id"]!;

            var code = await Code(device);
            await Manifest(old); // still in until the code is used
            var token = (string)(await Send(HttpMethod.Post, "/api/v3/sync/v1/pair", new { code })).Body!["token"]!;
            await AssertRefused("manifest", old, HttpStatusCode.Unauthorized, "device_unauthorized");
            await Manifest(token);

            await Admin(HttpMethod.Post, $"/{device}/revoke", expected: HttpStatusCode.NoContent);
            await AssertRefused("manifest", token, HttpStatusCode.Unauthorized, "device_unauthorized");
            await AssertRefused("files/" + file, token, HttpStatusCode.Unauthorized, "device_unauthorized");
            await AssertRefused("bios", token, HttpStatusCode.Unauthorized, "device_unauthorized");

            token = await Pair(device);
            await Admin(HttpMethod.Delete, $"/{device}", expected: HttpStatusCode.NoContent);
            await AssertRefused("manifest", token, HttpStatusCode.Unauthorized, "device_unauthorized");
        }

        [Test]
        public async Task The_token_and_the_API_key_open_only_their_own_side()
        {
            var token = await Pair(await AddDevice());
            foreach (var url in new[] { "/api/v3/device", "/api/v3/collection", "/api/v3/game", "/api/v3/emulator/bios", "/api/v3/system/status" })
                Assert.That((await Send(HttpMethod.Get, url, token: token)).Response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), url);
            Assert.That((await Send(HttpMethod.Get, "/api/v3/device")).Response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

            await AssertRefused("manifest", null, HttpStatusCode.Unauthorized, "device_unauthorized");
            await AssertRefused("manifest", _key, HttpStatusCode.Unauthorized, "device_unauthorized");
            await AssertRefused("manifest?apiKey=" + _key, null, HttpStatusCode.Unauthorized, "device_unauthorized");
            await AssertRefused("manifest?access_token=" + token, null, HttpStatusCode.Unauthorized, "device_unauthorized");
            Assert.That((await Send(HttpMethod.Get, "/api/v3/sync/v1/manifest", key: _key)).Response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        }

        [Test]
        public async Task Each_device_only_gets_the_games_of_its_collections()
        {
            AddGame(1, "psx/One.chd", collection: 1);
            AddGame(2, "psx/Two.chd", collection: 2);
            var first = await Pair(await AddDevice("First", 1));
            var second = await Pair(await AddDevice("Second", 2));

            var ofFirst = await Manifest(first);
            var ofSecond = await Manifest(second);
            Assert.That(Games(ofFirst), Is.EqualTo(new[] { 1 }));
            Assert.That(Games(ofSecond), Is.EqualTo(new[] { 2 }));
            Assert.That((string)ofFirst["collections"]![0]!["name"]!, Is.EqualTo("RP5 – Offline"));

            var file = (string)ofFirst["items"]![0]!["files"]![0]!["id"]!;
            Assert.That((await Send(HttpMethod.Get, "/api/v3/sync/v1/files/" + file, token: first)).Response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            await AssertRefused("files/" + file, second, HttpStatusCode.NotFound, "file_not_found");
            foreach (var id in new[] { "1", "1-", "-1", "x-y", "1-" + new string('0', 32), "..%2F..%2Fconfig%2Fapikey.json", "99999999999-a" })
                await AssertRefused("files/" + id, first, HttpStatusCode.NotFound, "file_not_found");
        }

        [Test]
        public async Task What_is_withdrawn_after_the_manifest_is_not_sent()
        {
            AddGame(1, "psx/One.chd");
            AddGame(2, "psx/Two.chd");
            var device = await AddDevice();
            var token = await Pair(device);
            var files = (await Manifest(token))["items"]!.Select(i => (string)i["files"]![0]!["id"]!).ToArray();

            Db(db => db.CollectionGames.Where(cg => cg.GameId == 1).ExecuteDelete());
            await AssertRefused("files/" + files[0], token, HttpStatusCode.NotFound, "file_not_found");
            Assert.That((await Send(HttpMethod.Get, "/api/v3/sync/v1/files/" + files[1], token: token)).Response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            await Admin(HttpMethod.Put, $"/{device}", new { collectionIds = new[] { 2 } });
            await AssertRefused("files/" + files[1], token, HttpStatusCode.NotFound, "file_not_found");
            Assert.That(Games(await Manifest(token)), Is.Empty);

            await Admin(HttpMethod.Put, $"/{device}", new { collectionIds = new[] { 1, 2 } });
            Assert.That(Games(await Manifest(token)), Is.EqualTo(new[] { 2 }));
            Db(db => db.Collections.Where(c => c.Id == 1).ExecuteDelete());
            Assert.That(Games(await Manifest(token)), Is.Empty);
        }

        [Test]
        public async Task The_manifest_describes_the_set_without_a_path_of_the_server()
        {
            Put("psx/Final Fantasy VII/Disc 1/a.bin", "track one");
            AddGame(12, "psx/Final Fantasy VII/Final Fantasy VII.m3u", content: "Disc 1/a.cue\n");
            Put("psx/Final Fantasy VII/Disc 1/a.cue", "FILE \"a.bin\" BINARY\n");
            Db(db => { db.CollectionGames.Add(new CollectionGame { CollectionId = 2, GameId = 12 }); db.SaveChanges(); });
            var token = await Pair(await AddDevice("RP5", 1, 2));

            var (_, first) = await Send(HttpMethod.Get, "/api/v3/sync/v1/manifest", token: token);
            Assert.That((string)first!["items"]![0]!["state"]!, Is.EqualTo("hashing"));
            Assert.That(first["items"]![0]!["version"], Is.Null);

            var manifest = await Manifest(token);
            Assert.That((string)manifest["revision"]!, Is.EqualTo((string)first["revision"]!));
            var item = manifest["items"]!.Single();
            Assert.That((string)item["setId"]!, Is.EqualTo("12-main"));
            Assert.That((string)item["state"]!, Is.EqualTo("ready"));
            Assert.That((string)item["type"]!, Is.EqualTo("playlist"));
            Assert.That((string)item["entryPoint"]!, Is.EqualTo("Final Fantasy VII/Final Fantasy VII.m3u"));
            Assert.That(item["collectionIds"]!.Values<int>(), Is.EqualTo(new[] { 1, 2 }));
            Assert.That((string)item["platform"]!["folder"]!, Is.EqualTo("psx"));
            Assert.That(item["platform"]!["folderNames"]!.Values<string>(), Does.Contain("ps1"));
            Assert.That((string)item["version"]!, Has.Length.EqualTo(64));
            Assert.That(item["files"]!.Select(f => (string)f["path"]!), Is.EqualTo(new[] { "Final Fantasy VII/Disc 1/a.bin", "Final Fantasy VII/Disc 1/a.cue", "Final Fantasy VII/Final Fantasy VII.m3u" }));
            Assert.That((string)item["files"]![0]!["sha256"]!, Is.EqualTo(Sha("track one")));
            Assert.That((long)item["size"]!, Is.EqualTo(item["files"]!.Sum(f => (long)f["size"]!)));
            Assert.That(item["problems"], Is.Null);
            Assert.That(manifest.ToString(), Does.Not.Contain(_root).And.Not.Contain("library"));
        }

        [Test]
        public async Task Pages_belong_together_and_a_change_between_them_shows()
        {
            for (var i = 1; i <= 3; i++) AddGame(i, $"psx/{i}.chd");
            var token = await Pair(await AddDevice());

            var seen = new List<int>();
            string? cursor = null;
            do
            {
                var page = await Manifest(token, "?limit=2" + (cursor == null ? "" : "&cursor=" + cursor));
                Assert.That((int)page["total"]!, Is.EqualTo(3));
                seen.AddRange(Games(page));
                cursor = (string?)page["nextCursor"];
            } while (cursor != null);
            Assert.That(seen, Is.EqualTo(new[] { 1, 2, 3 }));

            cursor = (string)(await Manifest(token, "?limit=2"))["nextCursor"]!;
            Db(db => db.Games.Where(g => g.Id == 3).ExecuteUpdate(s => s.SetProperty(g => g.Title, "Renamed")));
            await AssertRefused("manifest?limit=2&cursor=" + cursor, token, HttpStatusCode.Conflict, "manifest_changed");

            foreach (var bad in new[] { "x", "x.y", "a.b.c", "." })
                await AssertRefused("manifest?cursor=" + bad, token, HttpStatusCode.BadRequest, "invalid_cursor");
            foreach (var bad in new[] { "limit=0", "limit=201", "limit=x", "gameIds=1,x", "gameIds=0", "gameIds=" + string.Join(',', Enumerable.Range(1, 201)) })
                await AssertRefused("manifest?" + bad, token, HttpStatusCode.BadRequest, "invalid_request");
        }

        [Test]
        public async Task Chosen_games_come_on_their_own()
        {
            for (var i = 1; i <= 3; i++) AddGame(i, $"psx/{i}.chd", collection: i == 2 ? 2 : 1);
            var token = await Pair(await AddDevice());
            var chosen = await Manifest(token, "?gameIds=3,2,99");
            Assert.That(Games(chosen), Is.EqualTo(new[] { 3 })); // 2 is not assigned
            Assert.That(chosen["nextCursor"], Is.Null);
            Assert.That((int)chosen["total"]!, Is.EqualTo(1));
        }

        [Test]
        public async Task A_transfer_goes_on_where_it_stopped()
        {
            const string content = "0123456789";
            AddGame(1, "psx/Game.chd", content: content);
            var token = await Pair(await AddDevice());
            var url = "/api/v3/sync/v1/files/" + (string)(await Manifest(token))["items"]![0]!["files"]![0]!["id"]!;
            var etag = $"\"{Sha(content)}\"";

            async Task<HttpResponseMessage> Get(string? range = null, string? ifRange = null)
            {
                var (response, _) = await Send(HttpMethod.Get, url, token: token, headers: h =>
                {
                    if (range != null) h.TryAddWithoutValidation("Range", range);
                    if (ifRange != null) h.TryAddWithoutValidation("If-Range", ifRange);
                });
                return response;
            }

            var whole = await Get();
            Assert.That(whole.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await whole.Content.ReadAsStringAsync(), Is.EqualTo(content));
            Assert.That(whole.Content.Headers.ContentLength, Is.EqualTo(10));
            Assert.That(whole.Headers.ETag!.ToString(), Is.EqualTo(etag));
            Assert.That(whole.Headers.AcceptRanges, Is.EqualTo(new[] { "bytes" }));
            Assert.That(whole.Headers.CacheControl!.ToString(), Is.EqualTo("no-store, no-transform"));

            var rest = await Get("bytes=4-", etag);
            Assert.That(rest.StatusCode, Is.EqualTo(HttpStatusCode.PartialContent));
            Assert.That(await rest.Content.ReadAsStringAsync(), Is.EqualTo("456789"));
            Assert.That(rest.Content.Headers.ContentRange!.ToString(), Is.EqualTo("bytes 4-9/10"));
            Assert.That(rest.Headers.ETag!.ToString(), Is.EqualTo(etag));

            // Part of another version: the whole file, never bytes that don't fit
            var other = await Get("bytes=4-", $"\"{Sha("other")}\"");
            Assert.That(other.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await other.Content.ReadAsStringAsync(), Is.EqualTo(content));

            var beyond = await Get("bytes=10-", etag);
            Assert.That(beyond.StatusCode, Is.EqualTo(HttpStatusCode.RequestedRangeNotSatisfiable));
            Assert.That(beyond.Content.Headers.ContentRange!.ToString(), Is.EqualTo("bytes */10"));
        }

        [Test]
        public async Task A_file_that_changed_is_not_sent_under_its_old_checksum()
        {
            AddGame(1, "psx/Game.chd", content: "before");
            var token = await Pair(await AddDevice());
            var before = (await Manifest(token))["items"]![0]!;
            var file = "files/" + (string)before["files"]![0]!["id"]!;

            Put("psx/Game.chd", "behind");
            await AssertRefused(file, token, HttpStatusCode.Conflict, "file_not_ready");
            var after = (await Manifest(token))["items"]![0]!;
            Assert.That((string)after["files"]![0]!["id"]!, Is.EqualTo((string)before["files"]![0]!["id"]!));
            Assert.That((string)after["files"]![0]!["sha256"]!, Is.EqualTo(Sha("behind")));
            Assert.That((string)after["version"]!, Is.Not.EqualTo((string)before["version"]!));

            File.Delete(Path.Combine(_library, "psx", "Game.chd"));
            await AssertRefused(file, token, HttpStatusCode.NotFound, "file_not_found");
            Assert.That((string)(await Manifest(token))["items"]![0]!["state"]!, Is.EqualTo("missing"));
        }

        [Test]
        public async Task A_set_with_a_problem_is_shown_and_not_sent()
        {
            Put("psx/a.bin");
            AddGame(1, "psx/Game.cue", content: "FILE \"a.bin\" BINARY\n");
            var token = await Pair(await AddDevice());
            var file = "files/" + (string)(await Manifest(token))["items"]![0]!["files"]![1]!["id"]!;
            Assert.That((await Send(HttpMethod.Get, "/api/v3/sync/v1/" + file, token: token)).Response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            File.Delete(Path.Combine(_library, "psx", "a.bin"));
            await AssertRefused(file, token, HttpStatusCode.Conflict, "file_not_ready");
            var item = (await Manifest(token))["items"]![0]!;
            Assert.That((string)item["state"]!, Is.EqualTo("incomplete"));
            Assert.That((string)item["problems"]![0]!["code"]!, Is.EqualTo("missing_file"));
            Assert.That((string)item["problems"]![0]!["file"]!, Is.EqualTo("a.bin"));
        }

        [Test]
        public async Task A_BIOS_file_is_only_there_after_it_was_released()
        {
            File.WriteAllText(Path.Combine(_root, "config", "bios", "SCPH5501.BIN"), "bios");
            File.WriteAllText(Path.Combine(_root, "config", "bios", "scph5500.bin"), "other");
            var device = await AddDevice();
            var token = await Pair(device);
            var stranger = await Pair(await AddDevice("Other"));
            async Task<JToken> Bios(string t) => (await Send(HttpMethod.Get, "/api/v3/sync/v1/bios", token: t)).Body!["files"]!;
            Assert.That(await Bios(token), Is.Empty);

            await Admin(HttpMethod.Put, $"/{device}", new { biosFiles = new[] { "apikey.json" } }, HttpStatusCode.BadRequest);
            var saved = await Admin(HttpMethod.Put, $"/{device}", new { biosFiles = new[] { "SCPH5501.bin", "gba_bios.bin" } });
            Assert.That(saved["biosFiles"]!.Values<string>(), Is.EqualTo(new[] { "gba_bios.bin", "scph5501.bin" }));

            var file = (await Bios(token)).Single(); // the other one is not in the folder
            Assert.That((string)file["name"]!, Is.EqualTo("scph5501.bin"));
            Assert.That((string)file["sha256"]!, Is.EqualTo(Sha("bios")));
            var (response, _) = await Send(HttpMethod.Get, "/api/v3/sync/v1/bios/" + (string)file["id"]!, token: token);
            Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("bios"));
            Assert.That(response.Headers.ETag!.ToString(), Is.EqualTo($"\"{Sha("bios")}\""));

            Assert.That(await Bios(stranger), Is.Empty);
            await AssertRefused("bios/" + (string)file["id"]!, stranger, HttpStatusCode.NotFound, "file_not_found");
            await AssertRefused("bios/scph5500.bin", token, HttpStatusCode.NotFound, "file_not_found");

            await Admin(HttpMethod.Put, $"/{device}", new { biosFiles = Array.Empty<string>() });
            await AssertRefused("bios/" + (string)file["id"]!, token, HttpStatusCode.NotFound, "file_not_found");
        }

        [Test]
        public async Task The_administration_shows_only_what_the_server_knows()
        {
            var device = await AddDevice("  RP5  ", 1);
            var view = (await Admin(HttpMethod.Get, ""))[0]!;
            Assert.That((string)view["name"]!, Is.EqualTo("RP5"));
            Assert.That((bool)view["paired"]!, Is.False);
            Assert.That(view["lastSeenAt"], Is.Null);
            Assert.That(view["pairingExpiresAt"], Is.Null);
            await Code(device);
            Assert.That((await Admin(HttpMethod.Get, ""))[0]!["pairingExpiresAt"], Is.Not.Null);

            await Pair(device);
            view = (await Admin(HttpMethod.Get, ""))[0]!;
            Assert.That((bool)view["paired"]!, Is.True);
            Assert.That((DateTime)view["lastSeenAt"]!, Is.EqualTo(DateTime.UtcNow).Within(TimeSpan.FromMinutes(1)));
            Assert.That(view["pairingExpiresAt"], Is.Null);

            // What a request leaves out stays
            view = await Admin(HttpMethod.Put, $"/{device}", new { name = "Pocket" });
            Assert.That((string)view["name"]!, Is.EqualTo("Pocket"));
            Assert.That(view["collectionIds"]!.Values<int>(), Is.EqualTo(new[] { 1 }));
            await Admin(HttpMethod.Post, "", new { name = " " }, HttpStatusCode.BadRequest);
            await Admin(HttpMethod.Post, "", new { name = new string('x', 101) }, HttpStatusCode.BadRequest);
            await Admin(HttpMethod.Post, "", new { name = "x", collectionIds = new[] { 77 } }, HttpStatusCode.BadRequest);
            foreach (var url in new[] { "/99/pairing-code", "/99/revoke" }) await Admin(HttpMethod.Post, url, expected: HttpStatusCode.NotFound);
            Assert.That((await Admin(HttpMethod.Get, "")).Count(), Is.EqualTo(1));
        }

        [Test]
        public async Task The_last_contact_is_noted()
        {
            var token = await Pair(await AddDevice());
            Db(db => db.SyncDevices.ExecuteUpdate(s => s.SetProperty(d => d.LastSeenAt, DateTime.UtcNow.AddDays(-1))));
            await AssertRefused("manifest", "wrong", HttpStatusCode.Unauthorized, "device_unauthorized");
            Db(db => Assert.That(db.SyncDevices.Single().LastSeenAt, Is.LessThan(DateTime.UtcNow.AddHours(-1))));
            await Manifest(token);
            Db(db => Assert.That(db.SyncDevices.Single().LastSeenAt, Is.GreaterThan(DateTime.UtcNow.AddMinutes(-1))));
        }

        [Test]
        public async Task A_contact_that_cannot_be_noted_does_not_refuse_the_request()
        {
            var token = await Pair(await AddDevice());
            Db(db => db.SyncDevices.ExecuteUpdate(s => s.SetProperty(d => d.LastSeenAt, DateTime.UtcNow.AddDays(-1))));
            using var db = _app.Services.GetRequiredService<IDbContextFactory<RetroArrDbContext>>().CreateDbContext();
            using var writing = db.Database.BeginTransaction();
            db.Collections.ExecuteUpdate(s => s.SetProperty(c => c.SortOrder, 1));
            var asked = System.Diagnostics.Stopwatch.StartNew();
            await Manifest(token);
            Assert.That(asked.Elapsed, Is.LessThan(TimeSpan.FromSeconds(15)));
        }

        [Test]
        public async Task An_access_withdrawn_while_pairing_is_refused()
        {
            var code = await Code(await AddDevice());
            Db(db => db.Database.ExecuteSqlRaw("CREATE TRIGGER revoked AFTER UPDATE OF TokenHash ON SyncDevices WHEN NEW.TokenHash IS NOT NULL BEGIN UPDATE SyncDevices SET TokenHash = NULL WHERE Id = NEW.Id; END"));
            await AssertRefused("pair", null, HttpStatusCode.BadRequest, "invalid_code", HttpMethod.Post, new { code });
        }

        [Test]
        public async Task Two_changes_at_the_same_moment_are_a_conflict()
        {
            var device = await AddDevice();
            // The other request was first with the same row
            Db(db => db.Database.ExecuteSqlRaw("CREATE TRIGGER first BEFORE INSERT ON SyncDeviceCollections BEGIN INSERT INTO SyncDeviceCollections (DeviceId, CollectionId) VALUES (NEW.DeviceId, NEW.CollectionId); END"));
            var refused = await Admin(HttpMethod.Put, $"/{device}", new { collectionIds = new[] { 1, 2 } }, HttpStatusCode.Conflict);
            Assert.That((string?)refused["message"], Is.Not.Empty);
            await Admin(HttpMethod.Post, "", new { name = "x", collectionIds = new[] { 1 } }, HttpStatusCode.Conflict);
        }
    }
}
