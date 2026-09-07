using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Evaluation;

namespace CodingAgent.Evaluation;

internal static class EvaluationFixtureRegistryPublisher
{
    private const string TemporaryPrefix = ".coding-agent-evaluation-fixture-registry-";
    private const string PublicationOperation = "fixture registry publication";
    private static readonly JsonSerializerOptions RegistryJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };
    private static readonly EvaluationArtifactPublicationOptions PublicationOptions = new(
        "Evaluation fixture registry",
        "Evaluation fixture registry output parent",
        TemporaryPrefix,
        EvaluationFixtureRegistryVerifier.MaximumRegistryBytes);

    internal static async Task<EvaluationFixtureRegistryPublication> PublishAsync(
        string fixtureRoot,
        string registryId,
        string registryVersion,
        string suiteId,
        string suiteVersion,
        string outputPath,
        CancellationToken cancellationToken,
        Func<string, CancellationToken, ValueTask>? beforeStableReread = null,
        Func<string, CancellationToken, ValueTask>? afterInitialDirectoryIdentityCapture = null,
        Func<string, string, CancellationToken, ValueTask>? beforePublish = null)
    {
        ValidateIdentifier(registryId, "Fixture registry id");
        ValidateIdentifier(registryVersion, "Fixture registry version");
        ValidateIdentifier(suiteId, "Evaluation suite id");
        ValidateIdentifier(suiteVersion, "Evaluation suite version");

        var root = Path.GetFullPath(fixtureRoot);
        var output = Path.GetFullPath(outputPath);
        if (IsWithin(output, root))
            throw new EvaluationInputException("Fixture registry output must be outside the immutable fixture root.");
        EvaluationArtifactPublisher.ValidateDestination(output, PublicationOptions);

        var rootIdentity = EvaluationFixtureRegistryVerifier.InspectFixtureRoot(root);
        if (afterInitialDirectoryIdentityCapture is not null)
            await afterInitialDirectoryIdentityCapture(root, cancellationToken);
        EnsureStableRoot(root, rootIdentity);

        var files = EvaluationFixtureRegistryVerifier.EnumerateExactFixtureSet(
            root,
            rootIdentity,
            PublicationOperation);
        var expectedPaths = files.Keys.ToArray();
        var stableReads = new Dictionary<string, EvaluationFixtureRegistryVerifier.StableFileRead>(
            files.Count,
            StringComparer.Ordinal);
        var entries = new List<AgentEvaluationFixtureEntry>(files.Count);
        long totalBytes = 0;
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureStableRoot(root, rootIdentity);
            var read = await EvaluationFixtureRegistryVerifier.ReadStableFileAsync(
                file.Value,
                rootIdentity.CanonicalPath,
                AgentEvaluationContract.MaximumFixtureFileBytes,
                captureBytes: false,
                beforeStableReread,
                cancellationToken);
            EnsureStableRoot(root, rootIdentity);
            if (totalBytes > AgentEvaluationContract.MaximumFixtureTotalBytes - read.Length)
                throw new EvaluationInputException("Fixture root exceeds the maximum verified byte budget.");
            totalBytes += read.Length;
            entries.Add(new AgentEvaluationFixtureEntry
            {
                Path = file.Key,
                Kind = "file",
                Length = read.Length,
                Sha256 = read.Sha256
            });
            stableReads.Add(file.Key, read);
        }

        await EnsureFixtureSnapshotAsync(
            root,
            rootIdentity,
            expectedPaths,
            stableReads,
            "Fixture file changed after the registry publication scan.",
            cancellationToken);

        var fixtureDigest = AgentEvaluationContract.ComputeFixtureSetDigest(entries);
        var registry = new AgentEvaluationFixtureRegistry
        {
            SchemaVersion = AgentEvaluationContract.FixtureRegistrySchemaVersion,
            RegistryId = registryId,
            RegistryVersion = registryVersion,
            SuiteId = suiteId,
            SuiteVersion = suiteVersion,
            TotalFiles = entries.Count,
            TotalBytes = totalBytes,
            FixtureDigest = fixtureDigest,
            Fixtures = entries
        };
        var registryBytes = SerializeRegistry(registry);

        await EvaluationArtifactPublisher.PublishAsync(
            output,
            registryBytes,
            PublicationOptions,
            cancellationToken,
            async (temporary, destination, token) =>
            {
                if (beforePublish is not null)
                    await beforePublish(temporary, destination, token);
                await EnsureFixtureSnapshotAsync(
                    root,
                    rootIdentity,
                    expectedPaths,
                    stableReads,
                    "Fixture root changed before registry publication.",
                    token);
            },
            async (_, _, token) =>
            {
                await EnsureFixtureSnapshotAsync(
                    root,
                    rootIdentity,
                    expectedPaths,
                    stableReads,
                    "Fixture root changed after registry publication.",
                    token);
            });

        return new EvaluationFixtureRegistryPublication(
            registry,
            "sha256:" + Convert.ToHexString(SHA256.HashData(registryBytes)).ToLowerInvariant(),
            output);
    }

    private static async Task EnsureFixtureSnapshotAsync(
        string root,
        EvaluationFixtureRegistryVerifier.StableDirectoryRead rootIdentity,
        IReadOnlyList<string> expectedPaths,
        IReadOnlyDictionary<string, EvaluationFixtureRegistryVerifier.StableFileRead> stableReads,
        string changedMessage,
        CancellationToken cancellationToken)
    {
        EnsureStableRoot(root, rootIdentity);
        var files = EvaluationFixtureRegistryVerifier.EnumerateExactFixtureSet(
            root,
            rootIdentity,
            PublicationOperation);
        if (!expectedPaths.SequenceEqual(files.Keys, StringComparer.Ordinal))
            throw new EvaluationInputException("Fixture root file set changed during registry publication.");

        foreach (var path in expectedPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureStableRoot(root, rootIdentity);
            var read = await EvaluationFixtureRegistryVerifier.ReadFilePassAsync(
                files[path],
                rootIdentity.CanonicalPath,
                AgentEvaluationContract.MaximumFixtureFileBytes,
                captureBytes: false,
                cancellationToken);
            EnsureStableRoot(root, rootIdentity);
            var expected = stableReads[path];
            if (!string.Equals(expected.Identity, read.Identity, StringComparison.Ordinal) ||
                expected.Length != read.Length ||
                !string.Equals(expected.Sha256, read.Sha256, StringComparison.Ordinal))
            {
                throw new EvaluationInputException(changedMessage);
            }
        }

        EnsureStableRoot(root, rootIdentity);
        var terminalFiles = EvaluationFixtureRegistryVerifier.EnumerateExactFixtureSet(
            root,
            rootIdentity,
            PublicationOperation);
        if (!expectedPaths.SequenceEqual(terminalFiles.Keys, StringComparer.Ordinal))
            throw new EvaluationInputException("Fixture root file set changed during registry publication.");
        EnsureStableRoot(root, rootIdentity);
    }

    private static byte[] SerializeRegistry(AgentEvaluationFixtureRegistry registry)
    {
        var json = JsonSerializer.Serialize(registry, RegistryJsonOptions)
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        if (json.Contains('\r'))
            throw new InvalidOperationException("Generated fixture registry contains non-canonical line endings.");
        var serialized = Encoding.UTF8.GetBytes(json);
        if (serialized.Length >= EvaluationFixtureRegistryVerifier.MaximumRegistryBytes)
            throw new EvaluationInputException("Generated fixture registry exceeds the maximum registry byte budget.");
        var result = new byte[serialized.Length + 1];
        serialized.CopyTo(result, 0);
        result[^1] = (byte)'\n';
        return result;
    }

    private static void ValidateIdentifier(string value, string name)
    {
        if (!AgentEvaluationContract.IsSafeIdentifier(value))
            throw new EvaluationInputException($"{name} must use the canonical identifier grammar.");
    }

    private static void EnsureStableRoot(
        string root,
        EvaluationFixtureRegistryVerifier.StableDirectoryRead rootIdentity) =>
        EvaluationFixtureRegistryVerifier.EnsureStableFixtureRoot(
            root,
            rootIdentity,
            PublicationOperation);

    private static bool IsWithin(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) &&
               relative != ".." &&
               !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
               !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }
}

internal sealed record EvaluationFixtureRegistryPublication(
    AgentEvaluationFixtureRegistry Registry,
    string RegistryArtifactSha256,
    string OutputPath);
