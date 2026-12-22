using System;

namespace RetroArr.Api.V3.Settings
{
    // Stored secrets go to the browser masked and come back like that when they weren't edited
    internal static class SecretMask
    {
        public const string MaskedPlaceholder = "••••••••";

        public static string MaskSecret(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            if (value.Length <= 4) return MaskedPlaceholder;
            return value[..2] + MaskedPlaceholder + value[^2..];
        }

        public static bool IsMaskedOrEmpty(string? value)
        {
            return string.IsNullOrWhiteSpace(value) || value.Contains(MaskedPlaceholder);
        }

        // Puts the stored secret in place of a masked or empty one. False when it would go to another
        // server than the one it was entered for: any host could collect it, so it has to be typed again.
        public static bool TryFillIn(string? sent, string? stored, bool sameServer, out string secret)
        {
            secret = sent ?? string.Empty;
            if (!IsMaskedOrEmpty(sent)) return true;
            secret = stored ?? string.Empty;
            return sameServer || string.IsNullOrEmpty(stored);
        }

        // Scheme, host and port decide where the secret goes, the path does not. No url: it goes nowhere.
        public static bool SameServer(string? url, string? storedUrl)
        {
            if (string.IsNullOrWhiteSpace(url) || url == storedUrl) return true;
            if (string.IsNullOrWhiteSpace(storedUrl)) return false;
            try
            {
                // UriBuilder as in JackettClient: it reads an address without a scheme as http
                var a = new UriBuilder(url).Uri;
                var b = new UriBuilder(storedUrl).Uri;
                return a.Scheme == b.Scheme && a.Port == b.Port && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase);
            }
            catch (UriFormatException) { return false; }
        }
    }
}
