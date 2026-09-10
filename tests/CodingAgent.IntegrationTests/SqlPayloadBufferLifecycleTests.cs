using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Conversations;
using CodingAgent.Api.Jobs;
using Xunit.Abstractions;

namespace CodingAgent.IntegrationTests;

// These exercise the real SQL payload codecs with caller-owned TextReaders, not a live SQL server.
public sealed class SqlPayloadBufferLifecycleTests(ITestOutputHelper output)
{
    private const string Canary = "SQL_SYNTHETIC_PRIVATE_599|";
    private const int BudgetBytes = 131_072;
    private static readonly Guid ConversationId = new("00000000-0000-0000-0000-000000000599");
    public enum PoolMode { Drop, Reuse, CharacterReturnThrows, ByteReturnThrows, BothReturnThrow }
    public enum Scenario { Empty, Unicode, MultiBuffer, ByteLimit, InvalidUtf16, ReadFailure, PendingCancellation }

    public static IEnumerable<object[]> StreamingCases() =>
        from conversation in new[] { false, true }
        from scenario in Enum.GetValues<Scenario>()
        from mode in Enum.GetValues<PoolMode>()
        select new object[] { conversation, scenario, mode };

    public static IEnumerable<object[]> AllocationCases()
    {
        foreach (var conversation in new[] { false, true })
        {
            yield return [conversation, true, false];
            yield return [conversation, false, false];
            yield return [conversation, false, true];
        }
    }

    [Theory]
    [MemberData(nameof(StreamingCases))]
    public async Task StreamingExit_ReleasesBothCleanRentalsAndPreservesOutcome(
        bool conversation, Scenario scenario, PoolMode mode)
    {
        var payload = Payload(scenario);
        var limit = scenario == Scenario.ByteLimit ? 32 : BudgetBytes;
        using var cancellation = new CancellationTokenSource();
        using var reader = new TrackingReader(payload, scenario);
        var pair = new Pools(mode);
        var budget = NewBudget();
        string? actual = null;
        var pending = ComputeAsync(conversation, reader, limit, budget, pair, cancellation.Token);
        if (scenario == Scenario.PendingCancellation)
        {
            await reader.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(pending.IsCompleted);
            Assert.True(pair.Characters.Outstanding);
            Assert.True(pair.Bytes.Outstanding);
            Assert.Equal(0, pair.Characters.Returns);
            Assert.Equal(0, pair.Bytes.Returns);
            cancellation.Cancel();
        }
        var error = await Record.ExceptionAsync(async () => actual = await pending);
        var succeeds = scenario is Scenario.Empty or Scenario.Unicode or Scenario.MultiBuffer;
        if (pair.ExpectedReturnFailure is not null)
            Assert.Same(pair.ExpectedReturnFailure, error);
        else if (succeeds)
        {
            Assert.Null(error);
            Assert.Equal(payload, actual);
        }
        else if (scenario == Scenario.ReadFailure)
            Assert.Same(reader.ReadFailure, error);
        else if (scenario == Scenario.PendingCancellation)
            Assert.Equal(cancellation.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        else
        {
            if (conversation)
                Assert.IsType<InvalidOperationException>(error);
            else
                Assert.IsType<JsonException>(error);
            Assert.Contains(scenario == Scenario.InvalidUtf16 ? "invalid UTF-16" : "byte limit", error!.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(Canary, error.Message, StringComparison.Ordinal);
            if (!conversation) Assert.Null(error.InnerException);
        }
        if (error is not null) Assert.Null(actual);
        if (conversation)
            Assert.Equal(succeeds ? Encoding.UTF8.GetByteCount(payload) : 0, budget.MaterializedUtf8Bytes);
        Assert.Equal(0, reader.DisposeCalls);
        if (scenario == Scenario.ByteLimit) Assert.True(reader.CharactersRead < payload.Length);
        AssertReleased(pair, expectedCharacterRentals: 1, expectedByteRentals: 1);
    }

    [Theory]
    [MemberData(nameof(AllocationCases))]
    public async Task AllocationFailure_RollsBackOnlyAcquiredRentalAndKeepsAllocationError(
        bool conversation, bool firstRentFails, bool rollbackReturnThrows)
    {
        using var reader = new TrackingReader(Canary, Scenario.Unicode);
        var pair = new Pools(rollbackReturnThrows ? PoolMode.CharacterReturnThrows : PoolMode.Drop);
        pair.Characters.ThrowOnRent = firstRentFails;
        pair.Bytes.ThrowOnRent = !firstRentFails;
        var budget = NewBudget();
        var error = await Record.ExceptionAsync(() =>
            ComputeAsync(conversation, reader, BudgetBytes, budget, pair, CancellationToken.None));
        Assert.Same(firstRentFails ? pair.Characters.RentFailure : pair.Bytes.RentFailure, error);
        Assert.Equal(0, reader.ReadCalls);
        Assert.Equal(0, reader.DisposeCalls);
        Assert.Equal(0, budget.MaterializedUtf8Bytes);
        Assert.Equal(1, pair.Characters.RentAttempts);
        Assert.Equal(firstRentFails ? 0 : 1, pair.Bytes.RentAttempts);
        AssertReleased(pair, firstRentFails ? 0 : 1, 0);
    }

    [Theory]
    [InlineData(PoolMode.Drop)]
    [InlineData(PoolMode.Reuse)]
    [InlineData(PoolMode.CharacterReturnThrows)]
    [InlineData(PoolMode.ByteReturnThrows)]
    [InlineData(PoolMode.BothReturnThrow)]
    public async Task ConversationBatchRejection_ReleasesBothWithoutChargingFailedPayload(PoolMode mode)
    {
        var budget = NewBudget();
        budget.RecordMaterializedPayload(BudgetBytes - 32, ConversationId, 1);
        using var reader = new TrackingReader(string.Concat(Enumerable.Repeat(Canary, 20)), Scenario.MultiBuffer);
        var pair = new Pools(mode);
        var error = await Record.ExceptionAsync(() =>
            ComputeAsync(true, reader, 1_024, budget, pair, CancellationToken.None));
        if (pair.ExpectedReturnFailure is not null) Assert.Same(pair.ExpectedReturnFailure, error);
        else Assert.Contains("read batch exceeds", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
        Assert.Equal(BudgetBytes - 32, budget.MaterializedUtf8Bytes);
        Assert.Equal(0, reader.DisposeCalls);
        AssertReleased(pair, 1, 1);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task InvalidInput_RejectsBeforeEitherRent(bool conversation, bool nullReader)
    {
        using var reader = new TrackingReader(Canary, Scenario.Unicode);
        var pair = new Pools(PoolMode.BothReturnThrow);
        var error = await Record.ExceptionAsync(() =>
            ComputeAsync(conversation, nullReader ? null! : reader, nullReader ? 32 : 0, NewBudget(), pair, CancellationToken.None));
        if (nullReader) Assert.IsType<ArgumentNullException>(error);
        else Assert.IsType<ArgumentOutOfRangeException>(error);
        Assert.Equal(0, pair.Characters.RentAttempts);
        Assert.Equal(0, pair.Bytes.RentAttempts);
        Assert.Equal(0, reader.ReadCalls);
        AssertReleased(pair, 0, 0);
    }

    [Fact]
    public async Task JobPreCancellation_PreservesNoRentalAdmission()
    {
        using var reader = new TrackingReader(Canary, Scenario.Unicode);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var pair = new Pools(PoolMode.BothReturnThrow);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ComputeAsync(false, reader, 32, NewBudget(), pair, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(0, pair.Characters.RentAttempts);
        Assert.Equal(0, pair.Bytes.RentAttempts);
        Assert.Equal(0, reader.ReadCalls);
        AssertReleased(pair, 0, 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingOverloads_PreserveExactUnicodeBytesAndReaderOwnership(bool conversation)
    {
        var text = Payload(Scenario.MultiBuffer);
        using var reader = new TrackingReader(text, Scenario.MultiBuffer);
        var budget = NewBudget();
        string actual;
        if (conversation)
        {
            var value = await new SqlConversationPayloadCodec(Options()).ReadPersistedPayloadAsync(
                reader, BudgetBytes, budget, ConversationId, 2, CancellationToken.None);
            actual = Encoding.UTF8.GetString(value.Span);
            Assert.Equal(Encoding.UTF8.GetByteCount(text), budget.MaterializedUtf8Bytes);
        }
        else actual = await SqlAgentJobPayloadCodec.ReadAsync(reader, BudgetBytes, CancellationToken.None);
        Assert.Equal(text, actual);
        Assert.Equal(text.Length, reader.CharactersRead);
        Assert.Equal(0, reader.DisposeCalls);
    }

    private static async Task<string> ComputeAsync(
        bool conversation, TextReader reader, int limit, ConversationPayloadReadBudget budget, Pools pools, CancellationToken token)
    {
        if (!conversation)
            return await SqlAgentJobPayloadCodec.ReadAsync(reader, limit, token, pools.Characters, pools.Bytes);
        var payload = await new SqlConversationPayloadCodec(Options()).ReadPersistedPayloadAsync(
            reader, limit, budget, ConversationId, 2, token, pools.Characters, pools.Bytes);
        return Encoding.UTF8.GetString(payload.Span);
    }

    private void AssertReleased(Pools pair, int expectedCharacterRentals, int expectedByteRentals)
    {
        output.WriteLine("sql-buffer-lifecycle-receipt: " + JsonSerializer.Serialize(new
        {
            characters = pair.Characters.Receipt(), bytes = pair.Bytes.Receipt(), events = pair.Events
        }));
        if (pair.Characters.NewOwnerArray is not null)
            Assert.All(pair.Characters.NewOwnerArray, value => Assert.Equal('Z', value));
        if (pair.Bytes.NewOwnerArray is not null)
            Assert.All(pair.Bytes.NewOwnerArray, value => Assert.Equal((byte)0x5a, value));
        Assert.True(pair.Characters.IsReleasedClean(expectedCharacterRentals) && pair.Bytes.IsReleasedClean(expectedByteRentals),
            $"SQL rental lifecycle violation: chars rents/returns/dirty/outstanding={pair.Characters.Rents}/{pair.Characters.Returns}/{pair.Characters.DirtyBytesAtReturn}/{pair.Characters.Outstanding}; bytes={pair.Bytes.Rents}/{pair.Bytes.Returns}/{pair.Bytes.DirtyBytesAtReturn}/{pair.Bytes.Outstanding}.");
        if (expectedCharacterRentals == 1 && expectedByteRentals == 1)
            Assert.Equal(new[] { "characters:rent", "bytes:rent", "characters:return", "bytes:return" }, pair.Events);
    }

    private static AgentConversationOptions Options() => new()
    {
        Provider = "SqlServer", MaxContentUtf8Bytes = 1_024, MaxPayloadUtf8Bytes = BudgetBytes,
        MaxReadBatchPayloadUtf8Bytes = BudgetBytes,
        MaxInFlightPayloadMemoryBytes = (long)BudgetBytes * AgentConversationOptions.PayloadMemoryReservationMultiplier
    };

    private static ConversationPayloadReadBudget NewBudget() => new(Options());

    private static string Payload(Scenario scenario) => scenario switch
    {
        Scenario.Empty => string.Empty,
        Scenario.Unicode => Canary + "\u79d8\u5bc6\ud83d\ude42\u00e9",
        Scenario.InvalidUtf16 => Canary + (char)0xd800 + "x",
        Scenario.MultiBuffer => string.Concat(Enumerable.Repeat(Canary + "\u79d8\ud83d\ude42", 700)),
        _ => string.Concat(Enumerable.Repeat(Canary, 200))
    };

    private sealed class Pools
    {
        public List<string> Events { get; } = [];
        public RecordingPool<char> Characters { get; }
        public RecordingPool<byte> Bytes { get; }
        public Exception? ExpectedReturnFailure => Characters.ThrowOnReturn ? Characters.ReturnFailure
            : Bytes.ThrowOnReturn ? Bytes.ReturnFailure : null;
        public Pools(PoolMode mode)
        {
            Characters = new("characters", '\u7269', 'Z', Events)
            {
                ThrowOnReturn = mode is PoolMode.CharacterReturnThrows or PoolMode.BothReturnThrow,
                Reuse = mode == PoolMode.Reuse
            };
            Bytes = new("bytes", 0xad, 0x5a, Events)
            {
                ThrowOnReturn = mode is PoolMode.ByteReturnThrows or PoolMode.BothReturnThrow,
                Reuse = mode == PoolMode.Reuse
            };
        }
    }

    private sealed class RecordingPool<T>(string name, T dirty, T nextOwner, List<string> events) : ArrayPool<T> where T : unmanaged
    {
        private T[]? _rental;
        public bool ThrowOnRent { get; set; }
        public bool ThrowOnReturn { get; init; }
        public bool Reuse { get; init; }
        public OutOfMemoryException RentFailure { get; } = new("synthetic rental allocation failure");
        public IOException ReturnFailure { get; } = new("synthetic pool return failure");
        public int RentAttempts { get; private set; }
        public int Rents { get; private set; }
        public int Returns { get; private set; }
        public int InvalidReturns { get; private set; }
        public int Capacity { get; private set; }
        public bool Outstanding { get; private set; }
        public int DirtyBytesAtReturn { get; private set; } = -1;
        public bool PayloadMarkerAtReturn { get; private set; }
        public bool ClearArrayRequested { get; private set; }
        public T[]? NewOwnerArray { get; private set; }

        public override T[] Rent(int minimumLength)
        {
            RentAttempts++;
            if (ThrowOnRent) throw RentFailure;
            Assert.False(Outstanding);
            _rental = new T[checked(minimumLength + 37)];
            _rental.AsSpan().Fill(dirty);
            Capacity = _rental.Length;
            Rents++;
            Outstanding = true;
            events.Add(name + ":rent");
            return _rental;
        }

        public override void Return(T[] array, bool clearArray = false)
        {
            if (!Outstanding || !ReferenceEquals(array, _rental)) InvalidReturns++;
            Returns++;
            Outstanding = false;
            events.Add(name + ":return");
            var raw = MemoryMarshal.AsBytes(array.AsSpan());
            DirtyBytesAtReturn = 0;
            foreach (var value in raw) if (value != 0) DirtyBytesAtReturn++;
            PayloadMarkerAtReturn = typeof(T) == typeof(char)
                ? MemoryMarshal.Cast<T, char>(array.AsSpan()).IndexOf(Canary.AsSpan()) >= 0
                : raw.IndexOf(Encoding.UTF8.GetBytes(Canary)) >= 0;
            ClearArrayRequested = clearArray;
            _rental = null;
            if (Reuse)
            {
                // A retaining pool honors optional clearing, but observes the transfer first.
                if (clearArray) array.AsSpan().Clear();
                array.AsSpan().Fill(nextOwner);
                NewOwnerArray = array;
            }
            if (ThrowOnReturn) throw ReturnFailure;
            // Drop mode deliberately retains no array and need not honor clearArray.
        }

        public bool IsReleasedClean(int expected) => Rents == expected && Returns == expected &&
            !Outstanding && InvalidReturns == 0 && (expected == 0 || DirtyBytesAtReturn == 0);

        public object Receipt() => new
        {
            name, RentAttempts, Rents, Returns, InvalidReturns, Outstanding, Capacity,
            DirtyBytesAtReturn, PayloadMarkerAtReturn, ClearArrayRequested
        };
    }

    private sealed class TrackingReader(string payload, Scenario scenario) : TextReader
    {
        private readonly StringReader _inner = new(payload);
        public IOException ReadFailure { get; } = new("synthetic reader failure");
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ReadCalls { get; private set; }
        public int CharactersRead { get; private set; }
        public int DisposeCalls { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            ReadCalls++;
            if (ReadCalls == 2 && scenario is Scenario.ReadFailure or Scenario.PendingCancellation)
            {
                Canary.AsSpan(0, Math.Min(Canary.Length, buffer.Length)).CopyTo(buffer.Span);
                if (scenario == Scenario.ReadFailure) throw ReadFailure;
                Blocked.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            var count = await _inner.ReadAsync(buffer[..Math.Min(buffer.Length, 4_096)], cancellationToken);
            CharactersRead += count;
            return count;
        }

        protected override void Dispose(bool disposing)
        {
            DisposeCalls++;
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
