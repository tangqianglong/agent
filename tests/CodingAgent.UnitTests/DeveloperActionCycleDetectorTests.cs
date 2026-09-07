using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class DeveloperActionCycleDetectorTests
{
    [Fact]
    public void Observe_DetectsExactPeriodTwoCycleAtConfiguredBoundary()
    {
        var sut = new DeveloperActionCycleDetector(maximumCyclePeriod: 5, requiredRepeats: 4);
        DeveloperActionCycleDetection? detection = null;

        for (var round = 1; round <= 8; round++)
            detection = sut.Observe(Input(round, round % 2 == 1 ? "A" : "B", round % 2 == 1 ? "OA" : "OB"));

        Assert.Equal(new DeveloperActionCycleDetection(2, 2, 4, 8), detection);
    }

    [Fact]
    public void Observe_DetectsExactPeriodThreeCycle()
    {
        var sut = new DeveloperActionCycleDetector(maximumCyclePeriod: 5, requiredRepeats: 4);
        DeveloperActionCycleDetection? detection = null;
        var actions = new[] { "A", "B", "C" };

        for (var round = 1; round <= 12; round++)
        {
            var value = actions[(round - 1) % actions.Length];
            detection = sut.Observe(Input(round, value, "O" + value));
        }

        Assert.Equal(new DeveloperActionCycleDetection(2, 3, 4, 12), detection);
    }

    [Fact]
    public void Observe_TopLevelReasonDoesNotChangeCycleIdentity()
    {
        var sut = new DeveloperActionCycleDetector(maximumCyclePeriod: 2, requiredRepeats: 4);
        DeveloperActionCycleDetection? detection = null;

        for (var round = 1; round <= 8; round++)
        {
            var value = round % 2 == 1 ? "A" : "B";
            detection = sut.Observe(Input(round, value, "O" + value, reason: $"reason-{round}"));
        }

        Assert.Equal(new DeveloperActionCycleDetection(2, 2, 4, 8), detection);
    }

    [Fact]
    public void Observe_DoesNotDetectBeforeRequiredRepeats()
    {
        var sut = new DeveloperActionCycleDetector(maximumCyclePeriod: 5, requiredRepeats: 4);

        for (var round = 1; round <= 7; round++)
        {
            var detection = sut.Observe(Input(round, round % 2 == 1 ? "A" : "B", round % 2 == 1 ? "OA" : "OB"));
            Assert.Null(detection);
        }
    }

    [Fact]
    public void Observe_RequiresBothActionAndObservationIdentityToRepeat()
    {
        var sut = new DeveloperActionCycleDetector(maximumCyclePeriod: 2, requiredRepeats: 4);

        for (var round = 1; round <= 8; round++)
        {
            var action = round % 2 == 1 ? "A" : "B";
            Assert.Null(sut.Observe(Input(round, action, $"observation-{round}")));
        }
    }

    [Fact]
    public void Observe_SemanticMutationPreventsCrossEpochDetection()
    {
        var sut = new DeveloperActionCycleDetector(maximumCyclePeriod: 2, requiredRepeats: 4);
        var round = 0;
        for (var index = 0; index < 3; index++)
        {
            Assert.Null(sut.Observe(Input(++round, "A", "OA")));
            Assert.Null(sut.Observe(Input(++round, "B", "OB")));
        }

        Assert.Null(sut.Observe(Input(++round, "M", "OM", advancesMutationEpoch: true)));
        Assert.Null(sut.Observe(Input(++round, "A", "OA")));
        Assert.Null(sut.Observe(Input(++round, "B", "OB")));
        Assert.Equal(1, sut.MutationEpoch);
    }

    [Fact]
    public void Observe_PeriodOneRemainsOwnedByRepeatedActionDetector()
    {
        var sut = new DeveloperActionCycleDetector(maximumCyclePeriod: 2, requiredRepeats: 4);

        for (var round = 1; round <= 12; round++)
            Assert.Null(sut.Observe(Input(round, "A", "OA")));
    }

    [Fact]
    public void Observe_WindowRemainsStrictlyBounded()
    {
        var sut = new DeveloperActionCycleDetector(maximumCyclePeriod: 5, requiredRepeats: 4);

        for (var round = 1; round <= 100; round++)
            sut.Observe(Input(round, $"A-{round}", $"O-{round}"));

        Assert.Equal(20, sut.MaximumWindow);
        Assert.Equal(sut.MaximumWindow, sut.BufferedSampleCount);
    }

    [Fact]
    public void Observe_DetectsCycleAfterRingBufferWrapAround()
    {
        var sut = new DeveloperActionCycleDetector(maximumCyclePeriod: 2, requiredRepeats: 4);
        var round = 0;
        for (var index = 0; index < 25; index++)
            Assert.Null(sut.Observe(Input(++round, $"noise-{index}", $"noise-observation-{index}")));

        DeveloperActionCycleDetection? detection = null;
        for (var index = 0; index < 8; index++)
        {
            var value = index % 2 == 0 ? "A" : "B";
            detection = sut.Observe(Input(++round, value, "O" + value));
        }

        Assert.Equal(new DeveloperActionCycleDetection(2, 2, 4, round), detection);
        Assert.Equal(sut.MaximumWindow, sut.BufferedSampleCount);
    }

    [Fact]
    public void Observe_PayloadHashMismatchFailsClosedWithoutAdvancingCursor()
    {
        var sut = new DeveloperActionCycleDetector(maximumCyclePeriod: 2, requiredRepeats: 4);
        var invalid = Input(1, "A", "OA") with { ActionPayloadHash = new string('0', 64) };

        Assert.Throws<DeveloperSessionStepIntegrityException>(() => sut.Observe(invalid));
        Assert.Equal(0, sut.BufferedSampleCount);

        Assert.Null(sut.Observe(Input(1, "A", "OA")));
    }

    [Fact]
    public void Observe_ExecutionHashMismatchFailsClosedWithoutAdvancingCursor()
    {
        var sut = new DeveloperActionCycleDetector(maximumCyclePeriod: 2, requiredRepeats: 4);
        var invalid = Input(1, "A", "OA") with { ExecutionActionHash = new string('0', 64) };

        Assert.Throws<DeveloperSessionStepIntegrityException>(() => sut.Observe(invalid));
        Assert.Equal(0, sut.BufferedSampleCount);

        Assert.Null(sut.Observe(Input(1, "A", "OA")));
    }

    [Fact]
    public void Observe_NonContiguousRoundsFailClosed()
    {
        var sut = new DeveloperActionCycleDetector(maximumCyclePeriod: 2, requiredRepeats: 4);
        sut.Observe(Input(1, "A", "OA"));

        Assert.Throws<DeveloperSessionStepIntegrityException>(() => sut.Observe(Input(3, "B", "OB")));
        Assert.Equal(1, sut.BufferedSampleCount);
    }

    private static DeveloperActionCycleInput Input(
        int round,
        string action,
        string observation,
        bool advancesMutationEpoch = false,
        string? reason = null)
    {
        var actionPayload = JsonSerializer.Serialize<DeveloperAction>(new SearchTextAction
        {
            Query = action,
            Reason = reason ?? string.Empty
        });
        var observationPayload = $"observation:{observation}";
        return new DeveloperActionCycleInput(
            round,
            DeveloperSessionStepPayloadLimits.CurrentSchemaVersion,
            nameof(SearchTextAction),
            actionPayload,
            DeveloperSessionStepPayloadLimits.ComputeSha256(actionPayload),
            DeveloperActionExecutionFingerprint.ComputeFromCanonicalPayload(actionPayload),
            observationPayload,
            DeveloperSessionStepPayloadLimits.ComputeSha256(observationPayload),
            advancesMutationEpoch);
    }
}
