using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class WorkspaceFingerprintLinkAdmissionTests : IDisposable
{
    private const string RejectionMessage = "Workspace fingerprint cannot safely enumerate workspace files.";
    private static readonly string[] IgnoredNames = [".git", ".vs", ".idea", "bin", "obj", "TestResults", "node_modules", ".codingagent-journal"];
    private static readonly byte[] Payload = [0, 1, 42, 128, 255];
    private static readonly byte[] Sentinel = [17, 93, 201, 0, 255];
    private readonly string _fixtureBase = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "workspace-fingerprint-link-admission-tests"));
    private readonly string _fixtureId = Guid.NewGuid().ToString("N");
    private readonly List<string> _links = [];
    private string Owner => Path.Combine(_fixtureBase, _fixtureId);
    private string SentinelPath => Path.Combine(Owner, "link-target", "sentinel.bin");

    public static IEnumerable<object[]> IgnoredCases()
    {
        foreach (var name in IgnoredNames)
        foreach (var nested in new[] { false, true })
            yield return [name, nested];
    }

    public static IEnumerable<object[]> IgnoredFileCases() => IgnoredNames.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(IgnoredCases))]
    public async Task WorkspaceLink_IgnoredDirectoryLinksRejectBeforePayloadRental(string name, bool nested)
    {
        var fixture = CreateIgnoredLink(name, nested);
        await AssertNewRejection(fixture);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task WorkspaceLink_LinkedAncestorsRejectBeforePayloadRental(int depth)
    {
        var fixture = CreateAncestorLink(depth);
        Assert.False(File.GetAttributes(fixture.Root).HasFlag(FileAttributes.ReparsePoint));
        await AssertNewRejection(fixture);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("included")]
    [InlineData("nested-included")]
    public async Task WorkspaceLink_PreservesExistingRootAndIncludedLinkRejection(string shape)
    {
        var fixture = CreateRegular();
        if (shape == "root")
        {
            var alias = Path.Combine(Owner, "root-alias");
            CreateLink(alias, fixture.PhysicalRoot);
            fixture = fixture with { Root = alias };
        }
        else
        {
            PrepareSentinel();
            var parent = shape == "included" ? fixture.Root : Path.Combine(fixture.Root, "source");
            Directory.CreateDirectory(parent);
            CreateLink(Path.Combine(parent, "linked-input"), Path.GetDirectoryName(SentinelPath)!);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => new WorkspaceFingerprintProvider().ComputeAsync(fixture.Root, CancellationToken.None));
        var pool = new RecordingPool();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new WorkspaceFingerprintProvider(pool).ComputeAsync(fixture.Root, CancellationToken.None));
        Assert.Equal(0, pool.Rents);
        Assert.Equal(0, pool.Returns);
        AssertFixtureUnchanged(fixture);
    }

    [Theory]
    [MemberData(nameof(IgnoredCases))]
    public async Task WorkspaceLink_OrdinaryIgnoredDirectoriesPreserveV1(string name, bool nested)
    {
        var fixture = CreateRegular();
        var parent = nested ? Path.Combine(fixture.Root, "source") : fixture.Root;
        var ignored = Path.Combine(parent, name, "deep");
        Directory.CreateDirectory(ignored);
        var ignoredFile = Path.Combine(ignored, "cache.bin");
        File.WriteAllBytes(ignoredFile, Sentinel);
        var expected = IndependentV1(fixture.Files);
        Assert.Equal(expected, await new WorkspaceFingerprintProvider().ComputeAsync(fixture.Root, CancellationToken.None));
        File.WriteAllBytes(ignoredFile, Enumerable.Repeat((byte)97, 256).ToArray());
        var pool = new RecordingPool();
        Assert.Equal(expected, await new WorkspaceFingerprintProvider(pool).ComputeAsync(fixture.Root, CancellationToken.None));
        Assert.Equal(1, pool.Rents);
        Assert.Equal(1, pool.Returns);
        Assert.True(pool.ReturnedClean);
        AssertFixtureUnchanged(fixture);
    }

    [Theory]
    [MemberData(nameof(IgnoredFileCases))]
    public async Task WorkspaceLink_IgnoredDirectoryNamesRemainEligibleAsFiles(string name)
    {
        var fixture = CreateRegular();
        File.WriteAllBytes(Path.Combine(fixture.Root, name), Sentinel);
        fixture.Files.Add(name, Sentinel);
        Assert.Equal(IndependentV1(fixture.Files), await new WorkspaceFingerprintProvider().ComputeAsync(fixture.Root, CancellationToken.None));
        AssertFixtureUnchanged(fixture);
    }

    public static IEnumerable<object[]> DurableCases()
    {
        foreach (var shape in new[] { "ignored-root", "ignored-nested", "ancestor" })
        foreach (var build in new[] { false, true })
            yield return [shape, build];
    }

    [Theory]
    [MemberData(nameof(DurableCases))]
    public async Task WorkspaceLink_DurableCommandRejectsBeforeExecutorRequest(string shape, bool build)
    {
        var fixture = shape == "ancestor" ? CreateAncestorLink(2) : CreateIgnoredLink("bin", shape == "ignored-nested");
        var executor = new RecordingExecutor();
        var shell = new RejectingShell();
        // Real DotnetTool + real public fingerprint provider. No injected fingerprint or walker.
        var sut = new DotnetTool(shell, executor, new WorkspaceFingerprintProvider());
        var error = await Record.ExceptionAsync(() => RunCommand(sut, fixture.Root, build));
        Assert.True(error is InvalidOperationException,
            $"Unsafe fingerprint admitted a durable command; requests={executor.Requests.Count}; shellCalls={shell.Calls}; error={error?.GetType().Name ?? "none"}.");
        Assert.Equal(RejectionMessage, Assert.IsType<InvalidOperationException>(error).Message);
        Assert.Empty(executor.Requests);
        Assert.Equal(0, shell.Calls);
        AssertFixtureUnchanged(fixture);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkspaceLink_OrdinaryDurableCommandRetainsFingerprintAndReplayClass(bool build)
    {
        var fixture = CreateRegular();
        var executor = new RecordingExecutor();
        var shell = new RejectingShell();
        var result = await RunCommand(new DotnetTool(shell, executor, new WorkspaceFingerprintProvider()), fixture.Root, build);
        Assert.True(result.IsSuccess);
        var request = Assert.Single(executor.Requests);
        Assert.Equal(IndependentV1(fixture.Files), request.WorkspaceFingerprint);
        Assert.Equal(DurableReplayClass.VerifyThenRetry, request.ReplayClass);
        Assert.Equal("dotnet-tool-command/v3", request.HandlerVersion);
        Assert.Equal(0, shell.Calls);
        AssertFixtureUnchanged(fixture);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkspaceLink_PreCancellationIsPreserved(bool nested)
    {
        var fixture = CreateIgnoredLink("bin", nested);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var pool = new RecordingPool();
        var error = await Assert.ThrowsAsync<OperationCanceledException>(() => new WorkspaceFingerprintProvider(pool).ComputeAsync(fixture.Root, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(0, pool.Rents);
        Assert.Equal(0, pool.Returns);
        AssertFixtureUnchanged(fixture);
    }

    private async Task AssertNewRejection(Fixture fixture)
    {
        string? digest = null;
        var error = await Record.ExceptionAsync(async () => digest = await new WorkspaceFingerprintProvider().ComputeAsync(fixture.Root, CancellationToken.None));
        Assert.True(error is InvalidOperationException,
            $"Linked workspace input was fingerprinted; admittedDigest={digest ?? "none"}; error={error?.GetType().Name ?? "none"}.");
        Assert.Equal(RejectionMessage, Assert.IsType<InvalidOperationException>(error).Message);
        var pool = new RecordingPool();
        error = await Record.ExceptionAsync(() => new WorkspaceFingerprintProvider(pool).ComputeAsync(fixture.Root, CancellationToken.None));
        Assert.Equal(RejectionMessage, Assert.IsType<InvalidOperationException>(error).Message);
        Assert.Equal(0, pool.Rents);
        Assert.Equal(0, pool.Returns);
        AssertFixtureUnchanged(fixture);
    }

    private Fixture CreateRegular(string? physicalRoot = null)
    {
        var root = physicalRoot ?? Path.Combine(Owner, "workspace");
        EnsureOwned(root);
        Directory.CreateDirectory(root);
        File.WriteAllBytes(Path.Combine(root, "input.bin"), Payload);
        return new Fixture(root, root, new Dictionary<string, byte[]> { ["input.bin"] = Payload });
    }

    private Fixture CreateIgnoredLink(string name, bool nested)
    {
        var fixture = CreateRegular();
        PrepareSentinel();
        var parent = nested ? Path.Combine(fixture.Root, "source") : fixture.Root;
        Directory.CreateDirectory(parent);
        CreateLink(Path.Combine(parent, name), Path.GetDirectoryName(SentinelPath)!);
        return fixture;
    }

    private Fixture CreateAncestorLink(int depth)
    {
        var parent = Path.Combine(Owner, "physical-parent");
        var relative = depth == 1 ? "workspace" : Path.Combine("nested", "workspace");
        var fixture = CreateRegular(Path.Combine(parent, relative));
        var alias = Path.Combine(Owner, "parent-alias");
        CreateLink(alias, parent);
        return fixture with { Root = Path.Combine(alias, relative) };
    }

    private void PrepareSentinel()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SentinelPath)!);
        File.WriteAllBytes(SentinelPath, Sentinel);
    }

    private void CreateLink(string link, string target)
    {
        EnsureOwned(link);
        EnsureOwned(target);
        _links.Add(link);
        Assert.True(FileSecurityTestHelpers.TryCreateDirectoryJunctionOrSymbolicLink(link, target),
            "Fixture must create its real owned directory link; unsupported setup is a failure, never a silent pass.");
        Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
    }

    private void AssertFixtureUnchanged(Fixture fixture)
    {
        foreach (var (path, bytes) in fixture.Files)
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(fixture.PhysicalRoot, path)));
        if (File.Exists(SentinelPath)) Assert.Equal(Sentinel, File.ReadAllBytes(SentinelPath));
        foreach (var link in _links) Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
    }

    private static Task<CommandResult> RunCommand(DotnetTool sut, string root, bool build)
    {
        var operation = new DurableOperationContext("validation/link-admission", build ? "build" : "restore", "isolated-workspace",
            Guid.Parse("1b31ca80-9970-4501-9ef0-37251d62a8e6"), Guid.Parse("e8125975-4d71-4136-98ae-7112480ed4a3"));
        return build ? sut.BuildAsync(root, operation, CancellationToken.None) : sut.RestoreAsync(root, operation, CancellationToken.None);
    }

    private static string IndependentV1(IReadOnlyDictionary<string, byte[]> files)
    {
        using var stream = new MemoryStream();
        void Field(string value) { stream.Write(Encoding.UTF8.GetBytes(value)); stream.WriteByte(0); }
        Field("workspace-input/v1");
        foreach (var file in files.Select(pair => new { Path = OperatingSystem.IsWindows() ? pair.Key.ToLowerInvariant() : pair.Key, pair.Value })
                     .OrderBy(item => item.Path, StringComparer.Ordinal))
        {
            Field(file.Path);
            Field(file.Value.Length.ToString(CultureInfo.InvariantCulture));
            stream.Write(file.Value);
            stream.WriteByte(0);
        }
        return Convert.ToHexString(SHA256.HashData(stream.ToArray())).ToLowerInvariant();
    }

    private sealed record Fixture(string Root, string PhysicalRoot, Dictionary<string, byte[]> Files);

    private sealed class RecordingPool : ArrayPool<byte>
    {
        public int Rents { get; private set; }
        public int Returns { get; private set; }
        public bool ReturnedClean { get; private set; }
        public override byte[] Rent(int minimumLength) { Rents++; return Enumerable.Repeat((byte)90, minimumLength).ToArray(); }
        public override void Return(byte[] array, bool clearArray = false) { Returns++; ReturnedClean = array.All(value => value == 0); }
    }

    private sealed class RecordingExecutor : IDurableCommandExecutor
    {
        public List<DurableCommandRequest> Requests { get; } = [];
        public Task<CommandResult> ExecuteAsync(DurableCommandRequest request, IDurableCommandDispatcher dispatcher, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Succeeded, FileName = "dotnet", ExitCode = 0 });
        }
    }

    private sealed class RejectingShell : IShellTool
    {
        public int Calls { get; private set; }
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("No physical process is allowed in this fixture.");
        }
    }

    private void EnsureOwned(string path)
    {
        if (!Path.GetFullPath(path).StartsWith(Path.GetFullPath(Owner) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Fixture path escaped its owned GUID directory.");
    }

    public void Dispose()
    {
        var owner = Path.GetFullPath(Owner);
        if (!owner.StartsWith(_fixtureBase + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(owner), _fixtureId, StringComparison.Ordinal))
            throw new InvalidOperationException("Fixture cleanup escaped its owned GUID directory.");
        if (!Directory.Exists(owner)) return;
        foreach (var link in _links.AsEnumerable().Reverse())
        {
            EnsureOwned(link);
            if (Directory.Exists(link))
            {
                Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
                Directory.Delete(link, recursive: false);
            }
        }
        Assert.False(File.GetAttributes(_fixtureBase).HasFlag(FileAttributes.ReparsePoint));
        Assert.False(File.GetAttributes(owner).HasFlag(FileAttributes.ReparsePoint));
        foreach (var entry in Directory.EnumerateFileSystemEntries(owner, "*", SearchOption.AllDirectories))
            Assert.False(File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint));
        Directory.Delete(owner, recursive: true);
    }
}
