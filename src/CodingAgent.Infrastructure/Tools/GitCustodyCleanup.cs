using System.Runtime.ExceptionServices;
using CodingAgent.Application.Abstractions;

namespace CodingAgent.Infrastructure.Tools;

/// <summary>
/// Observes cleanup only; never removes a Git lock whose current ownership may be unknown.
/// A stopped process is not proof that its lock disappeared. Ambiguous filesystem observations
/// are failures, and cancellation/fencing remain the primary acquisition failure category.
/// </summary>
internal static class GitCustodyCleanup
{
    internal static void EnsureLockAvailable(string path)
    {
        try
        {
            EnsureLockAbsent(path);
        }
        catch (GitWorktreeCustodyLostException exception)
        {
            throw new GitWorktreeCustodyUnavailableException(
                "Git custody cannot start while an existing lock is present or lock absence cannot be proved.",
                exception);
        }
    }

    internal static void EnsureLockAbsent(string path, Func<string, FileAttributes>? readAttributes = null)
    {
        readAttributes ??= File.GetAttributes;
        try
        {
            if (!Path.IsPathFullyQualified(path))
                throw new IOException("Git custody lock path must be absolute.");
            var fullPath = Path.GetFullPath(path);
            var parents = new Stack<string>();
            var parent = Path.GetDirectoryName(fullPath);
            if (parent is null)
                throw new IOException("Git custody lock must have a parent directory.");
            while (parent is not null)
            {
                parents.Push(parent);
                parent = Path.GetDirectoryName(parent);
            }

            // Check from root to leaf before probing the lock. A missing/redirected parent is
            // not evidence that the lock in the original repository namespace was cleaned up.
            VerifyParents(parents, readAttributes);
            try
            {
                _ = readAttributes(fullPath);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // Do not accept ENOENT caused by a parent disappearing or becoming a link
                // during the leaf probe. This is conservative observation, not an atomic FS lock.
                VerifyParents(parents, readAttributes);
                return;
            }
            throw new GitWorktreeCustodyLostException("Git custody cleanup left a lock namespace entry present.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            throw new GitWorktreeCustodyLostException("Git custody lock absence could not be proved.", exception);
        }
    }

    private static void VerifyParents(IEnumerable<string> parents, Func<string, FileAttributes> readAttributes)
    {
        foreach (var parent in parents)
        {
            var attributes = readAttributes(parent);
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Git custody lock parent is not an ordinary directory.");
        }
    }

    internal static async Task StopAndVerifyAsync(Func<Task> stop, Action verifyAbsent)
    {
        Exception? stopFailure = null;
        try
        {
            await stop();
        }
        catch (Exception exception)
        {
            stopFailure = exception;
        }

        try
        {
            verifyAbsent();
        }
        catch (Exception verificationFailure) when (stopFailure is not null)
        {
            throw new GitWorktreeCustodyLostException(
                "Git custody transaction stop and lock cleanup both failed.",
                new AggregateException(stopFailure, verificationFailure));
        }

        if (stopFailure is not null)
            ExceptionDispatchInfo.Capture(stopFailure).Throw();
    }

    internal static async Task AfterFailedAcquireAsync(Exception acquisitionFailure, Func<Task> cleanup)
    {
        try
        {
            // Cleanup is deliberately not cancelled by the failed acquisition's token.
            await cleanup();
        }
        catch (Exception cleanupFailure)
        {
            var evidence = new AggregateException(acquisitionFailure, cleanupFailure);
            const string message = "Git custody acquisition failed and cleanup could not be confirmed.";
            if (acquisitionFailure is OperationCanceledException cancelled)
                throw new OperationCanceledException(message, evidence, cancelled.CancellationToken);
            if (acquisitionFailure is ProjectLockLeaseLostException)
                throw new ProjectLockLeaseLostException(message, evidence);
            throw new GitWorktreeCustodyUnavailableException(message, evidence);
        }
    }
}
