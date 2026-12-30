using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RetroArr.Core.IO
{
    // When a file last changed, as UTC ticks. Archives give the files they unpack an old date, always the same one for
    // many ROMs, so the date alone does not show that a file was replaced.
    [SuppressMessage("Microsoft.Interoperability", "CA5392:UseDefaultDllImportSearchPathsAttribute")]
    public static class FileChange
    {
        private const int CurrentFolder = -100, EmptyPath = 0x1000;
        private const uint ChangeTime = 0x80;

        public static long Ticks(string path) => Status(CurrentFolder, path, 0)
            ?? Math.Max(File.GetLastWriteTimeUtc(path).Ticks, File.GetCreationTimeUtc(path).Ticks);

        public static long Ticks(SafeFileHandle file) => Status((int)file.DangerousGetHandle(), string.Empty, EmptyPath)
            ?? Math.Max(File.GetLastWriteTimeUtc(file).Ticks, File.GetCreationTimeUtc(file).Ticks);

        // The change time of Linux, which no program can set. .NET has no access to it.
        private static long? Status(int folder, string path, int flags)
        {
            if (!OperatingSystem.IsLinux()) return null;
            // struct statx, the same on every architecture: the change time is at 96, seconds and then nanoseconds
            var status = new byte[256];
            if (Statx(folder, path, flags, ChangeTime, status) != 0) return null;
            return DateTime.UnixEpoch.Ticks + BitConverter.ToInt64(status, 96) * TimeSpan.TicksPerSecond + BitConverter.ToUInt32(status, 104) / 100;
        }

        [DllImport("libc", EntryPoint = "statx")]
        private static extern int Statx(int folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] status);
    }
}
