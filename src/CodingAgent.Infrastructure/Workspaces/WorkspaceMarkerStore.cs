using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.Infrastructure.Workspaces;

internal sealed record WorkspaceMarker(
    int SchemaVersion,
    Guid RunId,
    Guid RunAttemptId,
    Guid WorkspaceId,
    Guid Generation,
    string CanonicalRoot,
    string SourceIdentity,
    WorkspaceIsolationKind Kind,
    string ProjectRelativePath,
    string? RepositoryIdentity,
    string? TemporaryBranch,
    string? BaseHeadSha,
    string? SourceBranch);

internal sealed record WorkspaceMarkerReadResult(WorkspaceMarker Marker, string Hash);

internal static class WorkspaceMarkerStore
{
    public const string FileName = ".coding-agent-workspace.json";
    private const int SchemaVersion = 1;
    private const int MaxMarkerBytes = 64 * 1024;

    public static WorkspaceMarker Create(WorkspaceCheckpointDefinition definition) => new(
        SchemaVersion,
        definition.RunId,
        definition.RunAttemptId,
        definition.WorkspaceId,
        definition.Generation,
        definition.CanonicalRoot,
        definition.SourceIdentity,
        definition.Kind,
        definition.ProjectRelativePath,
        definition.RepositoryIdentity,
        definition.TemporaryBranch,
        definition.BaseHeadSha,
        definition.SourceBranch);

    public static async Task<WorkspaceMarkerReadResult> WriteAtomicAsync(
        string markerRoot,
        WorkspaceMarker marker,
        CancellationToken cancellationToken)
    {
        var root = ValidateMarkerRoot(markerRoot);
        ValidateMarker(marker);
        var markerPath = Path.Combine(root, FileName);
        var expectedBytes = Serialize(marker);
        if (expectedBytes.Length > MaxMarkerBytes)
            throw new WorkspaceIntegrityException("Workspace marker exceeds the maximum allowed size.");

        if (File.Exists(markerPath))
        {
            var existing = await ReadAsync(root, cancellationToken);
            EnsureEquivalent(existing.Marker, marker);
            return existing;
        }

        var temporaryPath = Path.Combine(root, $"{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(expectedBytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            ValidateMarkerRoot(root);
            if (File.Exists(markerPath))
            {
                var existing = await ReadAsync(root, cancellationToken);
                EnsureEquivalent(existing.Marker, marker);
                return existing;
            }

            File.Move(temporaryPath, markerPath, overwrite: false);
            return new WorkspaceMarkerReadResult(marker, Hash(expectedBytes));
        }
        catch (IOException) when (File.Exists(markerPath))
        {
            var existing = await ReadAsync(root, cancellationToken);
            EnsureEquivalent(existing.Marker, marker);
            return existing;
        }
        finally
        {
            TryDeleteTemporaryFile(root, temporaryPath);
        }
    }

    public static async Task<WorkspaceMarkerReadResult> ReadAsync(
        string markerRoot,
        CancellationToken cancellationToken)
    {
        var root = ValidateMarkerRoot(markerRoot);
        var markerPath = Path.Combine(root, FileName);
        if (!File.Exists(markerPath))
            throw new WorkspaceIntegrityException("Workspace marker is missing.");
        if (SafeFileTree.IsLink(markerPath, isDirectory: false))
            throw new WorkspaceIntegrityException("Workspace marker cannot be a link or reparse point.");

        byte[] bytes;
        await using (var stream = new FileStream(
            markerPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            if (stream.Length <= 0 || stream.Length > MaxMarkerBytes)
                throw new WorkspaceIntegrityException("Workspace marker has an invalid size.");
            bytes = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(bytes, cancellationToken);
            if (stream.ReadByte() != -1)
                throw new WorkspaceIntegrityException("Workspace marker changed while it was being read.");
        }

        WorkspaceMarker marker;
        try
        {
            marker = Parse(bytes);
        }
        catch (Exception exception) when (exception is JsonException or FormatException or InvalidOperationException or
                                              OverflowException or KeyNotFoundException or ArgumentException)
        {
            throw new WorkspaceIntegrityException("Workspace marker is malformed.", exception);
        }

        ValidateMarker(marker);
        var canonicalBytes = Serialize(marker);
        if (!bytes.AsSpan().SequenceEqual(canonicalBytes))
            throw new WorkspaceIntegrityException("Workspace marker is not in the required deterministic canonical format.");
        return new WorkspaceMarkerReadResult(marker, Hash(bytes));
    }

    public static void EnsureMatches(
        WorkspaceMarkerReadResult actual,
        WorkspaceCheckpointSnapshot checkpoint)
    {
        var expected = Create(checkpoint.Definition);
        EnsureEquivalent(actual.Marker, expected);
        if (checkpoint.State is WorkspaceCheckpointState.Active or WorkspaceCheckpointState.CleanupPending)
        {
            if (string.IsNullOrWhiteSpace(checkpoint.MarkerHash) ||
                !string.Equals(actual.Hash, checkpoint.MarkerHash, StringComparison.Ordinal))
                throw new WorkspaceIntegrityException("Workspace marker hash does not match the active checkpoint.");
        }
    }

    private static string ValidateMarkerRoot(string markerRoot)
    {
        try
        {
            return SafePathGuard.ValidateExistingDirectory(markerRoot);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            throw new WorkspaceIntegrityException("Workspace marker root is missing, invalid, or traverses a link.", exception);
        }
    }

    private static byte[] Serialize(WorkspaceMarker marker)
    {
        var buffer = new ArrayBufferWriter<byte>(1024);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", marker.SchemaVersion);
            writer.WriteString("runId", marker.RunId.ToString("N"));
            writer.WriteString("runAttemptId", marker.RunAttemptId.ToString("N"));
            writer.WriteString("workspaceId", marker.WorkspaceId.ToString("N"));
            writer.WriteString("generation", marker.Generation.ToString("N"));
            writer.WriteString("canonicalRoot", marker.CanonicalRoot);
            writer.WriteString("sourceIdentity", marker.SourceIdentity);
            writer.WriteString("kind", marker.Kind == WorkspaceIsolationKind.GitWorktree ? "git-worktree" : "restricted-copy");
            writer.WriteString("projectRelativePath", marker.ProjectRelativePath);
            WriteNullableString(writer, "repositoryIdentity", marker.RepositoryIdentity);
            WriteNullableString(writer, "temporaryBranch", marker.TemporaryBranch);
            WriteNullableString(writer, "baseHeadSha", marker.BaseHeadSha);
            WriteNullableString(writer, "sourceBranch", marker.SourceBranch);
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static WorkspaceMarker Parse(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = 8
        });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("Marker root must be an object.");

        return new WorkspaceMarker(
            GetRequiredInt32(root, "schemaVersion"),
            ParseGuid(GetRequiredString(root, "runId"), "runId"),
            ParseGuid(GetRequiredString(root, "runAttemptId"), "runAttemptId"),
            ParseGuid(GetRequiredString(root, "workspaceId"), "workspaceId"),
            ParseGuid(GetRequiredString(root, "generation"), "generation"),
            GetRequiredString(root, "canonicalRoot"),
            GetRequiredString(root, "sourceIdentity"),
            ParseKind(GetRequiredString(root, "kind")),
            GetRequiredString(root, "projectRelativePath"),
            GetNullableString(root, "repositoryIdentity"),
            GetNullableString(root, "temporaryBranch"),
            GetNullableString(root, "baseHeadSha"),
            GetNullableString(root, "sourceBranch"));
    }

    private static void ValidateMarker(WorkspaceMarker marker)
    {
        if (marker.SchemaVersion != SchemaVersion)
            throw new WorkspaceIntegrityException($"Unsupported workspace marker schema version {marker.SchemaVersion}.");
        if (marker.RunId == Guid.Empty || marker.RunAttemptId == Guid.Empty ||
            marker.WorkspaceId == Guid.Empty || marker.Generation == Guid.Empty)
            throw new WorkspaceIntegrityException("Workspace marker contains an empty identity.");
        ValidateCanonicalRoot(marker.CanonicalRoot);
        ValidateHash(marker.SourceIdentity, "sourceIdentity");
        ValidateRelativePath(marker.ProjectRelativePath);
        if (marker.Kind == WorkspaceIsolationKind.GitWorktree)
        {
            ValidateHash(marker.RepositoryIdentity, "repositoryIdentity");
            ValidateNonEmpty(marker.TemporaryBranch, "temporaryBranch");
            ValidateNonEmpty(marker.BaseHeadSha, "baseHeadSha");
        }
        else if (marker.RepositoryIdentity is not null || marker.TemporaryBranch is not null ||
                 marker.BaseHeadSha is not null || marker.SourceBranch is not null)
        {
            throw new WorkspaceIntegrityException("Restricted-copy marker contains Git-only metadata.");
        }
    }

    private static void EnsureEquivalent(WorkspaceMarker actual, WorkspaceMarker expected)
    {
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (actual.SchemaVersion != expected.SchemaVersion || actual.RunId != expected.RunId ||
            actual.RunAttemptId != expected.RunAttemptId || actual.WorkspaceId != expected.WorkspaceId ||
            actual.Generation != expected.Generation || actual.Kind != expected.Kind ||
            !string.Equals(actual.CanonicalRoot, expected.CanonicalRoot, pathComparison) ||
            !string.Equals(actual.SourceIdentity, expected.SourceIdentity, StringComparison.Ordinal) ||
            !string.Equals(actual.ProjectRelativePath, expected.ProjectRelativePath, StringComparison.Ordinal) ||
            !string.Equals(actual.RepositoryIdentity, expected.RepositoryIdentity, StringComparison.Ordinal) ||
            !string.Equals(actual.TemporaryBranch, expected.TemporaryBranch, StringComparison.Ordinal) ||
            !string.Equals(actual.BaseHeadSha, expected.BaseHeadSha, StringComparison.Ordinal) ||
            !string.Equals(actual.SourceBranch, expected.SourceBranch, StringComparison.Ordinal))
            throw new WorkspaceIntegrityException("Workspace marker identity does not match the durable checkpoint.");
    }

    private static Guid ParseGuid(string value, string name) =>
        value.Length == 32 && Guid.TryParseExact(value, "N", out var parsed) && parsed != Guid.Empty
            ? parsed
            : throw new FormatException($"Marker property {name} is not a canonical GUID.");

    private static WorkspaceIsolationKind ParseKind(string value) => value switch
    {
        "restricted-copy" => WorkspaceIsolationKind.RestrictedCopy,
        "git-worktree" => WorkspaceIsolationKind.GitWorktree,
        _ => throw new FormatException("Marker kind is not supported.")
    };

    private static int GetRequiredInt32(JsonElement root, string name)
    {
        var property = root.GetProperty(name);
        return property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var value)
            ? value
            : throw new JsonException($"Marker property {name} must be an integer.");
    }

    private static string GetRequiredString(JsonElement root, string name)
    {
        var property = root.GetProperty(name);
        return property.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(property.GetString())
            ? property.GetString()!
            : throw new JsonException($"Marker property {name} must be a non-empty string.");
    }

    private static string? GetNullableString(JsonElement root, string name)
    {
        var property = root.GetProperty(name);
        if (property.ValueKind == JsonValueKind.Null) return null;
        return property.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(property.GetString())
            ? property.GetString()
            : throw new JsonException($"Marker property {name} must be null or a non-empty string.");
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null) writer.WriteNull(name);
        else writer.WriteString(name, value);
    }

    private static void ValidateHash(string? hash, string name)
    {
        if (hash is null || hash.Length != 64 || hash.Any(character => !Uri.IsHexDigit(character)) ||
            !string.Equals(hash, hash.ToLowerInvariant(), StringComparison.Ordinal))
            throw new WorkspaceIntegrityException($"Workspace marker {name} must be a lowercase SHA-256 hash.");
    }

    private static void ValidateCanonicalRoot(string canonicalRoot)
    {
        ValidateNonEmpty(canonicalRoot, "canonicalRoot");
        try
        {
            if (!Path.IsPathFullyQualified(canonicalRoot) ||
                !string.Equals(Path.GetFullPath(canonicalRoot), canonicalRoot,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new WorkspaceIntegrityException("Workspace marker canonical root is not an absolute normalized path.");
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new WorkspaceIntegrityException("Workspace marker canonical root is invalid.", exception);
        }
    }

    private static void ValidateRelativePath(string relativePath)
    {
        ValidateNonEmpty(relativePath, "projectRelativePath");
        if (Path.IsPathRooted(relativePath))
            throw new WorkspaceIntegrityException("Workspace marker project path must be relative.");
        if (relativePath == ".") return;
        var segments = relativePath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.None);
        if (segments.Any(segment => string.IsNullOrWhiteSpace(segment) || segment is "." or ".."))
            throw new WorkspaceIntegrityException("Workspace marker project path is not normalized or escapes the workspace root.");
    }

    private static void ValidateNonEmpty(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new WorkspaceIntegrityException($"Workspace marker {name} must be a non-empty string.");
    }

    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static void TryDeleteTemporaryFile(string root, string temporaryPath)
    {
        try
        {
            if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(temporaryPath)), root,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return;
            File.Delete(temporaryPath);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}



