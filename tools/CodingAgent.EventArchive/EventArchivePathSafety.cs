using System.Security.Cryptography;

namespace CodingAgent.EventArchive;

internal static class EventArchivePathSafety
{
    private const string StagingPrefix = ".coding-agent-event-archive-";
    private const string EvidenceTemporaryPrefix = ".coding-agent-event-archive-evidence-";

    public static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or
            NotSupportedException or UnauthorizedAccessException)
        {
            throw new EventArchiveReadWriteException("A configured path is invalid.", exception);
        }
    }

    public static void EnsureDistinctTrees(string sourcePath, string archivePath, string planPath)
    {
        var source = NormalizePath(sourcePath);
        var archive = NormalizePath(archivePath);
        var plan = NormalizePath(planPath);
        if (TreesOverlap(source, archive))
            throw new EventArchiveIntegrityException("The archive output must not overlap the File Job Store.");
        if (IsWithin(source, plan))
            throw new EventArchiveIntegrityException("The retention plan must not be stored inside the File Job Store.");
    }

    public static void EnsureNoReparsePoints(string path, bool includeLeaf)
    {
        var fullPath = NormalizePath(path);
        var current = includeLeaf ? fullPath : Path.GetDirectoryName(fullPath);
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new EventArchiveIntegrityException("Archive paths must not traverse symbolic links or reparse points.");
            }
            var parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, PathComparison)) break;
            current = parent;
        }
    }

    public static async Task<byte[]> ReadBoundedFileAsync(
        string path,
        int maximumBytes,
        string subject,
        CancellationToken cancellationToken)
    {
        if (maximumBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        if (string.IsNullOrWhiteSpace(subject)) throw new ArgumentException("A file description is required.", nameof(subject));
        EnsureNoReparsePoints(path, includeLeaf: true);
        var options = new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read,
            BufferSize = 64 * 1024,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        };
        try
        {
            await using var stream = new FileStream(path, options);
            if (stream.Length <= 0 || stream.Length > maximumBytes)
                throw new EventArchiveIntegrityException($"{subject} is empty or exceeds the configured byte limit.");

            using var output = new MemoryStream(checked((int)stream.Length));
            var buffer = new byte[64 * 1024];
            try
            {
                while (true)
                {
                    var read = await stream.ReadAsync(buffer, cancellationToken);
                    if (read == 0) break;
                    if (output.Length + read > maximumBytes)
                        throw new EventArchiveIntegrityException($"{subject} changed size or exceeds the configured byte limit.");
                    output.Write(buffer, 0, read);
                }
                if (output.Length <= 0)
                    throw new EventArchiveIntegrityException($"{subject} is empty.");
                return output.ToArray();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(buffer);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new EventArchiveReadWriteException($"{subject} could not be read.", exception);
        }
    }

    public static string CreateStagingDirectory(string outputPath)
    {
        var output = NormalizePath(outputPath);
        if (File.Exists(output) || Directory.Exists(output))
            throw new EventArchiveIntegrityException("The archive output already exists; archive creation never overwrites artifacts.");

        var parent = Path.GetDirectoryName(output)
            ?? throw new EventArchiveReadWriteException("The archive output has no parent directory.");
        Directory.CreateDirectory(parent);
        EnsureNoReparsePoints(parent, includeLeaf: true);
        var staging = Path.Combine(parent, $"{StagingPrefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        RestrictDirectory(staging);
        return staging;
    }

    public static async Task WriteNewFileAsync(
        string path,
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 64 * 1024,
            Options = FileOptions.WriteThrough
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var stream = new FileStream(path, options);
        await stream.WriteAsync(bytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
        stream.Flush(flushToDisk: true);
    }

    public static Task WriteDetachedFileAtomicallyAsync(
        string archivePath,
        string outputPath,
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken) =>
        WriteDetachedFileAtomicallyAsync(
            archivePath,
            outputPath,
            bytes,
            "Verification evidence",
            cancellationToken);

    public static async Task WriteDetachedFileAtomicallyAsync(
        string archivePath,
        string outputPath,
        ReadOnlyMemory<byte> bytes,
        string subject,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            throw new ArgumentException("A detached artifact description is required.", nameof(subject));
        var archive = NormalizePath(archivePath);
        var output = NormalizePath(outputPath);
        EnsureDetachedFromArchive(archive, output, subject);
        if (File.Exists(output) || Directory.Exists(output))
        {
            throw new EventArchiveIntegrityException(
                $"The {subject.ToLowerInvariant()} output already exists; generation never overwrites artifacts.");
        }

        var parent = Path.GetDirectoryName(output)
            ?? throw new EventArchiveReadWriteException($"The {subject.ToLowerInvariant()} output has no parent directory.");
        EnsureNoReparsePoints(parent, includeLeaf: true);
        Directory.CreateDirectory(parent);
        EnsureNoReparsePoints(parent, includeLeaf: true);
        var temporary = Path.Combine(parent, $"{EvidenceTemporaryPrefix}{Guid.NewGuid():N}.tmp");
        try
        {
            await WriteNewFileAsync(temporary, bytes, cancellationToken);
            EnsureNoReparsePoints(temporary, includeLeaf: true);
            if (File.Exists(output) || Directory.Exists(output))
            {
                throw new EventArchiveIntegrityException(
                    $"The {subject.ToLowerInvariant()} output appeared during publication; refusing replacement.");
            }
            File.Move(temporary, output);
        }
        finally
        {
            DeleteOwnedTemporaryFile(temporary, parent);
        }
    }

    public static void Publish(string stagingPath, string outputPath)
    {
        var staging = NormalizePath(stagingPath);
        var output = NormalizePath(outputPath);
        var parent = Path.GetDirectoryName(output)
            ?? throw new EventArchiveReadWriteException("The archive output has no parent directory.");
        if (!IsWithin(parent, staging) || !Path.GetFileName(staging).StartsWith(StagingPrefix, StringComparison.Ordinal))
            throw new EventArchiveIntegrityException("The archive staging directory is outside its owned parent.");
        if (File.Exists(output) || Directory.Exists(output))
            throw new EventArchiveIntegrityException("The archive output appeared during publication; refusing replacement.");
        Directory.Move(staging, output);
    }

    public static void DeleteOwnedStaging(string stagingPath, string outputPath)
    {
        if (string.IsNullOrWhiteSpace(stagingPath) || !Directory.Exists(stagingPath)) return;
        var staging = NormalizePath(stagingPath);
        var output = NormalizePath(outputPath);
        var parent = Path.GetDirectoryName(output);
        if (parent is null || !IsWithin(parent, staging) ||
            !Path.GetFileName(staging).StartsWith(StagingPrefix, StringComparison.Ordinal))
        {
            return;
        }
        DeleteOwnedTree(staging);
    }

    public static void EnsureDetachedFromArchive(string archivePath, string detachedPath) =>
        EnsureDetachedFromArchive(archivePath, detachedPath, "Verification evidence");

    public static void EnsureDetachedFromArchive(
        string archivePath,
        string detachedPath,
        string subject)
    {
        var archive = NormalizePath(archivePath);
        var detached = NormalizePath(detachedPath);
        if (TreesOverlap(archive, detached))
            throw new EventArchiveIntegrityException($"{subject} must be detached from the archive tree.");
    }

    public static void EnsureDistinctFiles(string firstPath, string secondPath, string message)
    {
        var first = NormalizePath(firstPath);
        var second = NormalizePath(secondPath);
        if (string.Equals(first, second, PathComparison))
            throw new EventArchiveIntegrityException(message);
    }

    public static bool IsSafeSegmentPath(string archiveRoot, string fileName, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(fileName) || Path.IsPathRooted(fileName)) return false;
        var normalizedName = fileName.Replace('/', Path.DirectorySeparatorChar);
        if (normalizedName.Split(Path.DirectorySeparatorChar).Any(part => part is "" or "." or "..")) return false;
        fullPath = NormalizePath(Path.Combine(archiveRoot, normalizedName));
        return IsWithin(NormalizePath(archiveRoot), fullPath);
    }

    public static bool IsWithin(string parentPath, string childPath)
    {
        var relative = Path.GetRelativePath(NormalizePath(parentPath), NormalizePath(childPath));
        return relative != ".." &&
               !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
               !Path.IsPathRooted(relative);
    }

    private static void DeleteOwnedTemporaryFile(string temporaryPath, string parentPath)
    {
        if (string.IsNullOrWhiteSpace(temporaryPath) || !File.Exists(temporaryPath)) return;
        var temporary = NormalizePath(temporaryPath);
        var parent = NormalizePath(parentPath);
        if (!IsWithin(parent, temporary) ||
            !Path.GetFileName(temporary).StartsWith(EvidenceTemporaryPrefix, StringComparison.Ordinal))
        {
            return;
        }
        File.Delete(temporary);
    }

    private static void DeleteOwnedTree(string directory)
    {
        foreach (var entry in Directory.GetFileSystemEntries(directory))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.Directory) != 0 &&
                (attributes & FileAttributes.ReparsePoint) == 0)
            {
                DeleteOwnedTree(entry);
                continue;
            }
            if ((attributes & FileAttributes.Directory) != 0)
                Directory.Delete(entry, recursive: false);
            else
                File.Delete(entry);
        }
        Directory.Delete(directory, recursive: false);
    }
    private static bool TreesOverlap(string first, string second) =>
        IsWithin(first, second) || IsWithin(second, first);

    private static void RestrictDirectory(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}

