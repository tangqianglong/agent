using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class DeveloperActionExecutionFingerprintTests
{
    [Fact]
    public void Compute_IgnoresOnlyTopLevelReason()
    {
        var first = new SearchTextAction { Query = "same", Reason = "first rationale" };
        var second = new SearchTextAction { Query = "same", Reason = "second rationale" };

        var firstPayload = JsonSerializer.Serialize<DeveloperAction>(first);
        var secondPayload = JsonSerializer.Serialize<DeveloperAction>(second);

        Assert.NotEqual(
            DeveloperSessionStepPayloadLimits.ComputeSha256(firstPayload),
            DeveloperSessionStepPayloadLimits.ComputeSha256(secondPayload));
        Assert.Equal(
            DeveloperActionExecutionFingerprint.Compute(first),
            DeveloperActionExecutionFingerprint.Compute(second));
    }

    [Fact]
    public void Compute_PreservesNestedTextEditReason()
    {
        var first = CreateEditAction("first change reason", "top-level one");
        var second = CreateEditAction("second change reason", "top-level two");

        Assert.NotEqual(
            DeveloperActionExecutionFingerprint.Compute(first),
            DeveloperActionExecutionFingerprint.Compute(second));
    }

    [Theory]
    [InlineData("leading-whitespace")]
    [InlineData("unknown-property")]
    public void ComputeFromCanonicalPayload_RejectsNonCanonicalOrUnknownPayload(string mutation)
    {
        var canonical = JsonSerializer.Serialize<DeveloperAction>(
            new SearchTextAction { Query = "same", Reason = "why" });
        var invalid = mutation switch
        {
            "leading-whitespace" => " " + canonical,
            "unknown-property" => canonical[..^1] + ",\"Unexpected\":true}",
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };

        Assert.Throws<DeveloperSessionStepIntegrityException>(() =>
            DeveloperActionExecutionFingerprint.ComputeFromCanonicalPayload(invalid));
    }

    private static ApplyTextEditsAction CreateEditAction(string editReason, string actionReason) =>
        new()
        {
            Reason = actionReason,
            Edits =
            [
                new TextEdit
                {
                    FilePath = "src/Calculator.cs",
                    Operation = PatchOperation.Update,
                    OldText = "old",
                    Replacement = "new",
                    Reason = editReason
                }
            ]
        };
}
