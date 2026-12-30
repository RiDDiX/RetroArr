using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using RetroArr.Core.Games;
using RetroArr.Core.IO;
using RetroArr.Core.Rename;

namespace RetroArr.Core.Sync
{
    public enum SyncSetType { Single, Cue, Gdi, Playlist, Discs, Parts }

    // The worst one counts
    public enum SyncState { Ready, Hashing, Incomplete, Unsupported, Missing }

    public record SyncProblem(string Code, string Message, string? File = null);

    // What the sync reads of a game
    public record SyncGame(int Id, int PlatformId, string? Path, string? ExecutablePath, bool HasExtras = false);

    public class SyncFile
    {
        // Names the file within its game, the same as long as it stays where it is beside the others
        public string Key { get; init; } = string.Empty;
        // Where it goes on the device, below the platform's folder
        public string Path { get; init; } = string.Empty;
        // Where it lies here, with links followed. Never part of an answer.
        public string FullPath { get; init; } = string.Empty;
        public long Size { get; init; }
        public long ChangedTicks { get; init; }
        public string? Sha256 { get; set; }
    }

    // The files a device needs for a game, the one an emulator opens last
    public class GameSet
    {
        public SyncSetType Type { get; set; }
        public SyncState State { get; set; }
        public List<SyncFile> Files { get; } = new();
        public List<SyncProblem> Problems { get; } = new();

        public void Report(SyncState state, string code, string message, string? file = null)
        {
            if (state > State) State = state;
            var problem = new SyncProblem(code, message, file);
            if (!Problems.Contains(problem)) Problems.Add(problem);
        }

        // Changes with every path and content of the set; null while a checksum is missing
        public string? Version()
        {
            if (State != SyncState.Ready || Files.Any(f => f.Sha256 == null)) return null;
            var content = Files[^1].Path + "\n" + string.Join("\n", Files.Select(f => f.Sha256 + " " + f.Path).OrderBy(l => l, StringComparer.Ordinal));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
        }
    }

    // Finds the files of games for a device. One instance serves one request, so a folder is read once for all of them.
    public class GameSetBuilder
    {
        // "(Disc 1)", "(Disk 1 of 2)", "(Disk 1 Side A)", "[CD2]", but not "(CD32)" or "(Side Story)"
        private static readonly Regex _discToken = new(
            @"(?<=[(\[][^()\[\]]*)(?<!\p{L})(?:(?:dis[ck]|side|tape)\s*(?<n>[0-9]{1,2}|[a-h])|cd\s*(?<n>[0-9]))(?![0-9])(?:\s*of\s*(?<of>[0-9]{1,2}|[a-h]))?(?![\p{L}0-9])(?=[^()\[\]]*[)\]])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        // "Game - Disc 1", "Game CD1 (USA)", "Game_Disc_1.part1", but not the 54th "Demo Disc 54" of a magazine
        private static readonly Regex _bareDisc = new(
            @"^(?<name>.*[^\s._-])(?<!(?<!\p{L})demo)[\s._-]+(?:dis[ck][\s._-]*(?<n>[0-9]{1,2})|cd[\s._-]*(?<n>[0-9]))(?:\s*of\s*(?<of>[0-9]{1,2}))?(?<label>(?:\s*[(\[]|\.part[0-9]).*)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        // "Disc 1", "cd2", but not the platform folder "cd32"
        private static readonly Regex _discFolder = new(@"^(?:dis[ck][\s._-]*(?<n>[0-9]{1,2})|cd[\s._-]*(?<n>[0-9]))$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex _trackToken = new(@"\s*[(\[]Track\s*[0-9]+[)\]]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        // Game.rar goes on in Game.r00 and after Game.r99 in Game.s00, Game.zip in Game.z01 and Game.wbfs in Game.wbf1
        private static readonly Regex _volume = new(@"^\.(?:(?<rar>[rs])|(?<zip>z)|(?<wbfs>wbf)(?=[1-9]$))(?<n>[0-9]{1,2})$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex _tags = new(@"\([^()]*\)|\[[^\[\]]*\]", RegexOptions.Compiled);

        // Files that have others beside them; a cartridge's folder need not be read
        private static readonly string[] _imageTypes = { ".cue", ".gdi", ".ccd", ".img", ".bin", ".iso", ".mds", ".mdf", ".toc", ".chd", ".pbp", ".rar", ".zip", ".wbfs" };

        // What a cue or gdi names, and the library may have in place of it
        private static readonly string[] _dataTypes = { ".bin", ".img", ".iso", ".raw", ".wav" };

        // What cues, gdis and playlists name besides the types of the platform
        private static readonly string[] _trackTypes =
            { ".m3u", ".cue", ".gdi", ".ccd", ".mds", ".toc", ".bin", ".img", ".iso", ".mdf", ".raw", ".sub", ".sbi", ".wav", ".ogg", ".mp3", ".flac" };

        private readonly IReadOnlyList<string> _roots;
        private readonly Func<string, bool> _isPrivate;
        private readonly Dictionary<string, ILookup<string, string>> _listings = new(StringComparer.Ordinal);

        // isPrivate: tells whether a real path may never go out, BiosFiles.PrivateFiles
        public GameSetBuilder(IReadOnlyList<string> roots, Func<string, bool> isPrivate)
        {
            _roots = roots;
            _isPrivate = isPrivate;
        }

        public GameSet Build(SyncGame game)
        {
            var set = new GameSet();
            try
            {
                Fill(set, game);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                set.Report(SyncState.Incomplete, "unreadable", "RetroArr can't read the game's folder.");
            }
            if (set.State >= SyncState.Unsupported) set.Files.Clear();
            return set;
        }

        private void Fill(GameSet set, SyncGame game)
        {
            PlatformDefinitions.PlatformDictionary.TryGetValue(game.PlatformId, out var platform);
            var types = MediaScannerService.ImageTypes(platform);
            var main = FindMain(set, game, platform, types);
            if (main == null) return;

            if (LibraryPaths.BelowRoot(main, _roots) == null)
            {
                set.Report(SyncState.Unsupported, "outside_library", "The game's files are outside the library folders.");
                return;
            }
            if (MediaScannerService.IsBios(main))
            {
                set.Report(SyncState.Unsupported, "bios_file", "This is a BIOS file. BIOS files are released on their own.", Path.GetFileName(main));
                return;
            }

            // An archive in parts is opened by its first one
            if (PartOf(main) is { Number: not 1 })
                main = FileSetResolver.Resolve(main, _listings).CompanionFiles.FirstOrDefault(f => PartOf(f)?.Number == 1) ?? main;
            var folder = SetFolder(main);
            if (_imageTypes.Contains(Ext(main)) || Disc(main) != null || folder != Path.GetDirectoryName(main))
                main = Playlist(Descriptor(main), folder);
            var sets = Discs(set, main, folder).Select(disc => FileSetResolver.Resolve(disc, _listings)).ToList();
            main = sets[0].PrimaryFile;
            CheckReferences(set, sets, folder);

            // What the resolver adds by the name alone may be a save or a cover, and it takes names in another case for one
            var files = sets.SelectMany(s => s.References.Select(r => r.File).OfType<string>().Concat(s.CompanionFiles.Where(f => PartOf(f) != null)).Prepend(s.PrimaryFile))
                .Select(Path.GetFullPath).Distinct(StringComparer.Ordinal).ToList();
            files.AddRange(files.Where(f => _imageTypes.Contains(Ext(f))).SelectMany(Beside).Except(files, StringComparer.Ordinal).ToList());

            CheckParts(set, files);
            CheckTracks(set, main);

            var allTypes = types.Concat(_trackTypes).Concat(files.Select(Ext).Where(e => _volume.IsMatch(e))).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var single = files.Count == 1;
            var place = Place(main, folder, platform, single);
            foreach (var file in files.OrderBy(f => f == main ? 2 : Ext(f) is ".m3u" or ".cue" or ".gdi" or ".ccd" or ".mds" or ".toc" ? 1 : 0))
                Add(set, file, folder, place, single, allTypes);

            foreach (var twins in set.Files.GroupBy(f => f.Path.Normalize().ToUpperInvariant()).Where(g => g.Count() > 1))
                set.Report(SyncState.Unsupported, "name_collision", "Two files of the game differ only in case or in the way accents are written.", twins.First().Path);

            set.Type = sets.Count > 1 ? SyncSetType.Discs : Ext(main) switch
            {
                ".m3u" => SyncSetType.Playlist,
                ".cue" => SyncSetType.Cue,
                ".gdi" => SyncSetType.Gdi,
                _ => single ? SyncSetType.Single : SyncSetType.Parts
            };
            if (game.HasExtras) set.Report(SyncState.Ready, "extras_not_included", "Updates and DLC of the game are not part of the sync.");
            if (FileRenamer.IsRomsetPlatform(platform))
                set.Report(SyncState.Ready, "arcade_set", "Arcade games can need more files: the parent set, a BIOS archive or a CHD.");
        }

        // The file the library entry stands for. Null when there is none to send, which is reported.
        private string? FindMain(GameSet set, SyncGame game, Platform? platform, HashSet<string> types)
        {
            var path = string.IsNullOrEmpty(game.Path) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(game.Path));
            var isFolder = Directory.Exists(path);
            var main = path;
            if (isFolder)
            {
                main = !string.IsNullOrEmpty(game.ExecutablePath) && File.Exists(game.ExecutablePath) && ServedFiles.IsInside(game.ExecutablePath, path)
                    ? Path.GetFullPath(game.ExecutablePath) : null;
                // Which file starts a program is not to be seen by its type
                if (main == null && !MediaScannerService.IsSharedFolder(path!, _roots))
                {
                    var files = FilesIn(path!, platform, 0)
                        .Where(f => !Path.GetRelativePath(path!, f).Split(Path.DirectorySeparatorChar).Any(MediaScannerService.IsUpdateOrDlc)).ToList();
                    main = FileRenamer.IsSoftwarePlatform(platform) ? null : files.Where(f => types.Contains(FileRenamer.Extension(f)))
                        .OrderBy(f => Ext(f) switch { ".m3u" => 0, ".cue" => 1, ".gdi" => 2, ".zip" or ".7z" or ".rar" => 4, _ => 3 })
                        .ThenByDescending(f => Ext(f) is ".m3u" or ".cue" or ".gdi" ? 0 : new FileInfo(f).Length)
                        .ThenBy(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                    // Beside a program an archive is only a part of the game
                    if (Ext(main ?? "") is ".zip" or ".7z" or ".rar" or ".pkg" && files.Any(f => Ext(f) is ".xex" or ".xbe" or ".rpx"
                        || Path.GetFileName(f).Equals("EBOOT.BIN", StringComparison.OrdinalIgnoreCase))) main = null;
                    if (main == null && files.Count > 0)
                    {
                        set.Report(SyncState.Unsupported, "folder_game", "The game is a folder of files, not an image or archive.");
                        return null;
                    }
                }
            }
            if (main == null || !File.Exists(ServedFiles.RealPath(main)))
            {
                set.Report(SyncState.Missing, "no_file", "The game has no file in the library, or its share is offline.");
                return null;
            }
            if (types.Contains(FileRenamer.Extension(main))) return main;

            if (isFolder) set.Report(SyncState.Unsupported, "folder_game", "The game is a folder of files, not an image or archive.");
            else set.Report(SyncState.Unsupported, "unsupported_format", "The file is no image or archive RetroArr knows for the platform.", Path.GetFileName(main));
            return null;
        }

        private static IEnumerable<string> FilesIn(string folder, Platform? platform, int depth)
        {
            var known = platform ?? PlatformDefinitions.PlatformDictionary[PlatformDefinitions.UnknownPlatformId];
            // A .bin is no game on every platform, but this one shows that the folder is a program
            var files = Directory.GetFiles(folder).Where(f => Path.GetFileName(f).Equals("EBOOT.BIN", StringComparison.OrdinalIgnoreCase)
                || !MediaScannerService.IsNoGame(f, false, known));
            return depth == 2 ? files : files.Concat(Directory.GetDirectories(folder)
                .Where(d => !MediaScannerService.IsNoGame(d, true, known)).SelectMany(d => FilesIn(d, platform, depth + 1)));
        }

        // The cue, gdi or ccd of an image that the library has by its data file
        private string Descriptor(string main)
        {
            if (Ext(main) == ".m3u") return main;
            var folder = Path.GetDirectoryName(main)!;
            var listing = FileSetResolver.Listing(folder, _listings);
            var stem = Path.GetFileNameWithoutExtension(main);
            List<FileReference> References(string descriptor) => FileSetResolver.Resolve(descriptor, _listings).References;
            bool Names(string descriptor) => References(descriptor).Any(r => r.File == main);
            bool IsComplete(string descriptor) => References(descriptor).All(r => r.File != null);

            // Its tracks were converted into one image, and it was left behind
            if (Ext(main) is ".cue" or ".gdi")
                return References(main).Any(r => r.File != null) ? main
                    : listing[stem].FirstOrDefault(f => Ext(f) is ".chd" or ".iso") ?? main;

            var beside = listing[stem].Concat(listing[_trackToken.Replace(stem, "")]).ToList();
            // A .chd or .iso is complete alone, so the same name is not enough
            var found = beside.FirstOrDefault(f => Ext(f) is ".cue" or ".gdi"
                    && (Ext(main) is ".chd" or ".iso" ? Names(f) : FileSetResolver.Resolve(f, _listings).CompanionFiles.Contains(main)))
                ?? beside.FirstOrDefault(f => Ext(f) == ".ccd" && Ext(main) == ".img");
            if (found != null || !_dataTypes.Contains(Ext(main)) || MediaScannerService.IsSharedFolder(folder, _roots)) return found ?? main;

            // "disc.gdi" of "track03.bin". More than a few of them are of many games, and reading them all for each one takes long.
            var others = listing.SelectMany(f => f).Where(f => Ext(f) is ".cue" or ".gdi").Take(9).ToList();
            return others.Count == 9 ? main : others.Where(Names).Where(f => Ext(main) != ".iso" || IsComplete(f))
                .OrderBy(f => IsComplete(f) ? 0 : 1).ThenBy(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault() ?? main;
        }

        // The folder all files of the set lie in: a "Disc 1" folder has the others beside it
        private static string SetFolder(string main)
        {
            var folder = Path.GetDirectoryName(main)!;
            return _discFolder.IsMatch(Path.GetFileName(folder)) ? Path.GetDirectoryName(folder)! : folder;
        }

        // A playlist named after the game that has the file. One named after a folder of many games is a list of them.
        private string Playlist(string main, string folder)
        {
            if (Ext(main) == ".m3u") return main;
            var stem = Path.GetFileNameWithoutExtension(main);
            return new[] { stem, Disc(main)?.Name ?? stem, MediaScannerService.IsSharedFolder(folder, _roots) ? stem : Path.GetFileName(folder) }.Distinct(StringComparer.OrdinalIgnoreCase)
                .SelectMany(name => FileSetResolver.Listing(folder, _listings)[name])
                .FirstOrDefault(f => Ext(f) == ".m3u" && FileSetResolver.Resolve(f, _listings).CompanionFiles.Contains(main)) ?? main;
        }

        // Name: up to the bracket with the number. Side: the numbers after the first one, "(Disk 1 Side B)". Label: what is left.
        private sealed record DiscFile(string File, string Name, int Number, int Of, string Side, string Label);

        private static DiscFile? Disc(string file)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var numbers = _discToken.Matches(name);
            if (numbers.Count == 0)
                return _bareDisc.Match(name) is { Success: true } bare
                    ? new DiscFile(file, bare.Groups["name"].Value, Number(bare.Groups["n"].Value), Number(bare.Groups["of"].Value), "", bare.Groups["label"].Value) : null;
            var first = numbers[0];
            return new DiscFile(file, name[..name.LastIndexOfAny(new[] { '(', '[' }, first.Index)].TrimEnd(),
                Number(first.Groups["n"].Value), Number(first.Groups["of"].Value),
                string.Join(' ', numbers.Skip(1).Select(n => n.Groups["n"].Value.ToUpperInvariant())),
                _discToken.Replace(name[(first.Index + first.Length)..], ""));
        }

        // "2" is 2, "B" is 2
        private static int Number(string value) => value.Length == 0 ? 0 : int.TryParse(value, out var number) ? number : char.ToUpperInvariant(value[0]) - 'A' + 1;

        // The file to open of every disc of the game, the lowest disc first. A playlist has them all already.
        private List<string> Discs(GameSet set, string main, string folder)
        {
            var own = Path.GetDirectoryName(main)!;
            var disc = Disc(main);
            if (Ext(main) == ".m3u") return new List<string> { main };
            if (disc == null && own == folder)
            {
                if (IsOneOfSeveral(main, own))
                    set.Report(SyncState.Incomplete, "missing_disc", "This is one of several discs, and nothing says which files are the others. A playlist (.m3u) that names them does.", Path.GetFileName(main));
                return new List<string> { main };
            }

            List<(int Number, string Side, string File)> discs;
            if (own != folder)
            {
                discs = Directory.GetDirectories(folder).Select(f => (Folder: f, Match: _discFolder.Match(Path.GetFileName(f)))).Where(f => f.Match.Success)
                    .Select(f => (Number(f.Match.Groups["n"].Value), "", f.Folder == own ? main : Counterpart(main, f.Folder)))
                    .Where(f => f.Item3 != null).ToList()!;
                if (disc != null && FileSetResolver.Listing(own, _listings).SelectMany(f => f).Where(f => Ext(f) == Ext(main)).Select(Disc).OfType<DiscFile>()
                    .Any(d => d.Name.Equals(disc.Name, StringComparison.OrdinalIgnoreCase) && (d.Number, d.Side) != (disc.Number, disc.Side)))
                    set.Report(SyncState.Incomplete, "missing_disc", "The folder of a disc has several of them. A playlist (.m3u) that names them all says which files belong together.", Path.GetFileName(main));
            }
            else
            {
                // Behind the number a disc can have a name of its own: "Resident Evil 2 (USA) (Disc 2) (Claire)"
                var found = FileSetResolver.Listing(own, _listings).SelectMany(f => f)
                    .Where(f => Ext(f) == Ext(main) && Path.GetFileName(f).StartsWith(disc!.Name, StringComparison.OrdinalIgnoreCase))
                    .Select(Disc).OfType<DiscFile>().Where(d => d.Name.Equals(disc!.Name, StringComparison.OrdinalIgnoreCase)
                        && SameRegion(d.Label, disc.Label)).ToList();
                // A label that this disc has another version for names another release: "(Disc 1) (USA)" and "(Disc 1) (Europe)".
                // Without one it is of any: "(Disc 1) (Rev 1)" goes with "(Disc 2)".
                var others = found.Where(d => d.Number == disc!.Number && d.Side == disc.Side).Select(d => d.Label)
                    .Where(l => l.Any(char.IsLetterOrDigit) && !l.Equals(disc!.Label, StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                discs = found.Where(d => !others.Contains(d.Label))
                    .GroupBy(d => (d.Number, d.Side))
                    .Select(g => g.OrderBy(d => d.Label.Equals(disc!.Label, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                        .ThenBy(d => Revision(d.Label) == Revision(disc!.Label) ? 0 : 1)
                        .ThenBy(d => d.File, StringComparer.OrdinalIgnoreCase).First())
                    .Select(d => (d.Number, d.Side, d.File)).ToList();
            }

            // Another file can have the same name in another case
            if (discs.All(d => d.File != main)) discs.Add((disc?.Number ?? 1, disc?.Side ?? "", main));

            var last = Math.Max(disc?.Of ?? 0, discs.Max(d => d.Number));
            foreach (var number in Enumerable.Range(1, last).Except(discs.Select(d => d.Number)))
                set.Report(SyncState.Incomplete, "missing_disc", $"Disc {number} of {last} is not there.");
            if (discs.Count == 1 && last == 1 && disc?.Of != 1)
                set.Report(SyncState.Incomplete, "missing_disc", "Only the first of several discs is there. If the game has no other, a playlist (.m3u) that names this one says so.", Path.GetFileName(main));
            return discs.OrderBy(d => d.Number).ThenBy(d => d.Side, StringComparer.Ordinal).Select(d => d.File).ToList();
        }

        // The disc number is in the name of its folder, "Game (Disc 1)/Game.chd", or in place of the game's: "game.iso" and "disc2.iso"
        private bool IsOneOfSeveral(string main, string own)
        {
            if (MediaScannerService.IsSharedFolder(own, _roots)) return false;
            if (Disc(own + ".x") is { Of: not 1 }) return true;
            var images = FileSetResolver.Listing(own, _listings).SelectMany(f => f).Where(f => Ext(f) == Ext(main)).ToList();
            return images.Count > 1 && _discFolder.IsMatch(Path.GetFileNameWithoutExtension(main))
                || images.Any(f => f != main && _discFolder.IsMatch(Path.GetFileNameWithoutExtension(f)));
        }

        private static string? Revision(string label) => TitleCleanerService.ExtractFilenameMetadata(label).Revision;

        private static bool SameRegion(string one, string two)
        {
            var regions = TitleCleanerService.ExtractFilenameMetadata(one).Region?.Split(", ");
            var others = TitleCleanerService.ExtractFilenameMetadata(two).Region?.Split(", ");
            return regions == null || others == null || regions.Intersect(others).Any();
        }

        // The file of another disc's folder that is what main is in its own. macOS leaves a "._" file beside each one.
        private string? Counterpart(string main, string folder)
        {
            var files = FileSetResolver.Listing(folder, _listings).SelectMany(f => f)
                .Where(f => Ext(f) == Ext(main) && !Path.GetFileName(f).StartsWith("._", StringComparison.Ordinal)).ToList();
            return files.FirstOrDefault(f => Path.GetFileName(f).Equals(Path.GetFileName(main), StringComparison.OrdinalIgnoreCase))
                ?? files.FirstOrDefault(f => Disc(main) is { } disc && disc.Name.Equals(Disc(f)?.Name, StringComparison.OrdinalIgnoreCase))
                ?? (files.Count == 1 && !MediaScannerService.IsSharedFolder(Path.GetDirectoryName(folder)!, _roots) ? files[0] : null);
        }

        private static void CheckReferences(GameSet set, List<FileSet> sets, string folder)
        {
            var references = sets.SelectMany(s => s.References).ToList();
            foreach (var reference in references)
            {
                // The name alone: a path in it may be one of the server
                var name = reference.Name.Replace('\\', '/').Split('/')[^1];
                if (LeadsOut(reference, folder))
                    set.Report(SyncState.Unsupported, "unsafe_reference", $"{Path.GetFileName(reference.From)} names a file outside the game's folder.", name);
                else if (reference.File == null)
                    set.Report(SyncState.Incomplete, "missing_file", $"{Path.GetFileName(reference.From)} names a file that is not there.", name);
                else if (Ext(reference.File) == ".m3u")
                    set.Report(SyncState.Unsupported, "unsafe_reference", $"{Path.GetFileName(reference.From)} names another playlist.", name);
            }
            foreach (var file in sets.SelectMany(s => s.References.Select(r => r.File).OfType<string>().Prepend(s.PrimaryFile)).Where(f => Ext(f) is ".m3u" or ".cue" or ".gdi" && references.All(r => r.From != f)).Distinct())
                set.Report(SyncState.Incomplete, "empty_playlist", "The file names no other file, or can't be read.", Path.GetFileName(file));
        }

        // "Game.part2.rar" is part 2 of Game, in its folder
        private static (string Name, int Number)? PartOf(string file)
        {
            var stem = Path.GetFileNameWithoutExtension(file);
            var name = FileSetResolver.WithoutPart(stem);
            return Ext(file) == ".rar" && name != stem && int.TryParse(stem[(name.Length + ".part".Length)..], NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number < 1000 ? (Path.Combine(Path.GetDirectoryName(file)!, name), number) : null;
        }

        // An image or archive in several files, one of which is not there. That the last one is missing can't be seen.
        private static void CheckParts(GameSet set, List<string> files)
        {
            void Missing(string name) => set.Report(SyncState.Incomplete, "missing_file", "A part of the image or archive is not there.", name);

            foreach (var file in files)
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                var types = files.Where(f => Path.ChangeExtension(f, null).Equals(Path.ChangeExtension(file, null), StringComparison.OrdinalIgnoreCase)).Select(Ext).ToList();
                if (Ext(file) == ".ccd" && !types.Contains(".img")) Missing(stem + ".img");
                if (Ext(file) == ".toc" && !types.Contains(".bin")) Missing(stem + ".bin");
                if (Ext(file) == ".mds" && !types.Contains(".mdf") && !types.Contains(".iso")) Missing(stem + ".mdf");
                if (Ext(file) is not (".rar" or ".zip" or ".wbfs")) continue;
                var numbers = types.Select(t => _volume.Match(t)).Where(v => v.Success).Select(v => int.Parse(v.Groups["n"].Value, CultureInfo.InvariantCulture) + (v.Value[1] == 's' ? 100 : 0)).ToList();
                var first = Ext(file) == ".rar" ? 0 : 1;
                foreach (var number in Enumerable.Range(first, numbers.Count == 0 ? 0 : numbers.Max() + 1 - first).Except(numbers))
                    Missing(stem + (Ext(file) switch { ".rar" => $".{(number < 100 ? 'r' : 's')}{number % 100:00}", ".zip" => $".z{number:00}", _ => $".wbf{number}" }));
            }
            foreach (var parts in files.Select(PartOf).OfType<(string Name, int Number)>().GroupBy(p => p.Name, p => p.Number, StringComparer.OrdinalIgnoreCase))
                foreach (var number in Enumerable.Range(1, Math.Max(2, parts.Max())).Except(parts))
                    Missing($"{Path.GetFileName(parts.Key)}.part{number}.rar");
        }

        // One of several tracks, and no cue or gdi that says how they belong together
        private void CheckTracks(GameSet set, string main)
        {
            static string? Name(string file) => _dataTypes.Contains(Ext(file)) && _trackToken.Match(Path.GetFileName(file)) is { Success: true } token ? Path.GetFileName(file)[..token.Index] : null;
            if (Name(main) is { } name && FileSetResolver.Listing(Path.GetDirectoryName(main)!, _listings).SelectMany(f => f)
                .Any(f => f != main && name.Equals(Name(f), StringComparison.OrdinalIgnoreCase)))
                set.Report(SyncState.Incomplete, "missing_file", "The game has several tracks, but no cue or gdi that names them.", name + ".cue");
        }

        // On the device only the set's own folder is the same as here
        private static bool LeadsOut(FileReference reference, string folder)
        {
            var name = reference.Name.Replace('\\', '/');
            if (name.StartsWith('/') || Regex.IsMatch(name, "^[A-Za-z]:")) return true;
            var below = Path.GetRelativePath(folder, Path.GetDirectoryName(reference.From)!);
            var depth = below == "." ? 0 : below.Split(Path.DirectorySeparatorChar).Length;
            foreach (var part in name.Split('/').Where(p => p.Length > 0 && p != "."))
                if ((depth += part == ".." ? -1 : 1) < 0) return true;
            return false;
        }

        private IEnumerable<string> Beside(string file)
        {
            var others = FileSetResolver.Listing(Path.GetDirectoryName(file)!, _listings)[Path.GetFileNameWithoutExtension(file)].Where(other => Belongs(file, other)).ToList();
            // Alone these two are cartridges of the N64 and tapes of the Spectrum, not the 64th and 80th part of a zip
            return others.Any(f => Ext(f) == ".z01") ? others : others.Where(f => Ext(f) is not (".z64" or ".z80"));
        }

        // Subchannel data, and the other half of an image in two files
        private static bool Belongs(string file, string other) => (Ext(file), Ext(other)) is
            (".cue" or ".ccd" or ".img" or ".bin" or ".iso" or ".mdf" or ".mds" or ".chd" or ".pbp", ".sbi" or ".sub")
            or (".ccd", ".img") or (".img", ".ccd") or (".mds", ".mdf") or (".mdf" or ".iso", ".mds") or (".toc", ".bin") or (".bin", ".toc")
            || (_volume.Match(Ext(other)) is { Success: true } volume && volume.Groups[Ext(file).TrimStart('.')].Success);

        // The folders of the set below the platform's folder, as they are here. A folder that only repeats the name of
        // its single file is left out.
        private string Place(string main, string folder, Platform? platform, bool single)
        {
            var below = LibraryPaths.BelowRoot(folder, _roots);
            var names = below is null or "." ? Array.Empty<string>() : below.Split(Path.DirectorySeparatorChar);
            var at = platform == null ? -1 : Array.FindIndex(names, n => IsFolderOf(platform, n));
            names = at >= 0 ? names[(at + 1)..]
                : names.Length > 0 && !MediaScannerService.IsContainer(names[^1]) && !PlatformDefinitions.AllPlatforms.Any(p => IsFolderOf(p, names[^1])) ? names[^1..]
                : Array.Empty<string>();
            var stem = Path.GetFileNameWithoutExtension(main);
            if (single && names.Length > 0 && (Letters(names[^1]) == Letters(stem) || Letters(names[^1]) == Letters(_tags.Replace(stem, "")))) names = names[..^1];
            return string.Concat(names.Select(n => (IsSafe(n) ? n : FileNameSanitizer.Sanitize(n)) + "/"));
        }

        private static bool IsFolderOf(Platform platform, string name) =>
            platform.MatchesFolderName(name) || platform.Name.Equals(name, StringComparison.OrdinalIgnoreCase);

        private static string Letters(string name) => string.Concat(name.Where(char.IsLetterOrDigit)).ToUpperInvariant();

        private void Add(GameSet set, string file, string folder, string place, bool single, HashSet<string> types)
        {
            // A reference that leads out has been reported
            if (!ServedFiles.IsInside(file, folder)) return;
            var path = Path.GetRelativePath(folder, file).Replace(Path.DirectorySeparatorChar, '/');
            if (MediaScannerService.IsBios(file) || !ServedFiles.MayServe(file, types, _isPrivate))
            {
                set.Report(SyncState.Unsupported, "unsafe_reference", "The file is no game file, or a link to one RetroArr doesn't send.", path);
                return;
            }

            var target = path;
            if (!path.Split('/').All(IsSafe))
            {
                // Nothing else refers to a single file, so it can have another name there
                if (!single)
                {
                    set.Report(SyncState.Unsupported, "unsafe_name", "Android can't store a file with this name, and other files of the game refer to it.", path);
                    return;
                }
                target = FileNameSanitizer.Sanitize(FileRenamer.Stem(path)) + FileRenamer.Extension(path);
            }

            var info = new FileInfo(ServedFiles.RealPath(file));
            set.Files.Add(new SyncFile
            {
                Key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..32].ToLowerInvariant(),
                Path = place + target,
                FullPath = info.FullName,
                Size = info.Length,
                ChangedTicks = FileChange.Ticks(info.FullName)
            });
        }

        // FAT, exFAT and Android refuse the others
        private static bool IsSafe(string name) =>
            !name.Any(c => c < ' ' || c == '\x7f' || "\"*:<>?\\|".Contains(c)) && !name.EndsWith('.') && !name.EndsWith(' ');

        private static string Ext(string file) => Path.GetExtension(file).ToLowerInvariant();
    }
}
