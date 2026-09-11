using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.Infrastructure.Integration;

/// <summary>
/// Computes the deterministic patch-set identity and semantic affected-path tree hashes used by
/// the durable source-integration journal. Text is hashed after BOM-aware decoding so the evidence
/// matches <see cref="PatchApplier"/> and <see cref="ProjectIndexer"/> semantics.
/// </summary>
public sealed class SourceIntegrationFingerprintProvider(
    IProjectPathValidator pathValidator,
    AgentOptions options) : ISourceIntegrationFingerprintProvider
{
    private const string PatchSetVersion = "source-patch-set/v1";
    private const string TreeVersion = "source-affected-tree/v1";
    private const int MaximumAffectedPaths = 10_000;
    private const int EncodingChunkCharacters = 1024;
    private const int EncodingScratchBytes = 4096;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    public SourceIntegrationFingerprint Create(IReadOnlyList<CodePatch> patches)
    {
        ArgumentNullException.ThrowIfNull(patches);
        if (patches.Count == 0)
            throw new ArgumentException("Source integration requires at least one patch.", nameof(patches));

        var paths = new Dictionary<string, SimulatedPath>(StringComparer.OrdinalIgnoreCase);
        using var patchHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(patchHash, PatchSetVersion);
        Append(patchHash, patches.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));

        for (var patchIndex = 0; patchIndex < patches.Count; patchIndex++)
        {
            var patch = patches[patchIndex] ?? throw new ArgumentException("Patch set contains a null patch.", nameof(patches));
            if (patch.Changes.Count == 0)
                throw new ArgumentException($"Patch {patchIndex} has no file changes.", nameof(patches));

            Append(patchHash, patchIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Append(patchHash, patch.WorkItemId);
            Append(patchHash, patch.BaseCommitSha);
            Append(patchHash, patch.Changes.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));

            for (var changeIndex = 0; changeIndex < patch.Changes.Count; changeIndex++)
            {
                var change = patch.Changes[changeIndex] ??
                    throw new ArgumentException($"Patch {patchIndex} contains a null file change.", nameof(patches));
                var relativePath = NormalizeRelativePath(change.FilePath);
                var canonicalPath = relativePath.ToLowerInvariant();

                Append(patchHash, changeIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Append(patchHash, canonicalPath);
                Append(patchHash, ((int)change.Operation).ToString(System.Globalization.CultureInfo.InvariantCulture));
                Append(patchHash, change.OriginalContentHash?.ToLowerInvariant());
                Append(patchHash, change.OriginalContent);
                Append(patchHash, change.NewContent);

                if (!paths.TryGetValue(canonicalPath, out var state))
                {
                    if (paths.Count >= MaximumAffectedPaths)
                        throw new InvalidOperationException($"Patch set affects more than {MaximumAffectedPaths:N0} paths.");

                    state = CreateInitialState(relativePath, change);
                    paths.Add(canonicalPath, state);
                }

                Apply(state, change, relativePath);
            }
        }

        var ordered = paths.Values
            .OrderBy(item => item.CanonicalPath, StringComparer.Ordinal)
            .ToArray();
        return new SourceIntegrationFingerprint
        {
            PatchSetHash = GetHash(patchHash),
            PreTreeHash = ComputeTreeHash(ordered.Select(item =>
                new TreeEntry(item.CanonicalPath, item.PreExists, item.PreContentHash))),
            PostTreeHash = ComputeTreeHash(ordered.Select(item =>
                new TreeEntry(item.CanonicalPath, item.CurrentExists, item.CurrentContentHash))),
            AffectedPaths = ordered.Select(item => item.RelativePath).ToArray()
        };
    }

    public async Task<string> ObserveTreeHashAsync(
        string projectPath,
        IReadOnlyList<string> affectedPaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        ArgumentNullException.ThrowIfNull(affectedPaths);
        if (affectedPaths.Count == 0)
            throw new ArgumentException("Affected path set cannot be empty.", nameof(affectedPaths));
        if (affectedPaths.Count > MaximumAffectedPaths)
            throw new ArgumentOutOfRangeException(nameof(affectedPaths));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<TreeEntry>(affectedPaths.Count);
        foreach (var rawPath in affectedPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = NormalizeRelativePath(rawPath);
            var canonicalPath = relativePath.ToLowerInvariant();
            if (!seen.Add(canonicalPath))
                throw new ArgumentException($"Affected path set contains a duplicate path: {relativePath}", nameof(affectedPaths));

            var fullPath = pathValidator.ResolveContainedPath(projectPath, relativePath);
            if (Directory.Exists(fullPath))
                throw new IOException($"Affected source path is a directory, not a file: {relativePath}");

            if (!File.Exists(fullPath))
            {
                entries.Add(new TreeEntry(canonicalPath, false, null));
                continue;
            }

            var safeFile = await SafeFileAccess.ReadAllTextAsync(
                projectPath,
                fullPath,
                Math.Max(1, options.MaxIndexFileBytes),
                cancellationToken);
            if (safeFile is null)
                throw new IOException($"Affected source file exceeds the safe fingerprint limit: {relativePath}");

            entries.Add(new TreeEntry(canonicalPath, true, TextContentHasher.Compute(safeFile.Content).ToLowerInvariant()));
        }

        return ComputeTreeHash(entries.OrderBy(item => item.CanonicalPath, StringComparer.Ordinal));
    }

    private static SimulatedPath CreateInitialState(string relativePath, FilePatch change)
    {
        return change.Operation switch
        {
            PatchOperation.Create => new SimulatedPath(relativePath, relativePath.ToLowerInvariant(), false, null),
            PatchOperation.Update or PatchOperation.Delete => new SimulatedPath(
                relativePath,
                relativePath.ToLowerInvariant(),
                true,
                ValidateOriginalContent(change, relativePath)),
            _ => throw new ArgumentOutOfRangeException(nameof(change.Operation), change.Operation, "Unknown patch operation.")
        };
    }

    private static void Apply(SimulatedPath state, FilePatch change, string relativePath)
    {
        switch (change.Operation)
        {
            case PatchOperation.Create:
                if (state.CurrentExists)
                    throw new InvalidOperationException($"Create operation targets an existing simulated path: {relativePath}");
                if (change.OriginalContent is not null || change.OriginalContentHash is not null)
                    throw new InvalidOperationException($"Create operation carries original content: {relativePath}");
                if (change.NewContent is null)
                    throw new InvalidOperationException($"Create operation is missing NewContent: {relativePath}");
                state.CurrentExists = true;
                state.CurrentContentHash = HashText(change.NewContent);
                break;

            case PatchOperation.Update:
                EnsureExpectedCurrent(state, change, relativePath);
                if (change.NewContent is null)
                    throw new InvalidOperationException($"Update operation is missing NewContent: {relativePath}");
                state.CurrentContentHash = HashText(change.NewContent);
                break;

            case PatchOperation.Delete:
                EnsureExpectedCurrent(state, change, relativePath);
                if (change.NewContent is not null)
                    throw new InvalidOperationException($"Delete operation carries NewContent: {relativePath}");
                state.CurrentExists = false;
                state.CurrentContentHash = null;
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(change.Operation), change.Operation, "Unknown patch operation.");
        }
    }

    private static void EnsureExpectedCurrent(SimulatedPath state, FilePatch change, string relativePath)
    {
        if (!state.CurrentExists)
            throw new InvalidOperationException($"Patch operation targets an absent simulated path: {relativePath}");
        var expected = ValidateOriginalContent(change, relativePath);
        if (!string.Equals(expected, state.CurrentContentHash, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Sequential patches disagree about the original content of {relativePath}. " +
                $"Expected={state.CurrentContentHash}, Supplied={expected}");
        }
    }

    private static string ValidateOriginalContent(FilePatch change, string relativePath)
    {
        if (change.OriginalContent is null || string.IsNullOrWhiteSpace(change.OriginalContentHash))
            throw new InvalidOperationException($"Update/delete operation lacks original content evidence: {relativePath}");
        var actual = HashText(change.OriginalContent);
        if (!string.Equals(actual, change.OriginalContentHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Original content hash does not match payload for {relativePath}. " +
                $"Expected={change.OriginalContentHash}, Actual={actual}");
        }
        return actual;
    }

    private static string NormalizeRelativePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (Path.IsPathRooted(path))
            throw new UnauthorizedAccessException("Source integration paths must be relative.");
        var normalized = path.Replace('\\', '/').TrimStart('/');
        if (normalized.Length == 0 || normalized.Length > 1024)
            throw new UnauthorizedAccessException("Source integration path is empty or too long.");
        var segments = normalized.Split('/', StringSplitOptions.None);
        if (segments.Any(segment => segment.Length == 0 || segment is "." or ".."))
            throw new UnauthorizedAccessException($"Source integration path contains an unsafe segment: {path}");
        return normalized;
    }

    private static string HashText(string content) => TextContentHasher.Compute(content).ToLowerInvariant();

    private static string ComputeTreeHash(IEnumerable<TreeEntry> entries)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, TreeVersion);
        foreach (var entry in entries)
        {
            Append(hash, entry.CanonicalPath);
            Append(hash, entry.Exists ? "file" : "absent");
            Append(hash, entry.ContentHash);
        }
        return GetHash(hash);
    }

    private static void Append(IncrementalHash hash, string? value)
    {
        if (value is null)
        {
            hash.AppendData([0]);
            return;
        }

        Span<byte> scratch = stackalloc byte[EncodingScratchBytes];
        try
        {
            // Validate the entire field before admitting its header. Replacement fallback
            // would give malformed UTF-16 the identity of valid U+FFFD text. Keep the v1
            // null marker + UTF-8 byte length + payload framing identical for valid input.
            var byteCount = StrictUtf8.GetByteCount(value);
            hash.AppendData([1]);
            Span<byte> length = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, byteCount);
            hash.AppendData(length);

            if (value.Length <= EncodingChunkCharacters)
            {
                var written = StrictUtf8.GetBytes(value.AsSpan(), scratch);
                hash.AppendData(scratch[..written]);
                return;
            }

            // A per-field encoder carries a high surrogate across chunk boundaries;
            // do not independently encode slices or allocate a whole-field byte array.
            var encoder = StrictUtf8.GetEncoder();
            var remaining = value.AsSpan();
            while (!remaining.IsEmpty)
            {
                var count = Math.Min(EncodingChunkCharacters, remaining.Length);
                var written = encoder.GetBytes(remaining[..count], scratch, flush: count == remaining.Length);
                hash.AppendData(scratch[..written]);
                remaining = remaining[count..];
            }
        }
        catch (EncoderFallbackException)
        {
            // Fallback exceptions may contain source characters. Keep the existing
            // text-hashing rejection contract without retaining the unsafe exception.
            throw new InvalidDataException(TextContentHasher.InvalidUnicodeMessage);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(scratch);
        }
    }

    private static string GetHash(IncrementalHash hash) =>
        Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();

    private sealed class SimulatedPath(string relativePath, string canonicalPath, bool exists, string? contentHash)
    {
        public string RelativePath { get; } = relativePath;
        public string CanonicalPath { get; } = canonicalPath;
        public bool PreExists { get; } = exists;
        public string? PreContentHash { get; } = contentHash;
        public bool CurrentExists { get; set; } = exists;
        public string? CurrentContentHash { get; set; } = contentHash;
    }

    private sealed record TreeEntry(string CanonicalPath, bool Exists, string? ContentHash);
}
