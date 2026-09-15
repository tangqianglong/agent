using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.Infrastructure.Execution;

internal static class DeveloperSessionFilePolicy
{
    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", "bin", "obj", "node_modules", "TestResults", ".agent-workspaces"
    };

    public static IReadOnlySet<string> IgnoredDirectoryNames => IgnoredDirectories;

    public static bool IsIgnoredDirectory(string name) => IgnoredDirectories.Contains(name);
}

/// <summary>
/// Computes a content-addressed manifest of exactly the files eligible for a Developer session copy.
/// It rejects links/reparse points and detects files that change while being read.
/// </summary>
public sealed class DeveloperSessionBaselineFingerprintProvider(AgentOptions options)
    : IDeveloperSessionBaselineFingerprintProvider
{
    private const string FingerprintVersion = "developer-session-baseline/v1";

    private readonly ArrayPool<byte> _bufferPool = ArrayPool<byte>.Shared;

    internal DeveloperSessionBaselineFingerprintProvider(AgentOptions options, ArrayPool<byte> bufferPool)
        : this(options)
    {
        _bufferPool = bufferPool ?? throw new ArgumentNullException(nameof(bufferPool));
    }

    public short SchemaVersion => 1;

    public async Task<string> ComputeAsync(string workspaceRoot, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        var maximumFiles = options.MaxWorkspaceFiles;
        var maximumEntries = options.MaxWorkspaceTreeEntries;
        var maximumFileBytes = options.MaxWorkspaceFileBytes;
        var maximumBytes = options.MaxWorkspaceBytes;
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumFiles, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumEntries, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumFileBytes, 1L);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumBytes, 1L);
        var root = Path.GetFullPath(workspaceRoot);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Developer parent workspace does not exist: {root}");
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new DeveloperSessionCheckpointException(
                "Developer parent workspace root cannot be a reparse point.");

        // Bound traversal and manifest admission before renting a payload buffer. Empty and
        // ignored-directory entries consume the tree budget even when they add no manifest files.
        List<WorkspaceFile> files = [];
        try
        {
            foreach (var file in EnumerateFiles(root, maximumEntries, cancellationToken))
            {
                if (files.Count >= maximumFiles)
                    throw new IOException("Developer parent workspace exceeds the file-count safety limit.");
                files.Add(file);
            }
        }
        catch (IOException exception) when (exception.Message == SafeFileTree.EntryLimitExceededMessage)
        {
            throw new IOException("Developer parent workspace exceeds the tree-entry safety limit.");
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new DeveloperSessionCheckpointException(
                "Developer baseline cannot safely enumerate workspace files.", exception);
        }
        files.Sort(static (left, right) =>
            StringComparer.Ordinal.Compare(left.RelativePath, right.RelativePath));

        // Normalization can map distinct filesystem names to one manifest identity.
        // Reject ambiguous input before reading payloads; unique-path v1 bytes stay unchanged.
        for (var index = 1; index < files.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (StringComparer.Ordinal.Equals(files[index - 1].RelativePath, files[index].RelativePath))
                throw new DeveloperSessionCheckpointException("Developer baseline contains duplicate canonical file paths.");
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendUtf8(hash, FingerprintVersion);
        long totalBytes = 0;
        var buffer = _bufferPool.Rent(128 * 1024);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            SafePathGuard.ValidateExistingDirectory(root);
            foreach (var item in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(item.FullPath);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new DeveloperSessionCheckpointException(
                        $"Developer baseline cannot include reparse-point file '{item.RelativePath}'.");

                await SafeFileAccess.WithValidatedReadStreamAsync(
                    root, item.FullPath, buffer.Length, async (stream, token) =>
                    {
                        var expectedLength = stream.Length;
                        if (expectedLength > maximumFileBytes)
                            throw new IOException(
                                $"Developer baseline file exceeds the per-file safety limit: {item.RelativePath}");
                        var expectedLastWriteUtc = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
                        totalBytes = checked(totalBytes + expectedLength);
                        if (totalBytes > maximumBytes)
                            throw new IOException("Developer parent workspace exceeds the byte safety limit.");

                        AppendUtf8(hash, item.RelativePath);
                        AppendUtf8(hash, expectedLength.ToString(CultureInfo.InvariantCulture));
                        var observedLength = await AppendFileContentAsync(
                            stream, hash, buffer, expectedLength, item.RelativePath, token);
                        hash.AppendData([0]);

                        var finalInfo = new FileInfo(item.FullPath);
                        finalInfo.Refresh();
                        if (observedLength != expectedLength || finalInfo.Length != expectedLength ||
                            finalInfo.LastWriteTimeUtc != expectedLastWriteUtc ||
                            File.GetLastWriteTimeUtc(stream.SafeFileHandle) != expectedLastWriteUtc)
                            throw new IOException(
                                $"Developer parent workspace changed while fingerprinting: {item.RelativePath}");
                    }, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            SafePathGuard.ValidateExistingDirectory(root);
            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        catch (UnauthorizedAccessException)
        {
            throw new DeveloperSessionCheckpointException("Developer baseline cannot safely read workspace files.");
        }
        finally
        {
            // Erase the entire rental while we still own it, even when Return drops it or throws.
            CryptographicOperations.ZeroMemory(buffer);
            _bufferPool.Return(buffer);
        }
    }

    private static async Task<long> AppendFileContentAsync(
        Stream stream,
        IncrementalHash hash,
        byte[] buffer,
        long expectedLength,
        string relativePath,
        CancellationToken cancellationToken)
    {
        long observedLength = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = expectedLength - observedLength;
            // Keep a positive one-byte EOF/growth probe; never drain a growing file.
            var requested = remaining >= buffer.Length ? buffer.Length : checked((int)remaining + 1);
            var read = await stream.ReadAsync(buffer.AsMemory(0, requested), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (read == 0) return observedLength;
            if (read > remaining)
                throw new IOException($"Developer parent workspace changed while fingerprinting: {relativePath}");
            hash.AppendData(buffer, 0, read);
            observedLength += read;
        }
    }

    private static IEnumerable<WorkspaceFile> EnumerateFiles(
        string root,
        int maximumEntries,
        CancellationToken cancellationToken)
    {
        var pathComparison = OperatingSystem.IsWindows()
            ? CanonicalPathComparison.OrdinalIgnoreCase
            : CanonicalPathComparison.Ordinal;

        foreach (var file in SafeFileTree.EnumerateFiles(
                     root,
                     DeveloperSessionFilePolicy.IgnoredDirectoryNames,
                     maximumEntries,
                     cancellationToken,
                     rejectLinks: true))
        {
            var relativePath = CanonicalJsonV1.NormalizeRelativePath(
                Path.GetRelativePath(root, file),
                pathComparison);
            yield return new WorkspaceFile(file, relativePath);
        }
    }

    private static void AppendUtf8(IncrementalHash hash, string value)
    {
        hash.AppendData(Encoding.UTF8.GetBytes(value));
        hash.AppendData([0]);
    }

    private sealed record WorkspaceFile(string FullPath, string RelativePath);
}
