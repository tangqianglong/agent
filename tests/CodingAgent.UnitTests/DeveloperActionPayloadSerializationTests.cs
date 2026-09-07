using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class DeveloperActionPayloadSerializationTests(ITestOutputHelper output)
{
    private const int Maximum = DeveloperSessionStepPayloadLimits.MaximumActionCharacters;
    private const string LimitMessage = "Developer execution fingerprint action payload is invalid.";
    // The fallback exercises the original call path in tests-first baseline runs. A separate
    // contract test below requires the bounded implementation to exist in the final build.
    private static string Serialize(DeveloperAction? action)
    {
        var type = typeof(DeveloperAgent).Assembly.GetType(
            "CodingAgent.Infrastructure.Agents.DeveloperActionPayloadSerializer");
        if (type is null) return JsonSerializer.Serialize<DeveloperAction>(action!);
        try { return (string)type.GetMethod("Serialize")!.Invoke(null, [action])!; }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        { ExceptionDispatchInfo.Capture(ex.InnerException).Throw(); throw; }
    }

    [Fact]
    public void BoundedImplementationIsInstalled() => Assert.NotNull(
        typeof(DeveloperAgent).Assembly.GetType("CodingAgent.Infrastructure.Agents.DeveloperActionPayloadSerializer"));

    public static TheoryData<Type> ActionTypes => new(
        typeof(DeveloperAction).GetCustomAttributes<JsonDerivedTypeAttribute>().Select(x => x.DerivedType));

    [Theory]
    [MemberData(nameof(ActionTypes))]
    public void EveryRegisteredAction_PreservesDefaultCanonicalJsonAndFingerprint(Type type)
    {
        var action = (DeveloperAction)Activator.CreateInstance(type)!;
        Populate(action);
        var expected = JsonSerializer.Serialize<DeveloperAction>(action);
        Assert.Equal(expected, Serialize(action));
        var root = JsonNode.Parse(expected)!.AsObject();
        Assert.True(root.Remove(nameof(DeveloperAction.Reason)));
        Assert.Equal(DeveloperSessionStepPayloadLimits.ComputeSha256(root.ToJsonString()),
            DeveloperActionExecutionFingerprint.Compute(action));
        Assert.Equal(DeveloperActionExecutionFingerprint.Compute(action),
            DeveloperActionExecutionFingerprint.ComputeFromCanonicalPayload(expected));
    }

    private static void Populate(object target)
    {
        foreach (var property in target.GetType().GetProperties())
        {
            object? value;
            if (property.PropertyType == typeof(string))
                value = "field:" + property.Name + "\"\\\n\t\0<>&+汉字é😀\uD800z\uDC00";
            else if (property.PropertyType == typeof(int)) value = int.MinValue;
            else if (property.PropertyType == typeof(int?)) value = int.MaxValue;
            else if (property.PropertyType == typeof(long)) value = long.MinValue;
            else if (property.PropertyType == typeof(PatchOperation)) value = PatchOperation.Update;
            else if (property.PropertyType == typeof(List<TextEdit>))
            {
                var edit = new TextEdit(); Populate(edit); value = new List<TextEdit> { edit, new(), null! };
            }
            else throw new InvalidOperationException("Add parity coverage for " + property);
            property.SetValue(target, value);
        }
    }

    [Fact]
    public void AllUtf16CodeUnits_PreserveDefaultEscaping()
    {
        var value = new string(Enumerable.Range(0, 65536).Select(x => (char)x).ToArray());
        var action = new FinishAction { Summary = value };
        var expected = JsonSerializer.Serialize<DeveloperAction>(action);
        Assert.True(expected.Length < Maximum);
        Assert.All(expected, c => Assert.InRange((int)c, 0, 127));
        Assert.Equal(expected, Serialize(action));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(254)]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(510)]
    [InlineData(511)]
    public void SegmentBoundary_PreservesPairsAndMalformedSurrogates(int offset)
    {
        foreach (var suffix in new[] { "😀", "\uD800", "\uD800z", "\uDC00", "\uD800\uD800\uDC00", "\uDC00\uD800", "\"\\\r\n\t\b\f\0<>&+", "" })
        {
            var action = new FinishAction { Summary = new string('x', offset) + suffix };
            Assert.Equal(JsonSerializer.Serialize<DeveloperAction>(action), Serialize(action));
        }
    }

    [Fact]
    public void NullEmptyAndNumericExtremes_PreserveDefaultJson()
    {
        Assert.Equal("null", Serialize(null));
        foreach (var action in new DeveloperAction[] {
            new ApplyTextEditsAction { Edits = null!, Reason = null! },
            new ApplyTextEditsAction { Edits = [null!, new TextEdit { FilePath = null!, Reason = null!, Operation = (PatchOperation)int.MinValue }] },
            new ReadFileRangeAction { FilePath = null!, StartLine = int.MinValue, EndLine = int.MaxValue },
            new ReadTeamMessagesAction { AfterSequence = long.MaxValue, Limit = int.MaxValue },
            new FinishAction { Summary = null!, Reason = "" } })
            Assert.Equal(JsonSerializer.Serialize<DeveloperAction>(action), Serialize(action));
    }

    [Theory]
    [InlineData("ascii", 0)]
    [InlineData("ascii", -1)]
    [InlineData("ascii", 1)]
    [InlineData("unicode", 0)]
    [InlineData("unicode", -1)]
    [InlineData("unicode", 1)]
    [InlineData("structural", 0)]
    [InlineData("structural", -1)]
    [InlineData("structural", 1)]
    public void ExactCanonicalBoundary_IsInclusive(string kind, int delta)
    {
        DeveloperAction action = kind switch
        {
            "unicode" => new FinishAction { Summary = new string('界', 80_000) },
            "structural" => new ApplyTextEditsAction { Edits = Enumerable.Repeat<TextEdit>(null!, 90_000).ToList() },
            _ => new FinishAction()
        };
        action.Reason = new string('a', Maximum + delta - JsonSerializer.Serialize<DeveloperAction>(action).Length);
        var expected = JsonSerializer.Serialize<DeveloperAction>(action);
        Assert.Equal(Maximum + delta, expected.Length);
        if (delta <= 0) Assert.Equal(expected, Serialize(action));
        else Assert.Equal(LimitMessage, Assert.Throws<DeveloperSessionStepIntegrityException>(() => Serialize(action)).Message);
    }

    public static TheoryData<string> OversizeKinds => new("ascii", "unicode", "edits", "many-fields", "nested-reason", "null-edits");

    private static DeveloperAction Oversize(string kind) => kind switch
    {
        "ascii" => new FinishAction { Reason = new string('s', 4_000_000) },
        "unicode" => new FinishAction { Summary = new string('界', 500_001) },
        "edits" => new ApplyTextEditsAction { Edits = Enumerable.Range(0, 20_000).Select(_ => new TextEdit()).ToList() },
        "many-fields" => new ApplyTextEditsAction
        {
            Edits = Enumerable.Range(0, 50).Select(_ => new TextEdit
            {
                FilePath = new string('a', 8_000),
                ExpectedFileHash = new string('b', 8_000),
                OldText = new string('c', 8_000),
                Replacement = new string('d', 8_000),
                Reason = new string('e', 8_000)
            }).ToList()
        },
        "nested-reason" => new ApplyTextEditsAction { Edits = [new TextEdit { Reason = new string('界', 500_001) }] },
        "null-edits" => new ApplyTextEditsAction { Edits = Enumerable.Repeat<TextEdit>(null!, 800_000).ToList() },
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    [Theory]
    [MemberData(nameof(OversizeKinds))]
    public void OversizedSerialization_RejectsWithBoundedCurrentThreadAllocations(string kind)
    {
        var action = Oversize(kind);
        _ = Serialize(new FinishAction { Summary = "warm" });
        var start = GC.GetAllocatedBytesForCurrentThread();
        var error = Record.Exception(() => Serialize(action));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        output.WriteLine("SERIALIZE450 " + JsonSerializer.Serialize(new { kind, allocated, errorType = error?.GetType().FullName, errorMessage = error?.Message }));
        Assert.Equal(LimitMessage, Assert.IsType<DeveloperSessionStepIntegrityException>(error).Message);
        Assert.InRange(allocated, 0, 4_000_000);
    }

    [Theory]
    [MemberData(nameof(OversizeKinds))]
    public void FingerprintCompute_RejectsBeforeExpandedPayloadAllocation(string kind)
    {
        var action = Oversize(kind);
        _ = DeveloperActionExecutionFingerprint.Compute(new FinishAction { Summary = "warm" });
        var start = GC.GetAllocatedBytesForCurrentThread();
        var error = Record.Exception(() => DeveloperActionExecutionFingerprint.Compute(action));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        output.WriteLine("FINGERPRINT450 " + JsonSerializer.Serialize(new { kind, allocated, errorType = error?.GetType().FullName, errorMessage = error?.Message }));
        Assert.Equal(LimitMessage, Assert.IsType<DeveloperSessionStepIntegrityException>(error).Message);
        Assert.InRange(allocated, 0, 4_000_000);
    }
}
