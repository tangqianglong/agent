namespace CodingAgent.Infrastructure.Workspaces;

/// <summary>
/// Deletes a quarantined workspace without recursive managed call frames and does not report success
/// until the filesystem namespace confirms that the root is absent.
/// </summary>
internal static class WorkspaceTreeDeletion
{
    internal const string DeletionPostconditionFailedMessage =
        "Workspace tree deletion returned without proving that the root is absent.";
    internal static readonly TimeSpan DeletionPostconditionTimeout = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan DeletionPostconditionPollInterval = TimeSpan.FromMilliseconds(25);

    private static readonly EnumerationOptions ChildEnumerationOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        ReturnSpecialDirectories = false,
        AttributesToSkip = 0
    };

    public static async Task DeleteAsync(string root, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        cancellationToken.ThrowIfCancellationRequested();

        DeleteTreeIterative(normalizedRoot, cancellationToken);
        await VerifyDeletionPostconditionAsync(
            normalizedRoot,
            PathExists,
            static (delay, token) => new ValueTask(Task.Delay(delay, TimeProvider.System, token)),
            TimeProvider.System,
            DeletionPostconditionTimeout,
            DeletionPostconditionPollInterval,
            cancellationToken);
    }

    internal static async Task VerifyDeletionPostconditionAsync(
        string root,
        Func<string, bool> pathExists,
        Func<TimeSpan, CancellationToken, ValueTask> delay,
        TimeProvider timeProvider,
        TimeSpan timeout,
        TimeSpan pollInterval,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(pathExists);
        ArgumentNullException.ThrowIfNull(delay);
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        if (pollInterval <= TimeSpan.Zero || pollInterval > timeout)
            throw new ArgumentOutOfRangeException(nameof(pollInterval));

        var started = timeProvider.GetTimestamp();
        Exception? lastProbeFailure = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool exists;
            try
            {
                exists = pathExists(root);
                lastProbeFailure = null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // An inaccessible or indeterminate namespace entry is not proof of deletion.
                exists = true;
                lastProbeFailure = exception;
            }

            if (!exists) return;

            var elapsed = timeProvider.GetElapsedTime(started, timeProvider.GetTimestamp());
            if (elapsed >= timeout)
            {
                throw new IOException(
                    $"{DeletionPostconditionFailedMessage} Root: '{root}'.",
                    lastProbeFailure);
            }

            var remaining = timeout - elapsed;
            await delay(remaining < pollInterval ? remaining : pollInterval, cancellationToken);
        }
    }

    private static void DeleteTreeIterative(string root, CancellationToken cancellationToken)
    {
        var frames = new Stack<DirectoryFrame>();
        try
        {
            TryEnterDirectory(root, isRoot: true, frames);
            while (frames.TryPeek(out var frame))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!frame.Entries.MoveNext())
                {
                    frames.Pop();
                    frame.Dispose();
                    DeleteDirectoryEntry(frame.Path, frame.IsRoot);
                    continue;
                }

                DeleteOrEnterEntry(frame.Entries.Current, frames, cancellationToken);
            }
        }
        finally
        {
            while (frames.TryPop(out var frame)) frame.Dispose();
        }
    }

    private static void DeleteOrEnterEntry(
        string path,
        Stack<DirectoryFrame> frames,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var attributes = GetAttributesOrNull(path);
        if (attributes is null) return;

        if ((attributes.Value & FileAttributes.ReparsePoint) != 0)
        {
            DeleteReparsePoint(path, attributes.Value);
            return;
        }

        if ((attributes.Value & FileAttributes.Directory) != 0)
        {
            TryEnterDirectory(path, isRoot: false, frames);
            return;
        }

        if ((attributes.Value & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attributes.Value & ~FileAttributes.ReadOnly);
        TryDeleteFile(path);
    }

    private static bool TryEnterDirectory(
        string path,
        bool isRoot,
        Stack<DirectoryFrame> frames)
    {
        var attributes = GetAttributesOrNull(path);
        if (attributes is null) return false;
        if ((attributes.Value & FileAttributes.Directory) == 0)
            throw new IOException("Cleanup target changed from a directory to a file.");
        if ((attributes.Value & FileAttributes.ReparsePoint) != 0)
        {
            if (isRoot)
                throw new UnauthorizedAccessException("Workspace cleanup root was replaced by a reparse point.");
            TryDeleteDirectory(path);
            return false;
        }

        var entries = Directory
            .EnumerateFileSystemEntries(path, "*", ChildEnumerationOptions)
            .GetEnumerator();
        frames.Push(new DirectoryFrame(path, isRoot, entries));
        return true;
    }

    private static void DeleteDirectoryEntry(string path, bool isRoot)
    {
        var attributes = GetAttributesOrNull(path);
        if (attributes is null) return;
        if ((attributes.Value & FileAttributes.Directory) == 0)
            throw new IOException("Cleanup target changed from a directory to a file.");
        if ((attributes.Value & FileAttributes.ReparsePoint) != 0 && isRoot)
            throw new UnauthorizedAccessException("Workspace cleanup root was replaced by a reparse point.");
        TryDeleteDirectory(path);
    }

    private static void DeleteReparsePoint(string path, FileAttributes attributes)
    {
        if ((attributes & FileAttributes.Directory) != 0) TryDeleteDirectory(path);
        else TryDeleteFile(path);
    }

    private static bool PathExists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static FileAttributes? GetAttributesOrNull(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (FileNotFoundException)
        {
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: false);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private sealed class DirectoryFrame(
        string path,
        bool isRoot,
        IEnumerator<string> entries) : IDisposable
    {
        public string Path { get; } = path;
        public bool IsRoot { get; } = isRoot;
        public IEnumerator<string> Entries { get; } = entries;

        public void Dispose() => Entries.Dispose();
    }
}
