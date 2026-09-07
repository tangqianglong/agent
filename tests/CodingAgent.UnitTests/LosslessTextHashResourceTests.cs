using System.Text;
using CodingAgent.Infrastructure.Projects;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class LosslessTextHashResourceTests(ITestOutputHelper output)
{
    private static readonly string[] Encodings = ["utf8", "utf8bom", "utf16le", "utf16be", "utf32le", "utf32be"];
    private const long HashAllocationCeiling = 8192;

    public static IEnumerable<object[]> EncodingCases() => Encodings.Select(id => new object[] { id });
    public static IEnumerable<object[]> Boundaries()
    {
        foreach (var id in Encodings)
            foreach (var length in new[] { 0, 1, 1023, 1024, 1025, 2047, 2048, 2049, 4095 })
                yield return new object[] { id, length };
    }
    public static IEnumerable<object[]> MalformedBytes()
    {
        foreach (var id in Encodings)
            foreach (var length in new[] { 0, 1023, 2047 }) yield return new object[] { id, length };
    }
    public static IEnumerable<object[]> Resources()
    {
        foreach (var length in new[] { 100_000, 300_000 })
            foreach (var kind in new[] { "ascii", "cjk", "supplementary" })
            {
                yield return new object[] { "string", "none", kind, length };
                foreach (var id in Encodings) yield return new object[] { "bytes", id, kind, length };
                if (kind == "supplementary")
                    foreach (var id in Encodings) yield return new object[] { "try-bytes", id, kind, length };
            }
    }

    [Fact]
    public void FixedVectorsKeepUppercaseSha256AndUnnormalizedStringIdentity()
    {
        Assert.Equal("E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855", TextContentHasher.Compute(string.Empty));
        Assert.Equal("BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD", TextContentHasher.Compute("abc"));
        var values = new[] { "a\r\nb", "a\nb", "a\rb", "e\u0301", "é", "\uFEFFabc", "abc", "\0abc" };
        Assert.Equal(values.Length, values.Select(TextContentHasher.Compute).Distinct(StringComparer.Ordinal).Count());
        foreach (var value in values) CheckString(value);
    }

    [Theory, MemberData(nameof(EncodingCases))]
    public void EncodedIdentityRemovesExactlyOneBomAndPreservesLongerBomPriority(string id)
    {
        var encoding = EncodingFor(id);
        foreach (var text in new[] { "", "abc", "界😀\r\nCafe\u0301\0", "\uFEFFabc", "\uFEFF\uFEFFabc" })
            CheckBytes(Encode(id, text));
        var body = encoding.GetBytes("abc");
        var once = encoding.GetPreamble().Concat(body).ToArray();
        Assert.Equal(Round455TextHashOracle.Compute("abc"), TextContentHasher.Compute(once));
        if (encoding.GetPreamble().Length != 0)
        {
            var twice = encoding.GetPreamble().Concat(once).ToArray();
            Assert.Equal(Round455TextHashOracle.Compute("\uFEFFabc"), TextContentHasher.Compute(twice));
            Assert.NotEqual(TextContentHasher.Compute(once), TextContentHasher.Compute(twice));
        }
    }

    [Theory, MemberData(nameof(Boundaries))]
    public void SurrogateAndDecoderChunkBoundariesPreserveExactIdentity(string id, int length)
    {
        foreach (var suffix in new[] { "😀", "\U0010FFFF界", "\uFEFF\r\n\0Cafe\u0301" })
        {
            var text = new string('a', length) + suffix + new string('界', 1025);
            CheckString(text);
            CheckBytes(Encode(id, text));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(1022)]
    [InlineData(1023)]
    [InlineData(1024)]
    [InlineData(2047)]
    [InlineData(2048)]
    [InlineData(4095)]
    public void MalformedStringsFailClosedWithoutPayloadOrInnerException(int length)
    {
        foreach (var invalid in new[] { "\uD800", "\uDC00", "\uD800x", "\uDC00\uD800" })
        {
            var value = new string('x', length) + "secret-marker" + invalid;
            CompareError(() => Round455TextHashOracle.Compute(value), () => TextContentHasher.Compute(value), invalidUnicode: true);
            var boundaryValue = new string('x', length) + invalid;
            CompareError(() => Round455TextHashOracle.Compute(boundaryValue), () => TextContentHasher.Compute(boundaryValue), invalidUnicode: true);
        }
    }

    [Theory, MemberData(nameof(MalformedBytes))]
    public void MalformedEncodedTailCannotReturnAPrefixDigest(string id, int length)
    {
        var prefix = Encode(id, new string('x', length) + "secret-marker");
        var bytes = prefix.Concat(InvalidToken(id)).Concat(EncodingFor(id).GetBytes("z")).ToArray();
        CompareError(() => Round455TextHashOracle.Compute(bytes), () => TextContentHasher.Compute(bytes), invalidUnicode: true);
        Assert.False(TextContentHasher.TryCompute(bytes, out var hash));
        Assert.Null(hash);
        Assert.Equal(Round455TextHashOracle.Compute("valid😀"), TextContentHasher.Compute(Encode(id, "valid😀")));
    }

    [Theory, MemberData(nameof(EncodingCases))]
    public void TruncatedFinalSequencesMatchTheOriginalStrictDecoder(string id)
    {
        var bytes = Encode(id, new string('界', 2050) + "😀z");
        for (var removed = 0; removed <= 10; removed++) CheckBytes(bytes[..^removed]);
        var preamble = EncodingFor(id).GetPreamble();
        for (var count = 0; count <= preamble.Length; count++) CheckBytes(preamble[..count]);
    }

    [Fact]
    public void NullInputsRetainExactExceptionContracts()
    {
        CompareError(() => Round455TextHashOracle.Compute((string)null!), () => TextContentHasher.Compute((string)null!));
        CompareError(() => Round455TextHashOracle.Compute((byte[])null!), () => TextContentHasher.Compute((byte[])null!));
        CompareError(() => Round455TextHashOracle.TryCompute(null!, out _), () => TextContentHasher.TryCompute(null!, out _));
    }

    [Fact]
    public void EveryBmpCodeUnitAndSupplementaryPlaneIsChecked()
    {
        for (var block = 0; block < 256; block++)
        {
            var text = new string(Enumerable.Range(block * 256, 256).Where(i => !char.IsSurrogate((char)i)).Select(i => (char)i).ToArray());
            CheckString(text);
            foreach (var id in Encodings) CheckBytes(Encode(id, text));
        }
        for (var plane = 1; plane <= 16; plane++)
        {
            var text = char.ConvertFromUtf32(plane << 16) + char.ConvertFromUtf32((plane << 16) + 65535);
            CheckString(text);
            foreach (var id in Encodings) CheckBytes(Encode(id, text));
        }
    }

    [Fact]
    public void CallsRemainIsolatedAcrossConcurrentSuccessAndFailure()
    {
        Parallel.For(0, 64, i =>
        {
            var id = Encodings[i % Encodings.Length];
            var value = new string('a', i * 37) + "😀界";
            CheckString(value);
            CheckBytes(Encode(id, value));
            Assert.False(TextContentHasher.TryCompute(Encode(id, "prefix").Concat(InvalidToken(id)).ToArray(), out var bad));
            Assert.Null(bad);
            CheckBytes(Encode(id, value));
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void DeterministicEncodingCorpusMatchesFullRetainedOracle(int seed)
    {
        var random = new Random(seed);
        var tokens = new[] { "a", "界", "😀", "\U0010FFFF", "\uFEFF", "e\u0301", "\r\n", "\0", "\t" };
        for (var iteration = 0; iteration < 200; iteration++)
        {
            var text = string.Concat(Enumerable.Range(0, random.Next(0, 250)).Select(_ => tokens[random.Next(tokens.Length)]));
            CheckString(text);
            var bytes = Encode(Encodings[random.Next(Encodings.Length)], text);
            if (bytes.Length != 0 && iteration % 3 == 0) bytes = bytes[..random.Next(bytes.Length)];
            if (bytes.Length != 0 && iteration % 5 == 0) bytes[random.Next(bytes.Length)] ^= 0x80;
            CheckBytes(bytes);
        }
        output.WriteLine($"TEXT455_DIFFERENTIAL seed={seed} cases=200");
    }

    [Theory, MemberData(nameof(Resources))]
    public void HashingUsesBoundedAllocationForExistingInputs(string api, string encodingId, string kind, int length)
    {
        var value = kind switch
        {
            "ascii" => new string('a', length),
            "cjk" => new string('界', length),
            "supplementary" => string.Concat(Enumerable.Repeat("😀", length)),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var bytes = api == "string" ? null : Encode(encodingId, value);
        var expected = api == "string" ? Round455TextHashOracle.Compute(value) : Round455TextHashOracle.Compute(bytes!);
        for (var warm = 0; warm < 4; warm++)
        {
            _ = api == "string" ? Round455TextHashOracle.Compute(value) : Round455TextHashOracle.Compute(bytes!);
            Assert.True(Hash(api, value, bytes, out var actual));
            Assert.Equal(expected, actual);
        }
        var before = GC.GetAllocatedBytesForCurrentThread();
        var legacy = api == "string" ? Round455TextHashOracle.Compute(value) : Round455TextHashOracle.Compute(bytes!);
        var legacyAllocated = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        var success = Hash(api, value, bytes, out var hash);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"TEXT455_ALLOCATION api={api} encoding={encodingId} kind={kind} length={length} legacy={legacyAllocated} allocated={allocated} ceiling={HashAllocationCeiling}");
        Assert.True(success);
        Assert.Equal(expected, hash);
        Assert.True(allocated <= HashAllocationCeiling, $"Hashing existing {api}/{encodingId}/{kind} input allocated {allocated}, above {HashAllocationCeiling} bytes.");
        GC.KeepAlive(legacy);
        GC.KeepAlive(value);
        GC.KeepAlive(bytes);
    }

    private static bool Hash(string api, string value, byte[]? bytes, out string? hash)
    {
        if (api == "try-bytes") return TextContentHasher.TryCompute(bytes!, out hash);
        hash = api == "string" ? TextContentHasher.Compute(value) : TextContentHasher.Compute(bytes!);
        return true;
    }

    private static void CheckString(string value) => Assert.Equal(Round455TextHashOracle.Compute(value), TextContentHasher.Compute(value));

    private static void CheckBytes(byte[] bytes)
    {
        var error = Record.Exception(() => Round455TextHashOracle.Compute(bytes));
        if (error is not null)
        {
            CompareError(() => Round455TextHashOracle.Compute(bytes), () => TextContentHasher.Compute(bytes), invalidUnicode: true);
            Assert.False(TextContentHasher.TryCompute(bytes, out var bad));
            Assert.Null(bad);
        }
        else
        {
            var expected = Round455TextHashOracle.Compute(bytes);
            Assert.Equal(expected, TextContentHasher.Compute(bytes));
            Assert.True(TextContentHasher.TryCompute(bytes, out var actual));
            Assert.Equal(expected, actual);
        }
    }

    private static void CompareError(Action legacy, Action current, bool invalidUnicode = false)
    {
        var expected = Record.Exception(legacy);
        var actual = Record.Exception(current);
        Assert.NotNull(expected);
        Assert.NotNull(actual);
        Assert.Equal(expected.GetType(), actual.GetType());
        Assert.Equal(expected.Message, actual.Message);
        Assert.Null(actual.InnerException);
        if (invalidUnicode)
        {
            Assert.IsType<InvalidDataException>(actual);
            Assert.Equal("Text content is not valid Unicode for its encoding.", actual.Message);
            Assert.DoesNotContain("secret-marker", actual.ToString(), StringComparison.Ordinal);
        }
    }

    private static byte[] Encode(string id, string value)
    {
        var encoding = EncodingFor(id);
        return encoding.GetPreamble().Concat(encoding.GetBytes(value)).ToArray();
    }

    private static Encoding EncodingFor(string id) => id switch
    {
        "utf8" => new UTF8Encoding(false, true),
        "utf8bom" => new UTF8Encoding(true, true),
        "utf16le" => new UnicodeEncoding(false, true, true),
        "utf16be" => new UnicodeEncoding(true, true, true),
        "utf32le" => new UTF32Encoding(false, true, true),
        "utf32be" => new UTF32Encoding(true, true, true),
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    private static byte[] InvalidToken(string id) => id switch
    {
        "utf8" or "utf8bom" => [0xc0, 0xaf],
        "utf16le" => [0x00, 0xd8],
        "utf16be" => [0xd8, 0x00],
        "utf32le" => [0x00, 0x00, 0x11, 0x00],
        "utf32be" => [0x00, 0x11, 0x00, 0x00],
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };
}
