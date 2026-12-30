using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace RetroArr.Core.Sync
{
    // Pairing codes and device tokens. The database only gets the check values.
    public static class DeviceSecrets
    {
        public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);

        // Without I, L, O, 0 and 1, which look alike on a small screen
        private const string CodeCharacters = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

        // "K7QF-M2XP"
        public static string NewCode() => RandomNumberGenerator.GetString(CodeCharacters, 8).Insert(4, "-");

        public static string NewToken() =>
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        // A code is short enough to be found by trying, so its check value needs the API key, which is not in the database.
        // Case, spaces and dashes don't matter.
        public static string CheckCode(string code, string apiKey) =>
            Hex(HMACSHA256.HashData(Encoding.UTF8.GetBytes("RetroArr.PairingCode.v1:" + apiKey),
                Encoding.UTF8.GetBytes(string.Concat(code.Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant())));

        public static string CheckToken(string token) => Hex(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

        private static string Hex(byte[] hash) => Convert.ToHexString(hash).ToLowerInvariant();
    }
}
