using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class AgentJobStoreTests : IDisposable
{
    private readonly string _storage = Path.Combine(
        Path.GetTempPath(), "coding-agent-store-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task FileStore_RoundTripsAndAtomicallyOverwritesSnapshot()
    {
        var store = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        var decisionStartedAt = DateTimeOffset.UtcNow;
        var job = new AgentRunJob
        {
            Status = AgentJobStatus.AwaitingApproval,
            RunStatus = AgentRunStatus.AwaitingApproval,
            WaitState = new AgentJobWaitState { Kind = AgentJobWaitKind.CommandExecution },
            CurrentMessage = "first",
            LastEventSequence = 1,
            Result = new AgentRunResult
            {
                Approval = new ApprovalCheckpoint
                {
                    DecisionJournalVersion = 1,
                    DecisionExecutionStartedAt = decisionStartedAt
                }
            }
        };
        var first = new AgentJobEvent
        {
            JobId = job.JobId,
            Sequence = 1,
            Progress = new AgentRunProgress { EventType = "first", Message = "first" }
        };
        await store.SaveAsync(new AgentJobSnapshot(job, [first]), CancellationToken.None);

        job.CurrentMessage = "second";
        job.LastEventSequence = 2;
        var second = new AgentJobEvent
        {
            JobId = job.JobId,
            Sequence = 2,
            Progress = new AgentRunProgress { EventType = "second", Message = "second" }
        };
        await store.SaveAsync(new AgentJobSnapshot(job, [first, second]), CancellationToken.None);

        var loaded = Assert.Single(await store.LoadAsync(CancellationToken.None));
        Assert.Equal(job.JobId, loaded.Job.JobId);
        Assert.Equal("second", loaded.Job.CurrentMessage);
        Assert.Equal(2, loaded.Events.Count);
        Assert.Equal(AgentJobWaitKind.CommandExecution, loaded.Job.WaitState?.Kind);
        Assert.Equal(1, loaded.Job.Result?.Approval?.DecisionJournalVersion);
        Assert.Equal(decisionStartedAt, loaded.Job.Result?.Approval?.DecisionExecutionStartedAt);
        Assert.Empty(Directory.EnumerateFiles(_storage, "*.tmp"));
    }

    [Fact]
    public async Task FileStore_RoundTripsApprovalGitEvidenceV2()
    {
        var store = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        var checkpoint = CreateApprovalGitEvidenceV2();
        var job = new AgentRunJob
        {
            Result = new AgentRunResult { Approval = checkpoint }
        };

        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        var loaded = Assert.Single(await store.LoadAsync(CancellationToken.None));
        AssertApprovalGitEvidenceV2(checkpoint,
            loaded.Job.Result?.Approval ?? throw new Xunit.Sdk.XunitException("Approval checkpoint missing."));
    }

    [Fact]
    public async Task FileStore_SavePreservesIdempotencyMetadata_AndRejectsMutation()
    {
        var store = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        var job = new AgentRunJob { CurrentMessage = "created" };
        var idempotency = new AgentJobIdempotency(new string('a', 64), new string('b', 64));
        var created = new AgentJobSnapshot(job, []) { Idempotency = idempotency };
        Assert.Equal(
            AgentJobCreateDisposition.Created,
            (await store.TryCreateIdempotentAsync(created, 10, CancellationToken.None)).Disposition);

        job.CurrentMessage = "updated";
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);
        var loaded = Assert.Single(await store.LoadAsync(CancellationToken.None));
        Assert.Equal(idempotency, loaded.Idempotency);

        var changed = new AgentJobSnapshot(job, [])
        {
            Idempotency = new AgentJobIdempotency(new string('c', 64), new string('d', 64))
        };
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.SaveAsync(changed, CancellationToken.None));
        Assert.Contains("immutable", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FileStore_DecisionIdempotency_IsAtomicRestartDurableOwnerScopedAndRawKeyFree()
    {
        const string rawKey = "prod-decision-key-never-persist";
        var store = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        var owner = AgentResourceOwner.LocalDevelopment;
        var job = new AgentRunJob
        {
            Status = AgentJobStatus.AwaitingApproval,
            RunStatus = AgentRunStatus.AwaitingApproval,
            WaitState = new AgentJobWaitState { Kind = AgentJobWaitKind.SourceIntegration },
            CurrentMessage = "awaiting durable decision"
        };
        await store.SaveAsync(new AgentJobSnapshot(job, []) { Owner = owner }, CancellationToken.None);

        var operationId = Guid.NewGuid();
        var decisionStartedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var eventTimestamp = decisionStartedAt.AddSeconds(1);
        var idempotency = new AgentJobDecisionIdempotency(new string('a', 64), new string('b', 64));
        var candidateJob = new AgentRunJob
        {
            JobId = job.JobId,
            Request = job.Request,
            Status = AgentJobStatus.ApprovalIntegrating,
            RunStatus = AgentRunStatus.AwaitingApproval,
            WaitState = job.WaitState,
            CurrentMessage = "durable decision submitted",
            Result = new AgentRunResult
            {
                Approval = new ApprovalCheckpoint
                {
                    DecisionOperationId = operationId,
                    DecisionStartedAt = decisionStartedAt,
                    DecisionJournalVersion = 2,
                    DecisionPhase = ApprovalDecisionPhase.Prepared
                }
            },
            Attempt = job.Attempt,
            LastEventSequence = 1,
            CreatedAt = job.CreatedAt
        };
        var decisionEvent = new AgentJobEvent
        {
            JobId = job.JobId,
            Sequence = 1,
            Progress = new AgentRunProgress
            {
                Status = AgentRunStatus.AwaitingApproval,
                EventType = "job.approval-decision-started",
                Message = "durable decision submitted",
                Timestamp = eventTimestamp
            }
        };
        var candidate = new AgentJobSnapshot(candidateJob, [decisionEvent])
        {
            Owner = owner,
            DecisionIdempotency = idempotency
        };
        var submission = new AgentJobDecisionSubmission(job.JobId, owner, idempotency, candidate);

        var results = await Task.WhenAll(Enumerable.Range(0, 32)
            .Select(_ => store.SubmitDecisionAsync(submission, CancellationToken.None)));

        Assert.Equal(1, results.Count(result => result.Disposition == AgentJobDecisionDisposition.Submitted));
        Assert.Equal(31, results.Count(result => result.Disposition == AgentJobDecisionDisposition.ExactReplay));
        Assert.All(results, result =>
        {
            Assert.Equal(operationId, result.Snapshot?.Job.Result?.Approval?.DecisionOperationId);
            Assert.Equal(decisionStartedAt, result.Snapshot?.Job.Result?.Approval?.DecisionStartedAt);
            var persistedEvent = Assert.Single(result.Snapshot?.Events ?? []);
            Assert.Equal(1, persistedEvent.Sequence);
            Assert.Equal(eventTimestamp, persistedEvent.Progress.Timestamp);
        });

        var persistedJson = await File.ReadAllTextAsync(Path.Combine(_storage, $"{job.JobId:N}.json"));
        Assert.DoesNotContain(rawKey, persistedJson, StringComparison.Ordinal);
        Assert.Contains(idempotency.KeyHash, persistedJson, StringComparison.Ordinal);
        Assert.Contains(idempotency.RequestHash, persistedJson, StringComparison.Ordinal);

        var restarted = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await restarted.InitializeAsync(CancellationToken.None);
        var replay = await restarted.SubmitDecisionAsync(
            new AgentJobDecisionSubmission(job.JobId, owner, idempotency, Candidate: null),
            CancellationToken.None);
        Assert.Equal(AgentJobDecisionDisposition.ExactReplay, replay.Disposition);
        Assert.Equal(operationId, replay.Snapshot?.Job.Result?.Approval?.DecisionOperationId);
        Assert.Equal(decisionStartedAt, replay.Snapshot?.Job.Result?.Approval?.DecisionStartedAt);
        Assert.Equal(eventTimestamp, Assert.Single(replay.Snapshot?.Events ?? []).Progress.Timestamp);

        var requestConflict = await restarted.SubmitDecisionAsync(
            new AgentJobDecisionSubmission(
                job.JobId,
                owner,
                new AgentJobDecisionIdempotency(idempotency.KeyHash, new string('c', 64)),
                Candidate: null),
            CancellationToken.None);
        Assert.Equal(AgentJobDecisionDisposition.IdempotencyConflict, requestConflict.Disposition);

        var differentKey = await restarted.SubmitDecisionAsync(
            new AgentJobDecisionSubmission(
                job.JobId,
                owner,
                new AgentJobDecisionIdempotency(new string('d', 64), new string('e', 64)),
                Candidate: null),
            CancellationToken.None);
        Assert.Equal(AgentJobDecisionDisposition.DecisionConflict, differentKey.Disposition);

        var foreignOwner = new AgentResourceOwner(new string('1', 64), new string('2', 64));
        var concealed = await restarted.SubmitDecisionAsync(
            new AgentJobDecisionSubmission(
                job.JobId,
                foreignOwner,
                new AgentJobDecisionIdempotency(new string('f', 64), new string('0', 64)),
                Candidate: null),
            CancellationToken.None);
        Assert.Equal(AgentJobDecisionDisposition.NotFound, concealed.Disposition);

        var secondJob = new AgentRunJob
        {
            Status = AgentJobStatus.AwaitingApproval,
            RunStatus = AgentRunStatus.AwaitingApproval
        };
        await restarted.SaveAsync(
            new AgentJobSnapshot(secondJob, []) { Owner = owner },
            CancellationToken.None);
        var crossJobConflict = await restarted.SubmitDecisionAsync(
            new AgentJobDecisionSubmission(secondJob.JobId, owner, idempotency, Candidate: null),
            CancellationToken.None);
        Assert.Equal(AgentJobDecisionDisposition.IdempotencyConflict, crossJobConflict.Disposition);

        var removedMetadata = replay.Snapshot! with { DecisionIdempotency = null };
        var removal = await Assert.ThrowsAsync<InvalidOperationException>(
            () => restarted.SaveAsync(removedMetadata, CancellationToken.None));
        Assert.Contains("cannot be removed", removal.Message, StringComparison.OrdinalIgnoreCase);

        var changedMetadata = replay.Snapshot! with
        {
            DecisionIdempotency = new AgentJobDecisionIdempotency(new string('3', 64), new string('4', 64))
        };
        var mutation = await Assert.ThrowsAsync<InvalidOperationException>(
            () => restarted.SaveAsync(changedMetadata, CancellationToken.None));
        Assert.Contains("immutable", mutation.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FileStore_DecisionIdempotency_SafeRetryAcceptsNewGenerationAndKeepsPriorReplay()
    {
        var store = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        var owner = AgentResourceOwner.LocalDevelopment;
        var job = new AgentRunJob
        {
            Status = AgentJobStatus.AwaitingApproval,
            RunStatus = AgentRunStatus.AwaitingApproval,
            WaitState = new AgentJobWaitState { Kind = AgentJobWaitKind.SourceIntegration },
            Result = new AgentRunResult { Approval = new ApprovalCheckpoint() }
        };
        await store.SaveAsync(new AgentJobSnapshot(job, []) { Owner = owner }, CancellationToken.None);

        var first = new AgentJobDecisionIdempotency(new string('a', 64), new string('b', 64));
        var firstOperation = Guid.NewGuid();
        var firstCandidate = CreateDecisionCandidate(
            Assert.IsType<AgentJobSnapshot>(await ((IAgentJobStore)store).LoadJobAsync(job.JobId, CancellationToken.None)),
            first,
            firstOperation,
            retryGeneration: 0,
            sequence: 1);
        Assert.Equal(
            AgentJobDecisionDisposition.Submitted,
            (await store.SubmitDecisionAsync(
                new AgentJobDecisionSubmission(job.JobId, owner, first, firstCandidate),
                CancellationToken.None)).Disposition);

        var retryable = Assert.IsType<AgentJobSnapshot>(await ((IAgentJobStore)store).LoadJobAsync(job.JobId, CancellationToken.None));
        var checkpoint = Assert.IsType<ApprovalCheckpoint>(retryable.Job.Result?.Approval);
        checkpoint.DecisionOperationId = null;
        checkpoint.DecisionStartedAt = null;
        checkpoint.DecisionExecutionStartedAt = null;
        checkpoint.DecisionPhase = null;
        checkpoint.DecisionRetryGeneration = 1;
        retryable.Job.Status = AgentJobStatus.AwaitingApproval;
        retryable.Job.RunStatus = AgentRunStatus.AwaitingApproval;
        retryable.Job.WaitState = new AgentJobWaitState { Kind = AgentJobWaitKind.SourceIntegration };
        retryable.Job.LastEventSequence = 2;
        retryable.Events.Add(new AgentJobEvent
        {
            JobId = job.JobId,
            Sequence = 2,
            Progress = new AgentRunProgress
            {
                Status = AgentRunStatus.AwaitingApproval,
                EventType = "approval.retryable-failure",
                Message = "safe to retry"
            }
        });
        await store.SaveAsync(retryable, CancellationToken.None);

        var firstReplayBeforeRetry = await store.SubmitDecisionAsync(
            new AgentJobDecisionSubmission(job.JobId, owner, first, Candidate: null),
            CancellationToken.None);
        Assert.Equal(AgentJobDecisionDisposition.ExactReplay, firstReplayBeforeRetry.Disposition);

        var second = new AgentJobDecisionIdempotency(new string('c', 64), new string('d', 64));
        var secondOperation = Guid.NewGuid();
        var secondCandidate = CreateDecisionCandidate(
            Assert.IsType<AgentJobSnapshot>(await ((IAgentJobStore)store).LoadJobAsync(job.JobId, CancellationToken.None)),
            second,
            secondOperation,
            retryGeneration: 1,
            sequence: 3);
        var secondSubmission = await store.SubmitDecisionAsync(
            new AgentJobDecisionSubmission(job.JobId, owner, second, secondCandidate),
            CancellationToken.None);
        Assert.Equal(AgentJobDecisionDisposition.Submitted, secondSubmission.Disposition);
        Assert.NotEqual(firstOperation, secondOperation);

        var firstReplayAfterRetry = await store.SubmitDecisionAsync(
            new AgentJobDecisionSubmission(job.JobId, owner, first, Candidate: null),
            CancellationToken.None);
        Assert.Equal(AgentJobDecisionDisposition.ExactReplay, firstReplayAfterRetry.Disposition);
        var secondReplay = await store.SubmitDecisionAsync(
            new AgentJobDecisionSubmission(job.JobId, owner, second, Candidate: null),
            CancellationToken.None);
        Assert.Equal(AgentJobDecisionDisposition.ExactReplay, secondReplay.Disposition);

        var terminal = Assert.IsType<AgentJobSnapshot>(await ((IAgentJobStore)store).LoadJobAsync(job.JobId, CancellationToken.None));
        terminal.Job.Status = AgentJobStatus.Succeeded;
        terminal.Job.RunStatus = AgentRunStatus.Succeeded;
        terminal.Job.CompletedAt = DateTimeOffset.UtcNow;
        await store.SaveAsync(terminal, CancellationToken.None);
        var third = new AgentJobDecisionIdempotency(new string('e', 64), new string('f', 64));
        var terminalConflict = await store.SubmitDecisionAsync(
            new AgentJobDecisionSubmission(job.JobId, owner, third, Candidate: null),
            CancellationToken.None);
        Assert.Equal(AgentJobDecisionDisposition.DecisionConflict, terminalConflict.Disposition);
    }

    private static AgentJobSnapshot CreateDecisionCandidate(
        AgentJobSnapshot snapshot,
        AgentJobDecisionIdempotency idempotency,
        Guid operationId,
        int retryGeneration,
        long sequence)
    {
        var checkpoint = Assert.IsType<ApprovalCheckpoint>(snapshot.Job.Result?.Approval);
        checkpoint.DecisionOperationId = operationId;
        checkpoint.DecisionStartedAt = DateTimeOffset.UtcNow;
        checkpoint.DecisionJournalVersion = 2;
        checkpoint.DecisionPhase = ApprovalDecisionPhase.Prepared;
        checkpoint.DecisionRetryGeneration = retryGeneration;
        snapshot.Job.Status = AgentJobStatus.ApprovalIntegrating;
        snapshot.Job.RunStatus = AgentRunStatus.Integrating;
        snapshot.Job.WaitState = null;
        snapshot.Job.LastEventSequence = sequence;
        snapshot.Events.Add(new AgentJobEvent
        {
            JobId = snapshot.Job.JobId,
            Sequence = sequence,
            Progress = new AgentRunProgress
            {
                Status = AgentRunStatus.Integrating,
                EventType = "approval.integration.started",
                Message = $"decision generation {retryGeneration}"
            }
        });
        return snapshot with { DecisionIdempotency = idempotency };
    }

    [Fact]
    public async Task FileStore_LoadRejectsCorruptDecisionIdempotencyDigest()
    {
        var job = new AgentRunJob
        {
            Status = AgentJobStatus.ApprovalIntegrating,
            RunStatus = AgentRunStatus.AwaitingApproval
        };
        await WriteSnapshotFileAsync(new AgentJobSnapshot(job, [])
        {
            DecisionIdempotency = new AgentJobDecisionIdempotency(
                "A" + new string('a', 63),
                new string('b', 64))
        });
        var store = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.LoadAsync(CancellationToken.None));

        Assert.Contains("requires repair", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("lowercase SHA-256", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FileStore_CoordinatedAdmission_PreservesArbitrationOrderAndDoesNotPersistDenial()
    {
        var store = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        var idempotency = new AgentJobIdempotency(new string('a', 64), new string('b', 64));
        var original = new AgentJobSnapshot(new AgentRunJob(), []) { Idempotency = idempotency };
        Assert.Equal(
            AgentJobCreateDisposition.Created,
            (await store.TryCreateIdempotentAsync(original, 1, CancellationToken.None)).Disposition);

        var replayReservationCalls = 0;
        var replay = new AgentJobSnapshot(new AgentRunJob(), []) { Idempotency = idempotency };
        var replayed = await store.TryCreateIdempotentWithAdmissionAsync(
            replay,
            1,
            10,
            new AgentJobCreateAdmissionReservation(
                () =>
                {
                    replayReservationCalls++;
                    return false;
                },
                () => throw new InvalidOperationException("An unacquired replay reservation cannot be released.")),
            CancellationToken.None);
        Assert.Equal(AgentJobCreateDisposition.Replayed, replayed.Disposition);
        Assert.Equal(original.Job.JobId, replayed.Snapshot?.Job.JobId);
        Assert.Equal(0, replayReservationCalls);

        var capacityReservationCalls = 0;
        var capacity = await store.TryCreateIdempotentWithAdmissionAsync(
            new AgentJobSnapshot(new AgentRunJob(), [])
            {
                Idempotency = new AgentJobIdempotency(new string('c', 64), new string('d', 64))
            },
            1,
            10,
            new AgentJobCreateAdmissionReservation(
                () =>
                {
                    capacityReservationCalls++;
                    return false;
                },
                () => throw new InvalidOperationException("An unacquired capacity reservation cannot be released.")),
            CancellationToken.None);
        Assert.Equal(AgentJobCreateDisposition.CapacityExceeded, capacity.Disposition);
        Assert.Equal(0, capacityReservationCalls);

        original.Job.Status = AgentJobStatus.Succeeded;
        original.Job.RunStatus = AgentRunStatus.Succeeded;
        original.Job.CompletedAt = DateTimeOffset.UtcNow;
        await store.SaveAsync(original, CancellationToken.None);
        var localReservationCalls = 0;
        var denied = await store.TryCreateIdempotentWithAdmissionAsync(
            new AgentJobSnapshot(new AgentRunJob(), [])
            {
                Idempotency = new AgentJobIdempotency(new string('e', 64), new string('f', 64))
            },
            1,
            10,
            new AgentJobCreateAdmissionReservation(
                () =>
                {
                    localReservationCalls++;
                    return false;
                },
                () => throw new InvalidOperationException("A denied local reservation cannot be released.")),
            CancellationToken.None);
        Assert.Equal(AgentJobCreateDisposition.LocalAdmissionUnavailable, denied.Disposition);
        Assert.Equal(1, localReservationCalls);
        Assert.Single(await store.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task FileStore_CoordinatedAdmission_ReleasesReservationWhenPersistenceFails()
    {
        var store = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        var snapshot = new AgentJobSnapshot(new AgentRunJob(), [])
        {
            Idempotency = new AgentJobIdempotency(new string('a', 64), new string('b', 64))
        };
        Directory.CreateDirectory(Path.Combine(_storage, $"{snapshot.Job.JobId:N}.json"));
        var acquired = 0;
        var released = 0;
        var reservation = new AgentJobCreateAdmissionReservation(
            () =>
            {
                acquired++;
                return true;
            },
            () => released++);

        var exception = await Record.ExceptionAsync(() => store.TryCreateIdempotentWithAdmissionAsync(
            snapshot,
            1,
            10,
            reservation,
            CancellationToken.None));

        Assert.True(exception is IOException or UnauthorizedAccessException, exception?.ToString());
        Assert.Equal(1, acquired);
        Assert.Equal(1, released);
        Assert.False(reservation.IsHeld);
        Assert.Empty(Directory.EnumerateFiles(_storage, "*.tmp", SearchOption.TopDirectoryOnly));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileStore_ConcurrentDistinctRetryCreates_AdmitOneDirectSuccessor(bool useDifferentKeys)
    {
        var store = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        var parent = new AgentRunJob
        {
            Status = AgentJobStatus.Succeeded,
            RunStatus = AgentRunStatus.Succeeded,
            CompletedAt = DateTimeOffset.UtcNow,
            Attempt = 1
        };
        await store.SaveAsync(new AgentJobSnapshot(parent, []), CancellationToken.None);

        AgentJobSnapshot CreateChild(char digest)
        {
            var child = new AgentRunJob
            {
                ParentJobId = parent.JobId,
                Attempt = 2
            };
            return new AgentJobSnapshot(child, [])
            {
                Idempotency = useDifferentKeys
                    ? new AgentJobIdempotency(new string(digest, 64), new string(digest, 64))
                    : null
            };
        }

        var results = await Task.WhenAll(
            store.TryCreateIdempotentAsync(CreateChild('a'), 10, CancellationToken.None),
            store.TryCreateIdempotentAsync(CreateChild('b'), 10, CancellationToken.None));

        Assert.Equal(1, results.Count(result => result.Disposition == AgentJobCreateDisposition.Created));
        Assert.Equal(1, results.Count(result => result.Disposition == AgentJobCreateDisposition.SuccessorExists));
        var created = Assert.Single(results, result => result.Disposition == AgentJobCreateDisposition.Created);
        var conflict = Assert.Single(results, result => result.Disposition == AgentJobCreateDisposition.SuccessorExists);
        Assert.Equal(created.Snapshot?.Job.JobId, conflict.Snapshot?.Job.JobId);
        Assert.Equal(2, (await store.LoadAsync(CancellationToken.None)).Count);
    }

    [Fact]
    public async Task FileStore_RetryChain_AllowsOneSuccessorPerGeneration()
    {
        var store = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        var parent = new AgentRunJob
        {
            Status = AgentJobStatus.Succeeded,
            RunStatus = AgentRunStatus.Succeeded,
            CompletedAt = DateTimeOffset.UtcNow,
            Attempt = 1
        };
        await store.SaveAsync(new AgentJobSnapshot(parent, []), CancellationToken.None);

        var child = new AgentRunJob { ParentJobId = parent.JobId, Attempt = 2 };
        var childResult = await store.TryCreateIdempotentAsync(
            new AgentJobSnapshot(child, []),
            10,
            CancellationToken.None);
        Assert.Equal(AgentJobCreateDisposition.Created, childResult.Disposition);

        child.Status = AgentJobStatus.Succeeded;
        child.RunStatus = AgentRunStatus.Succeeded;
        child.CompletedAt = DateTimeOffset.UtcNow;
        await store.SaveAsync(new AgentJobSnapshot(child, []), CancellationToken.None);

        var grandchild = new AgentRunJob { ParentJobId = child.JobId, Attempt = 3 };
        var grandchildResult = await store.TryCreateIdempotentAsync(
            new AgentJobSnapshot(grandchild, []),
            10,
            CancellationToken.None);

        Assert.Equal(AgentJobCreateDisposition.Created, grandchildResult.Disposition);
        Assert.Equal(3, (await store.LoadAsync(CancellationToken.None)).Count);
    }

    [Fact]
    public async Task FileStore_RetryAttemptBudget_AllowsBoundaryAndRejectsNextAttemptBeforeCapacity()
    {
        var store = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        var root = new AgentRunJob
        {
            Status = AgentJobStatus.Succeeded,
            RunStatus = AgentRunStatus.Succeeded,
            CompletedAt = DateTimeOffset.UtcNow,
            Attempt = 1
        };
        await store.SaveAsync(new AgentJobSnapshot(root, []), CancellationToken.None);

        var child = new AgentRunJob { ParentJobId = root.JobId, Attempt = 2 };
        var boundary = await store.TryCreateIdempotentAsync(
            new AgentJobSnapshot(child, []),
            10,
            2,
            CancellationToken.None);
        Assert.Equal(AgentJobCreateDisposition.Created, boundary.Disposition);

        child.Status = AgentJobStatus.Succeeded;
        child.RunStatus = AgentRunStatus.Succeeded;
        child.CompletedAt = DateTimeOffset.UtcNow;
        await store.SaveAsync(new AgentJobSnapshot(child, []), CancellationToken.None);
        await store.SaveAsync(new AgentJobSnapshot(new AgentRunJob(), []), CancellationToken.None);

        var grandchild = new AgentRunJob { ParentJobId = child.JobId, Attempt = 3 };
        var rejected = await store.TryCreateIdempotentAsync(
            new AgentJobSnapshot(grandchild, []),
            1,
            2,
            CancellationToken.None);

        Assert.Equal(AgentJobCreateDisposition.RetryAttemptLimitExceeded, rejected.Disposition);
        Assert.Equal(3, (await store.LoadAsync(CancellationToken.None)).Count);
    }

    [Fact]
    public async Task FileStore_RetryAttemptBudget_ReplayAndSuccessorConflictWinAfterLimitIsLowered()
    {
        var store = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        var root = new AgentRunJob
        {
            Status = AgentJobStatus.Succeeded,
            RunStatus = AgentRunStatus.Succeeded,
            CompletedAt = DateTimeOffset.UtcNow,
            Attempt = 1
        };
        await store.SaveAsync(new AgentJobSnapshot(root, []), CancellationToken.None);
        var idempotency = new AgentJobIdempotency(new string('a', 64), new string('b', 64));
        var child = new AgentJobSnapshot(new AgentRunJob
        {
            ParentJobId = root.JobId,
            Attempt = 2
        }, [])
        {
            Idempotency = idempotency
        };
        Assert.Equal(
            AgentJobCreateDisposition.Created,
            (await store.TryCreateIdempotentAsync(child, 10, 2, CancellationToken.None)).Disposition);

        var replay = new AgentJobSnapshot(new AgentRunJob
        {
            ParentJobId = root.JobId,
            Attempt = 2
        }, [])
        {
            Idempotency = idempotency
        };
        var replayed = await store.TryCreateIdempotentAsync(replay, 10, 1, CancellationToken.None);
        Assert.Equal(AgentJobCreateDisposition.Replayed, replayed.Disposition);
        Assert.Equal(child.Job.JobId, replayed.Snapshot?.Job.JobId);

        var distinct = new AgentJobSnapshot(new AgentRunJob
        {
            ParentJobId = root.JobId,
            Attempt = 2
        }, [])
        {
            Idempotency = new AgentJobIdempotency(new string('c', 64), new string('d', 64))
        };
        var successorConflict = await store.TryCreateIdempotentAsync(
            distinct,
            10,
            1,
            CancellationToken.None);
        Assert.Equal(AgentJobCreateDisposition.SuccessorExists, successorConflict.Disposition);
        Assert.Equal(child.Job.JobId, successorConflict.Snapshot?.Job.JobId);
        Assert.Equal(2, (await store.LoadAsync(CancellationToken.None)).Count);
    }

    [Fact]
    public async Task FileStore_SaveRejectsRetryLineageMutation()
    {
        var store = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        var parent = new AgentRunJob { Status = AgentJobStatus.Succeeded };
        await store.SaveAsync(new AgentJobSnapshot(parent, []), CancellationToken.None);
        var child = new AgentRunJob { ParentJobId = parent.JobId, Attempt = 2 };
        await store.TryCreateIdempotentAsync(new AgentJobSnapshot(child, []), 10, CancellationToken.None);

        child.ParentJobId = Guid.NewGuid();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.SaveAsync(new AgentJobSnapshot(child, []), CancellationToken.None));

        Assert.Contains("immutable", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FileStore_InvalidJsonFailsClosed()
    {
        var store = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(_storage, "invalid.json"), "not-json");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.LoadAsync(CancellationToken.None));

        Assert.Contains("invalid persisted job", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FileStore_PersistedOrphanRetryFailsClosed()
    {
        var store = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        var child = new AgentJobSnapshot(new AgentRunJob
        {
            ParentJobId = Guid.NewGuid(),
            Attempt = 2
        }, []);
        await WriteSnapshotFileAsync(child);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.LoadAsync(CancellationToken.None));

        Assert.Contains("parent", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("does not exist", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(AgentJobStatus.Queued, 2, "terminal")]
    [InlineData(AgentJobStatus.Succeeded, 3, "attempt")]
    public async Task FileStore_PersistedRetryTopologyMismatchFailsClosed(
        AgentJobStatus parentStatus,
        int childAttempt,
        string expectedMessage)
    {
        var store = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        var parent = new AgentRunJob
        {
            Status = parentStatus,
            RunStatus = parentStatus == AgentJobStatus.Succeeded
                ? AgentRunStatus.Succeeded
                : AgentRunStatus.Pending,
            Attempt = 1
        };
        var child = new AgentRunJob
        {
            ParentJobId = parent.JobId,
            Attempt = childAttempt
        };
        await WriteSnapshotFileAsync(new AgentJobSnapshot(parent, []));
        await WriteSnapshotFileAsync(new AgentJobSnapshot(child, []));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.LoadAsync(CancellationToken.None));

        Assert.Contains(expectedMessage, exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FileStore_RootAttemptOtherThanOneFailsClosed()
    {
        var store = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        await WriteSnapshotFileAsync(new AgentJobSnapshot(new AgentRunJob { Attempt = 2 }, []));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.LoadAsync(CancellationToken.None));

        Assert.Contains("root", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("attempt", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FileStore_SnapshotFileNameMismatchFailsClosed()
    {
        var store = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        var snapshot = new AgentJobSnapshot(new AgentRunJob(), []);
        await WriteSnapshotFileAsync(snapshot, Guid.NewGuid());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.LoadAsync(CancellationToken.None));

        Assert.Contains("file name", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(AgentJobStatus.Queued, 2, "terminal")]
    [InlineData(AgentJobStatus.Succeeded, 3, "attempt")]
    public async Task FileStore_TryCreateRejectsInvalidRetryTopology(
        AgentJobStatus parentStatus,
        int childAttempt,
        string expectedMessage)
    {
        var store = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        var parent = new AgentRunJob
        {
            Status = parentStatus,
            RunStatus = parentStatus == AgentJobStatus.Succeeded
                ? AgentRunStatus.Succeeded
                : AgentRunStatus.Pending,
            Attempt = 1
        };
        await store.SaveAsync(new AgentJobSnapshot(parent, []), CancellationToken.None);
        var child = new AgentRunJob
        {
            ParentJobId = parent.JobId,
            Attempt = childAttempt
        };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.TryCreateIdempotentAsync(
                new AgentJobSnapshot(child, []),
                10,
                CancellationToken.None));

        Assert.Contains(expectedMessage, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(await store.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public void Manager_PublicSurfaceDoesNotExposeProcessLocalSynchronousReads()
    {
        var exposed = typeof(AgentJobManager)
            .GetMethods(System.Reflection.BindingFlags.Public |
                        System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.DeclaredOnly)
            .Where(method => method.Name is "Get" or "GetEvents")
            .Select(method => method.ToString())
            .ToArray();

        Assert.Empty(exposed);
    }

    [Fact]
    public async Task Manager_UsesStartupProjectionInsteadOfFullHistoryLoad()
    {
        var job = new AgentRunJob
        {
            Status = AgentJobStatus.Succeeded,
            RunStatus = AgentRunStatus.Succeeded,
            CurrentMessage = "projected"
        };
        var store = new StartupProjectionStore(new AgentJobSnapshot(job, []));
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions(),
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);

        await manager.StartAsync(CancellationToken.None);
        try
        {
            Assert.NotNull(await manager.GetAsync(job.JobId, CancellationToken.None));
            Assert.Equal(1, store.StartupLoadCount);
            Assert.Equal(0, store.FullLoadCount);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Manager_DurableEventReadsUseConfiguredStoragePageSize()
    {
        var jobId = Guid.NewGuid();
        var store = new PagedDurableStore(Enumerable.Range(1, 5)
            .Select(sequence => new AgentJobEvent
            {
                JobId = jobId,
                Sequence = sequence,
                Progress = new AgentRunProgress { EventType = "test", Message = $"event-{sequence}" }
            })
            .ToArray());
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions { EventReadBatchSize = 2 },
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);

        var events = await manager.GetEventsAsync(jobId, 0, CancellationToken.None);

        Assert.Equal([1L, 2L], events.Select(item => item.Sequence));
        Assert.Equal(2, store.LastRequestedPageSize);
    }

    [Fact]
    public async Task Manager_EmitsStartupProjectionMetricsWithoutJobIdentifiers()
    {
        using var metrics = new MetricCapture(
            AgentDiagnostics.JobStoreStartupProjectionMilliseconds.Name,
            AgentDiagnostics.JobStoreStartupProjectionJobs.Name,
            AgentDiagnostics.JobStoreStartupProjectionEvents.Name);
        var job = new AgentRunJob
        {
            Status = AgentJobStatus.Succeeded,
            RunStatus = AgentRunStatus.Succeeded
        };
        var events = Enumerable.Range(1, 2)
            .Select(sequence => new AgentJobEvent
            {
                JobId = job.JobId,
                Sequence = sequence,
                Progress = new AgentRunProgress { EventType = "test", Message = "redacted" }
            })
            .ToList();
        var store = new StartupProjectionStore(new AgentJobSnapshot(job, events));
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions(),
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);

        await manager.StartAsync(CancellationToken.None);
        try
        {
            Assert.Contains(metrics.GetLong(AgentDiagnostics.JobStoreStartupProjectionJobs.Name),
                item => item is { Value: 1, Outcome: "success" });
            Assert.Contains(metrics.GetLong(AgentDiagnostics.JobStoreStartupProjectionEvents.Name),
                item => item is { Value: 2, Outcome: "success" });
            Assert.Contains(metrics.GetDouble(AgentDiagnostics.JobStoreStartupProjectionMilliseconds.Name),
                item => item.Value >= 0 && item.Outcome == "success");
            Assert.All(metrics.TagKeys, key => Assert.Equal("outcome", key));
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Manager_EmitsEventPageSuccessAndFailureMetrics()
    {
        using var metrics = new MetricCapture(
            AgentDiagnostics.JobEventPageReadMilliseconds.Name,
            AgentDiagnostics.JobEventPageSize.Name,
            AgentDiagnostics.JobEventPageReadErrors.Name);
        var jobId = Guid.NewGuid();
        var storedEvent = new AgentJobEvent
        {
            JobId = jobId,
            Sequence = 1,
            Progress = new AgentRunProgress { EventType = "test", Message = "redacted" }
        };
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var successfulManager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            new PagedDurableStore([storedEvent]),
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions { EventReadBatchSize = 10 },
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        using var failingManager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            new PagedDurableStore([], new InvalidOperationException("synthetic failure")),
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions { EventReadBatchSize = 10 },
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);

        var page = await successfulManager.GetEventsAsync(jobId, 0, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            failingManager.GetEventsAsync(jobId, 0, CancellationToken.None));

        Assert.Single(page);
        Assert.Contains(metrics.GetLong(AgentDiagnostics.JobEventPageSize.Name),
            item => item is { Value: 1, Outcome: "success" });
        Assert.Contains(metrics.GetDouble(AgentDiagnostics.JobEventPageReadMilliseconds.Name),
            item => item.Value >= 0 && item.Outcome == "success");
        Assert.Contains(metrics.GetDouble(AgentDiagnostics.JobEventPageReadMilliseconds.Name),
            item => item.Value >= 0 && item.Outcome == "error");
        Assert.Contains(metrics.GetLong(AgentDiagnostics.JobEventPageReadErrors.Name),
            item => item is { Value: 1, Outcome: "error" });
        Assert.All(metrics.TagKeys, key => Assert.Equal("outcome", key));
    }

    [Fact]
    public async Task Manager_DurableTerminalReadsDoNotAccumulateProcessCache()
    {
        using var metrics = new MetricCapture(AgentDiagnostics.JobCacheTerminalEvictions.Name);
        var snapshots = Enumerable.Range(0, 64)
            .Select(index => new AgentJobSnapshot(new AgentRunJob
            {
                Status = AgentJobStatus.Succeeded,
                RunStatus = AgentRunStatus.Succeeded,
                LastEventSequence = index,
                CurrentMessage = $"terminal-{index}"
            }, []))
            .ToArray();
        var store = new ProjectionDurableStore(snapshots);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateApiManager(services, store);

        foreach (var snapshot in snapshots)
            Assert.NotNull(await manager.GetAsync(snapshot.Job.JobId, CancellationToken.None));

        Assert.Equal(0, GetCachedJobCount(manager));
        var storeReadEvictions = metrics.GetLong(AgentDiagnostics.JobCacheTerminalEvictions.Name)
            .Where(item => item.Reason == "store-read")
            .ToArray();
        Assert.True(storeReadEvictions.Length >= snapshots.Length);
        Assert.All(storeReadEvictions, item => Assert.Equal(1, item.Value));
        Assert.Equal(["reason"], metrics.TagKeys.Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task Manager_DurableNonTerminalReadRemainsCachedUntilItBecomesTerminal()
    {
        var jobId = Guid.NewGuid();
        var store = new ProjectionDurableStore(new AgentJobSnapshot(new AgentRunJob
        {
            JobId = jobId,
            Status = AgentJobStatus.Queued,
            RunStatus = AgentRunStatus.Pending,
            LastEventSequence = 1
        }, []));
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateApiManager(services, store);

        Assert.NotNull(await manager.GetAsync(jobId, CancellationToken.None));
        Assert.Equal(1, GetCachedJobCount(manager));

        store.Upsert(new AgentJobSnapshot(new AgentRunJob
        {
            JobId = jobId,
            Status = AgentJobStatus.Succeeded,
            RunStatus = AgentRunStatus.Succeeded,
            LastEventSequence = 2
        }, []));

        var terminal = await manager.GetAsync(jobId, CancellationToken.None);

        Assert.NotNull(terminal);
        Assert.True(terminal.IsTerminal);
        Assert.Equal(0, GetCachedJobCount(manager));
    }

    [Fact]
    public async Task Manager_DurableStartupProjectionEvictsTerminalSnapshots()
    {
        using var metrics = new MetricCapture(AgentDiagnostics.JobCacheTerminalEvictions.Name);
        var terminal = new AgentJobSnapshot(new AgentRunJob
        {
            Status = AgentJobStatus.Succeeded,
            RunStatus = AgentRunStatus.Succeeded
        }, []);
        var active = new AgentJobSnapshot(new AgentRunJob
        {
            Status = AgentJobStatus.Queued,
            RunStatus = AgentRunStatus.Pending
        }, []);
        var store = new ProjectionDurableStore([terminal, active], [terminal, active]);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateApiManager(services, store);

        await manager.StartAsync(CancellationToken.None);
        try
        {
            Assert.Equal(1, GetCachedJobCount(manager));
            Assert.Contains(
                metrics.GetLong(AgentDiagnostics.JobCacheTerminalEvictions.Name),
                item => item is { Value: 1, Reason: "startup-projection" });
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Manager_LocalStartupProjectionRetainsTerminalSnapshots()
    {
        var terminal = new AgentJobSnapshot(new AgentRunJob
        {
            Status = AgentJobStatus.Succeeded,
            RunStatus = AgentRunStatus.Succeeded
        }, []);
        var store = new FakeStore(terminal);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions(),
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);

        await manager.StartAsync(CancellationToken.None);
        try
        {
            Assert.Equal(1, GetCachedJobCount(manager));
            Assert.NotNull(await manager.GetAsync(terminal.Job.JobId, CancellationToken.None));
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Manager_DurableLeasedTerminalProjectionRemainsCachedUntilFenceConverges()
    {
        var terminal = new AgentJobSnapshot(new AgentRunJob
        {
            Status = AgentJobStatus.Succeeded,
            RunStatus = AgentRunStatus.Succeeded,
            LastEventSequence = 3,
            CurrentMessage = "committed"
        }, []);
        var store = new ProjectionDurableStore(terminal);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateApiManager(services, store);
        var state = CreateManagedLeasedState(manager, terminal);
        AddManagedState(manager, terminal.Job.JobId, state);

        var observed = await manager.GetAsync(terminal.Job.JobId, CancellationToken.None);

        Assert.NotNull(observed);
        Assert.Equal("committed", observed.CurrentMessage);
        Assert.Equal(1, GetCachedJobCount(manager));
    }

    [Fact]
    public async Task Manager_DurableAuthoritativeTerminalReplacementIsEvicted()
    {
        var jobId = Guid.NewGuid();
        var uncommitted = new AgentJobSnapshot(new AgentRunJob
        {
            JobId = jobId,
            Status = AgentJobStatus.Failed,
            RunStatus = AgentRunStatus.Failed,
            LastEventSequence = 2,
            CurrentMessage = "uncommitted"
        }, []);
        var authoritative = new AgentJobSnapshot(new AgentRunJob
        {
            JobId = jobId,
            Status = AgentJobStatus.Succeeded,
            RunStatus = AgentRunStatus.Succeeded,
            LastEventSequence = 3,
            CurrentMessage = "authoritative"
        }, []);
        var store = new ProjectionDurableStore(authoritative);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateApiManager(services, store);
        AddManagedState(manager, jobId, CreateManagedLeasedState(manager, uncommitted));

        var observed = await manager.GetAsync(jobId, CancellationToken.None);

        Assert.NotNull(observed);
        Assert.Equal("authoritative", observed.CurrentMessage);
        Assert.Equal(0, GetCachedJobCount(manager));
    }

    [Fact]
    public async Task Manager_DurableRejectedFenceCannotLeakTerminalLoserIntoAuthorityRead()
    {
        using var metrics = new MetricCapture(AgentDiagnostics.JobCacheTerminalEvictions.Name);
        var jobId = Guid.NewGuid();
        var authoritative = new AgentJobSnapshot(new AgentRunJob
        {
            JobId = jobId,
            Status = AgentJobStatus.Running,
            RunStatus = AgentRunStatus.Developing,
            LastEventSequence = 4,
            CurrentMessage = "authoritative-running"
        }, []);
        var loser = new AgentJobSnapshot(new AgentRunJob
        {
            JobId = jobId,
            Status = AgentJobStatus.Succeeded,
            RunStatus = AgentRunStatus.Succeeded,
            LastEventSequence = 5,
            CurrentMessage = "uncommitted-terminal-loser"
        }, []);
        var store = new ProjectionDurableStore(authoritative)
        {
            SaveLeasedResult = false
        };
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateApiManager(services, store);
        var state = CreateManagedLeasedState(manager, loser);
        AddManagedState(manager, jobId, state);

        await Assert.ThrowsAsync<AgentJobLeaseLostException>(() => InvokePersistAsync(manager, state));

        Assert.Equal(0, GetCachedJobCount(manager));
        Assert.Contains(
            metrics.GetLong(AgentDiagnostics.JobCacheTerminalEvictions.Name),
            item => item is { Value: 1, Reason: "lease-rejected" });

        // Simulate a delayed stale reference being republished after rejection. LeaseLost must
        // force the durable snapshot to win even though the loser has a higher event sequence.
        AddManagedState(manager, jobId, state);
        var observed = await manager.GetAsync(jobId, CancellationToken.None);

        Assert.NotNull(observed);
        Assert.Equal(AgentJobStatus.Running, observed.Status);
        Assert.Equal("authoritative-running", observed.CurrentMessage);
        Assert.Equal(1, GetCachedJobCount(manager));
    }

    [Fact]
    public async Task Manager_DurableTerminalPersistenceEvictsReleasedProjection()
    {
        using var metrics = new MetricCapture(AgentDiagnostics.JobCacheTerminalEvictions.Name);
        var terminal = new AgentJobSnapshot(new AgentRunJob
        {
            Status = AgentJobStatus.Succeeded,
            RunStatus = AgentRunStatus.Succeeded,
            LastEventSequence = 4
        }, []);
        var store = new ProjectionDurableStore(terminal);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateApiManager(services, store);
        var state = CreateManagedLeasedState(manager, terminal);
        AddManagedState(manager, terminal.Job.JobId, state);

        await InvokePersistAsync(manager, state);

        Assert.Equal(0, GetCachedJobCount(manager));
        Assert.True(store.LastSaveReleasedLease);
        Assert.Contains(
            metrics.GetLong(AgentDiagnostics.JobCacheTerminalEvictions.Name),
            item => item is { Value: 1, Reason: "persisted" });
    }

    [Fact]
    public async Task Manager_RejectsNewJobsWhenAdmissionCapacityIsExhausted()
    {
        var store = new FakeStore();
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions { MaxQueueDepth = 1, MaxConcurrentJobs = 1 },
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        var request = new AgentRunRequest
        {
            ConversationId = Guid.NewGuid(),
            Task = "test queue admission",
            ProjectPath = _storage
        };

        await manager.CreateAsync(request, null, CancellationToken.None);
        var exception = await Assert.ThrowsAsync<AgentJobQueueFullException>(() =>
            manager.CreateAsync(request, null, CancellationToken.None));

        Assert.Equal(1, exception.Capacity);
        Assert.Equal(1, store.SaveCount);
    }

    [Fact]
    public async Task Manager_IdempotentLocalCreate_WhenProcessAdmissionDiverges_DoesNotPersistOrphan()
    {
        var storage = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-local-admission-divergence",
            Guid.NewGuid().ToString("N"));
        try
        {
            using var metrics = new MetricCapture(AgentDiagnostics.JobLocalAdmissionUnavailableMetricName);
            var store = new FileAgentJobStore(storage, NullLogger<FileAgentJobStore>.Instance);
            await store.InitializeAsync(CancellationToken.None);
            await using var services = new ServiceCollection().BuildServiceProvider();
            using var manager = new AgentJobManager(
                services.GetRequiredService<IServiceScopeFactory>(),
                store,
                NullLogger<AgentJobManager>.Instance,
                new AgentJobOptions { MaxQueueDepth = 1, MaxConcurrentJobs = 1 },
                workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
                submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
            var admissionSlots = Assert.IsType<SemaphoreSlim>(typeof(AgentJobManager)
                .GetField(
                    "_admissionSlots",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(manager));
            Assert.True(await admissionSlots.WaitAsync(0));

            var request = new AgentRunRequest
            {
                ConversationId = Guid.NewGuid(),
                Task = "reject an uncoordinated local create",
                ProjectPath = storage
            };
            var exception = await Assert.ThrowsAsync<AgentJobQueueFullException>(() =>
                manager.CreateAsync(
                    request,
                    parentJobId: null,
                    idempotencyKey: "local-admission-divergence",
                    CancellationToken.None));

            Assert.Equal(1, exception.Capacity);
            Assert.Empty(await store.LoadAsync(CancellationToken.None));
            Assert.Contains(
                metrics.GetLong(AgentDiagnostics.JobLocalAdmissionUnavailableMetricName),
                measurement => measurement.Value == 1);
        }
        finally
        {
            if (Directory.Exists(storage))
                Directory.Delete(storage, recursive: true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("replacement-idempotency")]
    public async Task Manager_LocalCreate_AfterQueuedCancellation_DoesNotLeavePersistedUnsignaledJob(
        string? replacementIdempotencyKey)
    {
        var storage = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-local-queue-signal",
            Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FileAgentJobStore(storage, NullLogger<FileAgentJobStore>.Instance);
            await store.InitializeAsync(CancellationToken.None);
            await using var services = new ServiceCollection().BuildServiceProvider();
            using var manager = new AgentJobManager(
                services.GetRequiredService<IServiceScopeFactory>(),
                store,
                NullLogger<AgentJobManager>.Instance,
                new AgentJobOptions { MaxQueueDepth = 1, MaxConcurrentJobs = 1 },
                workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
                submissionAdmissionGate: TestAdmissionGates.OpenSubmission);

            var first = await manager.CreateAsync(
                new AgentRunRequest
                {
                    ConversationId = Guid.NewGuid(),
                    Task = "occupy the local queue signal",
                    ProjectPath = storage
                },
                parentJobId: null,
                idempotencyKey: "cancelled-before-start",
                CancellationToken.None);
            var cancelled = await manager.CancelAsync(first.Job.JobId, CancellationToken.None);
            Assert.Equal(AgentJobStatus.Cancelled, cancelled?.Status);

            var replacement = await manager.CreateAsync(
                new AgentRunRequest
                {
                    ConversationId = Guid.NewGuid(),
                    Task = "reuse admission before the stale signal is drained",
                    ProjectPath = storage
                },
                parentJobId: null,
                idempotencyKey: replacementIdempotencyKey,
                CancellationToken.None);

            Assert.Equal(AgentJobStatus.Queued, replacement.Job.Status);
            Assert.Equal(
                replacement.Job.JobId,
                (await manager.GetAsync(replacement.Job.JobId, CancellationToken.None))?.JobId);
            Assert.Equal(2, (await store.LoadAsync(CancellationToken.None)).Count);
        }
        finally
        {
            if (Directory.Exists(storage))
                Directory.Delete(storage, recursive: true);
        }
    }

    [Fact]
    public async Task Manager_LocalQueuedCancellation_WhenPersistenceFails_RetainsAdmissionUntilDurableRetry()
    {
        var storage = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-local-cancellation-persistence",
            Guid.NewGuid().ToString("N"));
        try
        {
            var durableStore = new FileAgentJobStore(storage, NullLogger<FileAgentJobStore>.Instance);
            var store = new FailOnceOnCancelledSaveStore(durableStore);
            await store.InitializeAsync(CancellationToken.None);
            await using var services = new ServiceCollection().BuildServiceProvider();
            using var manager = new AgentJobManager(
                services.GetRequiredService<IServiceScopeFactory>(),
                store,
                NullLogger<AgentJobManager>.Instance,
                new AgentJobOptions { MaxQueueDepth = 1, MaxConcurrentJobs = 1 },
                workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
                submissionAdmissionGate: TestAdmissionGates.OpenSubmission);

            var first = await manager.CreateAsync(
                new AgentRunRequest
                {
                    ConversationId = Guid.NewGuid(),
                    Task = "retain local admission while cancellation persistence fails",
                    ProjectPath = storage
                },
                parentJobId: null,
                idempotencyKey: "cancel-persistence-failure",
                CancellationToken.None);

            var failure = await Assert.ThrowsAsync<IOException>(
                () => manager.CancelAsync(first.Job.JobId, CancellationToken.None));
            Assert.Equal("simulated cancellation persistence failure", failure.Message);
            Assert.Equal(
                AgentJobStatus.Queued,
                Assert.Single(await durableStore.LoadAsync(CancellationToken.None)).Job.Status);

            // Simulate a Worker that already consumed the wake-up token before cancellation removed
            // the FIFO entry. It must not release the slot while terminal persistence is unresolved.
            await InvokeExecuteManagedJobAsync(manager, first.Job.JobId);

            var blocked = await Assert.ThrowsAsync<AgentJobQueueFullException>(() =>
                manager.CreateAsync(
                    new AgentRunRequest
                    {
                        ConversationId = Guid.NewGuid(),
                        Task = "must not reuse admission before cancellation is durable",
                        ProjectPath = storage
                    },
                    parentJobId: null,
                    CancellationToken.None));
            Assert.Equal(1, blocked.Capacity);
            Assert.Single(await durableStore.LoadAsync(CancellationToken.None));

            var retriedCancellation = await manager.CancelAsync(first.Job.JobId, CancellationToken.None);
            Assert.Equal(AgentJobStatus.Cancelled, retriedCancellation?.Status);
            Assert.Equal(
                AgentJobStatus.Cancelled,
                Assert.Single(await durableStore.LoadAsync(CancellationToken.None)).Job.Status);

            var replacement = await manager.CreateAsync(
                new AgentRunRequest
                {
                    ConversationId = Guid.NewGuid(),
                    Task = "reuse admission only after cancellation is durable",
                    ProjectPath = storage
                },
                parentJobId: null,
                CancellationToken.None);
            Assert.Equal(AgentJobStatus.Queued, replacement.Status);
            Assert.Equal(2, (await durableStore.LoadAsync(CancellationToken.None)).Count);
        }
        finally
        {
            if (Directory.Exists(storage))
                Directory.Delete(storage, recursive: true);
        }
    }

    [Fact]
    public async Task Manager_ExplicitModeRejectsMissingIdentityBeforePersistence()
    {
        var store = new FakeStore();
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions(),
            sourceMutationLockOptions: new SourceMutationLockOptions
            {
                IdentityMode = SourceMutationLockIdentityMode.Explicit
            },
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);

        var exception = await Assert.ThrowsAsync<AgentJobInvalidSourceIdentityException>(() =>
            manager.CreateAsync(new AgentRunRequest
            {
                Task = "reject before durable admission",
                ProjectPath = _storage
            }, null, CancellationToken.None));

        Assert.Contains("sourceIdentity is required", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, store.SaveCount);
    }

    [Fact]
    public async Task Manager_ExplicitModeBlocksStartupForLegacyActiveJobWithoutIdentity()
    {
        var job = new AgentRunJob
        {
            Status = AgentJobStatus.Queued,
            Request = new AgentRunRequest
            {
                Task = "legacy active job",
                ProjectPath = _storage
            }
        };
        var store = new FakeStore(new AgentJobSnapshot(job, []));
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions(),
            sourceMutationLockOptions: new SourceMutationLockOptions
            {
                IdentityMode = SourceMutationLockIdentityMode.Explicit
            },
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.StartAsync(CancellationToken.None));

        Assert.Contains(job.JobId.ToString(), exception.Message, StringComparison.Ordinal);
        Assert.Contains("legacy job", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Manager_ExplicitModeBlocksStartupForApprovalIdentityMismatch()
    {
        var job = new AgentRunJob
        {
            Status = AgentJobStatus.AwaitingApproval,
            Request = new AgentRunRequest
            {
                Task = "mismatched approval identity",
                ProjectPath = _storage,
                SourceIdentity = "tenant-a/storage/repository-42"
            },
            Result = new AgentRunResult
            {
                Approval = new ApprovalCheckpoint
                {
                    SourceLockIdentity = "tenant-b/storage/repository-42"
                }
            }
        };
        var store = new FakeStore(new AgentJobSnapshot(job, []));
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions(),
            sourceMutationLockOptions: new SourceMutationLockOptions
            {
                IdentityMode = SourceMutationLockIdentityMode.Explicit
            },
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.StartAsync(CancellationToken.None));

        Assert.Contains("does not match", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Manager_MarksInterruptedRunningJobFailedAndPersistsIt()
    {
        var job = new AgentRunJob
        {
            Status = AgentJobStatus.Running,
            RunStatus = AgentRunStatus.Developing,
            CurrentMessage = "running"
        };
        var store = new FakeStore(new AgentJobSnapshot(job, []));
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions { RecoverInterruptedJobs = false },
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);

        await manager.StartAsync(CancellationToken.None);
        try
        {
            var recovered = await manager.GetAsync(job.JobId, CancellationToken.None);
            Assert.NotNull(recovered);
            Assert.Equal(AgentJobStatus.Failed, recovered.Status);
            Assert.Equal(AgentRunStatus.Failed, recovered.RunStatus);
            Assert.Contains("重启", recovered.FailureReason);
            Assert.Equal(1, store.SaveCount);
            Assert.Equal(AgentJobStatus.Failed, store.LastSaved?.Job.Status);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    private static AgentJobManager CreateApiManager(
        ServiceProvider services,
        IAgentJobStore store) =>
        new(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions(),
            workerExecutionAdmissionGate: DisabledWorkerExecutionAdmissionGate.Instance,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission,
            hostOptions: new AgentHostOptions { Role = AgentHostRole.Api });

    private static int GetCachedJobCount(AgentJobManager manager)
    {
        var jobs = typeof(AgentJobManager)
            .GetField("_jobs", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(manager)!;
        return (int)jobs.GetType().GetProperty("Count")!.GetValue(jobs)!;
    }

    private static async Task InvokeExecuteManagedJobAsync(AgentJobManager manager, Guid jobId)
    {
        var jobs = typeof(AgentJobManager)
            .GetField("_jobs", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(manager)!;
        var state = jobs.GetType().GetProperty("Item")!.GetValue(jobs, [jobId])!;
        var task = (Task)typeof(AgentJobManager)
            .GetMethod(
                "ExecuteManagedJobAsync",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(manager, [state, "local-cancellation-race", CancellationToken.None])!;
        await task;
    }

    private static object CreateManagedLeasedState(AgentJobManager manager, AgentJobSnapshot snapshot)
    {
        // These managers use TimeProvider.System; lease age must use that same monotonic clock.
        var leaseStarted = TimeProvider.System.GetTimestamp();
        var lease = new AgentJobLease(
            snapshot,
            "test-worker",
            17,
            DateTimeOffset.UtcNow.AddMinutes(1),
            CancellationRequested: false);
        return typeof(AgentJobManager)
            .GetMethod(
                "CreateManagedJob",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(manager, [lease, leaseStarted])!;
    }

    private static void AddManagedState(AgentJobManager manager, Guid jobId, object state)
    {
        var jobs = typeof(AgentJobManager)
            .GetField("_jobs", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(manager)!;
        var added = (bool)jobs.GetType()
            .GetMethod("TryAdd", [typeof(Guid), state.GetType()])!
            .Invoke(jobs, [jobId, state])!;
        Assert.True(added);
    }

    private static async Task InvokePersistAsync(AgentJobManager manager, object state)
    {
        var task = (Task)typeof(AgentJobManager)
            .GetMethod(
                "PersistAsync",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(manager, [state, CancellationToken.None, false])!;
        await task;
    }

    private static ApprovalCheckpoint CreateApprovalGitEvidenceV2() => new()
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

    private static void AssertApprovalGitEvidenceV2(ApprovalCheckpoint expected, ApprovalCheckpoint actual)
    {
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

    private async Task WriteSnapshotFileAsync(AgentJobSnapshot snapshot, Guid? fileJobId = null)
    {
        Directory.CreateDirectory(_storage);
        var path = Path.Combine(_storage, $"{fileJobId ?? snapshot.Job.JobId:N}.json");
        var json = System.Text.Json.JsonSerializer.Serialize(
            snapshot,
            FileAgentJobStore.CreateJsonOptions());
        await File.WriteAllTextAsync(path, json);
    }

    public void Dispose()
    {
        if (Directory.Exists(_storage)) Directory.Delete(_storage, true);
    }

    private sealed class StartupProjectionStore(AgentJobSnapshot snapshot) : IAgentJobStore
    {
        public int StartupLoadCount { get; private set; }
        public int FullLoadCount { get; private set; }

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken)
        {
            FullLoadCount++;
            throw new InvalidOperationException("Full history must not be loaded during manager startup.");
        }

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadStartupAsync(CancellationToken cancellationToken)
        {
            StartupLoadCount++;
            return Task.FromResult<IReadOnlyList<AgentJobSnapshot>>([snapshot]);
        }

        public Task SaveAsync(AgentJobSnapshot value, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class PagedDurableStore(
        IReadOnlyList<AgentJobEvent> events,
        Exception? pageReadFailure = null) : IAgentJobStore
    {
        public bool SupportsDistributedLeases => true;
        public int LastRequestedPageSize { get; private set; }

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentJobSnapshot>>([]);
        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
            Guid jobId,
            long afterSequence,
            int maxCount,
            CancellationToken cancellationToken) =>
            LoadEventPageAsync(
                jobId,
                afterSequence,
                maxCount,
                AgentResourceOwner.LocalDevelopment,
                cancellationToken);

        public Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
            Guid jobId,
            long afterSequence,
            int maxCount,
            AgentResourceOwner owner,
            CancellationToken cancellationToken)
        {
            LastRequestedPageSize = maxCount;
            if (pageReadFailure is not null)
                return Task.FromException<IReadOnlyList<AgentJobEvent>>(pageReadFailure);
            if (owner != AgentResourceOwner.LocalDevelopment)
                return Task.FromResult<IReadOnlyList<AgentJobEvent>>([]);

            return Task.FromResult<IReadOnlyList<AgentJobEvent>>(events
                .Where(item => item.JobId == jobId && item.Sequence > afterSequence)
                .OrderBy(item => item.Sequence)
                .Take(maxCount)
                .ToArray());
        }
    }

    private sealed class MetricCapture : IDisposable
    {
        private readonly HashSet<string> _names;
        private readonly MeterListener _listener = new();
        private readonly ConcurrentDictionary<string, ConcurrentQueue<LongMeasurement>> _longMeasurements =
            new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ConcurrentQueue<DoubleMeasurement>> _doubleMeasurements =
            new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte> _tagKeys = new(StringComparer.Ordinal);

        public MetricCapture(params string[] names)
        {
            _names = names.ToHashSet(StringComparer.Ordinal);
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (_names.Contains(instrument.Name))
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                var captured = CaptureTags(tags);
                _longMeasurements
                    .GetOrAdd(instrument.Name, static _ => new ConcurrentQueue<LongMeasurement>())
                    .Enqueue(new LongMeasurement(value, captured.Outcome, captured.Reason));
            });
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            {
                var captured = CaptureTags(tags);
                _doubleMeasurements
                    .GetOrAdd(instrument.Name, static _ => new ConcurrentQueue<DoubleMeasurement>())
                    .Enqueue(new DoubleMeasurement(value, captured.Outcome, captured.Reason));
            });
            _listener.Start();
        }

        public IReadOnlyCollection<string> TagKeys => _tagKeys.Keys.ToArray();

        public IReadOnlyCollection<LongMeasurement> GetLong(string name) =>
            _longMeasurements.TryGetValue(name, out var values) ? values.ToArray() : [];

        public IReadOnlyCollection<DoubleMeasurement> GetDouble(string name) =>
            _doubleMeasurements.TryGetValue(name, out var values) ? values.ToArray() : [];

        public void Dispose() => _listener.Dispose();

        private (string? Outcome, string? Reason) CaptureTags(
            ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            string? outcome = null;
            string? reason = null;
            foreach (var tag in tags)
            {
                _tagKeys.TryAdd(tag.Key, 0);
                if (string.Equals(tag.Key, "outcome", StringComparison.Ordinal))
                    outcome = tag.Value as string;
                else if (string.Equals(tag.Key, "reason", StringComparison.Ordinal))
                    reason = tag.Value as string;
            }
            return (outcome, reason);
        }

        public sealed record LongMeasurement(long Value, string? Outcome, string? Reason);
        public sealed record DoubleMeasurement(double Value, string? Outcome, string? Reason);
    }

    private sealed class ProjectionDurableStore : IAgentJobStore
    {
        private readonly ConcurrentDictionary<Guid, AgentJobSnapshot> _snapshots;
        private readonly IReadOnlyList<AgentJobSnapshot> _startupSnapshots;

        public ProjectionDurableStore(
            AgentJobSnapshot snapshot,
            IReadOnlyList<AgentJobSnapshot>? startupSnapshots = null)
            : this([snapshot], startupSnapshots)
        {
        }

        public ProjectionDurableStore(
            IReadOnlyList<AgentJobSnapshot> snapshots,
            IReadOnlyList<AgentJobSnapshot>? startupSnapshots = null)
        {
            _snapshots = new ConcurrentDictionary<Guid, AgentJobSnapshot>(
                snapshots.ToDictionary(snapshot => snapshot.Job.JobId));
            _startupSnapshots = startupSnapshots ?? [];
        }

        public bool SupportsDistributedLeases => true;
        public bool LastSaveReleasedLease { get; private set; }
        public bool SaveLeasedResult { get; init; } = true;

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentJobSnapshot>>(_snapshots.Values.ToArray());

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadStartupAsync(CancellationToken cancellationToken) =>
            Task.FromResult(_startupSnapshots);

        public Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken) =>
            Task.FromResult(_snapshots.TryGetValue(jobId, out var snapshot) ? snapshot : null);

        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken)
        {
            Upsert(snapshot);
            return Task.CompletedTask;
        }

        public Task<bool> SaveLeasedAsync(
            AgentJobSnapshot snapshot,
            string leaseOwner,
            long fencingToken,
            bool releaseLease,
            CancellationToken cancellationToken)
        {
            LastSaveReleasedLease = releaseLease;
            if (SaveLeasedResult)
                Upsert(snapshot);
            return Task.FromResult(SaveLeasedResult);
        }

        public void Upsert(AgentJobSnapshot snapshot) => _snapshots[snapshot.Job.JobId] = snapshot;
    }

    private sealed class FailOnceOnCancelledSaveStore(FileAgentJobStore inner) : IAgentJobStore
    {
        private int _failCancelledSave = 1;

        public Task InitializeAsync(CancellationToken cancellationToken) =>
            inner.InitializeAsync(cancellationToken);

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            inner.LoadAsync(cancellationToken);

        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken)
        {
            if (snapshot.Job.Status == AgentJobStatus.Cancelled &&
                Interlocked.Exchange(ref _failCancelledSave, 0) == 1)
            {
                throw new IOException("simulated cancellation persistence failure");
            }

            return inner.SaveAsync(snapshot, cancellationToken);
        }

        public Task<AgentJobCreateResult> TryCreateIdempotentWithAdmissionAsync(
            AgentJobSnapshot snapshot,
            int maxActiveJobs,
            int maxAttemptsPerLineage,
            AgentJobCreateAdmissionReservation admission,
            CancellationToken cancellationToken) =>
            inner.TryCreateIdempotentWithAdmissionAsync(
                snapshot,
                maxActiveJobs,
                maxAttemptsPerLineage,
                admission,
                cancellationToken);
    }

    private sealed class FakeStore(params AgentJobSnapshot[] snapshots) : IAgentJobStore
    {
        public int SaveCount { get; private set; }
        public AgentJobSnapshot? LastSaved { get; private set; }

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentJobSnapshot>>(snapshots);

        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken)
        {
            SaveCount++;
            LastSaved = snapshot;
            return Task.CompletedTask;
        }
    }
}





