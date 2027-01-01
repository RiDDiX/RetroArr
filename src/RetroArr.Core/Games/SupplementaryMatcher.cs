using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace RetroArr.Core.Games
{
    // Finds the game an update or DLC lying in a folder of its own beside the Switch games belongs to. Made for one scan:
    // what it read of the games is kept, and nothing of a game is read from disk before a file needs it.
    internal sealed class SupplementaryMatcher
    {
        // Type: "Patch", "DLC", or null when nothing says so or the file looks like the game itself. By: what found the
        // game. Without it Games are those that fit equally well, or none. Sure: the id or the whole title says so.
        internal sealed record Match(string? Type, string? TitleId, List<Game> Games, string? By, bool Sure = false);

        private sealed class Candidate
        {
            public Game Game { get; }
            public string[] Words { get; }
            public string Text { get; }
            public HashSet<string> Initials { get; }
            public HashSet<string> PathIds { get; }
            private readonly Lazy<HashSet<string>> _fileIds;
            public HashSet<string> FileIds => _fileIds.Value;

            public Candidate(Game game, IReadOnlyList<string> roots)
            {
                Game = game;
                Words = WordsOf(_cleaner.CleanGameTitle(game.Title).Title);
                Text = string.Join(' ', Words);
                // "Attack on Titan 2: Final Battle" is aot2 as well as aot2fb
                Initials = Regex.Split(game.Title, @":| [-–] ").Append(game.Title)
                    .Select(part => string.Concat(WordsOf(part).Select(w => char.IsDigit(w[0]) ? w : w[..1]))).ToHashSet();
                PathIds = BaseIds(new[] { LibraryPaths.BelowRoot(game.Path, roots), LibraryPaths.BelowRoot(game.ExecutablePath, roots) });
                _fileIds = new(() => ReadFileIds(game, roots));
            }
        }

        private static readonly TitleCleanerService _cleaner = new();
        private static readonly Regex _titleId = new(@"(?<![0-9A-F])[0-9A-F]{16}(?![0-9A-F])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex _version = new(@"(?<![\p{L}\p{N}])v(\d{1,10})(?![\p{L}\p{N}.])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly EnumerationOptions _allFiles = new() { RecurseSubdirectories = true };
        private static readonly Dictionary<string, string> _roman = new()
        {
            ["ii"] = "2", ["iii"] = "3", ["iv"] = "4", ["vi"] = "6", ["vii"] = "7", ["viii"] = "8", ["ix"] = "9",
            ["xi"] = "11", ["xii"] = "12", ["xiii"] = "13", ["xiv"] = "14", ["xv"] = "15", ["xvi"] = "16"
        };

        private readonly Lazy<ILookup<int, Candidate>> _games;

        public SupplementaryMatcher(IEnumerable<Game> library, IReadOnlyList<string> roots)
        {
            _games = new(() => library.Where(g => Platforms.Any(p => p.Id == g.PlatformId) && !string.IsNullOrEmpty(g.Path))
                .Select(g => new Candidate(g, roots)).ToLookup(c => c.Game.PlatformId));
        }

        // Only here each package stands alone. Elsewhere files belong together (the .rap of a .pkg, the parts of an
        // update) and would be torn apart.
        internal static readonly List<Platform> Platforms =
            PlatformDefinitions.AllPlatforms.Where(p => p.Type is PlatformType.Switch or PlatformType.Switch2).ToList();

        // folder: the update folder the file lies in, directly or below it; platformId: the platform whose folder has it
        public Match Find(string file, string folder, int platformId)
        {
            var info = _cleaner.ClassifySupplementaryContent(Path.GetFileName(file));
            // Left in the name, digits of the id or the version would count as another part of the series
            var plain = _titleId.Replace(Path.GetFileName(file), "");
            if (info.Version != null) plain = plain.Replace(info.Version, "");
            var title = _cleaner.ClassifySupplementaryContent(plain).CleanParentTitle;
            var (ids, contents) = info.TitleId != null ? (new List<string> { info.TitleId }, 1) : SwitchPackage.Read(file);
            // A cartridge image is the game, whatever update is in it. So may be a package with more contents than tickets
            // (a cartridge dump has none), and an .nup, which usually holds the game too and can't be looked into.
            var mayBeGame = contents > Math.Max(ids.Count, 1)
                || Path.GetExtension(file).ToLowerInvariant() is ".xci" or ".xcz" || (ids.Count == 0 && Path.GetExtension(file).Equals(".nup", StringComparison.OrdinalIgnoreCase));
            var type = mayBeGame ? null : TypeOf(info, ids);
            var bases = BaseIds(ids);
            if (type == null || bases.Count > 1) return new(null, ids.FirstOrDefault(), new(), null);
            var (id, titleId) = (bases.FirstOrDefault(), ids.FirstOrDefault());

            var found = id == null ? new() : ById(id, platformId);
            if (found.Count == 1) return new(type, titleId, Games(found), "title id", true);

            // A game known to have another title id is not it, however alike the names are
            var all = _games.Value[platformId].ToList();
            var pool = found.Count > 0 ? found : all.Where(c => id == null || Ids(c).Count == 0 || Ids(c).Contains(id)).ToList();
            var tied = found.Count > 0;
            var name = WordsOf(title);
            var folders = Folders(file, folder).ToList();

            // The same title first. Where the folder names one game and the file another, neither is proposed.
            var inFolder = folders.Select(f => (f.Raw, Games: Same(f.Words, pool))).FirstOrDefault(f => f.Games.Count > 0);
            var inName = Same(name, pool);
            if (inFolder.Games != null && inName.Count == 0 && inFolder.Games.All(c => IsAnotherPart(name, c.Words))) return new(type, titleId, new(), null);
            var same = Agreed(inFolder.Games ?? new(), inName);
            if (same.Count > 1) return new(type, titleId, Games(same), null);
            if (same.Count == 1)
            {
                var (by, raw) = inFolder.Games != null ? ("folder name", inFolder.Raw) : ("title", Path.GetFileNameWithoutExtension(file));
                return IsWhole(raw, same[0]) ? new(type, titleId, Games(same), by, true) : new(type, titleId, Games(same), by + NotExact);
            }

            // "Doom Eternal" starts like Doom, and may not be in the library itself: no more than a suggestion
            var nearFolder = folders.Select(f => StartsAs(f.Words, pool)).FirstOrDefault(g => g.Count > 0) ?? new();
            var nearName = StartsAs(name, pool);
            var near = Agreed(nearFolder, nearName.Count > 0 ? nearName : Alike(name, pool));
            if (near.Count == 1) return new(type, titleId, Games(near), (nearFolder.Count > 0 ? "folder name" : "title") + NotExact);
            if (near.Count > 1) (pool, tied) = (near, true);

            foreach (var words in folders.Select(f => f.Words).Prepend(name))
            {
                var hits = ByInitials(words, all);
                if (hits.Count == 1 && pool.Contains(hits[0])) return new(type, titleId, Games(hits), "initials");
                if (hits.Count > 1 && !tied) (pool, tied) = (hits, true);
            }
            return new(type, titleId, tied ? Games(pool) : new(), null);
        }

        private const string NotExact = ", not an exact match";

        // What both say, else what one says, else all of them: they contradict each other
        private static List<Candidate> Agreed(List<Candidate> a, List<Candidate> b)
        {
            var both = a.Intersect(b).ToList();
            return both.Count > 0 ? both : a.Concat(b).ToList();
        }

        private static List<Game> Games(List<Candidate> found) => found.Select(c => c.Game).ToList();

        private static string? TypeOf(TitleCleanerService.SupplementaryContentInfo info, List<string> ids)
        {
            if (ids.Count > 0)
            {
                var types = ids.Select(TitleCleanerService.SwitchContentType).Distinct().ToList();
                return types.Count == 1 && types[0] != "Main" ? types[0] : null;
            }
            if (info.FileType != "Main") return info.FileType;
            // Nintendo counts versions in steps of 65536 and the release itself is v0. A dump that has the update in it
            // ("Game + Update [v65536]") is the game.
            var name = info.ContentName ?? "";
            return _version.Matches(name).Any(v => long.Parse(v.Groups[1].Value) is > 0 and var version && version % 65536 == 0)
                && !TitleCleanerService.NamesABundle(name) ? "Patch" : null;
        }

        private static HashSet<string> BaseIds(IEnumerable<string?> names) =>
            names.OfType<string>().SelectMany(n => _titleId.Matches(n)).Select(m => TitleCleanerService.ExtractBaseSwitchTitleId(m.Value)!).ToHashSet();

        private static HashSet<string> Ids(Candidate c) => c.PathIds.Count > 0 ? c.PathIds : c.FileIds;

        // The platform's own games first. What is read from disk comes after what the library knows.
        private List<Candidate> ById(string id, int platformId)
        {
            foreach (var platform in Platforms.OrderBy(p => p.Id != platformId))
            {
                var games = _games.Value[platform.Id];
                var found = games.Where(c => c.PathIds.Contains(id)).ToList();
                if (found.Count == 0) found = games.Where(c => Ids(c).Contains(id)).ToList();
                if (found.Count > 0) return found;
            }
            return new();
        }

        // By the names of the game's packages, else by the first one that has a ticket
        private static HashSet<string> ReadFileIds(Game game, IReadOnlyList<string> roots)
        {
            try
            {
                var shared = MediaScannerService.IsSharedFolder(Path.TrimEndingDirectorySeparator(Path.GetFullPath(game.Path!)), roots);
                var files = Directory.Exists(game.Path) && !shared
                    ? Directory.EnumerateFiles(game.Path, "*", _allFiles).Where(f => SwitchPackage.IsPackage(f) && !MediaScannerService.InSupplementaryFolder(f, game.Path)).ToList()
                    : new[] { game.Path!, game.ExecutablePath ?? "" }.Where(f => SwitchPackage.IsPackage(f) && File.Exists(f)).Distinct().ToList();
                var ids = BaseIds(files.Select(Path.GetFileName));
                return ids.Count > 0 ? ids : files.Select(f => BaseIds(SwitchPackage.Read(f).TitleIds)).FirstOrDefault(i => i.Count > 0) ?? new();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return new(); }
        }

        // The names of the folders between the update folder and the file, the nearest first: "Patches+DLCs/Bayonetta 3/DLC"
        private static IEnumerable<(string Raw, string[] Words)> Folders(string file, string folder) =>
            Path.GetRelativePath(folder, Path.GetDirectoryName(file)!).Split(Path.DirectorySeparatorChar).AsEnumerable().Reverse()
                .Where(f => f != "." && !MediaScannerService.IsSupplementaryFolder(f))
                .Select(f => (f, WordsOf(_cleaner.ClassifySupplementaryContent(f).CleanParentTitle)));

        // "Pokémon: Let's Go" and "pokemon_lets_go" have the same words, "Final Fantasy VII" and "final fantasy 7" too
        private static string[] WordsOf(string? title) =>
            Regex.Replace(Regex.Replace(TitleCleanerService.NormalizeDiacritics(title ?? "").ToLowerInvariant(), "['’`]", ""), @"[^\p{L}\p{N}]+", " ")
                .Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => _roman.GetValueOrDefault(w, w)).ToArray();

        // What tells a sequel from the game before it: "Bayonetta 3", "Mega Man X"
        private static bool IsNumber(string word) => char.IsDigit(word[0]) || word is "v" or "x";
        private static IEnumerable<string> Numbers(string[] words) => words.Where((w, i) => IsNumber(w) && (i > 0 || char.IsDigit(w[0])));

        private static List<Candidate> Same(string[] name, List<Candidate> games)
        {
            var text = string.Join(' ', name);
            return text.Length < 3 ? new() : games.Where(c => c.Text == text).ToList();
        }

        // The cleaner takes "Remastered" and "(Demo)" off a title: without them in both names they may be two games
        private static bool IsWhole(string raw, Candidate game)
        {
            var (words, title) = (WordsOf(raw), string.Join(' ', WordsOf(game.Game.Title)));
            return (title == game.Text || $" {string.Join(' ', words)} ".Contains($" {title} ", StringComparison.Ordinal))
                && !words.Except(WordsOf(game.Game.Title)).Any(w => w is "demo" or "trial");
        }

        // A file "Hades II Update" in a folder "Hades" is none of Hades
        private static bool IsAnotherPart(string[] name, string[] game)
        {
            int At(string[] words) => Array.FindIndex(words, 1, words.Length - 1, IsNumber);
            if (name.Length == 0 || At(name) is var at && at < 0) return false;
            var part = At(game);
            return name.Take(at).SequenceEqual(part < 0 ? game : game.Take(part)) && (part < 0 || game[part] != name[at]);
        }

        // The longest title the name starts with. Another number is another game: an update of Bayonetta 3 is none of Bayonetta 2.
        private static List<Candidate> StartsAs(string[] name, List<Candidate> games)
        {
            var text = string.Join(' ', name);
            var named = games.Where(c => c.Text.Length >= 3 && text.StartsWith(c.Text + " ", StringComparison.Ordinal) && !IsNumber(name[c.Words.Length])).ToList();
            return named.Where(c => c.Text.Length == named.Max(n => n.Text.Length)).ToList();
        }

        // The most alike, as the scan compares them
        private static List<Candidate> Alike(string[] name, List<Candidate> games)
        {
            var text = string.Join(' ', name);
            if (text.Length < 3) return new();
            var scored = games.Where(c => c.Text.Length >= 3 && Numbers(name).SequenceEqual(Numbers(c.Words)))
                .Select(c => (Game: c, Score: MediaScannerService.ParentTitleScore(text, c.Text))).Where(s => s.Score >= 0.75).ToList();
            return scored.Where(s => s.Score == scored.Max(o => o.Score)).Select(s => s.Game).ToList();
        }

        // "aot2_costume_dlc" and "aot 2 costume dlc" start with the initials of "Attack on Titan 2"
        private static List<Candidate> ByInitials(string[] name, List<Candidate> games)
        {
            if (name.Length == 0) return new();
            var initials = name.Length > 1 && name[1].All(char.IsDigit) && !name[0].Any(char.IsDigit) ? name[0] + name[1] : name[0];
            return initials.Length < 3 ? new() : games.Where(c => c.Initials.Contains(initials)).ToList();
        }
    }
}
