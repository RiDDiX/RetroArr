using System;

namespace RetroArr.Core.Download
{
    public static class DownloadClientFactory
    {
        // category: only list the downloads of that category, where the client can filter. Null for an unknown implementation.
        public static IDownloadClient? Create(DownloadClient config, string? category = null)
        {
            if (config.Implementation.Equals("qBittorrent", StringComparison.OrdinalIgnoreCase))
                return new QBittorrentClient(config.Host, config.Port, config.Username ?? "", config.Password ?? "", config.UrlBase, category);
            if (config.Implementation.Equals("Transmission", StringComparison.OrdinalIgnoreCase))
                return new TransmissionClient(config.Host, config.Port, config.Username ?? "", config.Password ?? "", category);
            if (config.Implementation.Equals("SABnzbd", StringComparison.OrdinalIgnoreCase))
                return new SabnzbdClient(config.Host, config.Port, config.ApiKey ?? "", config.UrlBase, category);
            if (config.Implementation.Equals("NZBGet", StringComparison.OrdinalIgnoreCase))
                return new NzbgetClient(config.Host, config.Port, config.Username ?? "", config.Password ?? "", config.UrlBase);
            if (config.Implementation.Equals("Deluge", StringComparison.OrdinalIgnoreCase))
                return new DelugeClient(config.Host, config.Port, config.Password ?? "", config.UseSsl, category, config.AllowSelfSignedCert);
            return null;
        }
    }
}
