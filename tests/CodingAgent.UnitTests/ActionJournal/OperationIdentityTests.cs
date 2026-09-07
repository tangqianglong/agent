using CodingAgent.Application.ActionJournal;

namespace CodingAgent.UnitTests.ActionJournal;

public sealed class OperationIdentityTests
{
    private static readonly Guid JobId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Fact]
    public void CreateUuidV5_MatchesTheRfcKnownVector()
    {
        var result = OperationIdentity.CreateUuidV5(
            Guid.Parse("6ba7b810-9dad-11d1-80b4-00c04fd430c8"),
            "www.widgets.com");

        Assert.Equal(Guid.Parse("21f7f8de-8051-5b89-8680-0195ef798b6a"), result);
    }

    [Fact]
    public void CreateIds_MatchesVersionedStableIdentityVectors()
    {
        var envelope = CreateEnvelope(
            new Dictionary<string, object?> { ["prompt"] = "hello" },
            new Dictionary<string, object?> { ["model"] = "gpt-5" },
            new Dictionary<string, object?> { ["schema"] = "sha256:abc" });

        var operation = OperationIdentity.CreateOperation(
            JobId,
            attemptNo: 2,
            nodeKey: "planning/create-plan",
            actionKey: "llm/complete",
            envelope);

        Assert.Equal("run/v1", OperationIdentity.RunIdIdentityVersion);
        Assert.Equal("run-attempt/v1", OperationIdentity.RunAttemptIdentityVersion);
        Assert.Equal("node/v1", OperationIdentity.NodeExecutionIdentityVersion);
        Assert.Equal("operation/v1", OperationIdentity.OperationIdentityVersion);
        Assert.Equal("canonical-json/v1", CanonicalJsonV1.VersionName);
        Assert.Equal(Guid.Parse("eb97a8cf-c607-526a-a1e6-8657c1ad5cab"), operation.Node.RunAttempt.RunAttemptId);
        Assert.Equal(Guid.Parse("df7f1d9f-ab53-5411-a080-81c24b03526c"), operation.Node.NodeExecutionId);
        Assert.Equal(Guid.Parse("dc0ae1cd-0896-5a89-b0d4-a62035369d86"), operation.OperationId);
        Assert.Equal(
            "{\"actionType\":\"llm.complete\",\"canonicalVersion\":1,\"environmentFingerprint\":{\"model\":\"gpt-5\"},\"handlerVersion\":\"llm.complete/v1\",\"semanticInput\":{\"prompt\":\"hello\"},\"verificationContract\":{\"schema\":\"sha256:abc\"}}",
            operation.Input.CanonicalJson);
        Assert.Equal("44923dfbe3089a106eafc6d1091ea93b80e170c84f867a809a3c9e3d314f58b5", operation.Input.InputHash);
        Assert.Equal(64, operation.Input.InputHash.Length);
        Assert.Matches("^[0-9a-f]{64}$", operation.Input.InputHash);
    }

    [Fact]
    public void ComputeInputHash_IsIndependentOfDictionaryInsertionOrder()
    {
        var first = CreateEnvelope(
            new Dictionary<string, object?> { ["b"] = 2, ["a"] = 1 },
            new Dictionary<string, object?> { ["route"] = "primary", ["model"] = "gpt-5" },
            null);
        var second = CreateEnvelope(
            new Dictionary<string, object?> { ["a"] = 1, ["b"] = 2 },
            new Dictionary<string, object?> { ["model"] = "gpt-5", ["route"] = "primary" },
            null);

        var firstFingerprint = OperationIdentity.ComputeInputFingerprint(first);
        var secondFingerprint = OperationIdentity.ComputeInputFingerprint(second);

        Assert.Equal(firstFingerprint.CanonicalJson, secondFingerprint.CanonicalJson);
        Assert.Equal(firstFingerprint.InputHash, secondFingerprint.InputHash);
    }

    [Fact]
    public void CreateIds_NormalizesUnicodeButRejectsDelimiterInjection()
    {
        var runAttempt = OperationIdentity.CreateRunAttempt(JobId, 1);
        var composed = OperationIdentity.CreateNodeExecutionId(runAttempt.RunAttemptId, "review/Café");
        var decomposed = OperationIdentity.CreateNodeExecutionId(runAttempt.RunAttemptId, "review/Cafe\u0301");

        Assert.Equal(composed, decomposed);
        Assert.Throws<ArgumentException>(() =>
            OperationIdentity.CreateNodeExecutionId(runAttempt.RunAttemptId, "node/a\naction/b"));
        Assert.Throws<ArgumentException>(() =>
            OperationIdentity.CreateOperationId(
                runAttempt.RunAttemptId,
                "node/a",
                "action/a\naction/b",
                "llm.complete",
                new string('a', 64)));
    }

    [Fact]
    public void CreateCommandApprovalId_IsStableAndOperationScoped()
    {
        var operationId = Guid.Parse("dc0ae1cd-0896-5a89-b0d4-a62035369d86");

        var first = OperationIdentity.CreateCommandApprovalId(operationId);
        var replay = OperationIdentity.CreateCommandApprovalId(operationId);
        var other = OperationIdentity.CreateCommandApprovalId(Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"));

        Assert.Equal("command-approval/v1", OperationIdentity.CommandApprovalIdentityVersion);
        Assert.Equal(Guid.Parse("400c47f5-62cf-5ec5-84a0-8364ecdfe962"), first);
        Assert.Equal(first, replay);
        Assert.NotEqual(first, other);
        Assert.Throws<ArgumentException>(() => OperationIdentity.CreateCommandApprovalId(Guid.Empty));
    }

    [Fact]
    public void CreateConversationEntryId_IsStablePerRunAndSemanticEvent()
    {
        var runId = OperationIdentity.CreateRunId(JobId, 1);
        var first = OperationIdentity.CreateConversationEntryId(runId, "review/work-item/attempt/1");
        var replay = OperationIdentity.CreateConversationEntryId(runId, "review/work-item/attempt/1");
        var otherEvent = OperationIdentity.CreateConversationEntryId(runId, "review/work-item/attempt/2");

        Assert.Equal(first, replay);
        Assert.NotEqual(first, otherEvent);
        Assert.Equal(Guid.Parse("649ed888-6102-5625-b261-0f9747a18bc7"), first);
        Assert.Throws<ArgumentException>(() =>
            OperationIdentity.CreateConversationEntryId(runId, "review/a\nreview/b"));
    }

    [Fact]
    public void CreateRunId_IsStableAcrossTakeoverAndChangesForExplicitLogicalAttempt()
    {
        var firstWorker = OperationIdentity.CreateRunId(JobId, 1);
        var takeoverWorker = OperationIdentity.CreateRunId(JobId, 1);
        var retry = OperationIdentity.CreateRunId(JobId, 2);

        Assert.Equal(firstWorker, takeoverWorker);
        Assert.NotEqual(firstWorker, retry);
        Assert.NotEqual(firstWorker, OperationIdentity.CreateRunAttemptId(JobId, 1));
    }

    [Fact]
    public void CreateRunAttemptId_ChangesOnlyForExplicitLogicalAttempt()
    {
        var first = OperationIdentity.CreateRunAttemptId(JobId, 1);
        var takeover = OperationIdentity.CreateRunAttemptId(JobId, 1);
        var retry = OperationIdentity.CreateRunAttemptId(JobId, 2);

        Assert.Equal(first, takeover);
        Assert.NotEqual(first, retry);
        Assert.Throws<ArgumentOutOfRangeException>(() => OperationIdentity.CreateRunAttemptId(JobId, 0));
    }

    [Fact]
    public void PersistenceComparers_ClassifyRunAndNodeUniqueKeyConflicts()
    {
        var run = OperationIdentity.CreateRunAttempt(JobId, 1);
        var sameRunKeyDifferentId = run with { RunAttemptId = Guid.NewGuid() };
        var node = OperationIdentity.CreateNode(run, "planning/create-plan");
        var sameNodeIdDifferentKey = node with { NodeKey = "planning/other-node" };

        var runResult = OperationIdentity.ComparePersistedRunAttempt(run, sameRunKeyDifferentId);
        var nodeResult = OperationIdentity.ComparePersistedNode(node, sameNodeIdDifferentKey);

        Assert.Equal(JournalIdentityConsistencyKind.RunAttemptIdCollision, runResult.Kind);
        Assert.True(runResult.HasConflict);
        Assert.Equal(JournalIdentityConsistencyKind.NodeExecutionIdCollision, nodeResult.Kind);
        Assert.True(nodeResult.HasConflict);
    }
    [Fact]
    public void ComparePersistedOperation_RecognizesIdempotentReplay()
    {
        var operation = CreateOperation("hello");

        var result = OperationIdentity.ComparePersistedOperation(operation, operation with { });

        Assert.Equal(JournalIdentityConsistencyKind.Equivalent, result.Kind);
        Assert.False(result.HasConflict);
    }

    [Fact]
    public void ComparePersistedOperation_DetectsSameKeyWithDifferentInput()
    {
        var requested = CreateOperation("hello");
        var persisted = CreateOperation("different prompt");

        var result = OperationIdentity.ComparePersistedOperation(requested, persisted);

        Assert.Equal(JournalIdentityConsistencyKind.DeterminismViolation, result.Kind);
        Assert.True(result.HasConflict);
    }

    [Fact]
    public void ComparePersistedOperation_DetectsInputHashCollisionWhenCanonicalBytesDiffer()
    {
        var requested = CreateOperation("hello");
        var persisted = requested with
        {
            Input = requested.Input with { CanonicalJson = requested.Input.CanonicalJson + " " }
        };

        var result = OperationIdentity.ComparePersistedOperation(requested, persisted);

        Assert.Equal(JournalIdentityConsistencyKind.InputHashCollision, result.Kind);
        Assert.True(result.HasConflict);
    }

    [Fact]
    public void ComparePersistedOperation_DetectsUuidCollisionsAndUnrelatedKeys()
    {
        var requested = CreateOperation("hello");
        var colliding = requested with { ActionKey = "command/dotnet-build" };
        var unrelated = OperationIdentity.CreateOperation(
            requested.Node,
            "command/dotnet-build",
            new OperationInputEnvelope(
                "command.dotnet",
                "command.dotnet/v1",
                new { executable = "dotnet", arguments = new[] { "build" } },
                new { backend = "docker" },
                new { replayClass = "safe" }));

        var collisionResult = OperationIdentity.ComparePersistedOperation(requested, colliding);
        var unrelatedResult = OperationIdentity.ComparePersistedOperation(requested, unrelated);

        Assert.Equal(JournalIdentityConsistencyKind.OperationIdCollision, collisionResult.Kind);
        Assert.True(collisionResult.HasConflict);
        Assert.Equal(JournalIdentityConsistencyKind.DifferentLogicalIdentity, unrelatedResult.Kind);
        Assert.False(unrelatedResult.HasConflict);
    }

    [Fact]
    public void ComparePersistedOperation_DetectsRunAttemptIdentityCollision()
    {
        var requested = CreateOperation("hello");
        var persisted = requested with
        {
            Node = requested.Node with
            {
                RunAttempt = requested.Node.RunAttempt with { RunAttemptId = Guid.NewGuid() }
            }
        };

        var result = OperationIdentity.ComparePersistedOperation(requested, persisted);

        Assert.Equal(JournalIdentityConsistencyKind.RunAttemptIdCollision, result.Kind);
        Assert.True(result.HasConflict);
    }

    private static PreparedOperationIdentity CreateOperation(string prompt) =>
        OperationIdentity.CreateOperation(
            JobId,
            attemptNo: 1,
            nodeKey: "planning/create-plan",
            actionKey: "llm/complete",
            CreateEnvelope(
                new Dictionary<string, object?> { ["prompt"] = prompt },
                new Dictionary<string, object?> { ["model"] = "gpt-5" },
                new Dictionary<string, object?> { ["schema"] = "sha256:abc" }));

    private static OperationInputEnvelope CreateEnvelope(
        object? semanticInput,
        object? environmentFingerprint,
        object? verificationContract) =>
        new(
            actionType: "llm.complete",
            handlerVersion: "llm.complete/v1",
            semanticInput,
            environmentFingerprint,
            verificationContract);
}


