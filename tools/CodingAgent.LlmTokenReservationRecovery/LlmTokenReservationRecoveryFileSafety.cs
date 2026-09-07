using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CodingAgent.LlmTokenReservationRecovery;

internal enum LlmTokenReservationRecoveryFileReadPhase
{
    InitialSnapshotRead,
    PrimarySnapshotVerified,
    ConfirmationSnapshotRead
}

internal readonly record struct LlmTokenReservationRecoveryPathIdentity(
    ulong StorageIdentity,
    ulong FileIdentityLow,
    ulong FileIdentityHigh,
    ulong PlatformDiscriminator);

internal sealed record LlmTokenReservationRecoveryEvidenceTarget(
    string FullPath,
    string ParentPath,
    LlmTokenReservationRecoveryPathIdentity ParentIdentity);

internal static class LlmTokenReservationRecoveryFileSafety
{
    private const uint GenericRead = 0x80000000;
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileShareRead = 0x00000001;
    private const uint OpenExisting = 3;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileFlagBackupSemantics = 0x02000000;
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
    private const int LinuxOpenDirectory = 0x10000;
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
    private const ushort LinuxDirectory = 0x4000;
    private const ushort LinuxRegularFile = 0x8000;

    private const string TemporaryEvidencePrefix =
        ".coding-agent-llm-token-recovery-evidence-";

    internal static byte[] ReadStableRegularFile(
        string path,
        int maximumBytes,
        CancellationToken cancellationToken,
        Action<LlmTokenReservationRecoveryFileReadPhase>? observer = null)
    {
        if (maximumBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));

        var fullPath = ValidateCanonicalAbsolutePath(path);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureNoReparsePoints(fullPath, includeLeaf: true);

        using var primaryHandle = OpenNoFollow(fullPath, isDirectory: false);
        EnsureCanonicalHandlePath(primaryHandle, fullPath);
        var initialState = GetPathState(primaryHandle, expectDirectory: false);
        ValidateLength(initialState.Length, maximumBytes);

        var bytes = GC.AllocateUninitializedArray<byte>(checked((int)initialState.Length));
        var verification = GC.AllocateUninitializedArray<byte>(bytes.Length);
        try
        {
            ReadExactSnapshot(primaryHandle, bytes, cancellationToken);
            observer?.Invoke(LlmTokenReservationRecoveryFileReadPhase.InitialSnapshotRead);
            cancellationToken.ThrowIfCancellationRequested();
            EnsureSameState(initialState, GetPathState(primaryHandle, expectDirectory: false));

            ReadExactSnapshot(primaryHandle, verification, cancellationToken);
            EnsureEqual(bytes, verification);
            var verifiedState = GetPathState(primaryHandle, expectDirectory: false);
            EnsureSameState(initialState, verifiedState);
            observer?.Invoke(LlmTokenReservationRecoveryFileReadPhase.PrimarySnapshotVerified);
            cancellationToken.ThrowIfCancellationRequested();

            EnsureNoReparsePoints(fullPath, includeLeaf: true);
            using var confirmationHandle = OpenNoFollow(fullPath, isDirectory: false);
            EnsureCanonicalHandlePath(confirmationHandle, fullPath);
            var confirmationState = GetPathState(confirmationHandle, expectDirectory: false);
            EnsureSameState(verifiedState, confirmationState);
            ReadExactSnapshot(confirmationHandle, verification, cancellationToken);
            EnsureEqual(bytes, verification);
            EnsureSameState(
                confirmationState,
                GetPathState(confirmationHandle, expectDirectory: false));
            EnsureSameState(verifiedState, GetPathState(primaryHandle, expectDirectory: false));
            observer?.Invoke(LlmTokenReservationRecoveryFileReadPhase.ConfirmationSnapshotRead);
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

    internal static LlmTokenReservationRecoveryEvidenceTarget ValidateEvidenceTarget(string path)
    {
        var fullPath = ValidateCanonicalAbsolutePath(path);
        var parentPath = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(parentPath) ||
            string.IsNullOrWhiteSpace(Path.GetFileName(fullPath)))
        {
            throw new IOException("The evidence target path has no file name or parent directory.");
        }

        EnsureNoReparsePoints(parentPath, includeLeaf: true);
        using var parentHandle = OpenNoFollow(parentPath, isDirectory: true);
        EnsureCanonicalHandlePath(parentHandle, parentPath);
        var parentIdentity = GetPathState(parentHandle, expectDirectory: true).Identity;
        EnsureTargetAbsent(fullPath);
        return new(fullPath, parentPath, parentIdentity);
    }

    internal static void RevalidateEvidenceTarget(
        LlmTokenReservationRecoveryEvidenceTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        ValidateParentIdentity(target);
        EnsureTargetAbsent(target.FullPath);
    }

    internal static LlmTokenReservationRecoveryPathIdentity InspectCreatedRegularFile(
        SafeFileHandle handle,
        string expectedPath)
    {
        ArgumentNullException.ThrowIfNull(handle);
        EnsureCanonicalHandlePath(handle, expectedPath);
        return GetPathState(handle, expectDirectory: false).Identity;
    }

    internal static void VerifyPublishedEvidence(
        LlmTokenReservationRecoveryEvidenceTarget target,
        LlmTokenReservationRecoveryPathIdentity expectedIdentity,
        ReadOnlySpan<byte> expectedBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ValidateParentIdentity(target);
        EnsureNoReparsePoints(target.FullPath, includeLeaf: true);
        using var handle = OpenNoFollow(target.FullPath, isDirectory: false);
        EnsureCanonicalHandlePath(handle, target.FullPath);
        var before = GetPathState(handle, expectDirectory: false);
        if (before.Identity != expectedIdentity || before.Length != expectedBytes.Length)
            throw new IOException("The published recovery evidence identity is not the created file identity.");

        var verification = GC.AllocateUninitializedArray<byte>(expectedBytes.Length);
        try
        {
            ReadExactSnapshot(handle, verification, cancellationToken);
            EnsureEqual(expectedBytes, verification);
            EnsureSameState(before, GetPathState(handle, expectDirectory: false));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(verification);
        }

        ValidateParentIdentity(target);
    }

    internal static string CreateTemporaryEvidencePath(string parentPath) =>
        Path.Combine(parentPath, $"{TemporaryEvidencePrefix}{Guid.NewGuid():N}.tmp");

    internal static void TryDeleteOwnedTemporaryFile(
        string path,
        LlmTokenReservationRecoveryPathIdentity? expectedIdentity)
    {
        if (expectedIdentity is null ||
            !Path.GetFileName(path).StartsWith(TemporaryEvidencePrefix, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            var shouldDelete = false;
            using (var handle = OpenNoFollow(path, isDirectory: false))
            {
                EnsureCanonicalHandlePath(handle, path);
                shouldDelete = GetPathState(handle, expectDirectory: false).Identity ==
                    expectedIdentity.Value;
            }

            if (shouldDelete)
                File.Delete(path);
        }
        catch
        {
            // Best effort only. Never delete a path whose current identity cannot be proven.
        }
    }

    private static void ValidateParentIdentity(
        LlmTokenReservationRecoveryEvidenceTarget target)
    {
        var fullPath = ValidateCanonicalAbsolutePath(target.FullPath);
        var parentPath = Path.GetDirectoryName(fullPath);
        if (!PathEquals(fullPath, target.FullPath) ||
            parentPath is null ||
            !PathEquals(parentPath, target.ParentPath))
        {
            throw new IOException("The evidence target path identity changed after preflight.");
        }

        EnsureNoReparsePoints(target.ParentPath, includeLeaf: true);
        using var parentHandle = OpenNoFollow(target.ParentPath, isDirectory: true);
        EnsureCanonicalHandlePath(parentHandle, target.ParentPath);
        var currentIdentity = GetPathState(parentHandle, expectDirectory: true).Identity;
        if (currentIdentity != target.ParentIdentity)
            throw new IOException("The evidence parent directory identity changed after preflight.");
    }

    private static void EnsureTargetAbsent(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
            throw new IOException("The evidence target already exists.");

        try
        {
            if (new FileInfo(path).LinkTarget is not null ||
                new DirectoryInfo(path).LinkTarget is not null)
            {
                throw new IOException("The evidence target already exists as a link.");
            }
        }
        catch (FileNotFoundException)
        {
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private static string ValidateCanonicalAbsolutePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path))
            throw new IOException("Recovery artifact paths must be absolute.");

        var fullPath = Path.GetFullPath(path);
        if (!PathEquals(
                Path.TrimEndingDirectorySeparator(fullPath),
                Path.TrimEndingDirectorySeparator(path)))
        {
            throw new IOException("Recovery artifact paths must be canonical.");
        }

        return fullPath;
    }

    private static void EnsureNoReparsePoints(string path, bool includeLeaf)
    {
        var current = includeLeaf ? path : Path.GetDirectoryName(path);
        while (!string.IsNullOrWhiteSpace(current))
        {
            var attributes = File.GetAttributes(current);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new UnauthorizedAccessException(
                    "Recovery artifact paths must not traverse links, devices, or reparse points.");

            var parent = Path.GetDirectoryName(current);
            if (parent is null || PathEquals(parent, current))
                break;
            current = parent;
        }
    }

    private static void ValidateLength(long length, int maximumBytes)
    {
        if (length is < 1 || length > maximumBytes)
            throw new IOException("The recovery input size is outside the production limit.");
    }

    private static void ReadExactSnapshot(
        SafeFileHandle handle,
        Span<byte> destination,
        CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < destination.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = RandomAccess.Read(handle, destination[offset..], offset);
            if (read == 0)
                throw new IOException("The recovery input changed while being read.");
            offset += read;
        }

        Span<byte> trailing = stackalloc byte[1];
        if (RandomAccess.Read(handle, trailing, destination.Length) != 0)
            throw new IOException("The recovery input changed while being read.");
    }

    private static void EnsureEqual(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual)
    {
        if (!CryptographicOperations.FixedTimeEquals(expected, actual))
            throw new IOException("The recovery input changed while being read.");
    }

    private static void EnsureSameState(StableFileState expected, StableFileState actual)
    {
        if (expected != actual)
            throw new IOException("The recovery input identity or metadata changed while being read.");
    }

    private static SafeFileHandle OpenNoFollow(string path, bool isDirectory)
    {
        if (OperatingSystem.IsWindows())
            return OpenWindowsNoFollow(path, isDirectory);
        if (OperatingSystem.IsLinux())
            return OpenLinuxNoFollow(path, isDirectory);
        throw new PlatformNotSupportedException(
            "Production recovery file safety requires Windows or Linux no-follow file support.");
    }

    private static SafeFileHandle OpenWindowsNoFollow(string path, bool isDirectory)
    {
        var handle = CreateFileW(
            path,
            isDirectory ? FileReadAttributes : GenericRead,
            FileShareRead,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint |
            (isDirectory ? FileFlagBackupSemantics : FileFlagSequentialScan),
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

            const int invalidAttributes = FileAttributeDevice | FileAttributeReparsePoint;
            var hasInvalidAttributes = (attributes.FileAttributes & invalidAttributes) != 0;
            var isOpenedDirectory =
                (attributes.FileAttributes & FileAttributeDirectory) != 0;
            if (hasInvalidAttributes || isOpenedDirectory != isDirectory)
                throw new UnauthorizedAccessException(
                    "The recovery path is not the expected non-reparse regular file or directory.");

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenLinuxNoFollow(string path, bool isDirectory)
    {
        var flags = LinuxOpenNoFollow | LinuxOpenCloseOnExec |
            (isDirectory ? LinuxOpenDirectory : LinuxOpenNonBlock);
        var descriptor = LinuxOpen(path, flags);
        if (descriptor < 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
    }

    private static StableFileState GetPathState(
        SafeFileHandle handle,
        bool expectDirectory)
    {
        if (OperatingSystem.IsWindows())
            return GetWindowsPathState(handle, expectDirectory);
        if (OperatingSystem.IsLinux())
            return GetLinuxPathState(handle, expectDirectory);
        throw new PlatformNotSupportedException(
            "Production recovery file safety requires Windows or Linux file identity support.");
    }

    private static StableFileState GetWindowsPathState(
        SafeFileHandle handle,
        bool expectDirectory)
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

        const uint invalidAttributes = FileAttributeDevice | FileAttributeReparsePoint;
        var isDirectory = (basic.FileAttributes & FileAttributeDirectory) != 0;
        if ((basic.FileAttributes & invalidAttributes) != 0 || isDirectory != expectDirectory)
            throw new UnauthorizedAccessException(
                "The recovery path is not the expected non-reparse regular file or directory.");

        return new StableFileState(
            new LlmTokenReservationRecoveryPathIdentity(
                identity.VolumeSerialNumber,
                identity.FileIdLow,
                identity.FileIdHigh,
                PlatformDiscriminator: 1),
            expectDirectory ? 0 : RandomAccess.GetLength(handle),
            basic.LastWriteTime,
            basic.ChangeTime,
            TimestampNanoseconds: 0);
    }

    private static StableFileState GetLinuxPathState(
        SafeFileHandle handle,
        bool expectDirectory)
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

        var expectedType = expectDirectory ? LinuxDirectory : LinuxRegularFile;
        if ((status.Mask & LinuxStatxRequiredMask) != LinuxStatxRequiredMask ||
            (status.Mode & LinuxFileTypeMask) != expectedType)
        {
            throw new UnauthorizedAccessException(
                "The recovery path does not expose stable regular-file or directory identity metadata.");
        }

        var length = expectDirectory ? 0 : RandomAccess.GetLength(handle);
        if (!expectDirectory &&
            (status.Size > long.MaxValue || length != checked((long)status.Size)))
        {
            throw new IOException("The recovery input length metadata is inconsistent.");
        }

        var device = ((ulong)status.DeviceMajor << 32) | status.DeviceMinor;
        var returnedIdentityMask = status.Mask & (LinuxStatxRequiredMask | LinuxStatxMountId);
        var mountId = (returnedIdentityMask & LinuxStatxMountId) != 0
            ? status.MountId
            : 0;
        return new StableFileState(
            new LlmTokenReservationRecoveryPathIdentity(
                device,
                status.Inode,
                mountId,
                PlatformDiscriminator: 2),
            length,
            status.LastWriteTimeSeconds,
            status.ChangeTimeSeconds,
            ((ulong)status.LastWriteTimeNanoseconds << 32) |
            status.ChangeTimeNanoseconds,
            returnedIdentityMask);
    }

    private static void EnsureCanonicalHandlePath(SafeFileHandle handle, string expectedPath)
    {
        var canonicalPath = GetCanonicalHandlePath(handle);
        if (!PathEquals(
                Path.TrimEndingDirectorySeparator(canonicalPath),
                Path.TrimEndingDirectorySeparator(expectedPath)))
        {
            throw new UnauthorizedAccessException(
                "The recovery artifact path changed or resolved through an alias.");
        }
    }

    private static string GetCanonicalHandlePath(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
            return GetCanonicalWindowsPath(handle);
        if (OperatingSystem.IsLinux())
            return GetCanonicalLinuxPath(handle);
        throw new PlatformNotSupportedException(
            "Production recovery file safety requires Windows or Linux canonical handle paths.");
    }

    private static string GetCanonicalWindowsPath(SafeFileHandle handle)
    {
        var capacity = 512;
        while (capacity <= 32 * 1024)
        {
            var buffer = new StringBuilder(capacity);
            var length = GetFinalPathNameByHandleW(
                handle,
                buffer,
                (uint)buffer.Capacity,
                flags: 0);
            if (length == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (length < buffer.Capacity)
                return Path.GetFullPath(RemoveWindowsDevicePrefix(buffer.ToString()));
            capacity = checked((int)length + 1);
        }

        throw new IOException("The canonical recovery path exceeds the production limit.");
    }

    private static string GetCanonicalLinuxPath(SafeFileHandle handle)
    {
        var descriptor = checked((int)handle.DangerousGetHandle());
        var linkTarget = new FileInfo($"/proc/self/fd/{descriptor}").LinkTarget;
        if (string.IsNullOrWhiteSpace(linkTarget) ||
            linkTarget.EndsWith(" (deleted)", StringComparison.Ordinal))
        {
            throw new IOException("The recovery handle does not have a stable canonical path.");
        }

        return Path.GetFullPath(linkTarget);
    }

    private static string RemoveWindowsDevicePrefix(string path)
    {
        const string uncPrefix = @"\\?\UNC\";
        const string devicePrefix = @"\\?\";
        if (path.StartsWith(uncPrefix, StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[uncPrefix.Length..];
        return path.StartsWith(devicePrefix, StringComparison.OrdinalIgnoreCase)
            ? path[devicePrefix.Length..]
            : path;
    }

    private static bool PathEquals(string left, string right) =>
        string.Equals(
            left,
            right,
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);

    private readonly record struct StableFileState(
        LlmTokenReservationRecoveryPathIdentity Identity,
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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle fileHandle,
        StringBuilder filePath,
        uint filePathLength,
        uint flags);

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
