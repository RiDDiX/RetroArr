using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using RetroArr.Core.Games;

namespace RetroArr.Core.Sync
{
    // A handheld that may download the games of its collections. Codes and tokens are only kept as SHA-256.
    public class SyncDevice
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;

        public string? PairingCodeHash { get; set; }
        public DateTime? PairingExpiresAt { get; set; }

        // Null when the device was never paired or its access was withdrawn
        public string? TokenHash { get; set; }
        public DateTime? PairedAt { get; set; }

        // Last request with a valid token, to the minute
        public DateTime? LastSeenAt { get; set; }

        [SuppressMessage("Microsoft.Usage", "CA2227:CollectionPropertiesShouldBeReadOnly")]
        [SuppressMessage("Microsoft.Design", "CA1002:DoNotExposeGenericLists")]
        public List<SyncDeviceCollection> Collections { get; set; } = new();

        [SuppressMessage("Microsoft.Usage", "CA2227:CollectionPropertiesShouldBeReadOnly")]
        [SuppressMessage("Microsoft.Design", "CA1002:DoNotExposeGenericLists")]
        public List<SyncDeviceBiosFile> BiosFiles { get; set; } = new();
    }

    public class SyncDeviceCollection
    {
        public int DeviceId { get; set; }
        public SyncDevice? Device { get; set; }
        public int CollectionId { get; set; }
        public Collection? Collection { get; set; }
    }

    // One BIOS file released for one device, by the name RetroArr knows it
    public class SyncDeviceBiosFile
    {
        public int DeviceId { get; set; }
        public SyncDevice? Device { get; set; }
        public string FileName { get; set; } = string.Empty;
    }

    // Checksum of a game's file. It counts as long as the file has this size and FileChange.Ticks.
    public class SyncFileHash
    {
        public int GameId { get; set; }
        public Game? Game { get; set; }
        // SyncFile.Key
        public string FileKey { get; set; } = string.Empty;
        public long Size { get; set; }
        public long ChangedTicks { get; set; }
        public string Sha256 { get; set; } = string.Empty;
    }
}
