// One installer file of an owned GOG game, as /settings/gog/downloads/{gogId} returns it
export interface GogDownload {
  platform?: string;
  name?: string;
  size?: string | null;
  sizeBytes?: number | null;
  language?: string | null;
  manualUrl?: string | null;
}

export interface GogRowContext {
  gogId: string;
  gameTitle: string;
  detectedPlatform?: string;
  platformFolder?: string;
  unknownSize: string;
}

// Search result rows for the owned GOG files of a game (the backend lists each file once)
export function gogDownloadRows(downloads: GogDownload[], ctx: GogRowContext) {
  return downloads.map((dl, index) => {
    // 0 bytes is no size GOG would report for an installer
    const bytes = typeof dl.sizeBytes === 'number' && Number.isFinite(dl.sizeBytes) && dl.sizeBytes > 0 ? dl.sizeBytes : null;
    const name = dl.name && dl.name.trim().toLowerCase() !== ctx.gameTitle.trim().toLowerCase() ? ` - ${dl.name}` : '';
    const details = [dl.platform, dl.language].filter(Boolean).join(', ');
    return {
      title: `[GOG] ${ctx.gameTitle}${name}${details ? ` (${details})` : ''}`,
      guid: `gog-${ctx.gogId}-${index}`,
      size: bytes ?? 0,
      indexerName: 'GOG Galaxy (Owned)',
      provider: 'GOG',
      protocol: 'gog',
      downloadUrl: dl.manualUrl || '',
      formattedSize: bytes !== null ? `${(bytes / 1024 / 1024 / 1024).toFixed(2)} GB` : dl.size || ctx.unknownSize,
      detectedPlatform: ctx.detectedPlatform,
      platformFolder: ctx.platformFolder,
      gogDownload: dl,
      isOwned: true // Mark as owned for UI highlighting
    };
  });
}
