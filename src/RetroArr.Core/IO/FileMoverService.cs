using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Diagnostics.CodeAnalysis;

namespace RetroArr.Core.IO
{
    public interface IFileMoverService
    {
        bool ImportFile(string sourceFile, string destinationFile);
        bool ImportFile(string sourceFile, string destinationFile, out string? failureReason);
    }

    [SuppressMessage("Microsoft.Performance", "CA1822:MarkMembersAsStatic")]
    [SuppressMessage("Microsoft.Globalization", "CA2101:SpecifyMarshalingForPInvokeStringArguments")]
    [SuppressMessage("Microsoft.Interoperability", "CA5392:UseDefaultDllImportSearchPathsAttribute")]
    [SuppressMessage("Microsoft.Globalization", "CA1303:DoNotPassLiteralsAsLocalizedParameters")]
    [SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes")]
    public class FileMoverService : IFileMoverService
    {
        private static readonly NLog.Logger _logger = NLog.LogManager.GetLogger(Logging.AppLoggerService.DownloadsImport);
        private const string CopyPrefix = ".retroarr-copy-";

        public bool ImportFile(string sourceFile, string destinationFile)
            => ImportFile(sourceFile, destinationFile, out _);

        public bool ImportFile(string sourceFile, string destinationFile, out string? failureReason)
        {
            failureReason = null;
            if (!File.Exists(sourceFile))
            {
                failureReason = $"Source file not found: {sourceFile}";
                _logger.Info($"[FileMover] {failureReason}");
                return false;
            }

            var destDir = Path.GetDirectoryName(destinationFile);
            if (destDir != null && !Directory.Exists(destDir))
            {
                try { Directory.CreateDirectory(destDir); }
                catch (Exception ex)
                {
                    failureReason = $"Cannot create destination folder '{destDir}': {ex.Message}";
                    _logger.Error($"[FileMover] {failureReason}");
                    return false;
                }
            }

            // Never replaces a file. A link to the source is the one exception: the source may be deleted after the import.
            // File.Exists is true for a dangling link as well, so that is refused too.
            if (File.Exists(destinationFile) || Directory.Exists(destinationFile))
            {
                if (!LinksTo(destinationFile, sourceFile))
                {
                    failureReason = $"Target exists, not overwriting: {destinationFile}";
                    _logger.Warn($"[FileMover] {failureReason}");
                    return false;
                }
                try { File.Delete(destinationFile); }
                catch (Exception ex)
                {
                    failureReason = $"Could not remove link {destinationFile}: {ex.Message}";
                    _logger.Error($"[FileMover] {failureReason}");
                    return false;
                }
            }

            try
            {
                if (TryCreateHardLink(sourceFile, destinationFile))
                {
                    _logger.Info($"[FileMover] Hardlink created: {destinationFile} -> {sourceFile}");
                    return true;
                }
                _logger.Info($"[FileMover] Hardlink returned false. Falling back to copy.");
            }
            catch (Exception ex)
            {
                _logger.Error($"[FileMover] Hardlink failed ({ex.Message}). Falling back to copy.");
            }

            // A copy cut short must not pass for the file. The scan skips names that start with a dot, and the same target
            // gets the same name, so the next try replaces what a crash left.
            var temp = Path.Combine(destDir ?? "", CopyPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(destinationFile))))[..16]);
            try
            {
                _logger.Info($"[FileMover] Copying file: {sourceFile} -> {destinationFile}");
                File.Copy(sourceFile, temp, overwrite: true);
                File.Move(temp, destinationFile, overwrite: false);
                return true;
            }
            catch (Exception ex)
            {
                try { File.Delete(temp); } catch (Exception) { }
                failureReason = $"Copy {sourceFile} -> {destinationFile} failed: {ex.Message}";
                _logger.Error($"[FileMover] {failureReason}");
                return false;
            }
        }

        internal static bool LinksTo(string link, string target)
        {
            try
            {
                var info = new FileInfo(link);
                return info.LinkTarget != null
                    && string.Equals(info.ResolveLinkTarget(true)?.FullName, Path.GetFullPath(target), StringComparison.Ordinal);
            }
            catch (IOException) { return false; }
        }

        private bool TryCreateHardLink(string source, string destination)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return CreateHardLink(destination, source, IntPtr.Zero);
            }
            else
            {
                // Unix (Linux/macOS)
                return Link(source, destination) == 0;
            }
        }

        // Windows Kernel32
        [DllImport("Kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

        // Unix Libc
        [DllImport("libc", SetLastError = true, EntryPoint = "link")]
        private static extern int Link(string oldpath, string newpath);
    }
}
