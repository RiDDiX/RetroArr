import { describe, expect, it } from 'vitest';
import { gogDownloadRows, type GogDownload } from '../gogDownloads';

const ctx = { gogId: '42', gameTitle: 'Hades', detectedPlatform: 'GOG Galaxy', platformFolder: 'gog', unknownSize: 'Unknown' };
const file = (over: Partial<GogDownload>): GogDownload =>
  ({ platform: 'windows', name: 'Hades', size: '1.2 GB', sizeBytes: 1288490189, language: 'English', manualUrl: '/downlink/hades/en1installer0', ...over });

describe('gogDownloadRows', () => {
  it('shows the size from the bytes and sorts by them', () => {
    const [row] = gogDownloadRows([file({})], ctx);
    expect(row.size).toBe(1288490189);
    expect(row.formattedSize).toBe('1.20 GB');
  });

  it('falls back to the GOG size text, then to unknown', () => {
    const [text, unknown, zero] = gogDownloadRows([
      file({ sizeBytes: null, size: '850 MB' }),
      file({ sizeBytes: undefined, size: null, manualUrl: '/downlink/hades/en1installer1' }),
      file({ sizeBytes: 0, size: null, manualUrl: '/downlink/hades/en1installer2' }),
    ], ctx);
    expect([text.size, text.formattedSize]).toEqual([0, '850 MB']);
    expect([unknown.size, unknown.formattedSize]).toEqual([0, 'Unknown']);
    expect([zero.size, zero.formattedSize]).toEqual([0, 'Unknown']);
  });

  it('names the game once and adds platform and language', () => {
    const [same, patch, bare] = gogDownloadRows([
      file({}),
      file({ name: 'Hades Patch 1.2', manualUrl: '/downlink/hades/en1patch1' }),
      file({ name: undefined, platform: undefined, language: null, manualUrl: '/downlink/hades/x' }),
    ], ctx);
    expect(same.title).toBe('[GOG] Hades (windows, English)');
    expect(patch.title).toBe('[GOG] Hades - Hades Patch 1.2 (windows, English)');
    expect(bare.title).toBe('[GOG] Hades');
  });

  it('marks the row as gog and keeps the file for the direct download', () => {
    const [row] = gogDownloadRows([file({})], ctx);
    expect(row.protocol).toBe('gog');
    expect(row.gogDownload.manualUrl).toBe('/downlink/hades/en1installer0');
    expect([row.detectedPlatform, row.platformFolder]).toEqual(['GOG Galaxy', 'gog']);
  });
});
