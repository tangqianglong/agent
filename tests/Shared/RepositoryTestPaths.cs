using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodingAgent.Testing;

internal static class RepositoryTestPaths
{
    private const string RepositoryRootVariable = "CODING_AGENT_REPOSITORY_ROOT";
    private static readonly string[] ReviewedManifestSegments =
    [
        "deploy",
        "replay-contract-manifests",
        "coding-agent-worker-v1.json"
    ];

    public static string FindRepositoryRoot() =>
        FindRepositoryRoot(
            Environment.GetEnvironmentVariable(RepositoryRootVariable),
            AppContext.BaseDirectory,
            Environment.CurrentDirectory);

    internal static string FindRepositoryRoot(string? configuredRoot, params string[] searchRoots)
    {
        if (configuredRoot is not null)
        {
            if (string.IsNullOrWhiteSpace(configuredRoot) ||
                !Path.IsPathFullyQualified(configuredRoot))
            {
                throw new InvalidOperationException(
                    $"{RepositoryRootVariable} must be a non-empty, fully qualified path when configured.");
            }

            var normalizedRoot = Normalize(configuredRoot);
            if (!IsRepositoryRoot(normalizedRoot))
            {
                throw new DirectoryNotFoundException(
                    $"{RepositoryRootVariable} does not identify the CodingAgent repository root: {normalizedRoot}");
            }

            return normalizedRoot;
        }

        ArgumentNullException.ThrowIfNull(searchRoots);
        var pathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var searchedDirectories = new HashSet<string>(pathComparer);

        foreach (var searchRoot in searchRoots)
        {
            if (string.IsNullOrWhiteSpace(searchRoot) || !Path.IsPathFullyQualified(searchRoot))
            {
                throw new InvalidOperationException(
                    "Repository search roots must be non-empty, fully qualified paths.");
            }

            for (var current = new DirectoryInfo(Normalize(searchRoot));
                 current is not null && searchedDirectories.Add(current.FullName);
                 current = current.Parent)
            {
                if (IsRepositoryRoot(current.FullName))
                    return current.FullName;
            }
        }

        throw new DirectoryNotFoundException(
            "Could not locate the CodingAgent repository root from the configured test search paths.");
    }

    public static string GetRepositoryFile(params string[] pathSegments) =>
        GetRepositoryFileFromRoot(FindRepositoryRoot(), pathSegments);

    internal static string GetRepositoryFileFromRoot(
        string repositoryRoot,
        params string[] pathSegments)
    {
        var validatedRoot = FindRepositoryRoot(repositoryRoot);
        var path = ResolveRepositoryPath(validatedRoot, pathSegments);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                "Required repository file was not found in the validated repository root.",
                path);
        }

        return path;
    }

    public static string GetRepositoryDirectory(params string[] pathSegments) =>
        GetRepositoryDirectoryFromRoot(FindRepositoryRoot(), pathSegments);

    internal static string GetRepositoryDirectoryFromRoot(
        string repositoryRoot,
        params string[] pathSegments)
    {
        var validatedRoot = FindRepositoryRoot(repositoryRoot);
        var path = ResolveRepositoryPath(validatedRoot, pathSegments);
        if (!Directory.Exists(path))
        {
            throw new DirectoryNotFoundException(
                $"Required repository directory was not found in the validated repository root: {path}");
        }

        return path;
    }

    public static string GetReviewedReplayContractManifest() =>
        GetReviewedReplayContractManifest(FindRepositoryRoot());

    internal static string GetReviewedReplayContractManifest(string repositoryRoot) =>
        GetRepositoryFileFromRoot(repositoryRoot, ReviewedManifestSegments);

    private static string ResolveRepositoryPath(string repositoryRoot, string[] pathSegments)
    {
        ArgumentNullException.ThrowIfNull(pathSegments);
        if (pathSegments.Length == 0 || pathSegments.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException(
                "At least one non-empty repository-relative path segment is required.",
                nameof(pathSegments));
        }

        var candidate = Path.GetFullPath(Path.Combine([repositoryRoot, .. pathSegments]));
        var relative = Path.GetRelativePath(repositoryRoot, candidate);
        if (Path.IsPathFullyQualified(relative) ||
            string.Equals(relative, "..", StringComparison.Ordinal) ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Repository-relative path escapes the validated repository root: {candidate}");
        }

        return candidate;
    }

    private static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsRepositoryRoot(string path) =>
        File.Exists(Path.Combine(path, "CodingAgent.slnx")) &&
        File.Exists(Path.Combine(path, "Directory.Build.props")) &&
        Directory.Exists(Path.Combine(path, ".github", "workflows"));
}

// Test evidence is not source: an explicit external root never falls back to stale
// repository artifacts and must be paired with the producing gate's attempt identity.
internal static class KubernetesArtifactTestReader
{
    internal const string ArtifactRootVariable = "CODING_AGENT_KUBERNETES_ARTIFACT_ROOT";
    internal const string AttemptIdVariable = "CODING_AGENT_KUBERNETES_ARTIFACT_ATTEMPT_ID";

    internal static string Read(string fileName) => ReadFromRoot(
        RepositoryTestPaths.FindRepositoryRoot(),
        Environment.GetEnvironmentVariable(ArtifactRootVariable),
        Environment.GetEnvironmentVariable(AttemptIdVariable),
        fileName);

    private static void ValidateAttemptId(string? artifactRoot, string? attemptId)
    {
        if ((artifactRoot is not null || attemptId is not null) &&
            (attemptId is null || !Regex.IsMatch(attemptId,
                @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z", RegexOptions.CultureInvariant)))
            throw new InvalidOperationException("An explicit Kubernetes artifact root requires a valid expected attempt ID.");
    }

    private static string ResolveArtifactRoot(string repositoryRoot, string? artifactRoot)
    {
        if (artifactRoot is null)
            return Path.Combine(repositoryRoot, "artifacts", "kubernetes");
        if (string.IsNullOrWhiteSpace(artifactRoot) || !Path.IsPathFullyQualified(artifactRoot) ||
            artifactRoot.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]).Contains(".."))
            throw new InvalidOperationException("External Kubernetes artifact root must be an absolute path without traversal.");
        var external = Path.TrimEndingDirectorySeparator(Path.GetFullPath(artifactRoot));
        if (IsWithin(repositoryRoot, external) || IsWithin(external, repositoryRoot))
            throw new InvalidOperationException("External Kubernetes artifact root must be disjoint from the repository root.");
        RequirePhysicalAncestors(external);
        return Path.Combine(external, "kubernetes");
    }

    private static bool IsWithin(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathFullyQualified(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static void RequirePhysicalAncestors(string directory)
    {
        for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent)
        {
            if (!current.Exists)
                throw new DirectoryNotFoundException("Required Kubernetes artifact directory is missing.");
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Kubernetes artifact directory must not be a reparse point.");
        }
    }

    private static string RequireFile(string directory, string fileName)
    {
        RequirePhysicalAncestors(directory);
        var path = Path.Combine(directory, fileName);
        if (!File.Exists(path))
            throw new FileNotFoundException("Required Kubernetes gate artifact is missing.", path);
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new InvalidOperationException("Kubernetes gate artifact must be a physical regular file.");
        return path;
    }

    internal static string ReadFromRoot(string repositoryRoot, string? artifactRoot, string? expectedAttemptId, string fileName, TimeSpan? waitTimeout = null)
    {
        if (fileName is not ("rendered-base.yaml" or "validation-input.yaml"))
            throw new ArgumentOutOfRangeException(nameof(fileName));

        var validatedRoot = RepositoryTestPaths.FindRepositoryRoot(repositoryRoot);
        ValidateAttemptId(artifactRoot, expectedAttemptId);
        var parent = ResolveArtifactRoot(validatedRoot, artifactRoot);
        var artifactPath = RequireFile(parent, fileName);
        var statusPath = RequireFile(parent, "gate-status.json");
        var deadline = Stopwatch.GetTimestamp() +
            (long)(Stopwatch.Frequency * (waitTimeout ?? TimeSpan.FromSeconds(60)).TotalSeconds);
        Exception? lastTransientFailure = null;

        while (Stopwatch.GetTimestamp() < deadline)
        {
            try
            {
                RequireFile(parent, fileName);
                RequireFile(parent, "gate-status.json");
                var statusBefore = File.ReadAllBytes(statusPath);
                using var document = JsonDocument.Parse(statusBefore);
                var root = document.RootElement;
                var schema = root.GetProperty("schema").GetString();
                var attemptId = root.GetProperty("attemptId").GetString();
                var state = root.GetProperty("state").GetString();
                if (!string.Equals(
                        schema,
                        "coding-agent-kubernetes-gate-artifacts/v1",
                        StringComparison.Ordinal) ||
                    string.IsNullOrWhiteSpace(attemptId))
                {
                    throw new InvalidOperationException(
                        "Kubernetes artifact gate status is not canonical.");
                }

                if (expectedAttemptId is not null &&
                    !string.Equals(attemptId, expectedAttemptId, StringComparison.Ordinal))
                    throw new InvalidOperationException("Kubernetes artifact attempt does not match the required attempt ID.");

                if (string.Equals(state, "running", StringComparison.Ordinal))
                {
                    Thread.Sleep(50);
                    continue;
                }
                if (!string.Equals(state, "passed", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Kubernetes artifact attempt {attemptId} is not passed.");
                }

                var matchingRecords = root.GetProperty("files")
                    .EnumerateArray()
                    .Where(record => string.Equals(
                        record.GetProperty("path").GetString(),
                        fileName,
                        StringComparison.Ordinal))
                    .ToArray();
                if (matchingRecords.Length != 1)
                {
                    throw new InvalidOperationException(
                        $"Kubernetes artifact status does not bind exactly one {fileName} record.");
                }

                var record = matchingRecords[0];
                var expectedLength = record.GetProperty("length").GetInt64();
                var expectedSha256 = record.GetProperty("sha256").GetString();
                if (expectedLength <= 0 ||
                    expectedSha256 is not { Length: 64 } ||
                    !expectedSha256.All(character =>
                        character is >= '0' and <= '9' or >= 'a' and <= 'f'))
                {
                    throw new InvalidOperationException(
                        $"Kubernetes artifact status contains an invalid {fileName} binding.");
                }

                var payload = File.ReadAllBytes(artifactPath);
                var statusAfter = File.ReadAllBytes(statusPath);
                if (!statusBefore.AsSpan().SequenceEqual(statusAfter))
                {
                    Thread.Sleep(50);
                    continue;
                }

                var actualSha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
                if (payload.LongLength != expectedLength ||
                    !string.Equals(actualSha256, expectedSha256, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Kubernetes artifact {fileName} does not match its passed gate binding.");
                }

                return new UTF8Encoding(
                    encoderShouldEmitUTF8Identifier: false,
                    throwOnInvalidBytes: true).GetString(payload);
            }
            catch (Exception exception) when (
                exception is FileNotFoundException or DirectoryNotFoundException or IOException or JsonException)
            {
                lastTransientFailure = exception;
                Thread.Sleep(50);
            }
        }

        throw new TimeoutException(
            $"Timed out waiting for a stable passed Kubernetes artifact: {fileName}.",
            lastTransientFailure);
    }

}
