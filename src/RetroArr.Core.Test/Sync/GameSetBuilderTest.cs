using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using RetroArr.Core.Sync;

namespace RetroArr.Core.Test.Sync
{
    [TestFixture]
    public class GameSetBuilderTest
    {
        private const int Psx = 20, Ps2 = 21, Wii = 44, Fds = 48, Ps3 = 22, Xbox360 = 31, GameCube = 43, Switch = 46, Snes = 41, Windows = 1, Arcade = 100, ScummVm = 120, PsVita = 26, Amiga = 4;

        private string _root = null!;
        private string _library = null!;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "retroarr_set_" + Path.GetRandomFileName());
            _library = Path.Combine(_root, "library");
            Directory.CreateDirectory(_library);
        }

        [TearDown]
        public void TearDown() => Directory.Delete(_root, recursive: true);

        private string Put(string path, string content = "data")
        {
            var full = Path.Combine(_library, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
            return full;
        }

        private static string Cue(params string[] tracks) =>
            string.Concat(tracks.Select((t, i) => $"FILE \"{t}\" BINARY\r\n  TRACK {i + 1:00} MODE2/2352\r\n    INDEX 01 00:00:00\r\n"));

        private GameSet Build(string? path, int platformId = Psx, string? exe = null, bool extras = false) =>
            new GameSetBuilder(new[] { _library }, f => f.StartsWith(Path.Combine(_root, "config"), StringComparison.Ordinal))
                .Build(new SyncGame(7, platformId, path == null ? null : Path.Combine(_library, path), exe == null ? null : Path.Combine(_library, exe), extras));

        private static string[] Paths(GameSet set) => set.Files.Select(f => f.Path).ToArray();
        private static string[] Codes(GameSet set) => set.Problems.Select(p => p.Code).ToArray();

        private static void AssertBad(GameSet set, SyncState state, string code)
        {
            Assert.That(set.State, Is.EqualTo(state), string.Join("; ", set.Problems));
            Assert.That(Codes(set), Does.Contain(code));
            if (state >= SyncState.Unsupported) Assert.That(set.Files, Is.Empty);
        }

        [Test]
        public void A_file_in_the_shared_folder_comes_alone()
        {
            Put("snes/Chrono Trigger (USA).sfc", "rom");
            foreach (var other in new[] { "Chrono Trigger (USA).srm", "Chrono Trigger (USA).state", "Chrono Trigger (USA).png", "Chrono Trigger (Europe).sfc", "Chrono Trigger (USA) II.sfc" })
                Put("snes/" + other);

            var set = Build("snes/Chrono Trigger (USA).sfc", Snes);

            Assert.That(set.State, Is.EqualTo(SyncState.Ready));
            Assert.That(set.Type, Is.EqualTo(SyncSetType.Single));
            Assert.That(Paths(set), Is.EqualTo(new[] { "Chrono Trigger (USA).sfc" }));
            Assert.That(set.Files[0].Size, Is.EqualTo(3));
            Assert.That(set.Problems, Is.Empty);
        }

        [Test]
        public void A_cue_brings_its_tracks_and_subchannel_data_but_no_save_cover_or_neighbour()
        {
            Put("psx/Game (Europe).cue", Cue("Game (Europe) (Track 1).bin", "Game (Europe) (Track 2).bin"));
            foreach (var file in new[] { "Game (Europe) (Track 1).bin", "Game (Europe) (Track 2).bin", "Game (Europe).sbi", "Game (Europe).srm", "Game (Europe).png", "Game (Europe).mcr", "Game (USA).cue", "Game (USA).bin" })
                Put("psx/" + file);

            var set = Build("psx/Game (Europe).cue");

            Assert.That(set.State, Is.EqualTo(SyncState.Ready));
            Assert.That(set.Type, Is.EqualTo(SyncSetType.Cue));
            Assert.That(Paths(set), Is.EqualTo(new[] { "Game (Europe) (Track 1).bin", "Game (Europe) (Track 2).bin", "Game (Europe).sbi", "Game (Europe).cue" }));
        }

        [Test]
        public void A_playlist_keeps_its_subfolders_and_comes_last()
        {
            Put("psx/Final Fantasy VII/Final Fantasy VII.m3u", "#EXTM3U\r\nDisc 1\\FF7 (Disc 1).cue\r\nDisc 2/FF7 (Disc 2).cue\r\n");
            foreach (var n in new[] { 1, 2 })
            {
                Put($"psx/Final Fantasy VII/Disc {n}/FF7 (Disc {n}).cue", Cue($"FF7 (Disc {n}).bin"));
                Put($"psx/Final Fantasy VII/Disc {n}/FF7 (Disc {n}).bin");
            }
            Put("psx/Final Fantasy VII/notes.txt");

            var set = Build("psx/Final Fantasy VII/Final Fantasy VII.m3u");

            Assert.That(set.State, Is.EqualTo(SyncState.Ready), string.Join("; ", set.Problems));
            Assert.That(set.Type, Is.EqualTo(SyncSetType.Playlist));
            Assert.That(Paths(set), Is.EqualTo(new[]
            {
                "Final Fantasy VII/Disc 1/FF7 (Disc 1).bin", "Final Fantasy VII/Disc 2/FF7 (Disc 2).bin",
                "Final Fantasy VII/Disc 1/FF7 (Disc 1).cue", "Final Fantasy VII/Disc 2/FF7 (Disc 2).cue",
                "Final Fantasy VII/Final Fantasy VII.m3u"
            }));
        }

        [TestCase("Game.m3u", "Game (Disc 1).chd\nGame (Disc 2).chd\n", "missing_file", "Game (Disc 2).chd")]
        [TestCase("Game.cue", "FILE \"Game (Disc 1).chd\" BINARY\nFILE \"gone.bin\" BINARY\n", "missing_file", "gone.bin")]
        [TestCase("Game.gdi", "2\n1 0 4 2352 \"Game (Disc 1).chd\" 0\n2 100 0 2352 track02.raw 0\n", "missing_file", "track02.raw")]
        [TestCase("Game.cue", "REM nothing here\n", "empty_playlist", "Game.cue")]
        [TestCase("Game.m3u", "\n", "empty_playlist", "Game.m3u")]
        public void A_set_with_a_gap_is_incomplete(string name, string content, string code, string file)
        {
            Put("psx/Game (Disc 1).chd");
            Put("psx/" + name, content);

            var set = Build("psx/" + name, name.EndsWith(".gdi", StringComparison.Ordinal) ? 67 : Psx);

            AssertBad(set, SyncState.Incomplete, code);
            Assert.That(set.Problems.Single(p => p.Code == code).File, Is.EqualTo(file));
            Assert.That(set.Version(), Is.Null);
        }

        [Test]
        public void An_empty_cue_in_a_playlist_is_reported()
        {
            Put("psx/Game.m3u", "Game (Disc 1).cue\n");
            Put("psx/Game (Disc 1).cue", "");
            AssertBad(Build("psx/Game.m3u"), SyncState.Incomplete, "empty_playlist");
        }

        [Test]
        public void Discs_without_a_playlist_are_found_by_their_number()
        {
            foreach (var n in new[] { 1, 2, 3 })
            {
                Put($"psx/Game (USA) (Disc {n}).cue", Cue($"Game (USA) (Disc {n}).bin"));
                Put($"psx/Game (USA) (Disc {n}).bin");
            }
            Put("psx/Game (Europe) (Disc 4).cue", Cue("x.bin"));
            Put("psx/Game II (USA) (Disc 5).cue", Cue("x.bin"));

            var set = Build("psx/Game (USA) (Disc 2).cue");

            Assert.That(set.State, Is.EqualTo(SyncState.Ready), string.Join("; ", set.Problems));
            Assert.That(set.Type, Is.EqualTo(SyncSetType.Discs));
            Assert.That(set.Files, Has.Count.EqualTo(6));
            Assert.That(set.Files[^1].Path, Is.EqualTo("Game (USA) (Disc 1).cue"));
        }

        [TestCase("Game (Disc 1).chd|Game (Disc 3).chd", "Disc 2 of 3 is not there.")]
        [TestCase("Game (Disc 1 of 2).chd", "Disc 2 of 2 is not there.")]
        [TestCase("Game (Disc 2).chd", "Disc 1 of 2 is not there.")]
        [TestCase("Game (Disc 1).chd", "Only the first of several discs is there.")]
        [TestCase("Game (Side A).fds", "Only the first of several discs is there.", 48)]
        [TestCase("Game [Disk 1 of 3].adf|Game [Disk 2 of 3].adf", "Disc 3 of 3 is not there.", 4)]
        public void A_disc_missing_in_the_numbering_is_reported(string files, string message, int platformId = Psx)
        {
            foreach (var file in files.Split('|')) Put("x/" + file);

            var set = Build("x/" + files.Split('|')[0], platformId);

            AssertBad(set, SyncState.Incomplete, "missing_disc");
            Assert.That(set.Problems[0].Message, Does.StartWith(message));
        }

        [TestCase("Resident Evil 2 (USA) (Disc 1) (Leon).chd|Resident Evil 2 (USA) (Disc 2) (Claire).chd")]
        [TestCase("Game (1990)(Maker)(Disk 1 of 2)(Side A).chd|Game (1990)(Maker)(Disk 1 of 2)(Side B).chd|Game (1990)(Maker)(Disk 2 of 2)(Side A).chd")]
        [TestCase("Game (Disk 1 Side A).chd|Game (Disk 1 Side B).chd")]
        [TestCase("Game [CD1].chd|Game [CD2].chd")]
        [TestCase("Disc 1/Game.chd|Disc 2/Game.chd")]
        [TestCase("Disc 1/g_d1.chd|Disc 2/g_d2.chd")]
        [TestCase("CD1/Game (Disc 1).chd|CD2/Game (Disc 2).chd")]
        [TestCase("Game (Disc 1 of 1).chd")]
        [TestCase(".hack (Disc 1).chd|.hack (Disc 2).chd")]
        [TestCase("Game - Disc 1.chd|Game - Disc 2.chd")]
        [TestCase("Game Disc 1 of 2 (USA).chd|Game Disc 2 of 2 (USA).chd")]
        [TestCase("Game CD1.chd|Game CD2.chd")]
        [TestCase("Game_Disc_1.chd|Game_Disc_2.chd")]
        [TestCase("Game - Disc 1.part1.rar|Game - Disc 1.part2.rar|Game - Disc 2.part1.rar|Game - Disc 2.part2.rar")]
        [TestCase("Game (Disc 1) (USA).chd|Game (Disc 2) (USA, Europe).chd")]
        public void All_discs_of_a_game_belong_together(string files)
        {
            var names = files.Split('|');
            foreach (var file in names) Put("psx/Own Folder/" + file);

            var set = Build("psx/Own Folder/" + names[0]);

            Assert.That(set.State, Is.EqualTo(SyncState.Ready), string.Join("; ", set.Problems));
            Assert.That(Paths(set), Is.EquivalentTo(names.Select(n => "Own Folder/" + n)));
            Assert.That(set.Files[^1].Path, Is.EqualTo("Own Folder/" + names[0]));
        }

        [TestCase("Game (CD32).chd")]
        [TestCase("Game (Side Story).chd")]
        [TestCase("Game (Disc Edition).chd")]
        [TestCase("Disc 1.chd")]
        [TestCase("Game CD32.chd")]
        [TestCase("Magazine Demo Disc 54 (USA).chd")]
        public void A_name_that_only_looks_like_a_disc_number_is_none(string name)
        {
            Put("psx/" + name);
            Assert.That(Build("psx/" + name).State, Is.EqualTo(SyncState.Ready));
        }

        [TestCase("Game/Game (Disc 1)/Game.chd|Game/Game (Disc 2)/Game.chd")]
        [TestCase("Game/game.iso|Game/disc2.iso", GameCube)]
        [TestCase("Game/disc2.iso|Game/game.iso", GameCube)]
        [TestCase("Game (Disc 1)/Game (Disc 1).chd|Game (Disc 2)/Game (Disc 2).chd")]
        public void Discs_that_can_not_be_put_together_are_not_ready(string files, int platformId = Psx)
        {
            foreach (var file in files.Split('|')) Put("games/" + file);
            AssertBad(Build("games/" + files.Split('|')[0], platformId), SyncState.Incomplete, "missing_disc");
        }

        [Test]
        public void The_folder_of_the_Amiga_CD32_is_no_disc()
        {
            Put("cd32/Game.chd");
            Assert.That(Paths(Build("cd32/Game.chd", 5)), Is.EqualTo(new[] { "Game.chd" }));
        }

        [Test]
        public void Of_two_versions_of_a_disc_the_one_named_alike_counts()
        {
            foreach (var name in new[] { "Game (Disc 1) (Rev 1).chd", "Game (Disc 1).chd", "Game (Disc 2) (Rev 1).chd", "Game (Disc 2).chd" }) Put("psx/" + name);
            Assert.That(Paths(Build("psx/Game (Disc 1) (Rev 1).chd")), Is.EqualTo(new[] { "Game (Disc 2) (Rev 1).chd", "Game (Disc 1) (Rev 1).chd" }));
        }

        [Test]
        public void The_cue_or_playlist_of_a_file_is_what_an_emulator_opens()
        {
            Put("psx/Game.bin");
            Put("psx/Game.cue", Cue("Game.bin"));
            Assert.That(Paths(Build("psx/Game.bin")), Is.EqualTo(new[] { "Game.bin", "Game.cue" }));

            Put("psx/Other (Disc 1).chd");
            Put("psx/Other (Disc 2).chd");
            Put("psx/Other.m3u", "Other (Disc 1).chd\nOther (Disc 2).chd\n");
            var set = Build("psx/Other (Disc 1).chd");
            Assert.That(set.Type, Is.EqualTo(SyncSetType.Playlist));
            Assert.That(set.Files[^1].Path, Is.EqualTo("Other.m3u"));

            // Named like the game, but of another image
            Put("psx/Third.iso");
            Put("psx/Third.cue", Cue("Third.bin"));
            Put("psx/Third.bin");
            var third = Build("psx/Third.iso");
            Assert.That(Paths(third), Is.EqualTo(new[] { "Third.iso" }));
            Assert.That(third.State, Is.EqualTo(SyncState.Ready), string.Join("; ", third.Problems));
        }

        [TestCase("psx/Game/Game.chd")]
        [TestCase("psx/Game/Game.cue")]
        [TestCase("psx/Game")]
        public void A_cue_left_behind_does_not_hold_up_the_converted_image(string path)
        {
            Put("psx/Game/Game.chd");
            Put("psx/Game/Game.cue", Cue("Game (Track 1).bin", "Game (Track 2).bin"));
            var set = Build(path);
            Assert.That(set.State, Is.EqualTo(SyncState.Ready), string.Join("; ", set.Problems));
            Assert.That(Paths(set), Is.EqualTo(new[] { "Game.chd" }));
        }

        [Test]
        public void A_renamed_track_is_still_missing_for_its_cue()
        {
            Put("psx/Game.bin");
            Put("psx/Game.cue", Cue("Original.bin"));
            foreach (var path in new[] { "psx/Game.bin", "psx/Game.cue" }) AssertBad(Build(path), SyncState.Incomplete, "missing_file");
        }

        [Test]
        public void A_track_brings_a_gdi_of_another_name_in_a_folder_of_its_own()
        {
            foreach (var folder in new[] { "psx/Game/", "psx/" })
            {
                Put(folder + "disc.gdi", "2\n1 0 4 2352 track01.bin 0\n2 100 0 2352 track03.bin 0\n");
                Put(folder + "track01.bin");
                Put(folder + "track03.bin");
            }
            var set = Build("psx/Game/track03.bin");
            Assert.That(set.State, Is.EqualTo(SyncState.Ready), string.Join("; ", set.Problems));
            Assert.That(set.Files[^1].Path, Is.EqualTo("Game/disc.gdi"));
            Assert.That(set.Files, Has.Count.EqualTo(3));
            // Not every cue of a folder of many games is read for that
            Assert.That(Paths(Build("psx/track03.bin")), Is.EqualTo(new[] { "track03.bin" }));
            foreach (var n in Enumerable.Range(1, 8)) Put($"psx/Game/Other {n}.cue");
            Assert.That(Build("psx/Game/track03.bin").Files, Has.Count.EqualTo(1));
        }

        [Test]
        public void Of_two_cues_with_other_names_the_complete_one_counts()
        {
            Put("psx/Game/disc (old).cue", Cue("track01.bin", "gone.bin"));
            Put("psx/Game/disc.cue", Cue("track01.bin", "track02.bin"));
            Put("psx/Game/track01.bin");
            Put("psx/Game/track02.bin");
            var set = Build("psx/Game/track01.bin");
            Assert.That(set.State, Is.EqualTo(SyncState.Ready), string.Join("; ", set.Problems));
            Assert.That(set.Files[^1].Path, Is.EqualTo("Game/disc.cue"));

            // An image needs no cue, so one with a gap doesn't hold it up
            Put("psx/Own/Game.iso");
            Put("psx/Own/image.cue", Cue("Game.iso", "gone.wav"));
            set = Build("psx/Own/Game.iso");
            Assert.That(set.State, Is.EqualTo(SyncState.Ready), string.Join("; ", set.Problems));
            Assert.That(set.Files, Has.Count.EqualTo(1));
        }

        [Test]
        public void An_image_in_several_files_is_complete()
        {
            foreach (var ext in new[] { "ccd", "img", "sub", "srm" }) Put("psx/Game." + ext);
            var set = Build("psx/Game.img");
            Assert.That(set.Type, Is.EqualTo(SyncSetType.Parts));
            Assert.That(Paths(set), Is.EquivalentTo(new[] { "Game.img", "Game.sub", "Game.ccd" }));
            Assert.That(set.Files[^1].Path, Is.EqualTo("Game.ccd"));
        }

        [Test]
        public void Unicode_names_arrive_as_they_are()
        {
            const string stem = "Pokémon – Edición «Ñandú» ポケモン 𠮷";
            Put($"psx/{stem}/{stem}.cue", Cue(stem + " (Track 1).bin"));
            Put($"psx/{stem}/{stem} (Track 1).bin");
            var set = Build($"psx/{stem}/{stem}.cue");
            Assert.That(set.State, Is.EqualTo(SyncState.Ready), string.Join("; ", set.Problems));
            Assert.That(Paths(set), Is.EqualTo(new[] { $"{stem}/{stem} (Track 1).bin", $"{stem}/{stem}.cue" }));
        }

        [TestCase("Track.bin", "TRACK.BIN")]
        [TestCase("Pok\u00e9.bin", "Poke\u0301.bin")]
        [Platform("Linux")]
        public void Two_names_a_memory_card_takes_for_one_are_a_collision(string one, string two)
        {
            Put("psx/Game.cue", Cue(one, two));
            Put("psx/" + one);
            Put("psx/" + two);
            AssertBad(Build("psx/Game.cue"), SyncState.Unsupported, "name_collision");
        }

        [Test]
        [Platform("Linux")]
        public void Two_discs_with_tracks_that_differ_only_in_case_are_a_collision()
        {
            Put("psx/Game.m3u", "a.cue\nb.cue\n");
            Put("psx/a.cue", Cue("Track.bin"));
            Put("psx/b.cue", Cue("TRACK.BIN"));
            Put("psx/Track.bin");
            Put("psx/TRACK.BIN");
            AssertBad(Build("psx/Game.m3u"), SyncState.Unsupported, "name_collision");
        }

        [Test]
        [Platform("Linux")]
        public void A_name_Android_cannot_store_is_changed_only_when_nothing_refers_to_it()
        {
            Put("snes/Game: The \"Return\"?.sfc");
            Assert.That(Paths(Build("snes/Game: The \"Return\"?.sfc", Snes)), Is.EqualTo(new[] { "Game - The - Return.sfc" }));

            Put("psx/What? Game./Game.cue", Cue("Game: 1.bin"));
            Put("psx/What? Game./Game: 1.bin");
            AssertBad(Build("psx/What? Game./Game.cue"), SyncState.Unsupported, "unsafe_name");

            Put("psx/What? Game./Fine.cue", Cue("Fine 1.bin"));
            Put("psx/What? Game./Fine 1.bin");
            Assert.That(Paths(Build("psx/What? Game./Fine.cue")), Is.EqualTo(new[] { "What - Game/Fine 1.bin", "What - Game/Fine.cue" }));
        }

        [TestCase("../Other/track.bin")]
        [TestCase("..\\Other\\track.bin")]
        [TestCase("../Game/track.bin")]
        [TestCase("sub/../../Other/track.bin")]
        [TestCase("{library}/psx/Game/track.bin")]
        [TestCase("{root}/secret.bin")]
        [TestCase("C:\\Games\\track.bin")]
        [TestCase("track.db")]
        [TestCase("scph5501.bin")]
        public void A_reference_out_of_the_folder_or_to_something_else_is_refused(string reference)
        {
            foreach (var file in new[] { "Game/track.bin", "Game/track.db", "Game/scph5501.bin", "Game/sub/x.bin", "Other/track.bin" }) Put("psx/" + file);
            File.WriteAllText(Path.Combine(_root, "secret.bin"), "secret");
            Put("psx/Game/Game.cue", Cue("track.bin", reference.Replace("{library}", _library).Replace("{root}", _root)));
            var set = Build("psx/Game/Game.cue");
            AssertBad(set, SyncState.Unsupported, "unsafe_reference");
            Assert.That(set.Problems.Select(p => p.File + p.Message), Has.None.Contains(_root));
        }

        [TestCase("file://{library}/psx/Game (Disc 1).chd")]
        [TestCase("\"{library}/psx/Game (Disc 1).chd\"")]
        [TestCase("{library}/psx/Game (Disc 1).chd")]
        [TestCase("C:\\Users\\someone\\Game (Disc 1).chd")]
        public void A_path_in_a_playlist_is_not_passed_on(string line)
        {
            Put("psx/Game (Disc 1).chd");
            Put("psx/Game.m3u", line.Replace("{library}", _library));
            var set = Build("psx/Game.m3u");
            Assert.That(set.State, Is.GreaterThanOrEqualTo(SyncState.Incomplete));
            Assert.That(set.Problems.Select(p => p.File + p.Message), Is.Not.Empty.And.None.Contains("/").And.None.Contains("\\"));
        }

        [TestCase("Game (Disc 1).iso|Game (Disc 2).iso|Game.m3u", Ps2)]
        [TestCase("Game (Side A).fds|Game (Side B).fds|Game.m3u", Fds)]
        [TestCase("Game (Disc 1).iso|Game.m3u", Ps2)]
        public void A_playlist_works_on_platforms_that_do_not_scan_for_it(string files, int platformId)
        {
            var names = files.Split('|');
            foreach (var name in names[..^1]) Put("games/" + name);
            Put("games/" + names[^1], string.Join('\n', names[..^1]));
            var set = Build("games/" + names[0], platformId);
            Assert.That(set.State, Is.EqualTo(SyncState.Ready), string.Join("; ", set.Problems));
            Assert.That(Paths(set), Is.EqualTo(names));
        }

        [TestCase("Game.rar|Game.r00|Game.r01")]
        [TestCase("Game.zip|Game.z01|Game.z02")]
        [TestCase("Game.wbfs|Game.wbf1", Wii)]
        [TestCase("Game.part1.rar|Game.part2.rar")]
        [TestCase(".hack.ccd|.hack.img")]
        public void A_split_file_is_complete(string files, int platformId = Psx)
        {
            var names = files.Split('|');
            foreach (var name in names) Put("games/" + name);
            var set = Build("games/" + names[0], platformId);
            Assert.That(set.State, Is.EqualTo(SyncState.Ready), string.Join("; ", set.Problems));
            Assert.That(set.Type, Is.EqualTo(SyncSetType.Parts));
            Assert.That(Paths(set), Is.EquivalentTo(names));
            Assert.That(set.Files[^1].Path, Is.EqualTo(names[0]));
        }

        [TestCase("Game.part1.rar|Game.part2.rar|Game.part3.rar", "Game.part2.rar")]
        [TestCase("Game (Disc 1).part1.rar|Game (Disc 1).part2.rar|Game (Disc 1).part3.rar|Game (Disc 2).part1.rar|Game (Disc 2).part2.rar", "Game (Disc 1).part3.rar")]
        public void An_archive_in_parts_is_opened_by_its_first_one(string files, string entry)
        {
            var names = files.Split('|');
            foreach (var name in names) Put("games/" + name);
            var set = Build("games/" + entry);
            Assert.That(set.State, Is.EqualTo(SyncState.Ready), string.Join("; ", set.Problems));
            Assert.That(Paths(set), Is.EquivalentTo(names));
            Assert.That(set.Files[^1].Path, Is.EqualTo(names[0]));
        }

        [TestCase("Game.rar|Game.r01", "Game.r00")]
        [TestCase("Game.zip|Game.z02", "Game.z01")]
        [TestCase("Game.part1.rar|Game.part3.rar", "Game.part2.rar")]
        [TestCase("Game.part1.rar", "Game.part2.rar")]
        [TestCase("Disc 1/Game.part1.rar|Disc 1/Game.part2.rar|Disc 2/Game.part1.rar", "Game.part2.rar")]
        [TestCase("Game.part2.rar", "Game.part1.rar")]
        [TestCase("Game.ccd|Game.sub", "Game.img")]
        [TestCase("Game (Track 1).bin|Game (Track 2).bin", "Game.cue")]
        public void A_missing_part_is_reported(string files, string missing)
        {
            foreach (var name in files.Split('|')) Put("psx/" + name);
            var set = Build("psx/" + files.Split('|')[0]);
            AssertBad(set, SyncState.Incomplete, "missing_file");
            Assert.That(set.Problems.Select(p => p.File), Is.EqualTo(new[] { missing }));
        }

        [Test]
        public void A_long_split_archive_goes_on_with_another_letter()
        {
            var zip = Enumerable.Range(1, 64).Select(n => $"Long.z{n:00}").Append("Long.zip").ToArray();
            var rar = Enumerable.Range(0, 100).Select(n => $"Game.r{n:00}").Concat(new[] { "Game.s00", "Game.s01", "Game.rar" }).ToArray();
            foreach (var name in zip.Concat(rar)) Put("psx/" + name);
            Assert.That(Paths(Build("psx/Long.zip")), Is.EquivalentTo(zip));
            Assert.That(Build("psx/Game.rar").State, Is.EqualTo(SyncState.Ready));
            Assert.That(Paths(Build("psx/Game.rar")), Is.EquivalentTo(rar));
            File.Delete(Path.Combine(_library, "psx/Game.s00"));
            Assert.That(Build("psx/Game.rar").Problems.Single().File, Is.EqualTo("Game.s00"));
        }

        [TestCase("Game.zip", "Game.z64")]
        [TestCase("Game.zip", "Game.z80")]
        public void A_cartridge_beside_an_archive_is_no_part_of_it(string archive, string rom)
        {
            Put("psx/" + archive);
            Put("psx/" + rom);
            var set = Build("psx/" + archive);
            Assert.That(set.State, Is.EqualTo(SyncState.Ready), string.Join("; ", set.Problems));
            Assert.That(Paths(set), Is.EqualTo(new[] { archive }));
        }

        [TestCase("./Disc 1/a.cue", "./Disc 2/b.cue")]
        [TestCase(".\\Disc 1\\a.cue", ".\\Disc 2\\b.cue")]
        [TestCase("Disc 1//a.cue", "Disc 2//b.cue")]
        public void A_playlist_can_write_its_paths_in_other_ways(string one, string two)
        {
            Put("psx/Game/Game.m3u", one + "\n" + two + "\n");
            foreach (var disc in new[] { "Disc 1/a", "Disc 2/b" })
            {
                Put($"psx/Game/{disc}.cue", Cue(Path.GetFileName(disc) + ".bin"));
                Put($"psx/Game/{disc}.bin");
            }
            var set = Build("psx/Game/Game.m3u");
            Assert.That(set.State, Is.EqualTo(SyncState.Ready), string.Join("; ", set.Problems));
            Assert.That(set.Files, Has.Count.EqualTo(5));
        }

        [Test]
        public void A_playlist_of_the_platform_folder_brings_no_other_game()
        {
            Put("psx/A.chd");
            Put("psx/B.chd");
            Put("psx/psx.m3u", "A.chd\nB.chd\n");
            Assert.That(Paths(Build("psx/A.chd")), Is.EqualTo(new[] { "A.chd" }));
            Put("psx/Own/Side1.chd");
            Put("psx/Own/Side2.chd");
            Put("psx/Own/Own.m3u", "Side1.chd\nSide2.chd\n");
            Assert.That(Build("psx/Own/Side1.chd").Files, Has.Count.EqualTo(3));
        }

        [Test]
        public void A_new_version_of_one_disc_goes_with_the_others()
        {
            foreach (var name in new[] { "Game (Disc 1) (Rev 1).chd", "Game (Disc 1).chd", "Game (Disc 2).chd" }) Put("psx/Own/" + name);
            var set = Build("psx/Own/Game (Disc 1) (Rev 1).chd");
            Assert.That(set.State, Is.EqualTo(SyncState.Ready), string.Join("; ", set.Problems));
            Assert.That(Paths(set), Is.EquivalentTo(new[] { "Own/Game (Disc 1) (Rev 1).chd", "Own/Game (Disc 2).chd" }));
        }

        [TestCase("", "")]
        [TestCase(" (Rev 1)", " (Rev 1)")]
        public void Discs_with_names_of_their_own_come_from_one_revision(string revision, string expected)
        {
            foreach (var name in new[] { "RE2 (Disc 1) (Leon)", "RE2 (Disc 1) (Leon) (Rev 1)", "RE2 (Disc 2) (Claire)", "RE2 (Disc 2) (Claire) (Rev 1)" }) Put($"psx/{name}.chd");
            Assert.That(Paths(Build($"psx/RE2 (Disc 1) (Leon){revision}.chd")),
                Is.EquivalentTo(new[] { $"RE2 (Disc 1) (Leon){expected}.chd", $"RE2 (Disc 2) (Claire){expected}.chd" }));
        }

        [Test]
        public void Two_sides_in_the_folder_of_a_disk_need_a_playlist()
        {
            foreach (var disk in new[] { 1, 2 }) foreach (var side in "AB") Put($"amiga/Game/Disk {disk}/Game (Disk {disk} Side {side}).adf");
            AssertBad(Build("amiga/Game/Disk 1/Game (Disk 1 Side A).adf", Amiga), SyncState.Incomplete, "missing_disc");
        }

        [Test]
        public void What_macOS_leaves_beside_a_disc_does_not_hide_it()
        {
            Put("psx/Own/Disc 1/g_d1.chd");
            Put("psx/Own/Disc 2/g_d2.chd");
            Put("psx/Own/Disc 2/._g_d2.chd");
            var set = Build("psx/Own/Disc 1/g_d1.chd");
            Assert.That(set.State, Is.EqualTo(SyncState.Ready), string.Join("; ", set.Problems));
            Assert.That(set.Files, Has.Count.EqualTo(2));
        }

        [Test]
        public void The_archive_an_image_was_unpacked_from_stays_here()
        {
            Put("psx/Game.iso");
            Put("psx/Game.rar");
            Assert.That(Paths(Build("psx/Game.iso")), Is.EqualTo(new[] { "Game.iso" }));
        }

        [Test]
        public void A_track_in_the_library_brings_the_cue_that_names_it()
        {
            Put("psx/Game (Track 1).bin");
            Put("psx/Game (Track 2).bin");
            Put("psx/Game.cue", "REM File created by Tool\r\nTITLE \"X File Number One\"\r\n" + Cue("Game (Track 1).bin", "Game (Track 2).bin"));
            var set = Build("psx/Game (Track 1).bin");
            Assert.That(set.State, Is.EqualTo(SyncState.Ready), string.Join("; ", set.Problems));
            Assert.That(Paths(set), Is.EqualTo(new[] { "Game (Track 1).bin", "Game (Track 2).bin", "Game.cue" }));
        }

        [TestCase("psx/Game (Disc 1) (USA).chd|psx/Game (Disc 1) (Europe).chd|psx/Game (Disc 2) (Europe).chd")]
        [TestCase("psx/CD1/Alpha.chd|psx/CD2/Beta.chd")]
        [TestCase("psx/Game (Disc 1) (USA).chd|psx/Game (Disc 2) (Europe).chd")]
        public void A_disc_of_something_else_does_not_fill_a_gap(string files)
        {
            foreach (var file in files.Split('|')) Put(file);
            var set = Build(files.Split('|')[0]);
            AssertBad(set, SyncState.Incomplete, "missing_disc");
            Assert.That(set.Files, Has.Count.EqualTo(1));
        }

        [Test]
        public void A_playlist_that_names_itself_or_another_playlist_ends()
        {
            Put("psx/Game.m3u", "Game.m3u\nOther.m3u\n");
            Put("psx/Other.m3u", "Game.m3u\n");
            AssertBad(Build("psx/Game.m3u"), SyncState.Unsupported, "unsafe_reference");
        }

        [Test]
        [Platform("Linux,MacOsX")]
        public void A_link_to_a_private_file_or_to_no_game_file_is_refused()
        {
            Directory.CreateDirectory(Path.Combine(_root, "config"));
            File.WriteAllText(Path.Combine(_root, "config", "key.bin"), "secret");
            File.WriteAllText(Path.Combine(_root, "passwd"), "secret");
            Directory.CreateDirectory(Path.Combine(_library, "psx"));
            File.CreateSymbolicLink(Path.Combine(_library, "psx", "a.bin"), Path.Combine(_root, "config", "key.bin"));
            File.CreateSymbolicLink(Path.Combine(_library, "psx", "b.bin"), Path.Combine(_root, "passwd"));
            File.CreateSymbolicLink(Path.Combine(_library, "psx", "c.bin"), Path.Combine(_root, "gone.bin"));
            Put("psx/Game.cue", Cue("a.bin"));

            AssertBad(Build("psx/a.bin"), SyncState.Unsupported, "unsafe_reference");
            AssertBad(Build("psx/b.bin"), SyncState.Unsupported, "unsafe_reference");
            AssertBad(Build("psx/c.bin"), SyncState.Missing, "no_file");
            AssertBad(Build("psx/Game.cue"), SyncState.Unsupported, "unsafe_reference");
        }

        [Test]
        public void A_library_folder_on_another_disk_works()
        {
            Directory.CreateDirectory(Path.Combine(_root, "disk2"));
            File.WriteAllText(Path.Combine(_root, "disk2", "Game.chd"), "data");
            Directory.CreateSymbolicLink(Path.Combine(_library, "psx"), Path.Combine(_root, "disk2"));
            var set = Build("psx/Game.chd");
            Assert.That(Paths(set), Is.EqualTo(new[] { "Game.chd" }));
            Assert.That(set.Files[0].FullPath, Is.EqualTo(Path.Combine(_root, "disk2", "Game.chd")));
        }

        [Test]
        public void In_a_games_own_folder_the_main_file_is_found()
        {
            Put("psx/Game/Game (Disc 1).cue", Cue("a.bin"));
            Put("psx/Game/Game (Disc 2).cue", Cue("b.bin"));
            Put("psx/Game/a.bin", "a longer file");
            Put("psx/Game/b.bin");
            Put("psx/Game/Updates/Patch.iso", "a very much longer file");
            Assert.That(Build("psx/Game").Files[^1].Path, Is.EqualTo("Game/Game (Disc 1).cue"));

            Put("snes/Game/Game.sfc", "rom");
            Put("snes/Game/Manual.zip", "larger than the rom");
            Put("snes/Game/saves/Game.sfc", "larger than the rom");
            Put("snes/Game/Game.srm", "larger than the rom");
            Assert.That(Paths(Build("snes/Game", Snes)), Is.EqualTo(new[] { "Game.sfc" }));

            // The file the entry runs counts first
            Put("snes/Game/Game (Beta).sfc", "larger than the rom");
            Assert.That(Paths(Build("snes/Game", Snes, "snes/Game/Game.sfc")), Is.EqualTo(new[] { "Game.sfc" }));
            Assert.That(Paths(Build("snes/Game", Snes, "snes/gone.sfc")), Is.EqualTo(new[] { "Game (Beta).sfc" }));
        }

        [TestCase("Zelda [0100000000010000][v0].nsp", "Zelda [0100000000010800][v65536].nsp")]
        [TestCase("Zelda [0100000000010000]/Zelda.nsp", "Zelda [0100000000010000]/Zelda [0100000000010800].nsp")]
        [TestCase("Mario.nsp", "Mario Update v1.3.nsp")]
        [TestCase("Mario.nsp", "Update/Extra.nsp")]
        [TestCase("Mario.nsp", "Mario DLC.nsp")]
        [TestCase(null, "Mario Update v1.3.nsp")]
        public void An_update_or_DLC_is_not_taken_for_the_game(string? game, string extra)
        {
            Put("switch/Game/" + extra, "larger than the game");
            if (game != null) Put("switch/Game/" + game, "g");

            var set = Build("switch/Game", Switch);

            if (game == null) AssertBad(set, SyncState.Missing, "no_file");
            else Assert.That(set.Files.Select(f => f.FullPath), Is.EqualTo(new[] { Path.Combine(_library, "switch/Game", game) }));
        }

        [Test]
        public void A_Switch_2_package_in_a_folder_is_the_game()
        {
            Put("switch2/Mario Kart World/Mario Kart World.nup");
            const string file = "switch2/Mario Kart World/Mario Kart World.nup";

            foreach (var exe in new[] { null, file })
            {
                var set = Build("switch2/Mario Kart World", 47, exe);
                Assert.That(set.State, Is.EqualTo(SyncState.Ready), string.Join("; ", set.Problems));
                Assert.That(Paths(set), Is.EqualTo(new[] { "Mario Kart World.nup" }));
            }
        }

        [TestCase("xbox360/Game", Xbox360, "default.xex|data/a.zip")]
        [TestCase("ps3/Game", Ps3, "PS3_GAME/USRDIR/EBOOT.BIN|PS3_GAME/USRDIR/data.pkg")]
        [TestCase("psvita/Game", PsVita, "eboot.bin|data.zip")]
        public void An_archive_in_a_folder_with_a_program_is_not_the_game(string folder, int platformId, string files)
        {
            foreach (var file in files.Split('|')) Put(folder + "/" + file);
            AssertBad(Build(folder, platformId), SyncState.Unsupported, "folder_game");
        }

        [TestCase("windows/Game", "windows/Game/game.exe", Windows)]
        [TestCase("windows/Game", null, Windows)]
        [TestCase("ps3/Game", "ps3/Game/PS3_GAME/USRDIR/EBOOT.BIN", Ps3)]
        [TestCase("scummvm/Game", "scummvm/Game/game.dat", ScummVm)]
        [TestCase("psx/Game", null, Psx)]
        public void A_game_that_is_a_folder_of_files_is_not_supported(string path, string? exe, int platformId)
        {
            foreach (var file in new[] { "windows/Game/game.exe", "windows/Game/data.zip", "ps3/Game/PS3_GAME/USRDIR/EBOOT.BIN", "scummvm/Game/game.dat", "psx/Game/readme" }) Put(file);
            AssertBad(Build(path, platformId, exe), SyncState.Unsupported, "folder_game");
        }

        [Test]
        public void What_is_no_game_file_is_named()
        {
            Put("psx/Game.ecm");
            Put("psx/scph5501.bin");
            Put("windows/setup.exe");
            Directory.CreateDirectory(Path.Combine(_library, "psx", "Empty"));
            File.WriteAllText(Path.Combine(_root, "Game.chd"), "data");

            AssertBad(Build("psx/Game.ecm"), SyncState.Unsupported, "unsupported_format");
            AssertBad(Build("windows/setup.exe", Windows), SyncState.Unsupported, "unsupported_format");
            AssertBad(Build("psx/scph5501.bin"), SyncState.Unsupported, "bios_file");
            AssertBad(Build(Path.Combine(_root, "Game.chd")), SyncState.Unsupported, "outside_library");
            AssertBad(Build("psx/gone.chd"), SyncState.Missing, "no_file");
            AssertBad(Build("psx/Empty"), SyncState.Missing, "no_file");
            AssertBad(Build(null), SyncState.Missing, "no_file");
            // The folder of the platform is no game, the file it runs is
            AssertBad(Build("psx"), SyncState.Missing, "no_file");
            Put("psx/Game.chd");
            Assert.That(Paths(Build("psx", Psx, "psx/Game.chd")), Is.EqualTo(new[] { "Game.chd" }));
        }

        [TestCase("psx/Game (USA)/Game (USA).chd", "Game (USA).chd")]
        [TestCase("psx/Game/Game (USA) [v1.1].chd", "Game (USA) [v1.1].chd")]
        [TestCase("psx/Diablo - Hellfire/Diablo Hellfire (USA).chd", "Diablo Hellfire (USA).chd")]
        [TestCase("psx/Game (USA)/Game.chd", "Game (USA)/Game.chd")]
        [TestCase("psx/RPG/Game/Game.chd", "RPG/Game.chd")]
        [TestCase("psx/RPG/Game.chd", "RPG/Game.chd")]
        [TestCase("roms/PS1/Game.chd", "Game.chd")]
        [TestCase("Game.chd", "Game.chd")]
        [TestCase("Some Folder/Game.chd", "Some Folder/Game.chd")]
        [TestCase("games/Game.chd", "Game.chd")]
        [TestCase("dreamcast/Game.chd", "Game.chd")]
        public void The_place_on_the_device_follows_the_library(string file, string expected)
        {
            Put(file);
            Assert.That(Paths(Build(file)), Is.EqualTo(new[] { expected }));
        }

        [Test]
        public void Hints_do_not_stop_a_download()
        {
            Put("arcade/pacman.zip");
            var set = Build("arcade/pacman.zip", Arcade, extras: true);
            Assert.That(set.State, Is.EqualTo(SyncState.Ready));
            Assert.That(Codes(set), Is.EquivalentTo(new[] { "arcade_set", "extras_not_included" }));
        }

        [Test]
        public void Keys_stay_and_versions_follow_the_content()
        {
            Put("psx/Game.cue", Cue("a.bin"));
            Put("psx/a.bin");
            var before = Build("psx/Game.cue");
            Put("psx/a.bin", "changed");
            var after = Build("psx/Game.cue");

            Assert.That(after.Files.Select(f => f.Key), Is.EqualTo(before.Files.Select(f => f.Key)));
            Assert.That(before.Files.Select(f => f.Key), Is.Unique.And.All.Match("^[0-9a-f]{32}$"));
            Assert.That(before.Version(), Is.Null);
            foreach (var file in before.Files.Concat(after.Files)) file.Sha256 = new string('a', 64);
            Assert.That(before.Version(), Has.Length.EqualTo(64).And.EqualTo(after.Version()));
            after.Files[0].Sha256 = new string('b', 64);
            Assert.That(after.Version(), Is.Not.EqualTo(before.Version()));
        }
    }
}
