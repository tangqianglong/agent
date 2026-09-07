using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Application.ActionJournal;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests.ActionJournal;

public sealed class CanonicalJsonBoundedSerializationTests(ITestOutputHelper output)
{
    private delegate bool BoundedSerializer(object? value, int maximumCharacters, out string? canonical, out long characterCount);
    private static readonly MethodInfo? BoundedMethod = typeof(CanonicalJsonV1).GetMethod("TrySerializeWithinCharacterLimit", BindingFlags.Public | BindingFlags.Static);
    private static readonly BoundedSerializer SerializeBounded = BoundedMethod is null
        ? LegacyAdmission : BoundedMethod.MakeGenericMethod(typeof(object)).CreateDelegate<BoundedSerializer>();

    public static IEnumerable<object[]> Boundaries()
    {
        foreach (var kind in new[] { "ascii", "cjk", "html", "quote", "control", "supplementary", "newlines", "nfc", "bom", "array", "object", "number" })
            foreach (var offset in new[] { -1, 0, 1 }) yield return new object[] { kind, offset };
    }

    public static IEnumerable<object[]> ResourceCases()
    {
        foreach (var kind in new[] { "ascii", "cjk", "html", "supplementary", "nfc", "newlines", "array", "number" })
            foreach (var length in new[] { 100_000, 300_000 }) yield return new object[] { kind, length };
    }

    [Fact]
    public void ProductionExposesCharacterAdmissionBeforeCanonicalMaterialization() => Assert.NotNull(BoundedMethod);

    [Theory]
    [MemberData(nameof(Boundaries))]
    public void ExactUtf16BoundaryMatchesRetainedSerializer(string kind, int offset)
    {
        var value = Payload(kind, 2049);
        var expected = Round454CanonicalJsonOracle.Serialize(value);
        var admitted = SerializeBounded(value, expected.Length + offset, out var actual, out var count);
        Assert.Equal((long)expected.Length, count);
        Assert.Equal(offset >= 0, admitted);
        Assert.Equal(offset >= 0 ? expected : null, actual);
        if (kind == "cjk") Assert.True(Encoding.UTF8.GetByteCount(expected) > expected.Length);
        if (admitted)
        {
            using var document = JsonDocument.Parse(actual!);
            Assert.Equal(expected, Round454CanonicalJsonOracle.Serialize(document.RootElement));
        }
    }

    [Fact]
    public void AllUtf16CodeUnitsAndEncoderChunkBoundariesMatchOriginal()
    {
        // Every code unit is visited in 256-unit blocks. Invalid Unicode must preserve the
        // original Normalize failure, not be silently replaced or required to succeed.
        var values = Enumerable.Range(0, 256)
            .Select(block => new string(Enumerable.Range(block * 256, 256).Select(i => (char)i).ToArray()))
            .Concat(new[] { new string('a', 1023) + "😀<&\"\r\nCafe\u0301", "x\uD800y\uDC00z" });
        foreach (var value in values)
        {
            var expectedError = Record.Exception(() => Round454CanonicalJsonOracle.Serialize(value));
            if (expectedError is null) { Check(value); continue; }
            foreach (var limit in new[] { 0, int.MaxValue })
            {
                var actualError = Record.Exception(() => SerializeBounded(value, limit, out _, out _));
                Assert.NotNull(actualError);
                Assert.Equal(expectedError.GetType(), actualError.GetType());
                Assert.Equal(expectedError.Message, actualError.Message);
            }
        }
    }

    [Fact]
    public void TypedConvertersAndNormalizedPropertyNamesPreserveBytes()
    {
        Check(new { State = FixedState.Ready, Id = Guid.Parse("A0B1C2D3-E4F5-4678-9123-ABCDEF012345"), At = new DateTimeOffset(2026, 9, 7, 1, 2, 3, TimeSpan.FromHours(8)), Optional = (string?)null });
        Check(new Dictionary<string, object?> { ["z\r\n"] = "Cafe\u0301", ["e\u0301"] = new[] { 2, 1, 0 }, ["<😀>"] = null });
        foreach (var pair in CanonicalJsonNumberResourceTests.FixedVectors())
        {
            using var document = JsonDocument.Parse((string)pair[0]);
            Check(document.RootElement);
        }
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("normalized-duplicate")]
    [InlineData("datetime")]
    [InlineData("enum")]
    public void OversizeDoesNotHideLaterValidationErrors(string kind)
    {
        object value = kind switch
        {
            "duplicate" => JsonDocument.Parse("{\"a\":\"" + new string('<', 10000) + "\",\"z\":{\"x\":1,\"x\":2}}").RootElement.Clone(),
            "normalized-duplicate" => new Dictionary<string, int> { ["é"] = 1, ["e\u0301"] = 2 },
            "datetime" => DateTime.SpecifyKind(new DateTime(2026, 9, 7), DateTimeKind.Utc),
            _ => (FixedState)99
        };
        var expected = Record.Exception(() => Round454CanonicalJsonOracle.Serialize(value));
        var actual = Record.Exception(() => SerializeBounded(value, 0, out _, out _));
        Assert.NotNull(expected);
        Assert.NotNull(actual);
        Assert.Equal(expected.GetType(), actual.GetType());
        Assert.Equal(expected.Message, actual.Message);
    }

    [Fact]
    public void NegativeLimitFailsBeforeSerializingAndZeroLimitCountsNull()
    {
        var probe = new GetterProbe();
        Assert.Throws<ArgumentOutOfRangeException>(() => SerializeBounded(probe, -1, out _, out _));
        Assert.Equal(0, probe.Calls);
        Assert.False(SerializeBounded(null, 0, out var canonical, out var count));
        Assert.Null(canonical);
        Assert.Equal(4L, count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public void AdmissionInvokesDtoGettersOnlyOnce(int maximum)
    {
        var probe = new GetterProbe();
        var admitted = SerializeBounded(probe, maximum, out var canonical, out var count);
        Assert.Equal(1, probe.Calls);
        Assert.Equal(13L, count);
        Assert.Equal(maximum > 0, admitted);
        Assert.Equal(maximum > 0 ? "{\"value\":\"x\"}" : null, canonical);
    }

    [Fact]
    public void RepeatedConcurrentAdmissionHasNoSharedMutableState()
    {
        Parallel.For(0, 64, i => Check(Payload(i % 2 == 0 ? "supplementary" : "object", 256 + i)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void DeterministicCorpusMatchesCompleteRetainedOracle(int seed)
    {
        var random = new Random(seed);
        var tokens = new[] { "a", "界", "<", "😀", "e\u0301", "\r\n", "\t", "\u0000", "\"", "\\", "\uFEFF" };
        for (var iteration = 0; iteration < 250; iteration++)
        {
            var text = string.Concat(Enumerable.Range(0, random.Next(1, 60)).Select(_ => tokens[random.Next(tokens.Length)]));
            Check(new Dictionary<string, object?> { ["z" + text] = new object?[] { text, random.Next(-100000, 100000), null, true }, ["a"] = text });
        }
        output.WriteLine($"CANONICAL454_DIFFERENTIAL seed={seed} cases=250");
    }

    [Theory]
    [MemberData(nameof(ResourceCases))]
    public void RejectedOutputAvoidsCanonicalArrayAndStringAllocation(string kind, int length)
    {
        var value = Payload(kind, length);
        var expected = Round454CanonicalJsonOracle.Serialize(value);
        Assert.True(expected.Length > 128);
        for (var index = 0; index < 4; index++)
        {
            _ = Round454CanonicalJsonOracle.Serialize(value);
            Assert.False(SerializeBounded(value, 128, out _, out _));
        }
        var before = GC.GetAllocatedBytesForCurrentThread();
        var legacy = Round454CanonicalJsonOracle.Serialize(value);
        var legacyAllocated = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        var admitted = SerializeBounded(value, 128, out var canonical, out var count);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        // Relative managed-allocation regression guard, not a bound on DTO/DOM/process memory.
        var ceiling = legacyAllocated * 65 / 100;
        output.WriteLine($"CANONICAL454_ALLOCATION kind={kind} length={length} count={count} legacy={legacyAllocated} allocated={allocated} ceiling={ceiling}");
        Assert.False(admitted);
        Assert.Null(canonical);
        Assert.Equal((long)expected.Length, count);
        Assert.True(allocated <= ceiling, $"Rejected canonical output allocated {allocated}; ceiling={ceiling}; legacy={legacyAllocated}.");
        GC.KeepAlive(legacy);
        GC.KeepAlive(value);
    }

    private static void Check(object? value)
    {
        var expected = Round454CanonicalJsonOracle.Serialize(value);
        foreach (var limit in new[] { 0, expected.Length - 1, expected.Length, expected.Length + 1 })
        {
            var admitted = SerializeBounded(value, limit, out var actual, out var count);
            Assert.Equal((long)expected.Length, count);
            Assert.Equal(limit >= expected.Length, admitted);
            Assert.Equal(admitted ? expected : null, actual);
        }
    }

    private static object Payload(string kind, int length) => kind switch
    {
        "ascii" => new string('a', length),
        "cjk" => new string('界', length),
        "html" => new string('<', length),
        "quote" => new string('"', length),
        "control" => new string('\u0001', length),
        "supplementary" => string.Concat(Enumerable.Repeat("😀", length)),
        "newlines" => string.Concat(Enumerable.Repeat("\r\n", length)),
        "nfc" => string.Concat(Enumerable.Repeat("e\u0301", length)),
        "bom" => new string('\uFEFF', length),
        "array" => new[] { new string('x', length), new string('<', length) },
        "object" => new Dictionary<string, object?> { ["z\r\n"] = new string('<', length), ["e\u0301"] = new[] { 1, 2, 3 }, ["a"] = null },
        "number" => JsonDocument.Parse("10e" + new string('9', length)).RootElement.Clone(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static bool LegacyAdmission(object? value, int maximumCharacters, out string? canonical, out long characterCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumCharacters);
        var output = CanonicalJsonV1.Serialize(value);
        characterCount = output.Length;
        canonical = characterCount <= maximumCharacters ? output : null;
        return canonical is not null;
    }

    private sealed class GetterProbe
    {
        [JsonIgnore] public int Calls { get; private set; }
        public string Value { get { Calls++; return "x"; } }
    }

    private enum FixedState
    {
        [JsonStringEnumMemberName("ready-v1")] Ready = 1
    }
}
