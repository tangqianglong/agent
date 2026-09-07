using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
namespace CodingAgent.Application.ActionJournal;

/// <summary>
/// Computes a fail-closed content-tree identity from the exact files deployed beside the entry
/// assembly. Production images mount this tree read-only; the identity is recomputed from bytes at
/// process startup rather than accepted from an environment variable or mutable release tag.
/// </summary>
public static class AgentWriterArtifactIdentityCalculator
{
    private const int MaximumFiles = 16_384;
    private const long MaximumTotalBytes = 4L * 1024 * 1024 * 1024;
    private const int MaximumRelativePathUtf8Bytes = 4_096;
    private static readonly byte[] ProtocolHeader =
        Encoding.ASCII.GetBytes("coding-agent-writer-artifact/v1");
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static AgentWriterArtifactIdentity Compute(string artifactRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactRoot);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(artifactRoot));
        EnsureRegularDirectory(root);

        var files = EnumerateFilesFailClosed(root);
        if (files.Count == 0)
            throw new InvalidOperationException("Writer artifact root does not contain any regular files.");

        using var contentTree = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendBytes(contentTree, ProtocolHeader);
        long totalBytes = 0;
        foreach (var file in files)
        {
            var relativePathBytes = StrictUtf8.GetBytes(file.RelativePath);
            if (relativePathBytes.Length is 0 or > MaximumRelativePathUtf8Bytes)
                throw new InvalidOperationException("Writer artifact contains an invalid relative path.");

            var before = CaptureFile(file.FullPath, file.RelativePath);
            EnsureSameFileSnapshot(file, before);

            totalBytes = checked(totalBytes + before.Length);
            if (totalBytes > MaximumTotalBytes)
                throw new InvalidOperationException("Writer artifact exceeds the maximum content size.");

            byte[] fileHash;
            using (var stream = new FileStream(
                       file.FullPath,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.Read,
                       128 * 1024,
                       FileOptions.SequentialScan))
            {
                fileHash = SHA256.HashData(stream);
            }

            var after = CaptureFile(file.FullPath, file.RelativePath);
            EnsureSameFileSnapshot(before, after);

            AppendBytes(contentTree, relativePathBytes);
            AppendInt64(contentTree, before.Length);
            AppendBytes(contentTree, fileHash);
        }

        EnsureSameTreeSnapshot(files, EnumerateFilesFailClosed(root));
        AppendInt32(contentTree, files.Count);
        AppendInt64(contentTree, totalBytes);
        return new AgentWriterArtifactIdentity(
            AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion,
            Convert.ToHexString(contentTree.GetHashAndReset()).ToLowerInvariant());
    }

    private static List<ArtifactFile> EnumerateFilesFailClosed(string root)
    {
        var files = new List<ArtifactFile>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            EnsureRegularDirectory(directory);
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("Writer artifact tree must not contain symbolic links or reparse points.");

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push(entry);
                    continue;
                }

                if ((attributes & FileAttributes.Device) != 0)
                    throw new InvalidOperationException("Writer artifact tree must contain only regular files.");

                var platformRelativePath = Path.GetRelativePath(root, entry);
                if (!OperatingSystem.IsWindows() && platformRelativePath.Contains('\\', StringComparison.Ordinal))
                    throw new InvalidOperationException("Writer artifact contains a non-canonical path separator.");

                var relativePath = platformRelativePath.Replace('\\', '/');
                if (Path.IsPathRooted(relativePath) ||
                    relativePath.Equals("..", StringComparison.Ordinal) ||
                    relativePath.StartsWith("../", StringComparison.Ordinal) ||
                    relativePath.Contains('\n', StringComparison.Ordinal) ||
                    relativePath.Contains('\r', StringComparison.Ordinal) ||
                    relativePath.Contains('\0', StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Writer artifact contains an unsafe relative path.");
                }

                files.Add(CaptureFile(entry, relativePath));
                if (files.Count > MaximumFiles)
                    throw new InvalidOperationException("Writer artifact contains too many files.");
            }
        }

        files.Sort(static (left, right) =>
            StringComparer.Ordinal.Compare(left.RelativePath, right.RelativePath));
        for (var index = 1; index < files.Count; index++)
        {
            if (string.Equals(
                    files[index - 1].RelativePath,
                    files[index].RelativePath,
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Writer artifact contains duplicate canonical paths.");
            }
        }

        return files;
    }

    private static void EnsureRegularDirectory(string path)
    {
        var directory = new DirectoryInfo(path);
        directory.Refresh();
        if (!directory.Exists)
            throw new InvalidOperationException("Writer artifact root does not exist.");
        if (directory.LinkTarget is not null ||
            (directory.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("Writer artifact tree must not contain symbolic links or reparse points.");
        }
    }

    private static ArtifactFile CaptureFile(string fullPath, string relativePath)
    {
        var file = new FileInfo(fullPath);
        file.Refresh();
        if (!file.Exists || file.LinkTarget is not null ||
            (file.Attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
        {
            throw new InvalidOperationException("Writer artifact contains a missing, linked, or non-regular file.");
        }

        return new ArtifactFile(fullPath, relativePath, file.Length, file.LastWriteTimeUtc);
    }

    private static void EnsureSameTreeSnapshot(
        IReadOnlyList<ArtifactFile> before,
        IReadOnlyList<ArtifactFile> after)
    {
        if (before.Count != after.Count)
            throw new InvalidOperationException("Writer artifact changed while its identity was computed.");

        for (var index = 0; index < before.Count; index++)
            EnsureSameFileSnapshot(before[index], after[index]);
    }

    private static void EnsureSameFileSnapshot(ArtifactFile before, ArtifactFile after)
    {
        if (!string.Equals(before.FullPath, after.FullPath, StringComparison.Ordinal) ||
            !string.Equals(before.RelativePath, after.RelativePath, StringComparison.Ordinal) ||
            before.Length != after.Length ||
            before.LastWriteTimeUtc != after.LastWriteTimeUtc)
        {
            throw new InvalidOperationException("Writer artifact changed while its identity was computed.");
        }
    }

    private static void AppendBytes(IncrementalHash hash, ReadOnlySpan<byte> value)
    {
        AppendInt32(hash, value.Length);
        hash.AppendData(value);
    }

    private static void AppendInt32(IncrementalHash hash, int value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        hash.AppendData(bytes);
    }

    private static void AppendInt64(IncrementalHash hash, long value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        hash.AppendData(bytes);
    }

    private sealed record ArtifactFile(
        string FullPath,
        string RelativePath,
        long Length,
        DateTime LastWriteTimeUtc);
}
