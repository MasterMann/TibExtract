using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using TibExtract.Format;

namespace TibExtract.Extraction;

/// <summary>File system calls that .NET does not offer as one portable API: combined metadata updates and hard links.</summary>
internal static partial class FileSystemNative
{
    private const int FileBasicInfoClass = 0;
    private const uint FileAttributeNormal = 0x80;

    // Read-only, hidden, system, archive and not-content-indexed. Other bits describe the file system object, not a setting.
    private const uint RestorableAttributes = 0x1 | 0x2 | 0x4 | 0x20 | 0x2000;

    /// <summary>Sets creation time, last write time and attributes of an open file. On Windows this is a single system call.</summary>
    /// <param name="handle">File opened for writing.</param>
    /// <param name="attributes">Win32 attributes from the backup.</param>
    /// <param name="modifiedUnixMs">Last write time in Unix milliseconds; 0 leaves it unchanged.</param>
    /// <param name="createdUnixMs">Creation time in Unix milliseconds; 0 leaves it unchanged.</param>
    public static void SetFileMetadata(SafeFileHandle handle, uint attributes, long modifiedUnixMs, long createdUnixMs)
    {
        if (OperatingSystem.IsWindows())
        {
            uint restorable = attributes & RestorableAttributes;

            var info = new FileBasicInfo
            {
                CreationTime = ToFileTime(createdUnixMs),
                LastWriteTime = ToFileTime(modifiedUnixMs),
                FileAttributes = restorable == 0 ? FileAttributeNormal : restorable,
            };

            if (!SetFileInformationByHandle(handle, FileBasicInfoClass, in info, Marshal.SizeOf<FileBasicInfo>()))
                throw new IOException($"Setting file times failed (Win32 error {Marshal.GetLastPInvokeError()}).");

            return;
        }

        if (modifiedUnixMs != 0)
            File.SetLastWriteTimeUtc(handle, DateTime.UnixEpoch.AddMilliseconds(modifiedUnixMs));
    }

    /// <summary>Sets creation time, last write time and attributes of a directory.</summary>
    public static void SetDirectoryMetadata(string path, uint attributes, long modifiedUnixMs, long createdUnixMs)
    {
        if (createdUnixMs != 0 && OperatingSystem.IsWindows())
            Directory.SetCreationTimeUtc(path, DateTime.UnixEpoch.AddMilliseconds(createdUnixMs));

        if (modifiedUnixMs != 0)
            Directory.SetLastWriteTimeUtc(path, DateTime.UnixEpoch.AddMilliseconds(modifiedUnixMs));

        uint restorable = attributes & (RestorableAttributes & ~0x20u);

        if (restorable != 0 && OperatingSystem.IsWindows())
            File.SetAttributes(path, File.GetAttributes(path) | (FileAttributes)restorable);
    }

    /// <summary>Creates <paramref name="newPath"/> as another name of the existing file <paramref name="existingPath"/>.</summary>
    /// <returns>False when the file system refuses, for example because the file already has the maximum number of names.</returns>
    public static bool TryCreateHardLink(string newPath, string existingPath) =>
        OperatingSystem.IsWindows()
            ? CreateHardLinkW(newPath, existingPath, IntPtr.Zero)
            : link(existingPath, newPath) == 0;

    private static long ToFileTime(long unixMs) =>
        unixMs == 0 ? 0 : (unixMs + TibConstants.UnixEpochInFileTimeMs) * TimeSpan.TicksPerMillisecond;

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, in FileBasicInfo info, int size);

    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLinkW(string newPath, string existingPath, IntPtr securityAttributes);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int link(string existingPath, string newPath);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }
}
