using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using RetroArr.Core.Data;
using RetroArr.Core.Notifications;
using static RetroArr.Api.V3.Settings.SecretMask;

namespace RetroArr.Api.V3.Webhooks
{
    [ApiController]
    [Route("api/v3/[controller]")]
    public class WebhookController : ControllerBase
    {
        private readonly RetroArrDbContext _context;
        private readonly IWebhookService _webhookService;

        public WebhookController(RetroArrDbContext context, IWebhookService webhookService)
        {
            _context = context;
            _webhookService = webhookService;
        }

        [HttpGet]
        public async Task<ActionResult<IEnumerable<object>>> GetAll()
        {
            var webhooks = await _context.Webhooks
                .OrderBy(w => w.Name)
                .ToListAsync();

            return Ok(webhooks.Select(w => new
            {
                w.Id,
                w.Name,
                w.Url,
                w.Method,
                w.Events,
                EventsList = GetEventsList(w.Events),
                w.Enabled,
                w.LastTriggeredAt,
                w.LastResponseCode,
                w.LastError,
                w.CreatedAt,
                w.UpdatedAt
            }));
        }

        [HttpGet("{id}")]
        public async Task<ActionResult<object>> GetById(int id)
        {
            var webhook = await _context.Webhooks.FindAsync(id);
            if (webhook == null)
                return NotFound();

            return Ok(Describe(webhook));
        }

        private static object Describe(Webhook webhook) => new
        {
            webhook.Id,
            webhook.Name,
            webhook.Url,
            webhook.Method,
            Headers = MaskHeaders(webhook.Headers),
            webhook.PayloadTemplate,
            webhook.Events,
            EventsList = GetEventsList(webhook.Events),
            webhook.Enabled,
            webhook.LastTriggeredAt,
            webhook.LastResponseCode,
            webhook.LastError,
            webhook.CreatedAt,
            webhook.UpdatedAt
        };

        private const string MaskedHeaderMessage = "A masked header value belongs to no stored header, enter the value again.";

        private static Dictionary<string, string>? ParseHeaders(string? headers)
        {
            if (string.IsNullOrEmpty(headers)) return null;
            try { return JsonSerializer.Deserialize<Dictionary<string, string>>(headers); }
            catch (JsonException) { return null; }
        }

        // The values often hold tokens, so they leave the server masked
        private static string? MaskHeaders(string? headers)
        {
            if (string.IsNullOrEmpty(headers)) return headers;
            var parsed = ParseHeaders(headers);
            return parsed == null ? MaskSecret(headers) : JsonSerializer.Serialize(parsed.ToDictionary(h => h.Key, h => MaskSecret(h.Value)));
        }

        // The stored value for each one that came back masked. False when there is none for it.
        private static bool TryUnmaskHeaders(string? sent, string? stored, out string? headers)
        {
            headers = sent;
            if (string.IsNullOrEmpty(sent)) return true;
            if (sent == MaskHeaders(stored))
            {
                headers = stored;
                return true;
            }
            var parsed = ParseHeaders(sent);
            if (parsed == null) return !sent.Contains(MaskedPlaceholder);
            if (!parsed.Values.Any(IsMasked)) return true;

            var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in ParseHeaders(stored) ?? new()) known[name] = value;
            foreach (var name in parsed.Where(h => IsMasked(h.Value)).Select(h => h.Key).ToList())
            {
                if (!known.TryGetValue(name, out var value) || MaskSecret(value) != parsed[name]) return false;
                parsed[name] = value;
            }
            headers = JsonSerializer.Serialize(parsed);
            return true;
        }

        private static bool IsMasked(string? value) => value?.Contains(MaskedPlaceholder) == true;

        [HttpPost]
        public async Task<ActionResult<object>> Create([FromBody] CreateWebhookRequest request)
        {
            if (!TryUnmaskHeaders(request.Headers, null, out _))
                return BadRequest(new { message = MaskedHeaderMessage });

            var webhook = new Webhook
            {
                Name = request.Name,
                Url = request.Url,
                Method = request.Method ?? "POST",
                Headers = request.Headers,
                PayloadTemplate = request.PayloadTemplate,
                Events = request.Events,
                Enabled = request.Enabled ?? true
            };

            _context.Webhooks.Add(webhook);
            await _context.SaveChangesAsync();

            return CreatedAtAction(nameof(GetById), new { id = webhook.Id }, Describe(webhook));
        }

        [HttpPut("{id}")]
        public async Task<ActionResult<object>> Update(int id, [FromBody] UpdateWebhookRequest request)
        {
            var webhook = await _context.Webhooks.FindAsync(id);
            if (webhook == null)
                return NotFound();
            if (!TryUnmaskHeaders(request.Headers, webhook.Headers, out var headers))
                return BadRequest(new { message = MaskedHeaderMessage });

            if (request.Name != null) webhook.Name = request.Name;
            if (request.Url != null) webhook.Url = request.Url;
            if (request.Method != null) webhook.Method = request.Method;
            if (headers != null) webhook.Headers = headers;
            if (request.PayloadTemplate != null) webhook.PayloadTemplate = string.IsNullOrWhiteSpace(request.PayloadTemplate) ? null : request.PayloadTemplate;
            if (request.Events.HasValue) webhook.Events = request.Events.Value;
            if (request.Enabled.HasValue) webhook.Enabled = request.Enabled.Value;

            webhook.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            return Ok(Describe(webhook));
        }

        [HttpDelete("{id}")]
        public async Task<ActionResult> Delete(int id)
        {
            var webhook = await _context.Webhooks.FindAsync(id);
            if (webhook == null)
                return NotFound();

            _context.Webhooks.Remove(webhook);
            await _context.SaveChangesAsync();

            return NoContent();
        }

        [HttpPost("{id}/test")]
        public async Task<ActionResult> Test(int id)
        {
            var webhook = await _context.Webhooks.FindAsync(id);
            if (webhook == null)
                return NotFound();

            try
            {
                // Only this webhook, even when it doesn't listen to OnScanCompleted
                await _webhookService.SendAsync(webhook, WebhookEvents.OnScanCompleted, new
                {
                    test = true,
                    message = "This is a test webhook from RetroArr",
                    timestamp = DateTime.UtcNow
                });

                if (webhook.LastError != null)
                    return BadRequest(new { success = false, message = $"HTTP {webhook.LastResponseCode}: {webhook.LastError}" });
                return Ok(new { success = true, message = $"Test webhook sent (HTTP {webhook.LastResponseCode})" });
            }
            catch (Exception ex)
            {
                return BadRequest(new { success = false, message = ex.Message });
            }
        }

        [HttpGet("events")]
        public ActionResult GetAvailableEvents()
        {
            var events = new[]
            {
                new { Value = (int)WebhookEvents.OnGameAdded, Name = "OnGameAdded", Description = "When a game is added by hand or by a download, not by a scan or store sync" },
                new { Value = (int)WebhookEvents.OnGameRemoved, Name = "OnGameRemoved", Description = "When games are removed by hand" },
                new { Value = (int)WebhookEvents.OnDownloadStarted, Name = "OnDownloadStarted", Description = "When a download RetroArr sent starts in the client" },
                new { Value = (int)WebhookEvents.OnDownloadCompleted, Name = "OnDownloadCompleted", Description = "When a download is imported" },
                new { Value = (int)WebhookEvents.OnDownloadFailed, Name = "OnDownloadFailed", Description = "When a download RetroArr sent fails in the client" },
                new { Value = (int)WebhookEvents.OnGameInstalled, Name = "OnGameInstalled", Description = "When a game's installer is started" },
                new { Value = (int)WebhookEvents.OnScanCompleted, Name = "OnScanCompleted", Description = "When a library scan completes" },
                new { Value = (int)WebhookEvents.OnCollectionUpdated, Name = "OnCollectionUpdated", Description = "When a collection is created, changed or deleted" },
                new { Value = (int)WebhookEvents.OnWishlistPriceDropped, Name = "OnWishlistPriceDropped", Description = "When a wishlisted game's price drops" },
                new { Value = (int)WebhookEvents.OnWishlistTargetReached, Name = "OnWishlistTargetReached", Description = "When a wishlisted game hits the configured target price" }
            };

            return Ok(events);
        }

        private static List<string> GetEventsList(WebhookEvents events)
        {
            var list = new List<string>();

            if ((events & WebhookEvents.OnGameAdded) != 0) list.Add("OnGameAdded");
            if ((events & WebhookEvents.OnGameRemoved) != 0) list.Add("OnGameRemoved");
            if ((events & WebhookEvents.OnDownloadStarted) != 0) list.Add("OnDownloadStarted");
            if ((events & WebhookEvents.OnDownloadCompleted) != 0) list.Add("OnDownloadCompleted");
            if ((events & WebhookEvents.OnDownloadFailed) != 0) list.Add("OnDownloadFailed");
            if ((events & WebhookEvents.OnGameInstalled) != 0) list.Add("OnGameInstalled");
            if ((events & WebhookEvents.OnScanCompleted) != 0) list.Add("OnScanCompleted");
            if ((events & WebhookEvents.OnCollectionUpdated) != 0) list.Add("OnCollectionUpdated");
            if ((events & WebhookEvents.OnWishlistPriceDropped) != 0) list.Add("OnWishlistPriceDropped");
            if ((events & WebhookEvents.OnWishlistTargetReached) != 0) list.Add("OnWishlistTargetReached");

            return list;
        }
    }

    // Limits as the Webhooks columns, so a long value is a 400 and not a database error
    public class CreateWebhookRequest
    {
        [MaxLength(100)]
        public string Name { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        [MaxLength(10)]
        public string? Method { get; set; }
        public string? Headers { get; set; }
        public string? PayloadTemplate { get; set; }
        public WebhookEvents Events { get; set; }
        public bool? Enabled { get; set; }
    }

    public class UpdateWebhookRequest
    {
        [MaxLength(100)]
        public string? Name { get; set; }
        public string? Url { get; set; }
        [MaxLength(10)]
        public string? Method { get; set; }
        public string? Headers { get; set; }
        public string? PayloadTemplate { get; set; }
        public WebhookEvents? Events { get; set; }
        public bool? Enabled { get; set; }
    }
}
