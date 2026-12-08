using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace RetroArr.Core.MetadataSource.Gog
{
    public class GogDownloadTracker
    {
        private readonly ConcurrentDictionary<string, GogDownloadStatus> _downloads = new();
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _cancellationTokens = new();
        private readonly object _startLock = new();

        // False while the same source (game and GOG file) still downloads. The file path is no identity:
        // it can change once the response headers name the file
        public bool TryStart(string id, string source, string gameTitle, string fileName, string filePath, long? totalBytes, out CancellationToken token)
        {
            lock (_startLock)
            {
                if (IsDownloading(source))
                {
                    token = default;
                    return false;
                }
                token = Start(id, gameTitle, fileName, filePath, totalBytes);
                _downloads[id].Source = source;
                return true;
            }
        }

        public bool IsDownloading(string source) =>
            _downloads.Values.Any(d => d.State == GogDownloadState.Downloading && d.Source == source);

        // Once the response headers are in: the final file name and the size, if the server sent one
        public void SetFile(string id, string fileName, string filePath, long? totalBytes)
        {
            if (_downloads.TryGetValue(id, out var status))
            {
                status.FileName = fileName;
                status.FilePath = filePath;
                status.TotalBytes = totalBytes ?? 0;
            }
        }

        public CancellationToken Start(string id, string gameTitle, string fileName, string filePath, long? totalBytes)
        {
            var cts = new CancellationTokenSource();
            _cancellationTokens[id] = cts;
            _downloads[id] = new GogDownloadStatus
            {
                Id = id,
                GameTitle = gameTitle,
                FileName = fileName,
                FilePath = filePath,
                TotalBytes = totalBytes ?? 0,
                BytesDownloaded = 0,
                State = GogDownloadState.Downloading,
                StartedAt = DateTime.UtcNow
            };
            return cts.Token;
        }

        public void UpdateProgress(string id, long bytesDownloaded)
        {
            if (_downloads.TryGetValue(id, out var status))
            {
                status.BytesDownloaded = bytesDownloaded;
            }
        }

        public void MarkCompleted(string id)
        {
            if (_downloads.TryGetValue(id, out var status))
            {
                status.State = GogDownloadState.Completed;
                status.CompletedAt = DateTime.UtcNow;
            }
            End(id);
        }

        public void MarkFailed(string id, string reason)
        {
            if (_downloads.TryGetValue(id, out var status))
            {
                status.State = GogDownloadState.Failed;
                status.ErrorMessage = reason;
                status.CompletedAt = DateTime.UtcNow;
            }
            End(id);
        }

        // A running download is only cancelled: its task deletes the partial file and then removes the entry,
        // so a restart of the same file cannot run into that cleanup
        public void Remove(string id)
        {
            if (_downloads.TryGetValue(id, out var status) && status.State == GogDownloadState.Downloading
                && _cancellationTokens.TryGetValue(id, out var running))
            {
                try
                {
                    running.Cancel();
                    return;
                }
                catch (ObjectDisposedException)
                {
                    // the download ended in the meantime
                }
            }
            _downloads.TryRemove(id, out _);
            End(id);
        }

        // The download task is over: its token source goes, once
        private void End(string id)
        {
            if (_cancellationTokens.TryRemove(id, out var cts))
                cts.Dispose();
        }

        public List<GogDownloadStatus> GetAll()
        {
            return _downloads.Values.ToList();
        }

        public GogDownloadStatus? Get(string id)
        {
            return _downloads.TryGetValue(id, out var status) ? status : null;
        }
    }

    public class GogDownloadStatus
    {
        public string Id { get; set; } = string.Empty;
        public string GameTitle { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string FilePath { get; set; } = string.Empty;
        // What TryStart compares; the status endpoint lists its fields explicitly and leaves this out
        public string? Source { get; set; }
        public long TotalBytes { get; set; }
        public long BytesDownloaded { get; set; }
        public GogDownloadState State { get; set; }
        public string? ErrorMessage { get; set; }
        public DateTime StartedAt { get; set; }
        public DateTime? CompletedAt { get; set; }
        public double ProgressPercent => TotalBytes > 0 ? (double)BytesDownloaded / TotalBytes * 100 : 0;
    }

    public enum GogDownloadState
    {
        Downloading,
        Completed,
        Failed
    }
}
