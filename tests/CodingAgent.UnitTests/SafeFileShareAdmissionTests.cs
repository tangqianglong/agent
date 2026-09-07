using System.Security.Cryptography;
using System.Text;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.UnitTests;

public sealed class SafeFileShareAdmissionTests : IDisposable
{
    private const string Content = "OwnedSynthetic474FileContent";
    private readonly string _root = CreateRoot();
    private string Source => Path.Combine(_root, "owned-source.txt");

    [Theory]
    [InlineData("bytes")]
    [InlineData("text")]
    [InlineData("hash")]
    [InlineData("copy")]
    public async Task ExclusiveOwnerRejectsSafeReadWithoutOutputAndReleaseRestoresAccess(string operation)
    {
        File.WriteAllText(Source, Content, new UTF8Encoding(false));
        using var destination = new MemoryStream();
        using (File.Open(Source, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var error = await Assert.ThrowsAsync<IOException>(() => ReadAsync(operation, destination));
            Assert.DoesNotContain(_root, error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(Content, error.Message, StringComparison.Ordinal);
            Assert.Empty(destination.ToArray());
        }

        await ReadAsync(operation, destination);
        Assert.Equal(Content, File.ReadAllText(Source));
        AssertExclusiveOpenSucceeds();
    }

    [Theory]
    [InlineData("bytes")]
    [InlineData("text")]
    [InlineData("hash")]
    [InlineData("copy")]
    public async Task SharedReaderRemainsCompatibleAndSafeReadDoesNotLeaveLocks(string operation)
    {
        File.WriteAllText(Source, Content, new UTF8Encoding(false));
        using var destination = new MemoryStream();
        using (File.Open(Source, FileMode.Open, FileAccess.Read, FileShare.Read))
            await ReadAsync(operation, destination);
        AssertExclusiveOpenSucceeds();
    }

    [Theory]
    [InlineData("success")]
    [InlineData("cancel")]
    [InlineData("destination-error")]
    public async Task CopyHoldsShareAdmissionUntilCompletionAndReleasesOnEveryExit(string outcome)
    {
        File.WriteAllText(Source, Content, new UTF8Encoding(false));
        using var cancellation = new CancellationTokenSource();
        using var destination = new PausedDestination(outcome == "destination-error");
        var copy = SafeFileAccess.CopyFileWithinLimitsAsync(
            _root, Source, destination, 1024, 1024, cancellation.Token);
        try
        {
            await destination.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Throws<IOException>(() =>
            {
                using var exclusive = File.Open(Source, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            });
            if (outcome == "cancel") cancellation.Cancel();
            else destination.Release.TrySetResult();

            if (outcome == "cancel")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copy.WaitAsync(TimeSpan.FromSeconds(10)));
            else if (outcome == "destination-error")
                Assert.Equal("OwnedSynthetic474DestinationFailure", (await Assert.ThrowsAsync<IOException>(
                    () => copy.WaitAsync(TimeSpan.FromSeconds(10)))).Message);
            else
                Assert.Equal(Encoding.UTF8.GetByteCount(Content), await copy.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            cancellation.Cancel();
            destination.Release.TrySetResult();
            try { await copy.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception exception) when (exception is OperationCanceledException or IOException) { }
        }

        Assert.Equal(Content, File.ReadAllText(Source));
        AssertExclusiveOpenSucceeds();
    }

    [Fact]
    public void UnixAdmissionLocksSameOwnedNoFollowHandleBeforeReturningAndFailsClosed()
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
            "src", "CodingAgent.Infrastructure", "Projects", "SafeFileAccess.cs"));
        var start = source.IndexOf("private static SafeFileHandle OpenUnix(", StringComparison.Ordinal);
        var end = source.IndexOf("private static string GetCanonicalPath(", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var method = source[start..end];
        Assert.Contains("var flags = noFollow | closeOnExec | (isDirectory ? directory : nonBlock);", method, StringComparison.Ordinal);
        Assert.Contains("var handle = new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);", method, StringComparison.Ordinal);
        Assert.Contains("if (!isDirectory && flock(handle, UnixLockShared | UnixLockNonBlocking) != 0)", method, StringComparison.Ordinal);
        var deny = method.IndexOf("flock(handle,", StringComparison.Ordinal);
        var fail = method.IndexOf("throw new Win32Exception(Marshal.GetLastPInvokeError());", deny, StringComparison.Ordinal);
        var admit = method.IndexOf("return handle;", fail, StringComparison.Ordinal);
        var cleanup = method.IndexOf("catch", admit, StringComparison.Ordinal);
        var dispose = method.IndexOf("handle.Dispose();", cleanup, StringComparison.Ordinal);
        var propagate = method.IndexOf("throw;", dispose, StringComparison.Ordinal);
        Assert.True(deny < fail && fail < admit && admit < cleanup && cleanup < dispose && dispose < propagate);
        Assert.DoesNotContain("return", method[cleanup..], StringComparison.Ordinal);
        Assert.DoesNotContain("File.Open", method, StringComparison.Ordinal);
        Assert.DoesNotContain("while", method, StringComparison.Ordinal);
        Assert.DoesNotContain("DisableFileLocking", method, StringComparison.Ordinal);
        Assert.Contains("private const int UnixLockShared = 1;", source, StringComparison.Ordinal);
        Assert.Contains("private const int UnixLockNonBlocking = 4;", source, StringComparison.Ordinal);
        Assert.Contains("private static extern int flock(SafeFileHandle descriptor, int operation);", source, StringComparison.Ordinal);
    }

    private async Task ReadAsync(string operation, Stream destination)
    {
        var expected = Encoding.UTF8.GetBytes(Content);
        switch (operation)
        {
            case "bytes":
                Assert.Equal(expected, (await SafeFileAccess.ReadAllBytesAsync(_root, Source, 1024, CancellationToken.None))!.Content);
                break;
            case "text":
                Assert.Equal(Content, (await SafeFileAccess.ReadAllTextAsync(_root, Source, 1024, CancellationToken.None))!.Content);
                break;
            case "hash":
                var result = SafeFileAccess.ComputeSha256(Source, 1024);
                Assert.Equal(Convert.ToHexString(SHA256.HashData(expected)).ToLowerInvariant(), result.Sha256);
                Assert.Equal(expected.Length, result.Length);
                break;
            case "copy":
                Assert.Equal(expected.Length, await SafeFileAccess.CopyFileWithinLimitsAsync(
                    _root, Source, destination, 1024, 1024, CancellationToken.None));
                Assert.Equal(expected, ((MemoryStream)destination).ToArray());
                break;
            default: throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }

    private void AssertExclusiveOpenSucceeds()
    {
        using var exclusive = File.Open(Source, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(Encoding.UTF8.GetByteCount(Content), exclusive.Length);
    }

    private static string CreateRoot()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "coding-agent-share-admission-474-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        return root;
    }

    public void Dispose()
    {
        var root = Path.GetFullPath(_root);
        var temporary = Path.GetFullPath(Path.GetTempPath());
        Assert.True(SafePathGuard.IsContained(root, temporary));
        Assert.StartsWith("coding-agent-share-admission-474-", Path.GetFileName(root), StringComparison.Ordinal);
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private sealed class PausedDestination(bool fail) : Stream
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            if (fail) throw new IOException("OwnedSynthetic474DestinationFailure");
        }
    }
}
