using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using RetroArr.Core.Data;
using RetroArr.Core.Games;
using RetroArr.Core.IO;
using RetroArr.Core.Sync;

namespace RetroArr.Core.Test.Sync
{
    [TestFixture]
    public class FileHashServiceTest
    {
        private sealed class DbFactory : IDbContextFactory<RetroArrDbContext>
        {
            private readonly DbContextOptions<RetroArrDbContext> _options;
            public DbFactory(DbContextOptions<RetroArrDbContext> options) => _options = options;
            public RetroArrDbContext CreateDbContext() => new RetroArrDbContext(_options);
        }

        private sealed class Clock : TimeProvider
        {
            public TimeSpan Ahead { get; set; }
            public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Ahead;
        }

        private string _root = null!;
        private DbFactory _db = null!;
        private Clock _clock = null!;
        private FileHashService _hashes = null!;

        [SetUp]
        public void SetUp()
        {
            _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "retroarr_hash_" + Path.GetRandomFileName())).FullName;
            _db = new DbFactory(new DbContextOptionsBuilder<RetroArrDbContext>().UseSqlite($"DataSource={Path.Combine(_root, "test.db")};Pooling=False").Options);
            using var context = _db.CreateDbContext();
            context.Database.EnsureCreated();
            context.Platforms.Add(new Platform { Id = 20, Name = "PlayStation", Slug = "psx", FolderName = "psx" });
            context.Games.AddRange(Enumerable.Range(1, 3).Select(i => new Game { Id = i, Title = "Game " + i, PlatformId = 20 }));
            context.SaveChanges();
            // The files of a test are new, and are to count as settled
            _clock = new Clock { Ahead = TimeSpan.FromMinutes(1) };
            _hashes = new FileHashService(_db, _clock);
        }

        [TearDown]
        public async Task TearDown()
        {
            await _hashes.StopAsync(CancellationToken.None);
            _hashes.Dispose();
            Directory.Delete(_root, recursive: true);
        }

        // With the date that many ROM archives give every file
        private string Put(string name, string content)
        {
            var path = Path.Combine(_root, name);
            File.WriteAllText(path, content);
            File.SetLastWriteTimeUtc(path, new DateTime(1996, 12, 24, 23, 32, 0, DateTimeKind.Utc));
            return path;
        }

        private static GameSet Set(params string[] paths)
        {
            var set = new GameSet();
            foreach (var path in paths)
            {
                var info = new FileInfo(path);
                set.Files.Add(new SyncFile { Key = info.Name, Path = info.Name, FullPath = path, Size = info.Exists ? info.Length : 0, ChangedTicks = info.Exists ? FileChange.Ticks(path) : 0 });
            }
            return set;
        }

        private async Task<GameSet> Fill(int gameId, GameSet set, bool first = false)
        {
            await _hashes.FillAsync(new[] { (gameId, set) }, first);
            return set;
        }

        private async Task Finish()
        {
            for (var i = 0; i < 500 && _hashes.Waiting.Count > 0; i++) await Task.Delay(10);
            Assert.That(_hashes.Waiting, Is.Empty);
        }

        private static string Sha(string content) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

        [Test]
        public async Task A_checksum_is_calculated_once_and_again_after_a_change()
        {
            await _hashes.StartAsync(CancellationToken.None);
            var file = Put("a.bin", "one");

            Assert.That((await Fill(1, Set(file))).State, Is.EqualTo(SyncState.Hashing));
            await Finish();
            var ready = await Fill(1, Set(file));
            Assert.That(ready.State, Is.EqualTo(SyncState.Ready));
            Assert.That(ready.Files[0].Sha256, Is.EqualTo(Sha("one")));
            Assert.That(_hashes.Waiting, Is.Empty);

            // The same size and date
            File.Delete(file);
            Put("a.bin", "two");
            var changed = await Fill(1, Set(file));
            Assert.That(changed.State, Is.EqualTo(SyncState.Hashing));
            Assert.That(changed.Files[0].Sha256, Is.Null);
            await Finish();
            Assert.That((await Fill(1, Set(file))).Files[0].Sha256, Is.EqualTo(Sha("two")));
        }

        [Test]
        public async Task A_file_written_just_now_is_not_trusted_yet()
        {
            await _hashes.StartAsync(CancellationToken.None);
            var file = Put("a.bin", "one");
            _clock.Ahead = TimeSpan.Zero;
            await Fill(1, Set(file));
            await Finish();
            Assert.That((await Fill(1, Set(file))).State, Is.EqualTo(SyncState.Hashing));
            await Finish();

            _clock.Ahead = TimeSpan.FromSeconds(3);
            await Fill(1, Set(file));
            await Finish();
            Assert.That((await Fill(1, Set(file))).State, Is.EqualTo(SyncState.Ready));
        }

        [Test]
        public async Task A_file_that_cannot_be_read_is_reported_and_tried_again_later()
        {
            await _hashes.StartAsync(CancellationToken.None);
            var gone = Path.Combine(_root, "gone.bin");
            await Fill(1, Set(gone));
            await Finish();

            var set = await Fill(1, Set(gone));
            Assert.That(set.State, Is.EqualTo(SyncState.Incomplete));
            Assert.That(set.Problems.Single(), Is.EqualTo(new SyncProblem("unreadable", "RetroArr has no checksum for a file of the game.", "gone.bin")));
            Assert.That(_hashes.Waiting, Is.Empty);

            _clock.Ahead += FileHashService.RetryAfter + TimeSpan.FromSeconds(1);
            Assert.That((await Fill(1, Set(gone))).State, Is.EqualTo(SyncState.Hashing));
        }

        [Test]
        public async Task A_checksum_that_cannot_be_stored_is_not_calculated_again_and_again()
        {
            await _hashes.StartAsync(CancellationToken.None);
            var set = Set(Put("a.bin", "one"));
            using (var context = _db.CreateDbContext())
                context.Database.ExecuteSqlRaw("CREATE TRIGGER full BEFORE INSERT ON SyncFileHashes BEGIN SELECT RAISE(ABORT, 'full'); END");
            await Fill(1, set);
            await Finish();
            Assert.That((await Fill(1, Set(set.Files[0].FullPath))).State, Is.EqualTo(SyncState.Incomplete));
            Assert.That(_hashes.Waiting, Is.Empty);
        }

        [Test]
        public async Task The_games_a_user_chose_come_first_and_nothing_waits_twice()
        {
            var files = new[] { Put("1.bin", "1"), Put("2.bin", "2"), Put("3.bin", "3") };
            await Fill(1, Set(files[0]));
            await Fill(2, Set(files[1]));
            await Fill(1, Set(files[0]));
            Assert.That(_hashes.Waiting, Is.EqualTo(new[] { 1, 2 }));

            await Fill(3, Set(files[2]), first: true);
            await Fill(2, Set(files[1]), first: true);
            Assert.That(_hashes.Waiting, Is.EqualTo(new[] { 2, 3, 1 }));
        }

        [Test]
        public async Task Without_a_device_that_asks_nothing_is_read()
        {
            await Fill(1, Set(Put("a.bin", "one")));
            _clock.Ahead += FileHashService.Patience + TimeSpan.FromSeconds(1);
            await _hashes.StartAsync(CancellationToken.None);
            await Finish();
            using var context = _db.CreateDbContext();
            Assert.That(context.SyncFileHashes.Count(), Is.Zero);
        }

        [Test]
        public async Task A_large_file_is_not_read_to_its_end_when_no_device_asks_any_more()
        {
            var file = Path.Combine(_root, "large.bin");
            using (var large = File.Create(file)) large.SetLength(4L << 30);
            File.SetLastWriteTimeUtc(file, new DateTime(1996, 12, 24, 23, 32, 0, DateTimeKind.Utc));
            await _hashes.StartAsync(CancellationToken.None);
            await Fill(1, Set(file));
            await Task.Delay(200);
            _clock.Ahead += FileHashService.Patience + TimeSpan.FromSeconds(1);
            await Finish();
            using (var context = _db.CreateDbContext()) Assert.That(context.SyncFileHashes.Count(), Is.Zero);
            // Given up, not failed
            Assert.That((await Fill(1, Set(file))).State, Is.EqualTo(SyncState.Hashing));
        }

        [Test]
        public async Task A_set_that_is_not_complete_is_not_read()
        {
            var set = Set(Put("a.bin", "one"));
            set.Report(SyncState.Incomplete, "missing_file", "x");
            await Fill(1, set);
            Assert.That(_hashes.Waiting, Is.Empty);
            Assert.That(set.State, Is.EqualTo(SyncState.Incomplete));
        }

        [Test]
        public async Task The_checksum_of_a_deleted_game_is_dropped_and_the_next_one_calculated()
        {
            await Fill(99, Set(Put("a.bin", "one")));
            await Fill(1, Set(Put("b.bin", "two")));
            await _hashes.StartAsync(CancellationToken.None);
            await Finish();
            using var context = _db.CreateDbContext();
            Assert.That(context.SyncFileHashes.Single().GameId, Is.EqualTo(1));
        }
    }
}
