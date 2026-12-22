using System;
using System.Diagnostics;

namespace RetroArr.Core.Launcher
{
    public static class BrowserLauncher
    {
        // The url comes from a link on the page. Null unless it is an absolute http(s) address or a magnet link,
        // so it never reaches a shell or opens a file or program.
        public static ProcessStartInfo? StartInfo(string url, bool windows, bool macOS)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != "magnet"))
                return null;

            if (windows) return new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true };

            var info = new ProcessStartInfo(macOS ? "open" : "xdg-open");
            info.ArgumentList.Add(uri.AbsoluteUri);
            return info;
        }
    }
}
