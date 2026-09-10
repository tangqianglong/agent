using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class GitCustodyReadinessLineReaderTests
{
    private const int Limit = 8192;
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(5);

    public static IEnumerable<object[]> ValidLines()
    {
        foreach (var value in new[] { 'x', '界' })
        foreach (var length in new[] { 0, 16, Limit })
        foreach (var ending in new[] { "\n", "\r\n", "" })
            yield return [value, length, ending];
    }

    [Theory]
    [MemberData(nameof(ValidLines))]
    public async Task ValidLine_PreservesTextAndBoundary(char value, int length, string ending)
    {
        var text = new string(value, length);
        using var stream = new FragmentedStream(text + ending, 7);
        using var reader = CreateReader(stream);
        Assert.Equal(length == 0 && ending.Length == 0 ? null : text,
            await GitCustodyReadinessLineReader.ReadAsync(reader, CancellationToken.None));
        Assert.Null(await GitCustodyReadinessLineReader.ReadAsync(reader, CancellationToken.None));
    }

    [Theory]
    [InlineData("\n", 1)]
    [InlineData("\n", 127)]
    [InlineData("\r\n", 1)]
    [InlineData("\r\n", 127)]
    public async Task ReadyLine_LeavesContinuousReaderSuffixIntact(string ending, int fragmentSize)
    {
        const string suffix = "abort: ok\npost-ready \u754c\r\n";
        using var stream = new FragmentedStream("start: ok" + ending + "prepare: ok" + ending + suffix, fragmentSize);
        using var reader = CreateReader(stream);
        Assert.Equal("start: ok", await GitCustodyReadinessLineReader.ReadAsync(reader, CancellationToken.None));
        Assert.Equal("prepare: ok", await GitCustodyReadinessLineReader.ReadAsync(reader, CancellationToken.None));
        Assert.Equal(suffix, await reader.ReadToEndAsync());
    }

    public static IEnumerable<object[]> OversizedLines()
    {
        foreach (var value in new[] { 'x', '界' })
        foreach (var ending in new[] { "\n", "\r\n", "" })
        foreach (var fragmentSize in new[] { 1, 127 })
            yield return [value, ending, fragmentSize];
    }

    [Theory]
    [MemberData(nameof(OversizedLines))]
    public async Task OversizedLine_FailsClosedBeforeConsumingPayload(char value, string ending, int fragmentSize)
    {
        const string secret = "SYNTHETIC-CUSTODY-PAYLOAD-600";
        using var stream = new FragmentedStream(secret + new string(value, Limit * 4) + ending, fragmentSize);
        using var reader = CreateReader(stream);
        var failure = await Assert.ThrowsAsync<GitWorktreeCustodyUnavailableException>(async () =>
            await GitCustodyReadinessLineReader.ReadAsync(reader, CancellationToken.None));
        Assert.Equal("Git HEAD readiness response exceeded the line limit.", failure.Message);
        Assert.DoesNotContain(secret, failure.ToString(), StringComparison.Ordinal);
        Assert.InRange(stream.BytesRead, 1, (Limit + 2) * Encoding.UTF8.GetByteCount(value.ToString()) + 128);
        Assert.True(stream.BytesRead < stream.Length);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("")]
    public async Task OneCharacterOverLimit_IsNotTruncatedIntoSuccess(string ending)
    {
        using var stream = new FragmentedStream(new string('x', Limit + 1) + ending, 127);
        using var reader = CreateReader(stream);
        await Assert.ThrowsAsync<GitWorktreeCustodyUnavailableException>(async () =>
            await GitCustodyReadinessLineReader.ReadAsync(reader, CancellationToken.None));
    }

    [Theory]
    [InlineData("prepare: ok\rSYNTHETIC-MALFORMED")]
    [InlineData("\rSYNTHETIC-MALFORMED")]
    [InlineData("start: ok\rprepare: ok\n")]
    public async Task BareCarriageReturnBeforeData_IsNotAcceptedAsGitFraming(string text)
    {
        using var stream = new FragmentedStream(text, 1);
        using var reader = CreateReader(stream);
        var failure = await Assert.ThrowsAsync<GitWorktreeCustodyUnavailableException>(async () =>
            await GitCustodyReadinessLineReader.ReadAsync(reader, CancellationToken.None));
        Assert.Equal("Git HEAD readiness response has invalid line framing.", failure.Message);
        Assert.DoesNotContain("SYNTHETIC", failure.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\r", "")]
    [InlineData("prepare: ok\r", "prepare: ok")]
    public async Task FinalCarriageReturnAtEof_PreservesExistingResult(string text, string expected)
    {
        using var stream = new FragmentedStream(text, 1);
        using var reader = CreateReader(stream);
        Assert.Equal(expected, await GitCustodyReadinessLineReader.ReadAsync(reader, CancellationToken.None));
    }

    [Fact]
    public async Task PreCancellation_DoesNotReadOrAcceptBufferedReadyLine()
    {
        using var stream = new FragmentedStream("start: ok\nprepare: ok\n", 127);
        using var reader = CreateReader(stream);
        Assert.Equal("start: ok", await GitCustodyReadinessLineReader.ReadAsync(reader, CancellationToken.None));
        var bytesRead = stream.BytesRead;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await GitCustodyReadinessLineReader.ReadAsync(reader, cancellation.Token));
        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.Equal(bytesRead, stream.BytesRead);
    }

    [Fact]
    public async Task PendingRead_ObservesAcquisitionCancellation()
    {
        using var stream = new PendingStream();
        using var reader = CreateReader(stream);
        using var cancellation = new CancellationTokenSource();
        var read = GitCustodyReadinessLineReader.ReadAsync(reader, cancellation.Token).AsTask();
        await stream.Entered.Task.WaitAsync(TestDeadline);
        cancellation.Cancel();
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TestDeadline));
        Assert.Equal(cancellation.Token, failure.CancellationToken);
    }

    [Fact]
    public async Task ReadFailure_PreservesOriginalException()
    {
        var failure = new IOException("synthetic read failure");
        using var stream = new FailingStream(failure);
        using var reader = CreateReader(stream);
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(async () =>
            await GitCustodyReadinessLineReader.ReadAsync(reader, CancellationToken.None)));
    }

    [Fact]
    public async Task DisposedReader_IsNotAcceptedAsEof()
    {
        using var stream = new FragmentedStream("prepare: ok\n", 127);
        var reader = CreateReader(stream);
        reader.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await GitCustodyReadinessLineReader.ReadAsync(reader, CancellationToken.None));
    }

    private static StreamReader CreateReader(Stream stream) => new(stream, Encoding.UTF8, true, 128, leaveOpen: true);

    private sealed class FragmentedStream(string text, int fragmentSize) : MemoryStream(Encoding.UTF8.GetBytes(text))
    {
        public long BytesRead { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer[..Math.Min(buffer.Length, fragmentSize)], cancellationToken);
            BytesRead += read;
            return read;
        }
    }

    private sealed class PendingStream : MemoryStream
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class FailingStream(Exception failure) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(failure);
    }
}
