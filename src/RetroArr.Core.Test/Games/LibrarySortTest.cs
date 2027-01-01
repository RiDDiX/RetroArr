using System;
using System.Collections.Generic;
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
    [TestFixture]
    public class LibrarySortTest
    {
        private sealed class DbFactory : IDbContextFactory<RetroArrDbContext>
        {
            private readonly DbContextOptions<RetroArrDbContext> _options;
            public DbFactory(DbContextOptions<RetroArrDbContext> options) => _options = options;
            public RetroArrDbContext CreateDbContext() => new(_options);
            public Task<RetroArrDbContext> CreateDbContextAsync(CancellationToken ct = default) => Task.FromResult(CreateDbContext());
        }

        [Test]
        public async Task DateOrders_OnSqlite()
        {
            using var connection = new SqliteConnection("DataSource=:memory:");
            connection.Open();
            var options = new DbContextOptionsBuilder<RetroArrDbContext>().UseSqlite(connection).Options;
            using (var ctx = new RetroArrDbContext(options))
            {
                ctx.Database.EnsureCreated();
                ctx.Platforms.Add(new Platform { Id = 40, Name = "A", Slug = "a", FolderName = "a" });
                ctx.SaveChanges();
            }
            await AssertDateOrders(new DbFactory(options));
        }

        // Also run by ProviderIntegrationTest on PostgreSQL and MariaDB. Expects no games in the database.
        internal static async Task AssertDateOrders(IDbContextFactory<RetroArrDbContext> factory)
        {
            static DateTime Day(int year, int month, int day) => new(year, month, day, 0, 0, 0, DateTimeKind.Utc);
            using (var ctx = factory.CreateDbContext())
            {
                // Titles run against the ids and the expected orders, so a missing tie-break shows
                ctx.Games.AddRange(
                    new Game { Id = 1, Title = "undated b", PlatformId = 40, Added = Day(2026, 5, 1) },
                    new Game { Id = 2, Title = "undated a", PlatformId = 40, Added = default },
                    new Game { Id = 3, Title = "year only b", PlatformId = 40, Year = 1998, Added = default },
                    new Game { Id = 4, Title = "year only a", PlatformId = 40, Year = 1998, ReleaseDate = DateTime.MinValue, Added = Day(2026, 4, 1) },
                    new Game { Id = 5, Title = "nov 98", PlatformId = 40, Year = 1998, ReleaseDate = Day(1998, 11, 21), Added = Day(2026, 1, 1) },
                    new Game { Id = 6, Title = "feb 98", PlatformId = 40, Year = 1998, ReleaseDate = Day(1998, 2, 3), Added = Day(2026, 3, 1) },
                    new Game { Id = 7, Title = "date without year", PlatformId = 40, ReleaseDate = Day(1997, 6, 1), Added = Day(2026, 2, 1) },
                    new Game { Id = 8, Title = "year only 99", PlatformId = 40, Year = 1999, Added = Day(2026, 6, 1) },
                    // Same day, same title: two regions
                    new Game { Id = 10, Title = "twin", PlatformId = 40, Region = "EU", Year = 2001, ReleaseDate = Day(2001, 1, 1), Added = Day(2026, 7, 1) },
                    new Game { Id = 9, Title = "twin", PlatformId = 40, Region = "US", Year = 2001, ReleaseDate = Day(2001, 1, 1), Added = Day(2026, 7, 1) },
                    new Game { Id = 11, Title = "a twin", PlatformId = 40, Year = 2001, ReleaseDate = Day(2001, 1, 1), Added = Day(2026, 7, 1) },
                    // The year was corrected, the old date stayed
                    new Game { Id = 12, Title = "corrected", PlatformId = 40, Year = 1990, ReleaseDate = Day(2015, 1, 1), Added = Day(2025, 1, 1) },
                    new Game { Id = 13, Title = "undated c", PlatformId = 40, ReleaseDate = DateTime.MinValue, Added = Day(2024, 1, 1) });
                await ctx.SaveChangesAsync();
            }

            var repository = new SqliteGameRepository(factory);
            async Task<List<int>> Ids(string sortOrder)
            {
                // Small pages: ties may neither repeat nor go missing between two of them
                var ids = new List<int>();
                for (var page = 1; page <= 7; page++)
                    ids.AddRange((await repository.GetAllPagedAsync(page, 2, sortOrder: sortOrder)).Items.Select(g => g.Id));
                return ids;
            }

            Assert.That(await Ids("release-desc"), Is.EqualTo(new[] { 11, 9, 10, 8, 5, 6, 4, 3, 7, 12, 2, 1, 13 }));
            Assert.That(await Ids("release-asc"), Is.EqualTo(new[] { 12, 7, 6, 5, 4, 3, 8, 11, 9, 10, 2, 1, 13 }));
            Assert.That(await Ids("added-desc"), Is.EqualTo(new[] { 11, 9, 10, 8, 1, 4, 6, 7, 5, 12, 13, 2, 3 }));
            Assert.That(await Ids("added-asc"), Is.EqualTo(new[] { 13, 12, 5, 7, 6, 4, 1, 8, 11, 9, 10, 2, 3 }));
            Assert.That(await Ids("nonsense"), Is.EqualTo(await Ids("asc")));
        }
    }
}
