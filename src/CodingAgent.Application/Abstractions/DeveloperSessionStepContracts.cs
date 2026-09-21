using CodingAgent.Application.Utilities;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.Application.Abstractions;

public enum DeveloperSessionStepState : byte
{
    Prepared = 0,
    Completed = 1
}

/// <summary>
/// Hard storage limits for the private Developer resume journal. Payloads may contain source code,
/// diffs, or command output and must never be copied into telemetry or public event streams.
/// </summary>
public static class DeveloperSessionStepPayloadLimits
{
    public const int MaximumPromptCharacters = 1_000_000;
    public const int MaximumActionCharacters = 500_000;
    public const int MaximumObservationCharacters = 500_000;
    public const int MaximumActionTypeCharacters = 128;
    public const short CurrentSchemaVersion = 1;

    public static void ValidateWellFormedUtf16(string value, string name)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (!char.IsSurrogate(character)) continue;
            if (!char.IsHighSurrogate(character) ||
                index + 1 >= value.Length ||
                !char.IsLowSurrogate(value[index + 1]))
                throw new DeveloperSessionStepIntegrityException(
                    $"{name} contains malformed UTF-16.");
            index++;
        }
    }

    public static string ComputeSha256(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Utf8ContentHash.ComputeSha256(value);
    }
}

/// <summary>
/// Immutable input for one Developer LLM round. The exact prompt is frozen before provider dispatch
/// so a takeover can use the same durable LLM operation input rather than rebuilding it from mutable
/// conversation state.
/// </summary>
public sealed record DeveloperSessionStepDefinition
{
    public required Guid SessionId { get; init; }
    public required Guid SessionGeneration { get; init; }
    public required int RoundNo { get; init; }
    public required short SchemaVersion { get; init; }
    public required string PromptPayload { get; init; }
    public required string PromptHash { get; init; }
}

/// <summary>
/// Accepted result and post-step cursor. Action and observation payloads are private, strictly
/// bounded replay data. Counters represent state after this round has been accepted.
/// </summary>
public sealed record DeveloperSessionStepCompletion
{
    public required Guid SessionId { get; init; }
    public required Guid SessionGeneration { get; init; }
    public required int RoundNo { get; init; }
    public required short SchemaVersion { get; init; }
    public required string ActionType { get; init; }
    public required string ActionPayload { get; init; }
    public required string ActionHash { get; init; }
    public required string ObservationPayload { get; init; }
    public required string ObservationHash { get; init; }
    /// <summary>
    /// True only when this accepted action advanced one durable budget counter. This is not a
    /// generic dispatch marker: GetDiff and control actions remain false.
    /// </summary>
    public required bool ActionCounted { get; init; }
    public required int LlmCalls { get; init; }
    public required int ReadFiles { get; init; }
    public required int Searches { get; init; }
    public required int Writes { get; init; }
    public required int Builds { get; init; }
    public required int Tests { get; init; }
    public required int TeamMessages { get; init; }
    public required int RepeatedActionCount { get; init; }
    public required int NoProgressCount { get; init; }
    public required bool DiffInspected { get; init; }
    public required bool HasChanges { get; init; }
}

public sealed record DeveloperSessionStepSnapshot
{
    public required DeveloperSessionStepDefinition Definition { get; init; }
    public required DeveloperSessionStepState State { get; init; }
    public DeveloperSessionStepCompletion? Completion { get; init; }
    public required string LastLeaseOwner { get; init; }
    public required long LastFencingToken { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
}

/// <summary>
/// Append-only fenced journal for Developer round inputs and accepted observations. Implementations
/// must enforce a contiguous sequence, first-write-wins payloads, and terminal checkpoint rejection.
/// </summary>
public interface IDeveloperSessionStepStore
{
    bool IsDurabilityEnabled { get; }

    Task<IReadOnlyList<DeveloperSessionStepSnapshot>> GetStepsAsync(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        CancellationToken cancellationToken = default);

    Task<DeveloperSessionStepSnapshot> PrepareStepAsync(
        AgentJournalExecutionLease lease,
        DeveloperSessionStepDefinition definition,
        CancellationToken cancellationToken = default);

    Task<DeveloperSessionStepSnapshot> CompleteStepAsync(
        AgentJournalExecutionLease lease,
        DeveloperSessionStepCompletion completion,
        CancellationToken cancellationToken = default);
}

public sealed class DisabledDeveloperSessionStepStore : IDeveloperSessionStepStore
{
    public static DisabledDeveloperSessionStepStore Instance { get; } = new();

    public bool IsDurabilityEnabled => false;

    private DisabledDeveloperSessionStepStore() { }

    public Task<IReadOnlyList<DeveloperSessionStepSnapshot>> GetStepsAsync(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        CancellationToken cancellationToken = default) =>
        throw Disabled();

    public Task<DeveloperSessionStepSnapshot> PrepareStepAsync(
        AgentJournalExecutionLease lease,
        DeveloperSessionStepDefinition definition,
        CancellationToken cancellationToken = default) =>
        throw Disabled();

    public Task<DeveloperSessionStepSnapshot> CompleteStepAsync(
        AgentJournalExecutionLease lease,
        DeveloperSessionStepCompletion completion,
        CancellationToken cancellationToken = default) =>
        throw Disabled();

    private static InvalidOperationException Disabled() =>
        new("Durable Developer session step journaling is disabled for this host.");
}

public class DeveloperSessionStepException(string message, Exception? innerException = null)
    : Exception(message, innerException);

public sealed class DeveloperSessionStepConcurrencyException(string message)
    : DeveloperSessionStepException(message);

public sealed class DeveloperSessionStepIntegrityException(string message, Exception? innerException = null)
    : DeveloperSessionStepException(message, innerException);
