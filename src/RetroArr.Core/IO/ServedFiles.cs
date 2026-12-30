using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RetroArr.Core.IO
{
    // Whether a file may go out over HTTP is decided by where it really lies, so links are followed first
    public static class ServedFiles
    {
        // A link may lead to another disk, but only to a file of a right type that is not private
        public static bool MayServe(string path, IEnumerable<string> extensions, Func<string, bool> isPrivate)
        {
            try
            {
                var real = RealPath(path);
                return File.Exists(real) && extensions.Contains(Path.GetExtension(real), StringComparer.OrdinalIgnoreCase) && !isPrivate(real);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        // The full path with every link on the way followed, one name at a time as the system does it
        public static string RealPath(string path)
        {
            var links = 0;
            return Follow(Path.GetFullPath(path));

            string Follow(string path)
            {
                var real = Path.GetPathRoot(path)!;
                foreach (var name in path[real.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                {
                    var parent = real;
                    real = Path.GetFullPath(Path.Combine(parent, name));
                    if (new FileInfo(real).LinkTarget is not { } target) continue;
                    if (++links > 40) throw new IOException($"Too many links: {path}"); // the limit of Linux, a circle never ends
                    real = Follow(Path.Combine(parent, target));
                }
                return real;
            }
        }

        public static bool IsInside(string filePath, string? folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return false;
            try
            {
                var fullFile = Path.GetFullPath(filePath);
                var fullRoot = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                return fullFile.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)
                    || fullFile.Equals(fullRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
    }
}
