using System.Text.Json;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.IntegrationTests;

public sealed class AgentCommandApprovalSuspensionFactoryTests
{
    private const string SourceIdentity = "tenant/repository";
    [Fact]
    public void Create_IsDeterministicAcrossLeaseTakeoverAndContainsOnlySafeMetadata()
    {
        var operationId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var binding = CreateBinding('1');
        var firstLease = CreateLease("worker-a", 11, maxLlmDispatches: 32);
        var takeoverLease = CreateLease("worker-b", 12, maxLlmDispatches: 64);
        var first = AgentCommandApprovalSuspensionFactory.Create(
            new DurableCommandApprovalWaitException(
                DurableCommandApprovalResolutionStatus.Missing,
                firstLease,
                operationId,
                binding),
            TimeSpan.FromHours(24),
            SourceIdentity);
        var replay = AgentCommandApprovalSuspensionFactory.Create(
            new DurableCommandApprovalWaitException(
                DurableCommandApprovalResolutionStatus.Pending,
                takeoverLease,
                operationId,
                binding),
            TimeSpan.FromHours(24),
            SourceIdentity);

        Assert.Equal(OperationIdentity.CreateCommandApprovalId(operationId), first.ApprovalId);
        Assert.Equal(first.ApprovalId, replay.ApprovalId);
        Assert.Equal(first.ActorSha256, replay.ActorSha256);
        Assert.Equal(first.IdempotencyKeySha256, replay.IdempotencyKeySha256);
        Assert.Equal(SourceMutationIdentity.ComputeDigest(SourceIdentity), first.ProjectScopeSha256);
        Assert.Equal(first.ProjectScopeSha256, replay.ProjectScopeSha256);
        Assert.Equal(1, first.ProjectScopeSchemaVersion);
        Assert.Equal("command.approval.required", first.RequestReasonCode);
        Assert.Matches("^[0-9a-f]{64}$", first.ActorSha256);
        Assert.Matches("^[0-9a-f]{64}$", first.IdempotencyKeySha256);

        var serialized = JsonSerializer.Serialize(first);
        Assert.DoesNotContain("worker-a", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("worker-b", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret-env-value", serialized, StringComparison.Ordinal);
    }

    [Fact]
    public void Create_ChangesIdempotencyDigestWhenExactBindingChanges()
    {
        var lease = CreateLease("worker-a", 11, maxLlmDispatches: 32);
        var operationId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

        var first = AgentCommandApprovalSuspensionFactory.Create(
            new DurableCommandApprovalWaitException(
                DurableCommandApprovalResolutionStatus.Missing,
                lease,
                operationId,
                CreateBinding('1')),
            TimeSpan.FromHours(24),
            SourceIdentity);
        var changed = AgentCommandApprovalSuspensionFactory.Create(
            new DurableCommandApprovalWaitException(
                DurableCommandApprovalResolutionStatus.Missing,
                lease,
                operationId,
                CreateBinding('2')),
            TimeSpan.FromHours(24),
            SourceIdentity);

        Assert.Equal(first.ApprovalId, changed.ApprovalId);
        Assert.NotEqual(first.IdempotencyKeySha256, changed.IdempotencyKeySha256);
    }

    private static AgentJournalExecutionLease CreateLease(
        string leaseOwner,
        long fencingToken,
        int maxLlmDispatches) =>
        new(
            Guid.Parse("11111111-2222-3333-4444-555555555555"),
            Guid.Parse("22222222-3333-4444-5555-666666666666"),
            Guid.Parse("33333333-4444-5555-6666-777777777777"),
            3,
            leaseOwner,
            fencingToken,
            "coding-agent-worker/v1",
            "agent-orchestrator/v1",
            maxLlmDispatches);

    private static DurableCommandApprovalBinding CreateBinding(char digestCharacter) =>
        new(
            DurableCommandApprovalContractProtocol.CurrentRequestSchemaVersion,
            DurableCommandApprovalFlowContractProtocol.CommandFingerprintSchemaVersion,
            new string(digestCharacter, 64),
            DurableCommandApprovalFlowContractProtocol.WorkspaceFingerprintSchemaVersion,
            new string('2', 64),
            1,
            new string('3', 64),
            1,
            new string('4', 64),
            1,
            new string('5', 64),
            5,
            new string('6', 64),
            1,
            new string('7', 64),
            new string('8', 64));
}
