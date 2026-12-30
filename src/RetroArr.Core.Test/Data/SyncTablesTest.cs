using System;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using NUnit.Framework;
using RetroArr.Core.Configuration;
using RetroArr.Core.Data;
using RetroArr.Core.Games;
using RetroArr.Core.Sync;
using RetroArr.Core.Test.Games;

namespace RetroArr.Core.Test.Data
{
    // The tables of the device sync in a database from before it, and in a copy to another database.
    // PostgreSQL and MariaDB run as in ProviderIntegrationTest.
    [TestFixture]
    public class SyncTablesTest
    {
        private string _root = null!;

        [SetUp]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), "retroarr_synctables_" + Path.GetRandomFileName());
            Directory.CreateDirectory(Path.Combine(_root, "config"));
        }

        [TearDown]
        public void TearDown()
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(_root, true);
        }

        private static string Server(string variable)
        {
            var connectionString = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrEmpty(connectionString)) Assert.Ignore($"{variable} is not set");
            return connectionString!;
        }

        private static DbContextOptions<RetroArrDbContext> Options(DatabaseType type, string connectionString)
        {
            var builder = new DbContextOptionsBuilder<RetroArrDbContext>();
            return (type switch
            {
                DatabaseType.PostgreSQL => builder.UseNpgsql(connectionString),
                DatabaseType.MariaDB => builder.UseMySql(connectionString, ServerVersion.AutoDetect(connectionString)),
                _ => builder.UseSqlite(connectionString)
            }).Options;
        }

        private static void Migrate(DbContextOptions<RetroArrDbContext> options, DatabaseType type)
        {
            using var ctx = new RetroArrDbContext(options);
            DatabaseMigrator.EnsureSchema(ctx);
            DatabaseMigrator.ApplyMigrations(ctx, type);
        }

        private static void Fill(DbContextOptions<RetroArrDbContext> options)
        {
            using var ctx = new RetroArrDbContext(options);
            var game = new Game { Title = "Contra", PlatformId = 40 };
            var collection = new Collection { Name = "RP5 – Offline" };
            ctx.AddRange(game, collection);
            ctx.SaveChanges();
            ctx.SyncDevices.AddRange(
                new SyncDevice
                {
                    Name = "Retroid Pocket 5",
                    TokenHash = new string('a', 64),
                    LastSeenAt = new DateTime(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc),
                    Collections = { new SyncDeviceCollection { CollectionId = collection.Id } },
                    BiosFiles = { new SyncDeviceBiosFile { FileName = "scph5501.bin" } }
                },
                // Two devices that were never paired don't collide in the token index
                new SyncDevice { Name = "One" }, new SyncDevice { Name = "Two" });
            ctx.SyncFileHashes.Add(new SyncFileHash { GameId = game.Id, FileKey = new string('b', 32), Size = 5_000_000_000, ChangedTicks = 638_000_000_000_000_001, Sha256 = new string('c', 64) });
            ctx.SaveChanges();
        }

        [TestCase(DatabaseType.SQLite, "")]
        [TestCase(DatabaseType.PostgreSQL, "RETROARR_TEST_PG")]
        [TestCase(DatabaseType.MariaDB, "RETROARR_TEST_MARIADB")]
        public async Task An_older_database_gets_them(DatabaseType type, string variable)
        {
            var options = Options(type, type == DatabaseType.SQLite ? $"Data Source={Path.Combine(_root, "old.db")};Foreign Keys=True" : Server(variable));
            using (var ctx = new RetroArrDbContext(options)) ctx.Database.EnsureDeleted();
            Migrate(options, type);
            using (var ctx = new RetroArrDbContext(options))
            {
                ctx.Database.OpenConnection();
                foreach (var table in new[] { "SyncFileHashes", "SyncDeviceBiosFiles", "SyncDeviceCollections", "SyncDevices" })
                {
                    using var drop = ctx.Database.GetDbConnection().CreateCommand();
                    drop.CommandText = "DROP TABLE " + (type == DatabaseType.PostgreSQL ? $"\"{table}\"" : table);
                    drop.ExecuteNonQuery();
                }
            }

            var logs = await MissingContentTest.Logs(() =>
            {
                Migrate(options, type);
                Migrate(options, type);
                return Task.CompletedTask;
            });
            Assert.That(logs.Where(l => l.StartsWith("Error|") || l.StartsWith("Warn|") || l.Contains(" skipped: ")), Is.Empty);

            Fill(options);
            using (var ctx = new RetroArrDbContext(options))
            {
                var device = ctx.SyncDevices.Include(d => d.Collections).Include(d => d.BiosFiles).Single(d => d.TokenHash != null);
                Assert.That((device.LastSeenAt, device.Collections.Count, device.BiosFiles.Single().FileName),
                    Is.EqualTo((new DateTime(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc), 1, "scph5501.bin")));
                ctx.SyncDevices.Add(new SyncDevice { Name = "Same token", TokenHash = device.TokenHash });
                Assert.That(() => ctx.SaveChanges(), Throws.InstanceOf<DbUpdateException>());
            }

            // What belongs to a deleted game, collection or device goes with it, and nothing else
            using (var ctx = new RetroArrDbContext(options))
            {
                await ctx.Games.ExecuteDeleteAsync();
                await ctx.Collections.ExecuteDeleteAsync();
                Assert.That((ctx.SyncFileHashes.Count(), ctx.SyncDeviceCollections.Count(), ctx.SyncDeviceBiosFiles.Count(), ctx.SyncDevices.Count()), Is.EqualTo((0, 0, 1, 3)));
                await ctx.SyncDevices.ExecuteDeleteAsync();
                Assert.That(ctx.SyncDeviceBiosFiles.Count(), Is.Zero);
            }
        }

        [TestCase(DatabaseType.PostgreSQL, "RETROARR_TEST_PG")]
        [TestCase(DatabaseType.MariaDB, "RETROARR_TEST_MARIADB")]
        public async Task A_copy_to_another_database_has_them(DatabaseType type, string variable)
        {
            var server = Server(variable);
            var options = Options(type, server);
            using (var ctx = new RetroArrDbContext(options)) ctx.Database.EnsureDeleted();
            // The copy goes to a database that exists, and replaces what an earlier one left
            Migrate(options, type);
            Fill(options);

            var parts = new DbConnectionStringBuilder { ConnectionString = server };
            string Part(params string[] names) => names.Where(parts.ContainsKey).Select(n => parts[n].ToString()!).First();
            var target = new DatabaseSettings
            {
                Type = type,
                Host = Part("Host", "Server"),
                Port = int.Parse(Part("Port")),
                Database = Part("Database"),
                Username = Part("Username", "User", "User ID"),
                Password = Part("Password")
            };

            var config = new ConfigurationService(_root);
            var source = Options(DatabaseType.SQLite, new DatabaseSettings().GetConnectionString(config.GetConfigDirectory()));
            Migrate(source, DatabaseType.SQLite);
            Fill(source);
            var service = new DatabaseMigrationService(config, new PooledDbContextFactory<RetroArrDbContext>(source), new MediaScannerService(config, null!, null!, new TitleCleanerService()));

            var progress = await service.MigrateAsync(target);

            Assert.That(progress.Error, Is.Null);
            Assert.That(progress.Success, Is.True);
            using (var ctx = new RetroArrDbContext(options))
            {
                Assert.That(ctx.SyncDevices.Include(d => d.Collections).Include(d => d.BiosFiles).Single(d => d.TokenHash != null) is { Collections.Count: 1, BiosFiles.Count: 1 }, Is.True);
                Assert.That(ctx.SyncFileHashes.Single().Size, Is.EqualTo(5_000_000_000));
                // The next device gets an id of its own
                ctx.SyncDevices.Add(new SyncDevice { Name = "New" });
                Assert.That(ctx.SaveChanges(), Is.EqualTo(1));
            }
        }
    }
}
