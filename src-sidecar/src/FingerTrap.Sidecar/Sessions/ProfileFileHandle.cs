using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FingerTrap.Sidecar.Sessions;

/// <summary>Check for hard links on the opened file before reading any bytes.</summary>
internal static partial class ProfileFileHandle
{
    internal readonly record struct Identity(ulong Volume, ulong Low, ulong High = 0);

    public static SafeFileHandle Open(string path, out Identity identity)
    {
        var handle = OperatingSystem.IsWindows()
            ? File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)
            : OpenUnix(path);
        try
        {
            if (Identify(handle) is { } file)
            {
                identity = file;
                return handle;
            }
            throw new IOException("Expected a regular profile file with one link.");
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenUnix(string path)
    {
        // O_RDONLY | O_CLOEXEC | O_NOFOLLOW | O_NONBLOCK. A FIFO must
        // not stall the sidecar before the regular-file check can run.
        var flags = OperatingSystem.IsMacOS() ? 0x01000104
            : OperatingSystem.IsLinux() ? 0xA0800
            : throw new PlatformNotSupportedException();
        var fd = NativeOpen(path, flags);
        if (fd < 0) throw new IOException("Could not open profile file.");
        return new SafeFileHandle(fd, ownsHandle: true);
    }

    private static Identity? Identify(SafeFileHandle handle)
    {
        const int typeMask = 0xf000, regular = 0x8000;
        if (OperatingSystem.IsWindows())
        {
            const int fileStandardInfo = 1;
            const int fileIdInfo = 18;
            return GetInfo(handle, fileStandardInfo, out var info, 24) != 0
                && info.Links == 1 && info.Directory == 0
                && GetId(handle, fileIdInfo, out var id, 24) != 0
                ? new Identity(id.Volume, id.Low, id.High) : null;
        }

        if (OperatingSystem.IsMacOS())
        {
            var status = RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? FStatInode64(handle, out var stat)
                : FStat(handle, out stat);
            return status == 0 && stat.Links == 1 && (stat.Mode & typeMask) == regular
                ? new Identity(stat.Device, stat.Inode) : null;
        }

        // Linux statx with AT_EMPTY_PATH and STATX_TYPE | STATX_NLINK | STATX_INO.
        const uint fields = 0x105;
        return Statx(handle, string.Empty, 0x1000, fields, out var result) == 0
            && (result.Mask & fields) == fields && result.Links == 1 && (result.Mode & typeMask) == regular
            ? new Identity(((ulong)result.Major << 32) | result.Minor, result.Inode) : null;
    }

    // Fixed native layouts. Only fields needed for the checks are projected.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct WindowsInfo
    {
        [FieldOffset(16)] public uint Links;
        [FieldOffset(21)] public byte Directory;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct WindowsId
    {
        [FieldOffset(0)] public ulong Volume;
        [FieldOffset(8)] public ulong Low;
        [FieldOffset(16)] public ulong High;
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct DarwinStat
    {
        [FieldOffset(0)] public uint Device;
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(6)] public ushort Links;
        [FieldOffset(8)] public ulong Inode;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(136)] public uint Major;
        [FieldOffset(140)] public uint Minor;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    private static partial int GetInfo(SafeFileHandle handle, int kind, out WindowsInfo info, uint size);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    private static partial int GetId(SafeFileHandle handle, int kind, out WindowsId id, uint size);

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int NativeOpen(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fstat")]
    private static partial int FStat(SafeFileHandle handle, out DarwinStat stat);

    [LibraryImport("libc", EntryPoint = "fstat$INODE64")]
    private static partial int FStatInode64(SafeFileHandle handle, out DarwinStat stat);

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Statx(SafeFileHandle handle, string path, int flags, uint fields, out LinuxStatx stat);
}
