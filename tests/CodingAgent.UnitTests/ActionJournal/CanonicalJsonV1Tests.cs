using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.UnitTests.ActionJournal;

public sealed class CanonicalJsonV1Tests
{
    [Fact]
    public void Serialize_SortsObjectsAndDictionariesByNormalizedOrdinalName()
    {
        var value = new
        {
            Zeta = "line-1\r\nCafe\u0301",
            Alpha = new Dictionary<string, int>
            {
                ["b"] = 2,
                ["a"] = 1
            }
        };

        var result = CanonicalJsonV1.Serialize(value);

        Assert.Equal("{\"alpha\":{\"a\":1,\"b\":2},\"zeta\":\"line-1\\nCafé\"}", result);
        Assert.DoesNotContain('\r', result);
        Assert.DoesNotContain('\uFEFF', result);
    }

    [Fact]
    public void Serialize_PreservesArrayOrderAndIncludesNullValues()
    {
        var value = new
        {
            Optional = (string?)null,
            Items = new object?[] { 3, null, 1 }
        };

        var result = CanonicalJsonV1.Serialize(value);

        Assert.Equal("{\"items\":[3,null,1],\"optional\":null}", result);
    }

    [Fact]
    public void Serialize_UsesFixedEnumLowerGuidAndUtcDateTimeOffsetProtocols()
    {
        var value = new
        {
            State = JournalProtocolState.Ready,
            Id = Guid.Parse("A0B1C2D3-E4F5-4678-9123-ABCDEF012345"),
            At = new DateTimeOffset(2026, 8, 17, 15, 4, 5, 123, TimeSpan.FromHours(8))
                .AddTicks(4567)
        };

        var result = CanonicalJsonV1.Serialize(value);

        Assert.Equal(
            "{\"at\":\"2026-08-17T07:04:05.1234567Z\",\"id\":\"a0b1c2d3-e4f5-4678-9123-abcdef012345\",\"state\":\"ready-v1\"}",
            result);
    }

    [Fact]
    public void Serialize_NormalizesEquivalentJsonNumbers()
    {
        using var document = JsonDocument.Parse("""{"b":1.2300,"a":1e-3,"c":-0.0,"d":123456789012345678901234567890}""");

        var result = CanonicalJsonV1.Serialize(document.RootElement);

        Assert.Equal("{\"a\":0.001,\"b\":1.23,\"c\":0,\"d\":123456789012345678901234567890}", result);
    }

    [Fact]
    public void Serialize_PreservesArbitraryPrecisionWithoutNumericCollisions()
    {
        using var first = JsonDocument.Parse("""{"value":1.000000000000000000000000000001,"tiny":1e-100000}""");
        using var second = JsonDocument.Parse("""{"value":1.000000000000000000000000000002,"tiny":1e-100000}""");

        var firstResult = CanonicalJsonV1.Serialize(first.RootElement);
        var secondResult = CanonicalJsonV1.Serialize(second.RootElement);

        Assert.Equal("{\"tiny\":1e-100000,\"value\":1.000000000000000000000000000001}", firstResult);
        Assert.Equal("{\"tiny\":1e-100000,\"value\":1.000000000000000000000000000002}", secondResult);
        Assert.NotEqual(firstResult, secondResult);
    }
    [Fact]
    public void Serialize_RejectsDuplicatePropertyNamesAfterUnicodeNormalization()
    {
        using var document = JsonDocument.Parse("""{"é":1,"e\u0301":2}""");

        var error = Assert.Throws<JsonException>(() => CanonicalJsonV1.Serialize(document.RootElement));

        Assert.Contains("duplicate property", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Serialize_RejectsDateTimeAndUndeclaredEnumValues()
    {
        Assert.Throws<NotSupportedException>(() =>
            CanonicalJsonV1.Serialize(new { At = new DateTime(2026, 8, 17, 0, 0, 0, DateTimeKind.Utc) }));
        Assert.Throws<JsonException>(() =>
            CanonicalJsonV1.Serialize(new { State = (JournalProtocolState)99 }));
    }

    [Fact]
    public void NormalizeRelativePath_IsPortableAndRequiresExplicitCaseSemantics()
    {
        Assert.Equal(
            "src/agent/file.cs",
            CanonicalJsonV1.NormalizeRelativePath(
                @".\Src//Agent/./File.cs",
                CanonicalPathComparison.OrdinalIgnoreCase));
        Assert.Equal(
            "Src/Agent/File.cs",
            CanonicalJsonV1.NormalizeRelativePath(
                @".\Src//Agent/./File.cs",
                CanonicalPathComparison.Ordinal));
        Assert.Equal(".", CanonicalJsonV1.NormalizeRelativePath("./", CanonicalPathComparison.Ordinal));

        Assert.Throws<ArgumentException>(() =>
            CanonicalJsonV1.NormalizeRelativePath("../secret", CanonicalPathComparison.Ordinal));
        Assert.Throws<ArgumentException>(() =>
            CanonicalJsonV1.NormalizeRelativePath("C:\\temp\\file", CanonicalPathComparison.OrdinalIgnoreCase));
        Assert.Throws<ArgumentException>(() =>
            CanonicalJsonV1.NormalizeRelativePath("/var/tmp/file", CanonicalPathComparison.Ordinal));
    }

    private enum JournalProtocolState
    {
        [JsonStringEnumMemberName("ready-v1")]
        Ready = 1,

        [JsonStringEnumMemberName("verified-v1")]
        Verified = 2
    }
}

