using System.Security.Cryptography;
using System.Text;
using System.Threading;
using CodingAgent.Domain.Models;

namespace CodingAgent.Application.ActionJournal;

/// <summary>
/// Stable parser contracts that are persisted with every durable LLM operation.
/// </summary>
public static class LlmJsonParserContracts
{
    /// <summary>
    /// Accepts exactly one root JSON object, rejects duplicate/unknown/case-variant properties,
    /// non-canonical enum values, comments, trailing commas, Markdown fences, and surrounding prose.
    /// </summary>
    public const string StrictSingleObjectV1 = "strict-json-single-object/v1";
}

/// <summary>
/// Stable logical identity and parser/validator contract for one JSON LLM completion.
/// Call sites must provide this identity; prompt hashes are inputs, not logical keys.
/// </summary>
public sealed record LlmOperationContext(
    string NodeKey,
    string ActionKey,
    string PromptTemplateId,
    string PromptTemplateVersion,
    string ResponseContractId,
    int ResponseContractVersion,
    string ParserVersion,
    string ValidatorVersion)
{
    public static LlmOperationContext PlannerCreatePlan { get; } = new(
        "planning/create-plan",
        "llm/complete",
        "planner/create-plan",
        "v1",
        "task-plan",
        1,
        LlmJsonParserContracts.StrictSingleObjectV1,
        "task-plan-validator/v1");
}

/// <summary>
/// Builds bounded durable identities for production LLM call sites. Business identifiers are
/// normalized and hashed so journal keys never contain prompts, source code, or other sensitive
/// payloads. Prompt and response contents remain part of the operation input hash instead.
/// </summary>
public static class LlmOperationContextFactory
{
    private const int MaximumWorkItemIdLength = 256;
    private const int MaximumCandidateIdLength = 512;
    private const int MaximumSpecialistRoleLength = 128;
    private const int MaximumCandidateCount = 64;

    public static LlmOperationContext DeveloperPatch(
        string workItemId,
        string? candidateId,
        bool hasPreviousReview,
        bool hasValidationFeedback)
    {
        var nodeKey = CreateDeveloperNodeKey(
            workItemId,
            candidateId,
            hasPreviousReview,
            hasValidationFeedback);
        return new LlmOperationContext(
            nodeKey,
            "patch/final",
            "developer/create-patch",
            "v1",
            "code-patch",
            1,
            LlmJsonParserContracts.StrictSingleObjectV1,
            "code-patch-validator/v1");
    }

    public static LlmOperationContext DeveloperSessionAction(
        string workItemId,
        string? candidateId,
        bool hasPreviousReview,
        bool hasValidationFeedback,
        int sessionRound)
    {
        if (sessionRound <= 0)
            throw new ArgumentOutOfRangeException(nameof(sessionRound), "Developer session round must be positive.");

        var nodeKey = CreateDeveloperNodeKey(
            workItemId,
            candidateId,
            hasPreviousReview,
            hasValidationFeedback);
        return new LlmOperationContext(
            nodeKey,
            $"session/action/{sessionRound:D4}",
            "developer/tool-action",
            "v1",
            "developer-action",
            1,
            LlmJsonParserContracts.StrictSingleObjectV1,
            "developer-action-validator/v1");
    }

    public static LlmOperationContext PatchJudge(
        string workItemId,
        IEnumerable<string> candidateIds)
    {
        var workItemDigest = HashBusinessId(workItemId, MaximumWorkItemIdLength, nameof(workItemId));
        ArgumentNullException.ThrowIfNull(candidateIds);

        var normalizedCandidateIds = candidateIds
            .Select(candidateId => NormalizeBusinessId(candidateId, MaximumCandidateIdLength, nameof(candidateIds)))
            .OrderBy(candidateId => candidateId, StringComparer.Ordinal)
            .ToArray();
        if (normalizedCandidateIds.Length == 0)
            throw new ArgumentException("Patch judge candidate set cannot be empty.", nameof(candidateIds));
        if (normalizedCandidateIds.Length > MaximumCandidateCount)
            throw new ArgumentOutOfRangeException(
                nameof(candidateIds),
                $"Patch judge candidate set cannot exceed {MaximumCandidateCount} entries.");
        if (normalizedCandidateIds.Distinct(StringComparer.Ordinal).Count() != normalizedCandidateIds.Length)
            throw new ArgumentException("Patch judge candidate IDs must be unique after normalization.", nameof(candidateIds));

        var candidateSetDigest = ComputeCanonicalHash(new { CandidateIds = normalizedCandidateIds });
        return new LlmOperationContext(
            $"work-item/{workItemDigest}/patch-judge",
            $"candidate-set/{candidateSetDigest}/select",
            "patch-judge/select-best",
            "v1",
            "patch-judge-decision",
            1,
            LlmJsonParserContracts.StrictSingleObjectV1,
            "patch-judge-decision-validator/v1");
    }

    public static string ReviewerPatchIdentity(string workItemId, CodePatch patch)
    {
        var normalizedWorkItemId = NormalizeBusinessId(workItemId, MaximumWorkItemIdLength, nameof(workItemId));
        ArgumentNullException.ThrowIfNull(patch);
        var normalizedPatchWorkItemId = NormalizeBusinessId(
            patch.WorkItemId,
            MaximumWorkItemIdLength,
            nameof(patch.WorkItemId));
        if (!string.Equals(normalizedWorkItemId, normalizedPatchWorkItemId, StringComparison.Ordinal))
            throw new ArgumentException("Reviewer patch work item identity does not match the requested work item.", nameof(patch));

        return ComputeCanonicalHash(patch);
    }

    public static LlmOperationContext Reviewer(
        string workItemId,
        string patchIdentity,
        string specialistRole)
    {
        var workItemDigest = HashBusinessId(workItemId, MaximumWorkItemIdLength, nameof(workItemId));
        var normalizedPatchIdentity = NormalizeSha256(patchIdentity, nameof(patchIdentity));
        var specialistDigest = HashBusinessId(
            specialistRole,
            MaximumSpecialistRoleLength,
            nameof(specialistRole));
        return new LlmOperationContext(
            $"work-item/{workItemDigest}/review/{normalizedPatchIdentity}",
            $"specialist/{specialistDigest}/complete",
            "reviewer/specialist-review",
            "v1",
            "review-result",
            1,
            LlmJsonParserContracts.StrictSingleObjectV1,
            "review-result-validator/v1");
    }

    private static string CreateDeveloperNodeKey(
        string workItemId,
        string? candidateId,
        bool hasPreviousReview,
        bool hasValidationFeedback)
    {
        var workItemDigest = HashBusinessId(workItemId, MaximumWorkItemIdLength, nameof(workItemId));
        var candidateDigest = candidateId is null
            ? "single"
            : HashBusinessId(candidateId, MaximumCandidateIdLength, nameof(candidateId));
        var stage = hasValidationFeedback
            ? "validation-repair"
            : hasPreviousReview ? "review-repair" : "candidate";
        return $"work-item/{workItemDigest}/developer/{stage}/{candidateDigest}";
    }

    private static string HashBusinessId(string value, int maximumLength, string parameterName)
    {
        var normalized = NormalizeBusinessId(value, maximumLength, parameterName);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
    }

    private static string NormalizeBusinessId(string value, int maximumLength, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        var normalized = CanonicalJsonV1.NormalizeString(value).Trim().ToLowerInvariant();
        if (normalized.Length == 0)
            throw new ArgumentException("Durable LLM business identity cannot be empty or whitespace.", parameterName);
        if (normalized.Length > maximumLength)
            throw new ArgumentOutOfRangeException(
                parameterName,
                $"Durable LLM business identity cannot exceed {maximumLength} characters.");
        if (normalized.Any(char.IsControl))
            throw new ArgumentException("Durable LLM business identity cannot contain control characters.", parameterName);
        return normalized;
    }

    private static string NormalizeSha256(string value, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (value.Length != 64 || value.Any(character => !char.IsAsciiHexDigit(character)))
            throw new ArgumentException("Durable LLM patch identity must be a SHA-256 value.", parameterName);
        return value.ToLowerInvariant();
    }

    private static string ComputeCanonicalHash(object value) =>
        Convert.ToHexString(SHA256.HashData(CanonicalJsonV1.SerializeToUtf8Bytes(value))).ToLowerInvariant();
}
/// <summary>
/// The current distributed lease. This value is installed only by the job host and must never be
/// synthesized by agents or providers.
/// </summary>
public sealed record AgentJournalExecutionLease(
    Guid JobId,
    Guid RunId,
    Guid RunAttemptId,
    int AttemptNo,
    string LeaseOwner,
    long FencingToken,
    string WorkerVersion,
    string OrchestratorVersion,
    int MaxLlmDispatches,
    long MaxLlmInputTokens = 32_000_000,
    long MaxLlmOutputTokens = 1_048_576,
    long MaxLlmTotalTokens = 33_048_576);

public interface IAgentExecutionLeaseAccessor
{
    AgentJournalExecutionLease? Current { get; }
    IDisposable Push(AgentJournalExecutionLease lease);
}

public sealed class AgentExecutionLeaseAccessor : IAgentExecutionLeaseAccessor
{
    private readonly AsyncLocal<ScopeState?> _current = new();

    // An inherited ended scope must throw, not become null and select a non-durable fallback.
    public AgentJournalExecutionLease? Current => _current.Value?.Lease;

    public IDisposable Push(AgentJournalExecutionLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (lease.JobId == Guid.Empty || lease.RunId == Guid.Empty || lease.RunAttemptId == Guid.Empty)
            throw new ArgumentException("Durable LLM execution lease contains an empty identity.", nameof(lease));
        if (lease.AttemptNo <= 0 || lease.FencingToken <= 0 || lease.MaxLlmDispatches <= 0 ||
            lease.MaxLlmInputTokens <= 0 || lease.MaxLlmOutputTokens <= 0 || lease.MaxLlmTotalTokens <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(lease),
                "Durable LLM execution lease contains an invalid attempt, fence, dispatch budget, or token budget.");
        }

        long maximumCombinedTokens;
        try
        {
            maximumCombinedTokens = checked(lease.MaxLlmInputTokens + lease.MaxLlmOutputTokens);
        }
        catch (OverflowException)
        {
            throw new ArgumentOutOfRangeException(
                nameof(lease),
                "Durable LLM execution lease token ceilings overflow their combined budget.");
        }
        if (lease.MaxLlmTotalTokens > maximumCombinedTokens)
        {
            throw new ArgumentOutOfRangeException(
                nameof(lease),
                "Durable LLM execution lease total token ceiling cannot exceed the sum of its input and output ceilings.");
        }
        if (string.IsNullOrWhiteSpace(lease.LeaseOwner) || string.IsNullOrWhiteSpace(lease.WorkerVersion) ||
            string.IsNullOrWhiteSpace(lease.OrchestratorVersion))
            throw new ArgumentException("Durable LLM execution lease is missing owner or protocol versions.", nameof(lease));

        var previous = _current.Value;
        var state = new ScopeState(lease, previous);
        _current.Value = state;
        return new Scope(this, state);
    }

    private sealed class ScopeState(AgentJournalExecutionLease lease, ScopeState? previous)
    {
        private int _closed;

        public ScopeState? Previous { get; } = previous;
        public bool IsClosed => Volatile.Read(ref _closed) != 0;

        public AgentJournalExecutionLease Lease => !IsClosed
            ? lease
            : throw new ObjectDisposedException(
                nameof(AgentExecutionLeaseAccessor), "The execution lease scope has ended.");

        public void Close() => Interlocked.Exchange(ref _closed, 1);
    }

    private sealed class Scope(AgentExecutionLeaseAccessor owner, ScopeState state) : IDisposable
    {
        public void Dispose()
        {
            state.Close();
            // Closure is shared, but each execution context must restore its own ambient slot.
            if (!ReferenceEquals(owner._current.Value, state)) return;

            var previous = state.Previous;
            while (previous is not null && previous.IsClosed) previous = previous.Previous;
            owner._current.Value = previous;
        }
    }
}

public enum LlmOperationStatus : byte
{
    Prepared = 0,
    Dispatched = 1,
    RawObserved = 2,
    Verified = 3,
    Failed = 4,
    ManualRecovery = 5
}

public enum LlmDispatchStatus : byte
{
    Authorized = 0,
    RawObserved = 1,
    Accepted = 2,
    Rejected = 3,
    DefinitiveFailure = 4,
    Indeterminate = 5
}

public enum LlmTokenAccountingState
{
    Held = 0,
    Settled = 1,
    Released = 2
}

public sealed record LlmTokenUsage(
    long InputTokens,
    long OutputTokens,
    long TotalTokens)
{
    public long InputTokens { get; init; } = EnsureNonNegative(InputTokens, nameof(InputTokens));
    public long OutputTokens { get; init; } = EnsureNonNegative(OutputTokens, nameof(OutputTokens));
    public long TotalTokens { get; init; } = EnsureValidTotal(InputTokens, OutputTokens, TotalTokens);

    private static long EnsureNonNegative(long value, string parameterName)
    {
        if (value < 0)
            throw new ArgumentOutOfRangeException(parameterName, value, "LLM token usage cannot be negative.");
        return value;
    }

    private static long EnsureValidTotal(long inputTokens, long outputTokens, long totalTokens)
    {
        EnsureNonNegative(totalTokens, nameof(TotalTokens));
        var expectedTotal = checked(
            EnsureNonNegative(inputTokens, nameof(InputTokens)) +
            EnsureNonNegative(outputTokens, nameof(OutputTokens)));
        if (totalTokens != expectedTotal)
        {
            throw new ArgumentException(
                "LLM total token usage must equal input token usage plus output token usage.",
                nameof(TotalTokens));
        }
        return totalTokens;
    }
}

public sealed record LlmOperationDefinition(
    Guid OperationId,
    string NodeKey,
    string ActionKey,
    string InputHash,
    string ActionType,
    string HandlerVersion,
    string ResponseContractId,
    int ResponseContractVersion,
    string ParserVersion,
    string ValidatorVersion,
    string RouteModelId,
    string RouteFingerprint,
    bool StructuredOutput,
    string SystemPromptHash,
    string UserPromptHash);

public sealed record LlmDispatchAttemptDefinition(
    string ModelId,
    string RouteFingerprint,
    bool StructuredOutput,
    string RequestHash,
    long ReservedInputTokens = 0,
    long ReservedOutputTokens = 0,
    long ReservedTotalTokens = 0);

public sealed record LlmDispatchSnapshot(
    int DispatchNo,
    LlmDispatchStatus Status,
    string ModelId,
    string RouteFingerprint,
    bool StructuredOutput,
    string RequestHash,
    string? RawResponse,
    string? RawResponseHash,
    string? FailureClass,
    string? ErrorCode,
    long ReservedInputTokens = 0,
    long ReservedOutputTokens = 0,
    long ReservedTotalTokens = 0,
    LlmTokenAccountingState? TokenAccountingState = null,
    long? InputTokens = null,
    long? OutputTokens = null,
    long? TotalTokens = null);

public sealed record LlmOperationSnapshot(
    Guid OperationId,
    Guid RunAttemptId,
    string NodeKey,
    string ActionKey,
    string InputHash,
    LlmOperationStatus Status,
    string RouteModelId,
    string RouteFingerprint,
    bool StructuredOutput,
    int AuthorizedDispatches,
    int? WinnerDispatchNo,
    string? ParsedResponse,
    string? ParsedResponseHash,
    IReadOnlyList<LlmDispatchSnapshot> Dispatches,
    string? FailureClass = null,
    string? ErrorCode = null)
{
    public LlmDispatchSnapshot? LatestDispatch => Dispatches.OrderByDescending(item => item.DispatchNo).FirstOrDefault();
}

[Flags]
public enum LlmDispatchDenialReason : byte
{
    None = 0,
    DispatchLimit = 1 << 0,
    InputTokenBudget = 1 << 1,
    OutputTokenBudget = 1 << 2,
    TotalTokenBudget = 1 << 3
}

public sealed record LlmDispatchAuthorization(
    bool Authorized,
    int DispatchNo,
    int AuthorizedDispatches,
    int MaxLlmDispatches,
    LlmDispatchDenialReason DenialReasons = LlmDispatchDenialReason.None);

/// <summary>
/// Result of an idempotent durable token-settlement write. <see cref="WasNewlySettled"/> is true
/// only when this call performed the held-to-settled transition; replay of an identical durable
/// fact returns false so callers do not repeat non-authoritative telemetry side effects.
/// </summary>
public sealed record LlmOperationSettlementResult(
    LlmOperationSnapshot Snapshot,
    bool WasNewlySettled);

/// <summary>
/// Atomic persistence boundary for durable LLM completions. Implementations must validate the
/// current job lease/fence on every read and write that can influence a subsequent side effect.
/// </summary>
public interface ILlmOperationStore
{
    bool IsDurable { get; }

    Task<LlmOperationSnapshot> GetOrPrepareAsync(
        AgentJournalExecutionLease lease,
        LlmOperationDefinition definition,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads the frozen operation for a logical action before route discovery or any provider access.
    /// Implementations must apply the same lease/fence and Running-attempt checks as mutating calls.
    /// </summary>
    Task<LlmOperationSnapshot?> GetByLogicalKeyAsync(
        AgentJournalExecutionLease lease,
        string nodeKey,
        string actionKey,
        CancellationToken cancellationToken = default);

    Task<LlmOperationSnapshot> GetAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        CancellationToken cancellationToken = default);

    Task<LlmDispatchAuthorization> AuthorizeDispatchAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        LlmDispatchAttemptDefinition attempt,
        CancellationToken cancellationToken = default);

    Task<LlmOperationSettlementResult> RecordRawResponseAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        int dispatchNo,
        string rawResponse,
        string rawResponseHash,
        LlmTokenUsage usage,
        CancellationToken cancellationToken = default);

    Task<LlmOperationSnapshot> RecordRejectedAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        int dispatchNo,
        string failureClass,
        string errorCode,
        CancellationToken cancellationToken = default);

    Task<LlmOperationSnapshot> RecordDefinitiveFailureAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        int dispatchNo,
        string failureClass,
        string errorCode,
        CancellationToken cancellationToken = default);

    Task<LlmOperationSettlementResult> RecordDefinitiveFailureWithUsageAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        int dispatchNo,
        string failureClass,
        string errorCode,
        LlmTokenUsage usage,
        CancellationToken cancellationToken = default);

    Task<LlmOperationSnapshot> RecordIndeterminateAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        int dispatchNo,
        string failureClass,
        string errorCode,
        CancellationToken cancellationToken = default);

    Task<LlmOperationSnapshot> VerifyAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        int dispatchNo,
        string parsedResponse,
        string parsedResponseHash,
        CancellationToken cancellationToken = default);

    Task<LlmOperationSnapshot> MarkManualRecoveryAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        string reasonCode,
        CancellationToken cancellationToken = default);
}

public sealed class DisabledLlmOperationStore : ILlmOperationStore
{
    public static DisabledLlmOperationStore Instance { get; } = new();
    public bool IsDurable => false;
    private DisabledLlmOperationStore() { }

    private static InvalidOperationException Disabled() =>
        new("Durable LLM operation storage is not configured.");

    public Task<LlmOperationSnapshot> GetOrPrepareAsync(AgentJournalExecutionLease lease, LlmOperationDefinition definition, CancellationToken cancellationToken = default) => throw Disabled();
    public Task<LlmOperationSnapshot?> GetByLogicalKeyAsync(AgentJournalExecutionLease lease, string nodeKey, string actionKey, CancellationToken cancellationToken = default) => throw Disabled();
    public Task<LlmOperationSnapshot> GetAsync(AgentJournalExecutionLease lease, Guid operationId, CancellationToken cancellationToken = default) => throw Disabled();
    public Task<LlmDispatchAuthorization> AuthorizeDispatchAsync(AgentJournalExecutionLease lease, Guid operationId, LlmDispatchAttemptDefinition attempt, CancellationToken cancellationToken = default) => throw Disabled();
    public Task<LlmOperationSettlementResult> RecordRawResponseAsync(AgentJournalExecutionLease lease, Guid operationId, int dispatchNo, string rawResponse, string rawResponseHash, LlmTokenUsage usage, CancellationToken cancellationToken = default) => throw Disabled();
    public Task<LlmOperationSnapshot> RecordRejectedAsync(AgentJournalExecutionLease lease, Guid operationId, int dispatchNo, string failureClass, string errorCode, CancellationToken cancellationToken = default) => throw Disabled();
    public Task<LlmOperationSnapshot> RecordDefinitiveFailureAsync(AgentJournalExecutionLease lease, Guid operationId, int dispatchNo, string failureClass, string errorCode, CancellationToken cancellationToken = default) => throw Disabled();
    public Task<LlmOperationSettlementResult> RecordDefinitiveFailureWithUsageAsync(AgentJournalExecutionLease lease, Guid operationId, int dispatchNo, string failureClass, string errorCode, LlmTokenUsage usage, CancellationToken cancellationToken = default) => throw Disabled();
    public Task<LlmOperationSnapshot> RecordIndeterminateAsync(AgentJournalExecutionLease lease, Guid operationId, int dispatchNo, string failureClass, string errorCode, CancellationToken cancellationToken = default) => throw Disabled();
    public Task<LlmOperationSnapshot> VerifyAsync(AgentJournalExecutionLease lease, Guid operationId, int dispatchNo, string parsedResponse, string parsedResponseHash, CancellationToken cancellationToken = default) => throw Disabled();
    public Task<LlmOperationSnapshot> MarkManualRecoveryAsync(AgentJournalExecutionLease lease, Guid operationId, string reasonCode, CancellationToken cancellationToken = default) => throw Disabled();
}
