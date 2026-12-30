using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RetroArr.Core.Configuration;
using RetroArr.Core.IO;

namespace RetroArr.Core.Games
{
    // The BIOS files RetroArr knows by name, and where they lie
    public class BiosFiles
    {
        private static readonly NLog.Logger _logger = NLog.LogManager.GetLogger(Logging.AppLoggerService.General);

        // BIOS files by PlatformDefinitions.Id, under the names the platform's core opens
        public static readonly IReadOnlyDictionary<int, string[]> ByPlatform = new Dictionary<int, string[]>
        {
            { 20, new[] { "scph5500.bin", "scph5501.bin", "scph5502.bin", "scph7001.bin", "scph1001.bin", "scph101.bin", "psxonpsp660.bin", "ps1_rom.bin" } },
            { 48, new[] { "disksys.rom" } },
            { 50, new[] { "gb_bios.bin" } },
            { 51, new[] { "gbc_bios.bin" } },
            { 52, new[] { "gba_bios.bin" } },
            { 53, new[] { "bios7.bin", "bios9.bin", "firmware.bin" } },
            { 63, new[] { "bios_CD_U.bin", "bios_CD_E.bin", "bios_CD_J.bin" } },
            { 66, new[] { "saturn_bios.bin", "sega_101.bin", "mpr-17933.bin" } },
            { 81, new[] { "5200.rom" } },
            { 82, new[] { "7800 BIOS (U).rom", "7800 BIOS (E).rom" } },
            { 85, new[] { "lynxboot.img" } },
            { 90, new[] { "syscard3.pce" } },
            { 100, new[] { "neogeo.zip" } },
        };

        // Whitelist of BIOS filenames that can be served. Anything else is rejected.
        public static readonly HashSet<string> Known = new(ByPlatform.Values.SelectMany(f => f), StringComparer.OrdinalIgnoreCase)
        {
            // No core of the player opens these
            "sgb_bios.bin", "mpr-18811-mx1.bin", "mpr-19367-mx1.bin",
            "3do_bios.bin", "PSP_bios.bin", "pcfx.rom", "pce-cd-bios.bin"
        };

        private readonly ConfigurationService _configService;

        public BiosFiles(ConfigurationService configService)
        {
            _configService = configService;
        }

        public string EmulatorJsPath => Environment.GetEnvironmentVariable("RetroArr_EMULATORJS_PATH")
            ?? Path.Combine(_configService.GetConfigDirectory(), "emulatorjs");

        // The configured folder first; older versions reported the one below emulatorjs
        public string[] Directories()
        {
            var mediaSettings = _configService.LoadMediaSettings();
            var biosDir = string.IsNullOrWhiteSpace(mediaSettings.BiosPath)
                ? Path.Combine(_configService.GetConfigDirectory(), "bios")
                : mediaSettings.BiosPath;
            return new[] { biosDir, Path.Combine(EmulatorJsPath, "bios") }.Distinct().ToArray();
        }

        // The BIOS files of each folder, read once per request
        public List<string[]> ReadFolders(string[] dirs)
        {
            var isPrivate = PrivateFiles();
            return dirs.Select(dir =>
            {
                try
                {
                    return Directory.GetFiles(dir).Where(f => Known.Contains(Path.GetFileName(f)) && ServedFiles.IsInside(f, dir)
                        && ServedFiles.MayServe(f, new[] { Path.GetExtension(f) }, isPrivate)).ToArray();
                }
                catch (DirectoryNotFoundException) { return Array.Empty<string>(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.Warn($"[EmulatorJS] Could not read the BIOS folder {dir}: {ex.Message}");
                    return Array.Empty<string>();
                }
            }).ToList();
        }

        // Dumps are often named in capitals. In one folder the exact name wins.
        public static string? Find(List<string[]> folders, string filename) =>
            folders.Select(files => files
                    .Where(f => Path.GetFileName(f).Equals(filename, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(f => Path.GetFileName(f) == filename).FirstOrDefault())
                .FirstOrDefault(f => f != null);

        // Tells whether a real path is in the config folder. The BIOS folders and a library in there are open.
        public Func<string, bool> PrivateFiles()
        {
            var config = ServedFiles.RealPath(_configService.GetConfigDirectory());
            var open = Directories().Append(_configService.LoadMediaSettings().FolderPath)
                .Where(Directory.Exists).Select(dir => ServedFiles.RealPath(dir)).Where(dir => ServedFiles.IsInside(dir, config)).ToList();
            return file => ServedFiles.IsInside(file, config) && !open.Any(dir => ServedFiles.IsInside(file, dir));
        }
    }
}
