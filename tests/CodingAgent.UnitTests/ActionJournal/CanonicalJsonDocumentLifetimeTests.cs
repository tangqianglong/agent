using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Application.ActionJournal;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests.ActionJournal;

// Isolate only these new allocation measurements; existing parallel tests and ceilings are unchanged.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CanonicalInputDocumentCollection
{
    public const string Name = "Canonical input document allocation";
}

[Collection(CanonicalInputDocumentCollection.Name)]
public sealed class CanonicalJsonDocumentLifetimeTests(ITestOutputHelper output)
{
    public static IEnumerable<object[]> ResourceCases()
    {
        foreach (var kind in new[] { "ascii", "cjk", "html", "supplementary" })
            foreach (var length in new[] { 100_000, 300_000 })
                yield return [kind, length];
    }

    [Theory]
    [MemberData(nameof(ResourceCases))]
    public void RejectedInputAvoidsOwnedDomClone(string kind, int length)
    {
        var value = Payload(kind, length);
        var expected = Round454CanonicalJsonOracle.Serialize(value);
        for (var i = 0; i < 4; i++)
            Assert.False(CanonicalJsonV1.TrySerializeWithinCharacterLimit(value, 1, out _, out _));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var admitted = CanonicalJsonV1.TrySerializeWithinCharacterLimit(value, 1, out var canonical, out var count);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        // Warm synchronous managed-allocation guard: decoded UTF16 plus fixed overhead, not a cold-pool/RSS cap.
        var ceiling = 2L * value.Length + 65_536;
        output.WriteLine($"CANONICAL499_INPUT kind={kind} length={length} allocated={allocated} ceiling={ceiling}");
        Assert.False(admitted);
        Assert.Null(canonical);
        Assert.Equal((long)expected.Length, count);
        Assert.True(allocated <= ceiling, $"Canonical input allocated {allocated}; ceiling={ceiling}; kind={kind}/{length}.");
        GC.KeepAlive(value);
    }

    [Theory]
    [InlineData("bytes")]
    [InlineData("bounded")]
    public void CompletedInputDocumentIsLexicallyDisposedWithoutClone(string entry)
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("src", "CodingAgent.Application", "ActionJournal", "CanonicalJsonV1.cs"));
        var start = source.IndexOf(entry == "bytes" ? "public static byte[] SerializeToUtf8Bytes<T>" : "public static bool TrySerializeWithinCharacterLimit<T>", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = source.IndexOf("\n    }", start, StringComparison.Ordinal);
        Assert.True(end > start);
        var body = source[start..end];
        Assert.Contains("using var document = JsonSerializer.SerializeToDocument(value, SerializerOptions);", body, StringComparison.Ordinal);
        Assert.Contains("document.RootElement", body, StringComparison.Ordinal);
        Assert.DoesNotContain("SerializeToElement", body, StringComparison.Ordinal);
        Assert.DoesNotContain(".Clone()", body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("bytes")]
    [InlineData("string")]
    [InlineData("bounded")]
    public void ReturnedOutputRemainsIndependentOfSubsequentDocumentReuse(string entry)
    {
        var value = new Dictionary<string, object?> { ["e\u0301"] = new object?[] { "Cafe\u0301\r\n界😀", 1.2300m, null, false } };
        var expected = Round454CanonicalJsonOracle.Serialize(value);
        byte[]? bytes = null;
        string? text = null;
        if (entry == "bytes") bytes = CanonicalJsonV1.SerializeToUtf8Bytes(value);
        else if (entry == "string") text = CanonicalJsonV1.Serialize(value);
        else
        {
            Assert.True(CanonicalJsonV1.TrySerializeWithinCharacterLimit(value, expected.Length, out text, out var count));
            Assert.Equal(expected.Length, count);
        }
        Parallel.For(0, 64, i =>
        {
            var other = new { secret = new string((char)('a' + i % 26), 20_000), index = i };
            Assert.False(CanonicalJsonV1.TrySerializeWithinCharacterLimit(other, 1, out _, out _));
            Assert.NotEmpty(CanonicalJsonV1.Serialize(other));
        });
        Assert.Equal(expected, bytes is not null ? Encoding.UTF8.GetString(bytes) : text);
        if (bytes is not null) Assert.Equal(Encoding.UTF8.GetBytes(expected), bytes);
    }

    [Theory]
    [InlineData("bytes")]
    [InlineData("string")]
    [InlineData("bounded")]
    [InlineData("reject")]
    public void DtoGetterIsInvokedOnceAndCountAndBytesStayExact(string entry)
    {
        var expected = Round454CanonicalJsonOracle.Serialize(new GetterProbe());
        var probe = new GetterProbe();
        if (entry == "bytes") Assert.Equal(Encoding.UTF8.GetBytes(expected), CanonicalJsonV1.SerializeToUtf8Bytes(probe));
        else if (entry == "string") Assert.Equal(expected, CanonicalJsonV1.Serialize(probe));
        else
        {
            var accept = entry == "bounded";
            Assert.Equal(accept, CanonicalJsonV1.TrySerializeWithinCharacterLimit(probe, accept ? expected.Length : 0, out var text, out var count));
            Assert.Equal((long)expected.Length, count);
            Assert.Equal(accept ? expected : null, text);
        }
        Assert.Equal(1, probe.Calls);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("date")]
    [InlineData("cycle")]
    [InlineData("converter")]
    [InlineData("getter")]
    public void FailureTypeAndMessageStayExactAcrossEveryEntryPoint(string kind)
    {
        static object Create(string kind) => kind switch
        {
            "duplicate" => new Dictionary<string, object> { ["é"] = 1, ["e\u0301"] = 2 },
            "date" => new { value = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc) },
            "cycle" => new CycleProbe(),
            "converter" => new ConverterProbe(),
            "getter" => new ThrowingGetterProbe(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var expected = Record.Exception(() => Round454CanonicalJsonOracle.Serialize(Create(kind)));
        Assert.NotNull(expected);
        foreach (var action in new Action[]
        {
            () => CanonicalJsonV1.Serialize(Create(kind)),
            () => CanonicalJsonV1.SerializeToUtf8Bytes(Create(kind)),
            () => CanonicalJsonV1.TrySerializeWithinCharacterLimit(Create(kind), 0, out _, out _),
            () => CanonicalJsonV1.TrySerializeWithinCharacterLimit(Create(kind), int.MaxValue, out _, out _)
        })
        {
            var actual = Record.Exception(action);
            Assert.NotNull(actual);
            Assert.Equal(expected.GetType(), actual.GetType());
            Assert.Equal(expected.Message, actual.Message);
        }
        // A failed call must not poison the next successful canonicalization.
        Assert.Equal("{\"ok\":true}", CanonicalJsonV1.Serialize(new { ok = true }));
    }

    [Fact]
    public void CallerOwnedJsonDocumentIsNeverDisposedOrMutated()
    {
        using var original = JsonDocument.Parse("{\"z\":\"Cafe\\u0301\",\"a\":[1.2300,0e999,1e-7]}");
        var raw = original.RootElement.GetRawText();
        var expected = Round454CanonicalJsonOracle.Serialize(original.RootElement);
        Assert.Equal(expected, CanonicalJsonV1.Serialize(original.RootElement));
        Assert.Equal(Encoding.UTF8.GetBytes(expected), CanonicalJsonV1.SerializeToUtf8Bytes(original.RootElement));
        Assert.True(CanonicalJsonV1.TrySerializeWithinCharacterLimit(original.RootElement, expected.Length, out var text, out var count));
        Assert.Equal(expected, text);
        Assert.Equal((long)expected.Length, count);
        Assert.False(CanonicalJsonV1.TrySerializeWithinCharacterLimit(original.RootElement, 0, out _, out _));
        Assert.Equal(raw, original.RootElement.GetRawText());
    }

    private static string Payload(string kind, int length) => kind switch
    {
        "ascii" => new string('a', length),
        "cjk" => new string('界', length),
        "html" => new string('<', length),
        "supplementary" => string.Concat(Enumerable.Repeat("😀", length)),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private sealed class GetterProbe
    {
        [JsonIgnore] public int Calls { get; private set; }
        public string Value { get { Calls++; return "Cafe\u0301\r\n界😀"; } }
    }

    private sealed class CycleProbe { public CycleProbe Self => this; }
    private sealed class ThrowingGetterProbe { public string Value => throw new InvalidOperationException("fixture getter failure"); }
    [JsonConverter(typeof(ProbeConverter))]
    private sealed class ConverterProbe;
    private sealed class ProbeConverter : JsonConverter<ConverterProbe>
    {
        public override ConverterProbe? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();
        public override void Write(Utf8JsonWriter writer, ConverterProbe value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteString("private", new string('x', 16_384));
            throw new InvalidOperationException("fixture converter failure");
        }
    }
}
