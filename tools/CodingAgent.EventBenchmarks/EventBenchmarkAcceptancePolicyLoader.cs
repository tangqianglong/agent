using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodingAgent.EventBenchmarks;

internal sealed record LoadedEventBenchmarkAcceptancePolicy(
    EventBenchmarkAcceptancePolicy Policy,
    string Sha256);

internal sealed class EventBenchmarkPolicyValidationException(string message) : Exception(message);

internal static class EventBenchmarkAcceptancePolicyLoader
{
    public const string PolicySchemaVersion = "coding-agent-event-benchmark-policy/v1";
    public const int MaximumPolicyBytes = 16 * 1024;

    private static readonly HashSet<string> ExpectedProperties = new(StringComparer.Ordinal)
    {
        "schemaVersion",
        "minimumMeasuredTrials",
        "minimumWarmupTrials",
        "requiredPageSize",
        "requiredMaxEventsPerJob",
        "minimumDatasetJobs",
        "minimumDatasetEvents",
        "minimumSampledJobs",
        "minimumPageReadSamples",
        "maximumStartupProjectionP95Milliseconds",
        "maximumPageReadP95Milliseconds",
        "maximumPageReadP99Milliseconds",
        "maximumFullReplayP95Milliseconds",
        "minimumEventsPerSecond"
    };

    private static readonly JsonSerializerOptions PolicyJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static async Task<LoadedEventBenchmarkAcceptancePolicy> LoadAsync(
        string path,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new EventBenchmarkPolicyValidationException("Policy path is missing.");
        if (!IsCanonicalSha256(expectedSha256))
            throw new EventBenchmarkPolicyValidationException("Expected policy SHA-256 is not canonical lowercase hexadecimal.");

        var fullPath = Path.GetFullPath(path);
        await using var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length <= 0 || stream.Length > MaximumPolicyBytes)
        {
            throw new EventBenchmarkPolicyValidationException(
                $"Policy must contain between 1 and {MaximumPolicyBytes} bytes.");
        }

        var bytes = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        var trailing = new byte[1];
        if (await stream.ReadAsync(trailing, cancellationToken) != 0)
            throw new EventBenchmarkPolicyValidationException("Policy changed while it was being read.");
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            throw new EventBenchmarkPolicyValidationException("Policy must be UTF-8 without a byte-order mark.");
        if (bytes.AsSpan().Contains((byte)0))
            throw new EventBenchmarkPolicyValidationException("Policy contains a NUL byte.");

        var actualSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(expectedSha256),
                Convert.FromHexString(actualSha256)))
        {
            throw new EventBenchmarkPolicyValidationException("Policy SHA-256 does not match the reviewed digest.");
        }

        EventBenchmarkAcceptancePolicy? policy;
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 16
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new EventBenchmarkPolicyValidationException("Policy root must be a JSON object.");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!ExpectedProperties.Contains(property.Name))
                    throw new EventBenchmarkPolicyValidationException($"Policy property is not allowed: {property.Name}");
                if (!seen.Add(property.Name))
                    throw new EventBenchmarkPolicyValidationException($"Policy property is duplicated: {property.Name}");
            }

            var missing = ExpectedProperties.Where(property => !seen.Contains(property)).Order(StringComparer.Ordinal).ToArray();
            if (missing.Length != 0)
            {
                throw new EventBenchmarkPolicyValidationException(
                    $"Policy is missing required properties: {string.Join(", ", missing)}");
            }

            policy = document.RootElement.Deserialize<EventBenchmarkAcceptancePolicy>(PolicyJsonOptions);
        }
        catch (JsonException exception)
        {
            throw new EventBenchmarkPolicyValidationException($"Policy JSON is invalid: {exception.Message}");
        }

        if (policy is null)
            throw new EventBenchmarkPolicyValidationException("Policy JSON deserialized to null.");
        Validate(policy);
        return new LoadedEventBenchmarkAcceptancePolicy(policy, actualSha256);
    }

    private static void Validate(EventBenchmarkAcceptancePolicy policy)
    {
        if (!string.Equals(policy.SchemaVersion, PolicySchemaVersion, StringComparison.Ordinal))
        {
            throw new EventBenchmarkPolicyValidationException(
                $"Policy schemaVersion must be {PolicySchemaVersion}.");
        }

        ValidateRange(policy.MinimumMeasuredTrials, 5, 50, "minimumMeasuredTrials");
        ValidateRange(policy.MinimumWarmupTrials, 1, 10, "minimumWarmupTrials");
        ValidateRange(policy.RequiredPageSize, 1, 5_000, "requiredPageSize");
        ValidateRange(policy.RequiredMaxEventsPerJob, 100, 100_000, "requiredMaxEventsPerJob");
        ValidateRange(policy.MinimumDatasetJobs, 1, long.MaxValue, "minimumDatasetJobs");
        ValidateRange(policy.MinimumDatasetEvents, 1, long.MaxValue, "minimumDatasetEvents");
        ValidateRange(policy.MinimumSampledJobs, 1, 1_000, "minimumSampledJobs");
        ValidateRange(policy.MinimumPageReadSamples, 100, int.MaxValue, "minimumPageReadSamples");
        ValidatePositiveFinite(policy.MaximumStartupProjectionP95Milliseconds, "maximumStartupProjectionP95Milliseconds");
        ValidatePositiveFinite(policy.MaximumPageReadP95Milliseconds, "maximumPageReadP95Milliseconds");
        ValidatePositiveFinite(policy.MaximumPageReadP99Milliseconds, "maximumPageReadP99Milliseconds");
        ValidatePositiveFinite(policy.MaximumFullReplayP95Milliseconds, "maximumFullReplayP95Milliseconds");
        ValidatePositiveFinite(policy.MinimumEventsPerSecond, "minimumEventsPerSecond");
        if (policy.MaximumPageReadP99Milliseconds < policy.MaximumPageReadP95Milliseconds)
        {
            throw new EventBenchmarkPolicyValidationException(
                "maximumPageReadP99Milliseconds must be greater than or equal to maximumPageReadP95Milliseconds.");
        }
    }

    private static void ValidateRange(long value, long minimum, long maximum, string name)
    {
        if (value < minimum || value > maximum)
            throw new EventBenchmarkPolicyValidationException($"{name} must be between {minimum} and {maximum}.");
    }

    private static void ValidatePositiveFinite(double value, string name)
    {
        if (!double.IsFinite(value) || value <= 0)
            throw new EventBenchmarkPolicyValidationException($"{name} must be a finite positive number.");
    }

    internal static bool IsCanonicalSha256(string? value) =>
        value is { Length: 64 } && value.All(character =>
            character is >= '0' and <= '9' or >= 'a' and <= 'f');
}
