using CodingAgent.Api.CommitRetention;
using CodingAgent.Api.Configuration;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerRetainedGitReferenceStoreTests
{
    private static readonly DateTimeOffset Now =
        DateTimeOffset.Parse("2026-08-28T04:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Constructor_RejectsMissingConnectionString(string connectionString)
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            new SqlServerRetainedGitReferenceStore(connectionString, new AgentCommitRetentionOptions()));

        Assert.Equal("connectionString", exception.ParamName);
        Assert.Contains("connection string is required", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Constructor_RejectsNullOptions()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new SqlServerRetainedGitReferenceStore("Server=localhost", null!));
    }

    [Fact]
    public async Task RegisterAsync_RejectsNonCanonicalOrUnsafeDefinitionBeforeOpeningSqlConnection()
    {
        var store = CreateStore();
        var valid = CreateDefinition();
        var invalid = new RetainedGitReferenceDefinition[]
        {
            valid with { RetentionId = Guid.Empty },
            valid with { JobId = Guid.Empty },
            valid with { RunId = Guid.Empty },
            valid with { RunAttemptId = Guid.Empty },
            valid with { WorkspaceId = Guid.Empty },
            valid with { WorkspaceGeneration = Guid.Empty },
            valid with { RepositoryIdentity = new string('A', 64) },
            valid with { RepositoryIdentity = new string('a', 63) },
            valid with { SourceLockIdentity = " " },
            valid with { SourceLockIdentity = "source\nidentity" },
            valid with { SourceLockIdentity = new string('s', 513) },
            valid with { ReferenceName = "refs/tags/agent/test" },
            valid with { ReferenceName = "refs/heads/agent/\u0001test" },
            valid with { ReferenceName = "refs/heads/" + new string('a', 758) },
            valid with { ExpectedObjectId = new string('B', 40) },
            valid with { ExpectedObjectId = new string('b', 39) },
            valid with { ExpiresAt = valid.CreatedAt },
            valid with { ExpiresAt = valid.CreatedAt.AddTicks(-1) }
        };

        foreach (var definition in invalid)
        {
            var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
                store.RegisterAsync(definition, CancellationToken.None));
            Assert.Equal("value", exception.ParamName);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(501)]
    public async Task ListReadyAsync_RejectsPageOutsideSqlBoundBeforeOpeningConnection(int pageSize)
    {
        var store = CreateStore();

        var exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.ListReadyAsync(null, Now, pageSize, CancellationToken.None));

        Assert.Equal("pageSize", exception.ParamName);
    }

    [Fact]
    public async Task ClaimDeletion_RejectsInvalidIdentityAndRecoveryDeadlineBeforeOpeningConnection()
    {
        var store = CreateStore();

        Assert.Equal("id", (await Assert.ThrowsAsync<ArgumentException>(() =>
            store.TryClaimDeletionAsync(Guid.Empty, 0, Now, Now.AddSeconds(1), CancellationToken.None))).ParamName);
        Assert.Equal("revision", (await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.TryClaimDeletionAsync(Guid.NewGuid(), -1, Now, Now.AddSeconds(1), CancellationToken.None))).ParamName);
        Assert.Equal("dispatchRecoveryAt", (await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.TryClaimDeletionAsync(Guid.NewGuid(), 0, Now, Now, CancellationToken.None))).ParamName);
    }

    [Fact]
    public async Task Retry_RejectsInvalidDeadlineAndFailureCodeBeforeOpeningConnection()
    {
        var store = CreateStore();

        Assert.Equal("nextAttemptAt", (await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.TryScheduleRetryAsync(Guid.NewGuid(), 0, Now, Now, "failed", CancellationToken.None))).ParamName);
        foreach (var code in new[] { "", " ", "bad\ncode", new string('x', 129) })
        {
            var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
                store.TryScheduleRetryAsync(
                    Guid.NewGuid(), 0, Now, Now.AddSeconds(1), code, CancellationToken.None));
            Assert.Equal("code", exception.ParamName);
        }
    }

    [Fact]
    public async Task TerminalTransitions_RejectUnsafeCodesBeforeOpeningConnection()
    {
        var store = CreateStore();

        foreach (var code in new[] { "", " ", "bad\tcode", new string('x', 129) })
        {
            Assert.Equal("code", (await Assert.ThrowsAsync<ArgumentException>(() =>
                store.TryCompleteAsync(Guid.NewGuid(), 0, Now, code, CancellationToken.None))).ParamName);
            Assert.Equal("code", (await Assert.ThrowsAsync<ArgumentException>(() =>
                store.TryMarkManualRecoveryAsync(Guid.NewGuid(), 0, Now, code, CancellationToken.None))).ParamName);
        }
    }

    [Fact]
    public async Task GetHealthAsync_RejectsNonPositiveBoundBeforeOpeningConnection()
    {
        var store = CreateStore();

        var exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.GetHealthAsync(Now, 0, CancellationToken.None));

        Assert.Equal("readyCountLimit", exception.ParamName);
    }

    private static SqlServerRetainedGitReferenceStore CreateStore() =>
        new(
            "Server=127.0.0.1,1;Database=CodingAgent;User Id=test;Password=not-used;Encrypt=false;Connect Timeout=1",
            new AgentCommitRetentionOptions { CommandTimeoutSeconds = 1 });

    private static RetainedGitReferenceDefinition CreateDefinition() =>
        new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            new string('a', 64),
            "tenant/repository",
            "refs/heads/agent/test",
            new string('b', 40),
            Now.AddHours(1),
            Now);
}
