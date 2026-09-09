using System.Buffers;
using System.Diagnostics.Tracing;
using System.Reflection;
using CodingAgent.Application.ActionJournal;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests.ActionJournal;

public sealed class CanonicalJsonNewlineNormalizationTests(ITestOutputHelper output)
{
    private static readonly Func<string, string> Normalize = typeof(CanonicalJsonV1)
        .GetMethod("NormalizeString", BindingFlags.NonPublic | BindingFlags.Static)!.CreateDelegate<Func<string, string>>();
    private static readonly Func<string, string> Original = typeof(Round454CanonicalJsonOracle)
        .GetMethod("NormalizeString", BindingFlags.NonPublic | BindingFlags.Static)!.CreateDelegate<Func<string, string>>();

    [Fact]
    public void NormalizationDoesNotRentCrLfMatchIndexBuffers()
    {
        var value = string.Concat(Enumerable.Repeat("\r\n", 300_000));
        var expected = Original(value);
        using var listener = new IntPoolRentListener();
        listener.Begin();
        string actual;
        try { actual = Normalize(value); }
        finally { listener.End(); }
        Assert.Equal(expected, actual);
        Assert.Equal(0, listener.Rents);
    }

    [Fact]
    public void MatchIndexPoolObserverDetectsAnActualRent()
    {
        using var listener = new IntPoolRentListener();
        listener.Begin();
        try
        {
            var buffer = ArrayPool<int>.Shared.Rent(17);
            ArrayPool<int>.Shared.Return(buffer, clearArray: true);
        }
        finally { listener.End(); }
        Assert.True(listener.Rents > 0);
    }

    [Fact]
    public void EveryShortCrLfCombinationAndUnicodeBoundaryMatchesOriginal()
    {
        var tokens = new[] { "x", "\r", "\n" };
        for (var length = 0; length <= 7; length++)
        {
            var count = (int)Math.Pow(3, length);
            for (var encoded = 0; encoded < count; encoded++)
            {
                var value = "";
                var remainder = encoded;
                for (var i = 0; i < length; i++) { value += tokens[remainder % 3]; remainder /= 3; }
                foreach (var prefix in new[] { "", "e\u0301", "😀", "\uD800", "\u0000\u2028\u0085" })
                {
                    var candidate = prefix + value + prefix;
                    string? expected = null;
                    var error = Record.Exception(() => expected = Original(candidate));
                    if (error is null) Assert.Equal(expected, Normalize(candidate));
                    else
                    {
                        var actual = Record.Exception(() => Normalize(candidate));
                        Assert.NotNull(actual);
                        Assert.Equal(error.GetType(), actual.GetType());
                        Assert.Equal(error.Message, actual.Message);
                    }
                }
            }
        }
    }

    [Theory]
    [InlineData("newlines", 100_000)]
    [InlineData("newlines", 300_000)]
    [InlineData("nfc", 100_000)]
    [InlineData("nfc", 300_000)]
    public void ScalarRejectionRetainsOriginalCeilingWithAllRelevantPoolTypesHeld(string kind, int length)
    {
        var value = string.Concat(Enumerable.Repeat(kind == "newlines" ? "\r\n" : "e\u0301", length));
        for (var i = 0; i < 4; i++)
        {
            _ = Round454CanonicalJsonOracle.Serialize<object>(value);
            Assert.False(CanonicalJsonV1.TrySerializeWithinCharacterLimit<object>(value, 128, out _, out _));
        }
        var before = GC.GetAllocatedBytesForCurrentThread();
        var expected = Round454CanonicalJsonOracle.Serialize<object>(value);
        var legacyAllocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var bytes = new List<byte[]>();
        var characters = new List<char[]>();
        var indexes = new List<int[]>();
        try
        {
            // Hold bounded, relevant buckets, not unbounded rentals until a global pool becomes empty.
            // The separate rent guards make the regression deterministic even with concurrent pool returns.
            for (var size = 256; size <= 4_194_304; size *= 2)
                for (var i = 0; i < 4; i++) bytes.Add(ArrayPool<byte>.Shared.Rent(size));
            for (var size = 256; size <= 1_048_576; size *= 2)
                for (var i = 0; i < 4; i++)
                {
                    characters.Add(ArrayPool<char>.Shared.Rent(size));
                    indexes.Add(ArrayPool<int>.Shared.Rent(size));
                }
            before = GC.GetAllocatedBytesForCurrentThread();
            var admitted = CanonicalJsonV1.TrySerializeWithinCharacterLimit<object>(value, 128, out var canonical, out var count);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            var ceiling = legacyAllocated * 65 / 100;
            output.WriteLine($"CANONICAL546_ALL_POOLS kind={kind} length={length} allocated={allocated} ceiling={ceiling} legacy={legacyAllocated}");
            Assert.False(admitted);
            Assert.Null(canonical);
            Assert.Equal((long)expected.Length, count);
            Assert.True(allocated <= ceiling, $"Rejected scalar allocated {allocated}; ceiling={ceiling}; legacy={legacyAllocated}.");
        }
        finally
        {
            foreach (var item in bytes) ArrayPool<byte>.Shared.Return(item, clearArray: true);
            foreach (var item in characters) ArrayPool<char>.Shared.Return(item, clearArray: true);
            foreach (var item in indexes) ArrayPool<int>.Shared.Return(item, clearArray: true);
        }
        GC.KeepAlive(expected);
        GC.KeepAlive(value);
    }

    private sealed class IntPoolRentListener : EventListener
    {
        private readonly int _poolId = ArrayPool<int>.Shared.GetHashCode();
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
                eventData.Payload is { Count: >= 3 } payload && payload[2] is int poolId && poolId == _poolId) Rents++;
        }
    }
}
