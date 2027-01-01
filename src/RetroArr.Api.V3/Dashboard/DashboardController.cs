using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using RetroArr.Core.Data;
using RetroArr.Core.Games;
using RetroArr.Core.MetadataSource.ScreenScraper;

namespace RetroArr.Api.V3.Dashboard
{
    [ApiController]
    [Route("api/v3/[controller]")]
    public class DashboardController : ControllerBase
    {
        private readonly RetroArrDbContext _context;
        private readonly IGameRepository _gameRepository;

        public DashboardController(RetroArrDbContext context, IGameRepository gameRepository)
        {
            _context = context;
            _gameRepository = gameRepository;
        }

        [HttpGet("stats")]
        public async Task<ActionResult> GetStats()
        {
            // Counted in SQL: loading every game to count them took seconds on a large library
            var byStatus = await _context.Games
                .GroupBy(g => g.Status)
                .Select(grp => new
                {
                    Status = grp.Key,
                    Count = grp.Count(),
                    Installed = grp.Sum(g => g.InstallPath != null && g.InstallPath.Length > 0 ? 1 : 0),
                    External = grp.Sum(g => g.IsExternal ? 1 : 0),
                    Excellent = grp.Sum(g => g.Rating >= 80 ? 1 : 0),
                    Good = grp.Sum(g => g.Rating >= 60 && g.Rating < 80 ? 1 : 0),
                    Average = grp.Sum(g => g.Rating >= 40 && g.Rating < 60 ? 1 : 0),
                    Poor = grp.Sum(g => g.Rating > 0 && g.Rating < 40 ? 1 : 0),
                    Unrated = grp.Sum(g => g.Rating == null || g.Rating == 0 ? 1 : 0)
                })
                .ToListAsync();

            var totalGames = byStatus.Sum(s => s.Count);
            var installedGames = byStatus.Sum(s => s.Installed);
            var externalGames = byStatus.Sum(s => s.External);
            var favoriteGames = 0; // Reviews track favorites
            
            // Genres is a JSON column, so only that column is read and counted here
            var genreStats = (await _context.Games.Select(g => g.Genres).ToListAsync())
                .Where(g => g != null)
                .SelectMany(g => g)
                .GroupBy(g => g)
                .Select(grp => new { Genre = grp.Key, Count = grp.Count() })
                .OrderByDescending(x => x.Count)
                .Take(10)
                .ToList();

            // Platform distribution
            var platformStats = (await _context.Games
                    .Where(g => g.PlatformId > 0)
                    .GroupBy(g => g.PlatformId)
                    .Select(grp => new { PlatformId = grp.Key, Count = grp.Count() })
                    .OrderByDescending(x => x.Count)
                    .ThenBy(x => x.PlatformId)
                    .Take(10)
                    .ToListAsync())
                .Select(x => new
                { 
                    x.PlatformId,
                    Platform = PlatformDefinitions.AllPlatforms.FirstOrDefault(p => p.Id == x.PlatformId)?.Name ?? "Unknown",
                    x.Count
                })
                .ToList();

            // Year distribution
            var yearStats = await _context.Games
                .Where(g => g.Year > 1970)
                .GroupBy(g => g.Year)
                .Select(grp => new { Year = grp.Key, Count = grp.Count() })
                .OrderByDescending(x => x.Year)
                .Take(20)
                .ToListAsync();

            // Recently added games
            var recentlyAdded = await _context.Games
                .OrderByDescending(g => g.Added)
                .ThenBy(g => g.Id)
                .Take(10)
                .Select(g => new 
                {
                    g.Id,
                    g.Title,
                    g.Added,
                    CoverUrl = g.Images != null ? g.Images.CoverUrl : null
                })
                .ToListAsync();

            // Rating distribution
            var ratingStats = new
            {
                Excellent = byStatus.Sum(s => s.Excellent),
                Good = byStatus.Sum(s => s.Good),
                Average = byStatus.Sum(s => s.Average),
                Poor = byStatus.Sum(s => s.Poor),
                Unrated = byStatus.Sum(s => s.Unrated)
            };

            // Status distribution
            var statusStats = byStatus
                .Select(s => new { Status = s.Status.ToString(), s.Count })
                .ToList();

            return Ok(new
            {
                TotalGames = totalGames,
                InstalledGames = installedGames,
                ExternalGames = externalGames,
                FavoriteGames = favoriteGames,
                GenreStats = genreStats,
                PlatformStats = platformStats,
                YearStats = yearStats,
                RecentlyAdded = recentlyAdded,
                RatingStats = ratingStats,
                StatusStats = statusStats
            });
        }

        [HttpGet("random")]
        public async Task<ActionResult> GetRandomGame([FromQuery] int? platformId = null, [FromQuery] string? genre = null)
        {
            var query = _context.Games.AsNoTracking();

            if (platformId.HasValue)
            {
                query = query.Where(g => g.PlatformId == platformId.Value);
            }

            Game? randomGame = null;
            if (!string.IsNullOrEmpty(genre))
            {
                // Genres is a JSON column, so this can't run in SQL; only ids and genres are read
                var ids = (await query.Select(g => new { g.Id, g.Genres }).ToListAsync())
                    .Where(g => g.Genres != null && g.Genres.Contains(genre))
                    .Select(g => g.Id)
                    .ToList();
                if (ids.Count > 0)
                {
                    var id = ids[Random.Shared.Next(ids.Count)];
                    randomGame = await query.FirstOrDefaultAsync(g => g.Id == id);
                }
            }
            else
            {
                var count = await query.CountAsync();
                if (count > 0)
                {
                    randomGame = await query.OrderBy(g => g.Id).Skip(Random.Shared.Next(count)).FirstOrDefaultAsync();
                }
            }
            
            if (randomGame == null)
            {
                return NotFound(new { message = "No games found matching criteria" });
            }

            // Populate platform
            if (randomGame.PlatformId > 0)
            {
                randomGame.Platform = PlatformDefinitions.AllPlatforms
                    .FirstOrDefault(p => p.Id == randomGame.PlatformId);
            }

            return Ok(randomGame);
        }

        [HttpGet("shuffle")]
        public async Task<ActionResult> GetShuffledGames([FromQuery] int count = 5)
        {
            // Picks among the ids and loads only the picked games
            var ids = await _context.Games.Select(g => g.Id).ToListAsync();
            var picked = ids.OrderBy(_ => Random.Shared.Next()).Take(Math.Min(count, ids.Count)).ToList();
            var games = await _context.Games.AsNoTracking().Where(g => picked.Contains(g.Id)).ToListAsync();
            var shuffled = games.OrderBy(_ => Random.Shared.Next()).ToList();

            foreach (var game in shuffled)
            {
                if (game.PlatformId > 0)
                {
                    game.Platform = PlatformDefinitions.AllPlatforms
                        .FirstOrDefault(p => p.Id == game.PlatformId);
                }
            }

            return Ok(shuffled);
        }

        // An export runs a few KB per game, so Kestrel's 30 MB default turned large libraries away
        private const long ImportMaxBytes = 1L << 30;

        private sealed class ImportFile
        {
            public List<Game?>? Games { get; set; }
            public List<ImportCollection?>? Collections { get; set; }
            public List<ImportTag?>? Tags { get; set; }
            public List<GameReview?>? Reviews { get; set; }
        }

        private sealed class ImportCollection : Collection
        {
            public List<int>? GameIds { get; set; }
        }

        private sealed class ImportTag : Tag
        {
            public List<int>? GameIds { get; set; }
        }

        // The library's game a game of the file is: one that is there already by its id, one being imported as its new row
        private sealed record ImportTarget(int Id, Game? New);

        // Games are streamed to the response: the whole library as one string ran out of memory
        [HttpGet("export")]
        public async Task ExportLibrary()
        {
            var collections = await _context.Collections.AsNoTracking().Select(c => new
            {
                c.Id,
                c.Name,
                c.Description,
                c.Icon,
                c.Color,
                c.SortOrder,
                c.IsSmartCollection,
                c.SmartRules,
                CoverUrl = ScreenScraperClient.WithoutLogin(c.CoverUrl),
                GameIds = c.CollectionGames.OrderBy(cg => cg.SortOrder).Select(cg => cg.GameId).ToList()
            }).ToListAsync();
            var tags = await _context.Tags.AsNoTracking().Select(t => new
            {
                t.Id,
                t.Name,
                t.Color,
                t.Icon,
                GameIds = t.GameTags.Select(gt => gt.GameId).ToList()
            }).ToListAsync();
            var reviews = await _context.GameReviews.AsNoTracking().ToListAsync();

            var exportData = new
            {
                ExportDate = DateTime.UtcNow,
                Version = "1.0",
                Games = ExportGames(HttpContext.RequestAborted),
                Collections = collections,
                Tags = tags,
                Reviews = reviews
            };

            Response.ContentType = "application/json";
            Response.Headers.ContentDisposition = $"attachment; filename=RetroArr-export-{DateTime.UtcNow:yyyyMMdd}.json";
            await JsonSerializer.SerializeAsync(Response.Body, exportData, new JsonSerializerOptions
            { 
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            }, HttpContext.RequestAborted);
        }

        // Read in batches by id: one open reader held SQLite's lock against every writer for the whole
        // download, and the retrying PostgreSQL/MySQL strategy buffers a whole result before the first row
        private async IAsyncEnumerable<object> ExportGames([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            const int batchSize = 500;
            var lastId = int.MinValue;
            while (true)
            {
                var batch = await _context.Games.AsNoTracking()
                    .Where(g => g.Id > lastId)
                    .OrderBy(g => g.Id)
                    .Take(batchSize)
                    .Select(g => new
                    {
                        g.Id,
                        g.Title,
                        g.Overview,
                        g.Storyline,
                        g.Year,
                        g.ReleaseDate,
                        g.Developer,
                        g.Publisher,
                        g.Genres,
                        g.PlatformId,
                        g.IgdbId,
                        g.SteamId,
                        g.GogId,
                        g.EpicId,
                        g.Rating,
                        g.Status,
                        g.InstallPath,
                        g.IsExternal,
                        g.Region,
                        g.Added,
                        Images = ScreenScraperClient.WithoutLogin(g.Images)
                    })
                    .ToListAsync(cancellationToken);
                foreach (var game in batch) yield return game;
                if (batch.Count < batchSize) yield break;
                lastId = batch[^1].Id;
            }
        }

        [HttpPost("import")]
        [RequestSizeLimit(ImportMaxBytes)]
        public async Task<ActionResult> ImportLibrary()
        {
            try
            {
                // Read from the body stream: binding it to a JObject first kept three copies of a large export
                var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
                var file = await JsonSerializer.DeserializeAsync<ImportFile>(Request.Body, jsonOptions);
                if (file?.Games == null)
                {
                    return BadRequest(new { success = false, message = "Import failed: the file has no games list" });
                }
                var importedCount = 0;
                var skippedCount = 0;

                // Same keys as the unique indexes, so a game on two platforms or in two regions comes back twice
                var platformIds = (await _context.Platforms.Select(p => p.Id).ToListAsync()).ToHashSet();
                var existing = await _context.Games.Select(g => new { g.Id, g.Title, g.PlatformId, g.Region, g.IgdbId }).ToListAsync();
                var titles = new Dictionary<(string, int, string), ImportTarget>();
                var igdbIds = new Dictionary<(int, int), ImportTarget>();
                foreach (var g in existing)
                {
                    var row = new ImportTarget(g.Id, null);
                    titles.TryAdd((g.Title, g.PlatformId, g.Region ?? string.Empty), row);
                    if (g.IgdbId is int id) igdbIds.TryAdd((id, g.PlatformId), row);
                }
                // By the id in the file, which its collections, tags and reviews name
                var targets = new Dictionary<int, ImportTarget>();

                // The export writes Game's own property names
                foreach (var game in file.Games)
                {
                    if (game == null || string.IsNullOrEmpty(game.Title) || !platformIds.Contains(game.PlatformId))
                    {
                        skippedCount++;
                        continue;
                    }

                    game.Region ??= string.Empty;
                    var key = (game.Title, game.PlatformId, game.Region);
                    if (titles.TryGetValue(key, out var known) || (game.IgdbId is int igdbId && igdbIds.TryGetValue((igdbId, game.PlatformId), out known)))
                    {
                        targets[game.Id] = known;
                        skippedCount++;
                        continue;
                    }
                    var target = targets[game.Id] = new ImportTarget(0, game);
                    titles.Add(key, target);
                    if (game.IgdbId is int newIgdbId) igdbIds.Add((newIgdbId, game.PlatformId), target);

                    // Row ids, files and the folder belong to the install the export came from
                    game.Id = 0;
                    game.Path = null;
                    game.Platform = null;
                    game.GameFiles = new();
                    game.Genres ??= new();
                    game.Images ??= new();
                    if (game.Added == default) game.Added = DateTime.UtcNow;

                    _context.Games.Add(game);
                    importedCount++;
                }

                await ImportCollections(file.Collections, targets);
                await ImportTags(file.Tags, targets);
                var reviewCount = await ImportReviews(file.Reviews, targets);

                await _context.SaveChangesAsync();
                if (_gameRepository is RetroArr.Core.Cache.CachedGameRepository cached) await cached.InvalidateAllGameCaches();

                return Ok(new
                {
                    success = true,
                    message = $"Import completed: {importedCount} games imported, {skippedCount} skipped (already in the library or unknown platform), "
                        + $"{file.Collections?.Count ?? 0} collections, {file.Tags?.Count ?? 0} tags and {reviewCount} reviews restored"
                });
            }
            catch (Exception ex)
            {
                return BadRequest(new { success = false, message = $"Import failed: {ex.Message}" });
            }
        }

        // A collection or tag the library has under the same name keeps its settings and only gains games
        private async Task ImportCollections(List<ImportCollection?>? collections, Dictionary<int, ImportTarget> targets)
        {
            if (collections == null) return;
            var existing = await _context.Collections.Include(c => c.CollectionGames).ToListAsync();
            foreach (var item in collections)
            {
                if (string.IsNullOrEmpty(item?.Name)) continue;
                var collection = existing.FirstOrDefault(c => c.Name == item.Name);
                // Names may repeat: the next one of that name is another collection
                if (collection != null) existing.Remove(collection);
                else
                {
                    collection = new Collection
                    {
                        Name = item.Name,
                        Description = item.Description,
                        Icon = item.Icon,
                        Color = item.Color,
                        CoverUrl = item.CoverUrl,
                        SortOrder = item.SortOrder,
                        IsSmartCollection = item.IsSmartCollection,
                        SmartRules = item.SmartRules
                    };
                    _context.Collections.Add(collection);
                }

                var order = collection.CollectionGames.Select(cg => cg.SortOrder).DefaultIfEmpty(-1).Max();
                foreach (var game in NewLinks(item.GameIds, targets, collection.CollectionGames.Select(cg => new ImportTarget(cg.GameId, cg.Game))))
                    collection.CollectionGames.Add(new CollectionGame { GameId = game.Id, Game = game.New, SortOrder = ++order });
            }
        }

        private async Task ImportTags(List<ImportTag?>? tags, Dictionary<int, ImportTarget> targets)
        {
            if (tags == null) return;
            var existing = await _context.Tags.Include(t => t.GameTags).ToListAsync();
            foreach (var item in tags)
            {
                if (string.IsNullOrEmpty(item?.Name)) continue;
                // The exact name first. "rpg" beside "RPG" goes into it, as MariaDB's unique index ignores case.
                var tag = existing.FirstOrDefault(t => t.Name == item.Name)
                    ?? existing.FirstOrDefault(t => t.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase));
                if (tag == null)
                {
                    tag = new Tag { Name = item.Name, Color = item.Color, Icon = item.Icon };
                    _context.Tags.Add(tag);
                    existing.Add(tag);
                }

                foreach (var game in NewLinks(item.GameIds, targets, tag.GameTags.Select(gt => new ImportTarget(gt.GameId, gt.Game))))
                    tag.GameTags.Add(new GameTag { GameId = game.Id, Game = game.New });
            }
        }

        // One review per game: the library's own stays
        private async Task<int> ImportReviews(List<GameReview?>? reviews, Dictionary<int, ImportTarget> targets)
        {
            if (reviews == null) return 0;
            var reviewed = (await _context.GameReviews.Select(r => r.GameId).ToListAsync()).Select(id => new ImportTarget(id, null)).ToHashSet();
            var count = 0;
            foreach (var review in reviews)
            {
                if (review == null || !targets.TryGetValue(review.GameId, out var game) || !reviewed.Add(game)) continue;
                review.Id = 0;
                review.GameId = game.Id;
                review.Game = game.New;
                _context.GameReviews.Add(review);
                count++;
            }
            return count;
        }

        // The games of the file's list that are not linked yet, each once: two games of the file can be one of the library
        private static List<ImportTarget> NewLinks(List<int>? gameIds, Dictionary<int, ImportTarget> targets, IEnumerable<ImportTarget> linked)
        {
            var seen = linked.ToHashSet();
            return (gameIds ?? new()).Where(targets.ContainsKey).Select(id => targets[id]).Where(seen.Add).ToList();
        }

        [HttpGet("activity")]
        public async Task<ActionResult> GetRecentActivity([FromQuery] int count = 20)
        {
            var recentGames = await _context.Games
                .OrderByDescending(g => g.Added)
                .Take(count)
                .Select(g => new
                {
                    g.Id,
                    g.Title,
                    g.Added,
                    g.PlatformId,
                    CoverUrl = g.Images != null ? g.Images.CoverUrl : null,
                    Type = "game_added"
                })
                .ToListAsync();

            return Ok(recentGames);
        }
    }
}
