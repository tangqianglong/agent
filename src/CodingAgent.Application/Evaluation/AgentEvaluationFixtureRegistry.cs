using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace CodingAgent.Application.Evaluation;

public static partial class AgentEvaluationContract
{
    public const string FixtureRegistrySchemaVersion = "coding-agent-evaluation-fixture-registry/v1";
    public const string FixtureSetCommitmentVersion = "coding-agent-evaluation-fixture-set/v1";
    public const int MaximumFixtureFiles = 10_000;
    public const int MaximumFixtureDepth = 16;
    public const int MaximumFixturePathUtf8Bytes = 512;
    public const long MaximumFixtureFileBytes = 64L * 1024 * 1024;
    public const long MaximumFixtureTotalBytes = 2L * 1024 * 1024 * 1024;

    public static string ComputeFixtureSetDigest(IEnumerable<AgentEvaluationFixtureEntry> fixtures)
    {
        ArgumentNullException.ThrowIfNull(fixtures);
        var ordered = fixtures
            .Select(fixture => fixture ?? throw new ArgumentException("Fixture entries cannot contain null values.", nameof(fixtures)))
            .OrderBy(fixture => fixture.Path, StringComparer.Ordinal)
            .ToArray();
        if (ordered.Length is < 1 or > MaximumFixtureFiles)
            throw new ArgumentException($"Fixture sets must contain between 1 and {MaximumFixtureFiles} files.", nameof(fixtures));

        var paths = new HashSet<string>(StringComparer.Ordinal);
        using var commitment = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        commitment.AppendData(Encoding.UTF8.GetBytes(FixtureSetCommitmentVersion + "\0"));
        Span<byte> integer = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(integer[..4], ordered.Length);
        commitment.AppendData(integer[..4]);

        foreach (var fixture in ordered)
        {
            if (string.IsNullOrEmpty(fixture.Path) || !paths.Add(fixture.Path))
                throw new ArgumentException("Fixture paths must be non-empty and unique.", nameof(fixtures));
            if (!string.Equals(fixture.Kind, "file", StringComparison.Ordinal))
                throw new ArgumentException("Fixture entries must have kind 'file'.", nameof(fixtures));
            if (fixture.Length < 0 || fixture.Length > MaximumFixtureFileBytes)
                throw new ArgumentException("Fixture entry length is outside the supported range.", nameof(fixtures));
            if (!IsSha256Digest(fixture.Sha256))
                throw new ArgumentException("Fixture entry digest must be canonical sha256:<lowercase-hex>.", nameof(fixtures));

            AppendLengthPrefixed(commitment, Encoding.UTF8.GetBytes(fixture.Path), integer);
            AppendLengthPrefixed(commitment, Encoding.UTF8.GetBytes(fixture.Kind), integer);
            BinaryPrimitives.WriteInt64BigEndian(integer, fixture.Length);
            commitment.AppendData(integer);
            commitment.AppendData(Convert.FromHexString(fixture.Sha256["sha256:".Length..]));
        }

        return "sha256:" + Convert.ToHexString(commitment.GetHashAndReset()).ToLowerInvariant();
    }

    private static void AppendLengthPrefixed(IncrementalHash commitment, byte[] value, Span<byte> integer)
    {
        BinaryPrimitives.WriteInt32BigEndian(integer[..4], value.Length);
        commitment.AppendData(integer[..4]);
        commitment.AppendData(value);
    }
}

public sealed class AgentEvaluationFixtureRegistry
{
    public string SchemaVersion { get; set; } = string.Empty;
    public string RegistryId { get; set; } = string.Empty;
    public string RegistryVersion { get; set; } = string.Empty;
    public string SuiteId { get; set; } = string.Empty;
    public string SuiteVersion { get; set; } = string.Empty;
    public int TotalFiles { get; set; }
    public long TotalBytes { get; set; }
    public string FixtureDigest { get; set; } = string.Empty;
    public List<AgentEvaluationFixtureEntry> Fixtures { get; set; } = [];
}

public sealed class AgentEvaluationFixtureEntry
{
    public string Path { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public long Length { get; set; }
    public string Sha256 { get; set; } = string.Empty;
}

public sealed class AgentEvaluationFixtureVerification
{
    public string RegistryId { get; init; } = string.Empty;
    public string RegistryVersion { get; init; } = string.Empty;
    public string SuiteId { get; init; } = string.Empty;
    public string SuiteVersion { get; init; } = string.Empty;
    public string RegistryArtifactSha256 { get; init; } = string.Empty;
    public string VerifiedFixtureDigest { get; init; } = string.Empty;
    public int TotalFiles { get; init; }
    public long TotalBytes { get; init; }
}
