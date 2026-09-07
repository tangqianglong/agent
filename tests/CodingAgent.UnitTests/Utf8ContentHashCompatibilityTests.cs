using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Agents;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class Utf8ContentHashCompatibilityTests(ITestOutputHelper output)
{
    public static IEnumerable<object[]> EntryPoints()
    {
        foreach (var entry in new[] { "llm", "step", "completion" })
            yield return new object[] { entry };
    }

    public static IEnumerable<object[]> AllocationCases()
    {
        foreach (var entry in new[] { "llm", "step", "completion" })
            foreach (var kind in new[] { "ascii", "cjk", "supplementary", "malformed" })
                foreach (var length in new[] { 100_000, 2_000_000 })
                    yield return new object[] { entry, kind, length };
    }

    [Theory]
    [MemberData(nameof(EntryPoints))]
    public void KnownVectorsAndByteSemantics(string entry)
    {
        var hash = Bind(entry);
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", hash(""));
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", hash("abc"));
        foreach (var value in new[] { "\0", "a\0b", "\uFEFFabc", "\uD800", "\uDC00", "\uD800\uDC00", "\uFFFF", "\r\n" })
            Assert.Equal(Reference(value), hash(value));
        Assert.Equal(hash("\uFFFD"), hash("\uD800"));
        Assert.Equal(hash("\uFFFD"), hash("\uDC00"));
    }

    [Theory]
    [MemberData(nameof(EntryPoints))]
    public void EveryUtf16CodeUnitMatchesOriginalEncoding(string entry)
    {
        var hash = Bind(entry);
        var units = Enumerable.Range(0, 65_536).Select(value => (char)value).ToArray();
        foreach (var value in new[] { new string(units), new string(units.Reverse().ToArray()), "x" + new string(units) + "\uD800" })
            Assert.Equal(Reference(value), hash(value));
    }

    [Theory]
    [MemberData(nameof(EntryPoints))]
    public void ChunkSplitSurrogatesAndMalformedSequencesMatchOriginal(string entry)
    {
        var hash = Bind(entry);
        foreach (var prefixLength in new[] { 0, 1022, 1023, 1024, 1025, 2046, 2047, 2048, 3071, 4095 })
            foreach (var sequence in new[] { "\uD800\uDC00", "\uDBFF\uDFFF", "\uD800", "\uDC00", "\uD800\uD800", "\uDC00\uD800", "\uD800x", "\uD800\uD800\uDC00", "\uDC00\uDC00", "\uD800\uDC00\uD800" })
                foreach (var suffix in new[] { "", "x", new string('\u4E2D', 1025) })
                {
                    var value = new string('a', prefixLength) + sequence + suffix;
                    Assert.Equal(Reference(value), hash(value));
                }
    }

    [Theory]
    [MemberData(nameof(EntryPoints))]
    public void DoesNotNormalizeTextNewlinesOrAddBom(string entry)
    {
        var hash = Bind(entry);
        foreach (var pair in new[] { ("\u00E9", "e\u0301"), ("a\r\nb", "a\nb"), ("abc", "\uFEFFabc"), ("abc", "ABC"), ("abc", "abc\0") })
        {
            Assert.Equal(Reference(pair.Item1), hash(pair.Item1));
            Assert.Equal(Reference(pair.Item2), hash(pair.Item2));
            Assert.NotEqual(hash(pair.Item1), hash(pair.Item2));
        }
    }

    [Theory]
    [MemberData(nameof(EntryPoints))]
    public void NullRejectedAndPublicParameterNamesPreserved(string entry)
    {
        var hash = Bind(entry);
        var error = Assert.Throws<ArgumentNullException>(() => hash(null!));
        if (entry == "step") Assert.Equal("value", error.ParamName);
        if (entry == "completion") Assert.Equal("payload", error.ParamName);
    }

    [Theory]
    [MemberData(nameof(EntryPoints))]
    public void RepeatedAndConcurrentCallsDoNotShareEncodingOrHashState(string entry)
    {
        var hash = Bind(entry);
        var inputs = new[] { "", new string('a', 1023) + "\uD800", "\uDC00" + new string('\u4E2D', 2048), MakePayload("supplementary", 32_768), MakePayload("malformed", 4097) };
        var expected = inputs.Select(Reference).ToArray();
        Parallel.For(0, 64, iteration =>
        {
            for (var index = 0; index < inputs.Length; index++)
            {
                var selected = (iteration + index) % inputs.Length;
                Assert.Equal(expected[selected], hash(inputs[selected]));
            }
        });
        foreach (var value in inputs) Assert.Equal(Reference(value), hash(value));
    }

    [Theory]
    [MemberData(nameof(EntryPoints))]
    public void SmallAndChunkBoundaryParity(string entry)
    {
        var hash = Bind(entry);
        foreach (var length in new[] { 0, 1, 2, 1023, 1024, 1025, 2047, 2048, 2049, 4096 })
            foreach (var kind in new[] { "ascii", "cjk", "supplementary", "malformed" })
            {
                var value = MakePayload(kind, length);
                Assert.Equal(Reference(value), hash(value));
            }
    }

    [Theory]
    [MemberData(nameof(AllocationCases))]
    public void LargePayloadHashUsesBoundedManagedAllocation(string entry, string kind, int length)
    {
        // Only the synchronous hash call is measured: binding, payload/reference construction,
        // warm-up, assertions and test logging are excluded. This is not a process/RSS budget.
        var hash = Bind(entry);
        var value = MakePayload(kind, length);
        var expected = Reference(value);
        for (var iteration = 0; iteration < 8; iteration++) Assert.Equal(expected, hash(value));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var actual = hash(value);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"HASH_ALLOCATION entry={entry} kind={kind} utf16={length} allocated={allocated} ceiling=32768");
        Assert.Equal(expected, actual);
        Assert.True(allocated <= 32_768, $"Hash-local managed allocation {allocated} exceeds 32768 bytes for {entry}/{kind}/{length}.");
        GC.KeepAlive(value);
    }

    private static Func<string, string> Bind(string entry) => entry switch
    {
        "step" => DeveloperSessionStepPayloadLimits.ComputeSha256,
        "completion" => DeveloperSessionCompletionArtifactProtocol.ComputeSha256,
        "llm" => typeof(SemanticKernelJsonClient).GetMethod("ComputeHash", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<string, string>>(),
        _ => throw new ArgumentOutOfRangeException(nameof(entry))
    };

    private static string Reference(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string MakePayload(string kind, int length) => kind switch
    {
        "ascii" => new string('a', length),
        "cjk" => new string('\u4E2D', length),
        "malformed" => new string('\uD800', length),
        "supplementary" => string.Create(length, 0, static (span, _) =>
        {
            for (var index = 0; index < span.Length; index++)
                span[index] = index % 2 == 0 ? '\uD83D' : '\uDE00';
        }),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
