using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace CodingAgent.Api.Configuration;

internal enum AgentOtlpTlsMaterialReadPhase
{
    InitialSnapshotRead,
    PrimarySnapshotVerified,
    ConfirmationSnapshotRead
}

internal static class AgentOtlpTlsMaterialFileReader
{
    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint OpenExisting = 3;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileFlagSequentialScan = 0x08000000;
    private const int FileBasicInfo = 0;
    private const int FileAttributeTagInfo = 9;
    private const int FileIdInfo = 18;
    private const int FileAttributeDirectory = 0x10;
    private const int FileAttributeDevice = 0x40;
    private const int FileAttributeReparsePoint = 0x400;

    private const int LinuxOpenNoFollow = 0x20000;
    private const int LinuxOpenCloseOnExec = 0x80000;
    private const int LinuxOpenNonBlock = 0x800;
    private const int LinuxAtEmptyPath = 0x1000;
    private const uint LinuxStatxType = 0x0001;
    private const uint LinuxStatxModifiedTime = 0x0040;
    private const uint LinuxStatxChangedTime = 0x0080;
    private const uint LinuxStatxInode = 0x0100;
    private const uint LinuxStatxSize = 0x0200;
    private const uint LinuxStatxBasicStats = 0x07ff;
    private const uint LinuxStatxMountId = 0x1000;
    private const uint LinuxStatxRequiredMask =
        LinuxStatxType |
        LinuxStatxModifiedTime |
        LinuxStatxChangedTime |
        LinuxStatxInode |
        LinuxStatxSize;
    private const ushort LinuxFileTypeMask = 0xf000;
    private const ushort LinuxRegularFile = 0x8000;

    internal static byte[] ReadStableBytes(
        string path,
        int maximumBytes,
        bool pinned,
        Action<AgentOtlpTlsMaterialReadPhase>? observer = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (maximumBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));

        try
        {
            return ReadStableBytesCore(path, maximumBytes, pinned, observer);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or NotSupportedException or
            Win32Exception or DllNotFoundException or EntryPointNotFoundException or ArgumentException)
        {
            throw new InvalidOperationException(
                "The configured OTLP TLS material could not be read as a stable regular-file snapshot.");
        }
    }

    private static byte[] ReadStableBytesCore(
        string path,
        int maximumBytes,
        bool pinned,
        Action<AgentOtlpTlsMaterialReadPhase>? observer)
    {
        using var primaryHandle = OpenNoFollow(path);
        var initialState = GetFileState(primaryHandle);
        ValidateLength(initialState.Length, maximumBytes);

        var bytes = GC.AllocateUninitializedArray<byte>(checked((int)initialState.Length), pinned);
        var verification = GC.AllocateUninitializedArray<byte>(bytes.Length, pinned);
        try
        {
            ReadExactSnapshot(primaryHandle, bytes);
            observer?.Invoke(AgentOtlpTlsMaterialReadPhase.InitialSnapshotRead);
            EnsureStateUnchanged(primaryHandle, initialState);

            ReadExactSnapshot(primaryHandle, verification);
            EnsureEqual(bytes, verification);
            var verifiedState = GetFileState(primaryHandle);
            EnsureSameState(initialState, verifiedState);
            observer?.Invoke(AgentOtlpTlsMaterialReadPhase.PrimarySnapshotVerified);

            using var confirmationHandle = OpenNoFollow(path);
            var confirmationState = GetFileState(confirmationHandle);
            EnsureSameState(verifiedState, confirmationState);
            ReadExactSnapshot(confirmationHandle, verification);
            EnsureEqual(bytes, verification);
            EnsureStateUnchanged(confirmationHandle, confirmationState);
            EnsureStateUnchanged(primaryHandle, verifiedState);
            observer?.Invoke(AgentOtlpTlsMaterialReadPhase.ConfirmationSnapshotRead);
            return bytes;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(verification);
        }
    }

    private static void ValidateLength(long length, int maximumBytes)
    {
        if (length is < 1 || length > maximumBytes)
            throw new InvalidOperationException("The configured OTLP TLS material has an invalid size.");
    }

    private static void ReadExactSnapshot(SafeFileHandle handle, Span<byte> destination)
    {
        var offset = 0;
        while (offset < destination.Length)
        {
            var read = RandomAccess.Read(handle, destination[offset..], offset);
            if (read == 0)
                throw new IOException("The configured OTLP TLS material changed while being read.");
            offset += read;
        }

        Span<byte> trailing = stackalloc byte[1];
        if (RandomAccess.Read(handle, trailing, destination.Length) != 0)
            throw new IOException("The configured OTLP TLS material changed while being read.");
    }

    private static void EnsureEqual(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual)
    {
        if (!CryptographicOperations.FixedTimeEquals(expected, actual))
            throw new IOException("The configured OTLP TLS material changed while being read.");
    }

    private static void EnsureStateUnchanged(SafeFileHandle handle, StableFileState expected) =>
        EnsureSameState(expected, GetFileState(handle));

    private static void EnsureSameState(StableFileState expected, StableFileState actual)
    {
        if (expected != actual)
            throw new IOException("The configured OTLP TLS material identity or metadata changed while being read.");
    }

    private static SafeFileHandle OpenNoFollow(string path)
    {
        // Only the final path component is opened without following links. Parent-directory links remain
        // supported intentionally because normal Linux layouts commonly contain links such as /var/run -> /run.
        if (OperatingSystem.IsWindows())
            return OpenWindowsNoFollow(path);
        if (OperatingSystem.IsLinux())
            return OpenLinuxNoFollow(path);
        throw new PlatformNotSupportedException(
            "Secure OTLP TLS material snapshots require a Windows or Linux no-follow file implementation.");
    }

    private static SafeFileHandle OpenWindowsNoFollow(string path)
    {
        var handle = CreateFileW(
            path,
            GenericRead,
            FileShareRead,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint | FileFlagSequentialScan,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new Win32Exception(error);
        }

        try
        {
            if (!GetFileInformationByHandleEx(
                    handle,
                    FileAttributeTagInfo,
                    out WindowsFileAttributeTagInformation attributes,
                    (uint)Marshal.SizeOf<WindowsFileAttributeTagInformation>()))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            const int invalidAttributes =
                FileAttributeDirectory | FileAttributeDevice | FileAttributeReparsePoint;
            if ((attributes.FileAttributes & invalidAttributes) != 0)
            {
                throw new UnauthorizedAccessException(
                    "The configured OTLP TLS material must be a regular non-reparse file.");
            }

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenLinuxNoFollow(string path)
    {
        var descriptor = LinuxOpen(
            path,
            LinuxOpenNoFollow | LinuxOpenCloseOnExec | LinuxOpenNonBlock);
        if (descriptor < 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
    }

    private static StableFileState GetFileState(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
            return GetWindowsFileState(handle);
        if (OperatingSystem.IsLinux())
            return GetLinuxFileState(handle);
        throw new PlatformNotSupportedException(
            "Secure OTLP TLS material snapshots require Windows or Linux file identity support.");
    }

    private static StableFileState GetWindowsFileState(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(
                handle,
                FileIdInfo,
                out WindowsFileIdInformation identity,
                (uint)Marshal.SizeOf<WindowsFileIdInformation>()))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        if (!GetFileInformationByHandleEx(
                handle,
                FileBasicInfo,
                out WindowsFileBasicInformation basic,
                (uint)Marshal.SizeOf<WindowsFileBasicInformation>()))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        const uint invalidAttributes =
            FileAttributeDirectory | FileAttributeDevice | FileAttributeReparsePoint;
        if ((basic.FileAttributes & invalidAttributes) != 0)
            throw new UnauthorizedAccessException("The configured OTLP TLS material is not a regular file.");

        return new StableFileState(
            new StableFileIdentity(
                identity.VolumeSerialNumber,
                identity.FileIdLow,
                identity.FileIdHigh,
                PlatformDiscriminator: 1),
            RandomAccess.GetLength(handle),
            basic.LastWriteTime,
            basic.ChangeTime,
            TimestampNanoseconds: 0);
    }

    private static StableFileState GetLinuxFileState(SafeFileHandle handle)
    {
        var descriptor = checked((int)handle.DangerousGetHandle());
        if (LinuxStatx(
                descriptor,
                string.Empty,
                LinuxAtEmptyPath,
                LinuxStatxBasicStats | LinuxStatxMountId,
                out var status) != 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        if ((status.Mask & LinuxStatxRequiredMask) != LinuxStatxRequiredMask ||
            (status.Mode & LinuxFileTypeMask) != LinuxRegularFile)
        {
            throw new UnauthorizedAccessException(
                "The configured OTLP TLS material must be a regular file with stable identity metadata.");
        }

        var randomAccessLength = RandomAccess.GetLength(handle);
        if (status.Size > long.MaxValue || randomAccessLength != checked((long)status.Size))
            throw new IOException("The configured OTLP TLS material length metadata is inconsistent.");

        var device = ((ulong)status.DeviceMajor << 32) | status.DeviceMinor;
        var returnedIdentityMask = status.Mask & (LinuxStatxRequiredMask | LinuxStatxMountId);
        var mountId = (returnedIdentityMask & LinuxStatxMountId) != 0
            ? status.MountId
            : 0;
        return new StableFileState(
            new StableFileIdentity(
                device,
                status.Inode,
                mountId,
                PlatformDiscriminator: 2),
            randomAccessLength,
            status.LastWriteTimeSeconds,
            status.ChangeTimeSeconds,
            ((ulong)status.LastWriteTimeNanoseconds << 32) | status.ChangeTimeNanoseconds,
            returnedIdentityMask);
    }

    private readonly record struct StableFileIdentity(
        ulong StorageIdentity,
        ulong FileIdentityLow,
        ulong FileIdentityHigh,
        ulong PlatformDiscriminator);

    private readonly record struct StableFileState(
        StableFileIdentity Identity,
        long Length,
        long LastWriteTime,
        long ChangeTime,
        ulong TimestampNanoseconds,
        uint MetadataCapabilities = 0);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsFileAttributeTagInformation
    {
        public int FileAttributes;
        public uint ReparseTag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsFileIdInformation
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsFileBasicInformation
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatxInformation
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(40)] public ulong Size;
        [FieldOffset(96)] public long ChangeTimeSeconds;
        [FieldOffset(104)] public uint ChangeTimeNanoseconds;
        [FieldOffset(112)] public long LastWriteTimeSeconds;
        [FieldOffset(120)] public uint LastWriteTimeNanoseconds;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
        [FieldOffset(144)] public ulong MountId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle fileHandle,
        int fileInformationClass,
        out WindowsFileAttributeTagInformation fileInformation,
        uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle fileHandle,
        int fileInformationClass,
        out WindowsFileIdInformation fileInformation,
        uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle fileHandle,
        int fileInformationClass,
        out WindowsFileBasicInformation fileInformation,
        uint bufferSize);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int LinuxOpen(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int LinuxStatx(
        int directoryFileDescriptor,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags,
        uint mask,
        out LinuxStatxInformation status);
}
