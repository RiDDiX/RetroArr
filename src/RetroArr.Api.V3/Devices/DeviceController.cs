using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using RetroArr.Core.Configuration;
using RetroArr.Core.Data;
using RetroArr.Core.Games;
using RetroArr.Core.Sync;

namespace RetroArr.Api.V3.Devices
{
    // The devices that sync their games from here. The devices themselves only get to SyncController.
    [ApiController]
    [Route("api/v3/[controller]")]
    public class DeviceController : ControllerBase
    {
        private static readonly NLog.Logger _logger = NLog.LogManager.GetLogger(RetroArr.Core.Logging.AppLoggerService.General);
        private readonly RetroArrDbContext _context;
        private readonly ApiKeyService _apiKeyService;
        private readonly MediaScannerService _scanner;

        public DeviceController(RetroArrDbContext context, ApiKeyService apiKeyService, MediaScannerService scanner)
        {
            _scanner = scanner;
            _context = context;
            _apiKeyService = apiKeyService;
        }

        // While the library goes to another database, and until RetroArr uses that one, a change here would be lost there:
        // a withdrawn access would be back
        private ConflictObjectResult? Moving() => _scanner.ScanHold == null ? null
            : Conflict(new { message = "The library is being moved to another database. Change devices after RetroArr has restarted." });

        private static object View(SyncDevice device, DateTime now) => new
        {
            device.Id,
            device.Name,
            Paired = device.TokenHash != null,
            device.PairedAt,
            // A code that waits for the device
            PairingExpiresAt = device.PairingCodeHash != null && device.PairingExpiresAt > now ? device.PairingExpiresAt : null,
            device.LastSeenAt,
            CollectionIds = device.Collections.Select(c => c.CollectionId).Order(),
            BiosFiles = device.BiosFiles.Select(f => f.FileName).Order(StringComparer.OrdinalIgnoreCase)
        };

        private IQueryable<SyncDevice> Devices => _context.SyncDevices.Include(d => d.Collections).Include(d => d.BiosFiles).AsSplitQuery();

        [HttpGet]
        public async Task<ActionResult> GetAll()
        {
            var now = DateTime.UtcNow;
            return Ok((await Devices.AsNoTracking().OrderBy(d => d.Id).ToListAsync()).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).Select(d => View(d, now)));
        }

        [HttpPost]
        public async Task<ActionResult> Create([FromBody] DeviceRequest request)
        {
            if (Moving() is { } moving) return moving;
            var device = new SyncDevice();
            if (await ApplyAsync(device, request) is { } error) return BadRequest(new { message = error });
            _context.SyncDevices.Add(device);
            return await SaveAsync(device);
        }

        [HttpPut("{id}")]
        public async Task<ActionResult> Update(int id, [FromBody] DeviceRequest request)
        {
            if (Moving() is { } moving) return moving;
            var device = await Devices.FirstOrDefaultAsync(d => d.Id == id);
            if (device == null) return NotFound();
            if (await ApplyAsync(device, request) is { } error) return BadRequest(new { message = error });
            return await SaveAsync(device);
        }

        private async Task<ActionResult> SaveAsync(SyncDevice device)
        {
            try
            {
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                // The device or one of its collections was deleted after the check
                return Conflict(new { message = "The device was changed at the same moment. Try again." });
            }
            return Ok(View(device, DateTime.UtcNow));
        }

        // What the request leaves out stays. Returns what is wrong with it.
        private async Task<string?> ApplyAsync(SyncDevice device, DeviceRequest request)
        {
            var name = (request.Name ?? device.Name).Trim();
            if (name.Length == 0) return "The device needs a name.";
            device.Name = name;

            if (request.CollectionIds != null)
            {
                var ids = request.CollectionIds.Distinct().ToList();
                if (await _context.Collections.CountAsync(c => ids.Contains(c.Id)) != ids.Count) return "One of the collections does not exist.";
                device.Collections.RemoveAll(c => !ids.Contains(c.CollectionId));
                device.Collections.AddRange(ids.Except(device.Collections.Select(c => c.CollectionId)).ToList().Select(c => new SyncDeviceCollection { CollectionId = c }));
            }
            if (request.BiosFiles != null)
            {
                // By the name RetroArr knows them, whatever case the request has
                var names = request.BiosFiles.Select(n => BiosFiles.Known.TryGetValue(n, out var known) ? known : null).Distinct().ToList();
                if (names.Contains(null)) return "One of the files is no BIOS file RetroArr knows.";
                device.BiosFiles.RemoveAll(f => !names.Contains(f.FileName));
                device.BiosFiles.AddRange(names.Except(device.BiosFiles.Select(f => f.FileName)).ToList().Select(n => new SyncDeviceBiosFile { FileName = n! }));
            }
            return null;
        }

        // The code is only in this answer. A paired device keeps its access until the code is used.
        [HttpPost("{id}/pairing-code")]
        public async Task<ActionResult> CreatePairingCode(int id)
        {
            if (Moving() is { } moving) return moving;
            var code = DeviceSecrets.NewCode();
            var check = DeviceSecrets.CheckCode(code, _apiKeyService.GetApiKey());
            var expiresAt = DateTime.UtcNow + DeviceSecrets.CodeLifetime;
            var found = await _context.SyncDevices.Where(d => d.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.PairingCodeHash, check).SetProperty(d => d.PairingExpiresAt, expiresAt));
            return found == 0 ? NotFound() : Ok(new { code, expiresAt });
        }

        [HttpPost("{id}/revoke")]
        public async Task<ActionResult> Revoke(int id)
        {
            if (Moving() is { } moving) return moving;
            var found = await _context.SyncDevices.Where(d => d.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.TokenHash, (string?)null).SetProperty(d => d.PairedAt, (DateTime?)null)
                    .SetProperty(d => d.PairingCodeHash, (string?)null).SetProperty(d => d.PairingExpiresAt, (DateTime?)null));
            if (found == 0) return NotFound();
            _logger.Info($"[Sync] Access of device {id} withdrawn");
            return NoContent();
        }

        [HttpDelete("{id}")]
        public async Task<ActionResult> Delete(int id)
        {
            if (Moving() is { } moving) return moving;
            var found = await _context.SyncDevices.Where(d => d.Id == id).ExecuteDeleteAsync();
            return found == 0 ? NotFound() : NoContent();
        }
    }

    public class DeviceRequest
    {
        [MaxLength(100)]
        public string? Name { get; set; }
        public List<int>? CollectionIds { get; set; }
        public List<string>? BiosFiles { get; set; }
    }
}
