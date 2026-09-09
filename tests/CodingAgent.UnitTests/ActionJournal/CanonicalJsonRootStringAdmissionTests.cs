using System.Buffers;
using System.Diagnostics.Tracing;
using System.Text;
using CodingAgent.Application.ActionJournal;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests.ActionJournal;

public sealed class CanonicalJsonRootStringAdmissionTests(ITestOutputHelper output)
{
    public static IEnumerable<object[]> ResourceCases()
    {
        foreach (var kind in new[] { "ascii", "cjk", "html", "supplementary", "nfc", "newlines", "quotes", "controls" })
            foreach (var boxed in new[] { false, true })
                yield return new object[] { kind, boxed };
    }

    [Theory]
    [MemberData(nameof(ResourceCases))]
    public void RejectedScalarDoesNotRentIntermediateUtf8Buffers(string kind, bool boxed)
    {
        var value = Payload(kind, 300_000);
        var expected = Round454CanonicalJsonOracle.Serialize(value);
        using var listener = new BytePoolRentListener();
        listener.Begin();
        bool admitted;
        string? canonical;
        long count;
        try
        {
            admitted = boxed
                ? CanonicalJsonV1.TrySerializeWithinCharacterLimit<object>(value, 128, out canonical, out count)
                : CanonicalJsonV1.TrySerializeWithinCharacterLimit(value, 128, out canonical, out count);
        }
        finally
        {
            listener.End();
        }
        Assert.False(admitted);
        Assert.Null(canonical);
        Assert.Equal((long)expected.Length, count);
        // Counts rents, not just allocations: this guard cannot pass because a shared pool happens to be warm.
        Assert.Equal(0, listener.Rents);
    }

    [Fact]
    public void PoolObserverDetectsAnActualRentOnTheMeasuredThread()
    {
        using var listener = new BytePoolRentListener();
        listener.Begin();
        try
        {
            var rented = ArrayPool<byte>.Shared.Rent(17);
            ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
        finally
        {
            listener.End();
        }
        Assert.True(listener.Rents > 0);
    }

    [Theory]
    [InlineData("newlines", 100_000)]
    [InlineData("newlines", 300_000)]
    [InlineData("nfc", 100_000)]
    [InlineData("nfc", 300_000)]
    public void RejectedScalarPreservesOriginalAllocationCeilingWithByteBuffersHeld(string kind, int length)
    {
        var value = Payload(kind, length);
        for (var i = 0; i < 4; i++)
        {
            _ = Round454CanonicalJsonOracle.Serialize<object>(value);
            Assert.False(CanonicalJsonV1.TrySerializeWithinCharacterLimit<object>(value, 128, out _, out _));
        }
        var before = GC.GetAllocatedBytesForCurrentThread();
        var expected = Round454CanonicalJsonOracle.Serialize<object>(value);
        var legacyAllocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var held = new List<byte[]>();
        try
        {
            // Retain four arrays in each relevant UTF8 bucket (under 32 MiB total) during admission.
            // This supplies pressure, not a claim to empty a concurrently shared process-wide pool.
            for (var size = 256; size <= 4_194_304; size *= 2)
                for (var index = 0; index < 4; index++) held.Add(ArrayPool<byte>.Shared.Rent(size));
            before = GC.GetAllocatedBytesForCurrentThread();
            var admitted = CanonicalJsonV1.TrySerializeWithinCharacterLimit<object>(value, 128, out var canonical, out var count);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            var ceiling = legacyAllocated * 65 / 100;
            output.WriteLine($"CANONICAL546_HELD_UTF8 kind={kind} length={length} legacy={legacyAllocated} allocated={allocated} ceiling={ceiling}");
            Assert.False(admitted);
            Assert.Null(canonical);
            Assert.Equal((long)expected.Length, count);
            Assert.True(allocated <= ceiling, $"Rejected scalar allocated {allocated}; ceiling={ceiling}; legacy={legacyAllocated}.");
        }
        finally
        {
            foreach (var buffer in held) ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
        GC.KeepAlive(expected);
        GC.KeepAlive(value);
    }

    [Fact]
    public void StringThroughEnumerableInterfacesRetainsItsArraySerialization()
    {
        const string value = "Cafe\u0301\r\n界😀";
        Check<IEnumerable<char>>(value);
        Check<System.Collections.IEnumerable>(value);
        Check<object>(value);
        Check<string>(value);
    }

    [Fact]
    public void UnsupportedStaticInterfacesPreserveSerializerFailure()
    {
        Check<IConvertible>("abc");
        Check<IComparable>("abc");
    }

    [Fact]
    public void ScalarNormalizationShorteningAndUtf16ReplacementRetainBoundaryAndErrorSemantics()
    {
        foreach (var value in new[]
        {
            "", "a", "\r", "\r\n", "\r\r\n", "e\u0301", "A\u030A\u0301", "\u212B",
            "\uD800", "\uDC00", "\uD800x\uDC00", "a\uD800\r\ne\u0301", "\uD800\uD800\uDC00",
            new string('x', 1023) + "😀e\u0301\r\n", "\uFFFF", "\uFFFE", "\u0000", "\uFEFF"
        })
        {
            Check<string>(value);
            Check<object>(value);
        }
        Check<string?>(null);
        Check<object?>(null);
    }

    [Fact]
    public void EveryUtf16CodeUnitAndSurrogatePairMatchesRetainedScalarSerializer()
    {
        for (var unit = 0; unit <= char.MaxValue; unit++)
            Check(((char)unit).ToString());
        for (var high = 0xD800; high <= 0xDBFF; high += 31)
            for (var low = 0xDC00; low <= 0xDFFF; low += 31)
                Check(new string(new[] { (char)high, (char)low }));
    }

    [Theory]
    [InlineData("newlines")]
    [InlineData("nfc")]
    public void NestedStringsRetainFrozenDocumentSemantics(string kind)
    {
        var probe = new GetterProbe(Payload(kind, 4096));
        var expected = Round454CanonicalJsonOracle.Serialize(new { value = probe.Value });
        probe.Calls = 0;
        Assert.False(CanonicalJsonV1.TrySerializeWithinCharacterLimit(probe, 128, out var canonical, out var count));
        Assert.Null(canonical);
        Assert.Equal((long)expected.Length, count);
        Assert.Equal(1, probe.Calls);
    }

    private static void Check<T>(T value)
    {
        string? expected = null;
        var error = Record.Exception(() => expected = Round454CanonicalJsonOracle.Serialize(value));
        if (error is not null)
        {
            var actual = Record.Exception(() => CanonicalJsonV1.TrySerializeWithinCharacterLimit(value, 0, out _, out _));
            Assert.NotNull(actual);
            Assert.Equal(error.GetType(), actual.GetType());
            Assert.Equal(error.Message, actual.Message);
            return;
        }
        Assert.NotNull(expected);
        foreach (var limit in new[] { 0, expected.Length - 1, expected.Length, expected.Length + 1 })
        {
            Assert.Equal(limit >= expected.Length, CanonicalJsonV1.TrySerializeWithinCharacterLimit(value, limit, out var canonical, out var count));
            Assert.Equal((long)expected.Length, count);
            Assert.Equal(limit >= expected.Length ? expected : null, canonical);
        }
    }

    private static string Payload(string kind, int length) => string.Concat(Enumerable.Repeat(kind switch
    {
        "ascii" => "x",
        "cjk" => "界",
        "html" => "<",
        "supplementary" => "😀",
        "nfc" => "e\u0301",
        "newlines" => "\r\n",
        "quotes" => "\"\\",
        "controls" => "\u0001",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    }, length));

    private sealed class GetterProbe(string value)
    {
        public string Value { get { Calls++; return value; } }
        public int Calls;
    }

    private sealed class BytePoolRentListener : EventListener
    {
        private readonly int _poolId = ArrayPool<byte>.Shared.GetHashCode();
        private int _threadId;
        private bool _active;
        public int Rents { get; private set; }
        public void Begin() { _threadId = Environment.CurrentManagedThreadId; Rents = 0; _active = true; }
        public void End() => _active = false;

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "System.Buffers.ArrayPoolEventSource") EnableEvents(source, EventLevel.Verbose);
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (_active && Environment.CurrentManagedThreadId == _threadId && eventData.EventName == "BufferRented" &&
                eventData.Payload is { Count: >= 3 } payload && payload[2] is int poolId && poolId == _poolId)
                Rents++;
        }
    }
}
