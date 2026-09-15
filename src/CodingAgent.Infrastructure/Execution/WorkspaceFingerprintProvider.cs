using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.Infrastructure.Execution;

public sealed class WorkspaceFingerprintProvider : IWorkspaceFingerprintProvider
{
    private const int MaximumFiles = 250_000;
    private const int MaximumTreeEntries = 1_000_000;
    private const long MaximumTotalBytes = 20L * 1024 * 1024 * 1024;
    private const string FingerprintVersion = "workspace-input/v1";

    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", "bin", "obj", "TestResults", "node_modules", ".codingagent-journal"
    };

    private readonly ArrayPool<byte> _bufferPool;

    public WorkspaceFingerprintProvider() : this(ArrayPool<byte>.Shared) { }

    internal WorkspaceFingerprintProvider(ArrayPool<byte> bufferPool)
    {
        _bufferPool = bufferPool ?? throw new ArgumentNullException(nameof(bufferPool));
    }

    public async Task<string> ComputeAsync(string workspaceRoot, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        var root = Path.GetFullPath(workspaceRoot);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Workspace does not exist: {root}");
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Workspace fingerprint root cannot be a reparse point.");

        var files = new List<WorkspaceFile>();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var file in EnumerateFiles(root, cancellationToken))
            {
                if (files.Count >= MaximumFiles)
                    throw new InvalidOperationException($"Workspace contains more than {MaximumFiles:N0} fingerprinted files.");
                files.Add(file);
            }
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new InvalidOperationException("Workspace fingerprint cannot safely enumerate workspace files.", exception);
        }
        catch (IOException exception) when (exception.Message == SafeFileTree.EntryLimitExceededMessage)
        {
            throw new InvalidOperationException("Workspace fingerprint exceeds the tree-entry safety limit.");
        }
        files.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.RelativePath, right.RelativePath));

        // Normalization can map distinct filesystem names to one manifest identity.
        // Reject ambiguous input before reading payloads; unique-path v1 bytes stay unchanged.
        for (var index = 1; index < files.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (StringComparer.Ordinal.Equals(files[index - 1].RelativePath, files[index].RelativePath))
                throw new InvalidOperationException("Workspace fingerprint contains duplicate canonical file paths.");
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
                    throw new InvalidOperationException($"Workspace fingerprint cannot traverse reparse-point file '{item.RelativePath}'.");

                await SafeFileAccess.WithValidatedReadStreamAsync(
                    root, item.FullPath, buffer.Length, async (stream, token) =>
                    {
                        var expectedLength = stream.Length;
                        var expectedLastWriteUtc = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
                        totalBytes = checked(totalBytes + expectedLength);
                        if (totalBytes > MaximumTotalBytes)
                            throw new InvalidOperationException("Workspace fingerprint input exceeds the 20 GiB safety limit.");

                        AppendUtf8(hash, item.RelativePath);
                        AppendUtf8(hash, expectedLength.ToString(CultureInfo.InvariantCulture));
                        var observedLength = await AppendFileContentAsync(
                            stream, hash, buffer, expectedLength, item.RelativePath, token);
                        hash.AppendData([0]);
                        var finalInfo = new FileInfo(item.FullPath);
                        finalInfo.Refresh();
                        if (observedLength != expectedLength ||
                            finalInfo.Length != expectedLength ||
                            finalInfo.LastWriteTimeUtc != expectedLastWriteUtc ||
                            File.GetLastWriteTimeUtc(stream.SafeFileHandle) != expectedLastWriteUtc)
                            throw new IOException($"Workspace file changed while fingerprinting: {item.RelativePath}");
                    }, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            SafePathGuard.ValidateExistingDirectory(root);
            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new InvalidOperationException("Workspace fingerprint cannot safely read workspace files.", exception);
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
            // A positive one-byte probe detects growth without draining an expanding file.
            // Branch before adding one so even the private helper's long.MaxValue case is safe.
            var requested = remaining >= buffer.Length ? buffer.Length : (int)remaining + 1;
            var read = await stream.ReadAsync(buffer.AsMemory(0, requested), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (read == 0) return observedLength;
            if (read > remaining)
                throw new IOException($"Workspace file changed while fingerprinting: {relativePath}");

            hash.AppendData(buffer, 0, read);
            observedLength += read;
        }
    }

    private static IEnumerable<WorkspaceFile> EnumerateFiles(string root, CancellationToken cancellationToken)
    {
        var pathComparison = OperatingSystem.IsWindows()
            ? CanonicalPathComparison.OrdinalIgnoreCase
            : CanonicalPathComparison.Ordinal;

        // Validate ancestors and reject links before exclusions, rather than fingerprinting
        // an apparently ordinary tree whose ignored directory can alias another location.
        foreach (var file in SafeFileTree.EnumerateFiles(
                     root,
                     ExcludedDirectories,
                     MaximumTreeEntries,
                     cancellationToken,
                     rejectLinks: true))
        {
            var relativePath = CanonicalJsonV1.NormalizeRelativePath(Path.GetRelativePath(root, file), pathComparison);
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
