using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;

namespace CodingAgent.Infrastructure.Agents;

/// <summary>
/// Private deterministic identity for one durably accepted Developer action/observation pair.
/// Payloads are used only to verify their persisted hashes and are never exposed in detections.
/// </summary>
public readonly record struct DeveloperActionCycleInput(
    int RoundNo,
    short StepSchemaVersion,
    string ActionType,
    string ActionPayload,
    string ActionPayloadHash,
    string ExecutionActionHash,
    string ObservationPayload,
    string ObservationHash,
    bool AdvancesMutationEpoch);

public sealed record DeveloperActionCycleDetection(
    short DetectorSchemaVersion,
    int CyclePeriod,
    int RepeatCount,
    int TerminalRound);

/// <summary>
/// Detects exact action/observation cycles with periods of at least two. The detector is bounded,
/// contains no model calls, and can be rebuilt by replaying the private durable step journal.
/// Exact observation hashes intentionally prefer false negatives over unsafe semantic guesses.
/// </summary>
public sealed class DeveloperActionCycleDetector
{
    public const short CurrentDetectorSchemaVersion = 2;
    public const int MinimumCyclePeriod = AgentOptions.MinimumDeveloperActionCyclePeriod;
    public const int MaximumSupportedCyclePeriod = AgentOptions.MaximumDeveloperActionCyclePeriod;
    public const int MinimumRequiredRepeats = AgentOptions.MinimumDeveloperActionCycleRequiredRepeats;
    public const int MaximumSupportedRequiredRepeats = AgentOptions.MaximumDeveloperActionCycleRequiredRepeats;

    private readonly int _maximumCyclePeriod;
    private readonly int _requiredRepeats;
    private readonly CycleIdentity[] _window;
    private int _windowStart;
    private int _windowCount;
    private int? _lastRound;
    private long _mutationEpoch;

    public DeveloperActionCycleDetector(int maximumCyclePeriod, int requiredRepeats)
    {
        if (maximumCyclePeriod is < MinimumCyclePeriod or > MaximumSupportedCyclePeriod)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maximumCyclePeriod),
                $"Cycle period must be between {MinimumCyclePeriod} and {MaximumSupportedCyclePeriod}.");
        }
        if (requiredRepeats is < MinimumRequiredRepeats or > MaximumSupportedRequiredRepeats)
        {
            throw new ArgumentOutOfRangeException(
                nameof(requiredRepeats),
                $"Required repeats must be between {MinimumRequiredRepeats} and {MaximumSupportedRequiredRepeats}.");
        }

        _maximumCyclePeriod = maximumCyclePeriod;
        _requiredRepeats = requiredRepeats;
        MaximumWindow = checked(maximumCyclePeriod * requiredRepeats);
        _window = new CycleIdentity[MaximumWindow];
    }

    public int MaximumWindow { get; }
    public int BufferedSampleCount => _windowCount;
    public long MutationEpoch => _mutationEpoch;

    public DeveloperActionCycleDetection? Observe(DeveloperActionCycleInput input)
    {
        Validate(input);
        if (_lastRound is int lastRound && input.RoundNo != lastRound + 1)
        {
            throw new DeveloperSessionStepIntegrityException(
                "Developer action-cycle input rounds are not contiguous.");
        }

        if (input.AdvancesMutationEpoch)
        {
            if (_mutationEpoch == long.MaxValue)
                throw new DeveloperSessionStepIntegrityException("Developer mutation epoch overflowed.");
            _mutationEpoch++;
            _windowStart = 0;
            _windowCount = 0;
        }

        Append(new CycleIdentity(
            input.StepSchemaVersion,
            input.ActionType,
            input.ExecutionActionHash,
            input.ObservationHash,
            _mutationEpoch));
        _lastRound = input.RoundNo;

        return Detect(input.RoundNo);
    }

    private DeveloperActionCycleDetection? Detect(int terminalRound)
    {
        var largestCandidate = Math.Min(_maximumCyclePeriod, _windowCount / _requiredRepeats);
        for (var period = MinimumCyclePeriod; period <= largestCandidate; period++)
        {
            var requiredSamples = checked(period * _requiredRepeats);
            var start = _windowCount - requiredSamples;
            if (!ContainsMoreThanOneIdentity(start, period))
                continue; // Period one remains owned by the existing repeated-action detector.

            var matches = true;
            for (var offset = period; offset < requiredSamples; offset++)
            {
                if (At(start + offset) != At(start + (offset % period)))
                {
                    matches = false;
                    break;
                }
            }

            if (matches)
            {
                return new DeveloperActionCycleDetection(
                    CurrentDetectorSchemaVersion,
                    period,
                    _requiredRepeats,
                    terminalRound);
            }
        }

        return null;
    }

    private bool ContainsMoreThanOneIdentity(int start, int period)
    {
        var first = At(start);
        for (var offset = 1; offset < period; offset++)
        {
            if (At(start + offset) != first)
                return true;
        }
        return false;
    }

    private void Append(CycleIdentity identity)
    {
        if (_windowCount < MaximumWindow)
        {
            _window[PhysicalIndex(_windowCount)] = identity;
            _windowCount++;
            return;
        }

        _window[_windowStart] = identity;
        _windowStart = (_windowStart + 1) % MaximumWindow;
    }

    private CycleIdentity At(int logicalIndex)
    {
        if ((uint)logicalIndex >= (uint)_windowCount)
            throw new DeveloperSessionStepIntegrityException("Developer action-cycle window index is invalid.");
        return _window[PhysicalIndex(logicalIndex)];
    }

    private int PhysicalIndex(int logicalIndex) => (_windowStart + logicalIndex) % MaximumWindow;

    private static void Validate(DeveloperActionCycleInput input)
    {
        if (input.RoundNo <= 0)
            throw new DeveloperSessionStepIntegrityException("Developer action-cycle round must be positive.");
        if (input.StepSchemaVersion != DeveloperSessionStepPayloadLimits.CurrentSchemaVersion)
            throw new DeveloperSessionStepIntegrityException("Developer action-cycle step schema is unsupported.");
        if (string.IsNullOrWhiteSpace(input.ActionType) ||
            input.ActionType.Length > DeveloperSessionStepPayloadLimits.MaximumActionTypeCharacters)
        {
            throw new DeveloperSessionStepIntegrityException("Developer action-cycle action type is invalid.");
        }

        ValidatePayload(
            input.ActionPayload,
            input.ActionPayloadHash,
            DeveloperSessionStepPayloadLimits.MaximumActionCharacters,
            "action");
        var expectedExecutionHash =
            DeveloperActionExecutionFingerprint.ComputeFromCanonicalPayload(input.ActionPayload);
        if (!string.Equals(expectedExecutionHash, input.ExecutionActionHash, StringComparison.Ordinal))
        {
            throw new DeveloperSessionStepIntegrityException(
                "Developer action-cycle execution hash does not match its canonical action payload.");
        }
        ValidatePayload(
            input.ObservationPayload,
            input.ObservationHash,
            DeveloperSessionStepPayloadLimits.MaximumObservationCharacters,
            "observation");
    }

    private static void ValidatePayload(string payload, string expectedHash, int maximumCharacters, string name)
    {
        if (payload is null || payload.Length > maximumCharacters)
            throw new DeveloperSessionStepIntegrityException($"Developer action-cycle {name} payload is invalid.");
        var actualHash = DeveloperSessionStepPayloadLimits.ComputeSha256(payload);
        if (!string.Equals(actualHash, expectedHash, StringComparison.Ordinal))
            throw new DeveloperSessionStepIntegrityException($"Developer action-cycle {name} hash does not match its payload.");
    }

    private readonly record struct CycleIdentity(
        short StepSchemaVersion,
        string ActionType,
        string ExecutionActionHash,
        string ObservationHash,
        long MutationEpoch);
}
