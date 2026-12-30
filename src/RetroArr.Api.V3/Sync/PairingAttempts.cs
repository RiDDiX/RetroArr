using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;

namespace RetroArr.Api.V3.Sync
{
    // A pairing code is short, so only a few tries are let through: per address, and in all for tries from many addresses.
    // The second limit is high, else anyone could use it up and nobody could pair. Even then a hit is next to impossible.
    public sealed class PairingAttempts : IDisposable
    {
        public const int PerAddress = 10;
        public const int InAll = 10_000;
        private static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

        private readonly PartitionedRateLimiter<string> _limiter = PartitionedRateLimiter.CreateChained(
            PartitionedRateLimiter.Create<string, string>(address => Partition(address, PerAddress)),
            PartitionedRateLimiter.Create<string, string>(_ => Partition(string.Empty, InAll)));

        private static RateLimitPartition<string> Partition(string key, int limit) =>
            RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = Window });

        // Null when the try is let through, else how long to wait
        public TimeSpan? Take(IPAddress? address)
        {
            using var lease = _limiter.AttemptAcquire(Client(address));
            if (lease.IsAcquired) return null;
            return lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? wait : Window;
        }

        // One IPv6 client has a whole /64 of addresses
        private static string Client(IPAddress? address) =>
            address is { AddressFamily: AddressFamily.InterNetworkV6, IsIPv4MappedToIPv6: false } ? Convert.ToHexString(address.GetAddressBytes(), 0, 8)
                : address?.MapToIPv4().ToString() ?? string.Empty;

        public void Dispose() => _limiter.Dispose();
    }
}
