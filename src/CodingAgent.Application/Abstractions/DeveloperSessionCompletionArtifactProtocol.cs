using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using CodingAgent.Application.Utilities;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;

namespace CodingAgent.Application.Abstractions;

/// <summary>Versioned canonical encoding and validation for persisted Developer completion results.</summary>
public static class DeveloperSessionCompletionArtifactProtocol
{
    public const short LegacyNormalizedSchemaVersion = 1;
    public const short CurrentSchemaVersion = 2;
    public const int MaximumPatchPayloadCharacters = 2_000_000;
    public const int MaximumFilePathCharacters = 1_024;

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private static readonly JavaScriptEncoder LosslessEncoder = JavaScriptEncoder.Create(UnicodeRanges.All);
    private static readonly JsonSerializerOptions DeserializeOptions = CreateDeserializeOptions();
    private static readonly JsonSerializerOptions LosslessSerializeOptions = CreateLosslessSerializeOptions();

    public static DeveloperSessionCompletionArtifact Create(CodePatch patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        ValidatePatch(patch);

        string payload;
        try
        {
            payload = SerializeCanonical(patch, CurrentSchemaVersion);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Developer completion patch cannot be encoded as canonical JSON.",
                exception);
        }

        if (payload.Length > MaximumPatchPayloadCharacters)
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                $"Developer completion patch payload exceeds {MaximumPatchPayloadCharacters} characters.");
        return new DeveloperSessionCompletionArtifact
        {
            SchemaVersion = CurrentSchemaVersion,
            PatchPayload = payload,
            PatchHash = ComputeSha256(payload)
        };
    }

    public static CodePatch Deserialize(DeveloperSessionCompletionArtifact artifact)
    {
        ValidateEnvelope(artifact);
        CodePatch patch;
        try
        {
            patch = JsonSerializer.Deserialize<CodePatch>(artifact.PatchPayload, DeserializeOptions) ??
                throw new JsonException("Developer completion patch payload is null.");
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Developer completion patch payload is not valid canonical CodePatch JSON.",
                exception);
        }

        string canonical;
        try
        {
            canonical = SerializeCanonical(patch, artifact.SchemaVersion);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Developer completion patch payload cannot be canonicalized.",
                exception);
        }
        if (!string.Equals(canonical, artifact.PatchPayload, StringComparison.Ordinal))
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Developer completion patch payload is not in the required canonical form.");

        ValidatePatch(patch);
        return patch;
    }

    public static void Validate(DeveloperSessionCompletionArtifact artifact) =>
        _ = Deserialize(artifact);

    public static string ComputeSha256(string payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return Utf8ContentHash.ComputeSha256(payload);
    }

    private static void ValidateEnvelope(DeveloperSessionCompletionArtifact artifact)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        if (artifact.SchemaVersion is not LegacyNormalizedSchemaVersion and not CurrentSchemaVersion)
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                $"Unsupported Developer completion artifact schema version {artifact.SchemaVersion}.");
        if (string.IsNullOrWhiteSpace(artifact.PatchPayload) ||
            artifact.PatchPayload.Length > MaximumPatchPayloadCharacters)
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Developer completion patch payload is empty or exceeds the durable size limit.");
        ValidateHash(artifact.PatchHash);
        if (!string.Equals(ComputeSha256(artifact.PatchPayload), artifact.PatchHash, StringComparison.Ordinal))
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Developer completion patch hash does not match its payload.");
    }

    private static void ValidatePatch(CodePatch patch)
    {
        if (string.IsNullOrWhiteSpace(patch.WorkItemId))
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Developer completion patch requires a non-empty work-item identity.");
        if (string.IsNullOrWhiteSpace(patch.AuthorRole))
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Developer completion patch requires a non-empty author role.");
        if (patch.Summary is null)
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Developer completion patch summary cannot be null.");
        if (patch.Changes is null || patch.SuggestedCommands is null)
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Developer completion patch contains null collection state.");
        if (patch.SuggestedCommands.Any(command => command is null))
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Developer completion patch contains a null suggested command.");

        ValidateWellFormedText(patch.WorkItemId, "work-item identity");
        ValidateWellFormedText(patch.AuthorRole, "author role");
        ValidateWellFormedText(patch.Summary, "summary");
        if (patch.BaseCommitSha is not null)
            ValidateWellFormedText(patch.BaseCommitSha, "base-commit identity");
        for (var index = 0; index < patch.SuggestedCommands.Count; index++)
            ValidateWellFormedText(patch.SuggestedCommands[index], $"suggested command at index {index}");

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < patch.Changes.Count; index++)
        {
            var change = patch.Changes[index] ??
                throw new DeveloperSessionCompletionArtifactIntegrityException(
                    $"Developer completion patch contains a null file change at index {index}.");
            ValidateFilePatch(change, index, seenPaths);
        }
    }

    private static void ValidateFilePatch(
        FilePatch change,
        int index,
        HashSet<string> seenPaths)
    {
        var path = change.FilePath;
        if (string.IsNullOrWhiteSpace(path) ||
            path.Length > MaximumFilePathCharacters ||
            !string.Equals(path, path.Trim(), StringComparison.Ordinal) ||
            path.Any(char.IsControl))
        {
            throw InvalidPath(index);
        }

        string canonicalPath;
        try
        {
            canonicalPath = CanonicalJsonV1.NormalizeRelativePath(
                path,
                CanonicalPathComparison.Ordinal);
        }
        catch (ArgumentException exception)
        {
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                $"Developer completion patch contains an invalid relative file path at change index {index}.",
                exception);
        }

        if (canonicalPath == "." ||
            !string.Equals(canonicalPath, path, StringComparison.Ordinal) ||
            path.Split('/').Any(segment =>
                segment.Length == 0 ||
                segment.Contains(':') ||
                !string.Equals(segment, segment.Trim(), StringComparison.Ordinal)))
        {
            throw InvalidPath(index);
        }
        if (!seenPaths.Add(canonicalPath))
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                $"Developer completion patch contains a case-insensitive duplicate file path at change index {index}.");
        if (!Enum.IsDefined(change.Operation))
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                $"Developer completion patch contains an unsupported file operation at change index {index}.");
        if (change.UnifiedDiff is null || change.Reason is null)
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                $"Developer completion patch contains null file metadata at change index {index}.");

        if (change.OriginalContent is not null)
            ValidateWellFormedText(change.OriginalContent, $"original content at change index {index}");
        if (change.NewContent is not null)
            ValidateWellFormedText(change.NewContent, $"new content at change index {index}");
        ValidateWellFormedText(change.UnifiedDiff, $"unified diff at change index {index}");
        ValidateWellFormedText(change.Reason, $"reason at change index {index}");

        switch (change.Operation)
        {
            case PatchOperation.Create:
                if (change.OriginalContentHash is not null ||
                    change.OriginalContent is not null ||
                    change.NewContent is null)
                {
                    throw InvalidFileState(index, PatchOperation.Create);
                }
                break;

            case PatchOperation.Update:
                if (change.OriginalContent is null ||
                    change.NewContent is null ||
                    string.Equals(change.OriginalContent, change.NewContent, StringComparison.Ordinal))
                {
                    throw InvalidFileState(index, PatchOperation.Update);
                }
                ValidateOriginalContentHash(change.OriginalContentHash, change.OriginalContent, index);
                break;

            case PatchOperation.Delete:
                if (change.OriginalContent is null || change.NewContent is not null)
                    throw InvalidFileState(index, PatchOperation.Delete);
                ValidateOriginalContentHash(change.OriginalContentHash, change.OriginalContent, index);
                break;
        }
    }

    private static void ValidateOriginalContentHash(
        string? hash,
        string originalContent,
        int index)
    {
        if (hash is null || hash.Length != 64 || hash.Any(character => !char.IsAsciiHexDigit(character)))
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                $"Developer completion patch contains an invalid original-content hash at change index {index}.");

        var actual = Convert.ToHexString(SHA256.HashData(StrictUtf8.GetBytes(originalContent)));
        if (!string.Equals(actual, hash, StringComparison.OrdinalIgnoreCase))
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                $"Developer completion patch original-content hash does not match at change index {index}.");
    }

    private static void ValidateWellFormedText(string value, string field)
    {
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (!char.IsSurrogate(character)) continue;
            if (!char.IsHighSurrogate(character) ||
                index + 1 >= value.Length ||
                !char.IsLowSurrogate(value[index + 1]))
            {
                throw new DeveloperSessionCompletionArtifactIntegrityException(
                    $"Developer completion patch contains malformed UTF-16 in {field}.");
            }
            index++;
        }
    }

    private static DeveloperSessionCompletionArtifactIntegrityException InvalidPath(int index) =>
        new($"Developer completion patch contains a non-canonical relative file path at change index {index}.");

    private static DeveloperSessionCompletionArtifactIntegrityException InvalidFileState(
        int index,
        PatchOperation operation) =>
        new($"Developer completion patch contains invalid {operation} content state at change index {index}.");

    private static string SerializeCanonical(CodePatch patch, short schemaVersion) =>
        schemaVersion switch
        {
            LegacyNormalizedSchemaVersion => CanonicalJsonV1.Serialize(patch),
            CurrentSchemaVersion => SerializeLosslessCanonicalV2(patch),
            _ => throw new DeveloperSessionCompletionArtifactIntegrityException(
                $"Unsupported Developer completion artifact schema version {schemaVersion}.")
        };

    private static string SerializeLosslessCanonicalV2(CodePatch patch)
    {
        var element = JsonSerializer.SerializeToElement(patch, LosslessSerializeOptions);
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Encoder = LosslessEncoder,
            Indented = false,
            SkipValidation = false
        });
        WriteLosslessCanonicalValue(writer, element);
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteLosslessCanonicalValue(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(
                    property => property.Name,
                    StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteLosslessCanonicalValue(writer, property.Value);
                }
                writer.WriteEndObject();
                return;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteLosslessCanonicalValue(writer, item);
                writer.WriteEndArray();
                return;

            case JsonValueKind.String:
                writer.WriteStringValue(element.GetString());
                return;

            case JsonValueKind.Number:
                writer.WriteRawValue(element.GetRawText(), skipInputValidation: false);
                return;

            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                return;

            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                return;

            case JsonValueKind.Null:
                writer.WriteNullValue();
                return;

            default:
                throw new JsonException(
                    $"Unsupported JSON value kind {element.ValueKind} in Developer completion artifact.");
        }
    }

    private static void ValidateHash(string? hash)
    {
        if (hash is null || hash.Length != 64 ||
            hash.Any(character => !char.IsAsciiHexDigit(character)) ||
            !string.Equals(hash, hash.ToLowerInvariant(), StringComparison.Ordinal))
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Developer completion patch hash must be lowercase hexadecimal SHA-256.");
    }

    private static JsonSerializerOptions CreateDeserializeOptions()
    {
        var options = new JsonSerializerOptions
        {
            NumberHandling = JsonNumberHandling.Strict,
            PropertyNameCaseInsensitive = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };
        options.Converters.Add(new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false));
        return options;
    }

    private static JsonSerializerOptions CreateLosslessSerializeOptions()
    {
        var options = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            DictionaryKeyPolicy = null,
            Encoder = LosslessEncoder,
            NumberHandling = JsonNumberHandling.Strict,
            PropertyNameCaseInsensitive = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false
        };
        options.Converters.Add(new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false));
        return options;
    }
}
