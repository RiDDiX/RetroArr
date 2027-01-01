using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace RetroArr.Core.Games
{
    // The header of an .nsp or .nsz, which is not encrypted: a PFS0 with "PFS0", the number of files, the size of their
    // names, 4 unused bytes, 24 bytes for each file (offset, size, where its name starts) and then the names
    internal static class SwitchPackage
    {
        private static readonly string[] _extensions = { ".nsp", ".nsz", ".xci", ".xcz", ".nup" };

        // A real one has a handful of files, one with hundreds of DLC a few thousand
        private const int MaxFiles = 16384;
        private const int MaxNames = 1 << 20;

        // A ticket is named after its rights id: 16 digits title id, 16 digits with the key generation at the end
        private static readonly Regex _ticket = new(@"^([0-9a-f]{16})[0-9a-f]{16}\.tik$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        internal static bool IsPackage(string file) => _extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase);

        // The title ids its tickets name, and how many contents (game, update, DLC) it holds: each has a .cnmt.nca, but only
        // those from the eShop a ticket. Nothing for anything that is no whole PFS0.
        internal static (List<string> TitleIds, int Contents) Read(string file)
        {
            var ids = new List<string>();
            var contents = 0;
            if (Path.GetExtension(file).ToLowerInvariant() is not (".nsp" or ".nsz")) return (ids, 0);
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var header = new byte[16];
                if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length || !header.AsSpan(0, 4).SequenceEqual("PFS0"u8)) return (ids, 0);
                var files = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
                var names = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
                if (files > MaxFiles || names > MaxNames) return (ids, 0);

                var table = new byte[files * 24 + names];
                if (stream.ReadAtLeast(table, table.Length, throwOnEndOfStream: false) < table.Length) return (ids, 0);
                for (var i = 0; i < files; i++)
                {
                    var start = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(i * 24 + 16));
                    if (start >= names) continue;
                    var name = table.AsSpan((int)(files * 24 + start));
                    var end = name.IndexOf((byte)0);
                    var text = Encoding.ASCII.GetString(name[..Math.Min(end < 0 ? name.Length : end, 64)]);
                    if (text.EndsWith(".cnmt.nca", StringComparison.OrdinalIgnoreCase)) contents++;
                    var ticket = _ticket.Match(text);
                    if (ticket.Success) ids.Add(ticket.Groups[1].Value.ToUpperInvariant());
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { }
            return (ids.Distinct().ToList(), contents);
        }
    }
}
