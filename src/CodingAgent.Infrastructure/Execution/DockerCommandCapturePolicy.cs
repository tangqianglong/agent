using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Execution;

namespace CodingAgent.Infrastructure.Execution;

internal static class DockerCommandCapturePolicy
{
    public const string ToolPath = "/opt/coding-agent/tools/command-capture/CodingAgent.CommandCapture.dll";
    public const string DotnetPath = "/usr/bin/dotnet";
    public const string ResultMountPath = "/run/codingagent-result";
    public const int MinimumCommandOutputLength = CommandCaptureContract.MinimumRetainedCharactersPerStream;
    public const int MaximumTransferReadChunkCharacters = 4_096;
    public const int TransferMultiplier = ProcessRunner.MaximumOutputReadMultiplier;

    public static bool HasExpectedArtifactLayout =>
        string.Equals(
            CommandCaptureContract.ArtifactDirectory,
            ResultMountPath + "/artifact",
            StringComparison.Ordinal);

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions ManifestJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8
    };
    private static readonly HashSet<string> KnownCaptureFailureCodes =
    [
        "child-start-failed",
        "stdout-read-failed",
        "stderr-read-failed",
        "output-read-limit-exceeded",
        "child-settlement-failed",
        "child-output-settlement-failed",
        "child-capture-failed"
    ];

    public static string ComputeCommandSha256(ShellCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return CommandCaptureContract.ComputeLogicalCommandSha256("dotnet", command.Arguments);
    }

    public static (uint Uid, uint Gid) ParseContainerUser(string value)
    {
        var fields = value.Split(':');
        if (fields.Length is < 1 or > 2 ||
            !uint.TryParse(fields[0], out var uid) || uid == 0)
            throw new ArgumentException("Docker capture user is invalid.", nameof(value));
        var gid = fields.Length == 2
            ? uint.TryParse(fields[1], out var parsedGid) && parsedGid > 0
                ? parsedGid
                : throw new ArgumentException("Docker capture group is invalid.", nameof(value))
            : uid;
        return (uid, gid);
    }

    public static IReadOnlyList<string> BuildSupervisorCommand(
        ShellCommand command,
        string operationId,
        string commandSha256,
        int maxRetainedCharacters,
        long maxTransferCharacters,
        string containerUser)
    {
        var (uid, gid) = ParseContainerUser(containerUser);
        var values = new List<string>(command.Arguments.Count + 10)
        {
            DotnetPath,
            ToolPath,
            "capture",
            operationId,
            commandSha256,
            maxRetainedCharacters.ToString(System.Globalization.CultureInfo.InvariantCulture),
            maxTransferCharacters.ToString(System.Globalization.CultureInfo.InvariantCulture),
            uid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            gid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--",
            DotnetPath
        };
        values.AddRange(command.Arguments);
        return values;
    }

    public static IReadOnlyList<string> BuildReaderCommand(string mode, int? maximumCharacters = null)
    {
        if (mode == "read-manifest" && maximumCharacters is null)
            return [DotnetPath, ToolPath, mode];
        if (mode is not ("stdout" or "stderr") || maximumCharacters is null or <= 0)
            throw new ArgumentException("Docker capture reader mode is invalid.", nameof(mode));
        return
        [
            DotnetPath,
            ToolPath,
            "read-stream",
            mode,
            maximumCharacters.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
        ];
    }

    public static DockerCommandCaptureManifestValidation ValidateManifest(
        string json,
        string expectedOperationId,
        string expectedCommandSha256,
        int maxRetainedCharacters,
        long maxTransferCharacters,
        DateTimeOffset containerStartedAt,
        DateTimeOffset containerFinishedAt,
        DateTimeOffset observedAtUtc)
    {
        if (!TryGetStrictUtf8ByteCount(json, out var manifestBytes) ||
            manifestBytes is <= 0 or > CommandCaptureContract.MaximumManifestUtf8Bytes ||
            json.Length == 0 || json[0] == '\uFEFF')
            return DockerCommandCaptureManifestValidation.Invalid("capture-manifest-size-invalid");

        CommandCaptureManifest? manifest;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            if (document.RootElement.ValueKind != JsonValueKind.Object || HasDuplicateProperties(document.RootElement))
                return DockerCommandCaptureManifestValidation.Invalid("capture-manifest-json-invalid");
            manifest = JsonSerializer.Deserialize<CommandCaptureManifest>(json, ManifestJsonOptions);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            return DockerCommandCaptureManifestValidation.Invalid("capture-manifest-json-invalid");
        }

        if (manifest is null)
            return DockerCommandCaptureManifestValidation.Invalid("capture-manifest-json-invalid");
        if (!string.Equals(manifest.Schema, CommandCaptureContract.Schema, StringComparison.Ordinal) ||
            !string.Equals(manifest.OperationId, expectedOperationId, StringComparison.Ordinal) ||
            !string.Equals(manifest.CommandSha256, expectedCommandSha256, StringComparison.Ordinal))
            return DockerCommandCaptureManifestValidation.IdentityConflict("capture-manifest-identity-mismatch");
        if (!manifest.Completed)
            return DockerCommandCaptureManifestValidation.Invalid("capture-manifest-incomplete");
        if (manifest.StartedAtUtc.Offset != TimeSpan.Zero || manifest.FinishedAtUtc.Offset != TimeSpan.Zero ||
            manifest.StartedAtUtc < DateTimeOffset.UnixEpoch || manifest.FinishedAtUtc < manifest.StartedAtUtc ||
            manifest.FinishedAtUtc - manifest.StartedAtUtc > TimeSpan.FromDays(1) + TimeSpan.FromMinutes(5) ||
            manifest.FinishedAtUtc > observedAtUtc + TimeSpan.FromMinutes(5) ||
            containerStartedAt.Offset != TimeSpan.Zero || containerFinishedAt.Offset != TimeSpan.Zero ||
            containerFinishedAt < containerStartedAt ||
            manifest.StartedAtUtc < containerStartedAt - TimeSpan.FromSeconds(30) ||
            manifest.FinishedAtUtc > containerFinishedAt + TimeSpan.FromSeconds(30))
            return DockerCommandCaptureManifestValidation.Invalid("capture-manifest-timestamps-invalid");
        if (manifest.StandardOutput is null || manifest.StandardError is null)
            return DockerCommandCaptureManifestValidation.Invalid("capture-manifest-stream-metadata-missing");
        if (!ValidateStreamMetadata(manifest.StandardOutput, maxRetainedCharacters, maxTransferCharacters) ||
            !ValidateStreamMetadata(manifest.StandardError, maxRetainedCharacters, maxTransferCharacters))
            return DockerCommandCaptureManifestValidation.Invalid("capture-manifest-stream-metadata-invalid");

        if (manifest.CaptureFailureCode is null)
        {
            if (manifest.ExitCode is not (>= 0 and <= 255) ||
                manifest.StandardOutput.TotalCharacters > maxTransferCharacters ||
                manifest.StandardError.TotalCharacters > maxTransferCharacters)
                return DockerCommandCaptureManifestValidation.Invalid("capture-manifest-terminal-state-invalid");
        }
        else
        {
            if (manifest.ExitCode is not null ||
                manifest.CaptureFailureCode.Length is <= 0 or > CommandCaptureContract.MaximumFailureCodeCharacters ||
                !KnownCaptureFailureCodes.Contains(manifest.CaptureFailureCode))
                return DockerCommandCaptureManifestValidation.Invalid("capture-manifest-failure-code-invalid");
            var exceededTransfer = manifest.StandardOutput.TotalCharacters > maxTransferCharacters ||
                                   manifest.StandardError.TotalCharacters > maxTransferCharacters;
            if ((manifest.CaptureFailureCode == "output-read-limit-exceeded") != exceededTransfer)
                return DockerCommandCaptureManifestValidation.Invalid("capture-manifest-transfer-state-invalid");
        }

        return DockerCommandCaptureManifestValidation.Valid(manifest);
    }

    public static string? ValidateStreams(
        CommandCaptureManifest manifest,
        string standardOutput,
        string standardError,
        int maxRetainedCharacters) =>
        ValidateStream(manifest.StandardOutput, standardOutput, maxRetainedCharacters) &&
        ValidateStream(manifest.StandardError, standardError, maxRetainedCharacters)
            ? null
            : "capture-stream-evidence-invalid";

    private static bool ValidateStreamMetadata(
        CommandCaptureStreamManifest stream,
        int maxRetainedCharacters,
        long maxTransferCharacters)
    {
        if (stream.TotalCharacters < 0 || stream.RetainedCharacters < 0 || stream.RetainedUtf8Bytes < 0 ||
            stream.RetainedCharacters > maxRetainedCharacters ||
            stream.RetainedUtf8Bytes > checked(stream.RetainedCharacters * 4) ||
            stream.TotalCharacters > checked(maxTransferCharacters + MaximumTransferReadChunkCharacters) ||
            !CommandCaptureContract.IsLowerSha256(stream.RetainedSha256))
            return false;

        return stream.Truncated
            ? stream.TotalCharacters > maxRetainedCharacters && stream.RetainedCharacters == maxRetainedCharacters
            : stream.TotalCharacters == stream.RetainedCharacters;
    }

    private static bool ValidateStream(
        CommandCaptureStreamManifest stream,
        string value,
        int maxRetainedCharacters)
    {
        if (value.Length != stream.RetainedCharacters || value.Length > maxRetainedCharacters)
            return false;
        byte[] bytes;
        try
        {
            bytes = StrictUtf8.GetBytes(value);
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
        if (bytes.Length != stream.RetainedUtf8Bytes)
            return false;
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return string.Equals(hash, stream.RetainedSha256, StringComparison.Ordinal);
    }

    private static bool TryGetStrictUtf8ByteCount(string value, out int bytes)
    {
        try
        {
            bytes = StrictUtf8.GetByteCount(value);
            return true;
        }
        catch (EncoderFallbackException)
        {
            bytes = 0;
            return false;
        }
    }

    private static bool HasDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name) || HasDuplicateProperties(property.Value))
                    return true;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (HasDuplicateProperties(item)) return true;
            }
        }
        return false;
    }
}

internal sealed record DockerCommandCaptureManifestValidation(
    CommandCaptureManifest? Manifest,
    string? ErrorCode,
    bool IsIdentityConflict)
{
    public static DockerCommandCaptureManifestValidation Valid(CommandCaptureManifest manifest) =>
        new(manifest, null, false);

    public static DockerCommandCaptureManifestValidation Invalid(string errorCode) =>
        new(null, errorCode, false);

    public static DockerCommandCaptureManifestValidation IdentityConflict(string errorCode) =>
        new(null, errorCode, true);
}
