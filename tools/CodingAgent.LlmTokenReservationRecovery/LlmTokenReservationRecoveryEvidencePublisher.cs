namespace CodingAgent.LlmTokenReservationRecovery;

internal interface ILlmTokenReservationRecoveryEvidencePublisher
{
    LlmTokenReservationRecoveryEvidenceTarget ValidateTarget(string path);

    Task PublishAsync(
        LlmTokenReservationRecoveryEvidenceTarget target,
        LlmTokenReservationRecoveryEvidence evidence,
        CancellationToken cancellationToken);
}

internal sealed class LlmTokenReservationRecoveryEvidencePublicationException(
    string code) : IOException(code)
{
    internal string Code { get; } = code;
}

internal sealed class LlmTokenReservationRecoveryEvidencePublisher :
    ILlmTokenReservationRecoveryEvidencePublisher
{
    public LlmTokenReservationRecoveryEvidenceTarget ValidateTarget(string path)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path))
            {
                throw new LlmTokenReservationRecoveryEvidencePublicationException(
                    "EvidencePathMustBeAbsolute");
            }

            var fullPath = Path.GetFullPath(path);
            if (!PathEquals(
                    Path.TrimEndingDirectorySeparator(fullPath),
                    Path.TrimEndingDirectorySeparator(path)))
            {
                throw new LlmTokenReservationRecoveryEvidencePublicationException(
                    "EvidencePathMustBeCanonical");
            }

            var parent = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent))
            {
                throw new LlmTokenReservationRecoveryEvidencePublicationException(
                    "EvidenceParentMissing");
            }
            if (File.Exists(fullPath) ||
                Directory.Exists(fullPath) ||
                HasLinkEntry(fullPath))
            {
                throw new LlmTokenReservationRecoveryEvidencePublicationException(
                    "EvidenceTargetAlreadyExists");
            }

            return LlmTokenReservationRecoveryFileSafety.ValidateEvidenceTarget(fullPath);
        }
        catch (LlmTokenReservationRecoveryEvidencePublicationException)
        {
            throw;
        }
        catch (DirectoryNotFoundException)
        {
            throw new LlmTokenReservationRecoveryEvidencePublicationException(
                "EvidenceParentMissing");
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or NotSupportedException or
            PlatformNotSupportedException or ArgumentException)
        {
            throw new LlmTokenReservationRecoveryEvidencePublicationException(
                "EvidencePathUnsafe");
        }
    }

    public async Task PublishAsync(
        LlmTokenReservationRecoveryEvidenceTarget target,
        LlmTokenReservationRecoveryEvidence evidence,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(evidence);

        var temporaryPath = LlmTokenReservationRecoveryFileSafety.CreateTemporaryEvidencePath(
            target.ParentPath);
        var bytes = LlmTokenReservationRecoveryJson.SerializeEvidence(evidence);
        LlmTokenReservationRecoveryPathIdentity? temporaryIdentity = null;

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
                    LlmTokenReservationRecoveryFileSafety.InspectCreatedRegularFile(
                        stream.SafeFileHandle,
                        temporaryPath);
                RevalidateTarget(target);
                await stream.WriteAsync(bytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            RevalidateTarget(target);
            File.Move(temporaryPath, target.FullPath, overwrite: false);
            LlmTokenReservationRecoveryFileSafety.VerifyPublishedEvidence(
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
        catch (LlmTokenReservationRecoveryEvidencePublicationException)
        {
            throw;
        }
        catch (IOException)
        {
            throw new LlmTokenReservationRecoveryEvidencePublicationException(
                "EvidenceAtomicPublicationFailed");
        }
        catch (UnauthorizedAccessException)
        {
            throw new LlmTokenReservationRecoveryEvidencePublicationException(
                "EvidenceAtomicPublicationFailed");
        }
        catch (NotSupportedException)
        {
            throw new LlmTokenReservationRecoveryEvidencePublicationException(
                "EvidenceAtomicPublicationFailed");
        }
        finally
        {
            LlmTokenReservationRecoveryFileSafety.TryDeleteOwnedTemporaryFile(
                temporaryPath,
                temporaryIdentity);
        }
    }

    private static void RevalidateTarget(LlmTokenReservationRecoveryEvidenceTarget target)
    {
        try
        {
            LlmTokenReservationRecoveryFileSafety.RevalidateEvidenceTarget(target);
        }
        catch (IOException) when (
            File.Exists(target.FullPath) ||
            Directory.Exists(target.FullPath) ||
            HasLinkEntry(target.FullPath))
        {
            throw new LlmTokenReservationRecoveryEvidencePublicationException(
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
