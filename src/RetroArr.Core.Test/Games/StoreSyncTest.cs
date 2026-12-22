using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using RetroArr.Api.V3.Settings;
using RetroArr.Api.V3.Steam;
using RetroArr.Core.Configuration;
using RetroArr.Core.Data;
using RetroArr.Core.Games;
using RetroArr.Core.Test.Gog;

namespace RetroArr.Core.Test.Games
{
    // Steam/GOG account syncs and the disconnect that removes what they added
    [TestFixture]
    public class StoreSyncTest
    {
        private const int Pc = PlatformDefinitions.PcPlatformId;
        private const int Ps2 = 21;
        private const int Steam = PlatformDefinitions.SteamPlatformId;
        private const int Gog = PlatformDefinitions.GogPlatformId;

        private sealed class DbFactory : IDbContextFactory<RetroArrDbContext>
        {
            private readonly DbContextOptions<RetroArrDbContext> _options;
            private readonly Task _gate;
            public DbFactory(DbContextOptions<RetroArrDbContext> options, Task? gate = null)
            {
                _options = options;
                _gate = gate ?? Task.CompletedTask;
            }
            public RetroArrDbContext CreateDbContext() => new RetroArrDbContext(_options);
            public async Task<RetroArrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
            {
                await _gate;
                return CreateDbContext();
            }
        }

        private SqliteConnection _connection = null!;
        private DbContextOptions<RetroArrDbContext> _db = null!;

        [SetUp]
        public void SetUp()
        {
            _connection = new SqliteConnection("DataSource=:memory:");
            _connection.Open();
            _db = new DbContextOptionsBuilder<RetroArrDbContext>().UseSqlite(_connection).Options;
            using var ctx = new RetroArrDbContext(_db);
            ctx.Database.EnsureCreated();
            ctx.Platforms.AddRange(
                new Platform { Id = Pc, Name = "PC", Slug = "pc", FolderName = "windows" },
                new Platform { Id = Ps2, Name = "PlayStation 2", Slug = "ps2", FolderName = "ps2" },
                new Platform { Id = Steam, Name = "Steam", Slug = "steam", FolderName = "steam" },
                new Platform { Id = Gog, Name = "GOG Galaxy", Slug = "gog", FolderName = "gog" });
            ctx.SaveChanges();
        }

        [TearDown]
        public void TearDown() => _connection.Dispose();

        private void Add(params Game[] games)
        {
            using var ctx = new RetroArrDbContext(_db);
            ctx.Games.AddRange(games);
            ctx.SaveChanges();
        }

        [Test]
        public void PlatformIds_AreTheStorePlatforms()
        {
            Assert.That(PlatformDefinitions.PlatformDictionary[Steam].Slug, Is.EqualTo("steam"));
            Assert.That(PlatformDefinitions.PlatformDictionary[Gog].Slug, Is.EqualTo("gog"));
            Assert.That(PlatformDefinitions.PlatformDictionary[Pc].Slug, Is.EqualTo("pc"));
        }

        [Test]
        public void SteamMatcher_LinksAnAppIdAnywhere_AndATitleOnlyOnTheSteamOrPcPlatform()
        {
            var ps2Doom = new GameListDto { Id = 1, Title = "Doom", PlatformId = Ps2 };
            var portal = new GameListDto { Id = 2, Title = "Portal", PlatformId = Steam };
            var halfLife = new GameListDto { Id = 3, Title = "Half-Life", PlatformId = Pc, SteamId = 70 };
            var pcPortal2 = new GameListDto { Id = 4, Title = "Portal 2", PlatformId = Pc };
            var find = SettingsController.SteamMatcher(new[] { ps2Doom, portal, halfLife, pcPortal2 });

            Assert.That(find(2280, "DOOM"), Is.Null, "a same-named game on another platform is another game");
            Assert.That(find(400, "portal"), Is.SameAs(portal));
            Assert.That(find(620, "Portal 2"), Is.SameAs(pcPortal2), "a local PC game is the owned Steam app");
            Assert.That(find(70, "Half-Life"), Is.SameAs(halfLife));
            Assert.That(find(70, null), Is.SameAs(halfLife));
            Assert.That(find(1, null), Is.Null);
        }

        // GOG's token, library and details, as POST gog/sync asks for them
        private sealed class FakeGog : HttpMessageHandler
        {
            private readonly string _library;
            public FakeGog(params (long Id, string Title)[] owned) =>
                _library = JsonSerializer.Serialize(new { totalPages = 1, products = owned.Select(o => new { id = o.Id, title = o.Title, isGame = true }) });

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(request.RequestUri!.AbsolutePath switch
                {
                    "/token" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"a\",\"expires_in\":3600}") },
                    "/account/getFilteredProducts" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_library) },
                    _ => new HttpResponseMessage(HttpStatusCode.NotFound)
                });
        }

        private async Task<(int Added, int Skipped)> SyncGog(params (long Id, string Title)[] owned)
        {
            var root = Path.Combine(Path.GetTempPath(), "retroarr_gogsync_" + Path.GetRandomFileName());
            Directory.CreateDirectory(Path.Combine(root, "config"));
            try
            {
                var config = new ConfigurationService(root);
                config.SaveGogSettings(new GogSettings { RefreshToken = "refresh" });
                using var ctx = new RetroArrDbContext(_db);
                var result = await new FakeGogController(config, ctx, new SqliteGameRepository(new DbFactory(_db)), new FakeGog(owned)).SyncLibrary();
                Assert.That(result, Is.InstanceOf<OkObjectResult>(), (result as ObjectResult)?.Value?.ToString());
                var body = JObject.FromObject(((OkObjectResult)result).Value!);
                return ((int)body["added"]!, (int)body["skipped"]!);
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        private Game[] Games()
        {
            using var ctx = new RetroArrDbContext(_db);
            return ctx.Games.AsNoTracking().OrderBy(g => g.Id).ToArray();
        }

        [Test]
        public async Task GogSync_LinksAGogIdAnywhere_AndATitleOnlyOnTheGogPlatform()
        {
            Add(new Game { Id = 1, Title = "Doom", PlatformId = Ps2 },
                new Game { Id = 2, Title = "The Witcher", PlatformId = Gog },
                new Game { Id = 3, Title = "Quake", PlatformId = Gog, Monitored = true },
                new Game { Id = 4, Title = "QUAKE", PlatformId = Gog, Region = "EU" },
                new Game { Id = 5, Title = "The Witcher", PlatformId = Ps2, GogId = "1207658924" });

            var (added, skipped) = await SyncGog((1207658753, "DOOM"), (1207659189, "quake"), (1207658924, "The Witcher"));

            Assert.That((added, skipped), Is.EqualTo((1, 2)));
            var games = Games();
            Assert.That(games.Select(g => (g.Id, g.PlatformId, g.GogId)), Is.EqualTo(new[]
            {
                (1, Ps2, (string?)null), // a same-named game on another platform is another game
                (2, Gog, null),          // the GOG id wins over a title
                (3, Gog, "1207659189"),  // the first row by id, whatever the case
                (4, Gog, null),
                (5, Ps2, "1207658924"),
                (6, Gog, "1207658753")
            }));
            Assert.That((games[2].Title, games[2].Monitored, games[2].IsExternal), Is.EqualTo(("Quake", true, true)));
            Assert.That((games[5].Title, games[5].Monitored, games[5].IsExternal, games[5].Status), Is.EqualTo(("DOOM", false, true, GameStatus.Released)));

            Assert.That(await SyncGog((1207658753, "DOOM"), (1207659189, "quake"), (1207658924, "The Witcher")), Is.EqualTo((0, 3)));
        }

        [Test]
        public async Task GogSync_AGameWithFiles_StaysALibraryGame()
        {
            Add(new Game { Id = 1, Title = "Quake", PlatformId = Gog, Path = "/library/gog/Quake", Status = GameStatus.Downloaded });

            await SyncGog((1207659189, "Quake"));

            var game = Games().Single();
            Assert.That((game.GogId, game.IsExternal, game.Path, game.Status), Is.EqualTo(("1207659189", false, "/library/gog/Quake", GameStatus.Downloaded)));
        }

        [Test]
        public async Task GogSync_TwoOwnedProductsWithOneTitle_AreOneRow()
        {
            Assert.That(await SyncGog((1, "Flashback"), (2, "FLASHBACK")), Is.EqualTo((1, 1)));
            Assert.That(Games().Single().GogId, Is.EqualTo("2"));
        }

        [Test]
        public async Task GetSteamRowsAsync_ReadsTheLinkedAndTheSteamAndPcPlatformRows()
        {
            Add(new Game { Id = 1, Title = "Doom", PlatformId = Ps2, SteamId = 2280 },
                new Game { Id = 2, Title = "Portal", PlatformId = Steam, ProtonDbTier = "gold" },
                new Game { Id = 3, Title = "Chrono Trigger", PlatformId = Ps2 },
                new Game { Id = 4, Title = "Portal 2", PlatformId = Pc });

            var rows = await new SqliteGameRepository(new DbFactory(_db)).GetSteamRowsAsync();

            Assert.That(rows.Select(r => (r.Id, r.Title, r.PlatformId, r.SteamId, r.ProtonDbTier)), Is.EqualTo(new[]
            {
                (1, "Doom", Ps2, (int?)2280, (string?)null),
                (2, "Portal", Steam, (int?)null, (string?)"gold"),
                (4, "Portal 2", Pc, (int?)null, (string?)null)
            }));
        }

        [Test]
        public async Task Disconnect_RemovesOnlyTheStorePlatformsGames()
        {
            // The old Steam sync linked a same-named game on any platform by title, so a PS2 "Doom" carried an AppID
            Add(new Game { Id = 1, Title = "Doom", PlatformId = Ps2, SteamId = 2280, GogId = "1207658753" },
                new Game { Id = 2, Title = "Doom", PlatformId = Steam, SteamId = 2280 },
                new Game { Id = 3, Title = "Portal", PlatformId = Steam },
                new Game { Id = 4, Title = "Doom", PlatformId = Gog, GogId = "1207658753" },
                new Game { Id = 5, Title = "Portal 2", PlatformId = Pc, SteamId = 620 });
            using (var ctx = new RetroArrDbContext(_db))
            {
                ctx.GameFiles.Add(new GameFile { GameId = 2, RelativePath = "doom.exe" });
                ctx.SaveChanges();
            }
            var repo = new SqliteGameRepository(new DbFactory(_db));

            Assert.That(await repo.DeleteSteamGamesAsync(), Is.EqualTo(1));
            Assert.That(await repo.DeleteGogGamesAsync(), Is.EqualTo(1));

            using var check = new RetroArrDbContext(_db);
            Assert.That(check.Games.Select(g => g.Id).OrderBy(id => id), Is.EqualTo(new[] { 1, 3, 5 }));
            Assert.That(check.GameFiles.Count(), Is.EqualTo(0));
        }

        [Test]
        public async Task ProtonDbRefresh_ASecondClickWhileTheFirstLoads_IsRefused()
        {
            var gate = new TaskCompletionSource();
            var repo = new SqliteGameRepository(new DbFactory(_db, gate.Task));

            var first = new ProtonDbController(repo).RefreshAll();
            var second = new ProtonDbController(repo).RefreshAll();
            try
            {
                Assert.That(second.IsCompleted, Is.True, "the second run must not wait for the first one's load");
                Assert.That(await second, Is.InstanceOf<ConflictObjectResult>());
            }
            finally
            {
                gate.SetResult();
                await Task.WhenAll(first, second);
            }

            // No game has an AppID, so the first run ends at once and frees the flag
            Assert.That(await first, Is.InstanceOf<OkObjectResult>());
            var again = await new ProtonDbController(new SqliteGameRepository(new DbFactory(_db))).RefreshAll();
            Assert.That(again, Is.InstanceOf<OkObjectResult>());
        }
    }
}
