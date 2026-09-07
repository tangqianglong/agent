using System.Runtime.InteropServices;
using System.Text;
using CodingAgent.Infrastructure.Projects;
using Microsoft.Win32.SafeHandles;

namespace CodingAgent.UnitTests;

public sealed class SafeFileLockReleaseTests : IDisposable
{
    private const string Content = "owned read-lock release fixture";
    private readonly string _root = CreateRoot();
    private string Source => Path.Combine(_root, "source.txt");

    [Theory]
    [InlineData("public static SafeFileSha256 ComputeSha256(", "internal static (string Sha256, long Length)? ComputeSha256WithinLimit(", false)]
    [InlineData("public static async Task<SafeBinaryFile?> ReadAllBytesAsync(", "internal static async Task<long> CopyFileWithinLimitsAsync(", true)]
    [InlineData("internal static async Task<long> CopyFileWithinLimitsAsync(", "internal static async Task<long> CopyStreamWithinLimitsAsync(", true)]
    public void EveryOwnedReadUnlocksAfterValidationButBeforeStreamDisposalOnEveryExit(
        string startMarker, string endMarker, bool asynchronous)
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
            "src", "CodingAgent.Infrastructure", "Projects", "SafeFileAccess.cs"));
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var method = source[start..end];
        var owner = method.IndexOf("using var fileHandle = OpenNoFollow(normalizedPath, isDirectory: false);", StringComparison.Ordinal);
        var streamDeclaration = method.IndexOf("FileStream? stream = null;", owner, StringComparison.Ordinal);
        Assert.True(owner >= 0 && streamDeclaration > owner);
        var body = method.IndexOf("try", streamDeclaration, StringComparison.Ordinal);
        var validate = method.IndexOf("ValidateOpenedFile(fileHandle, canonicalRoot);", body, StringComparison.Ordinal);
        var streamCreation = method.IndexOf("stream = new FileStream(", validate, StringComparison.Ordinal);
        var finalValidation = method.LastIndexOf("ValidateAfterRead(fileHandle, canonicalRoot, normalizedRoot, normalizedPath);", StringComparison.Ordinal);
        var cleanup = method.IndexOf("finally", finalValidation, StringComparison.Ordinal);
        var unlock = method.IndexOf("ReleaseReadLock(fileHandle);", cleanup, StringComparison.Ordinal);
        var unconditionalDisposal = method.IndexOf("finally", unlock, StringComparison.Ordinal);
        var dispose = method.IndexOf(asynchronous ? "await stream.DisposeAsync();" : "stream?.Dispose();", unconditionalDisposal, StringComparison.Ordinal);
        Assert.True(body < validate && validate < streamCreation && streamCreation < finalValidation);
        Assert.True(finalValidation < cleanup && cleanup < unlock && unlock < unconditionalDisposal && unconditionalDisposal < dispose);
        Assert.DoesNotContain("using var stream", method, StringComparison.Ordinal);
        Assert.DoesNotContain("using var source", method, StringComparison.Ordinal);
        Assert.DoesNotContain("catch", method[cleanup..], StringComparison.Ordinal);
        Assert.DoesNotContain("return", method[cleanup..], StringComparison.Ordinal);
    }

    [Fact]
    public void NativeUnlockUsesOwnedHandleAndSanitizedFailureWithoutRetryOrFallback()
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
            "src", "CodingAgent.Infrastructure", "Projects", "SafeFileAccess.cs"));
        Assert.Contains("private const int UnixLockUnlock = 8;", source, StringComparison.Ordinal);
        var start = source.IndexOf("private static void ReleaseReadLock(SafeFileHandle fileHandle)", StringComparison.Ordinal);
        var end = source.IndexOf("private static string GetCanonicalPath(", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var method = source[start..end];
        Assert.Contains("OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()", method, StringComparison.Ordinal);
        Assert.Contains("flock(fileHandle, UnixLockUnlock) != 0", method, StringComparison.Ordinal);
        Assert.Contains("throw CreateSafeReadException(new Win32Exception(Marshal.GetLastPInvokeError()));", method, StringComparison.Ordinal);
        Assert.DoesNotContain("catch", method, StringComparison.Ordinal);
        Assert.DoesNotContain("while", method, StringComparison.Ordinal);
        Assert.DoesNotContain("File.Open", method, StringComparison.Ordinal);
        Assert.DoesNotContain("Dangerous", method, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("empty-hash")]
    [InlineData("oversized-hash")]
    [InlineData("oversized-bytes")]
    [InlineData("cancel-bytes")]
    [InlineData("cancel-copy")]
    [InlineData("invalid-byte-limit")]
    public async Task EarlyReadExitReleasesAdmissionAndLeavesTheSourceIntact(string scenario)
    {
        var content = scenario == "empty-hash" ? "" : Content;
        File.WriteAllText(Source, content, new UTF8Encoding(false));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var destination = new MemoryStream();
        switch (scenario)
        {
            case "empty-hash":
                Assert.Throws<IOException>(() => SafeFileAccess.ComputeSha256(Source, 1024));
                break;
            case "oversized-hash":
                Assert.Throws<IOException>(() => SafeFileAccess.ComputeSha256(Source, 1));
                break;
            case "oversized-bytes":
                Assert.Null(await SafeFileAccess.ReadAllBytesAsync(_root, Source, 1, CancellationToken.None));
                break;
            case "cancel-bytes":
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    SafeFileAccess.ReadAllBytesAsync(_root, Source, 1024, cancelled.Token));
                break;
            case "cancel-copy":
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    SafeFileAccess.CopyFileWithinLimitsAsync(_root, Source, destination, 1024, 1024, cancelled.Token));
                break;
            case "invalid-byte-limit":
                await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                    SafeFileAccess.ReadAllBytesAsync(_root, Source, 0, CancellationToken.None));
                break;
            default: throw new ArgumentOutOfRangeException(nameof(scenario));
        }

        using var exclusive = File.Open(Source, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var reader = new StreamReader(exclusive, Encoding.UTF8, leaveOpen: true);
        Assert.Equal(content, await reader.ReadToEndAsync());
    }

    [LinuxReadLockTheory]
    [InlineData("success")]
    [InlineData("cancel")]
    [InlineData("destination-error")]
    public async Task CompletedCopyReleasesLockEvenWhileADescriptorAliasRemainsOpen(string outcome)
    {
        File.WriteAllText(Source, Content, new UTF8Encoding(false));
        using var cancellation = new CancellationTokenSource();
        using var destination = new PausedDestination(outcome == "destination-error");
        var copy = SafeFileAccess.CopyFileWithinLimitsAsync(_root, Source, destination, 1024, 1024, cancellation.Token);
        try
        {
            await destination.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var alias = DuplicateOwnedPausedReadDescriptor();
            Assert.Throws<IOException>(() =>
            {
                using var exclusive = File.Open(Source, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            });
            if (outcome == "cancel") cancellation.Cancel();
            else destination.Release.TrySetResult();

            if (outcome == "cancel")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copy.WaitAsync(TimeSpan.FromSeconds(10)));
            else if (outcome == "destination-error")
                Assert.Equal("OwnedSynthetic478DestinationFailure", (await Assert.ThrowsAsync<IOException>(
                    () => copy.WaitAsync(TimeSpan.FromSeconds(10)))).Message);
            else
                Assert.Equal(Encoding.UTF8.GetByteCount(Content), await copy.WaitAsync(TimeSpan.FromSeconds(10)));

            Assert.False(alias.IsClosed);
            Assert.Equal(Encoding.UTF8.GetByteCount(Content), RandomAccess.GetLength(alias));
            // The alias stays open: merely closing the original descriptor is insufficient.
            using var afterCompletion = File.Open(Source, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.Equal(Encoding.UTF8.GetByteCount(Content), afterCompletion.Length);
        }
        finally
        {
            cancellation.Cancel();
            destination.Release.TrySetResult();
            try { await copy.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception exception) when (exception is OperationCanceledException or IOException) { }
        }
    }

    private SafeFileHandle DuplicateOwnedPausedReadDescriptor()
    {
        // Inspect only descriptor symlinks; do not reopen the source pathname or fork.
        var candidates = new List<int>();
        foreach (var entry in Directory.EnumerateFiles("/proc/self/fd"))
        {
            string? target;
            try { target = new FileInfo(entry).LinkTarget; }
            catch (IOException) { continue; } // unrelated descriptors may close during enumeration
            if (string.Equals(target, Source, StringComparison.Ordinal))
                candidates.Add(int.Parse(Path.GetFileName(entry), System.Globalization.CultureInfo.InvariantCulture));
        }

        var descriptor = Assert.Single(candidates);
        // The paused copy owns this descriptor throughout dup; this wrapper cannot close it.
        using var borrowed = new SafeFileHandle((IntPtr)descriptor, ownsHandle: false);
        var duplicate = DuplicateDescriptor(borrowed);
        Assert.True(duplicate >= 0, "dup of the owned paused-read descriptor failed.");
        return new SafeFileHandle((IntPtr)duplicate, ownsHandle: true);
    }

    [DllImport("libc", EntryPoint = "dup", SetLastError = true)]
    private static extern int DuplicateDescriptor(SafeFileHandle descriptor);

    private static string CreateRoot()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "coding-agent-lock-release-478-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        return root;
    }

    public void Dispose()
    {
        var root = Path.GetFullPath(_root);
        Assert.True(SafePathGuard.IsContained(root, Path.GetFullPath(Path.GetTempPath())));
        Assert.StartsWith("coding-agent-lock-release-478-", Path.GetFileName(root), StringComparison.Ordinal);
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private sealed class LinuxReadLockTheoryAttribute : TheoryAttribute
    {
        public LinuxReadLockTheoryAttribute()
        {
            if (!OperatingSystem.IsLinux())
                Skip = "Requires Linux descriptor-alias and /proc/self/fd semantics; portable lifecycle cases still run.";
        }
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
            if (fail) throw new IOException("OwnedSynthetic478DestinationFailure");
        }
    }
}
