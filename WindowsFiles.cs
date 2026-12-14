using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TrashCleaner;

internal static unsafe partial class WindowsFiles
{
    private const uint ListDirectory = 0x0001;
    private const uint ReadAttributes = 0x0080;
    private const uint DeleteAccess = 0x00010000;
    private const uint Synchronize = 0x00100000;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint SynchronousIo = 0x20;
    private const uint CaseInsensitive = 0x40;
    private const uint SharedRead = 1;
    private const uint SharedWrite = 2;
    private const uint SharedDelete = 4;
    private const int NoMoreFiles = 18;

    internal static bool IsSharingError(Win32Exception error) => error.NativeErrorCode is 32 or 33;

    private enum FileInfoClass
    {
        Standard = 1,
        Disposition = 4,
        Compression = 8,
        FullDirectory = 14,
        FullDirectoryRestart = 15,
        Id = 18,
        DispositionEx = 21
    }

    internal readonly record struct FileKey(ulong Volume, ulong Low, ulong High);
    internal readonly record struct Metadata(
        FileKey Key, FileAttributes Attributes, long Length, long Created, long LastWrite, uint LinkCount)
    {
        public bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;
        public bool IsReparsePoint => (Attributes & FileAttributes.ReparsePoint) != 0;

        public bool Matches(Metadata expected) =>
            !IsReparsePoint && Key == expected.Key && Created == expected.Created &&
            IsDirectory == expected.IsDirectory &&
            (IsDirectory || (Length == expected.Length && LastWrite == expected.LastWrite));
    }

    internal static SafeFileHandle OpenRoot(string path)
    {
        SafeFileHandle handle = CreateFileW(Path.GetFullPath(path), ReadAttributes,
            SharedRead | SharedWrite, 0, OpenExisting, BackupSemantics | OpenReparsePoint, 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new Win32Exception(error);
        }

        return handle;
    }

    internal static string DirectoryPath(SafeFileHandle handle)
    {
        char[] buffer = new char[32768];
        fixed (char* output = buffer)
        {
            uint size = GetFinalPathNameByHandleW(handle, output, (uint)buffer.Length, 0);
            if (size == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (size >= buffer.Length || !buffer.AsSpan(0, 4).SequenceEqual("\\\\?\\"))
                throw new IOException(LocalText.Get("Nie udało się potwierdzić ścieżki folderu na lokalnym dysku."));
            return CustomFolder.Normalize(new string(buffer, 4, (int)size - 4));
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetFinalPathNameByHandleW(SafeFileHandle file, char* path, uint length, uint flags);

    internal static SafeFileHandle OpenChild(SafeFileHandle parent, string name, bool directory,
        bool forDelete = false, bool ignoreCase = false) =>
        OpenChild(parent, name, directory, forDelete, ignoreCase, extraAccess: 0,
            forDelete ? SharedRead : SharedRead | SharedWrite);

    private static SafeFileHandle OpenChild(SafeFileHandle parent, string name, bool directory,
        bool forDelete, bool ignoreCase, uint extraAccess, uint share)
    {
        // Every lookup starts at an already opened parent and accepts exactly one name.
        if (name.Length == 0 || name is "." or ".." || name.AsSpan().ContainsAny("\\/:\0"))
            throw new IOException(LocalText.Get("Nieprawidłowa nazwa elementu."));

        fixed (char* characters = name)
        {
            UnicodeString child = new()
            {
                Length = checked((ushort)(name.Length * sizeof(char))),
                MaximumLength = checked((ushort)(name.Length * sizeof(char))),
                Buffer = characters
            };
            ObjectAttributes attributes = new()
            {
                Length = (uint)sizeof(ObjectAttributes),
                RootDirectory = parent.DangerousGetHandle(),
                ObjectName = &child,
                Attributes = ignoreCase ? CaseInsensitive : 0
            };
            uint access = ReadAttributes | Synchronize | extraAccess;
            if (directory)
                access |= ListDirectory;
            if (forDelete)
                access |= DeleteAccess;

            int status = NtOpenFile(out nint handle, access, &attributes, out _,
                share, OpenReparsePoint | SynchronousIo);
            GC.KeepAlive(parent);
            if (status < 0)
                throw new Win32Exception((int)RtlNtStatusToDosError(status));

            return new SafeFileHandle(handle, ownsHandle: true);
        }
    }

    internal static Metadata ReadMetadata(SafeFileHandle handle)
    {
        ByHandleInformation info;
        if (GetFileInformationByHandle(handle, &info) == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        FileKey key;
        FileIdInfo id;
        if (GetFileInformationByHandleEx(handle, FileInfoClass.Id, &id, (uint)sizeof(FileIdInfo)) != 0)
            key = new(id.Volume, id.Low, id.High);
        else
            key = new(info.Volume, Combine(info.IdHigh, info.IdLow), 0);

        if (key.Low == 0 && key.High == 0)
            throw new IOException(LocalText.Get("System plików nie udostępnił identyfikatora elementu."));

        return new Metadata(key, info.Attributes, (long)Combine(info.LengthHigh, info.LengthLow),
            (long)Combine(info.CreatedHigh, info.CreatedLow), (long)Combine(info.WriteHigh, info.WriteLow),
            info.LinkCount);
    }

    internal static string? ReadBrokenJunctionTarget(SafeFileHandle handle)
    {
        const uint getReparsePoint = 0x000900A8;
        const uint mountPointTag = 0xA0000003;
        const int pathOffset = 16;
        Span<byte> data = stackalloc byte[16 * 1024];
        fixed (byte* buffer = data)
        {
            if (DeviceIoControl(handle, getReparsePoint, 0, 0, buffer, (uint)data.Length, out uint size, 0) == 0
                || size < pathOffset || size > data.Length
                || BinaryPrimitives.ReadUInt32LittleEndian(data) != mountPointTag)
                return null;

            int length = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]) + 8;
            int start = pathOffset + BinaryPrimitives.ReadUInt16LittleEndian(data[8..]);
            int bytes = BinaryPrimitives.ReadUInt16LittleEndian(data[10..]);
            if (length > size || start + bytes > length || ((start | bytes) & 1) != 0)
                return null;

            ReadOnlySpan<char> target = MemoryMarshal.Cast<byte, char>(data.Slice(start, bytes));
            // A volume mount uses the same tag. Only a drive-letter directory junction is eligible.
            if (target.Length <= 7 || !target.StartsWith(@"\??\", StringComparison.Ordinal)
                || !char.IsAsciiLetter(target[4]) || target[5] != ':' || target[6] != '\\'
                || target[7..].ContainsAny("\0/:"))
                return null;

            string path = new(target[4..]);
            return HasMissingTarget(path) ? path : null;
        }
    }

    private static bool HasMissingTarget(string path)
    {
        string[] components = path[3..].Split('\\');
        if (components.Any(name => name.Length == 0 || name is "." or ".."))
            return false;

        SafeFileHandle? current = null;
        try
        {
            string drive = path[..3];
            if (new DriveInfo(drive).DriveType != DriveType.Fixed)
                return false;
            current = OpenRoot(drive);
            foreach (string component in components)
            {
                if (ReadMetadata(current).IsReparsePoint)
                    return false;
                try
                {
                    SafeFileHandle next = OpenChild(current, component, directory: true, ignoreCase: true);
                    current.Dispose();
                    current = next;
                }
                catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3)
                {
                    return true;
                }
            }
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
        {
            // An inaccessible or disconnected destination isn't proof of a broken junction.
        }
        finally
        {
            current?.Dispose();
        }
        return false;
    }

    internal static Metadata VerifyBrokenJunction(SafeFileHandle handle, Metadata expected, string target)
    {
        Metadata current = ReadMetadata(handle);
        if (!current.IsDirectory || !current.IsReparsePoint || current.Key != expected.Key
            || current.Created != expected.Created || ReadBrokenJunctionTarget(handle) != target)
            throw new IOException(LocalText.Get("Dowiązanie lub jego cel zmieniły się od skanowania. Pominięto je."));
        return current;
    }

    [LibraryImport("kernel32.dll")]
    private static partial int DeviceIoControl(SafeFileHandle handle, uint controlCode, nint input, uint inputSize,
        byte* output, uint outputSize, out uint bytesReturned, nint overlapped);

    internal static long? TryReadAllocatedBytes(SafeFileHandle handle, FileAttributes attributes)
    {
        if ((attributes & (FileAttributes.SparseFile | FileAttributes.Compressed)) != 0)
        {
            long* compression = stackalloc long[2];
            return GetFileInformationByHandleEx(handle, FileInfoClass.Compression, compression, 16) != 0
                && compression[0] >= 0 ? compression[0] : null;
        }

        long* standard = stackalloc long[3];
        return GetFileInformationByHandleEx(handle, FileInfoClass.Standard, standard, 24) != 0
            && standard[0] >= 0 ? standard[0] : null;
    }

    internal static List<(string Name, bool Directory)> ReadDirectory(SafeFileHandle directory)
    {
        // FILE_FULL_DIR_INFO ends with the UTF-16 name at byte offset 68.
        const int fileAttributesOffset = 56;
        const int fileNameLengthOffset = 60;
        const int fileNameOffset = 68;
        const int bufferSize = 16 * 1024;
        List<(string, bool)> entries = [];
        Span<byte> buffer = stackalloc byte[bufferSize];
        fixed (byte* bytes = buffer)
        {
            FileInfoClass query = FileInfoClass.FullDirectoryRestart;
            while (GetFileInformationByHandleEx(directory, query, bytes, bufferSize) != 0)
            {
                query = FileInfoClass.FullDirectory;
                ReadOnlySpan<byte> entry = buffer;
                while (true)
                {
                    if (entry.Length < fileNameOffset)
                        throw new IOException(LocalText.Get("Nieprawidłowy wpis katalogu."));

                    int next = BinaryPrimitives.ReadInt32LittleEndian(entry);
                    int nameLength = BinaryPrimitives.ReadInt32LittleEndian(entry[fileNameLengthOffset..]);
                    if (nameLength <= 0 || (nameLength & 1) != 0 || nameLength > entry.Length - fileNameOffset ||
                        (next != 0 && (next < fileNameOffset + nameLength || next > entry.Length)))
                    {
                        throw new IOException(LocalText.Get("Nieprawidłowy wpis katalogu."));
                    }

                    string name = new(MemoryMarshal.Cast<byte, char>(entry.Slice(fileNameOffset, nameLength)));
                    if (name is not "." and not "..")
                    {
                        var attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(entry[fileAttributesOffset..]);
                        entries.Add((name, (attributes & FileAttributes.Directory) != 0));
                    }

                    if (next == 0)
                        break;
                    entry = entry[next..];
                }
            }

            int error = Marshal.GetLastPInvokeError();
            if (error != NoMoreFiles)
                throw new Win32Exception(error);
        }

        return entries;
    }

    internal static void Delete(SafeFileHandle handle)
    {
        const uint delete = 0x1;
        const uint posixSemantics = 0x2;
        const uint ignoreReadOnly = 0x10;
        uint flags = delete | posixSemantics | ignoreReadOnly;
        if (SetFileInformationByHandle(handle, FileInfoClass.DispositionEx, &flags, sizeof(uint)) != 0)
            return;

        int error = Marshal.GetLastPInvokeError();
        if (error is not (1 or 50 or 87 or 120 or 124))
            throw new Win32Exception(error);

        // Older file systems may implement only the original disposition class.
        byte deleteFile = 1;
        if (SetFileInformationByHandle(handle, FileInfoClass.Disposition, &deleteFile, sizeof(byte)) == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    private static ulong Combine(uint high, uint low) => ((ulong)high << 32) | low;

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public char* Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public uint Length;
        public nint RootDirectory;
        public UnicodeString* ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor;
        public nint SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public nint Status;
        public nuint Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong Volume;
        public ulong Low;
        public ulong High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleInformation
    {
        public FileAttributes Attributes;
        public uint CreatedLow;
        public uint CreatedHigh;
        public uint AccessLow;
        public uint AccessHigh;
        public uint WriteLow;
        public uint WriteHigh;
        public uint Volume;
        public uint LengthHigh;
        public uint LengthLow;
        public uint LinkCount;
        public uint IdHigh;
        public uint IdLow;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, uint share,
        nint security, uint creation, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int GetFileInformationByHandle(SafeFileHandle handle, ByHandleInformation* information);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int GetFileInformationByHandleEx(SafeFileHandle handle,
        FileInfoClass informationClass, void* information, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int SetFileInformationByHandle(SafeFileHandle handle,
        FileInfoClass informationClass, void* information, uint size);

    [LibraryImport("ntdll.dll")]
    private static partial int NtOpenFile(out nint handle, uint access, ObjectAttributes* attributes,
        out IoStatusBlock status, uint share, uint options);

    [LibraryImport("ntdll.dll")]
    private static partial uint RtlNtStatusToDosError(int status);
}
