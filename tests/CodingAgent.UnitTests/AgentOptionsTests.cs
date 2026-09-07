using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CodingAgent.UnitTests;

public sealed class AgentOptionsTests
{
    [Fact]
    public void ValidateProductionRanges_DefaultsAreValid()
    {
        var options = new AgentOptions();

        options.ValidateProductionRanges();

        Assert.True(options.RequireFreshDeveloperVerificationBeforeFinish);
        Assert.Equal(32_000_000, options.MaxInputTokensPerRun);
        Assert.Equal(1_048_576, options.MaxOutputTokensPerRun);
        Assert.Equal(33_048_576, options.MaxTotalTokensPerRun);
        Assert.Equal(250_000, options.MaxProjectTreeEntries);
        Assert.Equal(250_000, options.MaxWorkspaceTreeEntries);
    }

    [Theory]
    [InlineData(nameof(AgentOptions.MaxInputTokensPerRun))]
    [InlineData(nameof(AgentOptions.MaxOutputTokensPerRun))]
    [InlineData(nameof(AgentOptions.MaxTotalTokensPerRun))]
    public void ValidateProductionRanges_ZeroTokenBudgetFailsClosed(string propertyName)
    {
        var options = new AgentOptions();
        typeof(AgentOptions).GetProperty(propertyName)!.SetValue(options, 0L);

        var error = Assert.Throws<ArgumentOutOfRangeException>(options.ValidateProductionRanges);

        Assert.Contains($"Agent:{propertyName}", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateProductionRanges_TokenBudgetSumOverflowFailsClosed()
    {
        var options = new AgentOptions
        {
            MaxInputTokensPerRun = long.MaxValue,
            MaxOutputTokensPerRun = 1,
            MaxTotalTokensPerRun = long.MaxValue
        };

        var error = Assert.Throws<ArgumentOutOfRangeException>(options.ValidateProductionRanges);

        Assert.Equal(nameof(AgentOptions.MaxTotalTokensPerRun), error.ParamName);
        Assert.Contains(nameof(AgentOptions.MaxInputTokensPerRun), error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(AgentOptions.MaxOutputTokensPerRun), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateProductionRanges_TotalTokenBudgetCannotExceedComponentSum()
    {
        var options = new AgentOptions
        {
            MaxInputTokensPerRun = 10,
            MaxOutputTokensPerRun = 5,
            MaxTotalTokensPerRun = 16
        };

        var error = Assert.Throws<ArgumentOutOfRangeException>(options.ValidateProductionRanges);

        Assert.Equal(nameof(AgentOptions.MaxTotalTokensPerRun), error.ParamName);
        Assert.Contains(nameof(AgentOptions.MaxInputTokensPerRun), error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(AgentOptions.MaxOutputTokensPerRun), error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(1, 0, 1)]
    [InlineData(1, 1, 0)]
    [InlineData(10, 5, 16)]
    public void ExecutionLeaseAccessor_InvalidTokenBudgetFailsClosed(
        long maxInputTokens,
        long maxOutputTokens,
        long maxTotalTokens)
    {
        var jobId = Guid.NewGuid();
        var lease = new AgentJournalExecutionLease(
            jobId,
            OperationIdentity.CreateRunId(jobId, 1),
            OperationIdentity.CreateRunAttemptId(jobId, 1),
            1,
            "unit-test-worker",
            1,
            "worker/v1",
            "orchestrator/v1",
            1,
            maxInputTokens,
            maxOutputTokens,
            maxTotalTokens);

        Assert.Throws<ArgumentOutOfRangeException>(() => new AgentExecutionLeaseAccessor().Push(lease));
    }

    [Fact]
    public void ExecutionLeaseAccessor_TokenBudgetSumOverflowFailsClosed()
    {
        var jobId = Guid.NewGuid();
        var lease = new AgentJournalExecutionLease(
            jobId,
            OperationIdentity.CreateRunId(jobId, 1),
            OperationIdentity.CreateRunAttemptId(jobId, 1),
            1,
            "unit-test-worker",
            1,
            "worker/v1",
            "orchestrator/v1",
            1,
            long.MaxValue,
            1,
            long.MaxValue);

        Assert.Throws<ArgumentOutOfRangeException>(() => new AgentExecutionLeaseAccessor().Push(lease));
    }

    [Fact]
    public void LlmTokenUsage_ValidatesNonnegativeCheckedExactTotal()
    {
        Assert.Equal(new LlmTokenUsage(5, 3, 8), new LlmTokenUsage(5, 3, 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LlmTokenUsage(-1, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LlmTokenUsage(0, -1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LlmTokenUsage(0, 0, -1));
        Assert.Throws<ArgumentException>(() => new LlmTokenUsage(5, 3, 9));
        Assert.Throws<OverflowException>(() => new LlmTokenUsage(long.MaxValue, 1, long.MaxValue));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3601)]
    public void ValidateCommandExecutionPolicy_InvalidTimeoutFailsClosed(int timeoutSeconds)
    {
        var options = new AgentOptions { CommandTimeoutSeconds = timeoutSeconds };

        var error = Assert.Throws<ArgumentOutOfRangeException>(options.ValidateCommandExecutionPolicy);

        Assert.Contains("Agent:CommandTimeoutSeconds", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(150001)]
    public void ValidateCommandExecutionPolicy_UnsafeOutputBoundFailsClosed(int outputCharacters)
    {
        var options = new AgentOptions { MaxCommandOutputLength = outputCharacters };

        var error = Assert.Throws<ArgumentOutOfRangeException>(options.ValidateCommandExecutionPolicy);

        Assert.Contains("Agent:MaxCommandOutputLength", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10_000_001)]
    public void ValidateProductionRanges_ProjectTreeEntryBudgetRejectsInvalidRange(int value)
    {
        var options = new AgentOptions { MaxProjectTreeEntries = value };

        var error = Assert.Throws<ArgumentOutOfRangeException>(options.ValidateProductionRanges);

        Assert.Contains("Agent:MaxProjectTreeEntries", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateProductionRanges_ProjectTreeEntryBudgetMustCoverWorkspaceFileBudget()
    {
        var options = new AgentOptions
        {
            MaxProjectTreeEntries = 99,
            MaxWorkspaceFiles = 100
        };

        var error = Assert.Throws<ArgumentOutOfRangeException>(options.ValidateProductionRanges);

        Assert.Contains(nameof(AgentOptions.MaxProjectTreeEntries), error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(AgentOptions.MaxWorkspaceFiles), error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10_000_001)]
    public void ValidateProductionRanges_WorkspaceTreeEntryBudgetRejectsInvalidRange(int value)
    {
        var options = new AgentOptions { MaxWorkspaceTreeEntries = value };

        var error = Assert.Throws<ArgumentOutOfRangeException>(options.ValidateProductionRanges);

        Assert.Contains("Agent:MaxWorkspaceTreeEntries", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateProductionRanges_WorkspaceTreeEntryBudgetMustCoverWorkspaceFileBudget()
    {
        var options = new AgentOptions
        {
            MaxWorkspaceTreeEntries = 99,
            MaxWorkspaceFiles = 100
        };

        var error = Assert.Throws<ArgumentOutOfRangeException>(options.ValidateProductionRanges);

        Assert.Contains(nameof(AgentOptions.MaxWorkspaceTreeEntries), error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(AgentOptions.MaxWorkspaceFiles), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateProductionRanges_CrossFieldMismatchFailsClosed()
    {
        var candidates = new AgentOptions
        {
            DeveloperCandidateCount = 5,
            MaxDeveloperCandidateCount = 4
        };
        var workspace = new AgentOptions
        {
            MaxWorkspaceBytes = 100,
            MaxWorkspaceFileBytes = 101
        };

        Assert.Throws<ArgumentOutOfRangeException>(candidates.ValidateProductionRanges);
        Assert.Throws<ArgumentOutOfRangeException>(workspace.ValidateProductionRanges);
    }


    [Fact]
    public void ValidateProductionRanges_AllNumericLimitsRejectNegativeValues()
    {
        var numericProperties = typeof(AgentOptions).GetProperties()
            .Where(property => property.PropertyType == typeof(int) || property.PropertyType == typeof(long))
            .ToArray();

        Assert.NotEmpty(numericProperties);
        foreach (var property in numericProperties)
        {
            var options = new AgentOptions();
            var invalidValue = property.PropertyType == typeof(int) ? (object)(-1) : -1L;
            property.SetValue(options, invalidValue);

            var error = Assert.ThrowsAny<ArgumentException>(options.ValidateProductionRanges);

            Assert.Contains($"Agent:{property.Name}", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ValidateProductionRanges_ExplicitDisableOnlyLimitsRemainValid()
    {
        var options = new AgentOptions
        {
            MaxBuildFixIterations = 0,
            MaxPlannerFileEntries = 0,
            MaxSemanticSymbols = 0,
            MaxSemanticReferences = 0,
            MaxSemanticDiagnostics = 0
        };

        options.ValidateProductionRanges();
    }

    [Theory]
    [InlineData(nameof(AgentOptions.ReviewerFanOut), 5)]
    [InlineData(nameof(AgentOptions.MaxRepeatedPatchSelections), 1)]
    [InlineData(nameof(AgentOptions.MaxConversationMessageCharacters), 199)]
    [InlineData(nameof(AgentOptions.MaxDeveloperObservationCharacters), 999)]
    [InlineData(nameof(AgentOptions.MaxDeveloperTotalPromptCharacters), 3_999)]
    public void ValidateProductionRanges_IneffectiveClampedValuesFailClosed(string propertyName, int value)
    {
        var options = new AgentOptions();
        typeof(AgentOptions).GetProperty(propertyName)!.SetValue(options, value);

        var error = Assert.Throws<ArgumentOutOfRangeException>(options.ValidateProductionRanges);

        Assert.Contains($"Agent:{propertyName}", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateProductionRanges_ConcurrentDeveloperSessionEnvelopeIsClosed()
    {
        var boundary = new AgentOptions
        {
            MaxParallelism = 8,
            DeveloperCandidateCount = 4,
            MaxDeveloperCandidateCount = 4
        };
        var excessive = new AgentOptions
        {
            MaxParallelism = 9,
            DeveloperCandidateCount = 4,
            MaxDeveloperCandidateCount = 4
        };

        boundary.ValidateProductionRanges();
        var error = Assert.Throws<ArgumentOutOfRangeException>(excessive.ValidateProductionRanges);

        Assert.Contains(nameof(AgentOptions.MaxParallelism), error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(AgentOptions.MaxDeveloperCandidateCount), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateProductionRanges_ConcurrentReviewerEnvelopeIsClosed()
    {
        var boundary = new AgentOptions
        {
            MaxParallelism = 8,
            DeveloperCandidateCount = 1,
            MaxDeveloperCandidateCount = 1,
            ReviewerFanOut = 4
        };
        var excessive = new AgentOptions
        {
            MaxParallelism = 9,
            DeveloperCandidateCount = 1,
            MaxDeveloperCandidateCount = 1,
            ReviewerFanOut = 4
        };

        boundary.ValidateProductionRanges();
        var error = Assert.Throws<ArgumentOutOfRangeException>(excessive.ValidateProductionRanges);

        Assert.Contains(nameof(AgentOptions.MaxParallelism), error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(AgentOptions.ReviewerFanOut), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateProductionRanges_ConcurrentPromptCharacterEnvelopeIsClosed()
    {
        var boundary = new AgentOptions { MaxConcurrentLlmCalls = 64 };
        var excessive = new AgentOptions { MaxConcurrentLlmCalls = 65 };

        boundary.ValidateProductionRanges();
        var error = Assert.Throws<ArgumentOutOfRangeException>(excessive.ValidateProductionRanges);

        Assert.Contains(nameof(AgentOptions.MaxConcurrentLlmCalls), error.Message, StringComparison.Ordinal);
        Assert.Contains(AgentOptions.MaximumConcurrentPromptCharacters.ToString(), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateProductionRanges_ConversationAggregateAndPromptShareAreClosed()
    {
        var aggregateOverflow = new AgentOptions { MaxConversationMessageCharacters = 4_001 };
        var promptShareOverflow = new AgentOptions { MaxConversationPromptCharacters = 125_001 };

        var aggregateError = Assert.Throws<ArgumentOutOfRangeException>(aggregateOverflow.ValidateProductionRanges);
        var shareError = Assert.Throws<ArgumentOutOfRangeException>(promptShareOverflow.ValidateProductionRanges);

        Assert.Contains(nameof(AgentOptions.MaxConversationEntriesInPrompt), aggregateError.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(AgentOptions.MaxConversationMessageCharacters), aggregateError.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(AgentOptions.MaxConversationPromptCharacters), shareError.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(AgentOptions.MaxDeveloperTotalPromptCharacters), shareError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateProductionRanges_PatchJudgeAndSinglePatchPromptSharesAreClosed()
    {
        var judgeOverflow = new AgentOptions { MaxPatchJudgeInputCharacters = 1_000_001 };
        var patchOverflow = new AgentOptions { MaxAgentPromptCharacters = 900_000 };

        var judgeError = Assert.Throws<ArgumentOutOfRangeException>(judgeOverflow.ValidateProductionRanges);
        var patchError = Assert.Throws<ArgumentOutOfRangeException>(patchOverflow.ValidateProductionRanges);

        Assert.Contains(nameof(AgentOptions.MaxPatchJudgeInputCharacters), judgeError.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(AgentOptions.MaxAgentPromptCharacters), judgeError.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(AgentOptions.MaxPatchCharacters), patchError.Message, StringComparison.Ordinal);
        Assert.Contains("one half", patchError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AgentExecutionOptions_DockerImageValidationRequiresExactCanonicalDigest()
    {
        var valid = "registry.example:5000/team/image:release@sha256:" + new string('a', 64);
        var invalid = new[]
        {
            string.Empty,
            "image@sha256:x",
            "image@sha256:" + new string('a', 63),
            "image@sha256:" + new string('a', 65),
            "image@sha256:" + new string('z', 64),
            "image@SHA256:" + new string('a', 64),
            "image@sha256:" + new string('A', 64),
            "image@sha256:" + new string('a', 64) + ":unexpected",
            "image@sha256:" + new string('a', 64) + "@sha256:" + new string('b', 64)
        };

        Assert.True(AgentExecutionOptions.IsValidDockerImageReference("mcr.microsoft.com/dotnet/sdk:10.0"));
        Assert.True(AgentExecutionOptions.IsDigestPinnedDockerImage(valid));
        Assert.All(invalid, value => Assert.False(AgentExecutionOptions.IsDigestPinnedDockerImage(value)));
        Assert.False(AgentExecutionOptions.IsValidDockerImageReference("image:tag\nmalformed"));
    }

    [Fact]
    public void AgentExecutionOptions_HostExecutablePathConfigurationAcceptsCanonicalAbsoluteGitPath()
    {
        var configured = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["git"] = CanonicalGitPath
        };
        var options = new AgentExecutionOptions { HostExecutablePaths = configured };

        Assert.True(AgentExecutionOptions.IsValidHostExecutablePathConfiguration(configured));
        Assert.True(options.TryGetCanonicalHostExecutablePath("git", out var resolved));
        Assert.Equal(CanonicalGitPath, resolved);
    }

    [Fact]
    public void AgentExecutionOptions_HostExecutablePathConfigurationRejectsAmbiguousOrUnsafeEntries()
    {
        IReadOnlyDictionary<string, string>[] invalid =
        [
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["git"] = "bin/git"
            },
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["git"] = MismatchedExecutablePath
            },
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["git"] = CanonicalGitPath,
                ["GIT"] = CanonicalGitPath
            },
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["git"] = CanonicalGitPath + "\n"
            },
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["git\r"] = CanonicalGitPath
            }
        ];

        Assert.All(invalid, configured =>
            Assert.False(AgentExecutionOptions.IsValidHostExecutablePathConfiguration(configured)));
    }

    [Theory]
    [InlineData("never", true)]
    [InlineData("missing", true)]
    [InlineData("always", true)]
    [InlineData("NEVER", false)]
    [InlineData("Never", false)]
    [InlineData("", false)]
    public void AgentExecutionOptions_PullPolicyRequiresCanonicalValue(string value, bool expected)
    {
        Assert.Equal(expected, AgentExecutionOptions.IsValidPullPolicy(value));
    }

    [Fact]
    public void AddCodingAgent_DockerWorkerRejectsNonCanonicalPullPolicyDuringRegistration()
    {
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AgentExecution:Backend"] = "Docker",
                ["AgentExecution:DockerExecutable"] = CanonicalDockerPath,
                ["AgentExecution:DockerInstanceId"] = "production-worker",
                ["AgentExecution:PullPolicy"] = "NEVER"
            })
            .Build();
        var services = new ServiceCollection();

        var error = Assert.Throws<InvalidOperationException>(() =>
            services.AddCodingAgent(configuration, runsWorker: true));

        Assert.Contains("AgentExecution:PullPolicy", error.Message, StringComparison.Ordinal);
        Assert.Empty(services);
    }
    [Fact]
    public void AddCodingAgent_ProductionWorkerRejectsDisabledFreshDeveloperVerification()
    {
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agent:RequireFreshDeveloperVerificationBeforeFinish"] = "false"
            })
            .Build();
        var services = new ServiceCollection();

        var error = Assert.Throws<InvalidOperationException>(() =>
            services.AddCodingAgent(configuration, runsWorker: true, isProduction: true));

        Assert.Contains(
            "Agent:RequireFreshDeveloperVerificationBeforeFinish=true",
            error.Message,
            StringComparison.Ordinal);
        Assert.Empty(services);
    }

    [Fact]
    public void AddCodingAgent_InvalidHostExecutablePathFailsBeforeRegisteringServices()
    {
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AgentExecution:HostExecutablePaths:git"] = "bin/git"
            })
            .Build();
        var services = new ServiceCollection();

        var error = Assert.Throws<InvalidOperationException>(() =>
            services.AddCodingAgent(configuration, runsWorker: false));

        Assert.Contains("AgentExecution:HostExecutablePaths", error.Message, StringComparison.Ordinal);
        Assert.Empty(services);
    }

    [Fact]
    public void AddCodingAgent_InvalidAgentOptionsFailDuringRegistration()
    {
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agent:CommandTimeoutSeconds"] = "0"
            })
            .Build();
        var services = new ServiceCollection();

        var error = Assert.Throws<ArgumentOutOfRangeException>(() =>
            services.AddCodingAgent(configuration, runsWorker: false));

        Assert.Contains("Agent:CommandTimeoutSeconds", error.Message, StringComparison.Ordinal);
    }

    private static string CanonicalDockerPath => OperatingSystem.IsWindows()
        ? @"C:\Program Files\Docker\docker.exe"
        : "/usr/local/bin/docker";

    private static string CanonicalGitPath => OperatingSystem.IsWindows()
        ? @"C:\Program Files\Git\cmd\git.exe"
        : "/usr/bin/git";

    private static string MismatchedExecutablePath => OperatingSystem.IsWindows()
        ? @"C:\Program Files\Git\bin\bash.exe"
        : "/usr/bin/bash";
}
