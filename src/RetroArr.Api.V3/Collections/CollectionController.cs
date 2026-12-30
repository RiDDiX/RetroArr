using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using RetroArr.Core.Data;
using RetroArr.Core.Games;
using RetroArr.Core.Notifications;

namespace RetroArr.Api.V3.Collections
{
    [ApiController]
    [Route("api/v3/[controller]")]
    public class CollectionController : ControllerBase
    {
        private readonly RetroArrDbContext _context;
        private readonly WebhookQueue? _webhooks;
        private readonly MediaScannerService? _scanner;

        public CollectionController(RetroArrDbContext context, WebhookQueue? webhooks = null, MediaScannerService? scanner = null)
        {
            _context = context;
            _webhooks = webhooks;
            _scanner = scanner;
        }

        // What is taken from the devices while the library goes to another database would be back with that one
        private ConflictObjectResult? Moving() => _scanner?.ScanHold == null ? null
            : Conflict(new { message = "The library is being moved to another database. Remove games and collections after RetroArr has restarted." });

        private void PostUpdated(int id, string? name, string change) =>
            _webhooks?.Post(WebhookEvents.OnCollectionUpdated, new { collectionId = id, name, change });

        [HttpGet]
        public async Task<ActionResult<IEnumerable<object>>> GetAll()
        {
            // Projected in SQL: including the member games loaded every column of each one
            var collections = await _context.Collections
                .AsNoTracking()
                // In one query the cover is looked for again for each game
                .AsSplitQuery()
                .OrderBy(c => c.SortOrder)
                .ThenBy(c => c.Name)
                .Select(c => new
                {
                    c.Id,
                    c.Name,
                    c.Description,
                    c.Icon,
                    c.Color,
                    // The one set by hand, else that of the first game that has one
                    CoverUrl = string.IsNullOrEmpty(c.CoverUrl)
                        ? c.CollectionGames.Where(cg => cg.Game!.Images.CoverUrl != null).OrderBy(cg => cg.SortOrder).Select(cg => cg.Game!.Images.CoverUrl).FirstOrDefault()
                        : c.CoverUrl,
                    c.SortOrder,
                    c.IsSmartCollection,
                    c.SmartRules,
                    c.CreatedAt,
                    c.UpdatedAt,
                    GameCount = c.CollectionGames.Count,
                    Games = c.CollectionGames
                        .OrderBy(cg => cg.SortOrder)
                        .Select(cg => new
                        {
                            cg.Game!.Id,
                            cg.Game.Title,
                            CoverUrl = cg.Game.Images.CoverUrl,
                            cg.Game.Year,
                            Platform = cg.Game.Platform!.Name,
                            cg.AddedAt
                        })
                        .ToList()
                })
                .ToListAsync();

            return Ok(collections);
        }

        [HttpGet("{id}")]
        public async Task<ActionResult<object>> GetById(int id)
        {
            var collection = await _context.Collections
                .AsNoTracking()
                .Where(c => c.Id == id)
                .Select(c => new
                {
                    c.Id,
                    c.Name,
                    c.Description,
                    c.Icon,
                    c.Color,
                    // The one set by hand, else that of the first game that has one
                    CoverUrl = string.IsNullOrEmpty(c.CoverUrl)
                        ? c.CollectionGames.Where(cg => cg.Game!.Images.CoverUrl != null).OrderBy(cg => cg.SortOrder).Select(cg => cg.Game!.Images.CoverUrl).FirstOrDefault()
                        : c.CoverUrl,
                    c.SortOrder,
                    c.IsSmartCollection,
                    c.SmartRules,
                    c.CreatedAt,
                    c.UpdatedAt,
                    GameCount = c.CollectionGames.Count,
                    Games = c.CollectionGames
                        .OrderBy(cg => cg.SortOrder)
                        .Select(cg => new
                        {
                            cg.Game!.Id,
                            cg.Game.Title,
                            CoverUrl = cg.Game.Images.CoverUrl,
                            BackgroundUrl = cg.Game.Images.BackgroundUrl,
                            cg.Game.Year,
                            cg.Game.Rating,
                            Platform = cg.Game.Platform!.Name,
                            cg.Game.Genres,
                            cg.AddedAt,
                            cg.SortOrder
                        })
                        .ToList()
                })
                .FirstOrDefaultAsync();

            if (collection == null)
                return NotFound();

            return Ok(collection);
        }

        [HttpPost]
        public async Task<ActionResult<Collection>> Create([FromBody] CreateCollectionRequest request)
        {
            var collection = new Collection
            {
                Name = request.Name,
                Description = request.Description,
                Icon = request.Icon,
                Color = request.Color,
                IsSmartCollection = request.IsSmartCollection,
                SmartRules = request.SmartRules,
                SortOrder = await _context.Collections.CountAsync()
            };

            _context.Collections.Add(collection);
            await _context.SaveChangesAsync();

            PostUpdated(collection.Id, collection.Name, "created");
            return CreatedAtAction(nameof(GetById), new { id = collection.Id }, collection);
        }

        [HttpPut("{id}")]
        public async Task<ActionResult<Collection>> Update(int id, [FromBody] UpdateCollectionRequest request)
        {
            var collection = await _context.Collections.FindAsync(id);
            if (collection == null)
                return NotFound();

            if (request.Name != null) collection.Name = request.Name;
            if (request.Description != null) collection.Description = request.Description;
            if (request.Icon != null) collection.Icon = request.Icon;
            if (request.Color != null) collection.Color = request.Color;
            if (request.CoverUrl != null) collection.CoverUrl = request.CoverUrl;
            if (request.SortOrder.HasValue) collection.SortOrder = request.SortOrder.Value;
            if (request.SmartRules != null) collection.SmartRules = request.SmartRules;
            
            collection.UpdatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();
            PostUpdated(id, collection.Name, "updated");
            return Ok(collection);
        }

        [HttpDelete("{id}")]
        public async Task<ActionResult> Delete(int id)
        {
            if (Moving() is { } moving) return moving;
            var collection = await _context.Collections.FindAsync(id);
            if (collection == null)
                return NotFound();

            _context.Collections.Remove(collection);
            await _context.SaveChangesAsync();
            PostUpdated(id, collection.Name, "deleted");

            return NoContent();
        }

        [HttpPost("{id}/games")]
        public async Task<ActionResult> AddGame(int id, [FromBody] AddGameToCollectionRequest request)
        {
            var collection = await _context.Collections.FindAsync(id);
            if (collection == null)
                return NotFound("Collection not found");

            var game = await _context.Games.FindAsync(request.GameId);
            if (game == null)
                return NotFound("Game not found");

            var existing = await _context.CollectionGames
                .FirstOrDefaultAsync(cg => cg.CollectionId == id && cg.GameId == request.GameId);

            if (existing != null)
                return BadRequest("Game already in collection");

            var maxOrder = await _context.CollectionGames
                .Where(cg => cg.CollectionId == id)
                .MaxAsync(cg => (int?)cg.SortOrder) ?? -1;

            var collectionGame = new CollectionGame
            {
                CollectionId = id,
                GameId = request.GameId,
                SortOrder = maxOrder + 1
            };

            _context.CollectionGames.Add(collectionGame);
            
            collection.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            PostUpdated(id, collection.Name, "gameAdded");
            return Ok(new { message = "Game added to collection" });
        }

        [HttpDelete("{id}/games/{gameId}")]
        public async Task<ActionResult> RemoveGame(int id, int gameId)
        {
            if (Moving() is { } moving) return moving;
            var collectionGame = await _context.CollectionGames
                .FirstOrDefaultAsync(cg => cg.CollectionId == id && cg.GameId == gameId);

            if (collectionGame == null)
                return NotFound();

            _context.CollectionGames.Remove(collectionGame);

            var collection = await _context.Collections.FindAsync(id);
            if (collection != null)
                collection.UpdatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();
            PostUpdated(id, collection?.Name, "gameRemoved");

            return NoContent();
        }

        [HttpPut("{id}/games/reorder")]
        public async Task<ActionResult> ReorderGames(int id, [FromBody] ReorderGamesRequest request)
        {
            var collectionGames = await _context.CollectionGames
                .Include(cg => cg.Collection)
                .Where(cg => cg.CollectionId == id)
                .ToListAsync();

            foreach (var item in request.GameOrders)
            {
                var cg = collectionGames.FirstOrDefault(c => c.GameId == item.GameId);
                if (cg != null)
                    cg.SortOrder = item.SortOrder;
            }

            await _context.SaveChangesAsync();
            if (collectionGames.Count > 0) PostUpdated(id, collectionGames[0].Collection?.Name, "reordered");
            return Ok();
        }
    }

    // Limits as the Collections columns, so a long value is a 400 and not a database error
    public class CreateCollectionRequest
    {
        [MaxLength(100)]
        public string Name { get; set; } = string.Empty;
        [MaxLength(500)]
        public string? Description { get; set; }
        [MaxLength(50)]
        public string? Icon { get; set; }
        [MaxLength(32)]
        public string? Color { get; set; }
        public bool IsSmartCollection { get; set; }
        public string? SmartRules { get; set; }
    }

    public class UpdateCollectionRequest
    {
        [MaxLength(100)]
        public string? Name { get; set; }
        [MaxLength(500)]
        public string? Description { get; set; }
        [MaxLength(50)]
        public string? Icon { get; set; }
        [MaxLength(32)]
        public string? Color { get; set; }
        public string? CoverUrl { get; set; }
        public int? SortOrder { get; set; }
        public string? SmartRules { get; set; }
    }

    public class AddGameToCollectionRequest
    {
        public int GameId { get; set; }
    }

    public class ReorderGamesRequest
    {
        public List<GameOrderItem> GameOrders { get; set; } = new();
    }

    public class GameOrderItem
    {
        public int GameId { get; set; }
        public int SortOrder { get; set; }
    }
}
