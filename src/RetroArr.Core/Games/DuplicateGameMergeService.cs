using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using RetroArr.Core.Cache;
using RetroArr.Core.Configuration;
using RetroArr.Core.Data;

namespace RetroArr.Core.Games
{
    public class DuplicateMergeResult
    {
        public int ClustersFound { get; set; }
        public int RowsMerged { get; set; }
    }

    // Collapses duplicate Game rows. Shared by the repair endpoint and the
    // post-scan heal pass.
    public class DuplicateGameMergeService
    {
        private readonly IDbContextFactory<RetroArrDbContext> _contextFactory;
        private readonly ConfigurationService _config;
        private readonly IGameRepository? _games;

        public DuplicateGameMergeService(IDbContextFactory<RetroArrDbContext> contextFactory, ConfigurationService config, IGameRepository? games = null)
        {
            _contextFactory = contextFactory;
            _config = config;
            _games = games;
        }

        public Task<DuplicateMergeResult> MergeAsync(CancellationToken ct = default) => MergeAsync(null, ct);

        // moves: rows that belong on another platform but could not go there yet, as a row of their title or IGDB id
        // is there (the repair's). They are merged as rows of that platform, and a survivor among them goes there.
        public async Task<DuplicateMergeResult> MergeAsync(IReadOnlyDictionary<int, int>? moves, CancellationToken ct = default)
        {
            // One at a time (repair, the heal after a scan, heal-platforms): two at once take the same clusters, and the
            // second finds a winner the first merged away
            await _merging.WaitAsync(ct);
            try
            {
                using var context = await _contextFactory.CreateDbContextAsync(ct);
                return await MergeAsync(context, ct, Roots(), moves);
            }
            finally
            {
                // A merge that stopped halfway keeps the clusters it stored
                if (_games is CachedGameRepository cached) await cached.InvalidateAllGameCaches();
                _merging.Release();
            }
        }

        private readonly SemaphoreSlim _merging = new(1, 1);

        public static async Task<DuplicateMergeResult> MergeAsync(RetroArrDbContext context, CancellationToken ct = default, IReadOnlyList<string>? roots = null, IReadOnlyDictionary<int, int>? moves = null)
        {
            var result = new DuplicateMergeResult();

            var games = await context.Games
                .Select(g => new { g.Id, g.Title, g.PlatformId, g.Path, g.IgdbId, g.Region, g.ExecutablePath, g.Status })
                .ToListAsync(ct);
            int PlatformOf(int id, int platformId) => moves != null && moves.TryGetValue(id, out var moved) ? moved : platformId;
            var library = games.Select(g => new Game { Id = g.Id, PlatformId = PlatformOf(g.Id, g.PlatformId), Path = g.Path, ExecutablePath = g.ExecutablePath, Status = g.Status }).ToList();
            // One breaker for every survivor: the library is listed and checked on disk once
            MediaScannerService.Breaker? breaker = null;
            MediaScannerService.Breaker Breaker() => breaker ??= new(library, roots ?? Array.Empty<string>());

            var probes = games.Select(g => new DuplicateProbe
            {
                Id = g.Id,
                Title = g.Title,
                PlatformId = PlatformOf(g.Id, g.PlatformId),
                Path = g.Path,
                IgdbId = g.IgdbId,
                Region = g.Region
            });

            var clusters = DuplicateGameDetector.Detect(probes);
            result.ClustersFound = clusters.Count;
            if (clusters.Count == 0) return result;

            var members = games.ToDictionary(g => g.Id, g => new DuplicateMember { GameId = g.Id, Title = g.Title, Path = g.Path, IgdbId = g.IgdbId });
            // A row merged away stands for the row that took it over
            var mergedInto = new Dictionary<int, int>();
            int Survivor(int id)
            {
                while (mergedInto.TryGetValue(id, out var next)) id = next;
                return id;
            }

            foreach (var cluster in clusters)
            {
                ct.ThrowIfCancellationRequested();

                var alive = cluster.Games.Select(m => Survivor(m.GameId)).Distinct().Select(id => members[id]).ToList();
                if (alive.Count < 2) continue;

                var winner = DuplicateGameDetector.PickWinner(new DuplicateCluster { Games = alive });
                var losers = alive.Where(m => m.GameId != winner.GameId).Select(m => m.GameId).ToList();

                // Gone since the library was read (merged into another entry, deleted): left for the next merge
                var survivor = await context.Games.FirstOrDefaultAsync(g => g.Id == winner.GameId, ct);
                if (survivor == null) continue;
                var loserRows = await context.Games.Where(g => losers.Contains(g.Id)).OrderBy(g => g.Id).ToListAsync(ct);
                foreach (var loser in loserRows) TakeOver(survivor, loser, Takes(survivor, loser, roots ?? Array.Empty<string>(), Breaker));
                // unless the IGDB id is another release's there (another region)
                if (moves != null && moves.TryGetValue(survivor.Id, out var platform)
                    && !games.Any(g => g.PlatformId == platform && g.IgdbId != null && g.IgdbId == survivor.IgdbId && !alive.Any(m => m.GameId == g.Id)))
                    survivor.PlatformId = platform;
                // a status taken over with the path may be stale
                if (MediaScannerService.CheckContent(survivor, roots ?? Array.Empty<string>()) == GameContent.Present)
                    survivor.ApplyContent(GameContent.Present, DateTime.UtcNow);

                await ReattachReferencesAsync(context, losers, winner.GameId, survivor.Path, ct);

                context.Games.RemoveRange(loserRows);
                result.RowsMerged += loserRows.Count;
                foreach (var id in losers) mergedInto[id] = winner.GameId;

                // Stored before the next cluster reads: a row that took others over and loses later passes all of it on
                await context.SaveChangesAsync(ct);
            }

            return result;
        }

        // A merge through the repository (metadata review, merge-into): what hangs off the source moves to the target
        // and the source row goes, so the target can take its path (unique). TakeOver and change are then applied to
        // the stored target. Null when the target is gone. One transaction: a target that can't be saved leaves the
        // source and what hangs off it as they were.
        public async Task<Game?> MergeIntoAsync(IGameRepository repository, Game source, int targetId, Action<Game>? change = null)
        {
            var roots = Roots();
            using var context = await _contextFactory.CreateDbContextAsync();
            // The breaker reads the library and may check all of it on disk: that is done before the transaction, by
            // the target as it is stored now, and within it again only for a target changed meanwhile. The source is
            // still counted once it is gone.
            MediaScannerService.Breaker? breaker = null;
            MediaScannerService.Breaker Breaker() => breaker ??= new(LibraryOf(context).Where(g => g.Id != source.Id).Append(source), roots);
            var before = await context.Games.AsNoTracking().FirstOrDefaultAsync(g => g.Id == targetId);
            var takes = before != null && Takes(before, source, roots, Breaker);
            // PostgreSQL and MariaDB retry on failure, which takes a transaction only inside the strategy
            var saved = await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                context.ChangeTracker.Clear();
                await using var transaction = await context.Database.BeginTransactionAsync();
                var target = await context.Games.FindAsync(targetId);
                if (target == null) return null;

                await ReattachReferencesAsync(context, new[] { source.Id }, targetId, null, default);
                await context.SaveChangesAsync();
                await context.Games.Where(g => g.Id == source.Id).ExecuteDeleteAsync();

                TakeOver(target, source, before != null && Unchanged(target, before) ? takes : Takes(target, source, roots, Breaker));
                change?.Invoke(target);
                if (MediaScannerService.CheckContent(target, roots) == GameContent.Present)
                    target.ApplyContent(GameContent.Present, DateTime.UtcNow);
                SqliteGameRepository.EnsureKnownPlatform(target.PlatformId);
                SqliteGameRepository.CanonicalizeRegion(target);
                await SqliteGameRepository.SaveAsync(context, targetId, target.Title);

                // Its files by the path it has now
                await MoveFilesAsync(context, Array.Empty<int>(), targetId, target.Path, default);
                await context.SaveChangesAsync();
                await transaction.CommitAsync();
                return target;
            });
            if (saved != null && repository is CachedGameRepository cached) await cached.InvalidateAsync(source.Id, targetId);
            return saved;
        }

        // What a check of the game's path finds, by the scanner's rules
        public GameContent CheckContent(Game game) => MediaScannerService.CheckContent(game, Roots());

        // Its content gone or emptied and not held back by the breaker, which reads the library only then
        public bool Lost(Game game)
        {
            var roots = Roots();
            using var context = _contextFactory.CreateDbContext();
            return Lost(game, roots, () => new MediaScannerService.Breaker(LibraryOf(context), roots));
        }

        private List<string> Roots() => MediaScannerService.LibraryRoots(_config.LoadMediaSettings());

        // Like the scanner's TakePath, the survivor keeps a path whose content may still be there (present, or unknown
        // while its share may be offline) and takes the other entry's path when it has none, or when its content is
        // lost and the other's is there. breaker: over the library, made when it is needed.
        private static bool Takes(Game survivor, Game other, IReadOnlyList<string> roots, Func<MediaScannerService.Breaker> breaker) =>
            !string.IsNullOrEmpty(other.Path)
            && (string.IsNullOrEmpty(survivor.Path)
                || MediaScannerService.CheckContent(other, roots) == GameContent.Present && Lost(survivor, roots, breaker));

        // The survivor is monitored when either was, and takes the other entry's path with its state when it takes it
        private static void TakeOver(Game survivor, Game other, bool takes)
        {
            survivor.Monitored |= other.Monitored;
            if (!takes) return;

            survivor.Path = other.Path;
            survivor.ExecutablePath = other.ExecutablePath;
            survivor.IsExternal = other.IsExternal;
            survivor.Status = other.Status;
            survivor.MissingSince = other.MissingSince;
            survivor.ProblemResolvedAt = other.ProblemResolvedAt;
        }

        // What Takes reads of the survivor is as it was
        private static bool Unchanged(Game now, Game before) =>
            now.Path == before.Path && now.ExecutablePath == before.ExecutablePath && now.PlatformId == before.PlatformId && now.Status == before.Status;

        // Gone or emptied, and not held back by the breaker: a mass loss in the library is more likely an offline share
        private static bool Lost(Game game, IReadOnlyList<string> roots, Func<MediaScannerService.Breaker> breaker)
        {
            var content = MediaScannerService.CheckContent(game, roots);
            return content is GameContent.Gone or GameContent.Empty && !breaker().Holds(game, content);
        }

        // What the breaker reads of each game with a path
        private static List<Game> LibraryOf(RetroArrDbContext context) =>
            context.Games.AsNoTracking().Where(g => g.Path != null)
                .Select(g => new { g.Id, g.PlatformId, g.Path, g.ExecutablePath, g.Status })
                .AsEnumerable()
                .Select(g => new Game { Id = g.Id, PlatformId = g.PlatformId, Path = g.Path, ExecutablePath = g.ExecutablePath, Status = g.Status })
                .ToList();

        // Move FK rows from losers to the winner, respecting unique indexes. winnerPath: where the winner ends up, null
        // while that is not settled.
        private static async Task ReattachReferencesAsync(RetroArrDbContext context, IReadOnlyCollection<int> loserIds, int winnerId, string? winnerPath, CancellationToken ct)
        {
            await MoveFilesAsync(context, loserIds, winnerId, winnerPath, ct);

            // CollectionGames: one row per (GameId, CollectionId).
            var winnerCollectionIds = await context.CollectionGames
                .Where(cg => cg.GameId == winnerId)
                .Select(cg => cg.CollectionId)
                .ToListAsync(ct);
            var winnerCollectionSet = winnerCollectionIds.ToHashSet();
            var loserCollectionRows = await context.CollectionGames
                .Where(cg => loserIds.Contains(cg.GameId))
                .ToListAsync(ct);
            foreach (var cg in loserCollectionRows)
            {
                if (winnerCollectionSet.Contains(cg.CollectionId))
                    context.CollectionGames.Remove(cg);
                else
                {
                    cg.GameId = winnerId;
                    winnerCollectionSet.Add(cg.CollectionId);
                }
            }

            // GameTags: unique (GameId, TagId). Drop conflicting losers, reattach the rest.
            var winnerTagIds = await context.GameTags
                .Where(gt => gt.GameId == winnerId)
                .Select(gt => gt.TagId)
                .ToListAsync(ct);
            var winnerTagSet = winnerTagIds.ToHashSet();
            var loserTagRows = await context.GameTags
                .Where(gt => loserIds.Contains(gt.GameId))
                .ToListAsync(ct);
            foreach (var gt in loserTagRows)
            {
                if (winnerTagSet.Contains(gt.TagId))
                    context.GameTags.Remove(gt);
                else
                {
                    gt.GameId = winnerId;
                    winnerTagSet.Add(gt.TagId);
                }
            }

            // GameReviews: unique on GameId. Keep winner's; otherwise promote the first loser review.
            var winnerHasReview = await context.GameReviews.AnyAsync(r => r.GameId == winnerId, ct);
            var loserReviews = await context.GameReviews.Where(r => loserIds.Contains(r.GameId)).ToListAsync(ct);
            if (winnerHasReview)
            {
                context.GameReviews.RemoveRange(loserReviews);
            }
            else
            {
                bool promoted = false;
                foreach (var r in loserReviews)
                {
                    if (!promoted) { r.GameId = winnerId; promoted = true; }
                    else context.GameReviews.Remove(r);
                }
            }

            // WishlistPriceWatches: unique (GameId, Provider). The winner's watch of a store stays.
            var winnerProviders = (await context.WishlistPriceWatches
                .Where(w => w.GameId == winnerId)
                .Select(w => w.Provider)
                .ToListAsync(ct)).ToHashSet();
            var loserWatches = await context.WishlistPriceWatches.Where(w => loserIds.Contains(w.GameId)).ToListAsync(ct);
            foreach (var w in loserWatches)
            {
                if (winnerProviders.Add(w.Provider)) w.GameId = winnerId;
                else context.WishlistPriceWatches.Remove(w);
            }

            // DownloadHistory: no FK, but a game's grabs are found by its id (delete plan, re-import of a lost game).
            var loserHistory = await context.DownloadHistory.Where(h => h.GameId.HasValue && loserIds.Contains(h.GameId.Value)).ToListAsync(ct);
            foreach (var h in loserHistory) h.GameId = winnerId;
        }

        // GameFiles: no unique constraint. The winner's rows and the losers' are resolved by their own game's stored
        // path and stored for the winner's path (GameFilePaths), with their full path while that is not settled. A
        // file both had a row of keeps one, the winner's.
        private static async Task MoveFilesAsync(RetroArrDbContext context, IReadOnlyCollection<int> loserIds, int winnerId, string? winnerPath, CancellationToken ct)
        {
            var paths = await context.Games.Where(g => g.Id == winnerId || loserIds.Contains(g.Id))
                .Select(g => new { g.Id, g.Path })
                .ToDictionaryAsync(g => g.Id, g => g.Path, ct);
            var folder = GameFilePaths.FilesFolder(winnerPath);
            var rows = await context.GameFiles.Where(f => f.GameId == winnerId || loserIds.Contains(f.GameId)).ToListAsync(ct);
            foreach (var f in rows)
            {
                if (GameFilePaths.Resolve(paths.GetValueOrDefault(f.GameId), f.RelativePath) is { } full)
                    f.RelativePath = GameFilePaths.StoredPathIn(folder, full);
            }
            foreach (var file in rows.GroupBy(f => f.RelativePath))
            {
                var keep = file.OrderByDescending(f => f.GameId == winnerId).First();
                keep.GameId = winnerId;
                context.GameFiles.RemoveRange(file.Where(f => f != keep));
            }
        }
    }
}
