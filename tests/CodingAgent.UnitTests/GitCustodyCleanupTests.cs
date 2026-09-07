using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class GitCustodyCleanupTests
{
    private static string LockPath => Path.Combine(Path.GetTempPath(), "custody-observation", "HEAD.lock");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EnsureLockAbsent_AcceptsOnlyMissingLeafWithOrdinaryParents(bool directoryNotFound)
    {
        var probes = new List<string>();
        GitCustodyCleanup.EnsureLockAbsent(LockPath, path =>
        {
            probes.Add(path);
            if (path == LockPath)
            {
                if (directoryNotFound) throw new DirectoryNotFoundException();
                throw new FileNotFoundException();
            }
            return FileAttributes.Directory;
        });
        Assert.Equal(1, probes.Count(path => path == LockPath));
        Assert.Equal(2, probes.Count(path => path == Path.GetDirectoryName(LockPath)));
        Assert.Equal(Path.GetPathRoot(LockPath), probes[0]);
    }

    [Theory]
    [InlineData(FileAttributes.Normal)]
    [InlineData(FileAttributes.Directory)]
    [InlineData(FileAttributes.ReparsePoint)]
    [InlineData(FileAttributes.Directory | FileAttributes.ReparsePoint)]
    public void EnsureLockAbsent_RejectsAnyExistingLeaf(FileAttributes leaf)
    {
        Assert.Throws<GitWorktreeCustodyLostException>(() => GitCustodyCleanup.EnsureLockAbsent(
            LockPath, path => path == LockPath ? leaf : FileAttributes.Directory));
    }

    public static TheoryData<Exception> ObservationFailures => new()
    {
        new UnauthorizedAccessException("denied"),
        new IOException("unavailable"),
        new System.Security.SecurityException("security"),
        new NotSupportedException("namespace"),
        new ArgumentException("invalid"),
        new PathTooLongException("length")
    };

    [Theory]
    [MemberData(nameof(ObservationFailures))]
    public void EnsureLockAbsent_RejectsIndeterminateLeafAndRetainsCause(Exception failure)
    {
        var result = Assert.Throws<GitWorktreeCustodyLostException>(() => GitCustodyCleanup.EnsureLockAbsent(
            LockPath, path => path == LockPath ? throw failure : FileAttributes.Directory));
        Assert.Same(failure, result.InnerException);
    }

    [Theory]
    [InlineData(FileAttributes.Normal)]
    [InlineData(FileAttributes.Directory | FileAttributes.ReparsePoint)]
    public void EnsureLockAbsent_RejectsNonDirectoryOrRedirectedParentBeforeLeafProbe(FileAttributes parentAttributes)
    {
        var leafProbed = false;
        Assert.Throws<GitWorktreeCustodyLostException>(() => GitCustodyCleanup.EnsureLockAbsent(LockPath, path =>
        {
            if (path == LockPath) leafProbed = true;
            return path == Path.GetDirectoryName(LockPath) ? parentAttributes : FileAttributes.Directory;
        }));
        Assert.False(leafProbed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EnsureLockAbsent_MissingParentIsNotSuccessfulCleanup(bool afterLeafProbe)
    {
        var leafProbed = false;
        Assert.Throws<GitWorktreeCustodyLostException>(() => GitCustodyCleanup.EnsureLockAbsent(LockPath, path =>
        {
            if (path == LockPath)
            {
                leafProbed = true;
                throw new FileNotFoundException();
            }
            if (path == Path.GetDirectoryName(LockPath) && (!afterLeafProbe || leafProbed))
                throw new DirectoryNotFoundException();
            return FileAttributes.Directory;
        }));
        Assert.Equal(afterLeafProbe, leafProbed);
    }

    [Fact]
    public void EnsureLockAbsent_RejectsParentRedirectedDuringLeafProbe()
    {
        var leafProbed = false;
        Assert.Throws<GitWorktreeCustodyLostException>(() => GitCustodyCleanup.EnsureLockAbsent(LockPath, path =>
        {
            if (path == LockPath)
            {
                leafProbed = true;
                throw new FileNotFoundException();
            }
            return leafProbed ? FileAttributes.Directory | FileAttributes.ReparsePoint : FileAttributes.Directory;
        }));
    }

    [Fact]
    public void EnsureLockAbsent_RejectsRelativePathBeforeProbe()
    {
        var probed = false;
        Assert.Throws<GitWorktreeCustodyLostException>(() => GitCustodyCleanup.EnsureLockAbsent("HEAD.lock", _ =>
        {
            probed = true;
            return FileAttributes.Normal;
        }));
        Assert.False(probed);
    }

    [Fact]
    public async Task StopAndVerifyAsync_VerifiesAfterSuccessfulStop()
    {
        var events = new List<string>();
        await GitCustodyCleanup.StopAndVerifyAsync(() =>
        {
            events.Add("stop");
            return Task.CompletedTask;
        }, () => events.Add("verify"));
        Assert.Equal(new[] { "stop", "verify" }, events);
    }

    [Fact]
    public async Task StopAndVerifyAsync_VerifiesDespiteStopFailureAndPreservesIt()
    {
        var stopFailure = new IOException("stop");
        var verified = false;
        var result = await Assert.ThrowsAsync<IOException>(() => GitCustodyCleanup.StopAndVerifyAsync(
            () => Task.FromException(stopFailure), () => verified = true));
        Assert.True(verified);
        Assert.Same(stopFailure, result);
    }

    [Fact]
    public async Task StopAndVerifyAsync_SuccessfulStopCannotHideFailedPostcondition()
    {
        var failure = new GitWorktreeCustodyLostException("stale lock");
        var result = await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() => GitCustodyCleanup.StopAndVerifyAsync(
            () => Task.CompletedTask, () => throw failure));
        Assert.Same(failure, result);
    }

    [Fact]
    public async Task StopAndVerifyAsync_PreservesBothFailures()
    {
        var stopFailure = new IOException("stop");
        var verificationFailure = new GitWorktreeCustodyLostException("stale lock");
        var result = await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() => GitCustodyCleanup.StopAndVerifyAsync(
            () => Task.FromException(stopFailure), () => throw verificationFailure));
        var evidence = Assert.IsType<AggregateException>(result.InnerException);
        Assert.Equal(new Exception[] { stopFailure, verificationFailure }, evidence.InnerExceptions);
    }

    [Fact]
    public async Task AfterFailedAcquireAsync_SuccessfulCleanupAllowsOriginalRethrow()
    {
        var cleaned = false;
        await GitCustodyCleanup.AfterFailedAcquireAsync(new IOException("acquire"), () =>
        {
            cleaned = true;
            return Task.CompletedTask;
        });
        Assert.True(cleaned);
    }

    [Fact]
    public async Task AfterFailedAcquireAsync_PreservesAcquireAndCleanupFailuresInUnavailableCategory()
    {
        var acquisitionFailure = new GitWorktreeCustodyUnavailableException("acquire");
        var cleanupFailure = new IOException("cleanup");
        var result = await Assert.ThrowsAsync<GitWorktreeCustodyUnavailableException>(() =>
            GitCustodyCleanup.AfterFailedAcquireAsync(acquisitionFailure, () => Task.FromException(cleanupFailure)));
        var evidence = Assert.IsType<AggregateException>(result.InnerException);
        Assert.Equal(new Exception[] { acquisitionFailure, cleanupFailure }, evidence.InnerExceptions);
    }

    [Fact]
    public async Task AfterFailedAcquireAsync_PreservesCancellationPriorityAndTokenWithCleanupEvidence()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var acquisitionFailure = new OperationCanceledException(cancellation.Token);
        var cleanupFailure = new IOException("cleanup");
        var result = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            GitCustodyCleanup.AfterFailedAcquireAsync(acquisitionFailure, () => Task.FromException(cleanupFailure)));
        Assert.Equal(cancellation.Token, result.CancellationToken);
        var evidence = Assert.IsType<AggregateException>(result.InnerException);
        Assert.Equal(new Exception[] { acquisitionFailure, cleanupFailure }, evidence.InnerExceptions);
    }

    [Fact]
    public async Task AfterFailedAcquireAsync_PreservesFencingPriorityWithCleanupEvidence()
    {
        var acquisitionFailure = new ProjectLockLeaseLostException("fenced");
        var cleanupFailure = new IOException("cleanup");
        var result = await Assert.ThrowsAsync<ProjectLockLeaseLostException>(() =>
            GitCustodyCleanup.AfterFailedAcquireAsync(acquisitionFailure, () => Task.FromException(cleanupFailure)));
        var evidence = Assert.IsType<AggregateException>(result.InnerException);
        Assert.Equal(new Exception[] { acquisitionFailure, cleanupFailure }, evidence.InnerExceptions);
    }
}
