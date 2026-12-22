using System;
using System.Collections.Generic;

namespace RetroArr.Core.Download.TrackedDownloads
{
    /// <summary>
    /// Tracks a download through its lifecycle.
    /// State machine: Downloading → ImportPending → Importing → Imported | ImportFailed | Ignored,
    /// or Downloading → DownloadFailed when the download client reports the download as failed
    /// </summary>
    public class TrackedDownload
    {
        public string DownloadId { get; set; } = string.Empty;
        public int DownloadClientId { get; set; }
        public string DownloadClientName { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string? OutputPath { get; set; }
        public string? Category { get; set; }
        public string? PlatformFolder { get; set; }
        public int? GameId { get; set; }
        // The game, or no game, was mapped by hand: a grab of the same name never fills it in again
        public bool GameSetByHand { get; set; }
        public string? ImportSubfolder { get; set; }
        public long Size { get; set; }
        public float Progress { get; set; }

        public TrackedDownloadState State { get; set; } = TrackedDownloadState.Downloading;
        public TrackedDownloadStatus Status { get; set; } = TrackedDownloadStatus.Ok;
        public List<string> StatusMessages { get; set; } = new();
        public DateTime Added { get; set; } = DateTime.UtcNow;
        public DateTime? ImportedAt { get; set; }
        // Since when the client no longer lists it, null while it does
        public DateTime? UnlistedSince { get; set; }
        public bool CanBeRemoved { get; set; }
        public bool IsUnmapped { get; set; }
        // The game's MissingSince this download was imported again for, so each flag reopens it once
        public DateTime? ReimportedFor { get; set; }
        // Why the client reported no usable path, refreshed on every poll
        [System.Text.Json.Serialization.JsonIgnore]
        public string? ClientMessage { get; set; }
        // The grabs' EntriesAdded when it last marked its grab failed; not saved, so a restart checks again
        [System.Text.Json.Serialization.JsonIgnore]
        public int? GrabMarkedAt { get; set; }

        public void Warn(string message)
        {
            Status = TrackedDownloadStatus.Warning;
            if (!StatusMessages.Contains(message))
                StatusMessages.Add(message);
        }

        public void ClearWarnings()
        {
            Status = TrackedDownloadStatus.Ok;
            StatusMessages.Clear();
        }

        public void MarkImportPending()
        {
            State = TrackedDownloadState.ImportPending;
            ClearWarnings();
        }

        public void MarkImporting()
        {
            State = TrackedDownloadState.Importing;
        }

        public void MarkImported()
        {
            State = TrackedDownloadState.Imported;
            Status = TrackedDownloadStatus.Ok;
            ImportedAt = DateTime.UtcNow;
            CanBeRemoved = true;
        }

        public void MarkFailed(string reason)
        {
            State = TrackedDownloadState.ImportFailed;
            Status = TrackedDownloadStatus.Error;
            StatusMessages.Clear();
            StatusMessages.Add(reason);
        }

        public void MarkIgnored()
        {
            State = TrackedDownloadState.Ignored;
            Status = TrackedDownloadStatus.Ok;
        }

        public void MarkDownloadFailed(string reason)
        {
            State = TrackedDownloadState.DownloadFailed;
            Status = TrackedDownloadStatus.Error;
            StatusMessages.Clear();
            StatusMessages.Add(reason);
        }
    }

    // tracked_downloads.json stores these as numbers: add new states at the end
    public enum TrackedDownloadState
    {
        Downloading,
        ImportPending,
        ImportBlocked,
        Importing,
        Imported,
        ImportFailed,
        Ignored,
        DownloadFailed
    }

    public enum TrackedDownloadStatus
    {
        Ok,
        Warning,
        Error
    }
}
