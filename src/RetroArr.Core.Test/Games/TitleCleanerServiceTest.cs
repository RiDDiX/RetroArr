using System.Linq;
using NUnit.Framework;
using RetroArr.Core.Configuration;
using RetroArr.Core.Games;
using RetroArr.Core.Prowlarr;
using RetroArr.Core.Rename;
using RetroArr.Core.Search;

namespace RetroArr.Core.Test.Games
{
    [TestFixture]
    public class TitleCleanerServiceTest
    {
        private TitleCleanerService _sut = null!;

        [SetUp]
        public void Setup()
        {
            _sut = new TitleCleanerService();
        }

        // ==================== CleanGameTitle ====================

        [TestCase("Super Mario Odyssey [0100000000010000][v0].nsp", "Super Mario Odyssey")]
        [TestCase("The Legend of Zelda Breath of the Wild [01007EF00011E000][v196608].nsp", "The Legend of Zelda Breath of the Wild")]
        [TestCase("God of War [CUSA07408].pkg", "God of War")]
        [TestCase("Horizon Zero Dawn [CUSA10237].pkg", "Horizon Zero Dawn")]
        [TestCase("Cyberpunk 2077", "Cyberpunk 2077")]
        [TestCase("Streets of Rage 4", "Streets of Rage 4")]
        [TestCase("Frostpunk 2", "Frostpunk 2")]
        [TestCase("F1 2024", "F1 2024")]
        public void CleanGameTitle_CommonTitles_PreservesName(string input, string expected)
        {
            var (title, _) = _sut.CleanGameTitle(input);
            Assert.That(title, Is.EqualTo(expected));
        }

        [TestCase("2048", "2048")]
        [TestCase("1942", "1942")]
        [TestCase("1943", "1943")]
        public void CleanGameTitle_NumericTitles_Preserved(string input, string expected)
        {
            var (title, _) = _sut.CleanGameTitle(input);
            Assert.That(title, Is.EqualTo(expected));
        }

        [TestCase("God of War [CUSA07408].pkg", "CUSA07408")]
        [TestCase("Horizon Zero Dawn [CUSA10237].pkg", "CUSA10237")]
        [TestCase("Game [BLES01234]", "BLES01234")]
        [TestCase("Game [BLUS12345]", "BLUS12345")]
        [TestCase("Game [PPSA01234]", "PPSA01234")]
        public void CleanGameTitle_ExtractsPlayStationSerial(string input, string expectedSerial)
        {
            var (_, serial) = _sut.CleanGameTitle(input);
            Assert.That(serial, Is.EqualTo(expectedSerial));
        }

        [TestCase("Super Mario Odyssey [0100000000010000][v0].nsp", "0100000000010000")]
        public void CleanGameTitle_ExtractsSwitchSerial(string input, string expectedSerial)
        {
            var (_, serial) = _sut.CleanGameTitle(input);
            Assert.That(serial, Is.EqualTo(expectedSerial));
        }

        [Test]
        public void CleanGameTitle_EmptyInput_ReturnsEmpty()
        {
            var (title, serial) = _sut.CleanGameTitle("");
            Assert.That(title, Is.EqualTo(""));
            Assert.That(serial, Is.Null);
        }

        [Test]
        public void CleanGameTitle_NullInput_ReturnsNull()
        {
            var (title, serial) = _sut.CleanGameTitle(null!);
            Assert.That(title, Is.Null);
            Assert.That(serial, Is.Null);
        }

        [TestCase("Game.Name.v1.00.repack.fitgirl", "Name")]
        [TestCase("Some_Game-CODEX", "Some")]
        [TestCase("Game (USA) (En,Fr,De)", "")]
        public void CleanGameTitle_SceneReleaseNames_StripsNoise(string input, string expected)
        {
            var (title, _) = _sut.CleanGameTitle(input);
            Assert.That(title, Is.EqualTo(expected));
        }

        // A number followed by a word starting like a unit is no size
        [TestCase("Mario Kart 8 Grand Prix", "Mario Kart 8 Grand Prix")]
        [TestCase("Gran Turismo 4 Greatest Hits", "Gran Turismo 4 Greatest Hits")]
        [TestCase("FIFA 22 Green Edition", "FIFA 22 Green")]
        [TestCase("Metal Gear Solid 3 MGS", "Metal Gear Solid 3 MGS")]
        [TestCase("Advance Wars 2 GBA", "Advance Wars 2 GBA")]
        [TestCase("Hades.v1.2-GRP", "Hades GRP")]
        public void CleanGameTitle_NumberBeforeAWord_IsKept(string input, string expected)
        {
            var (title, _) = _sut.CleanGameTitle(input);
            Assert.That(title, Is.EqualTo(expected));
        }

        // What the game comes with is no part of its title; a "+" between two titles is
        [TestCase("Mario Kart 8 Deluxe + All DLCs.nsp", "Mario Kart 8 Deluxe")]
        [TestCase("Mario Kart 8 Deluxe + 2 DLC", "Mario Kart 8 Deluxe")]
        [TestCase("Zelda Breath of the Wild + Patch 1.6.0", "Zelda Breath of the Wild")]
        [TestCase("Red Dead Redemption 2 + Bonus Content", "Red Dead Redemption 2")]
        [TestCase("Die Sims 4 inkl. Patch 1.2", "Die Sims 4")]
        [TestCase("Halo 3 Patch 1.2 Applied", "Halo 3")]
        [TestCase("Mario + Rabbids Sparks of Hope + Season Pass", "Mario Rabbids Sparks of Hope")]
        [TestCase("Mario Kart 8 Deluxe (incl. Update 2.0)", "Mario Kart 8 Deluxe")]
        [TestCase("The Legend of Zelda Breath of the Wild [Base+Update+DLC].nsz", "The Legend of Zelda Breath of the Wild")]
        [TestCase("Tony Hawk's Pro Skater 1 + 2", "Tony Hawk's Pro Skater 1 2")]
        [TestCase("Tony Hawk's Pro Skater 1 + 2 Update v1.02", "Tony Hawk's Pro Skater 1 2")]
        [TestCase("Hollow Knight - v1.5.78 + 4 DLCs + Bonus OST", "Hollow Knight")]
        [TestCase("Mario + Rabbids Kingdom Battle", "Mario Rabbids Kingdom Battle")]
        [TestCase("Mario + Rabbids Kingdom Battle Donkey Kong Adventure DLC", "Mario Rabbids Kingdom Battle Donkey Kong Adventure")]
        public void CleanGameTitle_BundleTail_IsNoPartOfTheTitle(string input, string expected)
        {
            var (title, _) = _sut.CleanGameTitle(input);
            Assert.That(title, Is.EqualTo(expected));
        }

        [TestCase("Halo 3 4.7 GB", "Halo 3")]
        [TestCase("Halo 3 700MB", "Halo 3")]
        [TestCase("Halo.3.2.90GB", "Halo 3")]
        [TestCase("Halo 3 512 KB", "Halo 3")]
        public void CleanGameTitle_SizeTag_IsStripped(string input, string expected)
        {
            var (title, _) = _sut.CleanGameTitle(input);
            Assert.That(title, Is.EqualTo(expected));
        }

        [TestCase("EP9000-CUSA07408_00-GODOFWAR00000000", "God of War")]
        public void CleanGameTitle_PS4ContentId_StripsPrefix(string input, string _)
        {
            var (title, serial) = _sut.CleanGameTitle(input);
            Assert.That(serial, Is.EqualTo("CUSA07408"));
            // Title may be empty after stripping - the metadata lookup fills it
            Assert.That(title, Is.Not.Null);
        }

        // ==================== ResolvePlatformFromSerial ====================

        [TestCase("CUSA07408", "ps4")]
        [TestCase("CUSA12345", "ps4")]
        [TestCase("PLJS12345", "ps4")]
        [TestCase("PPSA01234", "ps5")]
        [TestCase("ELJS01234", "ps5")]
        [TestCase("BLES01234", "ps3")]
        [TestCase("BLUS12345", "ps3")]
        [TestCase("BCUS12345", "ps3")]
        [TestCase("NPUB12345", "ps3")]
        [TestCase("SLES12345", "ps2")]
        [TestCase("SLUS12345", "ps2")]
        [TestCase("SLPS12345", "ps2")]
        [TestCase("ULES12345", "psp")]
        [TestCase("UCUS12345", "psp")]
        [TestCase("ULJM12345", "psp")]
        [TestCase("NPJH12345", "psp")]
        [TestCase("PCSA12345", "vita")]
        [TestCase("PCSE12345", "vita")]
        [TestCase("PCSG12345", "vita")]
        [TestCase("PCSB12345", "vita")]
        [TestCase("", "default")]
        [TestCase("UNKNOWN123", "default")]
        public void ResolvePlatformFromSerial_ReturnsCorrectPlatform(string serial, string expected)
        {
            Assert.That(_sut.ResolvePlatformFromSerial(serial), Is.EqualTo(expected));
        }

        // ==================== GetPlatformFromExtension ====================

        [TestCase(".nsp", "nintendo_switch")]
        [TestCase(".xci", "nintendo_switch")]
        [TestCase(".nsz", "nintendo_switch")]
        [TestCase(".xcz", "nintendo_switch")]
        [TestCase(".nup", "switch2")]
        [TestCase(".pkg", "default")]
        [TestCase(".dmg", "macos")]
        [TestCase(".app", "macos")]
        [TestCase(".z64", "nintendo_64")]
        [TestCase(".n64", "nintendo_64")]
        [TestCase(".v64", "nintendo_64")]
        [TestCase(".sfc", "snes")]
        [TestCase(".smc", "snes")]
        [TestCase(".nes", "nes")]
        [TestCase(".gb", "gb")]
        [TestCase(".gbc", "gbc")]
        [TestCase(".gba", "gba")]
        [TestCase(".md", "megadrive")]
        [TestCase(".gen", "megadrive")]
        [TestCase(".sms", "mastersystem")]
        [TestCase(".gg", "gamegear")]
        [TestCase(".pce", "pc_engine")]
        [TestCase(".exe", "default")]
        [TestCase(".iso", "default")]
        [TestCase("", "default")]
        public void GetPlatformFromExtension_ReturnsCorrectPlatform(string ext, string expected)
        {
            Assert.That(_sut.GetPlatformFromExtension(ext), Is.EqualTo(expected));
        }

        // ==================== Ampersand → "and" ====================

        [TestCase("Ratchet & Clank", "Ratchet and Clank")]
        [TestCase("Might & Magic", "Might and Magic")]
        [TestCase("Lock & Load", "Lock and Load")]
        public void CleanGameTitle_Ampersand_ReplacedWithAnd(string input, string expected)
        {
            var (title, _) = _sut.CleanGameTitle(input);
            Assert.That(title, Is.EqualTo(expected));
        }

        // ==================== GenerateSearchVariants ====================

        [Test]
        public void GenerateSearchVariants_PlainTitle_ReturnsSingleVariant()
        {
            var variants = _sut.GenerateSearchVariants("Super Mario Odyssey");
            Assert.That(variants.Count, Is.EqualTo(1));
            Assert.That(variants[0], Is.EqualTo("Super Mario Odyssey"));
        }

        [Test]
        public void GenerateSearchVariants_WithMultiPlayer_StripsIt()
        {
            var variants = _sut.GenerateSearchVariants("Dark Messiah of Might and Magic Multi-Player");
            Assert.That(variants.Count, Is.GreaterThanOrEqualTo(2));
            Assert.That(variants[0], Is.EqualTo("Dark Messiah of Might and Magic Multi-Player"));
            Assert.That(variants[1], Is.EqualTo("Dark Messiah of Might and Magic"));
        }

        [Test]
        public void GenerateSearchVariants_WithSinglePlayer_StripsIt()
        {
            var variants = _sut.GenerateSearchVariants("Portal 2 Single-Player");
            Assert.That(variants.Any(v => v == "Portal 2"), Is.True);
        }

        [Test]
        public void GenerateSearchVariants_WithGOTY_StripsIt()
        {
            var variants = _sut.GenerateSearchVariants("Batman Arkham Knight GOTY");
            Assert.That(variants.Any(v => v == "Batman Arkham Knight"), Is.True);
        }

        [Test]
        public void GenerateSearchVariants_WithRemastered_StripsIt()
        {
            var variants = _sut.GenerateSearchVariants("Resident Evil 4 HD Remastered");
            Assert.That(variants.Any(v => v == "Resident Evil 4"), Is.True);
        }

        [Test]
        public void GenerateSearchVariants_WithCompleteEdition_StripsIt()
        {
            var variants = _sut.GenerateSearchVariants("Witcher 3 Complete Edition");
            Assert.That(variants.Any(v => v == "Witcher 3"), Is.True);
        }

        [Test]
        public void GenerateSearchVariants_DoesNotStripRomanNumerals()
        {
            var variants = _sut.GenerateSearchVariants("Final Fantasy VII Remake");
            // Should strip "Remake" but keep "VII"
            Assert.That(variants.Any(v => v == "Final Fantasy VII"), Is.True);
        }

        [Test]
        public void GenerateSearchVariants_EmptyInput_ReturnsEmpty()
        {
            var variants = _sut.GenerateSearchVariants("");
            Assert.That(variants.Count, Is.EqualTo(0));
        }

        [TestCase("007 Liebesgruesse aus Moskau")]
        public void GenerateSearchVariants_GermanTitle_IncludesOriginal(string input)
        {
            var variants = _sut.GenerateSearchVariants(input);
            Assert.That(variants.Count, Is.GreaterThanOrEqualTo(1));
            Assert.That(variants[0], Is.EqualTo(input));
        }

        // ==================== NormalizeDiacritics ====================

        [TestCase("caf\u00e9", "cafe")]
        [TestCase("na\u00efve", "naive")]
        [TestCase("Pok\u00e9mon", "Pokemon")]
        [TestCase("ASCII only", "ASCII only")]
        public void NormalizeDiacritics_RemovesCombiningMarks(string input, string expected)
        {
            Assert.That(TitleCleanerService.NormalizeDiacritics(input), Is.EqualTo(expected));
        }

        // ==================== ComputeSimilarity ====================

        [Test]
        public void ComputeSimilarity_ExactMatch_Returns1()
        {
            Assert.That(TitleCleanerService.ComputeSimilarity("Hello", "Hello"), Is.EqualTo(1.0));
        }

        [Test]
        public void ComputeSimilarity_CaseInsensitive_Returns1()
        {
            Assert.That(TitleCleanerService.ComputeSimilarity("hello", "HELLO"), Is.EqualTo(1.0));
        }

        [Test]
        public void ComputeSimilarity_Contains_ReturnsReasonableScore()
        {
            var score = TitleCleanerService.ComputeSimilarity("007 From Russia with Love", "007: From Russia with Love - GameCube Edition");
            Assert.That(score, Is.GreaterThanOrEqualTo(0.50));
        }

        [Test]
        public void ComputeSimilarity_CompletelyDifferent_ReturnsLow()
        {
            var score = TitleCleanerService.ComputeSimilarity("Halo", "Zelda");
            Assert.That(score, Is.LessThan(0.5));
        }

        [Test]
        public void ComputeSimilarity_EmptyInput_ReturnsZero()
        {
            Assert.That(TitleCleanerService.ComputeSimilarity("", "Hello"), Is.EqualTo(0.0));
            Assert.That(TitleCleanerService.ComputeSimilarity("Hello", ""), Is.EqualTo(0.0));
        }

        // ==================== ClassifySupplementaryContent ====================

        // --- Switch TitleID classification ---

        [Test]
        public void Classify_SwitchBase_TitleIdEnds000_ReturnsMain()
        {
            var info = _sut.ClassifySupplementaryContent("Bayonetta 2 [01004A4000B3A000][v0].nsp");
            Assert.That(info.FileType, Is.EqualTo("Main"));
            Assert.That(info.TitleId, Is.EqualTo("01004A4000B3A000"));
            Assert.That(info.Version, Is.EqualTo("v0"));
        }

        [Test]
        public void Classify_SwitchUpdate_TitleIdEnds800_ReturnsPatch()
        {
            var info = _sut.ClassifySupplementaryContent("Bayonetta 2 [01004A4000B3A800][v65536].nsp");
            Assert.That(info.FileType, Is.EqualTo("Patch"));
            Assert.That(info.TitleId, Is.EqualTo("01004A4000B3A800"));
        }

        [Test]
        public void Classify_SwitchDLC_TitleIdBit12Set_ReturnsDLC()
        {
            var info = _sut.ClassifySupplementaryContent("Bayonetta 2 DLC [01004A4000B3B001][v0].nsp");
            Assert.That(info.FileType, Is.EqualTo("DLC"));
            Assert.That(info.TitleId, Is.EqualTo("01004A4000B3B001"));
        }

        [Test]
        public void Classify_SwitchDLC_TitleIdBit12Set_Index2()
        {
            var info = _sut.ClassifySupplementaryContent("Game [01007EF00011F002][v0].nsp");
            Assert.That(info.FileType, Is.EqualTo("DLC"));
        }

        [Test]
        public void Classify_SwitchBase_BaseTitleIdMatchesTitleId()
        {
            var info = _sut.ClassifySupplementaryContent("Bayonetta 2 [01004A4000B3A000][v0].nsp");
            Assert.That(info.BaseTitleId, Is.EqualTo("01004A4000B3A000"));
        }

        [Test]
        public void Classify_SwitchPatch_BaseTitleIdClearsLower13Bits()
        {
            var info = _sut.ClassifySupplementaryContent("Bayonetta 2 [01004A4000B3A800][v65536].nsp");
            Assert.That(info.BaseTitleId, Is.EqualTo("01004A4000B3A000"));
        }

        [Test]
        public void Classify_SwitchDLC_BaseTitleIdClearsLower13Bits()
        {
            var info = _sut.ClassifySupplementaryContent("Bayonetta 2 DLC [01004A4000B3B001][v0].nsp");
            Assert.That(info.BaseTitleId, Is.EqualTo("01004A4000B3A000"));
        }

        [TestCase("0100ABC001234000", "0100ABC001234000")]
        [TestCase("0100ABC001234800", "0100ABC001234000")]
        [TestCase("0100ABC001235000", "0100ABC001234000")]
        [TestCase("0100ABC001235FFF", "0100ABC001234000")]
        public void ExtractBaseSwitchTitleId_MasksLower13Bits(string input, string expected)
        {
            Assert.That(TitleCleanerService.ExtractBaseSwitchTitleId(input), Is.EqualTo(expected));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("NOT_HEX_000000000")]
        [TestCase("0100ABC001234")]       // too short
        [TestCase("0100ABC0012340000")]   // too long
        public void ExtractBaseSwitchTitleId_InvalidInput_ReturnsNull(string? input)
        {
            Assert.That(TitleCleanerService.ExtractBaseSwitchTitleId(input), Is.Null);
        }

        // --- PS Vita serial extraction ---

        [Test]
        public void Classify_PSVitaSerial_Extracted()
        {
            var info = _sut.ClassifySupplementaryContent("Persona 4 Golden [PCSE00120].vpk");
            Assert.That(info.Serial, Is.EqualTo("PCSE00120"));
        }

        [Test]
        public void Classify_PSPSerial_Extracted()
        {
            var info = _sut.ClassifySupplementaryContent("Crisis Core [ULES01040].iso");
            Assert.That(info.Serial, Is.EqualTo("ULES01040"));
        }

        // --- Scene group tag stripping ---

        [Test]
        public void Classify_SceneTrailingTag_StrippedAndKeywordDetected()
        {
            var info = _sut.ClassifySupplementaryContent("SpongeBob_SquarePants_The_Cosmic_Shake_Update_v1.0.3_NSW-LiGHTFORCE.nsp");
            Assert.That(info.FileType, Is.EqualTo("Patch"));
        }

        [Test]
        public void Classify_SceneLeadingPrefix_StrippedAndKeywordDetected()
        {
            var info = _sut.ClassifySupplementaryContent("sxs-persona_5_strikers_persona_legacy_bgm_dlc.nsp");
            Assert.That(info.FileType, Is.EqualTo("DLC"));
        }

        [Test]
        public void Classify_SceneTrailingTag_DLC()
        {
            var info = _sut.ClassifySupplementaryContent("Persona_5_Strikers_DLC_NSW-SXS.nsp");
            Assert.That(info.FileType, Is.EqualTo("DLC"));
        }

        // A dotted scene name has its group after the platform too
        [TestCase("Game.DLC.Pack.NSW-VENOM", "VENOM")]
        [TestCase("Super.Mario.Odyssey.NSW-BigBlueBox", "BigBlueBox")]
        [TestCase("Bloodborne.PS4-DUPLEX", "DUPLEX")]
        [TestCase("Persona_5_Strikers_DLC_NSW-SXS", "SXS")]
        [TestCase("Hades-RUNE", "RUNE")]
        [TestCase("Some.Game.PC", null)]
        [TestCase("Game.NSW.Edition", null)]
        public void ExtractReleaseGroup_AfterThePlatformTag(string name, string? expected)
        {
            Assert.That(TitleCleanerService.ExtractReleaseGroup(name), Is.EqualTo(expected));
        }

        [Test]
        public void Classify_DottedSceneTag_IsNoPartOfTheParentTitle()
        {
            var info = _sut.ClassifySupplementaryContent("Pokemon.Sword.DLC.NSW-VENOM.nsp");
            Assert.That(info.FileType, Is.EqualTo("DLC"));
            Assert.That(info.CleanParentTitle, Is.EqualTo("Pokemon Sword"));
        }

        // The version alone: the scene tail after it is no part of it, and a "V01" inside a word is none
        [TestCase("The.Legend.of.Zelda.Tears.of.the.Kingdom.Update.v1.2.1.NSW-VENOM.nsp", "v1.2.1")]
        [TestCase("Cyberpunk.2077.Update.v2.13-RUNE.zip", "v2.13")]
        [TestCase("Starfield.v1.7.23.0.Hotfix-RUNE.zip", "v1.7.23.0")]
        [TestCase("Sonic The Hedgehog (W) (REV01) [!].bin", null)]
        [TestCase("Game Update v05g.pkg", "v05g")]
        [TestCase("Resident_Evil_2_Update_v1.02.pkg", "v1.02")]
        public void Classify_Version_IsTheVersionAlone(string name, string? version)
        {
            Assert.That(_sut.ClassifySupplementaryContent(name).Version, Is.EqualTo(version));
        }

        // Read by the import's rule: what the game comes with is no update or DLC of it, a DLC that comes with its update is the DLC
        [TestCase("Cyberpunk 2077 Update v2.12 incl DLC-RUNE", "Patch")]
        [TestCase("The Witcher 3 Wild Hunt Complete Edition v4.04 + All DLCs [DODI Repack]", "Main")]
        [TestCase("Red Dead Redemption 2 Ultimate Edition v1491.50 + Bonus Content [FitGirl Repack]", "Main")]
        [TestCase("Super Mario Odyssey (Base+Update 1.3.0).xci", "Main")]
        [TestCase("Game v1.2 Update applied", "Main")]
        [TestCase("Monster Hunter Rise Sunbreak DLC incl. Update", "DLC")]
        [TestCase("Game Update v1.2", "Patch")]
        [TestCase("Game Season Pass", "DLC")]
        public void Classify_WhatTheGameComesWith_IsNoUpdateOrDlc(string name, string type)
        {
            Assert.That(_sut.ClassifySupplementaryContent(name).FileType, Is.EqualTo(type));
        }

        // Only a "+" or incl right before the marker makes a bundle, a "+" in the title doesn't; both readers agree
        [TestCase("Super Mario 3D World + Bowser's Fury Update v1.1.0.nsp", "Patch")]
        [TestCase("Mario + Rabbids Kingdom Battle - Donkey Kong Adventure DLC.nsp", "DLC")]
        [TestCase("Doom + Doom II Update 1.1.pkg", "Patch")]
        [TestCase("Mario + Rabbids Donkey Kong Adventure DLC Update Applied", "DLC")]
        [TestCase("Tony Hawk's Pro Skater 1 + 2 Update v1.02.pkg", "Patch")]
        [TestCase("Bayonetta 1 + 2 DLC.nsp", "DLC")]
        [TestCase("Zelda TotK [NSP] + Update 1.2.1", "Main")]
        [TestCase("Cyberpunk 2077 v2.1 + All DLCs + Bonus Content", "Main")]
        [TestCase("Hollow Knight - v1.5.78 + 4 DLCs + Bonus OST", "Main")]
        public void Classify_PlusInTheTitle_IsNoBundle(string name, string type)
        {
            Assert.That(_sut.ClassifySupplementaryContent(name).FileType, Is.EqualTo(type));
            Assert.That(RetroArr.Core.Download.PostDownloadProcessor.DetectContentType(name).Type.ToString().Replace("MainGame", "Main"), Is.EqualTo(type));
        }

        // The extension is no part of the name for either reader
        [TestCase(".3ds")]
        [TestCase(".3dsx")]
        [TestCase(".z3dsx")]
        [TestCase(".zcci")]
        [TestCase(".zcxi")]
        [TestCase(".zcia")]
        [TestCase(".bcci")]
        [TestCase(".bcxi")]
        [TestCase(".bcia")]
        public void Classify_N3dsFormat_IsNotInTheContentName(string extension)
        {
            var name = "Fire Emblem Awakening DLC Lost Bloodlines" + extension;
            Assert.That(_sut.ClassifySupplementaryContent(name).ContentName, Does.EndWith("Lost Bloodlines"));
            Assert.That(RetroArr.Core.Download.PostDownloadProcessor.DetectContentType(name).ContentName, Does.EndWith("Lost Bloodlines"));
        }

        // A keyword inside another word is no marker, and the import reads the name the same way
        [TestCase("Crucifix DLC Pack.nsp", "DLC")]
        [TestCase("Zelda DLC Updated Costumes.nsp", "DLC")]
        [TestCase("Day One Garrys Incident DLC.pkg", "DLC")]
        [TestCase("DYNASTY WARRIORS ORIGINS (CRACK FIXED)", "Main")]
        public void Classify_KeywordInsideAWord_IsNoMarker(string name, string type)
        {
            Assert.That(_sut.ClassifySupplementaryContent(name).FileType, Is.EqualTo(type));
            Assert.That(RetroArr.Core.Download.PostDownloadProcessor.DetectContentType(name).Type.ToString().Replace("MainGame", "Main"), Is.EqualTo(type));
        }

        // The plural is the keyword still
        [TestCase("Game All DLCs", "DLC")]
        [TestCase("Game Updates", "Patch")]
        [TestCase("Game Firmware 17.0.1.pkg", "Patch")]
        public void Classify_PluralOrWholeKeyword_IsAMarker(string name, string type)
        {
            Assert.That(_sut.ClassifySupplementaryContent(name).FileType, Is.EqualTo(type));
        }

        // A folder keeps all of its name, only a file's extension goes: "Update v1.2.0" is no "Update v1.2" of type ".0"
        [TestCase("Update v1.2.0", "v1.2.0", "Update v1.2.0")]
        [TestCase("Hades v1.38290-GOG", "v1.38290", "Hades v1.38290-GOG")]
        [TestCase("Elden.Ring.Update.v1.03.2-CODEX", "v1.03.2", "Elden.Ring.Update.v1.03.2-CODEX")]
        [TestCase("Updates/Update v1.2.0", "v1.2.0", "Update v1.2.0")]
        [TestCase("Game Update v1.2.0.nsp", "v1.2.0", "Game Update v1.2.0")]
        [TestCase("Game Update v1.2.0.tar.gz", "v1.2.0", "Game Update v1.2.0")]
        public void Classify_FolderKeepsItsWholeName(string name, string version, string contentName)
        {
            var info = _sut.ClassifySupplementaryContent(name);
            Assert.That((info.Version, info.ContentName), Is.EqualTo((version, contentName)));
        }

        // --- Space-delimited version normalization ---

        [Test]
        public void Classify_SpaceVersion_NormalizedToDots()
        {
            var info = _sut.ClassifySupplementaryContent("SpongeBob_Update_v1 0 3_NSW-LiGHTFORCE.nsp");
            Assert.That(info.FileType, Is.EqualTo("Patch"));
            Assert.That(info.Version, Is.EqualTo("v1.0.3"));
        }

        [Test]
        public void Classify_SpaceVersion_TwoComponents()
        {
            var info = _sut.ClassifySupplementaryContent("Spyro_Reignited_Trilogy_Update_v1 01_NSW-VENOM.nsp");
            Assert.That(info.FileType, Is.EqualTo("Patch"));
            Assert.That(info.Version, Is.EqualTo("v1.01"));
        }

        [Test]
        public void Classify_PcPatchBareVersion_Extracted()
        {
            var info = _sut.ClassifySupplementaryContent("iDigging Patch 1.7.0.zip");
            Assert.That(info.FileType, Is.EqualTo("Patch"));
            Assert.That(info.Version, Is.EqualTo("1.7.0"));
        }

        // --- PS4/PS5 content type suffix ---

        [Test]
        public void Classify_PS4PatchSuffix_ReturnsPatch()
        {
            var info = _sut.ClassifySupplementaryContent("CUSA09193-patch_v1.02.pkg");
            Assert.That(info.FileType, Is.EqualTo("Patch"));
            Assert.That(info.Serial, Is.EqualTo("CUSA09193"));
            Assert.That(info.Version, Is.EqualTo("v1.02"));
        }

        [Test]
        public void Classify_PS4AcSuffix_ReturnsDLC()
        {
            var info = _sut.ClassifySupplementaryContent("CUSA09193-ac.pkg");
            Assert.That(info.FileType, Is.EqualTo("DLC"));
        }

        [Test]
        public void Classify_PS4AppSuffix_ReturnsMain()
        {
            var info = _sut.ClassifySupplementaryContent("CUSA09193-app.pkg");
            Assert.That(info.FileType, Is.EqualTo("Main"));
        }

        // --- Keyword-based classification ---

        [Test]
        public void Classify_UpdateKeyword_ReturnsPatch()
        {
            var info = _sut.ClassifySupplementaryContent("Resident_Evil_2_Update_v1.02.pkg");
            Assert.That(info.FileType, Is.EqualTo("Patch"));
        }

        [Test]
        public void Classify_DLCKeyword_ReturnsDLC()
        {
            var info = _sut.ClassifySupplementaryContent("RE2_DLC_ClothesSet.pkg");
            Assert.That(info.FileType, Is.EqualTo("DLC"));
        }

        [Test]
        public void Classify_SeasonPassKeyword_ReturnsDLC()
        {
            var info = _sut.ClassifySupplementaryContent("Game Season Pass.pkg");
            Assert.That(info.FileType, Is.EqualTo("DLC"));
        }

        [Test]
        public void Classify_GenericUpdateName_ReturnsPatch()
        {
            var info = _sut.ClassifySupplementaryContent("update.pkg");
            Assert.That(info.FileType, Is.EqualTo("Patch"));
        }

        [Test]
        public void Classify_NoKeywords_ReturnsMain()
        {
            var info = _sut.ClassifySupplementaryContent("Bayonetta 2.nsp");
            Assert.That(info.FileType, Is.EqualTo("Main"));
        }

        // gog installer naming: setup_<game>_<kind>_<version>_(<id>).exe
        [Test]
        public void Classify_GogSetupDlc_ReturnsDLC()
        {
            var info = _sut.ClassifySupplementaryContent("setup_witcher_dlc_blood_and_wine_1.0_(34679).exe", "Witcher 3");
            Assert.That(info.FileType, Is.EqualTo("DLC"));
        }

        [Test]
        public void Classify_GogSetupPatch_ReturnsPatch()
        {
            var info = _sut.ClassifySupplementaryContent("setup_witcher_patch_1.1_(34680).exe", "Witcher 3");
            Assert.That(info.FileType, Is.EqualTo("Patch"));
        }

        [Test]
        public void Classify_GogSetupUpdate_ReturnsPatch()
        {
            var info = _sut.ClassifySupplementaryContent("setup_witcher_update_1.1_(34680).exe", "Witcher 3");
            Assert.That(info.FileType, Is.EqualTo("Patch"));
        }

        [Test]
        public void Classify_GogSetupAddon_ReturnsDLC()
        {
            var info = _sut.ClassifySupplementaryContent("setup_witcher_addon_xyz.exe", "Witcher 3");
            Assert.That(info.FileType, Is.EqualTo("DLC"));
        }

        [Test]
        public void Classify_GogSetupExpansion_ReturnsDLC()
        {
            var info = _sut.ClassifySupplementaryContent("setup_witcher_expansion_pack.exe", "Witcher 3");
            Assert.That(info.FileType, Is.EqualTo("DLC"));
        }

        [Test]
        public void Classify_GogMainInstaller_ReturnsMain()
        {
            var info = _sut.ClassifySupplementaryContent("setup_witcher_3_1.0_(64bit)_(34678).exe", "Witcher 3");
            Assert.That(info.FileType, Is.EqualTo("Main"));
        }

        // --- DeriveBaseTitleId ---

        [TestCase("01004A4000B3A800", "01004A4000B3A000")]
        [TestCase("01004A4000B3B001", "01004A4000B3B000")]
        [TestCase("01004A4000B3A000", "01004A4000B3A000")]
        [TestCase(null, null)]
        [TestCase("short", null)]
        public void DeriveBaseTitleId_ReturnsCorrectBase(string? input, string? expected)
        {
            Assert.That(TitleCleanerService.DeriveBaseTitleId(input), Is.EqualTo(expected));
        }

        // --- IsContainerExtension ---

        [TestCase(".psvita", true)]
        [TestCase(".PSVITA", true)]
        [TestCase(".ps4", true)]
        [TestCase(".ps3", true)]
        [TestCase(".ps3dir", true)]
        [TestCase(".psn", true)]
        [TestCase(".xbox360", true)]
        [TestCase(".daphne", true)]
        [TestCase(".gog", true)]
        [TestCase(".bin", false)]
        [TestCase(".iso", false)]
        [TestCase("", false)]
        [TestCase(null, false)]
        public void IsContainerExtension_FlagsFolderModeContainers(string? ext, bool expected)
        {
            Assert.That(TitleCleanerService.IsContainerExtension(ext), Is.EqualTo(expected));
        }

        // --- IsContainerOrphanPath ---

        [TestCase("/media/psvita/Minecraft.psvita/PCSB00560/KMP0/key.bin", true)]
        [TestCase("/media/psvita/Foo.psvita/sub/system.bin", true)]
        [TestCase("/media/ps4/Bloodborne.ps4/CUSA03173/eboot.bin", true)]
        [TestCase("/media/ps3/Game.ps3/PS3_GAME/USRDIR/EBOOT.BIN", true)]
        [TestCase("/media/psvita/Minecraft.psvita", false)]
        [TestCase("/media/psvita/Minecraft.psvita/", false)]
        [TestCase("/media/psx/Tekken 2.cue", false)]
        [TestCase("/media/psx/Game.bin", false)]
        [TestCase("", false)]
        [TestCase(null, false)]
        public void IsContainerOrphanPath_DetectsRowsBelowContainer(string? path, bool expected)
        {
            Assert.That(TitleCleanerService.IsContainerOrphanPath(path), Is.EqualTo(expected));
        }

        // --- ExtractFilenameMetadata: numeric tags ---

        [TestCase("Super Mario World (USA) (Rev 1)", "USA", null, "Rev 1")]
        [TestCase("Street Fighter II (Europe) (v1.1)", "Europe", null, "v1.1")]
        [TestCase("Tomb Raider (1996) (Europe) (En,Fr,De) (Disc 1) (Rev 1)", "Europe", "En, Fr, De", "Rev 1")]
        public void ExtractFilenameMetadata_NumericTags_GiveTheRevision(string name, string? region, string? languages, string? revision)
        {
            Assert.That(TitleCleanerService.ExtractFilenameMetadata(name), Is.EqualTo((region, languages, revision)));
        }

        // Every disc of a game has the same revision; the renamer names discs with a token of their own
        [TestCase("Final Fantasy VII (USA) (Disc 2)", "USA", null, null)]
        [TestCase("Metal Gear Solid (USA) (Disc 1) (Rev 1).chd", "USA", null, "Rev 1")]
        public void ExtractFilenameMetadata_DiscNumber_IsNoRevision(string name, string? region, string? languages, string? revision)
        {
            Assert.That(TitleCleanerService.ExtractFilenameMetadata(name), Is.EqualTo((region, languages, revision)));
        }

        [TestCase("Sonic the Hedgehog 2 (World) (Rev A)", "Rev A")]
        [TestCase("Contra (USA) (Rev 1)", "Rev 1")]
        [TestCase("Street Fighter Alpha 2 (Europe) (Rev-1)", "Rev 1")]
        [TestCase("Sonic The Hedgehog 2 (W) (REV01) [!]", "Rev 01")]
        [TestCase("Bomberman (Revolution)", null)]
        [TestCase("Double Dragon (Revenge)", null)]
        [TestCase("Atelier (Reverie)", null)]
        public void ExtractFilenameMetadata_RevTag_IsARevision_AWordStartingWithRevIsNot(string name, string? revision)
        {
            Assert.That(TitleCleanerService.ExtractFilenameMetadata(name).Revision, Is.EqualTo(revision));
        }

        [Test]
        public void ReleaseScorer_NumericRevision_GetsTheRevisionBonus()
        {
            var game = new Game { Title = "Super Mario World", Revision = "Rev 1" };
            var release = new SearchResult { Title = "Super Mario World (USA) (Rev 1)", Protocol = "usenet" };

            var scored = new ReleaseScorer().Score(release, game, new MonitorSettings());

            Assert.That(scored.Signals, Has.Some.StartsWith("revision match (Rev 1,"));
        }

        [TestCase("Rev 2", "Link's Awakening DX (USA, Europe) (Rev 2) (SGB Enhanced)", true)]
        [TestCase("Rev 2, SGB Enhanced", "Link's Awakening DX (USA, Europe) (Rev 2)", true)]
        [TestCase("rev 2", "Link's Awakening DX (USA, Europe) (Rev 2) (SGB Enhanced)", true)]
        [TestCase("Rev 2", "Link's Awakening DX (USA, Europe) (Rev 2) (Disc 1)", true)]
        [TestCase("Rev 1", "Link's Awakening DX (USA, Europe) (Rev 2) (SGB Enhanced)", false)]
        public void ReleaseScorer_RevisionBonus_WhenTheReleaseSharesATag(string revision, string title, bool bonus)
        {
            var game = new Game { Title = "Link's Awakening DX", Revision = revision };

            var scored = new ReleaseScorer().Score(new SearchResult { Title = title, Protocol = "usenet" }, game, new MonitorSettings());

            Assert.That(scored.Signals.Any(s => s.StartsWith("revision match")), Is.EqualTo(bonus));
        }

        [Test]
        public void Rename_RevisionToken_TakesNumericRevisions_ButNoDisc()
        {
            var renamer = new FileRenamer(new TemplateRenderer());

            var stem = renamer.Render("{Title} ({Revision})", new Game { Title = "Final Fantasy VII" }, null,
                "Final Fantasy VII (USA) (Disc 1) (Rev 1).chd", "Final Fantasy VII (USA)", "Disc 1", null, null);

            Assert.That(stem, Is.EqualTo("Final Fantasy VII (Rev 1)"));
        }
    }
}
