namespace CodingAgent.Evaluation;

internal sealed record EvaluationArtifactPublicationOptions(
    string ArtifactName,
    string OutputParentRole,
    string TemporaryPrefix,
    long MaximumBytes);

internal static class EvaluationArtifactPublisher
{
    internal static void ValidateDestination(
        string outputPath,
        EvaluationArtifactPublicationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);
        var output = NormalizeOutputPath(outputPath);
        var parent = GetParent(output, options.ArtifactName);
        InspectNearestExistingDirectory(parent, options);
        EnsureDestinationAbsent(output, options, appearedDuringPublication: false);
    }

    internal static async Task PublishAsync(
        string outputPath,
        ReadOnlyMemory<byte> content,
        EvaluationArtifactPublicationOptions options,
        CancellationToken cancellationToken,
        Func<string, string, CancellationToken, ValueTask>? beforePublish = null,
        Func<string, string, CancellationToken, ValueTask>? afterPublish = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);
        if (content.IsEmpty || content.Length > options.MaximumBytes)
            throw new InvalidOperationException(
                $"{options.ArtifactName} must contain 1-{options.MaximumBytes} bytes.");

        var output = NormalizeOutputPath(outputPath);
        var parent = GetParent(output, options.ArtifactName);
        ValidateDestination(output, options);
        Directory.CreateDirectory(parent);
        var parentIdentity = InspectOutputDirectory(parent, options);
        EnsureDestinationAbsent(output, options, appearedDuringPublication: false);

        var temporary = Path.Combine(parent, $"{options.TemporaryPrefix}{Guid.NewGuid():N}.tmp");
        EvaluationFixtureRegistryVerifier.StableFileRead? stagedRead = null;
        try
        {
            await WriteNewFileDurablyAsync(temporary, content, cancellationToken);
            stagedRead = await ReadPublicationFileAsync(
                temporary,
                parent,
                options,
                captureBytes: true,
                cancellationToken);
            EnsureExpectedBytes(stagedRead, content.Span, options, "staged");

            if (beforePublish is not null)
                await beforePublish(temporary, output, cancellationToken);

            EnsureSameDirectory(parentIdentity, InspectOutputDirectory(parent, options), options);
            var finalStagedRead = await ReadPublicationFileAsync(
                temporary,
                parent,
                options,
                captureBytes: true,
                cancellationToken);
            EnsureSameFile(
                stagedRead,
                finalStagedRead,
                $"{options.ArtifactName} staging file changed before publication.");
            EnsureExpectedBytes(finalStagedRead, content.Span, options, "staged");
            EnsureDestinationAbsent(output, options, appearedDuringPublication: true);

            File.Move(temporary, output, overwrite: false);

            EnsureSameDirectory(parentIdentity, InspectOutputDirectory(parent, options), options);
            var publishedRead = await ReadPublicationFileAsync(
                output,
                parent,
                options,
                captureBytes: true,
                cancellationToken);
            EnsureSameFile(
                stagedRead,
                publishedRead,
                $"Published {options.ArtifactName.ToLowerInvariant()} identity or content changed.");
            EnsureExpectedBytes(publishedRead, content.Span, options, "published");

            if (afterPublish is not null)
                await afterPublish(temporary, output, cancellationToken);
        }
        finally
        {
            await DeleteOwnedTemporaryFileAsync(temporary, parent, parentIdentity, stagedRead, options);
        }
    }

    private static async Task WriteNewFileDurablyAsync(
        string path,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 64 * 1024,
            Options = FileOptions.Asynchronous | FileOptions.WriteThrough
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        await using var stream = new FileStream(path, options);
        await stream.WriteAsync(content, cancellationToken);
        await stream.FlushAsync(cancellationToken);
        stream.Flush(flushToDisk: true);
    }

    private static async Task<EvaluationFixtureRegistryVerifier.StableFileRead> ReadPublicationFileAsync(
        string path,
        string parent,
        EvaluationArtifactPublicationOptions options,
        bool captureBytes,
        CancellationToken cancellationToken)
    {
        try
        {
            return await EvaluationFixtureRegistryVerifier.ReadStableFileAsync(
                path,
                parent,
                options.MaximumBytes,
                captureBytes,
                beforeStableReread: null,
                cancellationToken);
        }
        catch (EvaluationInputException exception)
        {
            throw new IOException(
                $"{options.ArtifactName} publication could not verify a stable regular file.",
                exception);
        }
    }

    private static void EnsureSameFile(
        EvaluationFixtureRegistryVerifier.StableFileRead expected,
        EvaluationFixtureRegistryVerifier.StableFileRead actual,
        string message)
    {
        if (!string.Equals(expected.Identity, actual.Identity, StringComparison.Ordinal) ||
            expected.Length != actual.Length ||
            !string.Equals(expected.Sha256, actual.Sha256, StringComparison.Ordinal))
        {
            throw new IOException(message);
        }
    }

    private static void EnsureExpectedBytes(
        EvaluationFixtureRegistryVerifier.StableFileRead read,
        ReadOnlySpan<byte> expected,
        EvaluationArtifactPublicationOptions options,
        string stage)
    {
        if (read.Bytes is null || !expected.SequenceEqual(read.Bytes))
            throw new IOException(
                $"The {stage} {options.ArtifactName.ToLowerInvariant()} bytes differ from the generated artifact.");
    }

    private static void InspectNearestExistingDirectory(
        string path,
        EvaluationArtifactPublicationOptions options)
    {
        var current = path;
        while (true)
        {
            if (Directory.Exists(current))
            {
                _ = InspectOutputDirectory(current, options);
                return;
            }
            if (File.Exists(current))
                throw new InvalidOperationException(
                    $"{options.ArtifactName} output parent traverses a regular file.");
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrWhiteSpace(parent) || PathEquals(parent, current))
                throw new InvalidOperationException(
                    $"{options.ArtifactName} output has no existing directory ancestor.");
            current = parent;
        }
    }

    private static EvaluationFixtureRegistryVerifier.StableDirectoryRead InspectOutputDirectory(
        string path,
        EvaluationArtifactPublicationOptions options)
    {
        try
        {
            return EvaluationFixtureRegistryVerifier.InspectStableDirectory(path, options.OutputParentRole);
        }
        catch (EvaluationInputException exception)
        {
            throw new InvalidOperationException(
                $"{options.ArtifactName} output directory is not a stable, canonical non-link directory.",
                exception);
        }
    }

    private static void EnsureSameDirectory(
        EvaluationFixtureRegistryVerifier.StableDirectoryRead expected,
        EvaluationFixtureRegistryVerifier.StableDirectoryRead actual,
        EvaluationArtifactPublicationOptions options)
    {
        if (!string.Equals(expected.Identity, actual.Identity, StringComparison.Ordinal) ||
            !PathEquals(expected.CanonicalPath, actual.CanonicalPath))
        {
            throw new IOException($"{options.ArtifactName} output directory changed during publication.");
        }
    }

    private static void EnsureDestinationAbsent(
        string output,
        EvaluationArtifactPublicationOptions options,
        bool appearedDuringPublication)
    {
        if (!File.Exists(output) && !Directory.Exists(output)) return;
        var timing = appearedDuringPublication ? " appeared during publication" : " already exists";
        throw new InvalidOperationException(
            $"{options.ArtifactName} output{timing}; each attempt must use a unique output path and publication never overwrites artifacts.");
    }

    private static async Task DeleteOwnedTemporaryFileAsync(
        string temporary,
        string parent,
        EvaluationFixtureRegistryVerifier.StableDirectoryRead parentIdentity,
        EvaluationFixtureRegistryVerifier.StableFileRead? expected,
        EvaluationArtifactPublicationOptions options)
    {
        if (!File.Exists(temporary) ||
            !Path.GetFileName(temporary).StartsWith(options.TemporaryPrefix, StringComparison.Ordinal) ||
            !PathEquals(Path.GetDirectoryName(temporary) ?? string.Empty, parent))
        {
            return;
        }

        try
        {
            EnsureSameDirectory(parentIdentity, InspectOutputDirectory(parent, options), options);
            var current = await ReadPublicationFileAsync(
                temporary,
                parent,
                options,
                captureBytes: false,
                CancellationToken.None);
            if (expected is not null)
            {
                EnsureSameFile(
                    expected,
                    current,
                    $"{options.ArtifactName} staging cleanup identity changed.");
            }
            File.Delete(temporary);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Preserve anything whose ownership or containing directory can no longer be proven.
        }
    }

    private static void ValidateOptions(EvaluationArtifactPublicationOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ArtifactName) ||
            string.IsNullOrWhiteSpace(options.OutputParentRole) ||
            string.IsNullOrWhiteSpace(options.TemporaryPrefix) ||
            !options.TemporaryPrefix.StartsWith(".", StringComparison.Ordinal) ||
            options.MaximumBytes < 1)
        {
            throw new ArgumentException("Evaluation artifact publication options are invalid.", nameof(options));
        }
    }

    private static string NormalizeOutputPath(string outputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        return Path.GetFullPath(outputPath);
    }

    private static string GetParent(string outputPath, string artifactName) =>
        Path.GetDirectoryName(outputPath)
        ?? throw new InvalidOperationException($"{artifactName} output must have a parent directory.");

    private static bool PathEquals(string left, string right) =>
        string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
