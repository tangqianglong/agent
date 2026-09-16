namespace CodingAgent.Application.Configuration;

/// <summary>控制自主执行循环，所有循环均有硬上限，避免无限消耗。</summary>
public sealed class AgentOptions
{
    public const string SectionName = "Agent";
    public const int MaximumTextEditsPerAction = 50;
    public const int MaximumDeveloperEditPreparationBytes = 64_000_000;
    public const int MaximumPatchPreparationBytes = 64_000_000;
    public const int MaximumPatchSetPreparationBytes = 64_000_000;
    public const int MaximumPatchSetChanges = 100_000;
    public const int MaximumValidationFeedbackCharacters = 10_000_000;
    public const int MaximumRawPlanSteps = 65_536;
    public const int MaximumRawPlanCollectionEntries = 1_000_000;
    public const int MaximumRawPlanCharacters = 16_000_000;
    public const int MaximumSemanticSourceCharacters = 50_000_000;
    public const int MinimumCommandTimeoutSeconds = 1;
    public const int MaximumCommandTimeoutSeconds = 3_600;
    public const int MinimumCommandOutputLength = 1;
    // Two independently bounded streams are embedded in a canonical JSON receipt. Keeping each
    // stream at or below 150k characters leaves headroom for worst-case JSON escaping and metadata
    // under DurableOperationPayloadLimits.MaximumReceiptCharacters.
    public const int MaximumCommandOutputLength = 150_000;
    public const int MinimumDeveloperActionCyclePeriod = 2;
    public const int MaximumDeveloperActionCyclePeriod = 10;
    public const int MinimumDeveloperActionCycleRequiredRepeats = 2;
    public const int MaximumDeveloperActionCycleRequiredRepeats = 100;
    public const long MaximumConcurrentDeveloperSessions = 32;
    public const long MaximumConcurrentReviewerPrompts = 32;
    public const long MaximumConcurrentPromptCharacters = 64_000_000;
    public const int MaximumPromptMemoryWaiters = 64;
    public const int PromptMemoryAdmissionTimeoutSeconds = 5;
    public int MaxReviewIterations { get; set; } = 3;
    public int ReviewerFanOut { get; set; } = 4;
    public int MaxBuildFixIterations { get; set; } = 2;
    public int MaxParallelism { get; set; } = 3;
    public int DeveloperCandidateCount { get; set; } = 3;
    public int MaxDeveloperCandidateCount { get; set; } = 4;
    public int MaxConcurrentLlmCalls { get; set; } = 24;
    public int MaxLlmCallsPerRun { get; set; } = 256;
    public long MaxInputTokensPerRun { get; set; } = 32_000_000;
    public long MaxOutputTokensPerRun { get; set; } = 1_048_576;
    public long MaxTotalTokensPerRun { get; set; } = 33_048_576;
    public int MaxPlanSteps { get; set; } = 48;
    // Independent admission budgets over the complete raw DTO, before normalization.
    public int MaxRawPlanSteps { get; set; } = 4_096;
    public int MaxRawPlanCollectionEntries { get; set; } = 32_768;
    public int MaxRawPlanCharacters { get; set; } = 1_048_576;
    public int MaxDependenciesPerStep { get; set; } = 24;
    public int MaxAllowedPathsPerStep { get; set; } = 64;
    public int MaxTargetFilesPerStep { get; set; } = 64;
    public int MaxRepeatedPatchSelections { get; set; } = 3;
    public int MaxDeveloperToolRounds { get; set; } = 24;
    public int MaxDeveloperLlmCalls { get; set; } = 24;
    public int MaxDeveloperReadFiles { get; set; } = 40;
    public int MaxDeveloperSearches { get; set; } = 20;
    public int MaxDeveloperWrites { get; set; } = 12;
    public int MaxDeveloperBuilds { get; set; } = 4;
    public int MaxDeveloperTests { get; set; } = 4;
    public bool RequireFreshDeveloperVerificationBeforeFinish { get; set; } = true;
    public bool RequireAuthenticatedDeveloperVerificationBeforeFinish { get; set; }
    public int MaxDeveloperTeamMessages { get; set; } = 8;
    public int MaxConversationEntriesInPrompt { get; set; } = 30;
    public int MaxConversationMessageCharacters { get; set; } = 4_000;
    public int MaxConversationPromptCharacters { get; set; } = 120_000;
    public int MaxRepeatedDeveloperActions { get; set; } = 2;
    public int MaxDeveloperActionCyclePeriod { get; set; } = 5;
    public int DeveloperActionCycleRequiredRepeats { get; set; } = 4;
    public int MaxDeveloperConsecutiveNoProgressActions { get; set; } = 4;
    public int MaxDeveloperObservationCharacters { get; set; } = 60_000;
    public int MaxDeveloperTotalPromptCharacters { get; set; } = 500_000;
    // Logical payload per edit batch: action strings, source bytes/text/hashes and proposed
    // encoded bytes. This is not a bound on transient allocations or concurrent process RSS.
    public int MaxDeveloperEditPreparationBytes { get; set; } = 16_000_000;
    // Per ordinary ApplyAsync call: change-string UTF16 payload plus each observed source
    // and proposed UTF8 byte, including repeated/no-op operations. Not a process memory cap.
    public int MaxPatchPreparationBytes { get; set; } = 16_000_000;
    // Whole ApplyPatchSetAsync input: UTF16 change strings plus each before/after UTF8 payload.
    // Counts intermediate/repeated operations before manifest collapse; not a process memory cap.
    public int MaxPatchSetPreparationBytes { get; set; } = 16_000_000;
    public int MaxPatchSetChanges { get; set; } = 1_000;
    public int MaxPatchFiles { get; set; } = 20;
    public int MaxPatchCharacters { get; set; } = 500_000;
    public int MaxPatchJudgeInputCharacters { get; set; } = 500_000;
    public int MaxFilePatchCharacters { get; set; } = 200_000;
    public int MaxRunDurationSeconds { get; set; } = 3600;
    public int MaxAgentPromptCharacters { get; set; } = 1_000_000;
    public int MaxDeveloperContextCharacters { get; set; } = 600_000;
    public int MaxPlannerFileEntries { get; set; } = 5_000;
    public int CommandTimeoutSeconds { get; set; } = 180;
    public int MaxCommandOutputLength { get; set; } = 100_000;
    public int MaxValidationFeedbackCharacters { get; set; } = 120_000;
    public int MaxIndexFileBytes { get; set; } = 2_000_000;
    public int MaxIndexedFileCharacters { get; set; } = 40_000;
    public int MaxProjectIndexCharacters { get; set; } = 1_500_000;
    // Full decoded C# input retained by Roslyn, independent of truncated prompt text.
    public int MaxSemanticSourceCharacters { get; set; } = 8_000_000;
    public int MaxProjectTreeEntries { get; set; } = 250_000;
    public int MaxSemanticSymbols { get; set; } = 20_000;
    public int MaxSemanticReferences { get; set; } = 100_000;
    public int MaxSemanticDiagnostics { get; set; } = 500;
    public int MaxWorkspaceFiles { get; set; } = 100_000;
    public int MaxWorkspaceTreeEntries { get; set; } = 250_000;
    public long MaxWorkspaceBytes { get; set; } = 5_000_000_000;
    public long MaxWorkspaceFileBytes { get; set; } = 512_000_000;
    public string WorkspaceRoot { get; set; } = ".agent-workspaces";

    public void ValidateProductionRanges()
    {
        ValidateCommandExecutionPolicy();
        ValidateIntegerRange(MaxReviewIterations, 1, 10_000, nameof(MaxReviewIterations));
        ValidateIntegerRange(ReviewerFanOut, 1, 4, nameof(ReviewerFanOut));
        ValidateIntegerRange(MaxBuildFixIterations, 0, 10_000, nameof(MaxBuildFixIterations));
        ValidateIntegerRange(MaxParallelism, 1, 128, nameof(MaxParallelism));
        ValidateIntegerRange(DeveloperCandidateCount, 1, 128, nameof(DeveloperCandidateCount));
        ValidateIntegerRange(MaxDeveloperCandidateCount, 1, 128, nameof(MaxDeveloperCandidateCount));
        ValidateIntegerRange(MaxConcurrentLlmCalls, 1, 1_024, nameof(MaxConcurrentLlmCalls));
        ValidateIntegerRange(MaxLlmCallsPerRun, 1, 1_000_000, nameof(MaxLlmCallsPerRun));
        ValidateLongRange(MaxInputTokensPerRun, 1, long.MaxValue, nameof(MaxInputTokensPerRun));
        ValidateLongRange(MaxOutputTokensPerRun, 1, long.MaxValue, nameof(MaxOutputTokensPerRun));
        ValidateLongRange(MaxTotalTokensPerRun, 1, long.MaxValue, nameof(MaxTotalTokensPerRun));
        long maximumCombinedTokens;
        try
        {
            maximumCombinedTokens = checked(MaxInputTokensPerRun + MaxOutputTokensPerRun);
        }
        catch (OverflowException)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxTotalTokensPerRun),
                MaxTotalTokensPerRun,
                $"Agent:{nameof(MaxInputTokensPerRun)} plus Agent:{nameof(MaxOutputTokensPerRun)} must fit in Int64.");
        }
        if (MaxTotalTokensPerRun > maximumCombinedTokens)
        {
            throw InvalidRelationship(
                nameof(MaxTotalTokensPerRun),
                $"the sum of Agent:{nameof(MaxInputTokensPerRun)} and Agent:{nameof(MaxOutputTokensPerRun)}");
        }
        ValidateIntegerRange(MaxPlanSteps, 1, 10_000, nameof(MaxPlanSteps));
        ValidateRawPlanLimits(MaxRawPlanSteps, MaxRawPlanCollectionEntries, MaxRawPlanCharacters);
        ValidateIntegerRange(MaxDependenciesPerStep, 1, 10_000, nameof(MaxDependenciesPerStep));
        ValidateIntegerRange(MaxAllowedPathsPerStep, 1, 100_000, nameof(MaxAllowedPathsPerStep));
        ValidateIntegerRange(MaxTargetFilesPerStep, 1, 100_000, nameof(MaxTargetFilesPerStep));
        ValidateIntegerRange(MaxRepeatedPatchSelections, 2, 10_000, nameof(MaxRepeatedPatchSelections));
        ValidateIntegerRange(MaxDeveloperToolRounds, 1, 100_000, nameof(MaxDeveloperToolRounds));
        ValidateIntegerRange(MaxDeveloperLlmCalls, 1, 1_000_000, nameof(MaxDeveloperLlmCalls));
        ValidateIntegerRange(MaxDeveloperReadFiles, 1, 1_000_000, nameof(MaxDeveloperReadFiles));
        ValidateIntegerRange(MaxDeveloperSearches, 1, 1_000_000, nameof(MaxDeveloperSearches));
        ValidateIntegerRange(MaxDeveloperWrites, 1, 1_000_000, nameof(MaxDeveloperWrites));
        ValidateIntegerRange(MaxDeveloperBuilds, 1, 100_000, nameof(MaxDeveloperBuilds));
        ValidateIntegerRange(MaxDeveloperTests, 1, 100_000, nameof(MaxDeveloperTests));
        ValidateIntegerRange(MaxDeveloperTeamMessages, 1, 1_000_000, nameof(MaxDeveloperTeamMessages));
        ValidateIntegerRange(MaxConversationEntriesInPrompt, 1, 100_000, nameof(MaxConversationEntriesInPrompt));
        ValidateIntegerRange(MaxConversationMessageCharacters, 200, 10_000_000, nameof(MaxConversationMessageCharacters));
        ValidateIntegerRange(MaxConversationPromptCharacters, 200, 12_500_000, nameof(MaxConversationPromptCharacters));
        ValidateIntegerRange(MaxRepeatedDeveloperActions, 1, 100_000, nameof(MaxRepeatedDeveloperActions));
        ValidateIntegerRange(
            MaxDeveloperActionCyclePeriod,
            MinimumDeveloperActionCyclePeriod,
            MaximumDeveloperActionCyclePeriod,
            nameof(MaxDeveloperActionCyclePeriod));
        ValidateIntegerRange(
            DeveloperActionCycleRequiredRepeats,
            MinimumDeveloperActionCycleRequiredRepeats,
            MaximumDeveloperActionCycleRequiredRepeats,
            nameof(DeveloperActionCycleRequiredRepeats));
        ValidateIntegerRange(
            MaxDeveloperConsecutiveNoProgressActions,
            1,
            100_000,
            nameof(MaxDeveloperConsecutiveNoProgressActions));
        ValidateIntegerRange(MaxDeveloperObservationCharacters, 1_000, 10_000_000, nameof(MaxDeveloperObservationCharacters));
        ValidateIntegerRange(MaxDeveloperTotalPromptCharacters, 4_000, 50_000_000, nameof(MaxDeveloperTotalPromptCharacters));
        ValidateIntegerRange(MaxDeveloperEditPreparationBytes, 1,
            MaximumDeveloperEditPreparationBytes, nameof(MaxDeveloperEditPreparationBytes));
        ValidateIntegerRange(MaxPatchPreparationBytes, 1,
            MaximumPatchPreparationBytes, nameof(MaxPatchPreparationBytes));
        ValidateIntegerRange(MaxPatchSetPreparationBytes, 1,
            MaximumPatchSetPreparationBytes, nameof(MaxPatchSetPreparationBytes));
        ValidateIntegerRange(MaxPatchSetChanges, 1, MaximumPatchSetChanges, nameof(MaxPatchSetChanges));
        ValidateIntegerRange(MaxPatchFiles, 1, 100_000, nameof(MaxPatchFiles));
        ValidateIntegerRange(MaxPatchCharacters, 1, 50_000_000, nameof(MaxPatchCharacters));
        ValidateIntegerRange(MaxPatchJudgeInputCharacters, 1, 50_000_000, nameof(MaxPatchJudgeInputCharacters));
        ValidateIntegerRange(MaxFilePatchCharacters, 1, 50_000_000, nameof(MaxFilePatchCharacters));
        ValidateIntegerRange(MaxRunDurationSeconds, 1, 604_800, nameof(MaxRunDurationSeconds));
        ValidateIntegerRange(MaxAgentPromptCharacters, 1, 50_000_000, nameof(MaxAgentPromptCharacters));
        ValidateIntegerRange(MaxDeveloperContextCharacters, 1, 50_000_000, nameof(MaxDeveloperContextCharacters));
        ValidateIntegerRange(MaxPlannerFileEntries, 0, 10_000_000, nameof(MaxPlannerFileEntries));
        ValidateIntegerRange(MaxValidationFeedbackCharacters, 1, MaximumValidationFeedbackCharacters, nameof(MaxValidationFeedbackCharacters));
        ValidateIntegerRange(MaxIndexFileBytes, 1, 100_000_000, nameof(MaxIndexFileBytes));
        ValidateIntegerRange(MaxIndexedFileCharacters, 1, 10_000_000, nameof(MaxIndexedFileCharacters));
        ValidateIntegerRange(MaxProjectIndexCharacters, 1, 50_000_000, nameof(MaxProjectIndexCharacters));
        ValidateIntegerRange(MaxSemanticSourceCharacters, 1, MaximumSemanticSourceCharacters, nameof(MaxSemanticSourceCharacters));
        ValidateIntegerRange(MaxProjectTreeEntries, 1, 10_000_000, nameof(MaxProjectTreeEntries));
        ValidateIntegerRange(MaxSemanticSymbols, 0, 10_000_000, nameof(MaxSemanticSymbols));
        ValidateIntegerRange(MaxSemanticReferences, 0, 10_000_000, nameof(MaxSemanticReferences));
        ValidateIntegerRange(MaxSemanticDiagnostics, 0, 10_000_000, nameof(MaxSemanticDiagnostics));
        ValidateIntegerRange(MaxWorkspaceFiles, 1, 10_000_000, nameof(MaxWorkspaceFiles));
        ValidateIntegerRange(MaxWorkspaceTreeEntries, 1, 10_000_000, nameof(MaxWorkspaceTreeEntries));
        ValidateLongRange(MaxWorkspaceBytes, 1, 10_000_000_000_000, nameof(MaxWorkspaceBytes));
        ValidateLongRange(MaxWorkspaceFileBytes, 1, 1_000_000_000_000, nameof(MaxWorkspaceFileBytes));

        if (DeveloperCandidateCount > MaxDeveloperCandidateCount)
            throw InvalidRelationship(nameof(DeveloperCandidateCount), nameof(MaxDeveloperCandidateCount));
        if (MaxProjectTreeEntries < MaxWorkspaceFiles)
            throw InvalidRelationship(nameof(MaxProjectTreeEntries), nameof(MaxWorkspaceFiles));
        if (MaxWorkspaceTreeEntries < MaxWorkspaceFiles)
            throw InvalidRelationship(nameof(MaxWorkspaceTreeEntries), nameof(MaxWorkspaceFiles));
        if (MaxFilePatchCharacters > MaxPatchCharacters)
            throw InvalidRelationship(nameof(MaxFilePatchCharacters), nameof(MaxPatchCharacters));
        if (MaxPatchJudgeInputCharacters > MaxAgentPromptCharacters)
            throw InvalidRelationship(nameof(MaxPatchJudgeInputCharacters), nameof(MaxAgentPromptCharacters));
        if (MaxPatchCharacters > MaxAgentPromptCharacters / 2)
            throw InvalidRelationship(
                nameof(MaxPatchCharacters),
                $"one half of Agent:{nameof(MaxAgentPromptCharacters)}");
        if (MaxDeveloperObservationCharacters > MaxDeveloperTotalPromptCharacters)
            throw InvalidRelationship(nameof(MaxDeveloperObservationCharacters), nameof(MaxDeveloperTotalPromptCharacters));

        var concurrentDeveloperSessions = checked((long)MaxParallelism * MaxDeveloperCandidateCount);
        if (concurrentDeveloperSessions > MaximumConcurrentDeveloperSessions)
            throw InvalidProduct(
                nameof(MaxParallelism),
                nameof(MaxDeveloperCandidateCount),
                concurrentDeveloperSessions,
                MaximumConcurrentDeveloperSessions);

        var concurrentReviewerPrompts = checked((long)MaxParallelism * ReviewerFanOut);
        if (concurrentReviewerPrompts > MaximumConcurrentReviewerPrompts)
            throw InvalidProduct(
                nameof(MaxParallelism),
                nameof(ReviewerFanOut),
                concurrentReviewerPrompts,
                MaximumConcurrentReviewerPrompts);

        var promptHolders = Math.Max(
            MaxConcurrentLlmCalls,
            Math.Max(concurrentDeveloperSessions, concurrentReviewerPrompts));
        var effectivePromptCharacters = Math.Max(MaxAgentPromptCharacters, MaxDeveloperTotalPromptCharacters);
        var concurrentPromptCharacters = checked(promptHolders * effectivePromptCharacters);
        if (concurrentPromptCharacters > MaximumConcurrentPromptCharacters)
            throw InvalidProduct(
                nameof(MaxConcurrentLlmCalls),
                nameof(MaxAgentPromptCharacters),
                concurrentPromptCharacters,
                MaximumConcurrentPromptCharacters);

        var configuredConversationCharacters = checked(
            (long)MaxConversationEntriesInPrompt * MaxConversationMessageCharacters);
        if (configuredConversationCharacters > MaxConversationPromptCharacters)
            throw InvalidProduct(
                nameof(MaxConversationEntriesInPrompt),
                nameof(MaxConversationMessageCharacters),
                configuredConversationCharacters,
                MaxConversationPromptCharacters);

        var maximumConversationPromptCharacters =
            Math.Min(MaxAgentPromptCharacters, MaxDeveloperTotalPromptCharacters) / 4;
        if (MaxConversationPromptCharacters > maximumConversationPromptCharacters)
            throw InvalidRelationship(
                nameof(MaxConversationPromptCharacters),
                $"one quarter of the smaller of Agent:{nameof(MaxAgentPromptCharacters)} and Agent:{nameof(MaxDeveloperTotalPromptCharacters)}");
        if (MaxWorkspaceFileBytes > MaxWorkspaceBytes)
            throw InvalidRelationship(nameof(MaxWorkspaceFileBytes), nameof(MaxWorkspaceBytes));
        if (MaxIndexFileBytes > MaxWorkspaceFileBytes)
            throw InvalidRelationship(nameof(MaxIndexFileBytes), nameof(MaxWorkspaceFileBytes));

        if (string.IsNullOrWhiteSpace(WorkspaceRoot) ||
            WorkspaceRoot.Length > 4_096 ||
            WorkspaceRoot.Any(char.IsControl) ||
            !string.Equals(WorkspaceRoot, WorkspaceRoot.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Agent:{nameof(WorkspaceRoot)} must be non-empty, bounded, trimmed, and free of control characters.",
                nameof(WorkspaceRoot));
        }
    }

    public void ValidateCommandExecutionPolicy()
    {
        ValidateIntegerRange(
            CommandTimeoutSeconds,
            MinimumCommandTimeoutSeconds,
            MaximumCommandTimeoutSeconds,
            nameof(CommandTimeoutSeconds));
        ValidateIntegerRange(
            MaxCommandOutputLength,
            MinimumCommandOutputLength,
            MaximumCommandOutputLength,
            nameof(MaxCommandOutputLength));
    }

    internal static void ValidateRawPlanLimits(int steps, int entries, int characters)
    {
        ValidateIntegerRange(steps, 1, MaximumRawPlanSteps, nameof(MaxRawPlanSteps));
        ValidateIntegerRange(entries, 1, MaximumRawPlanCollectionEntries, nameof(MaxRawPlanCollectionEntries));
        ValidateIntegerRange(characters, 1, MaximumRawPlanCharacters, nameof(MaxRawPlanCharacters));
    }

    private static void ValidateIntegerRange(int value, int minimum, int maximum, string propertyName)
    {
        if (value < minimum || value > maximum)
        {
            throw new ArgumentOutOfRangeException(
                propertyName,
                value,
                $"Agent:{propertyName} must be between {minimum} and {maximum}, inclusive.");
        }
    }

    private static void ValidateLongRange(long value, long minimum, long maximum, string propertyName)
    {
        if (value < minimum || value > maximum)
        {
            throw new ArgumentOutOfRangeException(
                propertyName,
                value,
                $"Agent:{propertyName} must be between {minimum} and {maximum}, inclusive.");
        }
    }

    private static ArgumentOutOfRangeException InvalidRelationship(string valueName, string limitName) =>
        new(
            valueName,
            $"Agent:{valueName} must not exceed {FormatLimitName(limitName)}.");

    private static ArgumentOutOfRangeException InvalidProduct(
        string leftName,
        string rightName,
        long value,
        long maximum) =>
        new(
            leftName,
            value,
            $"Agent:{leftName} multiplied by Agent:{rightName} must not exceed {maximum}.");

    private static string FormatLimitName(string limitName) =>
        limitName.StartsWith("Agent:", StringComparison.Ordinal) || limitName.StartsWith("one ", StringComparison.Ordinal)
            ? limitName
            : $"Agent:{limitName}";
}

/// <summary>控制不可信仓库命令的执行后端与资源隔离边界。</summary>
public sealed class AgentExecutionOptions
{
    public const string SectionName = "AgentExecution";
    public const int MaximumHostExecutableNameLength = 64;
    public const int MaximumDockerInstanceIdLength = 63;
    public const int MaximumDockerDaemonIdLength = 256;
    public const int MaximumDockerImageReferenceLength = 512;
    public const int MaximumDockerHostLength = 512;
    public const int MaximumDockerClientPathLength = 4096;
    public const string InheritedDockerClientProfile = "inherited";
    public const string ExplicitDockerClientProfile = "explicit-mtls";
    public const int MinimumDockerLogMaxSizeMegabytes = 1;
    public const int MaximumDockerLogMaxSizeMegabytes = 64;
    public const int MinimumDockerLogMaxFiles = 1;
    public const int MaximumDockerLogMaxFiles = 2;
    private const string DockerSha256DigestSeparator = "@sha256:";

    /// <summary>Host 仅供本地开发；Production 必须使用 Docker。</summary>
    public string Backend { get; init; } = "Host";
    /// <summary>
    /// Reviewed absolute paths for commands that execute on the Worker host. Production must not
    /// rely on the Worker process PATH or current directory to select an executable.
    /// </summary>
    public Dictionary<string, string> HostExecutablePaths { get; init; } =
        new(StringComparer.OrdinalIgnoreCase);
    public string DockerExecutable { get; init; } = "docker";
    /// <summary>Exact remote Docker Engine endpoint used by the explicit production mTLS profile.</summary>
    public string DockerHost { get; init; } = string.Empty;
    public string DockerTlsCaCertificatePath { get; init; } = string.Empty;
    public string DockerTlsClientCertificatePath { get; init; } = string.Empty;
    public string DockerTlsClientKeyPath { get; init; } = string.Empty;
    /// <summary>Exact lowercase SHA-256 of the expected Docker daemon TLS leaf certificate DER.</summary>
    public string DockerExpectedServerLeafCertificateSha256 { get; init; } = string.Empty;
    /// <summary>Exact lowercase SHA-256 of the expected Docker daemon TLS leaf public-key SPKI.</summary>
    public string DockerExpectedServerPublicKeySpkiSha256 { get; init; } = string.Empty;
    /// <summary>Fixed Docker CLI config directory; production points to an immutable empty directory.</summary>
    public string DockerCliConfigDirectory { get; init; } = string.Empty;
    public string DockerImage { get; init; } = "mcr.microsoft.com/dotnet/sdk:10.0";
    /// <summary>
    /// Stable controller/deployment identity shared by every Worker replica that owns the same
    /// durable command journal. It must not be derived from a Pod or process identity.
    /// </summary>
    public string DockerInstanceId { get; init; } = string.Empty;
    /// <summary>
    /// Exact opaque daemon identity returned by <c>docker info --format {{json .ID}}</c>.
    /// Production Workers use it to fail readiness when an endpoint resolves to the wrong daemon.
    /// </summary>
    public string DockerExpectedDaemonId { get; init; } = string.Empty;
    public int DockerProbeTimeoutSeconds { get; init; } = 3;
    public string ContainerWorkspacePath { get; init; } = "/workspace";
    public string ContainerCachePath { get; init; } = "/home/app";
    public string ContainerUser { get; init; } = "1654:1654";
    public string NetworkMode { get; init; } = "none";
    public string RestoreNetworkMode { get; init; } = "none";
    public string PullPolicy { get; init; } = "never";
    /// <summary>Bounded daemon-side operational logs; recovered logs are never authoritative receipts.</summary>
    public string DockerLogDriver { get; init; } = "local";
    public int DockerLogMaxSizeMegabytes { get; init; } = 2;
    public int DockerLogMaxFiles { get; init; } = 1;
    public decimal CpuLimit { get; init; } = 2m;
    public long MemoryLimitBytes { get; init; } = 2_147_483_648;
    public int PidsLimit { get; init; } = 256;
    public long TempFileSystemBytes { get; init; } = 536_870_912;
    public int CleanupTimeoutSeconds { get; init; } = 15;
    public bool ReadOnlyRootFileSystem { get; init; } = true;

    public bool HasCanonicalHostExecutablePath(string executable) =>
        TryGetCanonicalHostExecutablePath(executable, out _);

    public bool TryGetCanonicalHostExecutablePath(string executable, out string path)
    {
        path = string.Empty;
        if (!IsValidHostExecutableName(executable) || HostExecutablePaths is null)
            return false;

        string? configured = null;
        foreach (var pair in HostExecutablePaths)
        {
            if (!string.Equals(pair.Key, executable, StringComparison.OrdinalIgnoreCase))
                continue;
            if (configured is not null)
                return false;
            configured = pair.Value;
        }

        if (!IsCanonicalAbsoluteHostExecutablePath(executable, configured))
            return false;
        path = configured!;
        return true;
    }

    public static bool IsValidHostExecutablePathConfiguration(
        IReadOnlyDictionary<string, string>? configuredPaths)
    {
        if (configuredPaths is null)
            return false;

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in configuredPaths)
        {
            if (!names.Add(pair.Key) || !IsCanonicalAbsoluteHostExecutablePath(pair.Key, pair.Value))
                return false;
        }
        return true;
    }

    public static bool IsValidHostExecutableName(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaximumHostExecutableNameLength ||
            !IsAsciiAlphaNumeric(value[0]))
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!IsAsciiAlphaNumeric(character) && character is not ('_' or '-'))
                return false;
        }
        return true;
    }

    public static bool IsCanonicalAbsoluteHostExecutablePath(string executable, string? value)
    {
        if (!IsValidHostExecutableName(executable) || string.IsNullOrWhiteSpace(value) ||
            value.Contains('\0') || value.Contains('\r') || value.Contains('\n') ||
            !string.Equals(value, value.Trim(), StringComparison.Ordinal) ||
            !Path.IsPathFullyQualified(value))
        {
            return false;
        }

        try
        {
            var fullPath = Path.GetFullPath(value);
            var pathComparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (!string.Equals(fullPath, value, pathComparison) ||
                !string.Equals(Path.TrimEndingDirectorySeparator(value), value, pathComparison))
            {
                return false;
            }

            var fileName = Path.GetFileName(value);
            var extension = Path.GetExtension(fileName);
            if (extension.Length > 0 && !extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
                return false;
            return string.Equals(
                Path.GetFileNameWithoutExtension(fileName),
                executable,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public bool HasAnyDockerClientProfileSetting() =>
        !string.IsNullOrEmpty(DockerHost) ||
        !string.IsNullOrEmpty(DockerTlsCaCertificatePath) ||
        !string.IsNullOrEmpty(DockerTlsClientCertificatePath) ||
        !string.IsNullOrEmpty(DockerTlsClientKeyPath) ||
        !string.IsNullOrEmpty(DockerCliConfigDirectory);

    public bool HasCompleteDockerClientProfile() =>
        !string.IsNullOrEmpty(DockerHost) &&
        !string.IsNullOrEmpty(DockerTlsCaCertificatePath) &&
        !string.IsNullOrEmpty(DockerTlsClientCertificatePath) &&
        !string.IsNullOrEmpty(DockerTlsClientKeyPath) &&
        !string.IsNullOrEmpty(DockerCliConfigDirectory);

    public bool HasAnyDockerServerPeerPinSetting() =>
        !string.IsNullOrEmpty(DockerExpectedServerLeafCertificateSha256) ||
        !string.IsNullOrEmpty(DockerExpectedServerPublicKeySpkiSha256);

    public bool HasValidDockerServerPeerPins() =>
        IsLowerSha256(DockerExpectedServerLeafCertificateSha256) &&
        IsLowerSha256(DockerExpectedServerPublicKeySpkiSha256);

    public bool HasValidDockerClientProfileConfiguration() =>
        IsCanonicalAbsoluteDockerExecutablePath(DockerExecutable) &&
        (!HasAnyDockerClientProfileSetting()
            ? !HasAnyDockerServerPeerPinSetting()
            : HasValidExplicitDockerClientProfile() &&
              (!HasAnyDockerServerPeerPinSetting() || HasValidDockerServerPeerPins()));

    public bool HasValidPinnedExplicitDockerClientProfile() =>
        HasValidExplicitDockerClientProfile() && HasValidDockerServerPeerPins();

    public bool HasValidExplicitDockerClientProfile() =>
        HasCompleteDockerClientProfile() &&
        IsCanonicalAbsoluteDockerExecutablePath(DockerExecutable) &&
        IsCanonicalDockerTcpHost(DockerHost) &&
        IsCanonicalAbsoluteDockerClientPath(DockerTlsCaCertificatePath) &&
        IsCanonicalAbsoluteDockerClientPath(DockerTlsClientCertificatePath) &&
        IsCanonicalAbsoluteDockerClientPath(DockerTlsClientKeyPath) &&
        IsCanonicalAbsoluteDockerClientPath(DockerCliConfigDirectory);

    public static bool IsLowerSha256(string? value)
    {
        if (value is not { Length: 64 })
            return false;
        foreach (var character in value)
        {
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
        }
        return true;
    }

    public static bool IsCanonicalAbsoluteDockerExecutablePath(string? value)
    {
        if (!IsCanonicalAbsoluteDockerClientPath(value))
            return false;

        var fileName = value![0] == '/'
            ? value[(value.LastIndexOf('/') + 1)..]
            : Path.GetFileName(value);
        var extension = Path.GetExtension(fileName);
        if (extension.Length > 0 && !extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            return false;
        return string.Equals(
            Path.GetFileNameWithoutExtension(fileName),
            "docker",
            StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsCanonicalDockerTcpHost(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumDockerHostLength ||
            !string.Equals(value, value.Trim(), StringComparison.Ordinal) ||
            !value.StartsWith("tcp://", StringComparison.Ordinal))
        {
            return false;
        }

        var authority = value[6..];
        var separator = authority.LastIndexOf(':');
        if (separator <= 0 || separator == authority.Length - 1 ||
            authority.IndexOfAny(['/', '\\', '?', '#', '@', '[', ']', '\0', '\r', '\n']) >= 0)
        {
            return false;
        }

        var host = authority[..separator];
        var portText = authority[(separator + 1)..];
        if (host.Length > 253 || portText.Length > 5 || portText[0] == '0' ||
            !int.TryParse(portText, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65_535 ||
            !string.Equals(portText, port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var label in host.Split('.'))
        {
            if (label.Length is < 1 or > 63 ||
                !IsLowerAlphaNumeric(label[0]) || !IsLowerAlphaNumeric(label[^1]))
            {
                return false;
            }
            foreach (var character in label)
            {
                if (!IsLowerAlphaNumeric(character) && character != '-')
                    return false;
            }
        }
        return true;
    }

    public static bool IsCanonicalAbsoluteDockerClientPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumDockerClientPathLength ||
            !string.Equals(value, value.Trim(), StringComparison.Ordinal) ||
            value.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            return false;
        }

        if (value[0] == '/')
        {
            if (value.Length == 1 || value[^1] == '/' || value.Contains("//", StringComparison.Ordinal) ||
                value.Contains('\\'))
            {
                return false;
            }
            return value.Split('/').Skip(1).All(segment =>
                segment.Length > 0 && segment is not "." and not "..");
        }

        try
        {
            if (!Path.IsPathFullyQualified(value))
                return false;
            var fullPath = Path.GetFullPath(value);
            return string.Equals(fullPath, value, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(Path.TrimEndingDirectorySeparator(value), value,
                       StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public static bool IsValidDockerInstanceId(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaximumDockerInstanceIdLength ||
            !IsLowerAlphaNumeric(value[0]) || !IsLowerAlphaNumeric(value[^1]))
            return false;

        foreach (var character in value)
        {
            if (!IsLowerAlphaNumeric(character) && character is not ('.' or '_' or '-'))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Docker treats the daemon ID as an opaque value. Keep validation intentionally grammar-neutral
    /// while rejecting empty, unbounded, or control-character configuration.
    /// </summary>
    public static bool IsValidDockerDaemonId(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaximumDockerDaemonIdLength)
            return false;

        foreach (var character in value)
        {
            if (char.IsControl(character))
                return false;
        }

        return true;
    }

    public static bool IsValidDockerImageReference(string? value)
    {
        if (!HasValidDockerImageCharacters(value)) return false;
        return value!.IndexOf('@') < 0 || HasCanonicalSha256Digest(value);
    }

    public static bool IsDigestPinnedDockerImage(string? value) =>
        HasValidDockerImageCharacters(value) && HasCanonicalSha256Digest(value!);

    private static bool HasValidDockerImageCharacters(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaximumDockerImageReferenceLength)
            return false;

        foreach (var character in value)
        {
            if (!IsAsciiAlphaNumeric(character) && character is not ('.' or '_' or '/' or '@' or ':' or '+' or '-'))
                return false;
        }

        return true;
    }

    private static bool HasCanonicalSha256Digest(string value)
    {
        var separator = value.LastIndexOf(DockerSha256DigestSeparator, StringComparison.Ordinal);
        if (separator <= 0 || value.IndexOf('@') != separator)
            return false;

        var digestStart = separator + DockerSha256DigestSeparator.Length;
        if (value.Length != digestStart + 64)
            return false;

        foreach (var character in value.AsSpan(digestStart))
        {
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
        }

        return true;
    }

    public static bool IsValidPullPolicy(string? value) =>
        value is "never" or "missing" or "always";

    public static bool IsValidDockerLogPolicy(string? driver, int maxSizeMegabytes, int maxFiles) =>
        driver == "local" &&
        maxSizeMegabytes is >= MinimumDockerLogMaxSizeMegabytes and <= MaximumDockerLogMaxSizeMegabytes &&
        maxFiles is >= MinimumDockerLogMaxFiles and <= MaximumDockerLogMaxFiles;

    private static bool IsAsciiAlphaNumeric(char value) =>
        value is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';

    private static bool IsLowerAlphaNumeric(char value) =>
        value is >= 'a' and <= 'z' or >= '0' and <= '9';
}
public sealed class AgentSecurityOptions
{
    public const string SectionName = "AgentSecurity";
    public List<string> AllowedWorkspaceRoots { get; set; } = [];
    // Keep the bind target empty: ConfigurationBinder appends array entries to initialized lists.
    // Runtime policy is supplied explicitly by configuration so duplicate entries fail closed.
    public List<string> AllowedExecutables { get; set; } = [];
    public Dictionary<string, AgentCommandCapabilityOptions> CommandCapabilities { get; set; } =
        AgentCommandCapabilityPolicyContract.CreateDefaultCapabilities();
}

/// <summary>Controls crash-resilient cleanup of physical Developer candidate workspaces.</summary>
public sealed class DeveloperSessionCleanupOptions
{
    public const string SectionName = "DeveloperSessionCleanup";

    public bool Enabled { get; set; } = true;
    public int ImmediateDeleteAttempts { get; set; } = 3;
    public int ImmediateRetryDelayMilliseconds { get; set; } = 100;
    public int ReaperPollIntervalSeconds { get; set; } = 30;
    public int ReaperBatchSize { get; set; } = 32;
    public int MaxReaperAttempts { get; set; } = 20;
    public int MaxOrphanAgeHours { get; set; } = 24;
    public int RetryBaseDelaySeconds { get; set; } = 5;
    public int RetryMaxDelaySeconds { get; set; } = 300;
    public int ProcessingClaimTimeoutSeconds { get; set; } = 120;
    public int HealthMaxPendingRecords { get; set; } = 100;
}
