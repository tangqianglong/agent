using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.ActionJournal;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests.ActionJournal;

// Isolate this new allocation fixture only; existing tests and their ceilings stay unchanged.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CanonicalSignificandAllocationCollection
{
    public const string Name = "Canonical significand allocation";
}

[Collection(CanonicalSignificandAllocationCollection.Name)]
public sealed class CanonicalJsonSignificandResourceTests(ITestOutputHelper output)
{
    private delegate string? NormalizeCore(string raw, bool materialize, out int characterCount);

    public static IEnumerable<object[]> LongCases()
    {
        foreach (var kind in new[] { "integer-fraction", "fraction-leading", "fraction-trailing", "cross-point", "integer-trailing", "zero", "negative-wide", "split-wide" })
            foreach (var length in new[] { 20_000, 100_000 })
                yield return [kind, length];
    }

    [Theory]
    [MemberData(nameof(LongCases))]
    public void CountOnlySignificandUsesRawSlicesWithoutProportionalIntermediateStrings(string kind, int length)
    {
        var raw = LongToken(kind, length);
        using var document = JsonDocument.Parse(raw); // Preserve the core's validated-JSON precondition.
        var expected = Round454CanonicalJsonOracle.Serialize(document.RootElement);
        CheckPublic(document.RootElement, expected);
        var core = typeof(CanonicalJsonV1).GetMethod("CanonicalizeNumberCore", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<NormalizeCore>();
        var counterType = typeof(CanonicalJsonV1).GetNestedType("CanonicalCharacterCounter", BindingFlags.NonPublic)!;
        var traversal = typeof(CanonicalJsonV1).GetMethod("WriteCanonicalValue", BindingFlags.Static | BindingFlags.NonPublic)!;
        var countProperty = counterType.GetProperty("Count")!;
        object NewCounter() => Activator.CreateInstance(counterType, nonPublic: true)!;
        for (var warmup = 0; warmup < 4; warmup++)
        {
            Assert.Null(core(raw, false, out var warmCount));
            Assert.Equal(expected.Length, warmCount);
            traversal.Invoke(null, [null, document.RootElement, NewCounter()]);
        }
        var counter = NewCounter();
        object?[] arguments = [null, document.RootElement, counter];
        // Synchronous managed allocations only: pre-owned raw token, parsed DOM, delegates and counter.
        // Public admission still materializes its DOM; this is not a cold-pool, total-input or RSS bound.
        var beforeCore = GC.GetAllocatedBytesForCurrentThread();
        var text = core(raw, false, out var count);
        var coreBytes = GC.GetAllocatedBytesForCurrentThread() - beforeCore;
        var beforeTraversal = GC.GetAllocatedBytesForCurrentThread();
        traversal.Invoke(null, arguments);
        var traversalBytes = GC.GetAllocatedBytesForCurrentThread() - beforeTraversal;
        const long coreCeiling = 4096;
        var traversalCeiling = 2L * raw.Length + 8192; // The real traversal owns one GetRawText UTF16 string.
        output.WriteLine($"SIGNIFICAND500 kind={kind} length={length} raw={raw.Length} count={count} core={coreBytes} coreCeiling={coreCeiling} traversal={traversalBytes} traversalCeiling={traversalCeiling}");
        Assert.Null(text);
        Assert.Equal(expected.Length, count);
        Assert.Equal((long)count, countProperty.GetValue(counter));
        Assert.Equal(raw, document.RootElement.GetRawText());
        Assert.True(coreBytes <= coreCeiling, $"Count-only significand allocated {coreBytes}; fixed ceiling={coreCeiling}; {kind}/{length}.");
        Assert.True(traversalBytes <= traversalCeiling, $"Numeric traversal allocated {traversalBytes}; raw-token ceiling={traversalCeiling}; {kind}/{length}.");
        GC.KeepAlive(document);
    }

    [Theory]
    [InlineData("0.0000", "0")]
    [InlineData("-0.000e+999999999999999999999", "0")]
    [InlineData("100.000", "100")]
    [InlineData("1200.0034000", "1200.0034")]
    [InlineData("0.0000012300", "0.00000123")]
    [InlineData("0.00000012300", "1.23e-7")]
    [InlineData("100000000000000000000.00", "100000000000000000000")]
    [InlineData("1000000000000000000000.00", "1e21")]
    [InlineData("10.000e-1000000000000000000", "1e-999999999999999999")]
    [InlineData("0.1000e9999999999999999999", "1e9999999999999999998")]
    [InlineData("100.000e-2", "1")]
    [InlineData("-0.010000e+3", "-10")]
    public void TrimmingAcrossTheDecimalPointPreservesExactV1Vectors(string raw, string expected)
    {
        using var document = JsonDocument.Parse(raw);
        Assert.Equal(expected, Round454CanonicalJsonOracle.Serialize(document.RootElement));
        CheckPublic(document.RootElement, expected);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void DifferentialSignificandCorpusPreservesCountBytesHashAndIdempotence(int seed)
    {
        var random = new Random(500 + seed);
        string Digits(int length) => new(Enumerable.Range(0, length).Select(_ => (char)('0' + random.Next(10))).ToArray());
        for (var iteration = 0; iteration < 400; iteration++)
        {
            var integer = iteration % 5 == 0 ? "0" : "1" + Digits(random.Next(0, 80)) + new string('0', random.Next(0, 30));
            var fraction = new string('0', random.Next(0, 30)) + Digits(random.Next(1, 80)) + new string('0', random.Next(0, 30));
            var exponent = iteration % 3 == 0 ? "" : "e" + (iteration % 2 == 0 ? "+" : "-")
                + new string('0', iteration % 7)
                + (iteration % 4 == 0 ? "9" + Digits(random.Next(18, 60)) : random.Next(0, 80).ToString(CultureInfo.InvariantCulture));
            var raw = (iteration % 2 == 0 ? "-" : "") + integer + "." + fraction + exponent;
            using var document = JsonDocument.Parse(raw);
            CheckPublic(document.RootElement, Round454CanonicalJsonOracle.Serialize(document.RootElement));
        }
        output.WriteLine($"SIGNIFICAND500_CORPUS seed={seed} cases=400");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectedWideSignificandDoesNotHideLaterDuplicatePropertyFailure(bool normalized)
    {
        var duplicate = normalized ? "{\"é\":1,\"e\\u0301\":2}" : "{\"x\":1,\"x\":2}";
        using var document = JsonDocument.Parse("{\"a\":" + LongToken("split-wide", 20_000) + ",\"z\":" + duplicate + "}");
        var expected = Record.Exception(() => Round454CanonicalJsonOracle.Serialize(document.RootElement));
        Assert.NotNull(expected);
        foreach (var limit in new[] { 0, 128, int.MaxValue })
        {
            var actual = Record.Exception(() => CanonicalJsonV1.TrySerializeWithinCharacterLimit(document.RootElement, limit, out _, out _));
            Assert.NotNull(actual);
            Assert.Equal(expected.GetType(), actual.GetType());
            Assert.Equal(expected.Message, actual.Message);
        }
    }

    private static void CheckPublic(JsonElement value, string expected)
    {
        var rawBefore = value.GetRawText();
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        Assert.Equal(expected, CanonicalJsonV1.Serialize(value));
        var bytes = CanonicalJsonV1.SerializeToUtf8Bytes(value);
        Assert.Equal(expectedBytes, bytes);
        Assert.Equal(SHA256.HashData(expectedBytes), SHA256.HashData(bytes));
        Assert.True(CanonicalJsonV1.TrySerializeWithinCharacterLimit(value, expected.Length, out var admitted, out var count));
        Assert.Equal(expected, admitted);
        Assert.Equal((long)expected.Length, count);
        Assert.False(CanonicalJsonV1.TrySerializeWithinCharacterLimit(value, expected.Length - 1, out var rejected, out var rejectedCount));
        Assert.Null(rejected);
        Assert.Equal(count, rejectedCount);
        using var canonical = JsonDocument.Parse(expected);
        Assert.Equal(expected, CanonicalJsonV1.Serialize(canonical.RootElement));
        Assert.Equal(rawBefore, value.GetRawText());
    }

    private static string LongToken(string kind, int length) => kind switch
    {
        "integer-fraction" => "1" + new string('2', length) + ".0",
        "fraction-leading" => "0." + new string('0', length) + "123456789",
        "fraction-trailing" => "1.25" + new string('0', length),
        "cross-point" => "1200." + new string('0', length) + "1234000",
        "integer-trailing" => "1" + new string('0', length) + ".00e3",
        "zero" => "-0." + new string('0', length) + "e" + new string('9', 40),
        "negative-wide" => "-1." + new string('2', length) + "e-" + new string('9', 40),
        "split-wide" => "123" + new string('2', length) + ".00" + new string('3', length) + "000e+7",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
