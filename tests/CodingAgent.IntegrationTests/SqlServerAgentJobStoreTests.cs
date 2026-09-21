using System.Collections.Concurrent;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerAgentJobStoreTests(SqlServerAgentJobStoreDatabase database)
{
    [Fact]
    public void Store_AdvertisesDistributedLeases()
    {
        var store = CreateStore("Server=invalid;Initial Catalog=invalid;Connect Timeout=1");
        Assert.True(store.SupportsDistributedLeases);
    }

    [Fact]
    public void Store_RejectsInvalidDeploymentRouteBeforeOpeningConnection()
    {
        var exception = Assert.Throws<ArgumentException>(() => CreateStore(
            "Server=invalid;Initial Catalog=invalid;Connect Timeout=1",
            deploymentRoute: new AgentDeploymentRouteIdentity(2, new string('A', 64))));

        Assert.Equal("deploymentRoute", exception.ParamName);
        Assert.DoesNotContain(new string('A', 64), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TryCreate_RejectsRequestOwnerMismatchBeforeOpeningConnection()
    {
        var owner = new AgentResourceOwner(new string('a', 64), new string('b', 64));
        var snapshot = CreateSnapshot("request-owner-mismatch") with { Owner = owner };
        var store = CreateStore("Server=invalid;Initial Catalog=invalid;Connect Timeout=1");

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => store.TryCreateAsync(snapshot, 1, CancellationToken.None));

        Assert.Contains("request resource owner", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TryCreate_RejectsResultOwnerMismatchBeforeOpeningConnection()
    {
        var owner = new AgentResourceOwner(new string('a', 64), new string('b', 64));
        var snapshot = CreateSnapshot("result-owner-mismatch") with { Owner = owner };
        snapshot.Job.Request.ResourceOwner = owner;
        snapshot.Job.Result = new AgentRunResult();
        var store = CreateStore("Server=invalid;Initial Catalog=invalid;Connect Timeout=1");

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => store.TryCreateAsync(snapshot, 1, CancellationToken.None));

        Assert.Contains("result resource owner", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TryCreate_RejectsDecisionIdempotencyBeforeOpeningConnection()
    {
        var snapshot = CreateSnapshot("preloaded-decision-idempotency") with
        {
            DecisionIdempotency = new AgentJobDecisionIdempotency(
                Sha256Hex("preloaded-decision-key"),
                Sha256Hex("preloaded-decision-request"))
        };
        var store = CreateStore("Server=invalid;Initial Catalog=invalid;Connect Timeout=1");

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => store.TryCreateAsync(snapshot, 1, CancellationToken.None));

        Assert.Equal("snapshot", exception.ParamName);
        Assert.Contains("new job", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("decision idempotency", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TrySubmitDecision_RejectsDecisionIdempotencyBeforeOpeningConnection()
    {
        var snapshot = CreateSnapshot("legacy-submit-decision-idempotency");
        snapshot.Job.Status = AgentJobStatus.ApprovalIntegrating;
        snapshot = snapshot with
        {
            DecisionIdempotency = new AgentJobDecisionIdempotency(
                Sha256Hex("legacy-submit-decision-key"),
                Sha256Hex("legacy-submit-decision-request"))
        };
        var store = CreateStore("Server=invalid;Initial Catalog=invalid;Connect Timeout=1");

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => store.TrySubmitDecisionAsync(snapshot, CancellationToken.None));

        Assert.Equal("snapshot", exception.ParamName);
        Assert.Contains("SubmitDecisionAsync", exception.Message, StringComparison.Ordinal);
        Assert.Contains("legacy decision", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TryBeginDecision_RejectsDecisionIdempotencyBeforeOpeningConnection()
    {
        var snapshot = CreateSnapshot("legacy-begin-decision-idempotency");
        snapshot.Job.Status = AgentJobStatus.Rejecting;
        snapshot = snapshot with
        {
            DecisionIdempotency = new AgentJobDecisionIdempotency(
                Sha256Hex("legacy-begin-decision-key"),
                Sha256Hex("legacy-begin-decision-request"))
        };
        var store = CreateStore("Server=invalid;Initial Catalog=invalid;Connect Timeout=1");

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => store.TryBeginDecisionAsync(
                snapshot,
                "legacy-decision-worker",
                TimeSpan.FromSeconds(30),
                CancellationToken.None));

        Assert.Equal("snapshot", exception.ParamName);
        Assert.Contains("SubmitDecisionAsync", exception.Message, StringComparison.Ordinal);
        Assert.Contains("legacy decision", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadOnlyStore_RejectsMutationBeforeOpeningConnection()
    {
        var store = CreateReadOnlyStore("Server=invalid;Initial Catalog=invalid;Connect Timeout=1");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.SaveAsync(CreateSnapshot("must-not-write"), CancellationToken.None));

        Assert.Contains("read-only", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_LegacyJsonImportWithoutExplicitOwner_FailsClosed()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var legacyPath = Path.Combine(
            Path.GetTempPath(),
            "CodingAgent",
            "sql-store-legacy-owner-required-tests",
            Guid.NewGuid().ToString("N"));
        try
        {
            var legacy = new FileAgentJobStore(
                legacyPath,
                NullLogger<FileAgentJobStore>.Instance);
            await legacy.InitializeAsync(CancellationToken.None);
            await legacy.SaveAsync(CreateSnapshot("legacy-owner-required"), CancellationToken.None);

            var store = CreateImportingStore(
                database.ConnectionString!,
                legacyPath,
                configureLegacyImportOwner: false);
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.InitializeAsync(CancellationToken.None));

            Assert.Contains("AgentJobs:LegacyJsonImportOwner", exception.Message, StringComparison.Ordinal);
            Assert.Contains("canonical lowercase SHA-256", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, await CountJobsAsync(database.ConnectionString!));
        }
        finally
        {
            if (Directory.Exists(legacyPath)) Directory.Delete(legacyPath, recursive: true);
        }
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_LegacyRetryImport_IsAtomicAndParentFirst()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var legacyPath = Path.Combine(
            Path.GetTempPath(),
            "CodingAgent",
            "sql-store-legacy-lineage-tests",
            Guid.NewGuid().ToString("N"));
        try
        {
            var legacy = new FileAgentJobStore(
                legacyPath,
                NullLogger<FileAgentJobStore>.Instance);
            await legacy.InitializeAsync(CancellationToken.None);
            var parentJobId = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
            var childJobId = Guid.Parse("00000000-0000-0000-0000-000000000001");
            var parent = CreateSnapshot("legacy-parent", jobId: parentJobId);
            parent.Job.Status = AgentJobStatus.Succeeded;
            parent.Job.RunStatus = AgentRunStatus.Succeeded;
            parent.Job.CompletedAt = DateTimeOffset.UtcNow;
            await legacy.SaveAsync(parent, CancellationToken.None);
            var child = CreateSnapshot(
                "legacy-child",
                parentJobId: parentJobId,
                attempt: 2,
                jobId: childJobId);
            await legacy.SaveAsync(child, CancellationToken.None);

            var fileOrder = await legacy.LoadAsync(CancellationToken.None);
            Assert.Equal(childJobId, fileOrder[0].Job.JobId);

            var importOwner = new AgentResourceOwner(new string('1', 64), new string('2', 64));
            var store = CreateImportingStore(database.ConnectionString!, legacyPath, importOwner);
            await store.InitializeAsync(CancellationToken.None);

            var imported = await store.LoadAsync(CancellationToken.None);
            Assert.Equal(2, imported.Count);
            Assert.All(imported, snapshot =>
            {
                Assert.Equal(importOwner, snapshot.Owner);
                Assert.Equal(importOwner, snapshot.Job.Request.ResourceOwner);
            });
            var importedChild = Assert.Single(imported, item => item.Job.JobId == childJobId);
            Assert.Equal(parentJobId, importedChild.Job.ParentJobId);
            Assert.Equal(2, importedChild.Job.Attempt);
        }
        finally
        {
            if (Directory.Exists(legacyPath)) Directory.Delete(legacyPath, recursive: true);
        }
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_LegacyImportFailure_RollsBackEntireBatch()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        await ExecuteSqlAsync(database.ConnectionString!, """
            CREATE TRIGGER agent.TR_AgentJobs_TestFailSecondLegacyInsert
            ON agent.AgentJobs
            AFTER INSERT
            AS
            BEGIN
                SET NOCOUNT ON;
                IF (SELECT COUNT_BIG(*) FROM agent.AgentJobs) > 1
                    THROW 51999, 'Injected legacy import failure.', 1;
            END;
            """);
        var legacyPath = Path.Combine(
            Path.GetTempPath(),
            "CodingAgent",
            "sql-store-legacy-atomic-tests",
            Guid.NewGuid().ToString("N"));
        try
        {
            var legacy = new FileAgentJobStore(
                legacyPath,
                NullLogger<FileAgentJobStore>.Instance);
            await legacy.InitializeAsync(CancellationToken.None);
            await legacy.SaveAsync(
                CreateSnapshot(
                    "legacy-first",
                    jobId: Guid.Parse("00000000-0000-0000-0000-000000000001")),
                CancellationToken.None);
            await legacy.SaveAsync(
                CreateSnapshot(
                    "legacy-second",
                    jobId: Guid.Parse("00000000-0000-0000-0000-000000000002")),
                CancellationToken.None);

            var store = CreateImportingStore(database.ConnectionString!, legacyPath);
            var exception = await Assert.ThrowsAsync<SqlException>(
                () => store.InitializeAsync(CancellationToken.None));

            Assert.Equal(51999, exception.Number);
            Assert.Equal(0L, await CountJobsAsync(database.ConnectionString!));
        }
        finally
        {
            if (Directory.Exists(legacyPath)) Directory.Delete(legacyPath, recursive: true);
        }
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_LegacyDecisionIdempotencyImport_PreservesDurableReplayIdentity()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var legacyPath = Path.Combine(
            Path.GetTempPath(),
            "CodingAgent",
            "sql-store-legacy-decision-idempotency-tests",
            Guid.NewGuid().ToString("N"));
        try
        {
            var legacy = new FileAgentJobStore(
                legacyPath,
                NullLogger<FileAgentJobStore>.Instance);
            await legacy.InitializeAsync(CancellationToken.None);
            var snapshot = CreateSnapshot("legacy decision idempotency");
            await legacy.SaveAsync(snapshot, CancellationToken.None);
            snapshot.Job.Status = AgentJobStatus.AwaitingApproval;
            await legacy.SaveAsync(snapshot, CancellationToken.None);

            var idempotency = new AgentJobDecisionIdempotency(
                Sha256Hex("legacy-decision-principal-key"),
                Sha256Hex("legacy-decision-request"));
            var candidate = Assert.IsType<AgentJobSnapshot>(
                (await legacy.LoadAsync(CancellationToken.None)).Single(
                    item => item.Job.JobId == snapshot.Job.JobId));
            EnsurePreparedDecisionCheckpoint(candidate);
            candidate.Job.Status = AgentJobStatus.ApprovalIntegrating;
            candidate.Job.LastEventSequence = 2;
            candidate.Events.Add(CreateEvent(candidate.Job.JobId, 2, "legacy approve intent"));
            candidate = candidate with { DecisionIdempotency = idempotency };
            var fileSubmission = await legacy.SubmitDecisionAsync(
                new AgentJobDecisionSubmission(
                    candidate.Job.JobId,
                    candidate.Owner,
                    idempotency,
                    candidate),
                CancellationToken.None);
            Assert.Equal(AgentJobDecisionDisposition.Submitted, fileSubmission.Disposition);

            var store = CreateImportingStore(database.ConnectionString!, legacyPath);
            await store.InitializeAsync(CancellationToken.None);

            var imported = Assert.IsType<AgentJobSnapshot>(await store.LoadJobAsync(
                candidate.Job.JobId,
                CancellationToken.None));
            Assert.Equal(idempotency, imported.DecisionIdempotency);
            Assert.Equal(AgentJobStatus.ApprovalIntegrating, imported.Job.Status);
            Assert.Equal([1L, 2L], imported.Events.Select(item => item.Sequence).ToArray());

            var replay = await store.SubmitDecisionAsync(
                new AgentJobDecisionSubmission(
                    candidate.Job.JobId,
                    imported.Owner,
                    idempotency,
                    Candidate: null),
                CancellationToken.None);
            Assert.Equal(AgentJobDecisionDisposition.ExactReplay, replay.Disposition);
            Assert.Equal(idempotency, replay.Snapshot?.DecisionIdempotency);

            var row = await ReadDecisionPersistenceAsync(
                database.ConnectionString!,
                candidate.Job.JobId);
            Assert.Equal(idempotency.KeyHash, row.KeyHash);
            Assert.Equal(idempotency.RequestHash, row.RequestHash);
        }
        finally
        {
            if (Directory.Exists(legacyPath)) Directory.Delete(legacyPath, recursive: true);
        }
    }

    [SqlServerConfiguredFact]
    public async Task StartupProjection_ExcludesTerminalHistory_AndKeepsOnlyRecentEvents()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!, maxEventsPerJob: 2);
        await store.InitializeAsync(CancellationToken.None);

        var active = CreateSnapshot("active-1");
        for (var sequence = 2; sequence <= 4; sequence++)
            active.Events.Add(CreateEvent(active.Job.JobId, sequence, $"active-{sequence}"));
        active.Job.LastEventSequence = 4;
        Assert.True(await store.TryCreateAsync(active, 10, CancellationToken.None));

        var terminal = CreateSnapshot("terminal-1");
        for (var sequence = 2; sequence <= 4; sequence++)
            terminal.Events.Add(CreateEvent(terminal.Job.JobId, sequence, $"terminal-{sequence}"));
        terminal.Job.LastEventSequence = 4;
        Assert.True(await store.TryCreateAsync(terminal, 10, CancellationToken.None));
        terminal.Job.Status = AgentJobStatus.Succeeded;
        terminal.Job.RunStatus = AgentRunStatus.Succeeded;
        await store.SaveAsync(terminal, CancellationToken.None);

        var fullHistory = await store.LoadAsync(CancellationToken.None);
        Assert.Equal(2, fullHistory.Count);
        Assert.All(fullHistory, snapshot => Assert.Equal(4, snapshot.Events.Count));

        var startup = Assert.Single(await store.LoadStartupAsync(CancellationToken.None));
        Assert.Equal(active.Job.JobId, startup.Job.JobId);
        Assert.Equal([3L, 4L], startup.Events.Select(item => item.Sequence));
    }

    [SqlServerConfiguredFact]
    public async Task EventPage_ReadsBoundedAscendingSliceAndEnforcesOwnerInStorage()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var snapshot = CreateSnapshot("page-1");
        for (var sequence = 2; sequence <= 5; sequence++)
            snapshot.Events.Add(CreateEvent(snapshot.Job.JobId, sequence, $"page-{sequence}"));
        snapshot.Job.LastEventSequence = 5;
        Assert.True(await store.TryCreateAsync(snapshot, 10, CancellationToken.None));

        var page = await store.LoadEventPageAsync(
            snapshot.Job.JobId,
            afterSequence: 1,
            maxCount: 2,
            snapshot.Owner,
            CancellationToken.None);
        var crossOwnerPage = await store.LoadEventPageAsync(
            snapshot.Job.JobId,
            afterSequence: 0,
            maxCount: 10,
            new AgentResourceOwner(snapshot.Owner.TenantIdSha256, new string('c', 64)),
            CancellationToken.None);

        Assert.Equal([2L, 3L], page.Select(item => item.Sequence));
        Assert.Empty(crossOwnerPage);
    }

    [SqlServerConfiguredFact]
    public async Task LoadJob_KeepsOnlyConfiguredRecentEvents()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!, maxEventsPerJob: 2);
        await store.InitializeAsync(CancellationToken.None);
        var snapshot = CreateSnapshot("recent-load");
        for (var sequence = 2; sequence <= 5; sequence++)
            snapshot.Events.Add(CreateEvent(snapshot.Job.JobId, sequence, $"recent-{sequence}"));
        snapshot.Job.LastEventSequence = 5;
        Assert.True(await store.TryCreateAsync(snapshot, 10, CancellationToken.None));

        var loaded = Assert.IsType<AgentJobSnapshot>(
            await store.LoadJobAsync(snapshot.Job.JobId, CancellationToken.None));

        Assert.Equal([4L, 5L], loaded.Events.Select(item => item.Sequence));
        Assert.Equal(5, loaded.Job.LastEventSequence);
    }

    [SqlServerConfiguredFact]
    public async Task ApprovalGitEvidenceV2_RoundTripsThroughSqlPayload()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var snapshot = CreateSnapshot("approval-git-evidence-v2");
        var expected = new ApprovalCheckpoint
        {
            BaseHeadSha = new string('a', 40),
            CommitSha = new string('c', 40),
            CandidateCommitEvidenceVersion = 1,
            CandidateCommitParentSha = new string('a', 40),
            CandidateCommitTreeSha = new string('2', 40),
            CandidateCommitMessageHash = new string('1', 64),
            CandidateCommitPatchSetHash = new string('2', 64),
            CandidateCommitPostTreeHash = new string('3', 64),
            CandidateCommitAffectedPathsHash = new string('4', 64),
            DecisionOperationId = Guid.NewGuid(),
            DecisionStartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            DecisionJournalVersion = 2,
            DecisionExecutionStartedAt = DateTimeOffset.UtcNow,
            DecisionPhase = ApprovalDecisionPhase.RepositoryIntegrated,
            IntegrationHeadSha = new string('d', 40),
            IntegrationCommitEvidenceVersion = 1,
            IntegrationCommitParentSha = new string('a', 40),
            IntegrationCommitTreeSha = new string('2', 40),
            IntegrationCommitMessageHash = new string('5', 64),
            IntegrationCommitIdentityHash = new string('6', 64)
        };
        snapshot.Job.Result = new AgentRunResult { Approval = expected };
        Assert.True(await store.TryCreateAsync(snapshot, 10, CancellationToken.None));

        var loaded = Assert.IsType<AgentJobSnapshot>(
            await store.LoadJobAsync(snapshot.Job.JobId, CancellationToken.None));
        var actual = loaded.Job.Result?.Approval
            ?? throw new Xunit.Sdk.XunitException("Approval checkpoint missing.");

        Assert.Equal(expected.CandidateCommitEvidenceVersion, actual.CandidateCommitEvidenceVersion);
        Assert.Equal(expected.CandidateCommitParentSha, actual.CandidateCommitParentSha);
        Assert.Equal(expected.CandidateCommitTreeSha, actual.CandidateCommitTreeSha);
        Assert.Equal(expected.CandidateCommitMessageHash, actual.CandidateCommitMessageHash);
        Assert.Equal(expected.CandidateCommitPatchSetHash, actual.CandidateCommitPatchSetHash);
        Assert.Equal(expected.CandidateCommitPostTreeHash, actual.CandidateCommitPostTreeHash);
        Assert.Equal(expected.CandidateCommitAffectedPathsHash, actual.CandidateCommitAffectedPathsHash);
        Assert.Equal(expected.DecisionOperationId, actual.DecisionOperationId);
        Assert.Equal(expected.DecisionJournalVersion, actual.DecisionJournalVersion);
        Assert.Equal(expected.IntegrationHeadSha, actual.IntegrationHeadSha);
        Assert.Equal(expected.IntegrationCommitEvidenceVersion, actual.IntegrationCommitEvidenceVersion);
        Assert.Equal(expected.IntegrationCommitParentSha, actual.IntegrationCommitParentSha);
        Assert.Equal(expected.IntegrationCommitTreeSha, actual.IntegrationCommitTreeSha);
        Assert.Equal(expected.IntegrationCommitMessageHash, actual.IntegrationCommitMessageHash);
        Assert.Equal(expected.IntegrationCommitIdentityHash, actual.IntegrationCommitIdentityHash);
    }

    [Fact]
    public void SchemaScript_DefinesLeaseContractIndexesAndMinimalRuntimeRole()
    {
        var script = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());

        Assert.Contains("LeaseOwner nvarchar(200)", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("LeaseExpiresAt datetimeoffset(7)", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("FencingToken bigint", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NextAttemptAt datetimeoffset(7) NULL", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "TenantIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "PrincipalIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CK_AgentJobs_ResourceOwner", script, StringComparison.Ordinal);
        Assert.Contains("UX_AgentJobs_OwnerJobId", script, StringComparison.Ordinal);
        Assert.Contains(
            "ON agent.AgentJobs(JobId, TenantIdSha256, PrincipalIdSha256)",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("FK_AgentJobs_ParentJobOwner", script, StringComparison.Ordinal);
        Assert.Contains(
            "FOREIGN KEY (ParentJobId, TenantIdSha256, PrincipalIdSha256)",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "REFERENCES agent.AgentJobs(JobId, TenantIdSha256, PrincipalIdSha256)",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AgentLegacyOwnerTenantIdSha256", script, StringComparison.Ordinal);
        Assert.Contains("AgentLegacyOwnerPrincipalIdSha256", script, StringComparison.Ordinal);
        Assert.Contains("CK_AgentJobs_NextAttemptAt", script, StringComparison.Ordinal);
        Assert.Contains("IX_AgentJobs_Admission", script, StringComparison.Ordinal);
        Assert.Contains("IX_AgentJobs_Claim", script, StringComparison.Ordinal);
        Assert.Contains("IX_AgentJobs_DecisionClaim", script, StringComparison.Ordinal);
        Assert.Contains("ParentJobId uniqueidentifier NULL", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("IdempotencyKeyHash char(64)", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("IdempotencyRequestHash char(64)", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DeploymentRouteSchemaVersion smallint NULL", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "DeploymentRouteSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CK_AgentJobs_IdempotencyPair", script, StringComparison.Ordinal);
        Assert.Contains("CK_AgentJobs_DeploymentRouteIdentity", script, StringComparison.Ordinal);
        Assert.Contains("DeploymentRouteSchemaVersion = 1", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DeploymentRouteSha256 NOT LIKE '%[^0-9a-f]%'", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("UX_AgentJobs_IdempotencyKeyHash", script, StringComparison.Ordinal);
        Assert.Contains("WHERE IdempotencyKeyHash IS NOT NULL", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("UX_AgentJobs_ParentJobId", script, StringComparison.Ordinal);
        Assert.Contains("WHERE ParentJobId IS NOT NULL", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("duplicate direct successors exist", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CK_AgentJobs_RetryLineage", script, StringComparison.Ordinal);
        Assert.Contains("ISJSON(Payload) = 1", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("JSON_VALUE(Payload, N'$.parentJobId')", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("TRY_CONVERT(int, JSON_VALUE(Payload, N'$.attempt'))", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("FK_AgentJobs_ParentJob", script, StringComparison.Ordinal);
        Assert.Contains(
            "FOREIGN KEY (ParentJobId) REFERENCES agent.AgentJobs(JobId)",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("THROW 51020", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("parent.Status NOT IN (3, 4, 5)", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Status BETWEEN 0 AND 7", script, StringComparison.OrdinalIgnoreCase);
        var normalizedScript = string.Join(
            ' ',
            script.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains(
            "ON agent.AgentJobs( DeploymentRouteSchemaVersion, DeploymentRouteSha256, Status, NextAttemptAt, LeaseExpiresAt, CreatedAt, JobId)",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "ON agent.AgentJobs( DeploymentRouteSchemaVersion, DeploymentRouteSha256, Status, LeaseExpiresAt, UpdatedAt, JobId)",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("coding_agent_runtime", script, StringComparison.Ordinal);
        Assert.Contains("GRANT SELECT, INSERT ON OBJECT::agent.AgentJobs", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("REVOKE UPDATE ON OBJECT::agent.AgentJobs", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "GRANT SELECT, INSERT, UPDATE ON OBJECT::agent.AgentJobs",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "GRANT UPDATE ( Status, Payload, UpdatedAt, CancellationRequested, NextAttemptAt, LeaseOwner, LeaseExpiresAt, FencingToken ) ON OBJECT::agent.AgentJobs TO coding_agent_runtime;",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GRANT CONTROL", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GRANT ALTER", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GRANT DELETE", script, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task SchemaBootstrap_SubmissionAdmissionStartsFrozenWithAudit()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));

        var state = await ReadSubmissionAdmissionStateAsync(connectionString);

        Assert.Equal((byte)1, state.Mode);
        Assert.Equal(1L, state.Version);
        Assert.Equal(1L, state.AuditEventCount);
        Assert.Equal(1L, await CountAdmissionAuditMatchAsync(
            connectionString,
            version: 1,
            mode: 1,
            new string('0', 64),
            new string('0', 64)));
    }

    [SqlServerConfiguredFact]
    public async Task SubmissionAdmissionProcedure_UsesCasValidatesDigestsAndAppendsAudit()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var ticket = Sha256Hex("change-ticket");
        var actor = Sha256Hex("operator");

        await ExecuteSubmissionAdmissionModeChangeAsync(connectionString, 1, 0, ticket, actor);
        var open = await ReadSubmissionAdmissionStateAsync(connectionString);
        Assert.Equal((byte)0, open.Mode);
        Assert.Equal(2L, open.Version);
        Assert.Equal(2L, open.AuditEventCount);
        Assert.Equal(1L, await CountAdmissionAuditMatchAsync(connectionString, 2, 0, ticket, actor));

        await AssertSqlErrorAsync(
            51125,
            () => ExecuteSubmissionAdmissionModeChangeAsync(connectionString, 1, 1, ticket, actor));
        await AssertSqlErrorAsync(
            51126,
            () => ExecuteSubmissionAdmissionModeChangeAsync(connectionString, 2, 0, ticket, actor));
        await AssertSqlErrorAsync(
            51121,
            () => ExecuteSubmissionAdmissionModeChangeAsync(connectionString, 2, 2, ticket, actor));
        await AssertSqlErrorAsync(
            51122,
            () => ExecuteSubmissionAdmissionModeChangeAsync(
                connectionString,
                2,
                1,
                ticket.ToUpperInvariant(),
                actor));
        await AssertSqlErrorAsync(
            51123,
            () => ExecuteSubmissionAdmissionModeChangeAsync(
                connectionString,
                2,
                1,
                ticket,
                actor + "0"));

        await ExecuteSubmissionAdmissionModeChangeAsync(connectionString, 2, 1, ticket, actor);
        var frozen = await ReadSubmissionAdmissionStateAsync(connectionString);
        Assert.Equal((byte)1, frozen.Mode);
        Assert.Equal(3L, frozen.Version);
        Assert.Equal(3L, frozen.AuditEventCount);
        Assert.Equal(1L, await CountAdmissionAuditMatchAsync(connectionString, 3, 1, ticket, actor));
    }

    [SqlServerConfiguredFact]
    public async Task SubmissionAdmission_FrozenBlocksCreateAndIdempotencyReplay()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var store = CreateStore(connectionString);
        await store.InitializeAsync(CancellationToken.None);
        var idempotency = new AgentJobIdempotency(
            Sha256Hex("submission-admission-key"),
            Sha256Hex("submission-admission-request"));
        var snapshot = CreateSnapshot("submission-admission", idempotency);

        var initiallyFrozen = await store.TryCreateIdempotentAsync(snapshot, 10, CancellationToken.None);
        Assert.Equal(AgentJobCreateDisposition.AdmissionDenied, initiallyFrozen.Disposition);

        await ExecuteSubmissionAdmissionModeChangeAsync(
            connectionString,
            1,
            0,
            Sha256Hex("open-ticket"),
            Sha256Hex("open-operator"));
        var created = await store.TryCreateIdempotentAsync(snapshot, 10, CancellationToken.None);
        Assert.Equal(AgentJobCreateDisposition.Created, created.Disposition);

        await ExecuteSubmissionAdmissionModeChangeAsync(
            connectionString,
            2,
            1,
            Sha256Hex("freeze-ticket"),
            Sha256Hex("freeze-operator"));
        var replay = await store.TryCreateIdempotentAsync(
            CreateSnapshot("submission-admission-replay", idempotency),
            10,
            CancellationToken.None);
        var newSubmission = await store.TryCreateIdempotentAsync(
            CreateSnapshot("submission-admission-new"),
            10,
            CancellationToken.None);

        Assert.Equal(AgentJobCreateDisposition.AdmissionDenied, replay.Disposition);
        Assert.Equal(AgentJobCreateDisposition.AdmissionDenied, newSubmission.Disposition);
        Assert.Equal(1L, await CountJobsAsync(connectionString));
    }

    [SqlServerConfiguredFact]
    public async Task SubmissionAdmission_FreezeLinearizesBeforeConcurrentCreate()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await ExecuteSubmissionAdmissionModeChangeAsync(
            connectionString,
            1,
            0,
            Sha256Hex("race-open-ticket"),
            Sha256Hex("race-open-operator"));
        var store = CreateStore(connectionString);
        await store.InitializeAsync(CancellationToken.None);

        await using var operatorConnection = new SqlConnection(connectionString);
        await operatorConnection.OpenAsync();
        await using var operatorTransaction = (SqlTransaction)await operatorConnection.BeginTransactionAsync();
        await ExecuteSubmissionAdmissionModeChangeAsync(
            operatorConnection,
            operatorTransaction,
            2,
            1,
            Sha256Hex("race-freeze-ticket"),
            Sha256Hex("race-freeze-operator"));

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var createTask = store.TryCreateIdempotentAsync(
            CreateSnapshot("freeze-create-race"),
            10,
            cancellation.Token);
        var firstCompletion = await Task.WhenAny(createTask, Task.Delay(250, cancellation.Token));
        Assert.NotSame(createTask, firstCompletion);

        await operatorTransaction.CommitAsync(cancellation.Token);
        var result = await createTask.WaitAsync(TimeSpan.FromSeconds(10), cancellation.Token);

        Assert.Equal(AgentJobCreateDisposition.AdmissionDenied, result.Disposition);
        Assert.Equal(0L, await CountJobsAsync(connectionString));
        var state = await ReadSubmissionAdmissionStateAsync(connectionString);
        Assert.Equal((byte)1, state.Mode);
        Assert.Equal(3L, state.Version);
    }
    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsLegacySchemaWithoutLeaseColumns()
    {
        database.RequireAvailable();
        var legacyConnection = await database.CreateDatabaseAsync("""
            CREATE SCHEMA agent AUTHORIZATION dbo;
            GO
            CREATE TABLE agent.AgentJobs
            (
                JobId uniqueidentifier NOT NULL CONSTRAINT PK_AgentJobs PRIMARY KEY,
                Payload nvarchar(max) NOT NULL,
                UpdatedAt datetimeoffset(7) NOT NULL
            );
            CREATE TABLE agent.AgentJobEvents
            (
                JobId uniqueidentifier NOT NULL,
                Sequence bigint NOT NULL,
                Payload nvarchar(max) NOT NULL,
                CreatedAt datetimeoffset(7) NOT NULL,
                CONSTRAINT PK_AgentJobEvents PRIMARY KEY (JobId, Sequence)
            );
            """);
        var store = CreateStore(legacyConnection);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.InitializeAsync(CancellationToken.None));

        Assert.Contains("docs/sql-server-schema.sql", exception.Message, StringComparison.Ordinal);
        Assert.Contains("LeaseOwner", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsMissingResourceOwnerConstraint()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        await ExecuteSqlAsync(connectionString, """
            ALTER TABLE agent.AgentJobs DROP CONSTRAINT CK_AgentJobs_ResourceOwner;
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("CHECK_CONSTRAINT:AgentJobs:CK_AgentJobs_ResourceOwner", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsDisabledOrUntrustedResourceOwnerConstraint()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        await ExecuteSqlAsync(connectionString, """
            ALTER TABLE agent.AgentJobs NOCHECK CONSTRAINT CK_AgentJobs_ResourceOwner;
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("CK_AgentJobs_ResourceOwner", exception.Message, StringComparison.Ordinal);
        Assert.Contains("must be enabled", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("must be trusted", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsSameNamedResourceOwnerConstraintWithWrongDefinition()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        await ExecuteSqlAsync(connectionString, """
            ALTER TABLE agent.AgentJobs DROP CONSTRAINT CK_AgentJobs_ResourceOwner;
            ALTER TABLE agent.AgentJobs WITH CHECK
                ADD CONSTRAINT CK_AgentJobs_ResourceOwner CHECK
                (
                    LEN(TenantIdSha256) = 64 AND
                    LEN(PrincipalIdSha256) = 64
                );
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("CK_AgentJobs_ResourceOwner", exception.Message, StringComparison.Ordinal);
        Assert.Contains("incompatible definition", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsOwnerJobIndexWithWrongDefinition()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        await ExecuteSqlAsync(connectionString, """
            ALTER TABLE agent.AgentJobs DROP CONSTRAINT FK_AgentJobs_ParentJobOwner;
            DROP INDEX UX_AgentJobs_OwnerJobId ON agent.AgentJobs;
            CREATE UNIQUE NONCLUSTERED INDEX UX_AgentJobs_OwnerJobId
                ON agent.AgentJobs(TenantIdSha256, PrincipalIdSha256, JobId);
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("UX_AgentJobs_OwnerJobId", exception.Message, StringComparison.Ordinal);
        Assert.Contains("JobId, TenantIdSha256, PrincipalIdSha256", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsParentOwnerForeignKeyWithWrongDefinition()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        await ExecuteSqlAsync(connectionString, """
            ALTER TABLE agent.AgentJobs DROP CONSTRAINT FK_AgentJobs_ParentJobOwner;
            ALTER TABLE agent.AgentJobs WITH CHECK
                ADD CONSTRAINT FK_AgentJobs_ParentJobOwner
                FOREIGN KEY (ParentJobId) REFERENCES agent.AgentJobs(JobId);
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("FK_AgentJobs_ParentJobOwner", exception.Message, StringComparison.Ordinal);
        Assert.Contains("ParentJobId, TenantIdSha256, PrincipalIdSha256", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsNullableResourceOwnerColumn()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        await ExecuteSqlAsync(connectionString, """
            ALTER TABLE agent.AgentJobs DROP CONSTRAINT FK_AgentJobs_ParentJobOwner;
            DROP INDEX UX_AgentJobs_OwnerJobId ON agent.AgentJobs;
            ALTER TABLE agent.AgentJobs DROP CONSTRAINT CK_AgentJobs_ResourceOwner;
            ALTER TABLE agent.AgentJobs ALTER COLUMN TenantIdSha256
                char(64) COLLATE Latin1_General_100_BIN2 NULL;
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("agent.AgentJobs.TenantIdSha256 expected", exception.Message, StringComparison.Ordinal);
        Assert.Contains("NOT NULL", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsResourceOwnerColumnWithWrongCollation()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        await ExecuteSqlAsync(connectionString, """
            ALTER TABLE agent.AgentJobs DROP CONSTRAINT FK_AgentJobs_ParentJobOwner;
            DROP INDEX UX_AgentJobs_OwnerJobId ON agent.AgentJobs;
            DROP INDEX UX_AgentJobs_DecisionIdempotencyKeyHash ON agent.AgentJobs;
            ALTER TABLE agent.AgentJobs DROP CONSTRAINT CK_AgentJobs_ResourceOwner;
            ALTER TABLE agent.AgentJobs ALTER COLUMN PrincipalIdSha256
                char(64) COLLATE Latin1_General_100_CI_AS NOT NULL;
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("agent.AgentJobs.PrincipalIdSha256 expected", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Latin1_General_100_BIN2", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsSameNamedIdempotencyIndexWithWrongDefinition()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        await ExecuteSqlAsync(connectionString, """
            DROP INDEX UX_AgentJobs_IdempotencyKeyHash ON agent.AgentJobs;
            CREATE NONCLUSTERED INDEX UX_AgentJobs_IdempotencyKeyHash
                ON agent.AgentJobs(Status)
                WHERE Status IS NOT NULL;
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("UX_AgentJobs_IdempotencyKeyHash", exception.Message, StringComparison.Ordinal);
        Assert.Contains("must be unique", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("only key column", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredTheory]
    [InlineData("non-unique", "must be unique")]
    [InlineData("wrong-filter", "must filter")]
    [InlineData("wrong-key", "only key column")]
    [InlineData("disabled", "must be enabled")]
    public async Task Initialize_RejectsRetrySuccessorIndexDrift(
        string drift,
        string expectedMessage)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        var mutation = drift switch
        {
            "non-unique" => """
                DROP INDEX UX_AgentJobs_ParentJobId ON agent.AgentJobs;
                CREATE NONCLUSTERED INDEX UX_AgentJobs_ParentJobId
                    ON agent.AgentJobs(ParentJobId)
                    INCLUDE (JobId)
                    WHERE ParentJobId IS NOT NULL;
                """,
            "wrong-filter" => """
                DROP INDEX UX_AgentJobs_ParentJobId ON agent.AgentJobs;
                CREATE UNIQUE NONCLUSTERED INDEX UX_AgentJobs_ParentJobId
                    ON agent.AgentJobs(ParentJobId)
                    INCLUDE (JobId)
                    WHERE ParentJobId IS NULL;
                """,
            "wrong-key" => """
                DROP INDEX UX_AgentJobs_ParentJobId ON agent.AgentJobs;
                CREATE UNIQUE NONCLUSTERED INDEX UX_AgentJobs_ParentJobId
                    ON agent.AgentJobs(JobId)
                    INCLUDE (ParentJobId)
                    WHERE ParentJobId IS NOT NULL;
                """,
            "disabled" => """
                ALTER INDEX UX_AgentJobs_ParentJobId ON agent.AgentJobs DISABLE;
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(drift), drift, null)
        };
        await ExecuteSqlAsync(connectionString, mutation);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("UX_AgentJobs_ParentJobId", exception.Message, StringComparison.Ordinal);
        Assert.Contains(expectedMessage, exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredTheory]
    [InlineData("disabled", "enabled")]
    [InlineData("untrusted", "trusted")]
    [InlineData("wrong-definition", "ParentJobId")]
    public async Task Initialize_RejectsRetryParentForeignKeyDrift(
        string drift,
        string expectedMessage)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        var mutation = drift switch
        {
            "disabled" => """
                ALTER TABLE agent.AgentJobs NOCHECK CONSTRAINT FK_AgentJobs_ParentJob;
                """,
            "untrusted" => """
                ALTER TABLE agent.AgentJobs NOCHECK CONSTRAINT FK_AgentJobs_ParentJob;
                ALTER TABLE agent.AgentJobs CHECK CONSTRAINT FK_AgentJobs_ParentJob;
                """,
            "wrong-definition" => """
                ALTER TABLE agent.AgentJobs DROP CONSTRAINT FK_AgentJobs_ParentJob;
                ALTER TABLE agent.AgentJobs WITH CHECK ADD CONSTRAINT FK_AgentJobs_ParentJob
                    FOREIGN KEY (JobId) REFERENCES agent.AgentJobs(JobId);
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(drift), drift, null)
        };
        await ExecuteSqlAsync(connectionString, mutation);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("FK_AgentJobs_ParentJob", exception.Message, StringComparison.Ordinal);
        Assert.Contains(expectedMessage, exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsSameNamedRetryLineageConstraintWithWrongDefinition()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        await ExecuteSqlAsync(connectionString, """
            ALTER TABLE agent.AgentJobs DROP CONSTRAINT CK_AgentJobs_RetryLineage;
            ALTER TABLE agent.AgentJobs WITH CHECK ADD CONSTRAINT CK_AgentJobs_RetryLineage CHECK
            (
                ISJSON(Payload) = 1
            );
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("CK_AgentJobs_RetryLineage", exception.Message, StringComparison.Ordinal);
        Assert.Contains("incompatible definition", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsDisabledOrUntrustedRetryLineageConstraint()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        await ExecuteSqlAsync(connectionString, """
            ALTER TABLE agent.AgentJobs NOCHECK CONSTRAINT CK_AgentJobs_RetryLineage;
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("CK_AgentJobs_RetryLineage", exception.Message, StringComparison.Ordinal);
        Assert.True(
            exception.Message.Contains("enabled", StringComparison.OrdinalIgnoreCase) ||
            exception.Message.Contains("trusted", StringComparison.OrdinalIgnoreCase));
    }

    [SqlServerConfiguredTheory]
    [InlineData("nonterminal")]
    [InlineData("attempt-gap")]
    public async Task Initialize_RejectsPersistedRetryTopologyDrift(string drift)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        await ExecuteSubmissionAdmissionModeChangeAsync(
            connectionString,
            expectedVersion: 1,
            newMode: 0,
            Sha256Hex("topology-admission-ticket"),
            Sha256Hex("topology-admission-actor"));
        var store = CreateStore(connectionString);
        await store.InitializeAsync(CancellationToken.None);
        var parent = CreateSnapshot("topology-parent");
        Assert.True(await store.TryCreateAsync(parent, 10, CancellationToken.None));
        await MarkSucceededAsync(store, parent);
        var child = CreateSnapshot("topology-child", parentJobId: parent.Job.JobId, attempt: 2);
        Assert.Equal(
            AgentJobCreateDisposition.Created,
            (await store.TryCreateIdempotentAsync(child, 10, CancellationToken.None)).Disposition);

        var mutation = drift switch
        {
            "nonterminal" => $"""
                UPDATE agent.AgentJobs
                SET Status = {(int)AgentJobStatus.Queued}
                WHERE JobId = '{parent.Job.JobId:D}';
                """,
            "attempt-gap" => $"""
                UPDATE agent.AgentJobs
                SET Payload = JSON_MODIFY(Payload, N'$.attempt', 3)
                WHERE JobId = '{child.Job.JobId:D}';
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(drift), drift, null)
        };
        await ExecuteSqlAsync(connectionString, mutation);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("RetryLineageTopology", exception.Message, StringComparison.Ordinal);
        Assert.Contains("contiguous attempts", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsSameNamedIdempotencyConstraintWithWrongDefinition()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        await ExecuteSqlAsync(connectionString, """
            ALTER TABLE agent.AgentJobs DROP CONSTRAINT CK_AgentJobs_IdempotencyPair;
            ALTER TABLE agent.AgentJobs WITH CHECK ADD CONSTRAINT CK_AgentJobs_IdempotencyPair CHECK
            (
                IdempotencyKeyHash IS NULL OR IdempotencyRequestHash IS NOT NULL
            );
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("CK_AgentJobs_IdempotencyPair", exception.Message, StringComparison.Ordinal);
        Assert.Contains("incompatible definition", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsDisabledOrUntrustedIdempotencyConstraint()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        await ExecuteSqlAsync(connectionString, """
            ALTER TABLE agent.AgentJobs NOCHECK CONSTRAINT CK_AgentJobs_IdempotencyPair;
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("CK_AgentJobs_IdempotencyPair", exception.Message, StringComparison.Ordinal);
        Assert.Contains("must be enabled", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("must be trusted", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsSameNamedDeploymentRouteConstraintWithWrongDefinition()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        await ExecuteSqlAsync(connectionString, """
            ALTER TABLE agent.AgentJobs DROP CONSTRAINT CK_AgentJobs_DeploymentRouteIdentity;
            ALTER TABLE agent.AgentJobs WITH CHECK ADD CONSTRAINT CK_AgentJobs_DeploymentRouteIdentity CHECK
            (
                (DeploymentRouteSchemaVersion IS NULL AND DeploymentRouteSha256 IS NULL) OR
                (DeploymentRouteSchemaVersion = 1 AND DeploymentRouteSha256 IS NOT NULL)
            );
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("CK_AgentJobs_DeploymentRouteIdentity", exception.Message, StringComparison.Ordinal);
        Assert.Contains("incompatible definition", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsDisabledOrUntrustedDeploymentRouteConstraint()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        await ExecuteSqlAsync(connectionString, """
            ALTER TABLE agent.AgentJobs NOCHECK CONSTRAINT CK_AgentJobs_DeploymentRouteIdentity;
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("CK_AgentJobs_DeploymentRouteIdentity", exception.Message, StringComparison.Ordinal);
        Assert.Contains("must be enabled", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("must be trusted", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsClaimIndexWithoutExactDeploymentRoutePrefix()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        await ExecuteSqlAsync(connectionString, """
            DROP INDEX IX_AgentJobs_Claim ON agent.AgentJobs;
            CREATE NONCLUSTERED INDEX IX_AgentJobs_Claim
                ON agent.AgentJobs(
                    Status,
                    DeploymentRouteSchemaVersion,
                    DeploymentRouteSha256,
                    LeaseExpiresAt,
                    CreatedAt,
                    JobId)
                INCLUDE (CancellationRequested, LeaseOwner, FencingToken);
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("IX_AgentJobs_Claim", exception.Message, StringComparison.Ordinal);
        Assert.Contains("exact deployment route", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsClaimIndexWithoutRetryEligibilityKey()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        await ExecuteSqlAsync(connectionString, """
            DROP INDEX IX_AgentJobs_Claim ON agent.AgentJobs;
            CREATE NONCLUSTERED INDEX IX_AgentJobs_Claim
                ON agent.AgentJobs(
                    DeploymentRouteSchemaVersion,
                    DeploymentRouteSha256,
                    Status,
                    LeaseExpiresAt,
                    CreatedAt,
                    JobId)
                INCLUDE (CancellationRequested, LeaseOwner, FencingToken);
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("IX_AgentJobs_Claim", exception.Message, StringComparison.Ordinal);
        Assert.Contains("retry eligibility", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsNextAttemptConstraintWithWrongDefinition()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        await ExecuteSqlAsync(connectionString, """
            ALTER TABLE agent.AgentJobs DROP CONSTRAINT CK_AgentJobs_NextAttemptAt;
            ALTER TABLE agent.AgentJobs WITH CHECK ADD CONSTRAINT CK_AgentJobs_NextAttemptAt CHECK
            (
                NextAttemptAt IS NULL OR Status = 1
            );
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("CK_AgentJobs_NextAttemptAt", exception.Message, StringComparison.Ordinal);
        Assert.Contains("incompatible definition", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsDisabledOrUntrustedNextAttemptConstraint()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        await ExecuteSqlAsync(connectionString, """
            ALTER TABLE agent.AgentJobs NOCHECK CONSTRAINT CK_AgentJobs_NextAttemptAt;
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("CK_AgentJobs_NextAttemptAt", exception.Message, StringComparison.Ordinal);
        Assert.True(
            exception.Message.Contains("enabled", StringComparison.OrdinalIgnoreCase) ||
            exception.Message.Contains("trusted", StringComparison.OrdinalIgnoreCase));
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsDeploymentRouteShaWithWrongCollation()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await database.ApplySchemaAsync(connectionString);
        await ExecuteSqlAsync(connectionString, """
            DROP INDEX IX_AgentJobs_Claim ON agent.AgentJobs;
            DROP INDEX IX_AgentJobs_DecisionClaim ON agent.AgentJobs;
            ALTER TABLE agent.AgentJobs DROP CONSTRAINT CK_AgentJobs_DeploymentRouteIdentity;
            ALTER TABLE agent.AgentJobs ALTER COLUMN DeploymentRouteSha256
                char(64) COLLATE Latin1_General_100_CI_AS NULL;
            ALTER TABLE agent.AgentJobs WITH CHECK ADD CONSTRAINT CK_AgentJobs_DeploymentRouteIdentity CHECK
            (
                (DeploymentRouteSchemaVersion IS NULL AND DeploymentRouteSha256 IS NULL) OR
                (
                    DeploymentRouteSchemaVersion IS NOT NULL AND
                    DeploymentRouteSha256 IS NOT NULL AND
                    DeploymentRouteSchemaVersion = 1 AND
                    LEN(DeploymentRouteSha256) = 64 AND
                    DeploymentRouteSha256 NOT LIKE '%[^0-9a-f]%'
                )
            );
            CREATE NONCLUSTERED INDEX IX_AgentJobs_Claim
                ON agent.AgentJobs(
                    DeploymentRouteSchemaVersion,
                    DeploymentRouteSha256,
                    Status,
                    LeaseExpiresAt,
                    CreatedAt,
                    JobId)
                INCLUDE (CancellationRequested, LeaseOwner, FencingToken);
            CREATE NONCLUSTERED INDEX IX_AgentJobs_DecisionClaim
                ON agent.AgentJobs(
                    DeploymentRouteSchemaVersion,
                    DeploymentRouteSha256,
                    Status,
                    LeaseExpiresAt,
                    UpdatedAt,
                    JobId)
                INCLUDE (CancellationRequested, LeaseOwner, FencingToken);
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains("agent.AgentJobs.DeploymentRouteSha256", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Latin1_General_100_BIN2", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task SchemaMigration_LegacyJobsWithoutExplicitOwnerContext_FailsClosed()
    {
        database.RequireAvailable();
        var jobId = Guid.NewGuid();
        var legacyConnection = await database.CreateDatabaseAsync("""
            CREATE SCHEMA agent AUTHORIZATION dbo;
            GO
            CREATE TABLE agent.AgentJobs
            (
                JobId uniqueidentifier NOT NULL CONSTRAINT PK_AgentJobs PRIMARY KEY,
                Payload nvarchar(max) NOT NULL,
                UpdatedAt datetimeoffset(7) NOT NULL
            );
            INSERT INTO agent.AgentJobs (JobId, Payload, UpdatedAt)
            VALUES (NEWID(), N'{"status":"Queued","attempt":1}', SYSUTCDATETIME());
            """);

        var exception = await Assert.ThrowsAsync<SqlException>(
            () => database.ApplySchemaAsync(legacyConnection));

        Assert.Equal(51290, exception.Number);
        Assert.Contains("explicit canonical AgentLegacyOwner", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task SchemaMigration_UpgradesOriginalPayloadOnlyTable()
    {
        database.RequireAvailable();
        var jobId = Guid.NewGuid();
        var createdAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        var payload = JsonSerializer.Serialize(new
        {
            jobId,
            status = "Running",
            cancellationRequested = false,
            createdAt
        });
        var legacyConnection = await database.CreateDatabaseAsync("""
            CREATE SCHEMA agent AUTHORIZATION dbo;
            GO
            CREATE TABLE agent.AgentJobs
            (
                JobId uniqueidentifier NOT NULL CONSTRAINT PK_AgentJobs PRIMARY KEY,
                Payload nvarchar(max) NOT NULL,
                UpdatedAt datetimeoffset(7) NOT NULL
            );
            CREATE TABLE agent.AgentJobEvents
            (
                JobId uniqueidentifier NOT NULL,
                Sequence bigint NOT NULL,
                Payload nvarchar(max) NOT NULL,
                CreatedAt datetimeoffset(7) NOT NULL,
                CONSTRAINT PK_AgentJobEvents PRIMARY KEY (JobId, Sequence)
            );
            """);

        await using (var connection = new SqlConnection(legacyConnection))
        {
            await connection.OpenAsync();
            await using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO agent.AgentJobs (JobId, Payload, UpdatedAt)
                VALUES (@JobId, @Payload, @UpdatedAt);
                """;
            insert.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId });
            insert.Parameters.Add(new SqlParameter("@Payload", SqlDbType.NVarChar, -1) { Value = payload });
            insert.Parameters.Add(new SqlParameter("@UpdatedAt", SqlDbType.DateTimeOffset) { Value = createdAt.AddMinutes(1) });
            await insert.ExecuteNonQueryAsync();
        }

        await database.ApplySchemaAsync(legacyConnection, AgentResourceOwner.LocalDevelopment);

        await using (var connection = new SqlConnection(legacyConnection))
        {
            await connection.OpenAsync();
            await using var query = connection.CreateCommand();
            query.CommandText = """
                SELECT TenantIdSha256, PrincipalIdSha256, Status, CreatedAt, CancellationRequested,
                       NextAttemptAt, LeaseOwner, LeaseExpiresAt, FencingToken
                FROM agent.AgentJobs
                WHERE JobId = @JobId;
                """;
            query.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId });
            await using var reader = await query.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(AgentResourceOwner.LocalDevelopment.TenantIdSha256, reader.GetString(0));
            Assert.Equal(AgentResourceOwner.LocalDevelopment.PrincipalIdSha256, reader.GetString(1));
            Assert.Equal((byte)AgentJobStatus.Running, reader.GetByte(2));
            Assert.Equal(createdAt, reader.GetDateTimeOffset(3));
            Assert.False(reader.GetBoolean(4));
            Assert.True(reader.IsDBNull(5));
            Assert.True(reader.IsDBNull(6));
            Assert.True(reader.IsDBNull(7));
            Assert.Equal(0L, reader.GetInt64(8));
        }

        await CreateStore(legacyConnection).InitializeAsync(CancellationToken.None);
    }

    [SqlServerConfiguredFact]
    public async Task SchemaMigration_BackfillsValidRetryParentAndAddsTrustedConstraint()
    {
        database.RequireAvailable();
        var parentJobId = Guid.NewGuid();
        var childJobId = Guid.NewGuid();
        var createdAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        var parentPayload = JsonSerializer.Serialize(new
        {
            jobId = parentJobId,
            status = "Failed",
            cancellationRequested = false,
            createdAt,
            parentJobId = (Guid?)null,
            attempt = 1
        });
        var childPayload = JsonSerializer.Serialize(new
        {
            jobId = childJobId,
            status = "Failed",
            cancellationRequested = false,
            createdAt,
            parentJobId,
            attempt = 2
        });
        var legacyConnection = await database.CreateDatabaseAsync("""
            CREATE SCHEMA agent AUTHORIZATION dbo;
            GO
            CREATE TABLE agent.AgentJobs
            (
                JobId uniqueidentifier NOT NULL CONSTRAINT PK_AgentJobs PRIMARY KEY,
                Payload nvarchar(max) NOT NULL,
                UpdatedAt datetimeoffset(7) NOT NULL
            );
            CREATE TABLE agent.AgentJobEvents
            (
                JobId uniqueidentifier NOT NULL,
                Sequence bigint NOT NULL,
                Payload nvarchar(max) NOT NULL,
                CreatedAt datetimeoffset(7) NOT NULL,
                CONSTRAINT PK_AgentJobEvents PRIMARY KEY (JobId, Sequence)
            );
            """);
        await using (var connection = new SqlConnection(legacyConnection))
        {
            await connection.OpenAsync();
            await using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO agent.AgentJobs (JobId, Payload, UpdatedAt)
                VALUES (@ParentJobId, @ParentPayload, @UpdatedAt),
                       (@ChildJobId, @ChildPayload, @UpdatedAt);
                """;
            insert.Parameters.Add(new SqlParameter("@ParentJobId", SqlDbType.UniqueIdentifier) { Value = parentJobId });
            insert.Parameters.Add(new SqlParameter("@ParentPayload", SqlDbType.NVarChar, -1) { Value = parentPayload });
            insert.Parameters.Add(new SqlParameter("@ChildJobId", SqlDbType.UniqueIdentifier) { Value = childJobId });
            insert.Parameters.Add(new SqlParameter("@ChildPayload", SqlDbType.NVarChar, -1) { Value = childPayload });
            insert.Parameters.Add(new SqlParameter("@UpdatedAt", SqlDbType.DateTimeOffset) { Value = createdAt });
            Assert.Equal(2, await insert.ExecuteNonQueryAsync());
        }

        await database.ApplySchemaAsync(legacyConnection, AgentResourceOwner.LocalDevelopment);

        await using (var connection = new SqlConnection(legacyConnection))
        {
            await connection.OpenAsync();
            await using var query = connection.CreateCommand();
            query.CommandText = """
                SELECT ParentJobId
                FROM agent.AgentJobs
                WHERE JobId = @ChildJobId;

                SELECT is_disabled, is_not_trusted
                FROM sys.check_constraints
                WHERE parent_object_id = OBJECT_ID(N'agent.AgentJobs')
                  AND name = N'CK_AgentJobs_RetryLineage';
                """;
            query.Parameters.Add(new SqlParameter("@ChildJobId", SqlDbType.UniqueIdentifier) { Value = childJobId });
            await using var reader = await query.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(parentJobId, reader.GetGuid(0));
            Assert.True(await reader.NextResultAsync());
            Assert.True(await reader.ReadAsync());
            Assert.False(reader.GetBoolean(0));
            Assert.False(reader.GetBoolean(1));
        }

        await CreateStore(legacyConnection).InitializeAsync(CancellationToken.None);
    }

    [SqlServerConfiguredFact]
    public async Task SchemaMigration_InvalidPayloadParentFailsClosed()
    {
        database.RequireAvailable();
        var jobId = Guid.NewGuid();
        var payload = JsonSerializer.Serialize(new
        {
            jobId,
            status = "Failed",
            cancellationRequested = false,
            createdAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            parentJobId = "not-a-guid",
            attempt = 2
        });
        var legacyConnection = await CreateLegacyPayloadDatabaseAsync(jobId, payload);

        var exception = await Assert.ThrowsAsync<SqlException>(
            () => database.ApplySchemaAsync(legacyConnection, AgentResourceOwner.LocalDevelopment));

        Assert.Equal(51018, exception.Number);
    }

    [SqlServerConfiguredTheory]
    [InlineData("root-attempt")]
    [InlineData("orphan")]
    [InlineData("nonterminal")]
    [InlineData("attempt-gap")]
    public async Task SchemaMigration_InvalidRetryTopologyFailsClosed(string drift)
    {
        database.RequireAvailable();
        var parentJobId = Guid.NewGuid();
        var childJobId = Guid.NewGuid();
        var createdAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        var parentStatus = drift == "nonterminal" ? "Running" : "Failed";
        var parentAttempt = drift == "root-attempt" ? 2 : 1;
        var childAttempt = drift == "attempt-gap" ? 3 : 2;
        var parentPayload = JsonSerializer.Serialize(new
        {
            jobId = parentJobId,
            status = parentStatus,
            cancellationRequested = false,
            createdAt,
            parentJobId = (Guid?)null,
            attempt = parentAttempt
        });
        var childPayload = JsonSerializer.Serialize(new
        {
            jobId = childJobId,
            status = "Failed",
            cancellationRequested = false,
            createdAt,
            parentJobId = drift == "orphan" ? Guid.NewGuid() : parentJobId,
            attempt = childAttempt
        });
        var rows = drift switch
        {
            "root-attempt" => new[] { (parentJobId, parentPayload) },
            "orphan" => new[] { (childJobId, childPayload) },
            _ => new[] { (parentJobId, parentPayload), (childJobId, childPayload) }
        };
        var legacyConnection = await CreateLegacyPayloadDatabaseWithJobsAsync(rows);

        var exception = await Assert.ThrowsAsync<SqlException>(
            () => database.ApplySchemaAsync(legacyConnection, AgentResourceOwner.LocalDevelopment));

        Assert.Equal(51020, exception.Number);
    }

    [SqlServerConfiguredFact]
    public async Task SchemaMigration_DuplicateLegacyRetrySuccessorsFailClosed()
    {
        database.RequireAvailable();
        var parentJobId = Guid.NewGuid();
        var firstChildJobId = Guid.NewGuid();
        var secondChildJobId = Guid.NewGuid();
        var createdAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        var parentPayload = JsonSerializer.Serialize(new
        {
            jobId = parentJobId,
            status = "Failed",
            cancellationRequested = false,
            createdAt,
            parentJobId = (Guid?)null,
            attempt = 1
        });
        var firstPayload = JsonSerializer.Serialize(new
        {
            jobId = firstChildJobId,
            status = "Failed",
            cancellationRequested = false,
            createdAt,
            parentJobId,
            attempt = 2
        });
        var secondPayload = JsonSerializer.Serialize(new
        {
            jobId = secondChildJobId,
            status = "Failed",
            cancellationRequested = false,
            createdAt,
            parentJobId,
            attempt = 2
        });
        var legacyConnection = await database.CreateDatabaseAsync("""
            CREATE SCHEMA agent AUTHORIZATION dbo;
            GO
            CREATE TABLE agent.AgentJobs
            (
                JobId uniqueidentifier NOT NULL CONSTRAINT PK_AgentJobs PRIMARY KEY,
                Payload nvarchar(max) NOT NULL,
                UpdatedAt datetimeoffset(7) NOT NULL
            );
            CREATE TABLE agent.AgentJobEvents
            (
                JobId uniqueidentifier NOT NULL,
                Sequence bigint NOT NULL,
                Payload nvarchar(max) NOT NULL,
                CreatedAt datetimeoffset(7) NOT NULL,
                CONSTRAINT PK_AgentJobEvents PRIMARY KEY (JobId, Sequence)
            );
            """);
        await using (var connection = new SqlConnection(legacyConnection))
        {
            await connection.OpenAsync();
            await using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO agent.AgentJobs (JobId, Payload, UpdatedAt)
                VALUES (@ParentJobId, @ParentPayload, @UpdatedAt),
                       (@FirstJobId, @FirstPayload, @UpdatedAt),
                       (@SecondJobId, @SecondPayload, @UpdatedAt);
                """;
            insert.Parameters.Add(new SqlParameter("@ParentJobId", SqlDbType.UniqueIdentifier) { Value = parentJobId });
            insert.Parameters.Add(new SqlParameter("@ParentPayload", SqlDbType.NVarChar, -1) { Value = parentPayload });
            insert.Parameters.Add(new SqlParameter("@FirstJobId", SqlDbType.UniqueIdentifier) { Value = firstChildJobId });
            insert.Parameters.Add(new SqlParameter("@FirstPayload", SqlDbType.NVarChar, -1) { Value = firstPayload });
            insert.Parameters.Add(new SqlParameter("@SecondJobId", SqlDbType.UniqueIdentifier) { Value = secondChildJobId });
            insert.Parameters.Add(new SqlParameter("@SecondPayload", SqlDbType.NVarChar, -1) { Value = secondPayload });
            insert.Parameters.Add(new SqlParameter("@UpdatedAt", SqlDbType.DateTimeOffset) { Value = createdAt });
            Assert.Equal(3, await insert.ExecuteNonQueryAsync());
        }

        var exception = await Assert.ThrowsAsync<SqlException>(
            () => database.ApplySchemaAsync(legacyConnection, AgentResourceOwner.LocalDevelopment));

        Assert.Equal(51019, exception.Number);
    }

    [SqlServerConfiguredFact]
    public async Task SchemaMigration_ExpandsStatusConstraintForDurableDecisionStates()
    {
        database.RequireAvailable();
        var legacyConnection = await database.CreateDatabaseAsync("""
            CREATE SCHEMA agent AUTHORIZATION dbo;
            GO
            CREATE TABLE agent.AgentJobs
            (
                JobId uniqueidentifier NOT NULL CONSTRAINT PK_AgentJobs PRIMARY KEY,
                Status tinyint NOT NULL,
                Payload nvarchar(max) NOT NULL,
                CreatedAt datetimeoffset(7) NOT NULL,
                UpdatedAt datetimeoffset(7) NOT NULL,
                CancellationRequested bit NOT NULL,
                LeaseOwner nvarchar(200) NULL,
                LeaseExpiresAt datetimeoffset(7) NULL,
                FencingToken bigint NOT NULL,
                CONSTRAINT CK_AgentJobs_Status CHECK (Status BETWEEN 0 AND 5)
            );
            CREATE TABLE agent.AgentJobEvents
            (
                JobId uniqueidentifier NOT NULL,
                Sequence bigint NOT NULL,
                Payload nvarchar(max) NOT NULL,
                CreatedAt datetimeoffset(7) NOT NULL,
                CONSTRAINT PK_AgentJobEvents PRIMARY KEY (JobId, Sequence)
            );
            """);

        await database.ApplySchemaAsync(legacyConnection, AgentResourceOwner.LocalDevelopment);

        await using (var connection = new SqlConnection(legacyConnection))
        {
            await connection.OpenAsync();
            await using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO agent.AgentJobs
                    (JobId, TenantIdSha256, PrincipalIdSha256, Status, Payload,
                     CreatedAt, UpdatedAt, CancellationRequested,
                     LeaseOwner, LeaseExpiresAt, FencingToken)
                VALUES
                    (NEWID(), @TenantIdSha256, @PrincipalIdSha256, @ApprovalIntegratingStatus,
                     N'{"attempt":1}', SYSUTCDATETIME(), SYSUTCDATETIME(), 0, NULL, NULL, 0),
                    (NEWID(), @TenantIdSha256, @PrincipalIdSha256, @RejectingStatus,
                     N'{"attempt":1}', SYSUTCDATETIME(), SYSUTCDATETIME(), 0, NULL, NULL, 0);
                """;
            insert.Parameters.Add(new SqlParameter("@TenantIdSha256", SqlDbType.Char, 64)
            {
                Value = AgentResourceOwner.LocalDevelopment.TenantIdSha256
            });
            insert.Parameters.Add(new SqlParameter("@PrincipalIdSha256", SqlDbType.Char, 64)
            {
                Value = AgentResourceOwner.LocalDevelopment.PrincipalIdSha256
            });
            insert.Parameters.Add(new SqlParameter("@ApprovalIntegratingStatus", SqlDbType.TinyInt)
            {
                Value = (int)AgentJobStatus.ApprovalIntegrating
            });
            insert.Parameters.Add(new SqlParameter("@RejectingStatus", SqlDbType.TinyInt)
            {
                Value = (int)AgentJobStatus.Rejecting
            });
            Assert.Equal(2, await insert.ExecuteNonQueryAsync());
        }

        await CreateStore(legacyConnection).InitializeAsync(CancellationToken.None);
    }

    [Fact]
    public async Task LeaseOwner_RejectsValuesLongerThanSchemaLimitBeforeOpeningConnection()
    {
        var store = CreateStore("Server=invalid;Initial Catalog=invalid;Connect Timeout=1");
        var tooLong = new string('w', 201);

        var exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.TryClaimDecisionAsync(
                Guid.NewGuid(),
                tooLong,
                TimeSpan.FromSeconds(5),
                CancellationToken.None));

        Assert.Contains("200", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task ClaimAndLoad_RoundTripStableResourceOwner()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var owner = new AgentResourceOwner(new string('a', 64), new string('b', 64));
        var snapshot = CreateSnapshot("owner-roundtrip") with { Owner = owner };
        snapshot.Job.Request.ResourceOwner = owner;
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);

        Assert.True(await store.TryCreateAsync(snapshot, 10, CancellationToken.None));
        var loaded = Assert.IsType<AgentJobSnapshot>(
            await store.LoadJobAsync(snapshot.Job.JobId, CancellationToken.None));
        var lease = Assert.IsType<AgentJobLease>(
            await store.TryClaimNextAsync("owner-roundtrip-worker", TimeSpan.FromSeconds(30), CancellationToken.None));

        Assert.Equal(owner, loaded.Owner);
        Assert.Equal(owner, loaded.Job.Request.ResourceOwner);
        Assert.Equal(owner, lease.Snapshot.Owner);
        Assert.Equal(owner, lease.Snapshot.Job.Request.ResourceOwner);
    }

    [SqlServerConfiguredFact]
    public async Task TryCreateIdempotent_RejectsRetryParentOwnedByDifferentPrincipal()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var parentOwner = new AgentResourceOwner(new string('a', 64), new string('b', 64));
        var childOwner = new AgentResourceOwner(new string('a', 64), new string('c', 64));
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var parent = CreateSnapshot("owner-parent") with { Owner = parentOwner };
        parent.Job.Request.ResourceOwner = parentOwner;
        Assert.True(await store.TryCreateAsync(parent, 10, CancellationToken.None));
        await MarkSucceededAsync(store, parent);
        var child = CreateSnapshot(
            "owner-child",
            parentJobId: parent.Job.JobId,
            attempt: 2) with
        {
            Owner = childOwner
        };
        child.Job.Request.ResourceOwner = childOwner;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.TryCreateIdempotentAsync(child, 10, CancellationToken.None));

        Assert.Contains("different resource owner", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, await CountJobsAsync(database.ConnectionString!));
    }

    [SqlServerConfiguredFact]
    public async Task TryCreate_EnforcesGlobalAdmissionAndExcludesAwaitingApproval()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var firstStore = CreateStore(database.ConnectionString!);
        var secondStore = CreateStore(database.ConnectionString!);
        await firstStore.InitializeAsync(CancellationToken.None);
        await secondStore.InitializeAsync(CancellationToken.None);
        var first = CreateSnapshot("first");
        var second = CreateSnapshot("second");

        var results = await Task.WhenAll(
            Task.Run(() => firstStore.TryCreateAsync(first, 1, CancellationToken.None)),
            Task.Run(() => secondStore.TryCreateAsync(second, 1, CancellationToken.None)));

        Assert.Equal(1, results.Count(created => created));
        var admitted = results[0] ? first : second;
        admitted.Job.Status = AgentJobStatus.AwaitingApproval;
        await firstStore.SaveAsync(admitted, CancellationToken.None);

        var third = CreateSnapshot("third");
        Assert.True(await secondStore.TryCreateAsync(third, 1, CancellationToken.None));
        Assert.False(await firstStore.TryCreateAsync(CreateSnapshot("fourth"), 1, CancellationToken.None));
    }

    [SqlServerConfiguredFact]
    public async Task TryCreateIdempotent_ConcurrentEquivalentRequests_CreateOnceAndReplayWinner()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var firstStore = CreateStore(database.ConnectionString!);
        var secondStore = CreateStore(database.ConnectionString!);
        await firstStore.InitializeAsync(CancellationToken.None);
        await secondStore.InitializeAsync(CancellationToken.None);
        var rawKey = "sql-idempotency-secret-" + Guid.NewGuid().ToString("N");
        var idempotency = new AgentJobIdempotency(Sha256Hex(rawKey), Sha256Hex("same-request"));
        var first = CreateSnapshot("idempotent-first", idempotency);
        var second = CreateSnapshot("idempotent-second", idempotency);

        var results = await Task.WhenAll(
            Task.Run(() => firstStore.TryCreateIdempotentAsync(first, 10, CancellationToken.None)),
            Task.Run(() => secondStore.TryCreateIdempotentAsync(second, 10, CancellationToken.None)));

        Assert.Equal(1, results.Count(result => result.Disposition == AgentJobCreateDisposition.Created));
        Assert.Equal(1, results.Count(result => result.Disposition == AgentJobCreateDisposition.Replayed));
        Assert.Single(results.Select(result => Assert.IsType<AgentJobSnapshot>(result.Snapshot).Job.JobId).Distinct());
        var loaded = await firstStore.LoadAsync(CancellationToken.None);
        var persisted = Assert.Single(loaded);
        Assert.Equal(idempotency, persisted.Idempotency);

        await using var connection = new SqlConnection(database.ConnectionString!);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT_BIG(*), MIN(IdempotencyKeyHash), MIN(IdempotencyRequestHash), MIN(Payload)
            FROM agent.AgentJobs;
            """;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.Equal(idempotency.KeyHash, reader.GetString(1));
        Assert.Equal(idempotency.RequestHash, reader.GetString(2));
        Assert.DoesNotContain(rawKey, reader.GetString(3), StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData("missing", "does not exist")]
    [InlineData("nonterminal", "terminal")]
    [InlineData("attempt-gap", "attempt")]
    public async Task TryCreateIdempotent_RejectsInvalidRetryParentTopology(
        string drift,
        string expectedMessage)
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);

        AgentJobSnapshot? parent = null;
        Guid parentJobId;
        var childAttempt = 2;
        if (drift == "missing")
        {
            parentJobId = Guid.NewGuid();
        }
        else
        {
            parent = CreateSnapshot("invalid-topology-parent");
            Assert.True(await store.TryCreateAsync(parent, 10, CancellationToken.None));
            parentJobId = parent.Job.JobId;
            if (drift == "attempt-gap")
            {
                await MarkSucceededAsync(store, parent);
                childAttempt = 3;
            }
        }

        var child = CreateSnapshot(
            "invalid-topology-child",
            parentJobId: parentJobId,
            attempt: childAttempt);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.TryCreateIdempotentAsync(child, 10, CancellationToken.None));

        Assert.Contains(expectedMessage, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(parent is null ? 0L : 1L, await CountJobsAsync(database.ConnectionString!));
    }

    [SqlServerConfiguredTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryCreateIdempotent_ConcurrentDistinctRequestsForSameParent_CreateOneSuccessor(
        bool useDifferentKeys)
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var firstStore = CreateStore(database.ConnectionString!);
        var secondStore = CreateStore(database.ConnectionString!);
        await firstStore.InitializeAsync(CancellationToken.None);
        await secondStore.InitializeAsync(CancellationToken.None);
        var parent = CreateSnapshot("retry-successor-parent");
        Assert.True(await firstStore.TryCreateAsync(parent, 10, CancellationToken.None));
        await MarkSucceededAsync(firstStore, parent);
        var first = CreateSnapshot(
            "retry-successor-first",
            useDifferentKeys
                ? new AgentJobIdempotency(Sha256Hex("successor-key-a"), Sha256Hex("successor-request-a"))
                : null,
            parent.Job.JobId,
            attempt: 2);
        var second = CreateSnapshot(
            "retry-successor-second",
            useDifferentKeys
                ? new AgentJobIdempotency(Sha256Hex("successor-key-b"), Sha256Hex("successor-request-b"))
                : null,
            parent.Job.JobId,
            attempt: 2);

        var results = await Task.WhenAll(
            Task.Run(() => firstStore.TryCreateIdempotentAsync(first, 10, CancellationToken.None)),
            Task.Run(() => secondStore.TryCreateIdempotentAsync(second, 10, CancellationToken.None)));

        Assert.Equal(1, results.Count(result => result.Disposition == AgentJobCreateDisposition.Created));
        Assert.Equal(1, results.Count(result => result.Disposition == AgentJobCreateDisposition.SuccessorExists));
        var created = Assert.Single(results, result => result.Disposition == AgentJobCreateDisposition.Created);
        var conflict = Assert.Single(results, result => result.Disposition == AgentJobCreateDisposition.SuccessorExists);
        Assert.Equal(created.Snapshot?.Job.JobId, conflict.Snapshot?.Job.JobId);
        Assert.Equal(2L, await CountJobsAsync(database.ConnectionString!));
    }

    [SqlServerConfiguredFact]
    public async Task TryCreateIdempotent_RetryChain_AllowsOneSuccessorPerGeneration()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var parent = CreateSnapshot("retry-chain-parent");
        Assert.True(await store.TryCreateAsync(parent, 10, CancellationToken.None));
        await MarkSucceededAsync(store, parent);
        var child = CreateSnapshot(
            "retry-chain-child",
            parentJobId: parent.Job.JobId,
            attempt: 2);
        Assert.Equal(
            AgentJobCreateDisposition.Created,
            (await store.TryCreateIdempotentAsync(child, 10, CancellationToken.None)).Disposition);
        await MarkSucceededAsync(store, child);
        var grandchild = CreateSnapshot(
            "retry-chain-grandchild",
            parentJobId: child.Job.JobId,
            attempt: 3);

        var result = await store.TryCreateIdempotentAsync(grandchild, 10, CancellationToken.None);

        Assert.Equal(AgentJobCreateDisposition.Created, result.Disposition);
        Assert.Equal(3L, await CountJobsAsync(database.ConnectionString!));
    }

    [SqlServerConfiguredFact]
    public async Task TryCreateIdempotent_RetryAttemptBudget_RejectsNextAttemptBeforeCapacity()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var root = CreateSnapshot("retry-budget-root");
        Assert.True(await store.TryCreateAsync(root, 10, CancellationToken.None));
        await MarkSucceededAsync(store, root);
        var child = CreateSnapshot(
            "retry-budget-child",
            parentJobId: root.Job.JobId,
            attempt: 2);
        Assert.Equal(
            AgentJobCreateDisposition.Created,
            (await store.TryCreateIdempotentAsync(
                child,
                10,
                2,
                CancellationToken.None)).Disposition);
        await MarkSucceededAsync(store, child);
        Assert.True(await store.TryCreateAsync(
            CreateSnapshot("retry-budget-active-capacity"),
            10,
            CancellationToken.None));
        var grandchild = CreateSnapshot(
            "retry-budget-grandchild",
            parentJobId: child.Job.JobId,
            attempt: 3);

        var rejected = await store.TryCreateIdempotentAsync(
            grandchild,
            1,
            2,
            CancellationToken.None);

        Assert.Equal(AgentJobCreateDisposition.RetryAttemptLimitExceeded, rejected.Disposition);
        Assert.Equal(3L, await CountJobsAsync(database.ConnectionString!));
    }

    [SqlServerConfiguredFact]
    public async Task TryCreateIdempotent_RetryAttemptBudget_ReplayAndSuccessorWinAfterLimitIsLowered()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var root = CreateSnapshot("retry-budget-priority-root");
        Assert.True(await store.TryCreateAsync(root, 10, CancellationToken.None));
        await MarkSucceededAsync(store, root);
        var idempotency = new AgentJobIdempotency(
            Sha256Hex("retry-budget-priority-key"),
            Sha256Hex("retry-budget-priority-request"));
        var child = CreateSnapshot(
            "retry-budget-priority-child",
            idempotency,
            root.Job.JobId,
            attempt: 2);
        Assert.Equal(
            AgentJobCreateDisposition.Created,
            (await store.TryCreateIdempotentAsync(
                child,
                10,
                2,
                CancellationToken.None)).Disposition);

        var replay = CreateSnapshot(
            "retry-budget-priority-replay",
            idempotency,
            root.Job.JobId,
            attempt: 2);
        var replayed = await store.TryCreateIdempotentAsync(
            replay,
            10,
            1,
            CancellationToken.None);
        Assert.Equal(AgentJobCreateDisposition.Replayed, replayed.Disposition);
        Assert.Equal(child.Job.JobId, replayed.Snapshot?.Job.JobId);

        var distinct = CreateSnapshot(
            "retry-budget-priority-distinct",
            new AgentJobIdempotency(
                Sha256Hex("retry-budget-priority-other-key"),
                Sha256Hex("retry-budget-priority-other-request")),
            root.Job.JobId,
            attempt: 2);
        var successorConflict = await store.TryCreateIdempotentAsync(
            distinct,
            10,
            1,
            CancellationToken.None);
        Assert.Equal(AgentJobCreateDisposition.SuccessorExists, successorConflict.Disposition);
        Assert.Equal(child.Job.JobId, successorConflict.Snapshot?.Job.JobId);
        Assert.Equal(2L, await CountJobsAsync(database.ConnectionString!));
    }

    [SqlServerConfiguredFact]
    public async Task Save_RejectsRetryLineageMutation()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var parent = CreateSnapshot("lineage-parent");
        Assert.True(await store.TryCreateAsync(parent, 10, CancellationToken.None));
        await MarkSucceededAsync(store, parent);
        var child = CreateSnapshot(
            "lineage-child",
            parentJobId: parent.Job.JobId,
            attempt: 2);
        Assert.Equal(
            AgentJobCreateDisposition.Created,
            (await store.TryCreateIdempotentAsync(child, 10, CancellationToken.None)).Disposition);

        child.Job.ParentJobId = Guid.NewGuid();
        var parentMutation = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.SaveAsync(child, CancellationToken.None));
        Assert.Contains("lineage", parentMutation.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("immutable", parentMutation.Message, StringComparison.OrdinalIgnoreCase);

        var persisted = Assert.IsType<AgentJobSnapshot>(
            await store.LoadJobAsync(child.Job.JobId, CancellationToken.None));
        persisted.Job.Attempt = 3;
        var attemptMutation = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.SaveAsync(persisted, CancellationToken.None));
        Assert.Contains("lineage", attemptMutation.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("immutable", attemptMutation.Message, StringComparison.OrdinalIgnoreCase);

        var unchanged = Assert.IsType<AgentJobSnapshot>(
            await store.LoadJobAsync(child.Job.JobId, CancellationToken.None));
        Assert.Equal(parent.Job.JobId, unchanged.Job.ParentJobId);
        Assert.Equal(2, unchanged.Job.Attempt);
    }

    [SqlServerConfiguredFact]
    public async Task RetryLineageConstraint_BlocksPayloadParentTampering()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var parent = CreateSnapshot("constraint-parent");
        Assert.True(await store.TryCreateAsync(parent, 10, CancellationToken.None));
        await MarkSucceededAsync(store, parent);
        var child = CreateSnapshot(
            "constraint-child",
            parentJobId: parent.Job.JobId,
            attempt: 2);
        Assert.Equal(
            AgentJobCreateDisposition.Created,
            (await store.TryCreateIdempotentAsync(child, 10, CancellationToken.None)).Disposition);

        var exception = await Assert.ThrowsAsync<SqlException>(() => ExecuteSqlAsync(
            database.ConnectionString!,
            $"""
            UPDATE agent.AgentJobs
            SET Payload = JSON_MODIFY(
                Payload,
                N'$.parentJobId',
                N'{Guid.NewGuid():D}')
            WHERE JobId = '{child.Job.JobId:D}';
            """));

        Assert.Equal(547, exception.Number);
        var persisted = Assert.IsType<AgentJobSnapshot>(
            await store.LoadJobAsync(child.Job.JobId, CancellationToken.None));
        Assert.Equal(parent.Job.JobId, persisted.Job.ParentJobId);
    }

    [SqlServerConfiguredFact]
    public async Task RetryLineageConstraint_BlocksRootAttemptTampering()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var root = CreateSnapshot("root-attempt-constraint");
        Assert.True(await store.TryCreateAsync(root, 10, CancellationToken.None));

        var exception = await Assert.ThrowsAsync<SqlException>(() => ExecuteSqlAsync(
            database.ConnectionString!,
            $"""
            UPDATE agent.AgentJobs
            SET Payload = JSON_MODIFY(Payload, N'$.attempt', 2)
            WHERE JobId = '{root.Job.JobId:D}';
            """));

        Assert.Equal(547, exception.Number);
    }

    [SqlServerConfiguredFact]
    public async Task TryCreateIdempotent_SameKeyDifferentRequest_ReturnsConflictWithoutCreatingJob()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var keyHash = Sha256Hex("conflicting-key");
        var first = CreateSnapshot(
            "first",
            new AgentJobIdempotency(keyHash, Sha256Hex("first-request")));
        var conflicting = CreateSnapshot(
            "conflicting",
            new AgentJobIdempotency(keyHash, Sha256Hex("different-request")));

        var created = await store.TryCreateIdempotentAsync(first, 10, CancellationToken.None);
        var conflict = await store.TryCreateIdempotentAsync(conflicting, 10, CancellationToken.None);

        Assert.Equal(AgentJobCreateDisposition.Created, created.Disposition);
        Assert.Equal(AgentJobCreateDisposition.Conflict, conflict.Disposition);
        Assert.Null(conflict.Snapshot);
        Assert.Single(await store.LoadAsync(CancellationToken.None));
    }

    [SqlServerConfiguredFact]
    public async Task TryCreateIdempotent_DifferentKeysStillShareGlobalAdmissionCapacity()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var firstStore = CreateStore(database.ConnectionString!);
        var secondStore = CreateStore(database.ConnectionString!);
        await firstStore.InitializeAsync(CancellationToken.None);
        await secondStore.InitializeAsync(CancellationToken.None);
        var first = CreateSnapshot(
            "capacity-first",
            new AgentJobIdempotency(Sha256Hex("capacity-key-one"), Sha256Hex("capacity-request-one")));
        var second = CreateSnapshot(
            "capacity-second",
            new AgentJobIdempotency(Sha256Hex("capacity-key-two"), Sha256Hex("capacity-request-two")));

        var results = await Task.WhenAll(
            Task.Run(() => firstStore.TryCreateIdempotentAsync(first, 1, CancellationToken.None)),
            Task.Run(() => secondStore.TryCreateIdempotentAsync(second, 1, CancellationToken.None)));

        Assert.Equal(1, results.Count(result => result.Disposition == AgentJobCreateDisposition.Created));
        Assert.Equal(1, results.Count(result => result.Disposition == AgentJobCreateDisposition.CapacityExceeded));
        Assert.Single(await firstStore.LoadAsync(CancellationToken.None));
    }

    [SqlServerConfiguredFact]
    public async Task DeploymentRoute_IsFrozenAtCreate_AndClaimsOnlyExactRoute()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var routeA = CreateRoute('a');
        var routeB = CreateRoute('b');
        var storeA = CreateStore(database.ConnectionString!, deploymentRoute: routeA);
        var storeB = CreateStore(database.ConnectionString!, deploymentRoute: routeB);
        await storeA.InitializeAsync(CancellationToken.None);
        await storeB.InitializeAsync(CancellationToken.None);
        var snapshot = CreateSnapshot("route-a");

        Assert.True(await storeA.TryCreateAsync(snapshot, 10, CancellationToken.None));
        Assert.Equal(routeA, await ReadDeploymentRouteAsync(database.ConnectionString!, snapshot.Job.JobId));
        Assert.Null(await storeB.TryClaimNextAsync("route-b-worker", TimeSpan.FromSeconds(5), CancellationToken.None));

        var lease = Assert.IsType<AgentJobLease>(
            await storeA.TryClaimNextAsync("route-a-worker", TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.Equal(snapshot.Job.JobId, lease.Snapshot.Job.JobId);
    }

    [SqlServerConfiguredFact]
    public async Task IdempotentReplay_PreservesOriginalDeploymentRoute()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var routeA = CreateRoute('a');
        var routeB = CreateRoute('b');
        var storeA = CreateStore(database.ConnectionString!, deploymentRoute: routeA);
        var storeB = CreateStore(database.ConnectionString!, deploymentRoute: routeB);
        await storeA.InitializeAsync(CancellationToken.None);
        await storeB.InitializeAsync(CancellationToken.None);
        var idempotency = new AgentJobIdempotency(Sha256Hex("route-key"), Sha256Hex("route-request"));
        var first = CreateSnapshot("route-first", idempotency);
        var replay = CreateSnapshot("route-replay", idempotency);

        var created = await storeA.TryCreateIdempotentAsync(first, 10, CancellationToken.None);
        var replayed = await storeB.TryCreateIdempotentAsync(replay, 10, CancellationToken.None);

        Assert.Equal(AgentJobCreateDisposition.Created, created.Disposition);
        Assert.Equal(AgentJobCreateDisposition.Replayed, replayed.Disposition);
        var persisted = Assert.IsType<AgentJobSnapshot>(replayed.Snapshot);
        Assert.Equal(first.Job.JobId, persisted.Job.JobId);
        Assert.Equal(routeA, await ReadDeploymentRouteAsync(database.ConnectionString!, first.Job.JobId));
        Assert.Null(await storeB.TryClaimNextAsync("route-b-worker", TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.NotNull(await storeA.TryClaimNextAsync("route-a-worker", TimeSpan.FromSeconds(5), CancellationToken.None));
    }

    [SqlServerConfiguredFact]
    public async Task UnknownLegacyDeploymentRoute_IsNeverClaimed()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!, deploymentRoute: CreateRoute('a'));
        await store.InitializeAsync(CancellationToken.None);
        var snapshot = CreateSnapshot("legacy-unknown-route");
        Assert.True(await store.TryCreateAsync(snapshot, 10, CancellationToken.None));
        await ExecuteSqlAsync(database.ConnectionString!, $"""
            UPDATE agent.AgentJobs
            SET DeploymentRouteSchemaVersion = NULL,
                DeploymentRouteSha256 = NULL
            WHERE JobId = '{snapshot.Job.JobId:D}';
            """);

        Assert.Null(await store.TryClaimNextAsync("current-worker", TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.Null(await ReadDeploymentRouteAsync(database.ConnectionString!, snapshot.Job.JobId));
    }

    [SqlServerConfiguredFact]
    public async Task DecisionClaim_RequiresExactDeploymentRoute()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var storeA = CreateStore(database.ConnectionString!, deploymentRoute: CreateRoute('a'));
        var storeB = CreateStore(database.ConnectionString!, deploymentRoute: CreateRoute('b'));
        await storeA.InitializeAsync(CancellationToken.None);
        await storeB.InitializeAsync(CancellationToken.None);
        var intent = await CreateDecisionIntentSnapshotAsync(
            storeA,
            AgentJobStatus.ApprovalIntegrating,
            "route-decision");
        Assert.True(await storeA.TrySubmitDecisionAsync(intent, CancellationToken.None));

        Assert.Null(await storeB.TryClaimDecisionAsync(
            intent.Job.JobId,
            "route-b-decider",
            TimeSpan.FromSeconds(5),
            CancellationToken.None));
        Assert.NotNull(await storeA.TryClaimDecisionAsync(
            intent.Job.JobId,
            "route-a-decider",
            TimeSpan.FromSeconds(5),
            CancellationToken.None));
    }

    [SqlServerConfiguredFact]
    public async Task DeploymentRouteConstraint_RejectsPartialAndNonCanonicalIdentity()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var route = CreateRoute('a');
        var store = CreateStore(database.ConnectionString!, deploymentRoute: route);
        await store.InitializeAsync(CancellationToken.None);
        var snapshot = CreateSnapshot("route-constraint");
        Assert.True(await store.TryCreateAsync(snapshot, 10, CancellationToken.None));

        await Assert.ThrowsAsync<SqlException>(() => ExecuteSqlAsync(database.ConnectionString!, $"""
            UPDATE agent.AgentJobs
            SET DeploymentRouteSchemaVersion = NULL,
                DeploymentRouteSha256 = '{route.Sha256}'
            WHERE JobId = '{snapshot.Job.JobId:D}';
            """));
        await Assert.ThrowsAsync<SqlException>(() => ExecuteSqlAsync(database.ConnectionString!, $"""
            UPDATE agent.AgentJobs
            SET DeploymentRouteSha256 = '{route.Sha256.ToUpperInvariant()}'
            WHERE JobId = '{snapshot.Job.JobId:D}';
            """));

        Assert.Equal(route, await ReadDeploymentRouteAsync(database.ConnectionString!, snapshot.Job.JobId));
    }

    [SqlServerConfiguredFact]
    public async Task Schema_HasTrustedIdempotencyPairConstraintAndFilteredUniqueIndex()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);

        await using var connection = new SqlConnection(database.ConnectionString!);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                i.is_unique,
                i.has_filter,
                i.filter_definition,
                cc.is_disabled,
                cc.is_not_trusted
            FROM sys.indexes AS i
            INNER JOIN sys.check_constraints AS cc
                ON cc.parent_object_id = i.object_id
               AND cc.name = N'CK_AgentJobs_IdempotencyPair'
            WHERE i.object_id = OBJECT_ID(N'agent.AgentJobs')
              AND i.name = N'UX_AgentJobs_IdempotencyKeyHash';
            """;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.True(reader.GetBoolean(0));
        Assert.True(reader.GetBoolean(1));
        Assert.Contains("IdempotencyKeyHash", reader.GetString(2), StringComparison.OrdinalIgnoreCase);
        Assert.False(reader.GetBoolean(3));
        Assert.False(reader.GetBoolean(4));
        Assert.False(await reader.ReadAsync());
    }

    [SqlServerConfiguredFact]
    public async Task Claim_RespectsDurableRetryScheduleAndClearsItAtomicallyWhenDue()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var snapshot = CreateSnapshot("scheduled-retry");
        Assert.True(await store.TryCreateAsync(snapshot, 10, CancellationToken.None));

        var firstLease = Assert.IsType<AgentJobLease>(
            await store.TryClaimNextAsync("schedule-worker-a", TimeSpan.FromSeconds(10), CancellationToken.None));
        var notBefore = DateTimeOffset.UtcNow.AddSeconds(1);
        firstLease.Snapshot.Job.NextAttemptAt = notBefore;
        Assert.True(await store.SaveLeasedAsync(
            firstLease.Snapshot,
            firstLease.LeaseOwner,
            firstLease.FencingToken,
            releaseLease: true,
            CancellationToken.None));

        Assert.Null(await store.TryClaimNextAsync(
            "schedule-worker-b",
            TimeSpan.FromSeconds(10),
            CancellationToken.None));
        var scheduled = Assert.IsType<AgentJobSnapshot>(
            await store.LoadJobAsync(snapshot.Job.JobId, CancellationToken.None));
        Assert.Equal(notBefore, scheduled.Job.NextAttemptAt);

        var wait = notBefore - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(400);
        if (wait > TimeSpan.Zero) await Task.Delay(wait);
        var retryLease = Assert.IsType<AgentJobLease>(
            await store.TryClaimNextAsync("schedule-worker-b", TimeSpan.FromSeconds(10), CancellationToken.None));

        Assert.Equal(snapshot.Job.JobId, retryLease.Snapshot.Job.JobId);
        Assert.True(retryLease.FencingToken > firstLease.FencingToken);
        Assert.Null(retryLease.Snapshot.Job.NextAttemptAt);
        var claimed = Assert.IsType<AgentJobSnapshot>(
            await store.LoadJobAsync(snapshot.Job.JobId, CancellationToken.None));
        Assert.Null(claimed.Job.NextAttemptAt);
    }

    [SqlServerConfiguredFact]
    public async Task FutureScheduledJob_DoesNotBlockAnotherEligibleJob()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var scheduled = CreateSnapshot("scheduled-first");
        Assert.True(await store.TryCreateAsync(scheduled, 10, CancellationToken.None));
        var scheduledLease = Assert.IsType<AgentJobLease>(
            await store.TryClaimNextAsync("scheduler", TimeSpan.FromSeconds(10), CancellationToken.None));
        scheduledLease.Snapshot.Job.NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(30);
        Assert.True(await store.SaveLeasedAsync(
            scheduledLease.Snapshot,
            scheduledLease.LeaseOwner,
            scheduledLease.FencingToken,
            releaseLease: true,
            CancellationToken.None));

        var eligible = CreateSnapshot("eligible-second");
        Assert.True(await store.TryCreateAsync(eligible, 10, CancellationToken.None));

        var claim = Assert.IsType<AgentJobLease>(
            await store.TryClaimNextAsync("eligible-worker", TimeSpan.FromSeconds(10), CancellationToken.None));
        Assert.Equal(eligible.Job.JobId, claim.Snapshot.Job.JobId);
    }

    [SqlServerConfiguredFact]
    public async Task CancellationBypassesFutureRetryScheduleAndClearsEligibilityTime()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var snapshot = CreateSnapshot("scheduled-cancellation");
        Assert.True(await store.TryCreateAsync(snapshot, 10, CancellationToken.None));
        var lease = Assert.IsType<AgentJobLease>(
            await store.TryClaimNextAsync("cancellation-scheduler", TimeSpan.FromSeconds(10), CancellationToken.None));
        lease.Snapshot.Job.NextAttemptAt = DateTimeOffset.UtcNow.AddHours(1);
        Assert.True(await store.SaveLeasedAsync(
            lease.Snapshot,
            lease.LeaseOwner,
            lease.FencingToken,
            releaseLease: true,
            CancellationToken.None));

        Assert.True(await store.RequestCancellationAsync(snapshot.Job.JobId, CancellationToken.None));
        var cancellationLease = Assert.IsType<AgentJobLease>(
            await store.TryClaimNextAsync("cancellation-worker", TimeSpan.FromSeconds(10), CancellationToken.None));

        Assert.Equal(snapshot.Job.JobId, cancellationLease.Snapshot.Job.JobId);
        Assert.True(cancellationLease.CancellationRequested);
        Assert.True(cancellationLease.Snapshot.Job.CancellationRequested);
        Assert.Null(cancellationLease.Snapshot.Job.NextAttemptAt);
    }

    [SqlServerConfiguredFact]
    public async Task StaleFencingTokenCannotRewriteRetrySchedule()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var snapshot = CreateSnapshot("stale-retry-schedule");
        Assert.True(await store.TryCreateAsync(snapshot, 10, CancellationToken.None));
        var staleLease = Assert.IsType<AgentJobLease>(
            await store.TryClaimNextAsync("stale-scheduler", TimeSpan.FromSeconds(10), CancellationToken.None));
        staleLease.Snapshot.Job.NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        Assert.True(await store.SaveLeasedAsync(
            staleLease.Snapshot,
            staleLease.LeaseOwner,
            staleLease.FencingToken,
            releaseLease: true,
            CancellationToken.None));

        var winnerLease = Assert.IsType<AgentJobLease>(
            await store.TryClaimNextAsync("winner-scheduler", TimeSpan.FromSeconds(10), CancellationToken.None));
        Assert.True(winnerLease.FencingToken > staleLease.FencingToken);

        staleLease.Snapshot.Job.NextAttemptAt = DateTimeOffset.UtcNow.AddHours(1);
        Assert.False(await store.SaveLeasedAsync(
            staleLease.Snapshot,
            staleLease.LeaseOwner,
            staleLease.FencingToken,
            releaseLease: true,
            CancellationToken.None));
        var loaded = Assert.IsType<AgentJobSnapshot>(
            await store.LoadJobAsync(snapshot.Job.JobId, CancellationToken.None));
        Assert.Null(loaded.Job.NextAttemptAt);
    }

    [SqlServerConfiguredFact]
    public async Task SqlRetryScheduleIsAuthoritativeOverTamperedPayload()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var connectionString = database.ConnectionString!;
        var store = CreateStore(connectionString);
        await store.InitializeAsync(CancellationToken.None);
        var snapshot = CreateSnapshot("authoritative-retry-schedule");
        Assert.True(await store.TryCreateAsync(snapshot, 10, CancellationToken.None));
        var lease = Assert.IsType<AgentJobLease>(
            await store.TryClaimNextAsync("authoritative-scheduler", TimeSpan.FromSeconds(10), CancellationToken.None));
        var notBefore = DateTimeOffset.UtcNow.AddHours(1);
        lease.Snapshot.Job.NextAttemptAt = notBefore;
        Assert.True(await store.SaveLeasedAsync(
            lease.Snapshot,
            lease.LeaseOwner,
            lease.FencingToken,
            releaseLease: true,
            CancellationToken.None));

        await ExecuteSqlAsync(connectionString, $"""
            UPDATE agent.AgentJobs
            SET Payload = JSON_MODIFY(Payload, N'$.nextAttemptAt', N'2000-01-01T00:00:00+00:00')
            WHERE JobId = '{snapshot.Job.JobId:D}';
            """);

        var loaded = Assert.IsType<AgentJobSnapshot>(
            await store.LoadJobAsync(snapshot.Job.JobId, CancellationToken.None));
        Assert.Equal(notBefore, loaded.Job.NextAttemptAt);
        Assert.Null(await store.TryClaimNextAsync(
            "payload-tamper-worker",
            TimeSpan.FromSeconds(10),
            CancellationToken.None));
    }

    [SqlServerConfiguredFact]
    public async Task Claim_ReclaimsExpiredRunningJobAndFencesStaleOwner()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var snapshot = CreateSnapshot("reclaim");
        Assert.True(await store.TryCreateAsync(snapshot, 10, CancellationToken.None));

        var firstLease = Assert.IsType<AgentJobLease>(
            await store.TryClaimNextAsync("worker-a", TimeSpan.FromMilliseconds(300), CancellationToken.None));
        Assert.Equal(AgentJobStatus.Running, firstLease.Snapshot.Job.Status);
        Assert.Null(await store.TryClaimNextAsync("worker-b", TimeSpan.FromSeconds(5), CancellationToken.None));

        await Task.Delay(650);
        var secondLease = Assert.IsType<AgentJobLease>(
            await store.TryClaimNextAsync("worker-b", TimeSpan.FromSeconds(5), CancellationToken.None));

        Assert.Equal(firstLease.Snapshot.Job.JobId, secondLease.Snapshot.Job.JobId);
        Assert.True(secondLease.FencingToken > firstLease.FencingToken);
        Assert.Equal(
            AgentJobLeaseRenewalStatus.Lost,
            await store.RenewLeaseAsync(
                firstLease.Snapshot.Job.JobId,
                firstLease.LeaseOwner,
                firstLease.FencingToken,
                TimeSpan.FromSeconds(5),
                CancellationToken.None));
        Assert.False(await store.SaveLeasedAsync(
            firstLease.Snapshot,
            firstLease.LeaseOwner,
            firstLease.FencingToken,
            false,
            CancellationToken.None));
    }

    [SqlServerConfiguredFact]
    public async Task Claim_ReclaimsExpiredIntegratingJobWithPersistedCancellationForDeferredRecovery()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var snapshot = CreateSnapshot("reclaim-integrating-cancelled");
        Assert.True(await store.TryCreateAsync(snapshot, 10, CancellationToken.None));

        var firstLease = Assert.IsType<AgentJobLease>(
            await store.TryClaimNextAsync("source-worker-a", TimeSpan.FromMilliseconds(300), CancellationToken.None));
        firstLease.Snapshot.Job.Status = AgentJobStatus.Running;
        firstLease.Snapshot.Job.RunStatus = AgentRunStatus.Integrating;
        firstLease.Snapshot.Job.CurrentMessage = "source integration in progress";
        Assert.True(await store.SaveLeasedAsync(
            firstLease.Snapshot,
            firstLease.LeaseOwner,
            firstLease.FencingToken,
            releaseLease: false,
            CancellationToken.None));
        Assert.True(await store.RequestCancellationAsync(firstLease.Snapshot.Job.JobId, CancellationToken.None));

        await Task.Delay(650);
        var takeover = Assert.IsType<AgentJobLease>(
            await store.TryClaimNextAsync("source-worker-b", TimeSpan.FromSeconds(5), CancellationToken.None));

        Assert.Equal(firstLease.Snapshot.Job.JobId, takeover.Snapshot.Job.JobId);
        Assert.True(takeover.FencingToken > firstLease.FencingToken);
        Assert.Equal(AgentJobStatus.Running, takeover.Snapshot.Job.Status);
        Assert.Equal(AgentRunStatus.Integrating, takeover.Snapshot.Job.RunStatus);
        Assert.True(takeover.CancellationRequested);
        Assert.True(takeover.Snapshot.Job.CancellationRequested);
        Assert.Equal(
            AgentJobLeaseRenewalStatus.CancellationRequested,
            await store.RenewLeaseAsync(
                takeover.Snapshot.Job.JobId,
                takeover.LeaseOwner,
                takeover.FencingToken,
                TimeSpan.FromSeconds(5),
                CancellationToken.None));
        Assert.Equal(
            AgentJobLeaseRenewalStatus.Lost,
            await store.RenewLeaseAsync(
                firstLease.Snapshot.Job.JobId,
                firstLease.LeaseOwner,
                firstLease.FencingToken,
                TimeSpan.FromSeconds(5),
                CancellationToken.None));
    }
    [SqlServerConfiguredFact]
    public async Task ActiveLease_RejectsUnleasedSave_HeartbeatSeesCancellation_AndReleaseIsFinal()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var snapshot = CreateSnapshot("leased-save");
        Assert.True(await store.TryCreateAsync(snapshot, 10, CancellationToken.None));
        var lease = Assert.IsType<AgentJobLease>(
            await store.TryClaimNextAsync("worker-c", TimeSpan.FromSeconds(10), CancellationToken.None));

        lease.Snapshot.Job.CurrentMessage = "must not overwrite active lease";
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.SaveAsync(lease.Snapshot, CancellationToken.None));

        Assert.True(await store.RequestCancellationAsync(lease.Snapshot.Job.JobId, CancellationToken.None));
        Assert.Equal(
            AgentJobLeaseRenewalStatus.CancellationRequested,
            await store.RenewLeaseAsync(
                lease.Snapshot.Job.JobId,
                lease.LeaseOwner,
                lease.FencingToken,
                TimeSpan.FromSeconds(10),
                CancellationToken.None));

        var cancelledAt = DateTimeOffset.UtcNow;
        lease.Snapshot.Job.Status = AgentJobStatus.Cancelled;
        lease.Snapshot.Job.RunStatus = AgentRunStatus.Cancelled;
        lease.Snapshot.Job.CancellationRequested = true;
        lease.Snapshot.Job.CompletedAt = cancelledAt;
        lease.Snapshot.Job.WaitState = null;
        lease.Snapshot.Job.Result = null;
        lease.Snapshot.Job.LastEventSequence = 2;
        lease.Snapshot.Events.Add(new AgentJobEvent
        {
            JobId = lease.Snapshot.Job.JobId,
            Sequence = 2,
            Progress = new AgentRunProgress
            {
                Status = AgentRunStatus.Cancelled,
                EventType = "job.cancelled",
                Message = "cancelled",
                Timestamp = cancelledAt
            }
        });
        Assert.True(await store.SaveLeasedAsync(
            lease.Snapshot,
            lease.LeaseOwner,
            lease.FencingToken,
            true,
            CancellationToken.None));
        Assert.Equal(
            AgentJobLeaseRenewalStatus.Lost,
            await store.RenewLeaseAsync(
                lease.Snapshot.Job.JobId,
                lease.LeaseOwner,
                lease.FencingToken,
                TimeSpan.FromSeconds(10),
                CancellationToken.None));

        var loaded = Assert.IsType<AgentJobSnapshot>(
            await store.LoadJobAsync(lease.Snapshot.Job.JobId, CancellationToken.None));
        Assert.Equal(AgentJobStatus.Cancelled, loaded.Job.Status);
        Assert.True(loaded.Job.CancellationRequested);
        Assert.Equal([1L, 2L], loaded.Events.Select(item => item.Sequence).ToArray());
    }

    [SqlServerConfiguredFact]
    public async Task SaveLeased_InsertsOnlyNewEvents_AndLoadEventsUsesSequenceCursor()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var snapshot = CreateSnapshot("events");
        Assert.True(await store.TryCreateAsync(snapshot, 10, CancellationToken.None));
        var lease = Assert.IsType<AgentJobLease>(
            await store.TryClaimNextAsync("worker-events", TimeSpan.FromSeconds(10), CancellationToken.None));
        lease.Snapshot.Events.Add(CreateEvent(lease.Snapshot.Job.JobId, 2, "second"));
        lease.Snapshot.Job.LastEventSequence = 2;

        Assert.True(await store.SaveLeasedAsync(
            lease.Snapshot,
            lease.LeaseOwner,
            lease.FencingToken,
            false,
            CancellationToken.None));
        Assert.True(await store.SaveLeasedAsync(
            lease.Snapshot,
            lease.LeaseOwner,
            lease.FencingToken,
            false,
            CancellationToken.None));

        var afterFirst = await store.LoadEventsAsync(lease.Snapshot.Job.JobId, 1, CancellationToken.None);
        var all = await store.LoadEventsAsync(lease.Snapshot.Job.JobId, 0, CancellationToken.None);
        Assert.Equal(2, all.Count);
        Assert.Equal(2, Assert.Single(afterFirst).Sequence);
    }

    [SqlServerConfiguredTheory]
    [InlineData(AgentJobStatus.ApprovalIntegrating)]
    [InlineData(AgentJobStatus.Rejecting)]
    public async Task DecisionIntent_SubmitPersistsWithoutLease_AndWorkerCanClaim(
        AgentJobStatus decisionStatus)
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var apiStore = CreateStore(database.ConnectionString!);
        var workerStore = CreateStore(database.ConnectionString!);
        await apiStore.InitializeAsync(CancellationToken.None);
        await workerStore.InitializeAsync(CancellationToken.None);
        var intent = await CreateDecisionIntentSnapshotAsync(apiStore, decisionStatus, "async decision");

        Assert.True(await apiStore.TrySubmitDecisionAsync(intent, CancellationToken.None));

        var persisted = Assert.IsType<AgentJobSnapshot>(
            await apiStore.LoadJobAsync(intent.Job.JobId, CancellationToken.None));
        Assert.Equal(decisionStatus, persisted.Job.Status);
        Assert.Equal([1L, 2L], persisted.Events.Select(item => item.Sequence).ToArray());

        var lease = Assert.IsType<AgentJobLease>(await workerStore.TryClaimDecisionAsync(
            intent.Job.JobId,
            "decision-worker",
            TimeSpan.FromSeconds(10),
            CancellationToken.None));
        Assert.Equal(decisionStatus, lease.Snapshot.Job.Status);
        Assert.Equal("decision-worker", lease.LeaseOwner);
        Assert.True(lease.FencingToken >= 1);
    }

    [SqlServerConfiguredFact]
    public async Task DecisionIntent_ConcurrentOppositeDecisions_OnlyOneTransitionCommits()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var firstStore = CreateStore(database.ConnectionString!);
        var secondStore = CreateStore(database.ConnectionString!);
        await firstStore.InitializeAsync(CancellationToken.None);
        await secondStore.InitializeAsync(CancellationToken.None);

        var awaiting = CreateSnapshot("awaiting decision");
        Assert.True(await firstStore.TryCreateAsync(awaiting, 10, CancellationToken.None));
        awaiting.Job.Status = AgentJobStatus.AwaitingApproval;
        await firstStore.SaveAsync(awaiting, CancellationToken.None);

        var approve = Assert.IsType<AgentJobSnapshot>(
            await firstStore.LoadJobAsync(awaiting.Job.JobId, CancellationToken.None));
        approve.Job.Status = AgentJobStatus.ApprovalIntegrating;
        approve.Job.LastEventSequence = 2;
        approve.Events.Add(CreateEvent(approve.Job.JobId, 2, "approve intent"));

        var reject = Assert.IsType<AgentJobSnapshot>(
            await secondStore.LoadJobAsync(awaiting.Job.JobId, CancellationToken.None));
        reject.Job.Status = AgentJobStatus.Rejecting;
        reject.Job.LastEventSequence = 2;
        reject.Events.Add(CreateEvent(reject.Job.JobId, 2, "reject intent"));

        var submissions = await Task.WhenAll(
            firstStore.TrySubmitDecisionAsync(approve, CancellationToken.None),
            secondStore.TrySubmitDecisionAsync(reject, CancellationToken.None));

        Assert.Equal(1, submissions.Count(value => value));
        var persisted = Assert.IsType<AgentJobSnapshot>(
            await firstStore.LoadJobAsync(awaiting.Job.JobId, CancellationToken.None));
        Assert.Contains(persisted.Job.Status, new[]
        {
            AgentJobStatus.ApprovalIntegrating,
            AgentJobStatus.Rejecting
        });
        Assert.Equal(2, persisted.Events.Count);
    }

    [SqlServerConfiguredFact]
    public async Task DecisionIdempotency_OrdinaryAndLeasedSavesCannotForgeRemoveOrChangeMetadata()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var forgedIdempotency = new AgentJobDecisionIdempotency(
            Sha256Hex("forged-new-decision-key"),
            Sha256Hex("forged-new-decision-request"));
        var forgedNew = CreateSnapshot("forged new decision metadata") with
        {
            DecisionIdempotency = forgedIdempotency
        };

        var createException = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.SaveAsync(forgedNew, CancellationToken.None));
        Assert.Contains("atomic decision submission boundary", createException.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0L, await CountJobsAsync(database.ConnectionString!));

        var prepared = await CreateDecisionIntentSnapshotAsync(
            store,
            AgentJobStatus.ApprovalIntegrating,
            "immutable decision metadata");
        var idempotency = new AgentJobDecisionIdempotency(
            Sha256Hex("immutable-decision-key"),
            Sha256Hex("immutable-decision-request"));
        var candidate = prepared with { DecisionIdempotency = idempotency };
        var submitted = await store.SubmitDecisionAsync(
            new AgentJobDecisionSubmission(
                candidate.Job.JobId,
                candidate.Owner,
                idempotency,
                candidate),
            CancellationToken.None);
        Assert.Equal(AgentJobDecisionDisposition.Submitted, submitted.Disposition);

        var persisted = Assert.IsType<AgentJobSnapshot>(await store.LoadJobAsync(
            candidate.Job.JobId,
            CancellationToken.None));
        var changedKey = idempotency with { KeyHash = Sha256Hex("changed-decision-key") };
        var changedRequest = idempotency with { RequestHash = Sha256Hex("changed-decision-request") };
        foreach (var invalid in new AgentJobSnapshot[]
                 {
                     persisted with { DecisionIdempotency = null },
                     persisted with { DecisionIdempotency = changedKey },
                     persisted with { DecisionIdempotency = changedRequest }
                 })
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.SaveAsync(invalid, CancellationToken.None));
            Assert.Contains("decision idempotency metadata", exception.Message, StringComparison.OrdinalIgnoreCase);
        }

        persisted.Job.CurrentMessage = "ordinary exact-metadata save";
        await store.SaveAsync(persisted, CancellationToken.None);
        var afterOrdinarySave = Assert.IsType<AgentJobSnapshot>(await store.LoadJobAsync(
            candidate.Job.JobId,
            CancellationToken.None));
        Assert.Equal(idempotency, afterOrdinarySave.DecisionIdempotency);
        Assert.Equal("ordinary exact-metadata save", afterOrdinarySave.Job.CurrentMessage);

        var lease = Assert.IsType<AgentJobLease>(await store.TryClaimDecisionAsync(
            candidate.Job.JobId,
            "decision-metadata-worker",
            TimeSpan.FromMinutes(5),
            CancellationToken.None));
        foreach (var invalid in new AgentJobSnapshot[]
                 {
                     lease.Snapshot with { DecisionIdempotency = null },
                     lease.Snapshot with { DecisionIdempotency = changedKey },
                     lease.Snapshot with { DecisionIdempotency = changedRequest }
                 })
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.SaveLeasedAsync(
                    invalid,
                    lease.LeaseOwner,
                    lease.FencingToken,
                    releaseLease: false,
                    CancellationToken.None));
            Assert.Contains("decision idempotency metadata", exception.Message, StringComparison.OrdinalIgnoreCase);
        }

        Assert.True(await store.SaveLeasedAsync(
            lease.Snapshot,
            lease.LeaseOwner,
            lease.FencingToken,
            releaseLease: true,
            CancellationToken.None));
        var afterLeasedSave = Assert.IsType<AgentJobSnapshot>(await store.LoadJobAsync(
            candidate.Job.JobId,
            CancellationToken.None));
        Assert.Equal(idempotency, afterLeasedSave.DecisionIdempotency);
    }

    [SqlServerConfiguredTheory]
    [InlineData(AgentJobStatus.ApprovalIntegrating)]
    [InlineData(AgentJobStatus.Rejecting)]
    public async Task DecisionIdempotency_ConcurrentReplayRestartOwnerAndMetadataAreDurable(
        AgentJobStatus decisionStatus)
    {
        database.RequireAvailable();
        await database.ResetAsync();
        const string rawKey = "sql-decision-key-never-persist";
        var keyHash = Sha256Hex("principal-scope:" + rawKey);
        var requestHash = Sha256Hex("decision-request:" + decisionStatus);
        var idempotency = new AgentJobDecisionIdempotency(keyHash, requestHash);
        var operationId = Guid.NewGuid();
        var decisionStartedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var eventTimestamp = decisionStartedAt.AddSeconds(1);
        var creator = CreateStore(database.ConnectionString!);
        await creator.InitializeAsync(CancellationToken.None);
        var prepared = await CreateDecisionIntentSnapshotAsync(
            creator,
            decisionStatus,
            "durable SQL decision");
        prepared.Job.Result = new AgentRunResult
        {
            Approval = new ApprovalCheckpoint
            {
                DecisionOperationId = operationId,
                DecisionStartedAt = decisionStartedAt,
                DecisionJournalVersion = 2,
                DecisionPhase = ApprovalDecisionPhase.Prepared
            }
        };
        prepared.Events[^1].Progress.EventType = "job.approval-decision-started";
        prepared.Events[^1].Progress.Timestamp = eventTimestamp;
        var candidate = prepared with { DecisionIdempotency = idempotency };
        var submission = new AgentJobDecisionSubmission(
            candidate.Job.JobId,
            candidate.Owner,
            idempotency,
            candidate);

        var stores = Enumerable.Range(0, 16)
            .Select(_ => CreateStore(database.ConnectionString!))
            .ToArray();
        await Task.WhenAll(stores.Select(store => store.InitializeAsync(CancellationToken.None)));
        var results = await Task.WhenAll(stores.Select(store => Task.Run(
            () => store.SubmitDecisionAsync(submission, CancellationToken.None))));

        Assert.Equal(1, results.Count(result =>
            result.Disposition == AgentJobDecisionDisposition.Submitted));
        Assert.Equal(15, results.Count(result =>
            result.Disposition == AgentJobDecisionDisposition.ExactReplay));
        Assert.All(results, result =>
        {
            Assert.Equal(idempotency, result.Snapshot?.DecisionIdempotency);
            Assert.Equal(operationId, result.Snapshot?.Job.Result?.Approval?.DecisionOperationId);
            Assert.Equal(decisionStartedAt, result.Snapshot?.Job.Result?.Approval?.DecisionStartedAt);
            var decisionEvent = Assert.Single(
                result.Snapshot?.Events ?? [],
                item => item.Progress.EventType == "job.approval-decision-started");
            Assert.Equal(2, decisionEvent.Sequence);
            Assert.Equal(eventTimestamp, decisionEvent.Progress.Timestamp);
        });

        var restarted = CreateStore(database.ConnectionString!);
        await restarted.InitializeAsync(CancellationToken.None);
        var replay = await restarted.SubmitDecisionAsync(
            submission with { Candidate = null },
            CancellationToken.None);
        Assert.Equal(AgentJobDecisionDisposition.ExactReplay, replay.Disposition);
        Assert.Equal(idempotency, replay.Snapshot?.DecisionIdempotency);
        Assert.Equal(operationId, replay.Snapshot?.Job.Result?.Approval?.DecisionOperationId);
        Assert.Equal(decisionStartedAt, replay.Snapshot?.Job.Result?.Approval?.DecisionStartedAt);
        Assert.Equal(
            eventTimestamp,
            Assert.Single(
                replay.Snapshot?.Events ?? [],
                item => item.Progress.EventType == "job.approval-decision-started")
                .Progress.Timestamp);

        var loaded = Assert.IsType<AgentJobSnapshot>(await restarted.LoadJobAsync(
            candidate.Job.JobId,
            CancellationToken.None));
        Assert.Equal(idempotency, loaded.DecisionIdempotency);
        var startup = Assert.Single(
            await restarted.LoadStartupAsync(CancellationToken.None),
            snapshot => snapshot.Job.JobId == candidate.Job.JobId);
        Assert.Equal(idempotency, startup.DecisionIdempotency);

        var changedAction = await restarted.SubmitDecisionAsync(
            submission with
            {
                Idempotency = new AgentJobDecisionIdempotency(
                    keyHash,
                    Sha256Hex("decision-request:changed-action")),
                Candidate = null
            },
            CancellationToken.None);
        Assert.Equal(AgentJobDecisionDisposition.IdempotencyConflict, changedAction.Disposition);
        var changedMode = await restarted.SubmitDecisionAsync(
            submission with
            {
                Idempotency = new AgentJobDecisionIdempotency(
                    keyHash,
                    Sha256Hex("decision-request:changed-mode")),
                Candidate = null
            },
            CancellationToken.None);
        Assert.Equal(AgentJobDecisionDisposition.IdempotencyConflict, changedMode.Disposition);

        var differentKey = await restarted.SubmitDecisionAsync(
            submission with
            {
                Idempotency = new AgentJobDecisionIdempotency(
                    Sha256Hex("principal-scope:different-key"),
                    Sha256Hex("decision-request:different-key")),
                Candidate = null
            },
            CancellationToken.None);
        Assert.Equal(AgentJobDecisionDisposition.DecisionConflict, differentKey.Disposition);

        var foreignOwner = new AgentResourceOwner(new string('1', 64), new string('2', 64));
        var concealed = await restarted.SubmitDecisionAsync(
            new AgentJobDecisionSubmission(
                candidate.Job.JobId,
                foreignOwner,
                new AgentJobDecisionIdempotency(
                    Sha256Hex("foreign-principal-scope:" + rawKey),
                    Sha256Hex("foreign-decision-request")),
                Candidate: null),
            CancellationToken.None);
        Assert.Equal(AgentJobDecisionDisposition.NotFound, concealed.Disposition);

        var secondJob = CreateSnapshot("decision idempotency cross-job conflict");
        Assert.True(await restarted.TryCreateAsync(secondJob, 10, CancellationToken.None));
        secondJob.Job.Status = AgentJobStatus.AwaitingApproval;
        await restarted.SaveAsync(secondJob, CancellationToken.None);
        var crossJob = await restarted.SubmitDecisionAsync(
            new AgentJobDecisionSubmission(
                secondJob.Job.JobId,
                secondJob.Owner,
                idempotency,
                Candidate: null),
            CancellationToken.None);
        Assert.Equal(AgentJobDecisionDisposition.IdempotencyConflict, crossJob.Disposition);

        var lease = Assert.IsType<AgentJobLease>(await restarted.TryClaimDecisionAsync(
            candidate.Job.JobId,
            "sql-decision-idempotency-worker",
            TimeSpan.FromSeconds(10),
            CancellationToken.None));
        Assert.Equal(idempotency, lease.Snapshot.DecisionIdempotency);
        Assert.Equal(operationId, lease.Snapshot.Job.Result?.Approval?.DecisionOperationId);

        var persisted = await ReadDecisionPersistenceAsync(
            database.ConnectionString!,
            candidate.Job.JobId);
        Assert.Equal(keyHash, persisted.KeyHash);
        Assert.Equal(requestHash, persisted.RequestHash);
        Assert.Matches("^[0-9a-f]{64}$", persisted.KeyHash);
        Assert.Matches("^[0-9a-f]{64}$", persisted.RequestHash);
        Assert.DoesNotContain(rawKey, persisted.JobPayload, StringComparison.Ordinal);
        Assert.All(persisted.EventPayloads, payload =>
            Assert.DoesNotContain(rawKey, payload, StringComparison.Ordinal));
    }

    [SqlServerConfiguredFact]
    public async Task DecisionIdempotency_SafeRetryAcceptsNewGenerationAndKeepsPriorReplay()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var awaiting = CreateSnapshot("decision safe retry");
        Assert.True(await store.TryCreateAsync(awaiting, 10, CancellationToken.None));
        awaiting.Job.Status = AgentJobStatus.AwaitingApproval;
        awaiting.Job.RunStatus = AgentRunStatus.AwaitingApproval;
        awaiting.Job.Result = new AgentRunResult { Approval = new ApprovalCheckpoint() };
        await store.SaveAsync(awaiting, CancellationToken.None);

        var first = new AgentJobDecisionIdempotency(
            Sha256Hex("decision-safe-retry-key-a"),
            Sha256Hex("decision-safe-retry-request-a"));
        var firstCandidate = Assert.IsType<AgentJobSnapshot>(await store.LoadJobAsync(
            awaiting.Job.JobId,
            CancellationToken.None));
        var firstCheckpoint = Assert.IsType<ApprovalCheckpoint>(firstCandidate.Job.Result?.Approval);
        var firstOperation = Guid.NewGuid();
        firstCheckpoint.DecisionOperationId = firstOperation;
        firstCheckpoint.DecisionStartedAt = DateTimeOffset.UtcNow;
        firstCheckpoint.DecisionJournalVersion = 2;
        firstCheckpoint.DecisionPhase = ApprovalDecisionPhase.Prepared;
        firstCandidate.Job.Status = AgentJobStatus.ApprovalIntegrating;
        firstCandidate.Job.RunStatus = AgentRunStatus.Integrating;
        firstCandidate.Job.LastEventSequence = 2;
        firstCandidate.Events.Add(CreateEvent(awaiting.Job.JobId, 2, "first decision"));
        firstCandidate = firstCandidate with { DecisionIdempotency = first };
        Assert.Equal(
            AgentJobDecisionDisposition.Submitted,
            (await store.SubmitDecisionAsync(
                new AgentJobDecisionSubmission(awaiting.Job.JobId, awaiting.Owner, first, firstCandidate),
                CancellationToken.None)).Disposition);

        var retryable = Assert.IsType<AgentJobSnapshot>(await store.LoadJobAsync(
            awaiting.Job.JobId,
            CancellationToken.None));
        var retryCheckpoint = Assert.IsType<ApprovalCheckpoint>(retryable.Job.Result?.Approval);
        retryCheckpoint.DecisionRetryGeneration = 1;
        retryCheckpoint.DecisionOperationId = null;
        retryCheckpoint.DecisionStartedAt = null;
        retryCheckpoint.DecisionExecutionStartedAt = null;
        retryCheckpoint.DecisionPhase = null;
        retryable.Job.Status = AgentJobStatus.AwaitingApproval;
        retryable.Job.RunStatus = AgentRunStatus.AwaitingApproval;
        retryable.Job.LastEventSequence = 3;
        retryable.Events.Add(CreateEvent(awaiting.Job.JobId, 3, "safe retry reset"));
        await store.SaveAsync(retryable, CancellationToken.None);

        var second = new AgentJobDecisionIdempotency(
            Sha256Hex("decision-safe-retry-key-b"),
            Sha256Hex("decision-safe-retry-request-b"));
        var secondCandidate = Assert.IsType<AgentJobSnapshot>(await store.LoadJobAsync(
            awaiting.Job.JobId,
            CancellationToken.None));
        var secondCheckpoint = Assert.IsType<ApprovalCheckpoint>(secondCandidate.Job.Result?.Approval);
        var secondOperation = Guid.NewGuid();
        secondCheckpoint.DecisionOperationId = secondOperation;
        secondCheckpoint.DecisionStartedAt = DateTimeOffset.UtcNow;
        secondCheckpoint.DecisionJournalVersion = 2;
        secondCheckpoint.DecisionPhase = ApprovalDecisionPhase.Prepared;
        secondCandidate.Job.Status = AgentJobStatus.ApprovalIntegrating;
        secondCandidate.Job.RunStatus = AgentRunStatus.Integrating;
        secondCandidate.Job.LastEventSequence = 4;
        secondCandidate.Events.Add(CreateEvent(awaiting.Job.JobId, 4, "second decision"));
        secondCandidate = secondCandidate with { DecisionIdempotency = second };
        var secondResult = await store.SubmitDecisionAsync(
            new AgentJobDecisionSubmission(awaiting.Job.JobId, awaiting.Owner, second, secondCandidate),
            CancellationToken.None);
        Assert.Equal(AgentJobDecisionDisposition.Submitted, secondResult.Disposition);
        Assert.NotEqual(firstOperation, secondOperation);

        Assert.Equal(
            AgentJobDecisionDisposition.ExactReplay,
            (await store.SubmitDecisionAsync(
                new AgentJobDecisionSubmission(awaiting.Job.JobId, awaiting.Owner, first, Candidate: null),
                CancellationToken.None)).Disposition);
        Assert.Equal(
            AgentJobDecisionDisposition.ExactReplay,
            (await store.SubmitDecisionAsync(
                new AgentJobDecisionSubmission(awaiting.Job.JobId, awaiting.Owner, second, Candidate: null),
                CancellationToken.None)).Disposition);

        var terminal = Assert.IsType<AgentJobSnapshot>(await store.LoadJobAsync(
            awaiting.Job.JobId,
            CancellationToken.None));
        terminal.Job.Status = AgentJobStatus.Succeeded;
        terminal.Job.RunStatus = AgentRunStatus.Succeeded;
        terminal.Job.CompletedAt = DateTimeOffset.UtcNow;
        await store.SaveAsync(terminal, CancellationToken.None);
        var third = new AgentJobDecisionIdempotency(
            Sha256Hex("decision-safe-retry-key-c"),
            Sha256Hex("decision-safe-retry-request-c"));
        Assert.Equal(
            AgentJobDecisionDisposition.DecisionConflict,
            (await store.SubmitDecisionAsync(
                new AgentJobDecisionSubmission(awaiting.Job.JobId, awaiting.Owner, third, Candidate: null),
                CancellationToken.None)).Disposition);
    }

    [SqlServerConfiguredFact]
    public async Task DecisionIdempotency_ConcurrentDifferentKeysOnlyOneDecisionCommits()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var firstStore = CreateStore(database.ConnectionString!);
        var secondStore = CreateStore(database.ConnectionString!);
        await firstStore.InitializeAsync(CancellationToken.None);
        await secondStore.InitializeAsync(CancellationToken.None);
        var awaiting = CreateSnapshot("decision different-key CAS");
        Assert.True(await firstStore.TryCreateAsync(awaiting, 10, CancellationToken.None));
        awaiting.Job.Status = AgentJobStatus.AwaitingApproval;
        await firstStore.SaveAsync(awaiting, CancellationToken.None);

        var firstIdempotency = new AgentJobDecisionIdempotency(
            Sha256Hex("decision-key-a"),
            Sha256Hex("decision-request-a"));
        var secondIdempotency = new AgentJobDecisionIdempotency(
            Sha256Hex("decision-key-b"),
            Sha256Hex("decision-request-b"));
        var firstCandidate = PrepareDecisionCandidate(
            Assert.IsType<AgentJobSnapshot>(await firstStore.LoadJobAsync(
                awaiting.Job.JobId,
                CancellationToken.None)),
            AgentJobStatus.ApprovalIntegrating,
            firstIdempotency,
            "approve CAS candidate");
        var secondCandidate = PrepareDecisionCandidate(
            Assert.IsType<AgentJobSnapshot>(await secondStore.LoadJobAsync(
                awaiting.Job.JobId,
                CancellationToken.None)),
            AgentJobStatus.Rejecting,
            secondIdempotency,
            "reject CAS candidate");

        var results = await Task.WhenAll(
            Task.Run(() => firstStore.SubmitDecisionAsync(
                new AgentJobDecisionSubmission(
                    awaiting.Job.JobId,
                    awaiting.Owner,
                    firstIdempotency,
                    firstCandidate),
                CancellationToken.None)),
            Task.Run(() => secondStore.SubmitDecisionAsync(
                new AgentJobDecisionSubmission(
                    awaiting.Job.JobId,
                    awaiting.Owner,
                    secondIdempotency,
                    secondCandidate),
                CancellationToken.None)));

        var submitted = Assert.Single(results, result =>
            result.Disposition == AgentJobDecisionDisposition.Submitted);
        var conflict = Assert.Single(results, result =>
            result.Disposition == AgentJobDecisionDisposition.DecisionConflict);
        var winner = Assert.IsType<AgentJobDecisionIdempotency>(submitted.Snapshot?.DecisionIdempotency);
        Assert.Equal(winner, conflict.Snapshot?.DecisionIdempotency);

        var persisted = Assert.IsType<AgentJobSnapshot>(await firstStore.LoadJobAsync(
            awaiting.Job.JobId,
            CancellationToken.None));
        Assert.Equal(winner, persisted.DecisionIdempotency);
        Assert.Equal(2, persisted.Job.LastEventSequence);
        Assert.Equal([1L, 2L], persisted.Events.Select(item => item.Sequence).ToArray());

        var replay = await firstStore.SubmitDecisionAsync(
            new AgentJobDecisionSubmission(
                awaiting.Job.JobId,
                awaiting.Owner,
                winner,
                Candidate: null),
            CancellationToken.None);
        Assert.Equal(AgentJobDecisionDisposition.ExactReplay, replay.Disposition);
        var loser = winner == firstIdempotency ? secondIdempotency : firstIdempotency;
        var loserReplay = await firstStore.SubmitDecisionAsync(
            new AgentJobDecisionSubmission(
                awaiting.Job.JobId,
                awaiting.Owner,
                loser,
                Candidate: null),
            CancellationToken.None);
        Assert.Equal(AgentJobDecisionDisposition.DecisionConflict, loserReplay.Disposition);

        var row = await ReadDecisionPersistenceAsync(database.ConnectionString!, awaiting.Job.JobId);
        Assert.Equal(winner.KeyHash, row.KeyHash);
        Assert.Equal(winner.RequestHash, row.RequestHash);
    }

    [SqlServerConfiguredTheory]
    [InlineData(AgentJobStatus.ApprovalIntegrating)]
    [InlineData(AgentJobStatus.Rejecting)]
    public async Task DecisionLease_RenewsPersistsAndReleasesForEveryDecisionState(AgentJobStatus decisionStatus)
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        var competingStore = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        await competingStore.InitializeAsync(CancellationToken.None);
        var intent = await CreateDecisionIntentSnapshotAsync(store, decisionStatus, decisionStatus.ToString());
        var leaseOwner = new string('d', 200);

        var lease = Assert.IsType<AgentJobLease>(
            await store.TryBeginDecisionAsync(intent, leaseOwner, TimeSpan.FromSeconds(10), CancellationToken.None));

        Assert.Equal(decisionStatus, lease.Snapshot.Job.Status);
        Assert.Equal(leaseOwner, lease.LeaseOwner);
        Assert.Null(await competingStore.TryClaimDecisionAsync(
            lease.Snapshot.Job.JobId,
            "competing-worker",
            TimeSpan.FromSeconds(10),
            CancellationToken.None));
        Assert.Equal(
            AgentJobLeaseRenewalStatus.Renewed,
            await store.RenewLeaseAsync(
                lease.Snapshot.Job.JobId,
                lease.LeaseOwner,
                lease.FencingToken,
                TimeSpan.FromSeconds(10),
                CancellationToken.None));

        lease.Snapshot.Job.CurrentMessage = "decision checkpoint persisted";
        lease.Snapshot.Events.Add(CreateEvent(lease.Snapshot.Job.JobId, 3, "decision checkpoint persisted"));
        lease.Snapshot.Job.LastEventSequence = 3;
        Assert.True(await store.SaveLeasedAsync(
            lease.Snapshot,
            lease.LeaseOwner,
            lease.FencingToken,
            false,
            CancellationToken.None));

        lease.Snapshot.Job.Status = AgentJobStatus.AwaitingApproval;
        Assert.True(await store.SaveLeasedAsync(
            lease.Snapshot,
            lease.LeaseOwner,
            lease.FencingToken,
            true,
            CancellationToken.None));
        Assert.Equal(
            AgentJobLeaseRenewalStatus.Lost,
            await store.RenewLeaseAsync(
                lease.Snapshot.Job.JobId,
                lease.LeaseOwner,
                lease.FencingToken,
                TimeSpan.FromSeconds(10),
                CancellationToken.None));

        var loaded = Assert.IsType<AgentJobSnapshot>(
            await store.LoadJobAsync(lease.Snapshot.Job.JobId, CancellationToken.None));
        Assert.Equal(AgentJobStatus.AwaitingApproval, loaded.Job.Status);
        Assert.Equal("decision checkpoint persisted", loaded.Job.CurrentMessage);
        Assert.Equal([1L, 2L, 3L], loaded.Events.Select(item => item.Sequence).ToArray());
    }

    [SqlServerConfiguredTheory]
    [InlineData(AgentJobStatus.ApprovalIntegrating)]
    [InlineData(AgentJobStatus.Rejecting)]
    public async Task DecisionClaim_ExpiredLeaseIsClaimedOnceAcrossWorkersAndFencesStaleOwner(
        AgentJobStatus decisionStatus)
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var creator = CreateStore(database.ConnectionString!);
        var workerB = CreateStore(database.ConnectionString!);
        var workerC = CreateStore(database.ConnectionString!);
        await creator.InitializeAsync(CancellationToken.None);
        await workerB.InitializeAsync(CancellationToken.None);
        await workerC.InitializeAsync(CancellationToken.None);
        var intent = await CreateDecisionIntentSnapshotAsync(creator, decisionStatus, "decision takeover");
        var staleLease = Assert.IsType<AgentJobLease>(
            await creator.TryBeginDecisionAsync(
                intent,
                "decision-worker-a",
                TimeSpan.FromMinutes(1),
                CancellationToken.None));

        Assert.Null(await workerB.TryClaimDecisionAsync(
            staleLease.Snapshot.Job.JobId,
            "decision-worker-b",
            TimeSpan.FromSeconds(10),
            CancellationToken.None));
        Assert.Null(await workerC.TryClaimNextDecisionAsync(
            "decision-worker-c",
            TimeSpan.FromSeconds(10),
            CancellationToken.None));

        await ExpireLeaseAsync(database.ConnectionString!, staleLease.Snapshot.Job.JobId);
        var claims = await Task.WhenAll(
            Task.Run(() => workerB.TryClaimDecisionAsync(
                staleLease.Snapshot.Job.JobId,
                "decision-worker-b",
                TimeSpan.FromSeconds(10),
                CancellationToken.None)),
            Task.Run(() => workerC.TryClaimNextDecisionAsync(
                "decision-worker-c",
                TimeSpan.FromSeconds(10),
                CancellationToken.None)));

        var takeover = Assert.Single(claims.Where(claim => claim is not null).Select(claim => claim!));
        Assert.Equal(staleLease.Snapshot.Job.JobId, takeover.Snapshot.Job.JobId);
        Assert.Equal(decisionStatus, takeover.Snapshot.Job.Status);
        Assert.True(takeover.FencingToken > staleLease.FencingToken);
        Assert.Equal(
            AgentJobLeaseRenewalStatus.Lost,
            await creator.RenewLeaseAsync(
                staleLease.Snapshot.Job.JobId,
                staleLease.LeaseOwner,
                staleLease.FencingToken,
                TimeSpan.FromSeconds(10),
                CancellationToken.None));
        Assert.False(await creator.SaveLeasedAsync(
            staleLease.Snapshot,
            staleLease.LeaseOwner,
            staleLease.FencingToken,
            false,
            CancellationToken.None));
        Assert.Equal(
            AgentJobLeaseRenewalStatus.Renewed,
            await (takeover.LeaseOwner == "decision-worker-b" ? workerB : workerC).RenewLeaseAsync(
                takeover.Snapshot.Job.JobId,
                takeover.LeaseOwner,
                takeover.FencingToken,
                TimeSpan.FromSeconds(10),
                CancellationToken.None));
    }

    [SqlServerConfiguredFact]
    public async Task ClaimNext_FencingTokenBoundaryAdvancesOnceThenExhaustionFailsClosedWithoutMutation()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var connectionString = database.ConnectionString!;
        var store = CreateStore(connectionString);
        await store.InitializeAsync(CancellationToken.None);

        var exhausted = CreateSnapshot("fencing-exhausted-oldest");
        var lastAvailable = CreateSnapshot("fencing-last-available");
        Assert.True(await store.TryCreateAsync(exhausted, 10, CancellationToken.None));
        Assert.True(await store.TryCreateAsync(lastAvailable, 10, CancellationToken.None));
        await SetFencingTokenAsync(connectionString, exhausted.Job.JobId, long.MaxValue, releaseLease: true);
        await SetFencingTokenAsync(connectionString, lastAvailable.Job.JobId, long.MaxValue - 1, releaseLease: true);

        var lastLease = Assert.IsType<AgentJobLease>(await store.TryClaimNextAsync(
            "fencing-last-worker",
            TimeSpan.FromSeconds(10),
            CancellationToken.None));
        Assert.Equal(lastAvailable.Job.JobId, lastLease.Snapshot.Job.JobId);
        Assert.Equal(long.MaxValue, lastLease.FencingToken);

        var before = await ReadLeaseMutationStateAsync(connectionString, exhausted.Job.JobId);
        var exception = await Assert.ThrowsAsync<AgentJobFencingTokenExhaustedException>(
            () => store.TryClaimNextAsync(
                "fencing-exhausted-worker",
                TimeSpan.FromSeconds(10),
                CancellationToken.None));
        var after = await ReadLeaseMutationStateAsync(connectionString, exhausted.Job.JobId);

        Assert.Null(exception.InnerException);
        Assert.Equal(before, after);
    }

    [SqlServerConfiguredFact]
    public async Task BeginDecision_FencingTokenExhaustionFailsClosedWithoutJobOrEventMutation()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var connectionString = database.ConnectionString!;
        var store = CreateStore(connectionString);
        await store.InitializeAsync(CancellationToken.None);
        var intent = await CreateDecisionIntentSnapshotAsync(
            store,
            AgentJobStatus.ApprovalIntegrating,
            "begin-decision-fencing-exhausted");
        await SetFencingTokenAsync(connectionString, intent.Job.JobId, long.MaxValue, releaseLease: true);
        var before = await ReadLeaseMutationStateAsync(connectionString, intent.Job.JobId);

        var exception = await Assert.ThrowsAsync<AgentJobFencingTokenExhaustedException>(
            () => store.TryBeginDecisionAsync(
                intent,
                "begin-decision-fencing-worker",
                TimeSpan.FromSeconds(10),
                CancellationToken.None));
        var after = await ReadLeaseMutationStateAsync(connectionString, intent.Job.JobId);

        Assert.Null(exception.InnerException);
        Assert.Equal(before, after);
    }

    [SqlServerConfiguredFact]
    public async Task DecisionClaim_FencingTokenBoundaryAdvancesOnceThenExhaustionFailsClosedWithoutMutation()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var connectionString = database.ConnectionString!;
        var store = CreateStore(connectionString);
        await store.InitializeAsync(CancellationToken.None);
        var intent = await CreateDecisionIntentSnapshotAsync(
            store,
            AgentJobStatus.ApprovalIntegrating,
            "decision-claim-fencing-boundary");
        var initialLease = Assert.IsType<AgentJobLease>(await store.TryBeginDecisionAsync(
            intent,
            "decision-fencing-preparer",
            TimeSpan.FromSeconds(10),
            CancellationToken.None));
        await SetFencingTokenAsync(
            connectionString,
            initialLease.Snapshot.Job.JobId,
            long.MaxValue - 1,
            releaseLease: true);

        var lastLease = Assert.IsType<AgentJobLease>(await store.TryClaimDecisionAsync(
            initialLease.Snapshot.Job.JobId,
            "decision-fencing-last-worker",
            TimeSpan.FromSeconds(10),
            CancellationToken.None));
        Assert.Equal(long.MaxValue, lastLease.FencingToken);
        await SetFencingTokenAsync(
            connectionString,
            lastLease.Snapshot.Job.JobId,
            long.MaxValue,
            releaseLease: true);
        var before = await ReadLeaseMutationStateAsync(connectionString, lastLease.Snapshot.Job.JobId);

        var exception = await Assert.ThrowsAsync<AgentJobFencingTokenExhaustedException>(
            () => store.TryClaimDecisionAsync(
                lastLease.Snapshot.Job.JobId,
                "decision-fencing-exhausted-worker",
                TimeSpan.FromSeconds(10),
                CancellationToken.None));
        var after = await ReadLeaseMutationStateAsync(connectionString, lastLease.Snapshot.Job.JobId);

        Assert.Null(exception.InnerException);
        Assert.Equal(before, after);
    }

    [SqlServerConfiguredFact]
    public async Task ClaimNextDecision_FencingTokenExhaustedOldestDoesNotBlockHealthyCandidate()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var connectionString = database.ConnectionString!;
        var store = CreateStore(connectionString);
        await store.InitializeAsync(CancellationToken.None);

        var exhaustedIntent = await CreateDecisionIntentSnapshotAsync(
            store,
            AgentJobStatus.ApprovalIntegrating,
            "decision-queue-fencing-exhausted");
        var exhaustedLease = Assert.IsType<AgentJobLease>(await store.TryBeginDecisionAsync(
            exhaustedIntent,
            "decision-queue-exhausted-preparer",
            TimeSpan.FromSeconds(10),
            CancellationToken.None));
        await SetFencingTokenAsync(
            connectionString,
            exhaustedLease.Snapshot.Job.JobId,
            long.MaxValue,
            releaseLease: true);

        var lastAvailableIntent = await CreateDecisionIntentSnapshotAsync(
            store,
            AgentJobStatus.ApprovalIntegrating,
            "decision-queue-fencing-last-available");
        var lastAvailableLease = Assert.IsType<AgentJobLease>(await store.TryBeginDecisionAsync(
            lastAvailableIntent,
            "decision-queue-last-preparer",
            TimeSpan.FromSeconds(10),
            CancellationToken.None));
        await SetFencingTokenAsync(
            connectionString,
            lastAvailableLease.Snapshot.Job.JobId,
            long.MaxValue - 1,
            releaseLease: true);

        var claimed = Assert.IsType<AgentJobLease>(await store.TryClaimNextDecisionAsync(
            "decision-queue-last-worker",
            TimeSpan.FromSeconds(10),
            CancellationToken.None));
        Assert.Equal(lastAvailableLease.Snapshot.Job.JobId, claimed.Snapshot.Job.JobId);
        Assert.Equal(long.MaxValue, claimed.FencingToken);

        var before = await ReadLeaseMutationStateAsync(connectionString, exhaustedLease.Snapshot.Job.JobId);
        var exception = await Assert.ThrowsAsync<AgentJobFencingTokenExhaustedException>(
            () => store.TryClaimNextDecisionAsync(
                "decision-queue-exhausted-worker",
                TimeSpan.FromSeconds(10),
                CancellationToken.None));
        var after = await ReadLeaseMutationStateAsync(connectionString, exhaustedLease.Snapshot.Job.JobId);

        Assert.Null(exception.InnerException);
        Assert.Equal(before, after);
    }

    [SqlServerConfiguredFact]
    public async Task RequestCancellation_CancelsQueuedJobBeforeItCanBeClaimed()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var snapshot = CreateSnapshot("queued-cancel");
        Assert.True(await store.TryCreateAsync(snapshot, 10, CancellationToken.None));

        Assert.True(await store.RequestCancellationAsync(snapshot.Job.JobId, CancellationToken.None));
        Assert.Null(await store.TryClaimNextAsync("worker-cancel", TimeSpan.FromSeconds(5), CancellationToken.None));
        var loaded = Assert.IsType<AgentJobSnapshot>(
            await store.LoadJobAsync(snapshot.Job.JobId, CancellationToken.None));
        Assert.Equal(AgentJobStatus.Cancelled, loaded.Job.Status);
        Assert.True(loaded.Job.CancellationRequested);
    }

    private static async Task SetFencingTokenAsync(
        string connectionString,
        Guid jobId,
        long fencingToken,
        bool releaseLease)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE agent.AgentJobs
            SET FencingToken = @FencingToken,
                LeaseOwner = CASE WHEN @ReleaseLease = 1 THEN NULL ELSE LeaseOwner END,
                LeaseExpiresAt = CASE WHEN @ReleaseLease = 1 THEN NULL ELSE LeaseExpiresAt END
            WHERE JobId = @JobId;
            """;
        command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = fencingToken });
        command.Parameters.Add(new SqlParameter("@ReleaseLease", SqlDbType.Bit) { Value = releaseLease });
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId });
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private static async Task<AgentJobLeaseMutationState> ReadLeaseMutationStateAsync(
        string connectionString,
        Guid jobId)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Status,
                   Payload,
                   UpdatedAt,
                   CancellationRequested,
                   NextAttemptAt,
                   LeaseOwner,
                   LeaseExpiresAt,
                   FencingToken,
                   (SELECT COUNT_BIG(*) FROM agent.AgentJobEvents WHERE JobId = @JobId) AS EventCount
            FROM agent.AgentJobs
            WHERE JobId = @JobId;
            """;
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId });
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new AgentJobLeaseMutationState(
            (AgentJobStatus)reader.GetByte(0),
            reader.GetString(1),
            reader.GetDateTimeOffset(2),
            reader.GetBoolean(3),
            reader.IsDBNull(4) ? null : reader.GetDateTimeOffset(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetDateTimeOffset(6),
            reader.GetInt64(7),
            reader.GetInt64(8));
    }

    private sealed record AgentJobLeaseMutationState(
        AgentJobStatus Status,
        string Payload,
        DateTimeOffset UpdatedAt,
        bool CancellationRequested,
        DateTimeOffset? NextAttemptAt,
        string? LeaseOwner,
        DateTimeOffset? LeaseExpiresAt,
        long FencingToken,
        long EventCount);

    private static AgentDeploymentRouteIdentity CreateRoute(char digestCharacter) =>
        new(AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion, new string(digestCharacter, 64));

    private static async Task<AgentDeploymentRouteIdentity?> ReadDeploymentRouteAsync(
        string connectionString,
        Guid jobId)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DeploymentRouteSchemaVersion, DeploymentRouteSha256
            FROM agent.AgentJobs
            WHERE JobId = @JobId;
            """;
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId });
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        if (reader.IsDBNull(0) && reader.IsDBNull(1)) return null;
        Assert.False(reader.IsDBNull(0));
        Assert.False(reader.IsDBNull(1));
        return new AgentDeploymentRouteIdentity(reader.GetInt16(0), reader.GetString(1));
    }

    private static async Task<SubmissionAdmissionState> ReadSubmissionAdmissionStateAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Mode,
                   Version,
                   UpdatedAt,
                   (SELECT COUNT_BIG(*) FROM agent.AgentSubmissionAdmissionEvents)
            FROM agent.AgentSubmissionAdmissionControl
            WHERE ControlId = 1;
            """;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new SubmissionAdmissionState(
            reader.GetByte(0),
            reader.GetInt64(1),
            reader.GetDateTimeOffset(2),
            reader.GetInt64(3));
    }

    private static async Task ExecuteSubmissionAdmissionModeChangeAsync(
        string connectionString,
        long expectedVersion,
        byte newMode,
        string changeTicketSha256,
        string actorSha256)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await ExecuteSubmissionAdmissionModeChangeAsync(
            connection,
            transaction: null,
            expectedVersion,
            newMode,
            changeTicketSha256,
            actorSha256);
    }

    private static async Task ExecuteSubmissionAdmissionModeChangeAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        long expectedVersion,
        byte newMode,
        string changeTicketSha256,
        string actorSha256)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = "agent.SetAgentSubmissionAdmissionMode";
        command.Parameters.Add(new SqlParameter("@ExpectedVersion", SqlDbType.BigInt) { Value = expectedVersion });
        command.Parameters.Add(new SqlParameter("@NewMode", SqlDbType.TinyInt) { Value = newMode });
        command.Parameters.Add(new SqlParameter("@ChangeTicketSha256", SqlDbType.VarChar, 128)
        {
            Value = changeTicketSha256
        });
        command.Parameters.Add(new SqlParameter("@ActorSha256", SqlDbType.VarChar, 128)
        {
            Value = actorSha256
        });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> CountAdmissionAuditMatchAsync(
        string connectionString,
        long version,
        byte mode,
        string changeTicketSha256,
        string actorSha256)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT_BIG(*)
            FROM agent.AgentSubmissionAdmissionEvents
            WHERE Version = @Version
              AND Mode = @Mode
              AND ChangeTicketSha256 = @ChangeTicketSha256
              AND ActorSha256 = @ActorSha256;
            """;
        command.Parameters.Add(new SqlParameter("@Version", SqlDbType.BigInt) { Value = version });
        command.Parameters.Add(new SqlParameter("@Mode", SqlDbType.TinyInt) { Value = mode });
        command.Parameters.Add(new SqlParameter("@ChangeTicketSha256", SqlDbType.Char, 64)
        {
            Value = changeTicketSha256
        });
        command.Parameters.Add(new SqlParameter("@ActorSha256", SqlDbType.Char, 64)
        {
            Value = actorSha256
        });
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<long> CountJobsAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT_BIG(*) FROM agent.AgentJobs;";
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task AssertSqlErrorAsync(int expectedNumber, Func<Task> action)
    {
        var exception = await Assert.ThrowsAsync<SqlException>(action);
        Assert.Equal(expectedNumber, exception.Number);
    }

    private sealed record SubmissionAdmissionState(
        byte Mode,
        long Version,
        DateTimeOffset UpdatedAt,
        long AuditEventCount);
    private static async Task ExecuteSqlAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static SqlServerAgentJobStore CreateReadOnlyStore(string connectionString)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:CodingAgent"] = connectionString,
                ["AgentJobs:ImportLegacyJsonOnEmpty"] = "false"
            })
            .Build();
        var legacy = new FileAgentJobStore(
            Path.Combine(Path.GetTempPath(), "CodingAgent", "sql-store-readonly-tests", Guid.NewGuid().ToString("N")),
            NullLogger<FileAgentJobStore>.Instance);
        return SqlServerAgentJobStore.CreateReadOnly(
            configuration,
            legacy,
            NullLogger<SqlServerAgentJobStore>.Instance,
            new AgentJobOptions());
    }

    private static SqlServerAgentJobStore CreateImportingStore(
        string connectionString,
        string legacyPath,
        AgentResourceOwner? legacyImportOwner = null,
        bool configureLegacyImportOwner = true)
    {
        legacyImportOwner ??= AgentResourceOwner.LocalDevelopment;
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:CodingAgent"] = connectionString,
            ["AgentJobs:ImportLegacyJsonOnEmpty"] = "true"
        };
        if (configureLegacyImportOwner)
        {
            values["AgentJobs:LegacyJsonImportOwner:TenantIdSha256"] = legacyImportOwner.TenantIdSha256;
            values["AgentJobs:LegacyJsonImportOwner:PrincipalIdSha256"] = legacyImportOwner.PrincipalIdSha256;
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
        var legacy = new FileAgentJobStore(
            legacyPath,
            NullLogger<FileAgentJobStore>.Instance);
        return new SqlServerAgentJobStore(
            configuration,
            legacy,
            NullLogger<SqlServerAgentJobStore>.Instance,
            new AgentDeploymentRouteIdentity(
                AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion,
                new string('a', 64)),
            new AgentJobOptions());
    }

    private static SqlServerAgentJobStore CreateStore(
        string connectionString,
        int maxEventsPerJob = 5_000,
        AgentDeploymentRouteIdentity? deploymentRoute = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:CodingAgent"] = connectionString,
                ["AgentJobs:ImportLegacyJsonOnEmpty"] = "false"
            })
            .Build();
        var legacy = new FileAgentJobStore(
            Path.Combine(Path.GetTempPath(), "CodingAgent", "sql-store-tests", Guid.NewGuid().ToString("N")),
            NullLogger<FileAgentJobStore>.Instance);
        return new SqlServerAgentJobStore(
            configuration,
            legacy,
            NullLogger<SqlServerAgentJobStore>.Instance,
            deploymentRoute ?? new AgentDeploymentRouteIdentity(
                AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion,
                new string('a', 64)),
            new AgentJobOptions { MaxEventsPerJob = maxEventsPerJob });
    }

    private static async Task<AgentJobSnapshot> CreateDecisionIntentSnapshotAsync(
        SqlServerAgentJobStore store,
        AgentJobStatus decisionStatus,
        string message)
    {
        var snapshot = CreateSnapshot(message);
        Assert.True(await store.TryCreateAsync(snapshot, 10, CancellationToken.None));
        snapshot.Job.Status = AgentJobStatus.AwaitingApproval;
        await store.SaveAsync(snapshot, CancellationToken.None);

        var intent = Assert.IsType<AgentJobSnapshot>(
            await store.LoadJobAsync(snapshot.Job.JobId, CancellationToken.None));
        EnsurePreparedDecisionCheckpoint(intent);
        intent.Job.Status = decisionStatus;
        intent.Job.CurrentMessage = $"{message} intent";
        intent.Job.LastEventSequence = 2;
        intent.Events.Add(CreateEvent(intent.Job.JobId, 2, $"{message} intent"));
        return intent;
    }

    private static AgentJobSnapshot PrepareDecisionCandidate(
        AgentJobSnapshot snapshot,
        AgentJobStatus decisionStatus,
        AgentJobDecisionIdempotency idempotency,
        string message)
    {
        EnsurePreparedDecisionCheckpoint(snapshot);
        snapshot.Job.Status = decisionStatus;
        snapshot.Job.CurrentMessage = message;
        snapshot.Job.LastEventSequence = 2;
        snapshot.Events.Add(CreateEvent(snapshot.Job.JobId, 2, message));
        return snapshot with { DecisionIdempotency = idempotency };
    }

    private static void EnsurePreparedDecisionCheckpoint(AgentJobSnapshot snapshot)
    {
        snapshot.Job.Result ??= new AgentRunResult();
        snapshot.Job.Result.Approval ??= new ApprovalCheckpoint();
        var checkpoint = snapshot.Job.Result.Approval;
        checkpoint.DecisionOperationId ??= Guid.NewGuid();
        checkpoint.DecisionStartedAt ??= DateTimeOffset.UtcNow;
        checkpoint.DecisionJournalVersion = 2;
        checkpoint.DecisionPhase ??= ApprovalDecisionPhase.Prepared;
    }

    private static async Task<(
        string KeyHash,
        string RequestHash,
        string JobPayload,
        string[] EventPayloads)> ReadDecisionPersistenceAsync(
        string connectionString,
        Guid jobId)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        string keyHash;
        string requestHash;
        string jobPayload;
        await using (var jobCommand = connection.CreateCommand())
        {
            jobCommand.CommandText = """
                SELECT DecisionIdempotencyKeyHash, DecisionIdempotencyRequestHash, Payload
                FROM agent.AgentJobs
                WHERE JobId = @JobId;
                """;
            jobCommand.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId });
            await using var reader = await jobCommand.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.False(reader.IsDBNull(0));
            Assert.False(reader.IsDBNull(1));
            keyHash = reader.GetString(0);
            requestHash = reader.GetString(1);
            jobPayload = reader.GetString(2);
        }

        var eventPayloads = new List<string>();
        await using (var eventCommand = connection.CreateCommand())
        {
            eventCommand.CommandText = """
                SELECT Payload
                FROM agent.AgentJobEvents
                WHERE JobId = @JobId
                ORDER BY Sequence;
                """;
            eventCommand.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId });
            await using var reader = await eventCommand.ExecuteReaderAsync();
            while (await reader.ReadAsync()) eventPayloads.Add(reader.GetString(0));
        }

        return (keyHash, requestHash, jobPayload, eventPayloads.ToArray());
    }

    private static async Task ExpireLeaseAsync(string connectionString, Guid jobId)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE agent.AgentJobs
            SET LeaseExpiresAt = DATEADD(MILLISECOND, -1, SYSUTCDATETIME())
            WHERE JobId = @JobId;
            """;
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId });
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private async Task<string> CreateLegacyPayloadDatabaseWithJobsAsync(
        params (Guid JobId, string Payload)[] jobs)
    {
        var connectionString = await database.CreateDatabaseAsync("""
            CREATE SCHEMA agent AUTHORIZATION dbo;
            GO
            CREATE TABLE agent.AgentJobs
            (
                JobId uniqueidentifier NOT NULL CONSTRAINT PK_AgentJobs PRIMARY KEY,
                Payload nvarchar(max) NOT NULL,
                UpdatedAt datetimeoffset(7) NOT NULL
            );
            CREATE TABLE agent.AgentJobEvents
            (
                JobId uniqueidentifier NOT NULL,
                Sequence bigint NOT NULL,
                Payload nvarchar(max) NOT NULL,
                CreatedAt datetimeoffset(7) NOT NULL,
                CONSTRAINT PK_AgentJobEvents PRIMARY KEY (JobId, Sequence)
            );
            """);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        foreach (var (jobId, payload) in jobs)
        {
            await using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO agent.AgentJobs (JobId, Payload, UpdatedAt)
                VALUES (@JobId, @Payload, SYSUTCDATETIME());
                """;
            insert.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId });
            insert.Parameters.Add(new SqlParameter("@Payload", SqlDbType.NVarChar, -1) { Value = payload });
            Assert.Equal(1, await insert.ExecuteNonQueryAsync());
        }
        return connectionString;
    }

    private async Task<string> CreateLegacyPayloadDatabaseAsync(Guid jobId, string payload)
    {
        var connectionString = await database.CreateDatabaseAsync("""
            CREATE SCHEMA agent AUTHORIZATION dbo;
            GO
            CREATE TABLE agent.AgentJobs
            (
                JobId uniqueidentifier NOT NULL CONSTRAINT PK_AgentJobs PRIMARY KEY,
                Payload nvarchar(max) NOT NULL,
                UpdatedAt datetimeoffset(7) NOT NULL
            );
            CREATE TABLE agent.AgentJobEvents
            (
                JobId uniqueidentifier NOT NULL,
                Sequence bigint NOT NULL,
                Payload nvarchar(max) NOT NULL,
                CreatedAt datetimeoffset(7) NOT NULL,
                CONSTRAINT PK_AgentJobEvents PRIMARY KEY (JobId, Sequence)
            );
            """);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO agent.AgentJobs (JobId, Payload, UpdatedAt)
            VALUES (@JobId, @Payload, SYSUTCDATETIME());
            """;
        insert.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId });
        insert.Parameters.Add(new SqlParameter("@Payload", SqlDbType.NVarChar, -1) { Value = payload });
        Assert.Equal(1, await insert.ExecuteNonQueryAsync());
        return connectionString;
    }

    private static AgentJobSnapshot CreateSnapshot(
        string message,
        AgentJobIdempotency? idempotency = null,
        Guid? parentJobId = null,
        int attempt = 1,
        Guid? jobId = null)
    {
        var job = new AgentRunJob
        {
            JobId = jobId ?? Guid.NewGuid(),
            CurrentMessage = message,
            LastEventSequence = 1,
            ParentJobId = parentJobId,
            Attempt = attempt
        };
        return new AgentJobSnapshot(job, [CreateEvent(job.JobId, 1, message)])
        {
            Idempotency = idempotency
        };
    }

    private static async Task MarkSucceededAsync(
        SqlServerAgentJobStore store,
        AgentJobSnapshot snapshot)
    {
        snapshot.Job.Status = AgentJobStatus.Succeeded;
        snapshot.Job.RunStatus = AgentRunStatus.Succeeded;
        snapshot.Job.CompletedAt = DateTimeOffset.UtcNow;
        await store.SaveAsync(snapshot, CancellationToken.None);
    }

    private static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static AgentJobEvent CreateEvent(Guid jobId, long sequence, string message) => new()
    {
        JobId = jobId,
        Sequence = sequence,
        Progress = new AgentRunProgress
        {
            EventType = "test",
            Message = message,
            Timestamp = DateTimeOffset.UtcNow
        }
    };
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SqlServerAgentJobStoreCollection : ICollectionFixture<SqlServerAgentJobStoreDatabase>
{
    public const string Name = "SQL Server durable agent job store";
}

public sealed class SqlServerAgentJobStoreDatabase : IAsyncLifetime
{
    private readonly ConcurrentBag<string> _databases = [];
    private string? _masterConnectionString;

    public bool IsAvailable => ConnectionString is not null;
    public string? ConnectionString { get; private set; }
    public string UnavailableReason { get; private set; } =
        "SQL Server integration fixture has not completed initialization.";

    public void RequireAvailable()
    {
        if (IsAvailable) return;
        throw Xunit.Sdk.SkipException.ForSkip(UnavailableReason);
    }

    public async Task InitializeAsync()
    {
        _masterConnectionString = Environment.GetEnvironmentVariable("CODING_AGENT_SQL_TEST_MASTER_CONNECTION");
        if (string.IsNullOrWhiteSpace(_masterConnectionString))
        {
            if (IsEnabled(Environment.GetEnvironmentVariable("CODING_AGENT_REQUIRE_SQL_TESTS")))
            {
                throw new InvalidOperationException(
                    "SQL integration tests are required, but CODING_AGENT_SQL_TEST_MASTER_CONNECTION is not configured.");
            }

            UnavailableReason = SqlServerTestEnvironment.MissingConnectionReason;
            return;
        }

        ConnectionString = await CreateDatabaseAsync(File.ReadAllText(FindSchemaScript()));
        await SetSubmissionAdmissionModeAsync(ConnectionString, expectedVersion: 1, newMode: 0);
        UnavailableReason = string.Empty;
    }

    public async Task DisposeAsync()
    {
        if (_masterConnectionString is null) return;
        await DisposeDatabasesAsync(_databases, async databaseName =>
        {
            await using var connection = new SqlConnection(WithDatabase(_masterConnectionString, "master"));
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                IF DB_ID(@DatabaseName) IS NOT NULL
                BEGIN
                    ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{databaseName}];
                END;
                """;
            command.Parameters.Add(new SqlParameter("@DatabaseName", SqlDbType.NVarChar, 128) { Value = databaseName });
            await command.ExecuteNonQueryAsync();
        });
    }

    internal static async Task DisposeDatabasesAsync(
        ConcurrentBag<string> databases,
        Func<string, Task> dropDatabaseAsync)
    {
        ArgumentNullException.ThrowIfNull(databases);
        ArgumentNullException.ThrowIfNull(dropDatabaseAsync);

        // Snapshot this pass so failures and later registrations cannot create an unbounded retry loop.
        var pending = new List<string>();
        while (databases.TryTake(out var databaseName)) pending.Add(databaseName);
        var failures = new List<Exception>();
        foreach (var databaseName in pending)
        {
            try
            {
                await dropDatabaseAsync(databaseName);
            }
            catch (Exception error)
            {
                databases.Add(databaseName);
                failures.Add(new InvalidOperationException(
                    $"Failed to clean up owned SQL fixture database '{databaseName}'.", error));
            }
        }

        if (failures.Count != 0)
            throw new AggregateException(
                "SQL fixture cleanup failed; failed databases remain tracked for a later teardown attempt.", failures);
    }

    public async Task ResetAsync()
    {
        if (ConnectionString is null) return;
        // Never erase append-only evidence or disable integrity guards to reuse a database.
        // Prior generations remain fixture-owned and are disposed at collection teardown.
        var connectionString = await CreateDatabaseAsync(File.ReadAllText(FindSchemaScript()));
        await SetSubmissionAdmissionModeAsync(connectionString, expectedVersion: 1, newMode: 0);
        ConnectionString = connectionString;
    }

    public async Task<string> CreateDatabaseAsync(string schema)
    {
        if (_masterConnectionString is null)
            throw new InvalidOperationException("SQL integration tests are disabled.");

        var databaseName = "CodingAgentStoreTest_" + Guid.NewGuid().ToString("N");
        await using (var connection = new SqlConnection(WithDatabase(_masterConnectionString, "master")))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE DATABASE [{databaseName}];";
            await command.ExecuteNonQueryAsync();
        }
        _databases.Add(databaseName);

        var databaseConnection = WithDatabase(_masterConnectionString, databaseName);
        await SqlServerFixtureFileGrowth.ConfigureAsync(databaseConnection);
        if (!string.IsNullOrWhiteSpace(schema))
            await ExecuteBatchesAsync(databaseConnection, schema);
        return databaseConnection;
    }

    private static async Task SetSubmissionAdmissionModeAsync(
        string connectionString,
        long expectedVersion,
        byte newMode)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = "agent.SetAgentSubmissionAdmissionMode";
        command.Parameters.Add(new SqlParameter("@ExpectedVersion", SqlDbType.BigInt) { Value = expectedVersion });
        command.Parameters.Add(new SqlParameter("@NewMode", SqlDbType.TinyInt) { Value = newMode });
        command.Parameters.Add(new SqlParameter("@ChangeTicketSha256", SqlDbType.VarChar, 128)
        {
            Value = new string('a', 64)
        });
        command.Parameters.Add(new SqlParameter("@ActorSha256", SqlDbType.VarChar, 128)
        {
            Value = new string('b', 64)
        });
        await command.ExecuteNonQueryAsync();
    }
    public Task ApplySchemaAsync(
        string connectionString,
        AgentResourceOwner? legacyOwner = null) =>
        ExecuteBatchesAsync(connectionString, File.ReadAllText(FindSchemaScript()), legacyOwner);

    private static async Task ExecuteBatchesAsync(
        string connectionString,
        string script,
        AgentResourceOwner? legacyOwner = null)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        if (legacyOwner is not null)
        {
            await using var ownerCommand = connection.CreateCommand();
            ownerCommand.CommandText = """
                EXEC sys.sp_set_session_context
                    @key = N'AgentLegacyOwnerTenantIdSha256',
                    @value = @TenantIdSha256,
                    @read_only = 1;
                EXEC sys.sp_set_session_context
                    @key = N'AgentLegacyOwnerPrincipalIdSha256',
                    @value = @PrincipalIdSha256,
                    @read_only = 1;
                """;
            ownerCommand.Parameters.Add(new SqlParameter("@TenantIdSha256", SqlDbType.VarChar, 64)
            {
                Value = legacyOwner.TenantIdSha256
            });
            ownerCommand.Parameters.Add(new SqlParameter("@PrincipalIdSha256", SqlDbType.VarChar, 64)
            {
                Value = legacyOwner.PrincipalIdSha256
            });
            await ownerCommand.ExecuteNonQueryAsync();
        }

        foreach (var batch in Regex.Split(script, @"^\s*GO\s*(?:--.*)?$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(batch)) continue;
            await using var command = connection.CreateCommand();
            command.CommandText = batch;
            command.CommandTimeout = 60;
            await command.ExecuteNonQueryAsync();
        }
    }

    public static string FindSchemaScript() =>
        RepositoryTestPaths.GetRepositoryFile("docs", "sql-server-schema.sql");

    private static bool IsEnabled(string? value) =>
        string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase);

    private static string WithDatabase(string connectionString, string databaseName)
    {
        var builder = new SqlConnectionStringBuilder(connectionString)
        {
            InitialCatalog = databaseName,
            TrustServerCertificate = true
        };
        return builder.ConnectionString;
    }
}
