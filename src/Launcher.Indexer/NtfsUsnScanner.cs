using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using Launcher.Database.Models;
using Microsoft.Win32.SafeHandles;

namespace Launcher.Indexer;

/// <summary>
/// Reads NTFS USN records via FSCTL_ENUM_USN_DATA when the process has volume read access
/// (typically elevated). Returns null when unavailable so callers fall back cleanly.
/// </summary>
public static class NtfsUsnScanner
{
    public readonly record struct RawUsnRecord(
        ulong FileRef,
        ulong ParentRef,
        string Name,
        uint Attributes);

    private const uint GenericRead = 0x80000000;
    private const uint FileShareReadWriteDelete = 0x00000001 | 0x00000002 | 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FsctlQueryUsnJournal = 0x000900F4;
    private const uint FsctlEnumUsnData = 0x000900B3;
    private const uint FileAttributeHidden = 0x00000002;
    private const uint FileAttributeSystem = 0x00000004;
    private const uint FileAttributeDirectory = 0x00000010;
    private const ulong FrnIndexMask = 0x0000FFFFFFFFFFFFUL;
    private const int EnumBufferSize = 64 * 1024;

    [StructLayout(LayoutKind.Sequential)]
    private struct UsnJournalDataV0
    {
        public ulong UsnJournalId;
        public long FirstUsn;
        public long NextUsn;
        public long LowestValidUsn;
        public long MaxUsn;
        public ulong MaximumSize;
        public ulong AllocationDelta;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MftEnumDataV0
    {
        public ulong StartFileReferenceNumber;
        public long LowUsn;
        public long HighUsn;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32FileAttributeData
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint FileSizeHigh;
        public uint FileSizeLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref MftEnumDataV0 lpInBuffer,
        int nInBufferSize,
        byte[] lpOutBuffer,
        int nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        int nInBufferSize,
        out UsnJournalDataV0 lpOutBuffer,
        int nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileAttributesExW(
        string lpFileName,
        int fInfoLevelId,
        out Win32FileAttributeData lpFileInformation);

    /// <summary>
    /// Attempts to scan all specified root folders on an NTFS volume via USN enumeration.
    /// Returns null if the volume is not NTFS, inaccessible (e.g. non-admin), or has no USN journal.
    /// </summary>
    public static List<FileEntity>? TryScanVolumeRoots(
        string driveRoot,
        IReadOnlyList<string> rootFolders,
        IReadOnlySet<string> ignoredDirectoryNames,
        int maxDepth,
        int maxFiles,
        long indexedAt)
    {
        if (!OperatingSystem.IsWindows() || rootFolders.Count == 0 || maxFiles <= 0)
            return null;

        var rootFrns = new Dictionary<ulong, string>();
        foreach (var folder in rootFolders)
        {
            if (TryGetDirectoryFrn(folder, out var frn))
            {
                rootFrns[frn] = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            }
        }

        if (rootFrns.Count == 0)
            return null;

        var volumePath = @"\\.\" + driveRoot[..2];
        using var volumeHandle = CreateFileW(
            volumePath,
            GenericRead,
            FileShareReadWriteDelete,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (volumeHandle.IsInvalid)
            return null;

        if (!DeviceIoControl(
                volumeHandle,
                FsctlQueryUsnJournal,
                IntPtr.Zero,
                0,
                out var journalData,
                Marshal.SizeOf<UsnJournalDataV0>(),
                out _,
                IntPtr.Zero))
        {
            return null;
        }

        var records = EnumerateVolumeRecords(volumeHandle, journalData.NextUsn);
        if (records == null)
            return null;

        return BuildFileEntitiesForRoots(
            records,
            rootFrns,
            ignoredDirectoryNames,
            maxDepth,
            maxFiles,
            indexedAt,
            TryPopulateFileMetadata);
    }

    /// <summary>
    /// Filters raw USN records to the target root directories, enforces depth/hidden/ignore rules,
    /// and reconstructs full paths without walking the filesystem.
    /// </summary>
    public static List<FileEntity> BuildFileEntitiesForRoots(
        IReadOnlyList<RawUsnRecord> records,
        IReadOnlyDictionary<ulong, string> rootFrns,
        IReadOnlySet<string> ignoredDirectoryNames,
        int maxDepth,
        int maxFiles,
        long indexedAt,
        Func<string, (long SizeBytes, long ModifiedTime)>? metadataResolver = null)
    {
        var results = new List<FileEntity>(Math.Min(maxFiles, 1024));
        if (rootFrns.Count == 0 || maxFiles <= 0)
            return results;

        var dirNodes = new Dictionary<ulong, RawUsnRecord>();
        for (int i = 0; i < records.Count; i++)
        {
            var rec = records[i];
            if ((rec.Attributes & FileAttributeDirectory) != 0)
            {
                dirNodes[rec.FileRef & FrnIndexMask] = rec;
            }
        }

        // Memoized resolution: maps directory FRN -> (resolved full path, depth from root), or null if excluded.
        var dirCache = new Dictionary<ulong, (string Path, int Depth)?>();
        var visiting = new HashSet<ulong>();

        (string Path, int Depth)? ResolveDir(ulong frn)
        {
            var masked = frn & FrnIndexMask;
            if (dirCache.TryGetValue(masked, out var cached))
                return cached;

            if (rootFrns.TryGetValue(masked, out var rootPath))
            {
                var rootRes = (rootPath, 0);
                dirCache[masked] = rootRes;
                return rootRes;
            }

            if (!dirNodes.TryGetValue(masked, out var node))
            {
                dirCache[masked] = null;
                return null;
            }

            if ((node.Attributes & (FileAttributeHidden | FileAttributeSystem)) != 0 ||
                ignoredDirectoryNames.Contains(node.Name))
            {
                dirCache[masked] = null;
                return null;
            }

            if (!visiting.Add(masked))
                return null; // Protect against unexpected parent cycles

            try
            {
                var parent = ResolveDir(node.ParentRef);
                if (parent == null || parent.Value.Depth >= maxDepth)
                {
                    dirCache[masked] = null;
                    return null;
                }

                var fullPath = Path.Combine(parent.Value.Path, node.Name);
                var resolved = (fullPath, parent.Value.Depth + 1);
                dirCache[masked] = resolved;
                return resolved;
            }
            finally
            {
                visiting.Remove(masked);
            }
        }

        // Add root folders themselves first
        foreach (var rootPath in rootFrns.Values)
        {
            if (results.Count >= maxFiles)
                return results;

            var name = Path.GetFileName(rootPath);
            if (string.IsNullOrEmpty(name))
                name = rootPath;

            var modified = metadataResolver?.Invoke(rootPath).ModifiedTime ?? 0;
            results.Add(new FileEntity
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = name,
                Path = rootPath,
                Extension = null,
                SizeBytes = 0,
                IsDirectory = true,
                ModifiedTime = modified,
                IndexedAt = indexedAt
            });
        }

        for (int i = 0; i < records.Count && results.Count < maxFiles; i++)
        {
            var rec = records[i];
            if ((rec.Attributes & (FileAttributeHidden | FileAttributeSystem)) != 0)
                continue;

            bool isDir = (rec.Attributes & FileAttributeDirectory) != 0;
            if (isDir)
            {
                var masked = rec.FileRef & FrnIndexMask;
                if (rootFrns.ContainsKey(masked) || ignoredDirectoryNames.Contains(rec.Name))
                    continue;

                var resolved = ResolveDir(masked);
                if (resolved == null)
                    continue;

                var modified = metadataResolver?.Invoke(resolved.Value.Path).ModifiedTime ?? 0;
                results.Add(new FileEntity
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = rec.Name,
                    Path = resolved.Value.Path,
                    Extension = null,
                    SizeBytes = 0,
                    IsDirectory = true,
                    ModifiedTime = modified,
                    IndexedAt = indexedAt
                });
            }
            else
            {
                var parent = ResolveDir(rec.ParentRef);
                if (parent == null)
                    continue;

                var fullPath = Path.Combine(parent.Value.Path, rec.Name);
                var (size, modified) = metadataResolver?.Invoke(fullPath) ?? (0, 0);
                results.Add(new FileEntity
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = rec.Name,
                    Path = fullPath,
                    Extension = Path.GetExtension(rec.Name),
                    SizeBytes = size,
                    IsDirectory = false,
                    ModifiedTime = modified,
                    IndexedAt = indexedAt
                });
            }
        }

        return results;
    }

    private static List<RawUsnRecord>? EnumerateVolumeRecords(SafeFileHandle volumeHandle, long nextUsn)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(EnumBufferSize);
        try
        {
            var records = new List<RawUsnRecord>(16384);
            var enumData = new MftEnumDataV0
            {
                StartFileReferenceNumber = 0,
                LowUsn = 0,
                HighUsn = nextUsn
            };

            int enumDataSize = Marshal.SizeOf<MftEnumDataV0>();
            const int errorHandleEof = 38;
            while (true)
            {
                if (!DeviceIoControl(
                    volumeHandle,
                    FsctlEnumUsnData,
                    ref enumData,
                    enumDataSize,
                    buffer,
                    EnumBufferSize,
                    out uint bytesReturned,
                    IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == errorHandleEof)
                        break;

                    return null;
                }

                if (bytesReturned <= 8)
                    break;

                int offset = 8;
                while (offset + 60 <= bytesReturned)
                {
                    uint recordLen = BitConverter.ToUInt32(buffer, offset);
                    if (recordLen < 60 || offset + recordLen > bytesReturned)
                        break;

                    ushort majorVersion = BitConverter.ToUInt16(buffer, offset + 4);
                    if (majorVersion == 2)
                    {
                        ulong fileRef = BitConverter.ToUInt64(buffer, offset + 8);
                        ulong parentRef = BitConverter.ToUInt64(buffer, offset + 16);
                        uint attrs = BitConverter.ToUInt32(buffer, offset + 52);
                        ushort nameLen = BitConverter.ToUInt16(buffer, offset + 56);
                        ushort nameOffset = BitConverter.ToUInt16(buffer, offset + 58);

                        if (nameLen > 0 && nameOffset + nameLen <= recordLen)
                        {
                            var name = System.Text.Encoding.Unicode.GetString(buffer, offset + nameOffset, nameLen);
                            if (name.Length > 0 && name != "." && name != "..")
                            {
                                records.Add(new RawUsnRecord(fileRef, parentRef, name, attrs));
                            }
                        }
                    }

                    offset += (int)recordLen;
                }

                enumData.StartFileReferenceNumber = BitConverter.ToUInt64(buffer, 0);
            }

            return records;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool TryGetDirectoryFrn(string path, out ulong frn)
    {
        frn = 0;
        using var handle = CreateFileW(
            path,
            0,
            FileShareReadWriteDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics,
            IntPtr.Zero);

        if (handle.IsInvalid)
            return false;

        if (!GetFileInformationByHandle(handle, out var info))
            return false;

        frn = (((ulong)info.FileIndexHigh << 32) | info.FileIndexLow) & FrnIndexMask;
        return true;
    }

    private static (long SizeBytes, long ModifiedTime) TryPopulateFileMetadata(string fullPath)
    {
        if (!GetFileAttributesExW(fullPath, 0, out var data))
            return (0, 0);

        long size = (data.FileAttributes & FileAttributeDirectory) != 0
            ? 0
            : ((long)data.FileSizeHigh << 32) | data.FileSizeLow;
        long fileTime = ((long)data.LastWriteTime.dwHighDateTime << 32) | (uint)data.LastWriteTime.dwLowDateTime;
        long modifiedMs = fileTime > 0 ? DateTimeOffset.FromFileTime(fileTime).ToUnixTimeMilliseconds() : 0;
        return (size, modifiedMs);
    }
}
