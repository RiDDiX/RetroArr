using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using RetroArr.Core.Games;
using RetroArr.Core.Download.History;
using RetroArr.Core.Notifications;
using RetroArr.Core.Sync;
using RetroArr.Core.Wishlist;
using System.Collections.Generic;
using System.Text.Json;
using System.Linq;
using System;

namespace RetroArr.Core.Data
{
    public class RetroArrDbContext : DbContext
    {
        public RetroArrDbContext(DbContextOptions<RetroArrDbContext> options) : base(options)
        {
        }

        public DbSet<Game> Games { get; set; }
        public DbSet<Platform> Platforms { get; set; }
        public DbSet<GameFile> GameFiles { get; set; }
        
        // New entities for collections, tags, reviews
        public DbSet<Collection> Collections { get; set; }
        public DbSet<CollectionGame> CollectionGames { get; set; }
        public DbSet<Tag> Tags { get; set; }
        public DbSet<GameTag> GameTags { get; set; }
        public DbSet<GameReview> GameReviews { get; set; }
        public DbSet<Webhook> Webhooks { get; set; }

        // Download tracking
        public DbSet<DownloadHistoryEntry> DownloadHistory { get; set; }
        public DbSet<DownloadBlacklistEntry> DownloadBlacklist { get; set; }

        // Scanner discoveries pending user import
        public DbSet<DiscoveredGame> DiscoveredGames { get; set; }

        // Wishlist price tracking
        public DbSet<WishlistPriceWatch> WishlistPriceWatches { get; set; }

        // Device sync
        public DbSet<SyncDevice> SyncDevices { get; set; }
        public DbSet<SyncDeviceCollection> SyncDeviceCollections { get; set; }
        public DbSet<SyncDeviceBiosFile> SyncDeviceBiosFiles { get; set; }
        public DbSet<SyncFileHash> SyncFileHashes { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<Game>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Title).IsRequired();
                
                // Owned type for Images
                entity.OwnsOne(e => e.Images, images =>
                {
                    var stringListComparer = new Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer<List<string>>(
                        (c1, c2) => c1.SequenceEqual(c2),
                        c => c.Aggregate(0, (a, v) => HashCode.Combine(a, v.GetHashCode())),
                        c => c.ToList());

                    images.Property(i => i.Screenshots)
                        .HasConversion(
                            v => JsonSerializer.Serialize(v, (JsonSerializerOptions)null),
                            v => JsonSerializer.Deserialize<List<string>>(v, (JsonSerializerOptions)null) ?? new List<string>())
                        .Metadata.SetValueComparer(stringListComparer);

                    images.Property(i => i.Artworks)
                        .HasConversion(
                            v => JsonSerializer.Serialize(v, (JsonSerializerOptions)null),
                            v => JsonSerializer.Deserialize<List<string>>(v, (JsonSerializerOptions)null) ?? new List<string>())
                        .Metadata.SetValueComparer(stringListComparer);
                });

                // Genres as JSON string with comparer
                var stringListComparer = new Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer<List<string>>(
                    (c1, c2) => c1.SequenceEqual(c2),
                    c => c.Aggregate(0, (a, v) => HashCode.Combine(a, v.GetHashCode())),
                    c => c.ToList());

                entity.Property(e => e.Genres)
                    .HasConversion(
                        v => JsonSerializer.Serialize(v, (JsonSerializerOptions)null),
                        v => JsonSerializer.Deserialize<List<string>>(v, (JsonSerializerOptions)null) ?? new List<string>())
                    .Metadata.SetValueComparer(stringListComparer);

                entity.HasMany(e => e.GameFiles)
                    .WithOne(f => f.Game)
                    .HasForeignKey(f => f.GameId);

                // FK to Platform so orphan PlatformIds are rejected at the DB
                // layer. Wire both sides - Platform has a Games collection, so
                // leaving WithMany() empty makes EF fabricate a shadow FK
                // (PlatformId1) and every lookup falls over at SELECT time.
                // Restrict (not Cascade) - deleting a Platform while games
                // reference it should fail loud, not wipe the library.
                entity.HasOne(e => e.Platform)
                    .WithMany(p => p.Games)
                    .HasForeignKey(e => e.PlatformId)
                    .OnDelete(DeleteBehavior.Restrict);

                // Region is part of the key so that legitimate regional variants
                // (e.g. "AFL Live 2004 (AU)" vs the same title in (EU)) can live
                // side by side. SQLite treats NULL as distinct, so untagged
                // duplicates aren't merged - the user can clean those up via
                // the review gate.
                entity.HasIndex(e => new { e.Title, e.PlatformId, e.Region })
                    .IsUnique()
                    .HasDatabaseName("IX_Games_Title_PlatformId_Region");

                // No HasFilter: "[Col]" quoting is SQL Server only and broke
                // EnsureCreated on PostgreSQL. SQLite, PostgreSQL and MariaDB
                // all treat NULLs as distinct in unique indexes anyway.
                entity.HasIndex(e => e.Path)
                    .IsUnique()
                    .HasDatabaseName("IX_Games_Path");

                entity.HasIndex(e => new { e.IgdbId, e.PlatformId })
                    .IsUnique()
                    .HasDatabaseName("IX_Games_IgdbId_PlatformId");

                entity.HasIndex(e => e.PlatformId)
                    .HasDatabaseName("IX_Games_PlatformId");
            });

            modelBuilder.Entity<Platform>(entity =>
            {
                entity.HasKey(e => e.Id);
            });

            modelBuilder.Entity<GameFile>(entity =>
            {
                entity.HasKey(e => e.Id);

                var stringListComparer = new Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer<List<string>>(
                    (c1, c2) => c1.SequenceEqual(c2),
                    c => c.Aggregate(0, (a, v) => HashCode.Combine(a, v.GetHashCode())),
                    c => c.ToList());

                entity.Property(e => e.Languages)
                    .HasConversion(
                        v => JsonSerializer.Serialize(v, (JsonSerializerOptions)null),
                        v => JsonSerializer.Deserialize<List<string>>(v, (JsonSerializerOptions)null) ?? new List<string>())
                    .Metadata.SetValueComparer(stringListComparer);
            });

            // Collection configuration
            modelBuilder.Entity<Collection>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
                entity.HasMany(e => e.CollectionGames)
                    .WithOne(cg => cg.Collection)
                    .HasForeignKey(cg => cg.CollectionId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<CollectionGame>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.HasOne(e => e.Game)
                    .WithMany()
                    .HasForeignKey(e => e.GameId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // Tag configuration
            modelBuilder.Entity<Tag>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Name).IsRequired().HasMaxLength(50);
                entity.HasIndex(e => e.Name).IsUnique();
                entity.HasMany(e => e.GameTags)
                    .WithOne(gt => gt.Tag)
                    .HasForeignKey(gt => gt.TagId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<GameTag>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => new { e.GameId, e.TagId }).IsUnique();
                entity.HasOne(e => e.Game)
                    .WithMany()
                    .HasForeignKey(e => e.GameId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // GameReview configuration
            modelBuilder.Entity<GameReview>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => e.GameId).IsUnique();
                entity.HasOne(e => e.Game)
                    .WithMany()
                    .HasForeignKey(e => e.GameId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // Webhook configuration
            modelBuilder.Entity<Webhook>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
                entity.Property(e => e.Url).IsRequired();
            });

            // Download History
            modelBuilder.Entity<DownloadHistoryEntry>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.DownloadId).IsRequired();
                entity.Property(e => e.Title).IsRequired();
                entity.Property(e => e.State)
                    .HasConversion<string>()
                    .HasMaxLength(20);
                // NZBGet ids are numbers every client counts on its own
                entity.HasIndex(e => new { e.DownloadId, e.ClientId })
                    .IsUnique()
                    .HasDatabaseName("IX_DownloadHistory_DownloadId_ClientId");
                entity.HasIndex(e => e.State)
                    .HasDatabaseName("IX_DownloadHistory_State");
                entity.HasIndex(e => e.Platform)
                    .HasDatabaseName("IX_DownloadHistory_Platform");
                entity.HasIndex(e => e.ImportedAt)
                    .HasDatabaseName("IX_DownloadHistory_ImportedAt");
            });

            // Download Blacklist
            modelBuilder.Entity<DownloadBlacklistEntry>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Title).IsRequired();
                entity.Property(e => e.Reason).IsRequired();
                entity.HasIndex(e => e.DownloadId)
                    .HasDatabaseName("IX_DownloadBlacklist_DownloadId");
                entity.HasIndex(e => e.Title)
                    .HasDatabaseName("IX_DownloadBlacklist_Title");
            });

            modelBuilder.Entity<DiscoveredGame>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Title).IsRequired();
                entity.Property(e => e.Path).IsRequired();
                entity.HasIndex(e => e.Path)
                    .IsUnique()
                    .HasDatabaseName("IX_DiscoveredGames_Path");
                entity.HasIndex(e => e.PlatformKey)
                    .HasDatabaseName("IX_DiscoveredGames_PlatformKey");
            });

            modelBuilder.Entity<WishlistPriceWatch>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Provider).IsRequired().HasMaxLength(20);
                entity.Property(e => e.ExternalId).IsRequired().HasMaxLength(64);
                entity.Property(e => e.Currency).HasMaxLength(8);
                entity.Property(e => e.CurrentPrice).HasColumnType("decimal(10,2)");
                entity.Property(e => e.PreviousPrice).HasColumnType("decimal(10,2)");
                entity.Property(e => e.TargetPrice).HasColumnType("decimal(10,2)");
                entity.HasOne(e => e.Game)
                    .WithMany()
                    .HasForeignKey(e => e.GameId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasIndex(e => new { e.GameId, e.Provider })
                    .IsUnique()
                    .HasDatabaseName("IX_WishlistPriceWatches_GameId_Provider");
                entity.HasIndex(e => e.Provider)
                    .HasDatabaseName("IX_WishlistPriceWatches_Provider");
            });

            modelBuilder.Entity<SyncDevice>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
                entity.Property(e => e.PairingCodeHash).HasMaxLength(64);
                entity.Property(e => e.TokenHash).HasMaxLength(64);
                entity.HasIndex(e => e.TokenHash)
                    .IsUnique()
                    .HasDatabaseName("IX_SyncDevices_TokenHash");
            });

            modelBuilder.Entity<SyncDeviceCollection>(entity =>
            {
                entity.HasKey(e => new { e.DeviceId, e.CollectionId });
                entity.HasOne(e => e.Device)
                    .WithMany(d => d.Collections)
                    .HasForeignKey(e => e.DeviceId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasOne(e => e.Collection)
                    .WithMany()
                    .HasForeignKey(e => e.CollectionId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasIndex(e => e.CollectionId)
                    .HasDatabaseName("IX_SyncDeviceCollections_CollectionId");
            });

            modelBuilder.Entity<SyncDeviceBiosFile>(entity =>
            {
                entity.HasKey(e => new { e.DeviceId, e.FileName });
                entity.Property(e => e.FileName).HasMaxLength(100);
                entity.HasOne(e => e.Device)
                    .WithMany(d => d.BiosFiles)
                    .HasForeignKey(e => e.DeviceId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<SyncFileHash>(entity =>
            {
                entity.HasKey(e => new { e.GameId, e.FileKey });
                entity.Property(e => e.FileKey).HasMaxLength(32);
                entity.Property(e => e.Sha256).IsRequired().HasMaxLength(64);
                entity.HasOne(e => e.Game)
                    .WithMany()
                    .HasForeignKey(e => e.GameId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // Pomelo makes indexed strings varchar(255) in the server's default
            // collation, which ignores case and accents. Paths get the longest
            // key InnoDB takes (768 x 4 bytes), and paths, titles and tag names
            // compare by bytes like on SQLite and PostgreSQL.
            // DatabaseMigrator.EnsureColumnShapesSafe brings existing tables along.
            if (Database.IsMySql())
            {
                modelBuilder.Entity<Game>().Property(e => e.Path).HasMaxLength(768).UseCollation("utf8mb4_bin");
                modelBuilder.Entity<Game>().Property(e => e.Title).UseCollation("utf8mb4_bin");
                modelBuilder.Entity<Game>().Property(e => e.Region).UseCollation("utf8mb4_bin");
                modelBuilder.Entity<DiscoveredGame>().Property(e => e.Path).HasMaxLength(768).UseCollation("utf8mb4_bin");
                modelBuilder.Entity<Tag>().Property(e => e.Name).UseCollation("utf8mb4_bin");
            }
        }

        // Npgsql only takes Kind=Utc for timestamptz, on writes and on query
        // parameters. Unspecified is what SQLite and MariaDB hand back and what
        // FromUnixTimeSeconds(..).DateTime gives, and it is UTC here. Reads come
        // back as Utc, so the API sends them with a 'Z'.
        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
            configurationBuilder.Properties<DateTime?>().HaveConversion<UtcDateTimeConverter>();
        }

        private sealed class UtcDateTimeConverter : ValueConverter<DateTime, DateTime>
        {
            public UtcDateTimeConverter() : base(
                v => v.Kind == DateTimeKind.Local ? v.ToUniversalTime() : DateTime.SpecifyKind(v, DateTimeKind.Utc),
                v => DateTime.SpecifyKind(v, DateTimeKind.Utc))
            {
            }
        }
    }
}
