using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.ActionJournal;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests.ActionJournal;

public sealed class CanonicalJsonNumberResourceTests(ITestOutputHelper output)
{
    public static IEnumerable<object[]> FixedVectors()
    {
        foreach (var pair in new (string Raw, string Expected)[]
        {
            ("0", "0"), ("-0", "0"), ("12", "12"), ("-12", "-12"),
            ("1000000000000000000000", "1000000000000000000000"),
            ("1e21", "1e21"), ("1e20", "100000000000000000000"),
            ("1.0e21", "1e21"), ("1000.0e18", "1e21"),
            ("0.0", "0"), ("-0.000e+1000", "0"), ("0e-999", "0"),
            ("1e-6", "0.000001"), ("1e-7", "1e-7"),
            ("1.23e-5", "0.0000123"), ("1.23e-6", "0.00000123"),
            ("123.4500", "123.45"), ("1000.000", "1000"),
            ("0.0012300", "0.00123"), ("-120.0E+00002", "-12000"),
            ("1E-00000", "1"), ("1E+000003", "1000"),
            ("0.1e1000000000000000000", "1e999999999999999999"),
            ("10e999999999999999999", "1e1000000000000000000"),
            ("10e9999999999999999999", "1e10000000000000000000"),
            ("10e-1000000000000000000", "1e-999999999999999999"),
            ("0.1e-9999999999999999999", "1e-10000000000000000000"),
            ("1.234567890123456789012345678901", "1.234567890123456789012345678901"),
            ("9.999999999999999999999999999999e99999999999999999999999", "9.999999999999999999999999999999e99999999999999999999999"),
            ("-0.0100e-1000000000000000000", "-1e-1000000000000000002")
        }) yield return new object[] { pair.Raw, pair.Expected };
    }

    public static IEnumerable<object[]> AllocationCases()
    {
        foreach (var kind in new[] { "integer", "negative-integer", "zero-positive-exponent", "zero-negative-exponent", "positive-carry", "positive-borrow", "negative-carry", "negative-borrow" })
            foreach (var length in new[] { 20_000, 100_000 })
                yield return new object[] { kind, length };
    }

    [Theory]
    [MemberData(nameof(FixedVectors))]
    public void ExactProtocolVectorsPreserveLegacyBytes(string raw, string expected)
    {
        Assert.Equal(expected, LegacyNormalize(raw));
        Assert.Equal(expected, PublicNormalize(raw));
        Assert.Equal(expected, PublicNormalize(expected));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void DifferentialCorpusMatchesRetainedBigIntegerOracle(int seed)
    {
        var random = new Random(seed);
        for (var iteration = 0; iteration < 500; iteration++)
        {
            var sign = random.Next(2) == 0 ? "" : "-";
            var integer = random.Next(5) == 0 ? "0" : Digits(random, random.Next(1, 80), nonzeroFirst: true);
            var fraction = random.Next(3) == 0 ? "" : "." + Digits(random, random.Next(1, 80), nonzeroFirst: false);
            var exponent = random.Next(3) == 0 ? "" : (random.Next(2) == 0 ? "e" : "E")
                + new[] { "", "+", "-" }[random.Next(3)] + new string('0', random.Next(0, 8))
                + (random.Next(2) == 0 ? random.Next(0, 100).ToString(CultureInfo.InvariantCulture) : Digits(random, random.Next(18, 130), nonzeroFirst: true));
            var raw = sign + integer + fraction + exponent;
            var expected = LegacyNormalize(raw);
            Assert.Equal(expected, PublicNormalize(raw));
            Assert.Equal(expected, PublicNormalize(expected));
        }
        output.WriteLine($"NUMBER_DIFFERENTIAL seed={seed} cases=500");
    }

    [Theory]
    [InlineData(64)]
    [InlineData(1024)]
    [InlineData(8192)]
    public void FullCarryBorrowAndLeadingZeroExponentRunsPreservePrecision(int length)
    {
        foreach (var kind in new[] { "positive-carry", "positive-borrow", "negative-carry", "negative-borrow" })
        {
            var raw = LongToken(kind, length);
            Assert.Equal(LegacyNormalize(raw), PublicNormalize(raw));
        }
        foreach (var exponent in new[] { "3", "-3", "+0", "-0", "999999999999999999", "-1000000000000000000" })
        {
            var sign = exponent.StartsWith('-') ? "-" : "+";
            var magnitude = exponent.TrimStart('+', '-');
            var raw = "1.2500e" + sign + new string('0', length) + magnitude;
            Assert.Equal(LegacyNormalize(raw), PublicNormalize(raw));
        }
    }

    [Fact]
    public void InvalidJsonNumberGrammarStillFailsClosed()
    {
        foreach (var raw in new[] { "01", "-01", "+1", ".1", "1.", "1e", "1e+", "NaN", "Infinity", "0x10", "1_000", "--1", "1e1.2" })
            Assert.ThrowsAny<JsonException>(() => PublicNormalize(raw));
    }

    [Fact]
    public void IntegerTokenRepresentationIsNotCollapsedIntoExponentRepresentation()
    {
        const string integer = "1000000000000000000000";
        const string exponent = "1e21";
        Assert.Equal(integer, PublicNormalize(integer));
        Assert.Equal(exponent, PublicNormalize(exponent));
        Assert.NotEqual(PublicNormalize(integer), PublicNormalize(exponent));
    }

    [Fact]
    public void AdjacentArbitraryPrecisionValuesRemainDistinct()
    {
        foreach (var prefix in new[] { "1.00000000000000000000000000000", "1e1000000000000000000000000000", "100000000000000000000000000000" })
            Assert.NotEqual(PublicNormalize(prefix + "1"), PublicNormalize(prefix + "2"));
    }

    [Fact]
    public void RepeatedConcurrentCallsHaveNoSharedNumericState()
    {
        var inputs = new[] { "-0", "1.2300", "1e21", "1e-7", LongToken("positive-carry", 1024), LongToken("negative-borrow", 1024) };
        var expected = inputs.Select(LegacyNormalize).ToArray();
        Parallel.For(0, 64, index => Assert.Equal(expected[index % inputs.Length], PublicNormalize(inputs[index % inputs.Length])));
        for (var index = 0; index < inputs.Length; index++) Assert.Equal(expected[index], PublicNormalize(inputs[index]));
    }

    [Theory]
    [MemberData(nameof(AllocationCases))]
    public void LongNumericTokenAvoidsBinaryBigIntegerRoundTrips(string kind, int length)
    {
        var normalize = typeof(CanonicalJsonV1).GetMethod("CanonicalizeNumber", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<string, string>>();
        var raw = LongToken(kind, length);
        using var document = JsonDocument.Parse(raw); // Validate the same private-method precondition as production.
        Assert.Equal(JsonValueKind.Number, document.RootElement.ValueKind);
        var expected = LegacyNormalize(raw);
        var ceiling = kind.Contains("integer", StringComparison.Ordinal) || kind.StartsWith("zero-", StringComparison.Ordinal)
            ? 4096L : 2L * raw.Length + 4096;
        for (var iteration = 0; iteration < 4; iteration++) Assert.Equal(expected, normalize(raw));
        // Only one synchronous normalization call is measured. Construction, JSON parsing, binding,
        // independent oracle, warm-up and assertions are excluded; this is not a process/RSS cap.
        var before = GC.GetAllocatedBytesForCurrentThread();
        var actual = normalize(raw);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"NUMBER_ALLOCATION kind={kind} digits={length} raw={raw.Length} allocated={allocated} ceiling={ceiling}");
        Assert.Equal(expected, actual);
        Assert.True(allocated <= ceiling, $"Numeric normalization allocated {allocated} bytes; ceiling={ceiling} for {kind}/{length}.");
        GC.KeepAlive(raw);
    }

    internal static string LongToken(string kind, int length) => kind switch
    {
        "integer" => new string('9', length),
        "negative-integer" => "-" + new string('9', length),
        "zero-positive-exponent" => "0e" + new string('9', length),
        "zero-negative-exponent" => "-0.00e-" + new string('9', length),
        "positive-carry" => "10e" + new string('9', length),
        "positive-borrow" => "0.1e1" + new string('0', length - 1),
        "negative-carry" => "0.1e-" + new string('9', length),
        "negative-borrow" => "10e-1" + new string('0', length - 1),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string PublicNormalize(string raw)
    {
        using var document = JsonDocument.Parse(raw);
        return CanonicalJsonV1.Serialize(document.RootElement);
    }

    private static string Digits(Random random, int length, bool nonzeroFirst)
    {
        var value = new char[length];
        for (var index = 0; index < length; index++) value[index] = (char)('0' + random.Next(index == 0 && nonzeroFirst ? 1 : 0, 10));
        return new string(value);
    }

    // Retained verbatim numeric implementation from the pre-change CanonicalJsonV1 source snapshot.
    internal static string LegacyNormalize(string raw)
    {
        if (!raw.ContainsAny('.', 'e', 'E') &&
            BigInteger.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
        {
            return integer.IsZero ? "0" : integer.ToString(CultureInfo.InvariantCulture);
        }

        var negative = raw[0] == '-';
        var unsigned = negative ? raw.AsSpan(1) : raw.AsSpan();
        var exponentIndex = unsigned.IndexOfAny('e', 'E');
        var significand = exponentIndex < 0 ? unsigned : unsigned[..exponentIndex];
        var explicitExponent = exponentIndex < 0
            ? BigInteger.Zero
            : BigInteger.Parse(
                unsigned[(exponentIndex + 1)..],
                NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture);

        var decimalPoint = significand.IndexOf('.');
        var fractionLength = decimalPoint < 0 ? 0 : significand.Length - decimalPoint - 1;
        var digits = decimalPoint < 0
            ? significand.ToString()
            : string.Concat(significand[..decimalPoint], significand[(decimalPoint + 1)..]);
        digits = digits.TrimStart('0');
        if (digits.Length == 0) return "0";

        var trailingZeroCount = digits.Length - digits.TrimEnd('0').Length;
        if (trailingZeroCount > 0) digits = digits[..^trailingZeroCount];

        var exponent = explicitExponent - fractionLength + trailingZeroCount;
        var decimalPosition = exponent + digits.Length;
        var sign = negative ? "-" : string.Empty;

        if (exponent >= BigInteger.Zero && decimalPosition <= 21)
        {
            return string.Concat(sign, digits, new string('0', checked((int)exponent)));
        }

        if (exponent < BigInteger.Zero && decimalPosition > BigInteger.Zero)
        {
            var split = checked((int)decimalPosition);
            return string.Concat(sign, digits.AsSpan(0, split), ".", digits.AsSpan(split));
        }

        if (decimalPosition <= BigInteger.Zero && decimalPosition >= -5)
        {
            return string.Concat(sign, "0.", new string('0', checked((int)-decimalPosition)), digits);
        }

        var scientificExponent = decimalPosition - BigInteger.One;
        var mantissa = digits.Length == 1
            ? digits
            : string.Concat(digits.AsSpan(0, 1), ".", digits.AsSpan(1));
        return string.Concat(
            sign,
            mantissa,
            "e",
            scientificExponent.ToString(CultureInfo.InvariantCulture));
    }


}
