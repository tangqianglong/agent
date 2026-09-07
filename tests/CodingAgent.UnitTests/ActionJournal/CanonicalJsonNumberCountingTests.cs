using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.ActionJournal;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests.ActionJournal;

public sealed class CanonicalJsonNumberCountingTests(ITestOutputHelper output)
{
    public static IEnumerable<object[]> LongCases() => CanonicalJsonNumberResourceTests.AllocationCases();

    [Theory]
    [MemberData(nameof(LongCases))]
    public void CountOnlyTraversalDoesNotMaterializeCanonicalNumericToken(string kind, int length)
    {
        var raw = CanonicalJsonNumberResourceTests.LongToken(kind, length);
        using var document = JsonDocument.Parse(raw);
        var expected = Round454CanonicalJsonOracle.Serialize(document.RootElement);
        var type = typeof(CanonicalJsonV1).GetNestedType("CanonicalCharacterCounter", BindingFlags.NonPublic);
        var method = typeof(CanonicalJsonV1).GetMethod("WriteCanonicalValue", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(type);
        Assert.NotNull(method);
        var countProperty = type.GetProperty("Count");
        Assert.NotNull(countProperty);
        object NewCounter() => Activator.CreateInstance(type, nonPublic: true)!;
        for (var warmup = 0; warmup < 4; warmup++)
            method.Invoke(null, [null, document.RootElement, NewCounter()]);
        var counter = NewCounter();
        object?[] arguments = [null, document.RootElement, counter];
        // Measure the actual unchanged production traversal, not a replacement counter or test seam.
        // Includes GetRawText and Invoke overhead; parsing, metadata, counter and oracle are pre-owned.
        var before = GC.GetAllocatedBytesForCurrentThread();
        method.Invoke(null, arguments);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var count = (long)countProperty.GetValue(counter)!;
        var ceiling = 2L * raw.Length + 8192; // Raw UTF16 token plus fixed traversal/normalization overhead.
        output.WriteLine($"NUMBER_COUNT464 kind={kind} length={length} rawCharacters={raw.Length} canonicalCharacters={count} allocatedBytes={allocated} ceilingBytes={ceiling}");
        Assert.Equal((long)expected.Length, count);
        Assert.True(allocated <= ceiling, $"Count-only numeric traversal allocated {allocated}; ceiling {ceiling} includes raw text, not a second canonical token.");
        GC.KeepAlive(document);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void DeterministicNumericCorpusMatchesExactLegacyCountBytesAndHash(int seed)
    {
        foreach (var pair in CanonicalJsonNumberResourceTests.FixedVectors()) Check((string)pair[0]);
        var random = new Random(464 + seed);
        string Digits(int length, bool nonzeroFirst) => new(Enumerable.Range(0, length)
            .Select(index => (char)('0' + random.Next(index == 0 && nonzeroFirst ? 1 : 0, 10))).ToArray());
        for (var sample = 0; sample < 200; sample++)
        {
            var integer = sample % 9 == 0 ? "0" : Digits(random.Next(1, 32), true);
            var fraction = sample % 3 == 0 ? "" : "." + Digits(random.Next(1, 33), false);
            var exponent = sample % 4 == 0 ? "" : (sample % 2 == 0 ? "E" : "e")
                + (sample % 3 == 0 ? "+" : sample % 3 == 1 ? "-" : "")
                + new string('0', sample % 7)
                + (sample % 5 == 0 ? Digits(random.Next(19, 81), true) : random.Next(0, 50).ToString(CultureInfo.InvariantCulture));
            Check((sample % 2 == 0 ? "-" : "") + integer + fraction + exponent);
        }
        output.WriteLine($"NUMBER_COUNT464_CORPUS seed={seed} generated=200 plusFixedVectors");
    }

    [Theory]
    [InlineData("positive-carry")]
    [InlineData("positive-borrow")]
    [InlineData("negative-carry")]
    [InlineData("negative-borrow")]
    public void NestedNumericAdmissionRetainsExactBoundariesBytesAndHash(string kind)
    {
        var number = CanonicalJsonNumberResourceTests.LongToken(kind, 2048);
        Check("{\"z\":" + number + ",\"a\":[-0,1e-6,1e21,{\"n\":-" + number + "}]}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OversizedNumericPrefixDoesNotHideLaterDuplicatePropertyFailure(bool normalizedDuplicate)
    {
        var later = normalizedDuplicate ? "{\"é\":1,\"e\\u0301\":2}" : "{\"x\":1,\"x\":2}";
        using var document = JsonDocument.Parse("{\"a\":"
            + CanonicalJsonNumberResourceTests.LongToken("positive-carry", 2048) + ",\"z\":" + later + "}");
        var expected = Record.Exception(() => Round454CanonicalJsonOracle.Serialize(document.RootElement));
        Assert.NotNull(expected);
        foreach (var limit in new[] { 0, 128 })
        {
            var actual = Record.Exception(() => CanonicalJsonV1.TrySerializeWithinCharacterLimit(
                document.RootElement, limit, out _, out _));
            Assert.NotNull(actual);
            Assert.Equal(expected.GetType(), actual.GetType());
            Assert.Equal(expected.Message, actual.Message);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("fr-FR")]
    [InlineData("ar-SA")]
    public void CountAndEmissionStayInvariantAcrossNumericCultures(string culture)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            foreach (var pair in CanonicalJsonNumberResourceTests.FixedVectors()) Check((string)pair[0]);
            foreach (var length in new[] { 18, 19, 20, 129 })
                foreach (var kind in new[] { "positive-carry", "positive-borrow", "negative-carry", "negative-borrow" })
                    Check(CanonicalJsonNumberResourceTests.LongToken(kind, length));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public void ConcurrentCountAndEmissionHaveNoSharedNumericState()
    {
        var inputs = new[] { "-0", "1.23e-6", "1e21", "123.4500",
            CanonicalJsonNumberResourceTests.LongToken("positive-carry", 1024),
            CanonicalJsonNumberResourceTests.LongToken("negative-borrow", 1024) };
        Parallel.For(0, 64, index => Check(inputs[index % inputs.Length]));
    }

    private static void Check(string raw)
    {
        using var document = JsonDocument.Parse(raw);
        var value = document.RootElement;
        var expected = Round454CanonicalJsonOracle.Serialize(value);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        Assert.Equal(expectedBytes, CanonicalJsonV1.SerializeToUtf8Bytes(value));
        foreach (var limit in new[] { 0, Math.Min(128, expected.Length - 1), expected.Length - 1, expected.Length, expected.Length + 1 })
        {
            var admitted = CanonicalJsonV1.TrySerializeWithinCharacterLimit(value, limit, out var canonical, out var count);
            Assert.Equal((long)expected.Length, count);
            Assert.Equal(limit >= expected.Length, admitted);
            if (!admitted) { Assert.Null(canonical); continue; }
            Assert.Equal(expected, canonical);
            Assert.Equal(SHA256.HashData(expectedBytes), SHA256.HashData(Encoding.UTF8.GetBytes(canonical!)));
        }
    }
}
