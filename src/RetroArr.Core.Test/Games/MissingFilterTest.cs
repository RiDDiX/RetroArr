using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using RetroArr.Core.Data;
using RetroArr.Core.Games;

namespace RetroArr.Core.Test.Games
{
    // Issue #19: the Missing toggle lists every game without content on disk, not only those whose files went away
    [TestFixture]
    public class MissingFilterTest
    {
        private sealed class DbFactory : IDbContextFactory<RetroArrDbContext>
        {
            private readonly DbContextOptions<RetroArrDbContext> _options;
            public DbFactory(DbContextOptions<RetroArrDbContext> options) => _options = options;
            public RetroArrDbContext CreateDbContext() => new(_options);
            public Task<RetroArrDbContext> CreateDbContextAsync(CancellationToken ct = default) => Task.FromResult(CreateDbContext());
        }

        private SqliteConnection _connection = null!;
        private SqliteGameRepository _repo = null!;

        [SetUp]
        public void SetUp()
        {
            _connection = new SqliteConnection("DataSource=:memory:");
            _connection.Open();
            var options = new DbContextOptionsBuilder<RetroArrDbContext>().UseSqlite(_connection).Options;
            using var ctx = new RetroArrDbContext(options);
            ctx.Database.EnsureCreated();
            ctx.Platforms.Add(new Platform { Id = 1, Name = "A", Slug = "a", FolderName = "a" });
            var gone = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
            ctx.Games.AddRange(
                new Game { Id = 1, Title = "a gone", PlatformId = 1, Status = GameStatus.Missing, MissingSince = gone, Path = "/games/a/gone" },
                new Game { Id = 2, Title = "b wanted", PlatformId = 1, Status = GameStatus.Missing },
                new Game { Id = 3, Title = "c added", PlatformId = 1, Status = GameStatus.Released },
                new Game { Id = 4, Title = "d downloaded", PlatformId = 1, Status = GameStatus.Downloaded, Path = "/games/a/d" },
                new Game { Id = 5, Title = "e installer", PlatformId = 1, Status = GameStatus.InstallerDetected, Path = "/games/a/e" },
                new Game { Id = 6, Title = "f store", PlatformId = 1, Status = GameStatus.Released, IsExternal = true },
                new Game { Id = 7, Title = "g store gone", PlatformId = 1, Status = GameStatus.Missing, IsExternal = true, MissingSince = gone });
            ctx.SaveChanges();
            _repo = new SqliteGameRepository(new DbFactory(options));
        }

        [TearDown]
        public void TearDown() => _connection.Dispose();

        [Test]
        public async Task MissingOnly_ListsGamesWithoutContent()
        {
            var page = await _repo.GetAllPagedAsync(1, 50, missingOnly: true);
            Assert.That(page.Items.Select(g => g.Id), Is.EqualTo(new[] { 1, 2, 3, 7 }));
            Assert.That(page.TotalItems, Is.EqualTo(4));
        }

        [Test]
        public async Task WithoutTheFilter_AllGamesAreListed()
        {
            Assert.That((await _repo.GetAllPagedAsync(1, 50, missingOnly: false)).TotalItems, Is.EqualTo(7));
            Assert.That((await _repo.GetAllPagedAsync(1, 50)).TotalItems, Is.EqualTo(7));
        }
    }
}
