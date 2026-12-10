using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Gorynych.Service;

/// <summary>Volume/device and file ID for existing directories, following links.</summary>
internal static partial class DirectoryIdentity
{
    internal readonly record struct Id(ulong Device, ulong File);

    internal static Id? Read(string path)
    {
        if (OperatingSystem.IsWindows()) return Windows(path);
        if (Stat(path, out var status) == 0) return new Id((ulong)status.Device, (ulong)status.Inode);
        var error = Marshal.GetLastPInvokeError();
        if (error is 2 or 20) return null; // ENOENT, ENOTDIR
        throw new IOException($"Cannot identify directory '{path}' (errno {error})");
    }

    internal static (uint Owner, int Mode, Id Identity) OpenFileInfo(SafeFileHandle handle)
    {
        if (FStat(handle.DangerousGetHandle(), out var status) != 0)
            throw new IOException($"Cannot inspect lock file (errno {Marshal.GetLastPInvokeError()})");
        return (status.Uid, status.Mode, new Id((ulong)status.Device, (ulong)status.Inode));
    }

    [SupportedOSPlatform("windows")]
    static Id? Windows(string path)
    {
        using var handle = CreateFile(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is 2 or 3) return null; // file or path not found
            throw new Win32Exception(error, $"Cannot open directory '{path}'");
        }
        if (!GetFileInformation(handle, out var info)) throw new Win32Exception(Marshal.GetLastPInvokeError());
        return new Id(info.VolumeSerial, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FileTime { public uint Low; public uint High; }
    [StructLayout(LayoutKind.Sequential)]
    struct WindowsInfo
    {
        public uint Attributes; public FileTime Creation; public FileTime Access; public FileTime Write;
        public uint VolumeSerial; public uint SizeHigh; public uint SizeLow; public uint Links;
        public uint FileIndexHigh; public uint FileIndexLow;
    }

    // System.Native's fixed managed FileStatus ABI is shared by Linux and macOS.
    [StructLayout(LayoutKind.Sequential)]
    struct UnixStatus
    {
        public int Flags; public int Mode; public uint Uid; public uint Gid;
        public long Size; public long ATime; public long ATimeNsec; public long MTime; public long MTimeNsec;
        public long CTime; public long CTimeNsec; public long BirthTime; public long BirthTimeNsec;
        public long Device; public long RDevice; public long Inode; public uint UserFlags;
    }

    [LibraryImport("System.Native", EntryPoint = "SystemNative_FStat", SetLastError = true)]
    private static partial int FStat(IntPtr handle, out UnixStatus status);
    [LibraryImport("System.Native", EntryPoint = "SystemNative_Stat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Stat(string path, out UnixStatus status);
    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformation(SafeFileHandle handle, out WindowsInfo info);
}
