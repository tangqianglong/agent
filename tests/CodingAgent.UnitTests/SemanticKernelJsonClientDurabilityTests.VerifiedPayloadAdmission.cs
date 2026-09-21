using System.Reflection;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Infrastructure.Agents;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed partial class SemanticKernelJsonClientDurabilityTests
{
    private readonly ITestOutputHelper _round451Output;

    public SemanticKernelJsonClientDurabilityTests(ITestOutputHelper output) => _round451Output = output;

    public static IEnumerable<object[]> Round451_CanonicalBoundaries()
    {
        foreach (var kind in new[] { "ascii", "cjk", "nfc", "html", "supplementary" })
            foreach (var offset in new[] { -1, 0, 1 })
                yield return new object[] { kind, offset };
    }

    [Theory]
    [MemberData(nameof(Round451_CanonicalBoundaries))]
    public async Task Round451_VerifiedCache_UsesExactDurableCharacterBoundary(string kind, int offset)
    {
        var (fixture, snapshot, read) = await Round451_CreateReaderAsync();
        var maximum = DurableLlmPayloadLimits.MaximumParsedResponseCharacters;
        var (value, canonical) = Round451_CanonicalPayload(kind, maximum + offset);
        Assert.Equal(maximum + offset, canonical.Length);
        Assert.True(canonical.Length > fixture.Options.MaxResponseCharacters);
        if (kind == "cjk")
            Assert.True(Encoding.UTF8.GetByteCount(canonical) > maximum);
        var input = snapshot with { ParsedResponse = canonical, ParsedResponseHash = Hash(canonical) };

        if (offset > 0)
        {
            var error = Assert.Throws<DurableOperationIntegrityException>(() => read(input, TestOperation.ParserVersion));
            Round451_AssertLimitError(error, input.OperationId);
        }
        else
        {
            Assert.Equal(value, read(input, TestOperation.ParserVersion).Value);
            Assert.Equal(Hash(canonical), input.ParsedResponseHash);
        }

        Assert.Same(snapshot, fixture.Store.Current);
        Round451_AssertNoDurableWrites(fixture);
    }

    [Theory]
    [InlineData("ascii", true)]
    [InlineData("cjk", true)]
    [InlineData("html", true)]
    [InlineData("ascii", false)]
    [InlineData("malformed-json", true)]
    [InlineData("malformed-utf16", false)]
    public async Task Round451_VerifiedCache_RejectsBeforeHashParsingOrProportionalAllocation(
        string kind, bool matchingHash)
    {
        var (fixture, snapshot, read) = await Round451_CreateReaderAsync();
        var length = DurableLlmPayloadLimits.MaximumParsedResponseCharacters + 1;
        // Construction, hashing, delegate binding and JIT warm-up are excluded from this measurement.
        var payload = kind switch
        {
            "malformed-json" => new string('x', length),
            "malformed-utf16" => new string('\uD800', length),
            _ => Round451_CanonicalPayload(kind, length).Canonical
        };
        var input = snapshot with
        {
            ParsedResponse = payload,
            ParsedResponseHash = matchingHash ? Hash(payload) : new string('0', 64)
        };
        Assert.Throws<DurableOperationIntegrityException>(() =>
            read(snapshot with { ParsedResponseHash = new string('0', 64) }, TestOperation.ParserVersion));

        Exception? error = null;
        var before = GC.GetAllocatedBytesForCurrentThread();
        try { _ = read(input, TestOperation.ParserVersion); }
        catch (Exception exception) { error = exception; }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        _round451Output.WriteLine("CACHE451 " + JsonSerializer.Serialize(new
        {
            kind,
            matchingHash,
            payloadCharacters = payload.Length,
            allocated,
            errorType = error?.GetType().FullName,
            errorMessage = error?.Message
        }));

        Round451_AssertLimitError(Assert.IsType<DurableOperationIntegrityException>(error), input.OperationId);
        Assert.InRange(allocated, 0L, 128_000L);
        Assert.Same(snapshot, fixture.Store.Current);
        Round451_AssertNoDurableWrites(fixture);
    }

    [Theory]
    [InlineData("ascii")]
    [InlineData("cjk")]
    [InlineData("html")]
    public async Task Round451_VerifiedCache_OversizedStoreReplyFailsClosedAndReleasesOperationGate(string kind)
    {
        var (initial, snapshot, _) = await Round451_CreateReaderAsync();
        var (_, payload) = Round451_CanonicalPayload(kind, DurableLlmPayloadLimits.MaximumParsedResponseCharacters + 1);
        var oversized = snapshot with { ParsedResponse = payload, ParsedResponseHash = Hash(payload) };
        initial.Store.SnapshotOnReturn = _ => oversized;
        var recovery = CreateFixture(initial.Store, ScriptedChatCompletionService.Returning("unused"), apiKey: string.Empty);

        // A valid hash does not authorize an out-of-contract Verified cache value. Repeat recovery
        // to prove failure cannot strand the logical operation gate or create an authorization.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var error = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => CompleteAsync(recovery));
            Round451_AssertLimitError(error, snapshot.OperationId);
            Assert.Same(snapshot, initial.Store.Current);
            Round451_AssertNoDurableWrites(recovery);
            Assert.Equal(0, recovery.Provider.RouteCalls);
        }

        initial.Store.SnapshotOnReturn = null;
        Assert.Equal("cached", (await CompleteAsync(recovery)).Value);
        Assert.Same(snapshot, initial.Store.Current);
        Assert.Equal(0, recovery.Provider.RouteCalls);
        Round451_AssertNoDurableWrites(recovery);
    }

    [Theory]
    [InlineData(0xd800)]
    [InlineData(0xdc00)]
    public async Task Round451_VerifiedCache_RejectsMalformedUtf16BeforeCollidingHashOrParsing(
        int malformedCodeUnit)
    {
        var (fixture, snapshot, read) = await Round451_CreateReaderAsync();
        var replacement = "{\"Value\":\"\uFFFD\"}";
        var malformed = "{\"Value\":\"" + new string((char)malformedCodeUnit, 1) + "\"}";
        Assert.Equal(Hash(replacement), Hash(malformed));
        var input = snapshot with { ParsedResponse = malformed, ParsedResponseHash = Hash(replacement) };

        var error = Assert.Throws<DurableOperationIntegrityException>(() =>
            read(input, TestOperation.ParserVersion));

        Assert.Contains("malformed UTF-16", error.Message, StringComparison.Ordinal);
        Assert.Same(snapshot, fixture.Store.Current);
        Round451_AssertNoDurableWrites(fixture);
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("invalid-json")]
    [InlineData("noncanonical")]
    [InlineData("null")]
    public async Task Round451_VerifiedCache_InRangeStillRequiresHashAndCanonicalContract(string kind)
    {
        var (fixture, snapshot, read) = await Round451_CreateReaderAsync();
        var payload = kind switch
        {
            "invalid-json" => "not-json",
            "noncanonical" => "{\"value\":\"cached\"} ",
            "null" => "null",
            _ => snapshot.ParsedResponse!
        };
        var input = snapshot with
        {
            ParsedResponse = payload,
            ParsedResponseHash = kind == "hash" ? new string('0', 64) : Hash(payload)
        };

        var error = Assert.Throws<DurableOperationIntegrityException>(() => read(input, TestOperation.ParserVersion));

        Assert.DoesNotContain("exceeds the durable parsed-response limit", error.Message, StringComparison.Ordinal);
        Assert.Same(snapshot, fixture.Store.Current);
        Round451_AssertNoDurableWrites(fixture);
    }

    private static async Task<(Fixture Fixture, LlmOperationSnapshot Snapshot,
        Func<LlmOperationSnapshot, string, TestReply> Read)> Round451_CreateReaderAsync()
    {
        var store = new InMemoryLlmOperationStore
        {
            SeedFactory = (lease, definition) => VerifiedSnapshot(lease, definition, "cached")
        };
        var fixture = CreateFixture(store, ScriptedChatCompletionService.Returning("unused"));
        Assert.Equal("cached", (await CompleteAsync(fixture)).Value);
        var snapshot = store.Current;
        // This isolates the consumer allocation boundary from the SQL/fake store's own checks.
        // The public recovery test above independently exercises the normal call path.
        var method = typeof(SemanticKernelJsonClient).GetMethod("ReadVerifiedResponse", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var read = method.MakeGenericMethod(typeof(TestReply))
            .CreateDelegate<Func<LlmOperationSnapshot, string, TestReply>>(fixture.Client);
        Assert.Equal("cached", read(snapshot, TestOperation.ParserVersion).Value);
        return (fixture, snapshot, read);
    }

    private static (string Value, string Canonical) Round451_CanonicalPayload(string kind, int targetLength)
    {
        var token = kind switch
        {
            "ascii" => "a",
            "cjk" => "界",
            "nfc" => "é",
            "html" => "<",
            "supplementary" => "😀",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var overhead = CanonicalJsonV1.Serialize(new TestReply(string.Empty)).Length;
        var tokenCharacters = CanonicalJsonV1.Serialize(new TestReply(token)).Length - overhead;
        var repeats = (targetLength - overhead) / tokenCharacters;
        var remainder = (targetLength - overhead) % tokenCharacters;
        var builder = new StringBuilder(repeats * token.Length + remainder);
        for (var index = 0; index < repeats; index++) builder.Append(token);
        builder.Append('a', remainder);
        var value = builder.ToString();
        var canonical = CanonicalJsonV1.Serialize(new TestReply(value));
        Assert.Equal(targetLength, canonical.Length);
        return (value, canonical);
    }

    private static void Round451_AssertLimitError(DurableOperationIntegrityException error, Guid operationId)
    {
        Assert.Equal($"Verified durable LLM operation {operationId} exceeds the durable parsed-response limit of " +
            $"{DurableLlmPayloadLimits.MaximumParsedResponseCharacters} characters.", error.Message);
        Assert.Null(error.InnerException);
    }

    private static void Round451_AssertNoDurableWrites(Fixture fixture)
    {
        Assert.Equal(0, fixture.Provider.PinnedCalls);
        Assert.Equal(0, fixture.Chat.CallCount);
        Assert.Equal(0, fixture.Store.AuthorizeCalls);
        Assert.Equal(0, fixture.Store.RecordRawResponseCalls);
        Assert.Equal(0, fixture.Store.VerifyCalls);
        Assert.Equal(0, fixture.Store.RecordRejectedCalls);
        Assert.Equal(0, fixture.Store.RecordDefinitiveFailureCalls);
        Assert.Equal(0, fixture.Store.RecordDefinitiveFailureWithUsageCalls);
        Assert.Equal(0, fixture.Store.RecordIndeterminateCalls);
        Assert.Equal(0, fixture.Store.MarkManualRecoveryCalls);
    }
}
