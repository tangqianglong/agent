using System.Security.Cryptography;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Execution;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class WorkspaceCanonicalPathCollisionTests(ITestOutputHelper output) : IDisposable
{
    private static readonly (string Left, string Right)[] Names =
    [
        ("\u00e9.txt", "e\u0301.txt"),
        ("\u00e5.txt", "a\u030a.txt"),
        ("\uac00.txt", "\u1100\u1161.txt"),
        ("\u1eaf.txt", "a\u0306\u0301.txt"),
        ("\u00e9\u0323.txt", "e\u0323\u0301.txt"),
        ("\u00f1.txt", "n\u0303.txt")
    ];
    // Independent fixed v1 vectors: NFC paths, UTF8/NUL separators, byte lengths and raw bytes.
    // Both schemas and every unique-path fingerprint must remain unchanged by admission hardening.
    private static readonly string[][] Golden =
    [
        ["121d563525889cec8cf0072ba68c15e0a5e70cceba2b6e6249b8cb3d661006d5", "4d1e8a0433c21ec16a4121f0248bfb43484812b040b9de0741ff0b0fce7f3b91"],
        ["739974eb752dd87f8a5454039c12cc535b9bafa6496cec347df5494f599b1d3e", "2b631b7f8c01b206e841424431310dd355fbfda3ddb3bf46bd86abe3c7abe6b3"],
        ["bf7008a8e69b787e62cbc6ab38f5127ac8bd8b61f89fffb534562a88f57624d1", "2e34ae99a0ec914b6a13afcbdc0679301201d8efbb8b2d7fd0e023519fc4e77f"],
        ["9b209fb5e211a7a0dc5fae131255cb85bf8c81eb6c6cddfdbf4b9d186939b0d7", "16cbe95c0c983eab8313a28286060e159f09191bfc4ef7026901ee149ca0076b"],
        ["74b3021350123057266945219ea8b67e7c4dc0c5901b59ec342f08f5b14712ed", "b3fa484773e384818b284d161d4a43fd1a68c8d65492934e1597615a10d3d589"],
        ["a50b811d768c30b316be6863571b5c95203864292962024c75a0736093e477e4", "1134d21aae053ffc5e2077ae77c4f5c222c306b20f4ed9b5de51eccced99b142"],
    ];
    private static readonly byte[] LeftBytes = [0, 10, 13, 255, 65];
    private static readonly byte[] RightBytes = [66, 0, 67];
    private readonly List<string> fixtureRoots = [];
    private bool testCompleted;

    public static IEnumerable<object[]> CollisionCases() =>
        from id in Enumerable.Range(0, Names.Length)
        from directoryAlias in new[] { false, true }
        from reverse in new[] { false, true }
        from equalContent in new[] { false, true }
        from developer in new[] { false, true }
        select new object[] { id, directoryAlias, reverse, equalContent, developer };

    public static IEnumerable<object[]> UniqueCases() =>
        from id in Enumerable.Range(0, Names.Length)
        from developer in new[] { false, true }
        select new object[] { id, developer };

    public static IEnumerable<object[]> IgnoredCases() =>
        from ignored in new[] { ".git", "bin", "obj", "node_modules" }
        from developer in new[] { false, true }
        select new object[] { ignored, developer };

    [Theory]
    [MemberData(nameof(CollisionCases))]
    public async Task DistinctFilesWithSameCanonicalIdentity_AreRejected(
        int id, bool directoryAlias, bool reverse, bool equalContent, bool developer)
    {
        var (container, root) = CreateOwnedFixture();
        var pair = Names[id];
        var left = directoryAlias ? pair.Left + "/same.txt" : "src/" + pair.Left;
        var right = directoryAlias ? pair.Right + "/same.txt" : "src/" + pair.Right;
        var secondBytes = equalContent ? LeftBytes : RightBytes;
        if (reverse)
        {
            await WriteNewAsync(root, right, secondBytes);
            await WriteNewAsync(root, left, LeftBytes);
        }
        else
        {
            await WriteNewAsync(root, left, LeftBytes);
            await WriteNewAsync(root, right, secondBytes);
        }

        // Real filesystem evidence: no mock enumeration, no silent platform success/skip.
        var rawPaths = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .OrderBy(path => path, StringComparer.Ordinal).ToArray();
        Assert.Equal(2, rawPaths.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(new[] { left, right }.OrderBy(path => path, StringComparer.Ordinal), rawPaths);
        Assert.Equal(LeftBytes, await File.ReadAllBytesAsync(Path.Combine(root, left)));
        Assert.Equal(secondBytes, await File.ReadAllBytesAsync(Path.Combine(root, right)));
        var comparison = OperatingSystem.IsWindows()
            ? CanonicalPathComparison.OrdinalIgnoreCase : CanonicalPathComparison.Ordinal;
        var canonicalPaths = rawPaths.Select(path => CanonicalJsonV1.NormalizeRelativePath(path, comparison)).ToArray();
        Assert.Equal(canonicalPaths[0], canonicalPaths[1]);

        string? fingerprint = null;
        var error = await Record.ExceptionAsync(async () =>
            fingerprint = await ComputeAsync(root, developer, CancellationToken.None));
        var receipt = Path.Combine(container, "receipt.json");
        await File.WriteAllTextAsync(receipt, JsonSerializer.Serialize(new
        {
            id,
            directoryAlias,
            reverse,
            equalContent,
            developer,
            root,
            rawPaths,
            canonicalPaths,
            fingerprint,
            exceptionType = error?.GetType().Name,
            errorMessage = error?.Message,
            files = rawPaths.Select(path => new
            {
                relativePath = path,
                sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, path)))).ToLowerInvariant()
            }).ToArray()
        }));
        output.WriteLine("Owned collision receipt: " + receipt);
        Assert.True(fingerprint is null && error is not null,
            "Canonical identity collision was accepted by " + (developer ? "Developer" : "Workspace") + ".");
        if (developer) Assert.IsType<DeveloperSessionCheckpointException>(error);
        else Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(developer
            ? "Developer baseline contains duplicate canonical file paths."
            : "Workspace fingerprint contains duplicate canonical file paths.", error!.Message);
        testCompleted = true;
    }

    [Theory]
    [MemberData(nameof(UniqueCases))]
    public async Task UniqueCanonicalPaths_PreserveEstablishedV1Digest(int id, bool developer)
    {
        var (_, root) = CreateOwnedFixture();
        await WriteNewAsync(root, "b/" + Names[id].Right, RightBytes);
        await WriteNewAsync(root, "a/" + Names[id].Left, LeftBytes);
        var first = await ComputeAsync(root, developer, CancellationToken.None);
        var second = await ComputeAsync(root, developer, CancellationToken.None);
        Assert.Equal(Golden[id][developer ? 1 : 0], first);
        Assert.Equal(first, second);
        output.WriteLine($"Unique v1 digest: id={id}; developer={developer}; sha256={first}");
        testCompleted = true;
    }

    [Theory]
    [MemberData(nameof(IgnoredCases))]
    public async Task IgnoredSubtrees_AreNotAddedToFingerprintAdmission(string ignored, bool developer)
    {
        var (_, root) = CreateOwnedFixture();
        var before = await ComputeAsync(root, developer, CancellationToken.None);
        await WriteNewAsync(root, ignored + "/" + Names[0].Left, LeftBytes);
        await WriteNewAsync(root, ignored + "/" + Names[0].Right, RightBytes);
        Assert.Equal(before, await ComputeAsync(root, developer, CancellationToken.None));
        testCompleted = true;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PreCancelledTraversal_RemainsCancelled(bool collision, bool developer)
    {
        var (_, root) = CreateOwnedFixture();
        await WriteNewAsync(root, Names[0].Left, LeftBytes);
        if (collision) await WriteNewAsync(root, Names[0].Right, RightBytes);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ComputeAsync(root, developer, cancellation.Token));
        testCompleted = true;
    }

    public void Dispose()
    {
        if (!testCompleted) return;
        foreach (var fixtureRoot in fixtureRoots)
        {
            if (Directory.Exists(fixtureRoot)) Directory.Delete(fixtureRoot, recursive: true);
        }
    }

    private static Task<string> ComputeAsync(string root, bool developer, CancellationToken cancellationToken) =>
        developer
            ? new DeveloperSessionBaselineFingerprintProvider(new AgentOptions()).ComputeAsync(root, cancellationToken)
            : new WorkspaceFingerprintProvider().ComputeAsync(root, cancellationToken);

    private (string Container, string Root) CreateOwnedFixture()
    {
        var temp = Path.GetFullPath(Path.GetTempPath());
        var container = Path.GetFullPath(Path.Combine(temp, "coding-agent-canonical-collision-" + Guid.NewGuid().ToString("N")));
        Assert.Equal(Path.TrimEndingDirectorySeparator(temp), Path.GetDirectoryName(container));
        Assert.False(Directory.Exists(container));
        fixtureRoots.Add(container);
        var root = Path.Combine(container, "work");
        Directory.CreateDirectory(root);
        // Keep owned evidence, with receipt outside the fingerprinted work tree. No user-path move/delete.
        return (container, root);
    }

    private static async Task WriteNewAsync(string root, string relativePath, byte[] bytes)
    {
        var path = Path.GetFullPath(Path.Combine(root, relativePath));
        Assert.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, path, StringComparison.Ordinal);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await stream.WriteAsync(bytes);
    }
}
