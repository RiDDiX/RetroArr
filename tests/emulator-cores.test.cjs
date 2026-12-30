const fs = require('fs');
const path = require('path');
const nodeAssert = require('assert');

const read = (...p) => fs.readFileSync(path.join(__dirname, '..', ...p), 'utf8');
const between = (text, start, end) => {
  const from = text.indexOf(start);
  nodeAssert(from >= 0, `${start} not found`);
  return text.slice(from, text.indexOf(end, from));
};

// Systems the player uses and the cores EmulatorJS has for them (its own table, 4.3.0-pre).
// It starts the first one. Any other name is looked up as cores/<name>-wasm.data and ends in "Error downloading core".
const EMULATORJS = {
  nes: ['fceumm', 'nestopia'],
  snes: ['snes9x', 'bsnes'],
  n64: ['mupen64plus_next', 'parallel_n64'],
  gb: ['gambatte'],
  gba: ['mgba'],
  nds: ['melonds', 'desmume', 'desmume2015'],
  vb: ['beetle_vb'],
  segaMS: ['smsplus', 'genesis_plus_gx', 'genesis_plus_gx_wide', 'picodrive'],
  segaMD: ['genesis_plus_gx', 'genesis_plus_gx_wide', 'picodrive'],
  segaGG: ['genesis_plus_gx', 'genesis_plus_gx_wide'],
  segaCD: ['genesis_plus_gx', 'genesis_plus_gx_wide', 'picodrive'],
  sega32x: ['picodrive'],
  segaSaturn: ['yabause'],
  psx: ['pcsx_rearmed', 'mednafen_psx_hw'],
  psp: ['ppsspp'],
  atari2600: ['stella2014'],
  atari5200: ['a5200'],
  atari7800: ['prosystem'],
  jaguar: ['virtualjaguar'],
  lynx: ['handy'],
  arcade: ['fbneo', 'fbalpha2012_cps1', 'fbalpha2012_cps2', 'same_cdi'],
  pce: ['mednafen_pce'],
};

const slugs = Object.fromEntries(
  [...read('src', 'RetroArr.Core', 'Games', 'PlatformDefinitions.cs').matchAll(/new Platform \{ Id = (\d+),.*? Slug = "([^"]+)"/g)]
    .map(m => [m[1], m[2]]));

const controller = read('src', 'RetroArr.Api.V3', 'Emulator', 'EmulatorController.cs');
const backend = Object.fromEntries(
  [...between(controller, ' PlatformIdToCore = new()', '};').matchAll(/\{ (\d+), "([^"]+)" \}/g)].map(m => [slugs[m[1]], m[2]]));

const player = read('frontend', 'src', 'components', 'EmulatorPlayer.tsx');
const frontend = Object.fromEntries(
  [...between(player, 'const PLATFORM_TO_CORE', '};').matchAll(/^\s*'?(\w+)'?: '([^']+)'/gm)].map(m => [m[1], m[2]]));

nodeAssert(Object.keys(backend).length > 20, 'The backend core map was not read');
nodeAssert.deepStrictEqual(frontend, backend, 'EmulatorPlayer.tsx and EmulatorController.cs must map the same platforms to the same cores');

for (const [slug, core] of Object.entries(backend)) {
  nodeAssert(core in EMULATORJS, `EmulatorJS has no system "${core}" (${slug})`);
}

const settings = read('frontend', 'src', 'components', 'EmulatorJsSettings.tsx');
const rows = {
  'Nintendo Entertainment System': 'nes', 'Super Nintendo': 'snes', 'Nintendo 64': 'n64', 'Game Boy': 'gb', 'Game Boy Color': 'gbc',
  'Game Boy Advance': 'gba', 'Nintendo DS': 'nds', 'Virtual Boy': 'virtualboy', 'Sega Master System': 'mastersystem',
  'Sega Mega Drive / Genesis': 'megadrive', 'Sega Game Gear': 'gamegear', 'Sega Saturn': 'saturn', 'Sega 32X': '32x', 'Sega CD': 'segacd',
  'PlayStation': 'ps1', 'PlayStation Portable': 'psp', 'Atari 2600': 'atari2600', 'Atari 7800': 'atari7800', 'Atari Lynx': 'lynx',
  'Atari Jaguar': 'jaguar', 'PC Engine / TurboGrafx-16': 'pcengine', 'Arcade (MAME)': 'arcade',
};
const listed = [...settings.matchAll(/\{ platform: '([^']+)', core: '([^']+)'/g)];
nodeAssert.deepStrictEqual(listed.map(m => m[1]).sort(), Object.keys(rows).sort(), 'The core list of the settings page has other platforms');
for (const [, platform, core] of listed) {
  nodeAssert.strictEqual(core, EMULATORJS[backend[rows[platform]]][0], `Settings page: not the core the player starts (${platform})`);
}

const details = read('frontend', 'src', 'pages', 'GameDetails.tsx');
nodeAssert(/if \(config\?\.missingBios\) \{\s*setShowMissingBios\(true\);\s*\} else if \(config\) \{\s*setShowEmulator\(true\);/.test(details),
  'Without a BIOS the core needs, the page must say so instead of opening the player');

console.log('emulator-cores: ok');
