using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Application.Evaluation;
using CodingAgent.Domain.Models;

namespace CodingAgent.Evaluation;

public static class EvaluationCommand
{
    public const int SuccessExitCode = 0;
    public const int UsageErrorExitCode = 2;
    public const int InvalidInputExitCode = 3;
    public const int ThresholdFailureExitCode = 4;
    public const int ReadWriteFailureExitCode = 5;
    public const long MaximumSuiteBytes = 1 * 1024 * 1024;
    public const long MaximumJobFileBytes = 32 * 1024 * 1024;
    public const long MaximumJobInputBytes = 512 * 1024 * 1024;

    private static readonly JsonSerializerOptions InputJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonSerializerOptions StrictSuiteJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonDocumentOptions StrictDocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 128
    };
    private static readonly JsonSerializerOptions OutputJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (args.Count > 0 && args[0].Equals("gate", StringComparison.OrdinalIgnoreCase))
            return await RunGateAsync(args.Skip(1).ToArray(), output, error, cancellationToken);
        if (args.Count > 0 && args[0].Equals("publish-registry", StringComparison.OrdinalIgnoreCase))
            return await RunPublishRegistryAsync(args.Skip(1).ToArray(), output, error, cancellationToken);

        return await RunLegacySummaryAsync(args, output, error, cancellationToken);
    }

    private static async Task<int> RunPublishRegistryAsync(
        IReadOnlyList<string> args,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        if (!TryParsePublishRegistryOptions(args, out var options, out var parseError))
        {
            await error.WriteLineAsync(parseError);
            await WritePublishRegistryUsageAsync(error);
            return UsageErrorExitCode;
        }

        if (options.ShowHelp)
        {
            await WritePublishRegistryUsageAsync(output);
            return SuccessExitCode;
        }

        try
        {
            var publication = await EvaluationFixtureRegistryPublisher.PublishAsync(
                options.FixtureRoot!,
                options.RegistryId!,
                options.RegistryVersion!,
                options.SuiteId!,
                options.SuiteVersion!,
                options.OutputPath!,
                cancellationToken);
            if (options.Json)
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(
                    new
                    {
                        schemaVersion = publication.Registry.SchemaVersion,
                        publication.Registry.RegistryId,
                        publication.Registry.RegistryVersion,
                        publication.Registry.SuiteId,
                        publication.Registry.SuiteVersion,
                        publication.Registry.TotalFiles,
                        publication.Registry.TotalBytes,
                        publication.Registry.FixtureDigest,
                        publication.RegistryArtifactSha256,
                        publication.OutputPath
                    },
                    OutputJsonOptions));
            }
            else
            {
                await WriteHumanRegistryPublicationAsync(publication, output);
            }
            return SuccessExitCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync("Evaluation fixture registry publication was cancelled.");
            return ReadWriteFailureExitCode;
        }
        catch (Exception exception) when (exception is EvaluationInputException or ArgumentException)
        {
            await error.WriteLineAsync($"Evaluation fixture registry input is invalid: {exception.Message}");
            return InvalidInputExitCode;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidOperationException or CryptographicException or PlatformNotSupportedException or OverflowException)
        {
            await error.WriteLineAsync($"Evaluation fixture registry publication failed: {exception.Message}");
            return ReadWriteFailureExitCode;
        }
    }

    private static async Task<int> RunGateAsync(
        IReadOnlyList<string> args,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        if (!TryParseGateOptions(args, out var options, out var parseError))
        {
            await error.WriteLineAsync(parseError);
            await WriteGateUsageAsync(error);
            return UsageErrorExitCode;
        }

        if (options.ShowHelp)
        {
            await WriteGateUsageAsync(output);
            return SuccessExitCode;
        }

        try
        {
            var jobsDirectory = Path.GetFullPath(options.JobsDirectory!);
            var suitePath = Path.GetFullPath(options.SuitePath!);
            var fixtureRoot = Path.GetFullPath(options.FixtureRoot!);
            var fixtureRegistryPath = Path.GetFullPath(options.FixtureRegistryPath!);
            var outputPath = Path.GetFullPath(options.OutputPath!);
            if (IsWithin(outputPath, jobsDirectory))
                throw new InvalidOperationException("Evaluation evidence output must be outside the immutable job input directory.");
            if (IsWithin(outputPath, fixtureRoot))
                throw new InvalidOperationException("Evaluation evidence output must be outside the immutable fixture root.");
            if (PathEquals(outputPath, suitePath) || PathEquals(outputPath, fixtureRegistryPath))
                throw new InvalidOperationException("Evaluation evidence output must not overwrite reviewed input artifacts.");
            if (PathEquals(suitePath, fixtureRegistryPath))
                throw new InvalidOperationException("Evaluation suite and fixture registry must be distinct artifacts.");
            if (IsWithin(suitePath, fixtureRoot) || IsWithin(fixtureRegistryPath, fixtureRoot))
                throw new InvalidOperationException("Reviewed suite and registry artifacts must be outside the immutable fixture root.");
            if (IsWithin(jobsDirectory, fixtureRoot) || IsWithin(fixtureRoot, jobsDirectory))
                throw new InvalidOperationException("Job input and fixture roots must not overlap.");
            EvaluationEvidencePublisher.ValidateDestination(outputPath);

            var suiteRead = await EvaluationFixtureRegistryVerifier.ReadStableFileAsync(
                suitePath,
                root: null,
                MaximumSuiteBytes,
                captureBytes: true,
                beforeStableReread: null,
                cancellationToken);
            var suiteBytes = suiteRead.Bytes
                ?? throw new InvalidOperationException("Evaluation suite bytes were not captured.");
            using var suiteDocument = JsonDocument.Parse(suiteBytes, StrictDocumentOptions);
            EnsureNoDuplicateProperties(suiteDocument.RootElement, "$");
            var suite = suiteDocument.RootElement.Deserialize<AgentEvaluationSuite>(StrictSuiteJsonOptions)
                ?? throw new JsonException("Evaluation suite is empty.");
            var suiteArtifactSha256 = Digest(suiteBytes);
            var fixtureVerification = await EvaluationFixtureRegistryVerifier.VerifyAsync(
                fixtureRoot,
                fixtureRegistryPath,
                suite,
                cancellationToken);

            var loaded = await LoadExactJobSetAsync(jobsDirectory, cancellationToken);
            var finalSuiteRead = await EvaluationFixtureRegistryVerifier.ReadFilePassAsync(
                suitePath,
                root: null,
                MaximumSuiteBytes,
                captureBytes: false,
                cancellationToken);
            EnsureStableRead(
                suiteRead,
                finalSuiteRead,
                "Evaluation suite changed after stable verification.");
            var evidence = AgentEvaluationGate.Evaluate(
                suite,
                loaded.Jobs,
                suiteArtifactSha256,
                loaded.InputArtifactSha256,
                fixtureVerification,
                DateTimeOffset.UtcNow);
            var evidenceJson = JsonSerializer.Serialize(evidence, OutputJsonOptions);
            var evidenceBytes = Encoding.UTF8.GetBytes(evidenceJson + "\n");
            await EvaluationEvidencePublisher.PublishAsync(outputPath, evidenceBytes, cancellationToken);

            if (options.Json)
                await output.WriteLineAsync(evidenceJson);
            else
                await WriteHumanGateReportAsync(evidence, outputPath, output);

            if (!evidence.InputValid) return InvalidInputExitCode;
            return evidence.Passed ? SuccessExitCode : ThresholdFailureExitCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync("Agent evaluation gate was cancelled.");
            return ReadWriteFailureExitCode;
        }
        catch (Exception exception) when (exception is JsonException or EvaluationInputException)
        {
            await error.WriteLineAsync($"Agent evaluation input is invalid: {exception.Message}");
            return InvalidInputExitCode;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or CryptographicException or
            PlatformNotSupportedException or OverflowException)
        {
            await error.WriteLineAsync($"Agent evaluation gate failed: {exception.Message}");
            return ReadWriteFailureExitCode;
        }
    }

    private static async Task<int> RunLegacySummaryAsync(
        IReadOnlyList<string> args,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        if (args.Count == 1 && IsHelp(args[0]))
        {
            await WriteUsageAsync(output);
            return SuccessExitCode;
        }

        var jsonOutput = args.Any(argument => argument.Equals("--json", StringComparison.OrdinalIgnoreCase));
        var positional = args.Where(argument => !argument.StartsWith("--", StringComparison.Ordinal)).ToArray();
        if (positional.Length > 1 || args.Any(argument => argument.StartsWith("--", StringComparison.Ordinal) &&
                                               !argument.Equals("--json", StringComparison.OrdinalIgnoreCase)))
        {
            await error.WriteLineAsync("Invalid summary arguments.");
            await WriteUsageAsync(error);
            return UsageErrorExitCode;
        }

        var input = positional.FirstOrDefault() ?? Path.Combine("src", "CodingAgent.Api", "App_Data", "jobs");
        var inputPath = Path.GetFullPath(input);
        if (!Directory.Exists(inputPath))
        {
            await error.WriteLineAsync($"Job directory does not exist: {inputPath}");
            return UsageErrorExitCode;
        }

        try
        {
            var jobs = await LoadLegacyJobsAsync(inputPath, error, cancellationToken);
            var summary = AgentRunEvaluator.Evaluate(jobs);
            if (jsonOutput)
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(summary, OutputJsonOptions));
                return SuccessExitCode;
            }

            await output.WriteLineAsync($"Agent evaluation: {inputPath}");
            await output.WriteLineAsync($"Jobs              : {summary.TerminalJobs}/{summary.TotalJobs} terminal");
            await output.WriteLineAsync($"Success rate       : {summary.SuccessRate:P1} ({summary.SucceededJobs} succeeded, {summary.FailedJobs} failed, {summary.CancelledJobs} cancelled)");
            await output.WriteLineAsync($"Validation pass    : {summary.ValidationPassRate:P1}");
            await output.WriteLineAsync($"Duration avg / p95 : {summary.AverageDurationSeconds:F1}s / {summary.P95DurationSeconds:F1}s");
            await output.WriteLineAsync($"LLM calls total/avg: {summary.TotalLlmCalls} / {summary.AverageLlmCalls:F1}");
            await output.WriteLineAsync($"Review iterations  : {summary.AverageReviewIterations:F2} avg");
            await output.WriteLineAsync($"Build fix iterations: {summary.AverageBuildFixIterations:F2} avg");
            await output.WriteLineAsync($"Judge fallback rate: {summary.DeterministicFallbackRate:P1} ({summary.DeterministicFallbacks}/{summary.PatchSelections})");
            return SuccessExitCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync("Agent evaluation was cancelled.");
            return ReadWriteFailureExitCode;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            await error.WriteLineAsync($"Agent evaluation failed: {exception.Message}");
            return ReadWriteFailureExitCode;
        }
    }

    private static async Task<IReadOnlyList<AgentRunJob>> LoadLegacyJobsAsync(
        string inputPath,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        var jobs = new List<AgentRunJob>();
        foreach (var file in Directory.EnumerateFiles(inputPath, "*.json", SearchOption.TopDirectoryOnly)
                     .Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var persisted = JsonSerializer.Deserialize<PersistedJob>(
                    await File.ReadAllTextAsync(file, cancellationToken),
                    InputJsonOptions);
                if (persisted?.Job is not null) jobs.Add(persisted.Job);
            }
            catch (Exception exception) when (exception is IOException or JsonException)
            {
                await error.WriteLineAsync($"Skipping invalid job file {Path.GetFileName(file)}: {exception.Message}");
            }
        }

        return jobs;
    }

    internal static async Task<LoadedJobSet> LoadExactJobSetAsync(
        string inputPath,
        CancellationToken cancellationToken,
        Func<string, CancellationToken, ValueTask>? beforeStableReread = null,
        Func<string, CancellationToken, ValueTask>? afterInitialDirectoryIdentityCapture = null)
    {
        var jobRootPath = Path.GetFullPath(inputPath);
        var jobRoot = EvaluationFixtureRegistryVerifier.InspectStableDirectory(jobRootPath, "Job input directory");
        if (afterInitialDirectoryIdentityCapture is not null)
            await afterInitialDirectoryIdentityCapture(jobRootPath, cancellationToken);
        EnsureStableJobRoot(jobRootPath, jobRoot);

        var files = EnumerateExactJobFiles(jobRootPath);
        EnsureStableJobRoot(jobRootPath, jobRoot);
        var expectedNames = files.Keys.ToArray();
        var jobs = new List<AgentRunJob>(files.Count);
        var verifiedReads = new Dictionary<string, EvaluationFixtureRegistryVerifier.StableFileRead>(
            files.Count,
            StringComparer.Ordinal);
        using var commitment = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long totalBytes = 0;
        foreach (var (fileName, fullPath) in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureStableJobRoot(jobRootPath, jobRoot);
            var read = await EvaluationFixtureRegistryVerifier.ReadStableFileAsync(
                fullPath,
                jobRoot.CanonicalPath,
                MaximumJobFileBytes,
                captureBytes: true,
                beforeStableReread,
                cancellationToken);
            EnsureStableJobRoot(jobRootPath, jobRoot);
            if (totalBytes > MaximumJobInputBytes - read.Length)
                throw new EvaluationInputException($"Job input exceeds {MaximumJobInputBytes} bytes.");
            totalBytes += read.Length;

            var bytes = read.Bytes
                ?? throw new InvalidOperationException("Evaluation job bytes were not captured.");
            AppendCommitmentEntry(commitment, fileName, bytes);
            var job = ParsePersistedJob(bytes, fileName);
            if (!fileName.Equals($"{job.JobId:N}.json", StringComparison.Ordinal))
                throw new EvaluationInputException($"Job file name does not match its job id: {fileName}");
            jobs.Add(job);
            verifiedReads.Add(fileName, read);
        }
        EnsureStableJobRoot(jobRootPath, jobRoot);

        var finalFiles = EnumerateExactJobFiles(jobRootPath);
        EnsureStableJobRoot(jobRootPath, jobRoot);
        EnsureExactJobFileSet(expectedNames, finalFiles.Keys, "Job input file set changed during verification.");
        foreach (var fileName in expectedNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureStableJobRoot(jobRootPath, jobRoot);
            var finalRead = await EvaluationFixtureRegistryVerifier.ReadFilePassAsync(
                finalFiles[fileName],
                jobRoot.CanonicalPath,
                MaximumJobFileBytes,
                captureBytes: false,
                cancellationToken);
            EnsureStableJobRoot(jobRootPath, jobRoot);
            EnsureStableRead(
                verifiedReads[fileName],
                finalRead,
                "Job file changed after stable verification.");
        }
        EnsureStableJobRoot(jobRootPath, jobRoot);

        var terminalFiles = EnumerateExactJobFiles(jobRootPath);
        EnsureStableJobRoot(jobRootPath, jobRoot);
        EnsureExactJobFileSet(expectedNames, terminalFiles.Keys, "Job input file set changed during verification.");

        return new LoadedJobSet(
            jobs,
            "sha256:" + Convert.ToHexString(commitment.GetHashAndReset()).ToLowerInvariant());
    }

    private static SortedDictionary<string, string> EnumerateExactJobFiles(string inputPath)
    {
        if (!Directory.Exists(inputPath))
            throw new InvalidOperationException($"Job directory does not exist: {inputPath}");
        var directory = new DirectoryInfo(inputPath);
        directory.Refresh();
        if (!directory.Exists)
            throw new EvaluationInputException("Job input directory changed during verification.");
        if (directory.LinkTarget is not null ||
            (directory.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new EvaluationInputException("Job input directory cannot be a symbolic link, reparse point, or device.");

        var entries = directory.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly)
            .OrderBy(entry => entry.Name, StringComparer.Ordinal)
            .ToArray();
        if (entries.Length is < 1 or > AgentEvaluationContract.MaximumTasks)
            throw new EvaluationInputException($"Job input must contain between 1 and {AgentEvaluationContract.MaximumTasks} files.");

        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            entry.Refresh();
            if (!entry.Exists || entry is not FileInfo file || file.LinkTarget is not null ||
                (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new EvaluationInputException($"Job input contains a non-regular entry: {entry.Name}");
            if (!file.Extension.Equals(".json", StringComparison.Ordinal))
                throw new EvaluationInputException($"Job file name must use the canonical .json extension: {file.Name}");
            files.Add(file.Name, file.FullName);
        }
        return files;
    }

    private static void EnsureExactJobFileSet(
        IEnumerable<string> expectedNames,
        IEnumerable<string> actualNames,
        string message)
    {
        if (!expectedNames.SequenceEqual(actualNames, StringComparer.Ordinal))
            throw new EvaluationInputException(message);
    }

    private static void EnsureStableJobRoot(
        string jobRootPath,
        EvaluationFixtureRegistryVerifier.StableDirectoryRead expected)
    {
        var actual = EvaluationFixtureRegistryVerifier.InspectStableDirectory(jobRootPath, "Job input directory");
        if (!string.Equals(expected.Identity, actual.Identity, StringComparison.Ordinal) ||
            !PathEquals(expected.CanonicalPath, actual.CanonicalPath))
            throw new EvaluationInputException("Job input directory identity changed during verification.");
    }

    private static void EnsureStableRead(
        EvaluationFixtureRegistryVerifier.StableFileRead expected,
        EvaluationFixtureRegistryVerifier.StableFileRead actual,
        string message)
    {
        if (!string.Equals(expected.Identity, actual.Identity, StringComparison.Ordinal) ||
            expected.Length != actual.Length ||
            !string.Equals(expected.Sha256, actual.Sha256, StringComparison.Ordinal))
            throw new EvaluationInputException(message);
    }

    private static AgentRunJob ParsePersistedJob(byte[] bytes, string fileName)
    {
        using var document = JsonDocument.Parse(bytes, StrictDocumentOptions);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new EvaluationInputException($"Job file root must be an object: {fileName}");
        EnsureNoDuplicateProperties(root, "$");

        JsonElement? jobElement = null;
        foreach (var property in root.EnumerateObject())
        {
            switch (property.Name)
            {
                case "job":
                    jobElement = property.Value;
                    break;
                case "events":
                    if (property.Value.ValueKind != JsonValueKind.Array)
                        throw new EvaluationInputException($"Job events must be an array: {fileName}");
                    break;
                case "idempotency":
                    if (property.Value.ValueKind is not JsonValueKind.Object and not JsonValueKind.Null)
                        throw new EvaluationInputException($"Job idempotency must be an object or null: {fileName}");
                    break;
                default:
                    throw new EvaluationInputException($"Job file contains an unknown root property '{property.Name}': {fileName}");
            }
        }

        if (!jobElement.HasValue || jobElement.Value.ValueKind != JsonValueKind.Object)
            throw new EvaluationInputException($"Job file has no object job payload: {fileName}");
        return jobElement.Value.Deserialize<AgentRunJob>(InputJsonOptions)
            ?? throw new JsonException($"Job file has an empty job payload: {fileName}");
    }

    private static void EnsureNoDuplicateProperties(JsonElement element, string path)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new EvaluationInputException($"JSON contains duplicate property '{property.Name}' at {path}.");
                EnsureNoDuplicateProperties(property.Value, path + "." + property.Name);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in element.EnumerateArray())
                EnsureNoDuplicateProperties(item, $"{path}[{index++}]");
        }
    }
    private static void AppendCommitmentEntry(IncrementalHash commitment, string name, byte[] bytes)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        Span<byte> length = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(length[..4], nameBytes.Length);
        commitment.AppendData(length[..4]);
        commitment.AppendData(nameBytes);
        BinaryPrimitives.WriteInt64BigEndian(length, bytes.LongLength);
        commitment.AppendData(length);
        commitment.AppendData(bytes);
    }

    private static string Digest(byte[] bytes) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static bool TryParsePublishRegistryOptions(
        IReadOnlyList<string> args,
        out PublishRegistryOptions options,
        out string error)
    {
        string? fixtureRoot = null;
        string? registryId = null;
        string? registryVersion = null;
        string? suiteId = null;
        string? suiteVersion = null;
        string? output = null;
        var json = false;
        var showHelp = false;
        var seenOptions = new HashSet<string>(StringComparer.Ordinal);

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            var canonicalOption = IsHelp(argument) ? "--help" : argument;
            if (!seenOptions.Add(canonicalOption))
            {
                options = default;
                error = $"Publish-registry argument may only be specified once: {canonicalOption}";
                return false;
            }
            if (IsHelp(argument))
            {
                showHelp = true;
                continue;
            }

            switch (argument)
            {
                case "--fixture-root":
                    if (!TryReadValue(args, ref index, out fixtureRoot))
                    {
                        options = default;
                        error = "--fixture-root requires a value.";
                        return false;
                    }
                    break;
                case "--registry-id":
                    if (!TryReadValue(args, ref index, out registryId))
                    {
                        options = default;
                        error = "--registry-id requires a value.";
                        return false;
                    }
                    break;
                case "--registry-version":
                    if (!TryReadValue(args, ref index, out registryVersion))
                    {
                        options = default;
                        error = "--registry-version requires a value.";
                        return false;
                    }
                    break;
                case "--suite-id":
                    if (!TryReadValue(args, ref index, out suiteId))
                    {
                        options = default;
                        error = "--suite-id requires a value.";
                        return false;
                    }
                    break;
                case "--suite-version":
                    if (!TryReadValue(args, ref index, out suiteVersion))
                    {
                        options = default;
                        error = "--suite-version requires a value.";
                        return false;
                    }
                    break;
                case "--output":
                    if (!TryReadValue(args, ref index, out output))
                    {
                        options = default;
                        error = "--output requires a value.";
                        return false;
                    }
                    break;
                case "--json":
                    json = true;
                    break;
                default:
                    options = default;
                    error = $"Unknown publish-registry argument: {argument}";
                    return false;
            }
        }

        if (!showHelp && (string.IsNullOrWhiteSpace(fixtureRoot) || string.IsNullOrWhiteSpace(registryId) ||
            string.IsNullOrWhiteSpace(registryVersion) || string.IsNullOrWhiteSpace(suiteId) ||
            string.IsNullOrWhiteSpace(suiteVersion) || string.IsNullOrWhiteSpace(output)))
        {
            options = default;
            error = "publish-registry requires --fixture-root, --registry-id, --registry-version, --suite-id, --suite-version, and --output.";
            return false;
        }

        options = new PublishRegistryOptions(
            fixtureRoot,
            registryId,
            registryVersion,
            suiteId,
            suiteVersion,
            output,
            json,
            showHelp);
        error = string.Empty;
        return true;
    }

    private static bool TryParseGateOptions(
        IReadOnlyList<string> args,
        out GateOptions options,
        out string error)
    {
        string? jobs = null;
        string? suite = null;
        string? fixtureRoot = null;
        string? fixtureRegistry = null;
        string? output = null;
        var json = false;
        var showHelp = false;
        var seenOptions = new HashSet<string>(StringComparer.Ordinal);

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            var canonicalOption = IsHelp(argument) ? "--help" : argument;
            if (!seenOptions.Add(canonicalOption))
            {
                options = default;
                error = $"Gate argument may only be specified once: {canonicalOption}";
                return false;
            }
            if (IsHelp(argument))
            {
                showHelp = true;
                continue;
            }

            switch (argument)
            {
                case "--jobs":
                    if (!TryReadValue(args, ref index, out jobs))
                    {
                        options = default;
                        error = "--jobs requires a value.";
                        return false;
                    }
                    break;
                case "--suite":
                    if (!TryReadValue(args, ref index, out suite))
                    {
                        options = default;
                        error = "--suite requires a value.";
                        return false;
                    }
                    break;
                case "--fixture-root":
                    if (!TryReadValue(args, ref index, out fixtureRoot))
                    {
                        options = default;
                        error = "--fixture-root requires a value.";
                        return false;
                    }
                    break;
                case "--fixture-registry":
                    if (!TryReadValue(args, ref index, out fixtureRegistry))
                    {
                        options = default;
                        error = "--fixture-registry requires a value.";
                        return false;
                    }
                    break;
                case "--output":
                    if (!TryReadValue(args, ref index, out output))
                    {
                        options = default;
                        error = "--output requires a value.";
                        return false;
                    }
                    break;
                case "--json":
                    json = true;
                    break;
                default:
                    options = default;
                    error = $"Unknown gate argument: {argument}";
                    return false;
            }
        }

        if (!showHelp && (string.IsNullOrWhiteSpace(jobs) || string.IsNullOrWhiteSpace(suite) ||
            string.IsNullOrWhiteSpace(fixtureRoot) || string.IsNullOrWhiteSpace(fixtureRegistry) ||
            string.IsNullOrWhiteSpace(output)))
        {
            options = default;
            error = "gate requires --jobs, --suite, --fixture-root, --fixture-registry, and --output.";
            return false;
        }

        options = new GateOptions(jobs, suite, fixtureRoot, fixtureRegistry, output, json, showHelp);
        error = string.Empty;
        return true;
    }

    private static bool TryReadValue(
        IReadOnlyList<string> args,
        ref int index,
        out string? value)
    {
        if (index + 1 >= args.Count || args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            value = null;
            return false;
        }
        value = args[++index];
        return true;
    }

    private static async Task WriteHumanGateReportAsync(
        AgentEvaluationEvidence evidence,
        string outputPath,
        TextWriter output)
    {
        await output.WriteLineAsync($"Evaluation suite    : {evidence.SuiteId}@{evidence.SuiteVersion}");
        await output.WriteLineAsync($"Input contract      : {(evidence.InputValid ? "valid" : "INVALID")}");
        await output.WriteLineAsync($"Regression gate     : {(evidence.Passed ? "passed" : "BLOCKED")}");
        await output.WriteLineAsync($"Tasks               : {evidence.Summary.TerminalJobs}/{evidence.Summary.TotalJobs} terminal");
        await output.WriteLineAsync($"Success / validation: {evidence.Summary.SuccessRate:P1} / {evidence.Summary.ValidationPassRate:P1}");
        await output.WriteLineAsync($"Duration p95        : {evidence.Summary.P95DurationSeconds:F1}s");
        await output.WriteLineAsync($"LLM calls average   : {evidence.Summary.AverageLlmCalls:F2}");
        await output.WriteLineAsync($"Fixture registry     : {evidence.FixtureRegistryId}@{evidence.FixtureRegistryVersion}");
        await output.WriteLineAsync($"Fixture files / bytes: {evidence.FixtureFiles} / {evidence.FixtureBytes}");
        await output.WriteLineAsync($"Fixture SHA-256      : {evidence.VerifiedFixtureDigest}");
        await output.WriteLineAsync($"Registry SHA-256     : {evidence.FixtureRegistryArtifactSha256}");
        await output.WriteLineAsync($"Suite SHA-256        : {evidence.SuiteArtifactSha256}");
        await output.WriteLineAsync($"Input SHA-256        : {evidence.InputArtifactSha256}");
        await output.WriteLineAsync($"Evidence             : {outputPath}");
        foreach (var issue in evidence.InputIssues.Concat(evidence.ThresholdIssues))
            await output.WriteLineAsync($"- {issue.Code}: {issue.Message}");
    }

    private static async Task WriteUsageAsync(TextWriter writer)
    {
        await writer.WriteLineAsync("Usage:");
        await writer.WriteLineAsync("  CodingAgent.Evaluation [JOBS_DIRECTORY] [--json]");
        await writer.WriteLineAsync("  CodingAgent.Evaluation gate --jobs <directory> --suite <suite.json> --fixture-root <directory> --fixture-registry <registry.json> --output <evidence.json> [--json]");
        await writer.WriteLineAsync("  CodingAgent.Evaluation publish-registry --fixture-root <directory> --registry-id <id> --registry-version <version> --suite-id <id> --suite-version <version> --output <registry.json> [--json]");
    }

    private static async Task WriteHumanRegistryPublicationAsync(
        EvaluationFixtureRegistryPublication publication,
        TextWriter output)
    {
        await output.WriteLineAsync(
            $"Fixture registry     : {publication.Registry.RegistryId}@{publication.Registry.RegistryVersion}");
        await output.WriteLineAsync(
            $"Suite binding        : {publication.Registry.SuiteId}@{publication.Registry.SuiteVersion}");
        await output.WriteLineAsync(
            $"Fixture files / bytes: {publication.Registry.TotalFiles} / {publication.Registry.TotalBytes}");
        await output.WriteLineAsync($"Fixture SHA-256      : {publication.Registry.FixtureDigest}");
        await output.WriteLineAsync($"Registry SHA-256     : {publication.RegistryArtifactSha256}");
        await output.WriteLineAsync($"Registry             : {publication.OutputPath}");
    }

    private static async Task WritePublishRegistryUsageAsync(TextWriter writer)
    {
        await writer.WriteLineAsync("Usage:");
        await writer.WriteLineAsync("  CodingAgent.Evaluation publish-registry --fixture-root <directory> --registry-id <id> --registry-version <version> --suite-id <id> --suite-version <version> --output <registry.json> [--json]");
        await writer.WriteLineAsync("Exit codes: 0 published, 2 usage, 3 invalid fixture/input contract, 5 read/write/publication failure.");
    }

    private static async Task WriteGateUsageAsync(TextWriter writer)
    {
        await writer.WriteLineAsync("Usage:");
        await writer.WriteLineAsync("  CodingAgent.Evaluation gate --jobs <directory> --suite <suite.json> --fixture-root <directory> --fixture-registry <registry.json> --output <evidence.json> [--json]");
        await writer.WriteLineAsync("Exit codes: 0 pass, 2 usage, 3 invalid/cherry-picked input, 4 threshold regression, 5 read/write failure.");
    }

    private static bool IsHelp(string value) => value is "--help" or "-h" or "/?";

    private static bool IsWithin(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) &&
               relative != ".." &&
               !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
               !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool PathEquals(string left, string right) =>
        string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private sealed record PersistedJob(AgentRunJob? Job);
    internal sealed record LoadedJobSet(IReadOnlyList<AgentRunJob> Jobs, string InputArtifactSha256);
    private readonly record struct PublishRegistryOptions(
        string? FixtureRoot,
        string? RegistryId,
        string? RegistryVersion,
        string? SuiteId,
        string? SuiteVersion,
        string? OutputPath,
        bool Json,
        bool ShowHelp);

    private readonly record struct GateOptions(
        string? JobsDirectory,
        string? SuitePath,
        string? FixtureRoot,
        string? FixtureRegistryPath,
        string? OutputPath,
        bool Json,
        bool ShowHelp);
}


