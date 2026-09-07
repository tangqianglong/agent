using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace CodingAgent.Application.Execution;

/// <summary>
/// Versioned contract for the root-owned, bounded command evidence produced inside a Docker sandbox.
/// </summary>
public static class CommandCaptureContract
{
    public const string Schema = "codingagent-command-capture/v1";
    public const string ArtifactDirectory = "/run/codingagent-result/artifact";
    public const string ManifestFileName = "manifest.json";
    public const string StandardOutputFileName = "stdout.txt";
    public const string StandardErrorFileName = "stderr.txt";
    public const int MinimumRetainedCharactersPerStream = 4_096;
    public const int MaximumManifestUtf8Bytes = 16_384;
    public const int MaximumFailureCodeCharacters = 128;
    public const int CaptureFailureExitCode = 200;

    public static string ComputeLogicalCommandSha256(string fileName, IReadOnlyList<string> arguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(arguments);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, fileName);
        foreach (var argument in arguments)
            Append(hash, argument ?? throw new ArgumentException("Command arguments cannot contain null values.", nameof(arguments)));
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    public static bool IsLowerSha256(string? value)
    {
        if (value is null || value.Length != 64) return false;
        return value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
    }

    private static void Append(IncrementalHash hash, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }
}

public sealed record CommandCaptureManifest
{
    public required string Schema { get; init; }
    public required string OperationId { get; init; }
    public required string CommandSha256 { get; init; }
    public required bool Completed { get; init; }
    public int? ExitCode { get; init; }
    public required DateTimeOffset StartedAtUtc { get; init; }
    public required DateTimeOffset FinishedAtUtc { get; init; }
    public required CommandCaptureStreamManifest StandardOutput { get; init; }
    public required CommandCaptureStreamManifest StandardError { get; init; }
    public string? CaptureFailureCode { get; init; }
}

public sealed record CommandCaptureStreamManifest
{
    public required long TotalCharacters { get; init; }
    public required int RetainedCharacters { get; init; }
    public required int RetainedUtf8Bytes { get; init; }
    public required bool Truncated { get; init; }
    public required string RetainedSha256 { get; init; }
}

