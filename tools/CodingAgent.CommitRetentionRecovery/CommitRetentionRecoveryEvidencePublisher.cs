namespace CodingAgent.CommitRetentionRecovery;

internal interface ICommitRetentionRecoveryEvidencePublisher
{
    CommitRetentionRecoveryEvidenceTarget ValidateTarget(string path);

    Task PublishAsync(
        CommitRetentionRecoveryEvidenceTarget target,
        CommitRetentionRecoveryEvidence evidence,
        CancellationToken cancellationToken);
}

internal sealed class CommitRetentionRecoveryEvidencePublicationException(
    string code) : IOException(code)
{
    internal string Code { get; } = code;
}

internal sealed class CommitRetentionRecoveryEvidencePublisher :
    ICommitRetentionRecoveryEvidencePublisher
{
    public CommitRetentionRecoveryEvidenceTarget ValidateTarget(string path)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path))
            {
                throw new CommitRetentionRecoveryEvidencePublicationException(
                    "EvidencePathMustBeAbsolute");
            }

            var fullPath = Path.GetFullPath(path);
            if (!PathEquals(
                    Path.TrimEndingDirectorySeparator(fullPath),
                    Path.TrimEndingDirectorySeparator(path)))
            {
                throw new CommitRetentionRecoveryEvidencePublicationException(
                    "EvidencePathMustBeCanonical");
            }

            var parent = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent))
            {
                throw new CommitRetentionRecoveryEvidencePublicationException(
                    "EvidenceParentMissing");
            }
            if (File.Exists(fullPath) ||
                Directory.Exists(fullPath) ||
                HasLinkEntry(fullPath))
            {
                throw new CommitRetentionRecoveryEvidencePublicationException(
                    "EvidenceTargetAlreadyExists");
            }

            return CommitRetentionRecoveryFileSafety.ValidateEvidenceTarget(fullPath);
        }
        catch (CommitRetentionRecoveryEvidencePublicationException)
        {
            throw;
        }
        catch (DirectoryNotFoundException)
        {
            throw new CommitRetentionRecoveryEvidencePublicationException(
                "EvidenceParentMissing");
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or NotSupportedException or
            PlatformNotSupportedException or ArgumentException)
        {
            throw new CommitRetentionRecoveryEvidencePublicationException(
                "EvidencePathUnsafe");
        }
    }

    public async Task PublishAsync(
        CommitRetentionRecoveryEvidenceTarget target,
        CommitRetentionRecoveryEvidence evidence,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(evidence);

        var temporaryPath = CommitRetentionRecoveryFileSafety.CreateTemporaryEvidencePath(
            target.ParentPath);
        var bytes = CommitRetentionRecoveryJson.SerializeEvidence(evidence);
        CommitRetentionRecoveryPathIdentity? temporaryIdentity = null;

        try
        {
            RevalidateTarget(target);
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 16 * 1024,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                temporaryIdentity =
                    CommitRetentionRecoveryFileSafety.InspectCreatedRegularFile(
                        stream.SafeFileHandle,
                        temporaryPath);
                RevalidateTarget(target);
                await stream.WriteAsync(bytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            RevalidateTarget(target);
            File.Move(temporaryPath, target.FullPath, overwrite: false);
            CommitRetentionRecoveryFileSafety.VerifyPublishedEvidence(
                target,
                temporaryIdentity ?? throw new IOException(
                    "The evidence temporary-file identity was not captured."),
                bytes,
                cancellationToken);
            temporaryIdentity = null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (CommitRetentionRecoveryEvidencePublicationException)
        {
            throw;
        }
        catch (IOException)
        {
            throw new CommitRetentionRecoveryEvidencePublicationException(
                "EvidenceAtomicPublicationFailed");
        }
        catch (UnauthorizedAccessException)
        {
            throw new CommitRetentionRecoveryEvidencePublicationException(
                "EvidenceAtomicPublicationFailed");
        }
        catch (NotSupportedException)
        {
            throw new CommitRetentionRecoveryEvidencePublicationException(
                "EvidenceAtomicPublicationFailed");
        }
        finally
        {
            CommitRetentionRecoveryFileSafety.TryDeleteOwnedTemporaryFile(
                temporaryPath,
                temporaryIdentity);
        }
    }

    private static void RevalidateTarget(CommitRetentionRecoveryEvidenceTarget target)
    {
        try
        {
            CommitRetentionRecoveryFileSafety.RevalidateEvidenceTarget(target);
        }
        catch (IOException) when (
            File.Exists(target.FullPath) ||
            Directory.Exists(target.FullPath) ||
            HasLinkEntry(target.FullPath))
        {
            throw new CommitRetentionRecoveryEvidencePublicationException(
                "EvidenceTargetAlreadyExists");
        }
    }

    private static bool HasLinkEntry(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget is not null ||
                new DirectoryInfo(path).LinkTarget is not null;
        }
        catch (Exception exception) when (
            exception is FileNotFoundException or DirectoryNotFoundException or IOException or
            UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool PathEquals(string left, string right) =>
        string.Equals(
            left,
            right,
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);
}
