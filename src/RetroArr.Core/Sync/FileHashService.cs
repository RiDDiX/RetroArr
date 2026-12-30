using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using RetroArr.Core.Data;
using RetroArr.Core.IO;

namespace RetroArr.Core.Sync
{
    // Checksums of the files the devices ask for, kept until a file changes. One file is read at a time, and
    // only while a device keeps asking, so nothing wakes a sleeping disk on its own.
    [SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes")]
    public class FileHashService : BackgroundService
    {
        private static readonly NLog.Logger _logger = NLog.LogManager.GetLogger(Logging.AppLoggerService.General);

        // Without a request for this long the rest of the queue is dropped
        internal static readonly TimeSpan Patience = TimeSpan.FromMinutes(10);
        // A file without a checksum after a try is left alone for this long
        internal static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);
        // Some disks keep the time in steps of two seconds: a change right after this one would not show
        private static readonly TimeSpan Settled = TimeSpan.FromSeconds(2);

        private sealed record Job(int GameId, string Key, string Path, long Size, long ChangedTicks);

        private readonly IDbContextFactory<RetroArrDbContext> _contextFactory;
        private readonly TimeProvider _time;
        private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        private readonly object _lock = new();
        private readonly LinkedList<Job> _queue = new();
        private readonly Dictionary<Job, DateTimeOffset> _failed = new();
        private Job? _current;
        private DateTimeOffset _lastAsked;

        public FileHashService(IDbContextFactory<RetroArrDbContext> contextFactory, TimeProvider? time = null)
        {
            _contextFactory = contextFactory;
            _time = time ?? TimeProvider.System;
        }

        // The games whose files are still to come, in this order
        internal List<int> Waiting
        {
            get { lock (_lock) return (_current == null ? _queue : _queue.Prepend(_current)).Select(j => j.GameId).ToList(); }
        }

        // Fills in the checksums that are known. The others are calculated in the background, the ones asked for first
        // before all others, and their sets are Hashing until then.
        public async Task FillAsync(IReadOnlyCollection<(int GameId, GameSet Set)> sets, bool first, CancellationToken ct = default)
        {
            var ids = sets.Where(s => s.Set.State == SyncState.Ready).Select(s => s.GameId).ToList();
            if (ids.Count == 0) return;
            List<SyncFileHash> rows;
            using (var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
                rows = await context.SyncFileHashes.AsNoTracking().Where(h => ids.Contains(h.GameId)).ToListAsync(ct).ConfigureAwait(false);
            var known = rows.ToDictionary(h => (h.GameId, h.FileKey));

            var wanted = new List<Job>();
            foreach (var (id, set) in sets.Where(s => s.Set.State == SyncState.Ready))
            {
                var jobs = new List<Job>();
                foreach (var file in set.Files)
                {
                    if (known.TryGetValue((id, file.Key), out var hash) && hash.Size == file.Size && hash.ChangedTicks == file.ChangedTicks) file.Sha256 = hash.Sha256;
                    else jobs.Add(new Job(id, file.Key, file.FullPath, file.Size, file.ChangedTicks));
                }
                if (jobs.Count == 0) continue;
                if (jobs.Find(HasFailed) is { } failed) set.Report(SyncState.Incomplete, "unreadable", "RetroArr has no checksum for a file of the game.", set.Files.First(f => f.FullPath == failed.Path).Path);
                else
                {
                    set.State = SyncState.Hashing;
                    wanted.AddRange(jobs);
                }
            }
            Ask(wanted, first);
        }

        private bool HasFailed(Job job)
        {
            lock (_lock) return _failed.TryGetValue(job, out var at) && _time.GetUtcNow() - at < RetryAfter;
        }

        private void Ask(List<Job> jobs, bool first)
        {
            lock (_lock)
            {
                _lastAsked = _time.GetUtcNow();
                jobs.Remove(_current!);
                // Asked for again they only move when they come first
                var queued = _queue.ToHashSet();
                if (first)
                {
                    foreach (var job in jobs.Where(queued.Contains)) _queue.Remove(job);
                    foreach (var job in Enumerable.Reverse(jobs)) _queue.AddFirst(job);
                }
                else
                {
                    foreach (var job in jobs.Where(j => !queued.Contains(j))) _queue.AddLast(job);
                }
            }
            _wake.Writer.TryWrite(true);
        }

        private bool NobodyAsks()
        {
            lock (_lock) return _time.GetUtcNow() - _lastAsked > Patience;
        }

        private Job? Next()
        {
            lock (_lock)
            {
                if (NobodyAsks()) _queue.Clear();
                _current = _queue.First?.Value;
                if (_current != null) _queue.RemoveFirst();
                return _current;
            }
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await foreach (var _ in _wake.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                while (Next() is { } job) await HashAsync(job, stoppingToken).ConfigureAwait(false);
            }
        }

        private async Task HashAsync(Job job, CancellationToken ct)
        {
            try
            {
                string sha256;
                using (var file = new FileStream(job.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 0, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    if (!Is(file, job.Size, job.ChangedTicks)) return; // the next request has the new state
                    var age = _time.GetUtcNow().Ticks - job.ChangedTicks;
                    if (age >= 0 && age < Settled.Ticks) return;
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[1 << 20];
                    int read;
                    while ((read = await file.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        if (NobodyAsks()) return; // a large file can take longer than the devices wait
                        hash.AppendData(buffer, 0, read);
                    }
                    sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                    if (!Is(file, job.Size, job.ChangedTicks)) return;
                }

                using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
                var row = await context.SyncFileHashes.FindAsync(new object[] { job.GameId, job.Key }, ct).ConfigureAwait(false);
                if (row == null) context.SyncFileHashes.Add(row = new SyncFileHash { GameId = job.GameId, FileKey = job.Key });
                row.Size = job.Size;
                row.ChangedTicks = job.ChangedTicks;
                row.Sha256 = sha256;
                await context.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) // not readable, the game was deleted meanwhile, or the database can't be written
            {
                lock (_lock)
                {
                    foreach (var old in _failed.Where(f => _time.GetUtcNow() - f.Value >= RetryAfter).ToList()) _failed.Remove(old.Key);
                    _failed[job] = _time.GetUtcNow();
                }
                _logger.Warn($"[Sync] No checksum for {job.Path}: {ex.Message}");
            }
        }

        // Whether the open file is still the one with this size and time of change
        public static bool Is(FileStream file, long size, long changedTicks) =>
            RandomAccess.GetLength(file.SafeFileHandle) == size && FileChange.Ticks(file.SafeFileHandle) == changedTicks;
    }
}
