using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class ConditionalPatchCompensationTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "coding-agent-patch-rollback-457", Guid.NewGuid().ToString("N"));
    private bool testCompleted;
    private readonly PatchApplier sut;

    public ConditionalPatchCompensationTests()
    {
        Directory.CreateDirectory(root);
        sut = new PatchApplier(new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [root] }));
    }

    [Theory]
    [InlineData(PatchOperation.Create, 0)]
    [InlineData(PatchOperation.Create, 1)]
    [InlineData(PatchOperation.Create, 2)]
    [InlineData(PatchOperation.Update, 0)]
    [InlineData(PatchOperation.Update, 1)]
    [InlineData(PatchOperation.Update, 2)]
    [InlineData(PatchOperation.Delete, 0)]
    [InlineData(PatchOperation.Delete, 1)]
    [InlineData(PatchOperation.Delete, 2)]
    public async Task Rollback_RejectsDrift_WithoutOverwritingOrDeleting(PatchOperation operation, int variant)
    {
        if (operation != PatchOperation.Create) Write("A.cs", Bytes("before"));
        var token = await Apply(Change(operation, "A.cs", "before", "after"));
        var drift = variant switch
        {
            0 => Bytes("external-writer"),
            1 => new UTF8Encoding(true).GetPreamble().Concat(Bytes("after")).ToArray(),
            _ => new byte[2 * 1024 * 1024]
        };
        Write("A.cs", drift);
        var exception = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => sut.RollbackAsync(token, CancellationToken.None));
        Assert.DoesNotContain(root, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("A.cs", exception.Message, StringComparison.Ordinal);
        Assert.Equal(drift, File.ReadAllBytes(PathFor("A.cs")));
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        testCompleted = true;
    }

    [Theory]
    [InlineData(PatchOperation.Create, 0)]
    [InlineData(PatchOperation.Update, 0)]
    [InlineData(PatchOperation.Update, 1)]
    [InlineData(PatchOperation.Update, 2)]
    [InlineData(PatchOperation.Update, 3)]
    [InlineData(PatchOperation.Delete, 0)]
    [InlineData(PatchOperation.Delete, 1)]
    [InlineData(PatchOperation.Delete, 2)]
    [InlineData(PatchOperation.Delete, 3)]
    public async Task RoundTrip_RestoresExactOriginalBytes_AndCanRepeat(PatchOperation operation, int encoding)
    {
        var codec = encoding switch { 0 => (Encoding)new UTF8Encoding(false), 1 => new UTF8Encoding(true), 2 => new UnicodeEncoding(false, true), _ => new UTF32Encoding(true, true) };
        const string original = "before 中😀\r\n";
        var bytes = codec.GetPreamble().Concat(codec.GetBytes(original)).ToArray();
        if (operation != PatchOperation.Create) Write("A.cs", bytes);
        var token = await Apply(Change(operation, "A.cs", original, "after"));
        await sut.RollbackAsync(token, CancellationToken.None);
        await sut.RollbackAsync(token, CancellationToken.None);
        if (operation == PatchOperation.Create) Assert.False(File.Exists(PathFor("A.cs")));
        else Assert.Equal(bytes, File.ReadAllBytes(PathFor("A.cs")));
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        testCompleted = true;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task MultipleChangesOnOnePath_AggregateAndRollbackIdempotently(int mode)
    {
        var existed = mode is 0 or 2 or 3;
        if (existed) Write("A.cs", Bytes("before"));
        FilePatch[] changes = mode switch
        {
            0 => [Change(PatchOperation.Update, "A.cs", "before", "middle"), Change(PatchOperation.Update, "A.cs", "middle", "after")],
            1 => [Change(PatchOperation.Create, "A.cs", null, "middle"), Change(PatchOperation.Update, "A.cs", "middle", "after")],
            2 => [Change(PatchOperation.Update, "A.cs", "before", "middle"), Change(PatchOperation.Delete, "A.cs", "middle", null)],
            3 => [Change(PatchOperation.Delete, "A.cs", "before", null), Change(PatchOperation.Create, "A.cs", null, "after")],
            _ => [Change(PatchOperation.Create, "A.cs", null, "middle"), Change(PatchOperation.Delete, "A.cs", "middle", null)]
        };
        var token = await Apply(changes);
        Assert.Single(token.Snapshots);
        await sut.RollbackAsync(token, CancellationToken.None);
        await sut.RollbackAsync(token, CancellationToken.None);
        Assert.Equal(existed, File.Exists(PathFor("A.cs")));
        if (existed) Assert.Equal(Bytes("before"), File.ReadAllBytes(PathFor("A.cs")));
        testCompleted = true;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task RejectedChange_MustNotRewriteUntouchedFile(int mode)
    {
        Write("A.cs", Bytes("before"));
        var time = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(PathFor("A.cs"), time);
        var before = File.GetLastWriteTimeUtc(PathFor("A.cs"));
        var change = mode switch
        {
            0 => Change(PatchOperation.Create, "A.cs", null, "after"),
            1 => Change(PatchOperation.Update, "A.cs", "stale", "after"),
            2 => Change(PatchOperation.Delete, "A.cs", "stale", null),
            _ => Change(PatchOperation.Update, "A.cs", "before", null)
        };
        await Assert.ThrowsAnyAsync<Exception>(() => Apply(change));
        Assert.Equal(Bytes("before"), File.ReadAllBytes(PathFor("A.cs")));
        Assert.Equal(before, File.GetLastWriteTimeUtc(PathFor("A.cs")));
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        testCompleted = true;
    }

    [Fact]
    public async Task Rollback_PreflightsCompleteSet_BeforeCompensatingAnyFile()
    {
        var token = await Apply(Change(PatchOperation.Create, "A.cs", null, "after-a"), Change(PatchOperation.Create, "B.cs", null, "after-b"));
        Write("A.cs", Bytes("external"));
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => sut.RollbackAsync(token, CancellationToken.None));
        Assert.Equal(Bytes("external"), File.ReadAllBytes(PathFor("A.cs")));
        Assert.Equal(Bytes("after-b"), File.ReadAllBytes(PathFor("B.cs")));
        testCompleted = true;
    }

    [Fact]
    public async Task AutomaticCompensation_PreservesDriftAndBothFailureCauses()
    {
        Write("A.cs", Bytes("before-a")); Write("B.cs", Bytes("before-b"));
        using var lease = new CallbackLease(_ =>
        {
            if (File.ReadAllText(PathFor("A.cs")) == "after-a") Write("A.cs", Bytes("external-a"));
        });
        var error = await Assert.ThrowsAsync<AggregateException>(() => sut.ApplyAsync(root,
            new CodePatch { Changes = [Change(PatchOperation.Update, "A.cs", "before-a", "after-a"), Change(PatchOperation.Update, "B.cs", "stale", "after-b")] },
            ["**"], lease, CancellationToken.None));
        Assert.Equal(2, error.InnerExceptions.Count);
        Assert.All(error.InnerExceptions, value => Assert.IsAssignableFrom<InvalidOperationException>(value));
        Assert.Equal(Bytes("external-a"), File.ReadAllBytes(PathFor("A.cs")));
        Assert.Equal(Bytes("before-b"), File.ReadAllBytes(PathFor("B.cs")));
        testCompleted = true;
    }

    [Fact]
    public async Task AutomaticCompensation_RestoresCommittedPrefixAndPreservesOriginalError()
    {
        Write("A.cs", Bytes("before-a")); Write("B.cs", Bytes("before-b"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(Change(PatchOperation.Update, "A.cs", "before-a", "after-a"), Change(PatchOperation.Update, "B.cs", "stale", "after-b")));
        Assert.Contains("Expected=", error.Message);
        Assert.Equal(Bytes("before-a"), File.ReadAllBytes(PathFor("A.cs")));
        Assert.Equal(Bytes("before-b"), File.ReadAllBytes(PathFor("B.cs")));
        testCompleted = true;
    }

    [Fact]
    public async Task Rollback_RechecksAfterStaging_BeforeRename()
    {
        Write("A.cs", Bytes("before"));
        var token = await Apply(Change(PatchOperation.Update, "A.cs", "before", "after"));
        var injected = false;
        using var lease = new CallbackLease(_ =>
        {
            if (!injected && Directory.GetFiles(root, "*.tmp").Length > 0)
            { injected = true; Write("A.cs", Bytes("external")); }
        });
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => sut.RollbackAsync(token, lease, CancellationToken.None));
        Assert.True(injected);
        Assert.Equal(Bytes("external"), File.ReadAllBytes(PathFor("A.cs")));
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        testCompleted = true;
    }

    [Fact]
    public async Task Rollback_RechecksBeforeDeletingCreatedFile()
    {
        var token = await Apply(Change(PatchOperation.Create, "A.cs", null, "after"));
        using var lease = new CallbackLease(call => { if (call == 3) Write("A.cs", Bytes("external")); });
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => sut.RollbackAsync(token, lease, CancellationToken.None));
        Assert.Equal(Bytes("external"), File.ReadAllBytes(PathFor("A.cs")));
        testCompleted = true;
    }

    [Fact]
    public async Task LegacyTokenWithoutAppliedEvidence_IsRejectedWithoutMutation()
    {
        Write("A.cs", Bytes("external"));
        var token = new PatchRollbackToken { ProjectPath = root, Snapshots = [new FileSnapshot { RelativePath = "A.cs", Existed = true, Content = Bytes("before") }] };
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => sut.RollbackAsync(token, CancellationToken.None));
        Assert.Equal(Bytes("external"), File.ReadAllBytes(PathFor("A.cs")));
        testCompleted = true;
    }

    [Fact]
    public async Task PreCanceledRollback_DoesNotMutate()
    {
        var token = await Apply(Change(PatchOperation.Create, "A.cs", null, "after"));
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.RollbackAsync(token, cancellation.Token));
        Assert.Equal(Bytes("after"), File.ReadAllBytes(PathFor("A.cs")));
        testCompleted = true;
    }

    [Fact]
    public async Task LeaseLostBeforeRollback_DoesNotMutate()
    {
        var token = await Apply(Change(PatchOperation.Create, "A.cs", null, "after"));
        using var lease = new CallbackLease(_ => throw new ProjectLockLeaseLostException("test lease lost"));
        await Assert.ThrowsAsync<ProjectLockLeaseLostException>(() => sut.RollbackAsync(token, lease, CancellationToken.None));
        Assert.Equal(Bytes("after"), File.ReadAllBytes(PathFor("A.cs")));
        testCompleted = true;
    }

    private Task<PatchRollbackToken> Apply(params FilePatch[] changes) => sut.ApplyAsync(root, new CodePatch { Changes = [.. changes] }, ["**"], CancellationToken.None);
    private static FilePatch Change(PatchOperation operation, string path, string? before, string? after) => new()
    { Operation = operation, FilePath = path, OriginalContent = before, OriginalContentHash = before is null ? null : Convert.ToHexString(SHA256.HashData(Bytes(before))), NewContent = after };
    private string PathFor(string name) => Path.Combine(root, name);
    private void Write(string name, byte[] bytes) => File.WriteAllBytes(PathFor(name), bytes);
    private static byte[] Bytes(string text) => new UTF8Encoding(false).GetBytes(text);
    public void Dispose()
    {
        try
        {
            if (Directory.Exists(root))
            {
                Console.WriteLine("PATCH457 " + JsonSerializer.Serialize(new { root, files = Directory.GetFiles(root).Order().Select(path => new { path, length = new FileInfo(path).Length, sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) }).ToArray() }));
            }
        }
        finally
        {
            if (testCompleted && Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
    private sealed class CallbackLease(Action<int> callback) : IProjectLockLease, IDisposable
    {
        private int calls;
        public CancellationToken LeaseLostToken => CancellationToken.None;
        public ValueTask EnsureActiveAsync(CancellationToken token) { token.ThrowIfCancellationRequested(); callback(++calls); return ValueTask.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Dispose() { }
    }
}
