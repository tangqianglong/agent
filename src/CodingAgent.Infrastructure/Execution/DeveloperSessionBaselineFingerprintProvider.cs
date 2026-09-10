using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;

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
        var root = Path.GetFullPath(workspaceRoot);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Developer parent workspace does not exist: {root}");
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new DeveloperSessionCheckpointException(
                "Developer parent workspace root cannot be a reparse point.");

        var files = EnumerateFiles(root, cancellationToken).ToList();
        if (files.Count > options.MaxWorkspaceFiles)
            throw new IOException("Developer parent workspace exceeds the file-count safety limit.");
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
            foreach (var item in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(item.FullPath);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new DeveloperSessionCheckpointException(
                        $"Developer baseline cannot include reparse-point file '{item.RelativePath}'.");

                await using var stream = new FileStream(
                    item.FullPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    buffer.Length,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                var expectedLength = stream.Length;
                if (expectedLength > options.MaxWorkspaceFileBytes)
                    throw new IOException(
                        $"Developer baseline file exceeds the per-file safety limit: {item.RelativePath}");
                var expectedLastWriteUtc = File.GetLastWriteTimeUtc(item.FullPath);
                totalBytes = checked(totalBytes + expectedLength);
                if (totalBytes > options.MaxWorkspaceBytes)
                    throw new IOException("Developer parent workspace exceeds the byte safety limit.");

                AppendUtf8(hash, item.RelativePath);
                AppendUtf8(hash, expectedLength.ToString(CultureInfo.InvariantCulture));
                long observedLength = 0;
                int read;
                while ((read = await stream.ReadAsync(
                           buffer.AsMemory(0, buffer.Length),
                           cancellationToken)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    observedLength += read;
                }
                hash.AppendData([0]);

                var finalInfo = new FileInfo(item.FullPath);
                finalInfo.Refresh();
                if (observedLength != expectedLength || finalInfo.Length != expectedLength ||
                    finalInfo.LastWriteTimeUtc != expectedLastWriteUtc)
                    throw new IOException(
                        $"Developer parent workspace changed while fingerprinting: {item.RelativePath}");
            }

            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        finally
        {
            // Erase the entire rental while we still own it, even when Return drops it or throws.
            CryptographicOperations.ZeroMemory(buffer);
            _bufferPool.Return(buffer);
        }
    }

    private static IEnumerable<WorkspaceFile> EnumerateFiles(
        string root,
        CancellationToken cancellationToken)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        var pathComparison = OperatingSystem.IsWindows()
            ? CanonicalPathComparison.OrdinalIgnoreCase
            : CanonicalPathComparison.Ordinal;

        while (stack.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var childDirectory in Directory.EnumerateDirectories(directory))
            {
                var name = Path.GetFileName(childDirectory);
                if (DeveloperSessionFilePolicy.IsIgnoredDirectory(name)) continue;
                if ((File.GetAttributes(childDirectory) & FileAttributes.ReparsePoint) != 0)
                    throw new DeveloperSessionCheckpointException(
                        $"Developer baseline cannot traverse reparse-point directory " +
                        $"'{Path.GetRelativePath(root, childDirectory)}'.");
                stack.Push(childDirectory);
            }

            foreach (var file in Directory.EnumerateFiles(directory))
            {
                var relativePath = CanonicalJsonV1.NormalizeRelativePath(
                    Path.GetRelativePath(root, file),
                    pathComparison);
                yield return new WorkspaceFile(file, relativePath);
            }
        }
    }

    private static void AppendUtf8(IncrementalHash hash, string value)
    {
        hash.AppendData(Encoding.UTF8.GetBytes(value));
        hash.AppendData([0]);
    }

    private sealed record WorkspaceFile(string FullPath, string RelativePath);
}
