using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RetroArr.Core.Configuration;
using RetroArr.Core.Games;

namespace RetroArr.Core.Search
{
    // Newznab categories the manual release search sends. null = no filter.
    public static class SearchCategories
    {
        private static readonly HashSet<PlatformType> PcTypes = new()
        {
            PlatformType.PC, PlatformType.Windows, PlatformType.Steam, PlatformType.GOG
        };

        // Parent 1000 covers the console sub-categories, the old 1030/1080 were Wii and PS3
        private static readonly HashSet<PlatformType> ConsoleTypes = new()
        {
            PlatformType.Switch, PlatformType.Switch2, PlatformType.PlayStation4, PlatformType.PlayStation5,
            PlatformType.XboxOne, PlatformType.XboxSeriesX,
            PlatformType.NintendoDS, PlatformType.PSP, PlatformType.Wii, PlatformType.Xbox, PlatformType.Xbox360,
            PlatformType.PlayStation3, PlatformType.Nintendo3DS, PlatformType.PSVita, PlatformType.WiiU
        };

        public static int[]? Resolve(SearchCategorySettings settings, Platform? platform)
        {
            if (settings.Mode == "off") return null;
            if (settings.Mode == "custom") return settings.Categories is { Count: > 0 } ids ? ids.ToArray() : null;
            if (platform == null) return null;
            if (PcTypes.Contains(platform.Type)) return new[] { 4000, 4010, 4050 };
            if (ConsoleTypes.Contains(platform.Type)) return new[] { 1000 };
            return null;
        }

        // "1000, 1030" -> [1000, 1030]; anything that is not a positive id is dropped
        public static int[] Parse(string? csv)
        {
            if (string.IsNullOrEmpty(csv)) return Array.Empty<int>();
            return csv.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(c => int.TryParse(c, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)
                .Where(id => id > 0)
                .ToArray();
        }
    }
}
