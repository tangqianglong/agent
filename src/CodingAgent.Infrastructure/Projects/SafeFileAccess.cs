using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CodingAgent.Infrastructure.Projects;

/// <summary>集中处理路径包含关系、reparse point 检查和基于句柄的安全读取。</summary>
internal static class SafePathGuard
{
    public static string ValidateExistingDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var normalized = Path.GetFullPath(path);
        EnsureNoLinkTraversalFromFileSystemRoot(normalized);

        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(normalized);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            throw CreatePathValidationException(exception);
        }

        if ((attributes & FileAttributes.Directory) == 0)
            throw new DirectoryNotFoundException("项目目录不存在或不是目录。");
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("项目目录不能是符号链接、目录连接点或其他 reparse point。");
        return normalized;
    }

    public static void EnsureContainedPath(string root, string target, bool targetMustExist)
    {
        var normalizedRoot = Path.GetFullPath(root);
        var normalizedTarget = Path.GetFullPath(target);
        if (!IsContained(normalizedTarget, normalizedRoot))
            throw new UnauthorizedAccessException("路径超出项目根目录。");

        EnsureExistingPathIsNotLink(normalizedRoot, requireDirectory: true, missingAllowed: false);
        var relative = Path.GetRelativePath(normalizedRoot, normalizedTarget);
        if (relative == ".") return;

        // Whitespace is path data: trimming can inspect a decoy and conceal an actual link.
        var segments = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        var current = normalizedRoot;
        for (var index = 0; index < segments.Length; index++)
        {
            current = Path.Combine(current, segments[index]);
            var isLast = index == segments.Length - 1;
            var exists = EnsureExistingPathIsNotLink(
                current,
                requireDirectory: !isLast,
                missingAllowed: !targetMustExist);
            if (!exists) return;
        }
    }

    public static bool IsContained(string candidate, string root)
    {
        var normalizedCandidate = Path.GetFullPath(candidate);
        var normalizedRoot = Path.GetFullPath(root);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!string.Equals(
                Path.GetPathRoot(normalizedCandidate),
                Path.GetPathRoot(normalizedRoot),
                comparison))
            return false;
        var relative = Path.GetRelativePath(normalizedRoot, normalizedCandidate);
        return relative == "." ||
               (!relative.Equals("..", StringComparison.Ordinal) &&
                !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal));
    }

    public static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            throw CreatePathValidationException(exception);
        }
    }

    private static void EnsureNoLinkTraversalFromFileSystemRoot(string path)
    {
        var pending = new Stack<string>();
        for (DirectoryInfo? current = new(path); current is not null; current = current.Parent)
            pending.Push(current.FullName);

        while (pending.TryPop(out var current))
            EnsureExistingPathIsNotLink(current, requireDirectory: true, missingAllowed: false);
    }

    private static bool EnsureExistingPathIsNotLink(string path, bool requireDirectory, bool missingAllowed)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (Exception exception) when (missingAllowed && exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            throw CreatePathValidationException(exception);
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("路径包含符号链接、目录连接点或其他 reparse point。");
        if (requireDirectory && (attributes & FileAttributes.Directory) == 0)
            throw new IOException("路径中的中间节点不是目录，已拒绝继续访问。");
        return true;
    }

    private static Exception CreatePathValidationException(Exception inner) => inner switch
    {
        UnauthorizedAccessException => new UnauthorizedAccessException("无法安全验证项目路径，已拒绝访问。", inner),
        _ => new IOException("无法安全验证项目路径，已拒绝访问。", inner)
    };
}

internal sealed record SafeTextFile(string Content, long Length, DateTime LastWriteTimeUtc);
internal sealed record SafeBinaryFile(byte[] Content, DateTime LastWriteTimeUtc);
internal sealed record SafeFileSha256(string CanonicalPath, string Sha256, long Length);

internal static partial class SafeFileAccess
{
    internal const string WorkspaceFileByteLimitExceededMessage =
        "工作区源文件实际内容超过单文件字节上限，已拒绝继续物化。";
    internal const string WorkspaceTotalByteLimitExceededMessage =
        "工作区源树实际内容超过总字节上限，已拒绝继续物化。";

    private const uint GenericRead = 0x80000000;
    private const uint FileReadAttributes = 0x00000080;
    private const uint OpenExisting = 3;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagSequentialScan = 0x08000000;
    private const uint FileFlagOverlapped = 0x40000000;
    private const int FileAttributeTagInfo = 9;
    private const int FileAttributeDirectory = 0x10;
    private const int FileAttributeReparsePoint = 0x400;
    private const int FGetPath = 50;
    private const int UnixLockShared = 1;
    private const int UnixLockNonBlocking = 4;
    private const int UnixLockUnlock = 8;

    public static SafeFileSha256 ComputeSha256(string fullPath, long maximumBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);
        if (maximumBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumBytes));

        var normalizedPath = Path.GetFullPath(fullPath);
        var root = Path.GetPathRoot(normalizedPath);
        if (string.IsNullOrWhiteSpace(root))
            throw new IOException("无法确定文件系统根目录，已拒绝读取。");
        var normalizedRoot = SafePathGuard.ValidateExistingDirectory(root);
        SafePathGuard.EnsureContainedPath(normalizedRoot, normalizedPath, targetMustExist: true);

        using var rootHandle = OpenNoFollow(normalizedRoot, isDirectory: true);
        var canonicalRoot = GetCanonicalPath(rootHandle);
        using var fileHandle = OpenNoFollow(normalizedPath, isDirectory: false);
        FileStream? stream = null;
        try
        {
            ValidateOpenedFile(fileHandle, canonicalRoot);
            SafePathGuard.EnsureContainedPath(normalizedRoot, normalizedPath, targetMustExist: true);

            var initialLength = RandomAccess.GetLength(fileHandle);
            if (initialLength <= 0 || initialLength > maximumBytes)
                throw new IOException("文件长度不在允许的安全范围内，已拒绝读取。");

            stream = new FileStream(fileHandle, FileAccess.Read, bufferSize: 64 * 1024, isAsync: false);
            var hash = ComputeSha256WithinLimit(stream, maximumBytes) ??
                throw new IOException("文件长度不在允许的安全范围内，已拒绝读取。");
            var canonicalPath = GetCanonicalPath(fileHandle);
            ValidateAfterRead(fileHandle, canonicalRoot, normalizedRoot, normalizedPath);
            return new SafeFileSha256(canonicalPath, hash.Sha256, hash.Length);
        }
        finally
        {
            try
            {
                ReleaseReadLock(fileHandle);
            }
            finally
            {
                stream?.Dispose();
            }
        }
    }

    internal static (string Sha256, long Length)? ComputeSha256WithinLimit(
        Stream stream,
        long maximumBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead) throw new ArgumentException("Stream must be readable.", nameof(stream));
        if (maximumBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumBytes));

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            long totalBytes = 0;
            while (true)
            {
                var remainingBytes = maximumBytes - totalBytes;
                var requestedBytes = remainingBytes >= buffer.Length
                    ? buffer.Length
                    : checked((int)remainingBytes + 1);
                var bytesRead = stream.Read(buffer, 0, requestedBytes);
                if (bytesRead == 0) break;
                if (bytesRead > maximumBytes - totalBytes) return null;

                hash.AppendData(buffer, 0, bytesRead);
                totalBytes += bytesRead;
            }

            return (Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), totalBytes);
        }
        finally
        {
            Array.Clear(buffer);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static async Task<SafeTextFile?> ReadAllTextAsync(
        string projectRoot,
        string fullPath,
        long maximumBytes,
        CancellationToken cancellationToken)
    {
        var file = await ReadAllBytesAsync(projectRoot, fullPath, maximumBytes, cancellationToken);
        if (file is null) return null;
        cancellationToken.ThrowIfCancellationRequested();
        var content = TextContentHasher.Decode(file.Content);
        cancellationToken.ThrowIfCancellationRequested();
        return new SafeTextFile(content, file.Content.LongLength, file.LastWriteTimeUtc);
    }

    public static async Task<SafeBinaryFile?> ReadAllBytesAsync(
        string projectRoot,
        string fullPath,
        long maximumBytes,
        CancellationToken cancellationToken)
    {
        var normalizedRoot = SafePathGuard.ValidateExistingDirectory(projectRoot);
        var normalizedPath = Path.GetFullPath(fullPath);
        SafePathGuard.EnsureContainedPath(normalizedRoot, normalizedPath, targetMustExist: true);

        using var rootHandle = OpenNoFollow(normalizedRoot, isDirectory: true);
        var canonicalRoot = GetCanonicalPath(rootHandle);
        using var fileHandle = OpenNoFollow(normalizedPath, isDirectory: false);
        FileStream? stream = null;
        try
        {
            ValidateOpenedFile(fileHandle, canonicalRoot);
            SafePathGuard.EnsureContainedPath(normalizedRoot, normalizedPath, targetMustExist: true);

            if (maximumBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maximumBytes));

            var initialLength = RandomAccess.GetLength(fileHandle);
            var lastWriteTimeUtc = File.GetLastWriteTimeUtc(fileHandle);
            if (initialLength > maximumBytes)
            {
                ValidateAfterRead(fileHandle, canonicalRoot, normalizedRoot, normalizedPath);
                return null;
            }

            stream = new FileStream(fileHandle, FileAccess.Read, bufferSize: 64 * 1024, isAsync: false);
            var bytes = await ReadBytesWithinLimitAsync(stream, maximumBytes, cancellationToken);
            if (bytes is null)
            {
                ValidateAfterRead(fileHandle, canonicalRoot, normalizedRoot, normalizedPath);
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            ValidateAfterRead(fileHandle, canonicalRoot, normalizedRoot, normalizedPath);
            return new SafeBinaryFile(bytes, lastWriteTimeUtc);
        }
        finally
        {
            try
            {
                ReleaseReadLock(fileHandle);
            }
            finally
            {
                if (stream is not null) await stream.DisposeAsync();
            }
        }
    }

    // The internal consumer borrows this stream only for the awaited callback. It must not
    // dispose or retain it. Validation, lock release and descriptor disposal remain owned here.
    internal static async Task WithValidatedReadStreamAsync(
        string projectRoot,
        string fullPath,
        int bufferSize,
        Func<FileStream, CancellationToken, Task> read,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferSize, 1);
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedRoot = SafePathGuard.ValidateExistingDirectory(projectRoot);
        var normalizedPath = Path.GetFullPath(fullPath);
        SafePathGuard.EnsureContainedPath(normalizedRoot, normalizedPath, targetMustExist: true);

        using var rootHandle = OpenNoFollow(normalizedRoot, isDirectory: true);
        var canonicalRoot = GetCanonicalPath(rootHandle);
        // Fingerprints previously denied both writers and deletion. Do not inherit the
        // Read|Write sharing used by other safe readers, or downgrade native async I/O.
        using var fileHandle = OpenNoFollow(
            normalizedPath, isDirectory: false, share: FileShare.Read, options: FileOptions.Asynchronous);
        FileStream? stream = null;
        try
        {
            ValidateOpenedFile(fileHandle, canonicalRoot);
            SafePathGuard.ValidateExistingDirectory(normalizedRoot);
            SafePathGuard.EnsureContainedPath(normalizedRoot, normalizedPath, targetMustExist: true);
            cancellationToken.ThrowIfCancellationRequested();
            stream = new FileStream(fileHandle, FileAccess.Read, bufferSize, isAsync: true);
            await read(stream, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            SafePathGuard.ValidateExistingDirectory(normalizedRoot);
            ValidateAfterRead(fileHandle, canonicalRoot, normalizedRoot, normalizedPath);
        }
        finally
        {
            try
            {
                ReleaseReadLock(fileHandle);
            }
            finally
            {
                if (stream is not null) await stream.DisposeAsync();
            }
        }
    }

    internal static async Task<long> CopyFileWithinLimitsAsync(
        string projectRoot,
        string fullPath,
        Stream destination,
        long maximumFileBytes,
        long maximumCopyBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite)
            throw new ArgumentException("Stream must be writable.", nameof(destination));
        if (maximumFileBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumFileBytes));
        if (maximumCopyBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(maximumCopyBytes));

        var normalizedRoot = SafePathGuard.ValidateExistingDirectory(projectRoot);
        var normalizedPath = Path.GetFullPath(fullPath);
        SafePathGuard.EnsureContainedPath(normalizedRoot, normalizedPath, targetMustExist: true);

        using var rootHandle = OpenNoFollow(normalizedRoot, isDirectory: true);
        var canonicalRoot = GetCanonicalPath(rootHandle);
        using var fileHandle = OpenNoFollow(normalizedPath, isDirectory: false);
        FileStream? stream = null;
        try
        {
            ValidateOpenedFile(fileHandle, canonicalRoot);
            SafePathGuard.EnsureContainedPath(normalizedRoot, normalizedPath, targetMustExist: true);

            var initialLength = RandomAccess.GetLength(fileHandle);
            if (initialLength > Math.Min(maximumFileBytes, maximumCopyBytes))
                throw CreateWorkspaceCopyLimitException(maximumFileBytes, maximumCopyBytes);

            stream = new FileStream(
                fileHandle,
                FileAccess.Read,
                bufferSize: 64 * 1024,
                isAsync: false);
            var copiedBytes = await CopyStreamWithinLimitsAsync(
                stream,
                destination,
                maximumFileBytes,
                maximumCopyBytes,
                cancellationToken);
            ValidateAfterRead(fileHandle, canonicalRoot, normalizedRoot, normalizedPath);
            return copiedBytes;
        }
        finally
        {
            try
            {
                ReleaseReadLock(fileHandle);
            }
            finally
            {
                if (stream is not null) await stream.DisposeAsync();
            }
        }
    }

    internal static async Task<long> CopyStreamWithinLimitsAsync(
        Stream source,
        Stream destination,
        long maximumFileBytes,
        long maximumCopyBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (!source.CanRead)
            throw new ArgumentException("Stream must be readable.", nameof(source));
        if (!destination.CanWrite)
            throw new ArgumentException("Stream must be writable.", nameof(destination));
        if (maximumFileBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumFileBytes));
        if (maximumCopyBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(maximumCopyBytes));

        var effectiveLimit = Math.Min(maximumFileBytes, maximumCopyBytes);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            long copiedBytes = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remainingBytes = effectiveLimit - copiedBytes;
                var requestedBytes = remainingBytes >= buffer.Length
                    ? buffer.Length
                    : checked((int)remainingBytes + 1);
                var bytesRead = await source.ReadAsync(
                    buffer.AsMemory(0, requestedBytes),
                    cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (bytesRead == 0) break;
                if (bytesRead > remainingBytes)
                    throw CreateWorkspaceCopyLimitException(maximumFileBytes, maximumCopyBytes);

                await destination.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                copiedBytes += bytesRead;
            }

            return copiedBytes;
        }
        finally
        {
            Array.Clear(buffer);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static IOException CreateWorkspaceCopyLimitException(
        long maximumFileBytes,
        long maximumCopyBytes) => new(
            maximumFileBytes <= maximumCopyBytes
                ? WorkspaceFileByteLimitExceededMessage
                : WorkspaceTotalByteLimitExceededMessage);
    internal static async Task<byte[]?> ReadBytesWithinLimitAsync(
        Stream stream,
        long maximumBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead) throw new ArgumentException("Stream must be readable.", nameof(stream));
        if (maximumBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));

        var initialCapacity = (int)Math.Min(maximumBytes, 64 * 1024);
        using var destination = new MemoryStream(initialCapacity);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            long totalBytes = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remainingBytes = maximumBytes - totalBytes;
                var requestedBytes = remainingBytes >= buffer.Length
                    ? buffer.Length
                    : checked((int)remainingBytes + 1);

                var bytesRead = await stream.ReadAsync(
                    buffer.AsMemory(0, requestedBytes),
                    cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (bytesRead == 0) break;
                if (bytesRead > maximumBytes - totalBytes)
                    return null;

                destination.Write(buffer, 0, bytesRead);
                totalBytes += bytesRead;
            }

            return destination.ToArray();
        }
        finally
        {
            Array.Clear(buffer);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void ValidateAfterRead(
        SafeFileHandle fileHandle,
        string canonicalRoot,
        string normalizedRoot,
        string normalizedPath)
    {
        ValidateOpenedFile(fileHandle, canonicalRoot);
        SafePathGuard.EnsureContainedPath(normalizedRoot, normalizedPath, targetMustExist: true);
    }

    private static void ValidateOpenedFile(SafeFileHandle handle, string canonicalRoot)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(handle);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            throw CreateSafeReadException(exception);
        }

        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new UnauthorizedAccessException("拒绝打开符号链接、目录连接点、reparse point 或目录。");

        var canonicalFile = GetCanonicalPath(handle);
        if (!SafePathGuard.IsContained(canonicalFile, canonicalRoot))
            throw new UnauthorizedAccessException("打开后的文件路径超出项目根目录，已拒绝读取。");
    }

    private static SafeFileHandle OpenNoFollow(
        string path, bool isDirectory, FileShare share = FileShare.ReadWrite, FileOptions options = FileOptions.None)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return OpenWindows(path, isDirectory, share, options);
            if (OperatingSystem.IsLinux()) return OpenUnix(path, isDirectory, 0x20000, 0x10000, 0x80000, 0x800);
            if (OperatingSystem.IsMacOS()) return OpenUnix(path, isDirectory, 0x100, 0x100000, 0x01000000, 0x4);
            throw new PlatformNotSupportedException("当前平台没有可用的 no-follow 文件打开实现，已拒绝读取。");
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or Win32Exception)
        {
            throw CreateSafeReadException(exception);
        }
    }

    private static SafeFileHandle OpenWindows(string path, bool isDirectory, FileShare share, FileOptions options)
    {
        var desiredAccess = isDirectory ? FileReadAttributes : GenericRead;
        var flags = FileFlagOpenReparsePoint | (isDirectory ? FileFlagBackupSemantics : FileFlagSequentialScan);
        if ((options & FileOptions.Asynchronous) != 0) flags |= FileFlagOverlapped;
        var handle = CreateFileW(
            path,
            desiredAccess,
            (uint)share,
            IntPtr.Zero,
            OpenExisting,
            flags,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new Win32Exception(error);
        }

        if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfo, out var info, (uint)Marshal.SizeOf<FileAttributeTagInformation>()))
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new Win32Exception(error);
        }

        var invalidAttributes = FileAttributeReparsePoint | (isDirectory ? 0 : FileAttributeDirectory);
        var missingDirectoryAttribute = isDirectory && (info.FileAttributes & FileAttributeDirectory) == 0;
        if ((info.FileAttributes & invalidAttributes) != 0 || missingDirectoryAttribute)
        {
            handle.Dispose();
            throw new UnauthorizedAccessException("拒绝打开符号链接、目录连接点、reparse point 或不匹配的文件类型。");
        }

        return handle;
    }

    private static SafeFileHandle OpenUnix(
        string path,
        bool isDirectory,
        int noFollow,
        int directory,
        int closeOnExec,
        int nonBlock)
    {
        var flags = noFollow | closeOnExec | (isDirectory ? directory : nonBlock);
        var descriptor = open(path, flags);
        if (descriptor < 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        var handle = new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
        try
        {
            // A FileStream over an existing handle does not acquire FileShare admission.
            // Cooperate with exclusive flock owners on this same no-follow descriptor;
            // fail closed even when the filesystem cannot support advisory locking.
            if (!isDirectory && flock(handle, UnixLockShared | UnixLockNonBlocking) != 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void ReleaseReadLock(SafeFileHandle fileHandle)
    {
        // This flock was acquired outside SafeFileHandle's own lock bookkeeping.
        // Unlock before stream disposal: descriptor aliases can otherwise retain
        // its open-file-description lock after this read exits.
        if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) &&
            flock(fileHandle, UnixLockUnlock) != 0)
            throw CreateSafeReadException(new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    private static string GetCanonicalPath(SafeFileHandle handle)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return GetCanonicalWindowsPath(handle);
            if (OperatingSystem.IsLinux()) return GetCanonicalProcPath(handle);
            if (OperatingSystem.IsMacOS()) return GetCanonicalMacPath(handle);
            throw new PlatformNotSupportedException("当前平台无法从文件句柄验证 canonical path，已拒绝读取。");
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or Win32Exception)
        {
            throw CreateSafeReadException(exception);
        }
    }

    private static string GetCanonicalWindowsPath(SafeFileHandle handle)
    {
        var capacity = 512;
        while (capacity <= 32 * 1024)
        {
            var buffer = new StringBuilder(capacity);
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (length < buffer.Capacity) return Path.GetFullPath(RemoveWindowsDevicePrefix(buffer.ToString()));
            capacity = checked((int)length + 1);
        }

        throw new IOException("canonical path 超过允许长度，已拒绝读取。");
    }

    private static string GetCanonicalProcPath(SafeFileHandle handle)
    {
        var descriptor = checked((int)handle.DangerousGetHandle());
        var link = new FileInfo($"/proc/self/fd/{descriptor}").LinkTarget;
        if (string.IsNullOrWhiteSpace(link) || link.EndsWith(" (deleted)", StringComparison.Ordinal))
            throw new IOException("无法从文件句柄获得稳定的 canonical path。");
        return Path.GetFullPath(link);
    }

    private static string GetCanonicalMacPath(SafeFileHandle handle)
    {
        var descriptor = checked((int)handle.DangerousGetHandle());
        var buffer = new byte[1024];
        if (fcntl(descriptor, FGetPath, buffer) != 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        var terminator = Array.IndexOf(buffer, (byte)0);
        if (terminator < 0) throw new IOException("canonical path 超过允许长度，已拒绝读取。");
        return Path.GetFullPath(Encoding.UTF8.GetString(buffer, 0, terminator));
    }

    private static string RemoveWindowsDevicePrefix(string path)
    {
        const string uncPrefix = @"\\?\UNC\";
        const string devicePrefix = @"\\?\";
        if (path.StartsWith(uncPrefix, StringComparison.OrdinalIgnoreCase)) return @"\\" + path[uncPrefix.Length..];
        return path.StartsWith(devicePrefix, StringComparison.OrdinalIgnoreCase) ? path[devicePrefix.Length..] : path;
    }

    private static Exception CreateSafeReadException(Exception inner) => inner switch
    {
        UnauthorizedAccessException => new UnauthorizedAccessException("无法安全打开或验证项目文件，已拒绝读取。", inner),
        _ => new IOException("无法安全打开或验证项目文件，已拒绝读取。", inner)
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInformation
    {
        public int FileAttributes;
        public uint ReparseTag;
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
        out FileAttributeTagInformation fileInformation,
        uint bufferSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle fileHandle,
        StringBuilder filePath,
        uint filePathLength,
        uint flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int open(string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int flock(SafeFileHandle descriptor, int operation);

    [DllImport("libc", SetLastError = true)]
    private static extern int fcntl(int descriptor, int command, byte[] buffer);
}

