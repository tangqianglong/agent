using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Utilities;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.Infrastructure.Tools;

public sealed class DotnetTool : IDotnetTool
{
    private const string CommandHandlerVersion = DeveloperToolSessionContractProtocol.DotnetCommandHandlerVersion;
    private const RegexOptions TestSummaryRegexOptions = RegexOptions.IgnoreCase | RegexOptions.Singleline |
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly TimeSpan TestSummaryMatchTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly Regex FailedFirstTestSummaryPattern = new(
        @"(?:Failed|失败)\s*[:：]\s*(?<failed>\d+).*?(?:Passed|通过)\s*[:：]\s*(?<passed>\d+).*?(?:Skipped|已跳过)\s*[:：]\s*(?<skipped>\d+).*?(?:Total|总计)\s*[:：]\s*(?<total>\d+)",
        TestSummaryRegexOptions, TestSummaryMatchTimeout);
    private static readonly Regex TotalFirstTestSummaryPattern = new(
        @"(?:Total tests|测试总数)\s*[:：]\s*(?<total>\d+).*?(?:Passed|通过)\s*[:：]\s*(?<passed>\d+).*?(?:Failed|失败)\s*[:：]\s*(?<failed>\d+).*?(?:Skipped|已跳过)\s*[:：]\s*(?<skipped>\d+)",
        TestSummaryRegexOptions, TestSummaryMatchTimeout);
    private readonly IShellTool _shell;
    private readonly IDurableCommandExecutor? _durableCommandExecutor;
    private readonly IWorkspaceFingerprintProvider? _workspaceFingerprintProvider;
    private readonly int _maxCommandOutputLength;
    private readonly int _maxTestProjectBytes;
    private readonly int _maxTestDiscoveryEntries;
    private readonly long _maxTestDiscoveryBytes;
    private static readonly HashSet<string> IgnoredTestDiscoveryDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj"
    };

    public DotnetTool(IShellTool shell)
        : this(shell, new AgentOptions())
    { }

    public DotnetTool(IShellTool shell, AgentOptions options)
    {
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(options);
        options.ValidateCommandExecutionPolicy();
        _shell = shell;
        _maxCommandOutputLength = options.MaxCommandOutputLength;
        _maxTestProjectBytes = options.MaxIndexFileBytes;
        _maxTestDiscoveryEntries = options.MaxProjectTreeEntries;
        _maxTestDiscoveryBytes = options.MaxWorkspaceBytes;
        ArgumentOutOfRangeException.ThrowIfLessThan(_maxTestProjectBytes, 1, nameof(options.MaxIndexFileBytes));
        ArgumentOutOfRangeException.ThrowIfLessThan(_maxTestDiscoveryEntries, 1, nameof(options.MaxProjectTreeEntries));
        ArgumentOutOfRangeException.ThrowIfLessThan(_maxTestDiscoveryBytes, 1, nameof(options.MaxWorkspaceBytes));
    }

    public DotnetTool(
        IShellTool shell,
        IDurableCommandExecutor durableCommandExecutor,
        IWorkspaceFingerprintProvider workspaceFingerprintProvider)
        : this(shell, durableCommandExecutor, workspaceFingerprintProvider, new AgentOptions())
    { }

    public DotnetTool(
        IShellTool shell,
        IDurableCommandExecutor durableCommandExecutor,
        IWorkspaceFingerprintProvider workspaceFingerprintProvider,
        AgentOptions options)
        : this(shell, options)
    {
        ArgumentNullException.ThrowIfNull(durableCommandExecutor);
        ArgumentNullException.ThrowIfNull(workspaceFingerprintProvider);
        _durableCommandExecutor = durableCommandExecutor;
        _workspaceFingerprintProvider = workspaceFingerprintProvider;
    }
    private static readonly HashSet<string> AllowedOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--nologo", "--no-restore", "--no-build", "--configuration", "-c", "--framework", "-f",
        "--filter", "--verbosity", "-v", "--results-directory", "--logger", "--collect"
    };

    private static readonly HashSet<string> ValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--configuration", "-c", "--framework", "-f", "--filter", "--verbosity", "-v",
        "--results-directory", "--logger", "--collect"
    };

    private static readonly HashSet<string> AllowedFormatOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--no-restore", "--verify-no-changes", "--include-generated", "--verbosity", "-v",
        "--severity", "--diagnostics", "--include", "--exclude"
    };

    private static readonly HashSet<string> FormatValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--verbosity", "-v", "--severity", "--diagnostics", "--include", "--exclude"
    };

    private static readonly HashSet<string> AllowedRequiredGates = new(StringComparer.OrdinalIgnoreCase)
    {
        "restore", "build", "test", "format", "lint"
    };

    public Task<CommandResult> RestoreAsync(string projectPath, CancellationToken cancellationToken) =>
        RestoreCoreAsync(projectPath, null, cancellationToken);

    public Task<CommandResult> RestoreAsync(
        string projectPath,
        DurableOperationContext operation,
        CancellationToken cancellationToken) =>
        RestoreCoreAsync(projectPath, operation, cancellationToken);

    public Task<CommandResult> BuildAsync(string projectPath, CancellationToken cancellationToken) =>
        BuildCoreAsync(projectPath, null, cancellationToken);

    public Task<CommandResult> BuildAsync(
        string projectPath,
        DurableOperationContext operation,
        CancellationToken cancellationToken) =>
        BuildCoreAsync(projectPath, operation, cancellationToken);

    public Task<CommandResult> TestAsync(string projectPath, CancellationToken cancellationToken) =>
        TestCoreAsync(projectPath, null, cancellationToken);

    public Task<CommandResult> TestAsync(
        string projectPath,
        DurableOperationContext operation,
        CancellationToken cancellationToken) =>
        TestCoreAsync(projectPath, operation, cancellationToken);

    public Task<IReadOnlyDictionary<string, CommandResult>> RunConfiguredQualityGatesAsync(
        string projectPath,
        CancellationToken cancellationToken) =>
        RunConfiguredQualityGatesCoreAsync(projectPath, null, cancellationToken);

    public Task<IReadOnlyDictionary<string, CommandResult>> RunConfiguredQualityGatesAsync(
        string projectPath,
        DurableOperationContext operation,
        CancellationToken cancellationToken) =>
        RunConfiguredQualityGatesCoreAsync(projectPath, operation, cancellationToken);

    private Task<CommandResult> RestoreCoreAsync(
        string projectPath,
        DurableOperationContext? operation,
        CancellationToken cancellationToken) =>
        ExecuteConfiguredOrDefaultAsync(
            projectPath,
            "restore",
            ["restore", "--nologo"],
            operation,
            DurableReplayClass.VerifyThenRetry,
            cancellationToken);

    private Task<CommandResult> BuildCoreAsync(
        string projectPath,
        DurableOperationContext? operation,
        CancellationToken cancellationToken) =>
        ExecuteConfiguredOrDefaultAsync(
            projectPath,
            "build",
            ["build", "--nologo"],
            operation,
            DurableReplayClass.VerifyThenRetry,
            cancellationToken);

    private async Task<CommandResult> TestCoreAsync(
        string projectPath,
        DurableOperationContext? operation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var configured = (await LoadConfigurationAsync(projectPath, cancellationToken))?.Test;
        if (configured is { Count: > 0 })
        {
            var command = new ShellCommand("dotnet", ValidateArguments(projectPath, "test", configured), projectPath);
            var configuredResult = await ExecuteCommandAsync(
                projectPath,
                command,
                operation,
                DurableReplayClass.Never,
                cancellationToken);
            PopulateTestCounts(configuredResult);
            EnsureTestsWereDiscovered(configuredResult);
            return configuredResult;
        }

        // Do not rely on project names. Explicitly discover test projects and execute each physical
        // process under a stable action key so a takeover never repeats an already verified project.
        var testProjects = (await DiscoverTestProjectsAsync(projectPath, cancellationToken))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        if (testProjects.Length == 0)
        {
            var fallback = await ExecuteCommandAsync(
                projectPath,
                new ShellCommand("dotnet", ["test", "--nologo"], projectPath),
                operation,
                DurableReplayClass.Never,
                cancellationToken);
            PopulateTestCounts(fallback);
            EnsureTestsWereDiscovered(fallback);
            return fallback;
        }

        var results = new TestResultAccumulator(testProjects.Length, _maxCommandOutputLength);
        foreach (var testProject in testProjects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(projectPath, testProject);
            var childOperation = operation?.ForAction(
                $"{operation.ActionKey}/project/{ComputeStablePathHash(relative)}");
            var result = await ExecuteCommandAsync(
                projectPath,
                new ShellCommand("dotnet", ["test", relative, "--nologo"], projectPath),
                childOperation,
                DurableReplayClass.Never,
                cancellationToken);
            PopulateTestCounts(result);
            EnsureTestsWereDiscovered(result);
            if (!results.TryAdd(result)) break;
        }
        return results.ToCommandResult();
    }

    private async Task<IReadOnlyDictionary<string, CommandResult>> RunConfiguredQualityGatesCoreAsync(
        string projectPath,
        DurableOperationContext? operation,
        CancellationToken cancellationToken)
    {
        var configuration = await LoadConfigurationAsync(projectPath, cancellationToken);
        if (configuration is null || configuration.RequiredGates.Count == 0)
            return new Dictionary<string, CommandResult>(StringComparer.OrdinalIgnoreCase);

        var commands = new List<(string Gate, IReadOnlyList<string> Arguments)>();
        foreach (var gate in configuration.RequiredGates
                     .Select(value => value.Trim().ToLowerInvariant())
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (gate is "restore" or "build" or "test") continue;
            var configured = gate == "format" ? configuration.Format : configuration.Lint;
            if (configured is not { Count: > 0 })
                throw new InvalidOperationException($"requiredGates declared {gate}, but no command is configured.");
            commands.Add((gate, ValidateFormatArguments(projectPath, gate, configured)));
        }

        var results = new Dictionary<string, CommandResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var command in commands)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var childOperation = operation?.ForAction($"{operation.ActionKey}/{command.Gate}");
            var result = await ExecuteCommandAsync(
                projectPath,
                new ShellCommand("dotnet", command.Arguments, projectPath),
                childOperation,
                DurableReplayClass.Never,
                cancellationToken);
            result = AdmitNonTestResult(result);
            results.Add(command.Gate, result);
            if (!result.IsSuccess) break;
        }
        return results;
    }
    private CommandResult AdmitNonTestResult(CommandResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!result.IsSuccess || result.ExitCode is 0) return result;

        // A status label cannot override absent or contradictory process-exit evidence.
        // Keep the backend-owned receipt unchanged; reject only this admitted observation.
        var error = new BoundedTextBuffer(_maxCommandOutputLength);
        if (!string.IsNullOrWhiteSpace(result.StandardError))
        {
            error.Append(result.StandardError);
            error.Append(Environment.NewLine);
        }
        error.Append("dotnet command rejected: successful process requires a zero exit code.");
        return new CommandResult
        {
            Status = CommandExecutionStatus.Failed,
            FileName = result.FileName,
            Arguments = result.Arguments,
            ExitCode = result.ExitCode,
            StandardOutput = result.StandardOutput,
            StandardError = error.ToString(),
            Duration = result.Duration,
            TotalTests = result.TotalTests,
            PassedTests = result.PassedTests,
            FailedTests = result.FailedTests,
            SkippedTests = result.SkippedTests
        };
    }

    private void EnsureTestsWereDiscovered(CommandResult result)
    {
        if (!result.IsSuccess) return;

        string? diagnostic = null;
        if (result.TotalTests is not > 0)
            diagnostic = "dotnet test 未报告任何已发现测试；拒绝将无测试执行标记为成功。";
        else if (result.ExitCode is not 0)
            diagnostic = "dotnet test rejected: successful process requires a zero exit code.";
        else if (result.PassedTests is not { } passed || result.FailedTests is not { } failed ||
                 result.SkippedTests is not { } skipped || passed < 0 || failed < 0 || skipped < 0 ||
                 (long)passed + failed + skipped != result.TotalTests.Value)
            diagnostic = "dotnet test rejected: inconsistent test counters.";
        else if (failed > 0)
            diagnostic = "dotnet test rejected: summary reports failed tests.";

        if (diagnostic is null) return;
        // Parsed counts are diagnostic observations, not proof that a run passed.
        // Preserve the process exit code rather than inventing an aggregate exit.
        result.Status = CommandExecutionStatus.Failed;
        result.StandardError = BoundedText.TruncateMiddle(
            string.Join(Environment.NewLine,
                new[] { result.StandardError, diagnostic }.Where(x => !string.IsNullOrWhiteSpace(x))),
            _maxCommandOutputLength);
    }

    private sealed class TestResultAccumulator
    {
        private readonly int _projectCount;
        private readonly BoundedTextBuffer _standardOutput;
        private readonly BoundedTextBuffer _standardError;
        private bool _hasStandardOutput;
        private bool _hasStandardError;
        private (CommandExecutionStatus Status, int? ExitCode)? _firstFailure;
        private bool _aggregationRejected;
        private long _durationTicks;
        private int _totalTests;
        private int _passedTests;
        private int _failedTests;
        private int _skippedTests;

        public TestResultAccumulator(int projectCount, int maxCommandOutputLength)
        {
            _projectCount = projectCount;
            _standardOutput = new BoundedTextBuffer(maxCommandOutputLength);
            _standardError = new BoundedTextBuffer(maxCommandOutputLength);
        }

        public bool TryAdd(CommandResult result)
        {
            ArgumentNullException.ThrowIfNull(result);
            if (_aggregationRejected) return false;
            // Later dispatch may reuse or mutate backend-owned results. Retain only the
            // first admitted failure values, never its mutable CommandResult reference.
            if (_firstFailure is null && !result.IsSuccess)
                _firstFailure = (result.Status, result.ExitCode);
            Append(_standardOutput, ref _hasStandardOutput, result.StandardOutput);
            Append(_standardError, ref _hasStandardError, result.StandardError);
            try
            {
                // Commit numeric fields only after every checked addition succeeds.
                var durationTicks = checked(_durationTicks + result.Duration.Ticks);
                var totalTests = checked(_totalTests + (result.TotalTests ?? 0));
                var passedTests = checked(_passedTests + (result.PassedTests ?? 0));
                var failedTests = checked(_failedTests + (result.FailedTests ?? 0));
                var skippedTests = checked(_skippedTests + (result.SkippedTests ?? 0));
                _durationTicks = durationTicks;
                _totalTests = totalTests;
                _passedTests = passedTests;
                _failedTests = failedTests;
                _skippedTests = skippedTests;
                return true;
            }
            catch (OverflowException)
            {
                // Preserve fail-closed behavior and stop further project dispatch, but
                // retain bounded diagnostics instead of losing the command result.
                _aggregationRejected = true;
                Append(_standardError, ref _hasStandardError,
                    "dotnet test aggregate rejected: numeric overflow; remaining projects were not dispatched. Counts are unavailable; duration covers only the accepted prefix.");
                return false;
            }
        }

        public CommandResult ToCommandResult() => new()
        {
            Status = _firstFailure?.Status ?? (_aggregationRejected ? CommandExecutionStatus.Failed : CommandExecutionStatus.Succeeded),
            FileName = "dotnet",
            Arguments = $"test ({_projectCount} projects)",
            ExitCode = _firstFailure is not null ? _firstFailure.Value.ExitCode : (_aggregationRejected ? (int?)null : 0),
            StandardOutput = _standardOutput.ToString(),
            StandardError = _standardError.ToString(),
            Duration = TimeSpan.FromTicks(_durationTicks),
            TotalTests = _aggregationRejected ? null : _totalTests,
            PassedTests = _aggregationRejected ? null : _passedTests,
            FailedTests = _aggregationRejected ? null : _failedTests,
            SkippedTests = _aggregationRejected ? null : _skippedTests
        };

        private static void Append(BoundedTextBuffer destination, ref bool hasValue, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            if (hasValue) destination.Append(Environment.NewLine);
            destination.Append(value);
            hasValue = true;
        }
    }

    private async Task<IReadOnlyList<string>> DiscoverTestProjectsAsync(
        string projectPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var projects = new List<string>();
        var remainingBytes = _maxTestDiscoveryBytes;
        try
        {
            // Finish the entire admitted tree before allowing any shell/durable dispatch.
            foreach (var file in SafeFileTree.EnumerateFiles(
                         projectPath,
                         IgnoredTestDiscoveryDirectories,
                         _maxTestDiscoveryEntries,
                         cancellationToken,
                         rejectLinks: true))
            {
                if (!Path.GetExtension(file).Equals(".csproj", StringComparison.OrdinalIgnoreCase)) continue;
                // Charge every project, not just tests, before parsing or dispatch. Limit the
                // existing no-follow reader to the remaining total as well as the per-file cap.
                if (remainingBytes == 0) throw new IOException("Test project discovery exhausted its byte budget.");
                var source = await SafeFileAccess.ReadAllBytesAsync(
                    projectPath, file, Math.Min(_maxTestProjectBytes, remainingBytes), cancellationToken);
                if (source is null) throw new IOException("Test project discovery exceeded its byte budget.");
                cancellationToken.ThrowIfCancellationRequested();
                remainingBytes -= source.Content.LongLength;

                // Parse the same bounded, no-follow read; preserve XML encoding declarations.
                using var stream = new MemoryStream(source.Content, writable: false);
                using var reader = XmlReader.Create(stream, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = _maxTestProjectBytes,
                    MaxCharactersFromEntities = _maxTestProjectBytes
                });
                var document = XDocument.Load(reader, LoadOptions.None);
                cancellationToken.ThrowIfCancellationRequested();
                var values = document.Descendants().Where(x => x.Name.LocalName == "IsTestProject").Select(x => x.Value.Trim());
                var hasFlag = values.Any(x => x.Equals("true", StringComparison.OrdinalIgnoreCase));
                var hasSdk = document.Descendants().Where(x => x.Name.LocalName == "PackageReference")
                    .Any(x => ((string?)x.Attribute("Include") ?? (string?)x.Attribute("Update") ?? string.Empty)
                        .Equals("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase));
                if (hasFlag || hasSdk) projects.Add(file);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return projects;
        }
        catch (UnauthorizedAccessException)
        {
            throw new UnauthorizedAccessException("Test project discovery rejected a link or inaccessible path.");
        }
        catch (Exception exception) when (exception is IOException or XmlException or DecoderFallbackException)
        {
            // Do not expose paths, project content, decoder input or nested OS/XML errors.
            throw new IOException("Test project discovery could not safely inspect every project file.");
        }
    }

    private async Task<CommandResult> ExecuteConfiguredOrDefaultAsync(
        string projectPath,
        string key,
        IReadOnlyList<string> defaults,
        DurableOperationContext? operation,
        DurableReplayClass replayClass,
        CancellationToken cancellationToken)
    {
        var config = await LoadConfigurationAsync(projectPath, cancellationToken);
        var configured = key == "restore" ? config?.Restore : config?.Build;
        var arguments = configured is { Count: > 0 } ? ValidateArguments(projectPath, key, configured) : defaults;
        var result = await ExecuteCommandAsync(
            projectPath,
            new ShellCommand("dotnet", arguments, projectPath),
            operation,
            replayClass,
            cancellationToken);
        return AdmitNonTestResult(result);
    }

    private async Task<CommandResult> ExecuteCommandAsync(
        string projectPath,
        ShellCommand command,
        DurableOperationContext? operation,
        DurableReplayClass replayClass,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CommandArgumentPolicy.EnsureValid(command.Arguments, "command.Arguments");
        if (operation is null || _durableCommandExecutor is null || _workspaceFingerprintProvider is null)
            return await _shell.ExecuteAsync(command, cancellationToken);

        var workspaceFingerprint = await _workspaceFingerprintProvider.ComputeAsync(projectPath, cancellationToken);
        var request = new DurableCommandRequest(
            operation,
            command,
            workspaceFingerprint,
            replayClass,
            CommandHandlerVersion);
        return await _durableCommandExecutor.ExecuteAsync(
            request,
            new ShellDurableCommandDispatcher(_shell, command),
            cancellationToken);
    }

    private sealed class ShellDurableCommandDispatcher(
        IShellTool shell,
        ShellCommand command) : IDurableCommandDispatcher
    {
        public Task<CommandResult> DispatchAsync(
            string externalExecutionIdentity,
            CancellationToken cancellationToken) =>
            shell.ExecuteAsync(
                string.IsNullOrEmpty(externalExecutionIdentity)
                    ? command
                    : command with { ExternalExecutionIdentity = externalExecutionIdentity },
                cancellationToken);

        public Task<CommandDispatchReconciliation> ReconcileAsync(
            string externalExecutionIdentity,
            CancellationToken cancellationToken) =>
            shell.ReconcileAsync(command, externalExecutionIdentity, cancellationToken);

        public Task CleanupAsync(
            string externalExecutionIdentity,
            CancellationToken cancellationToken) =>
            shell.CleanupExternalExecutionAsync(command, externalExecutionIdentity, cancellationToken);
    }

    private static string ComputeStablePathHash(string relativePath)
    {
        var comparison = OperatingSystem.IsWindows()
            ? CanonicalPathComparison.OrdinalIgnoreCase
            : CanonicalPathComparison.Ordinal;
        var normalized = CanonicalJsonV1.NormalizeRelativePath(relativePath, comparison);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
    }

    private async Task<CodingAgentQualityConfiguration?> LoadConfigurationAsync(
        string root,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = Path.Combine(root, "codingagent.json");
        try
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // Only initial genuine absence is optional. A later disappearance must fail closed.
                cancellationToken.ThrowIfCancellationRequested();
                return null;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("codingagent.json cannot be a link.");
            if ((attributes & FileAttributes.Directory) != 0)
                throw new IOException("codingagent.json must be a regular file.");

            // Share the captured input-file byte budget and existing no-follow, strict BOM-aware reader.
            var source = await SafeFileAccess.ReadAllTextAsync(root, path, _maxTestProjectBytes, cancellationToken);
            if (source is null) throw new IOException("codingagent.json exceeded the file byte limit.");
            cancellationToken.ThrowIfCancellationRequested();
            var configuration = JsonSerializer.Deserialize<CodingAgentQualityConfiguration>(
                source.Content, new JsonSerializerOptions(JsonSerializerDefaults.Web)
                {
                    // Reject repeated mapped members, including casing/escape aliases, before any dispatch.
                    AllowDuplicateProperties = false
                })
                ?? throw new InvalidOperationException("codingagent.json 不能为空。");
            cancellationToken.ThrowIfCancellationRequested();
            if (configuration.RequiredGates is null)
                throw new InvalidOperationException("codingagent.json requiredGates 不能为 null。");
            foreach (var gate in configuration.RequiredGates)
            {
                if (string.IsNullOrWhiteSpace(gate) || !AllowedRequiredGates.Contains(gate.Trim()))
                    throw new InvalidOperationException("codingagent.json requiredGates 包含不支持的门禁。");
            }
            cancellationToken.ThrowIfCancellationRequested();
            return configuration;
        }
        catch (UnauthorizedAccessException)
        {
            throw new UnauthorizedAccessException("codingagent.json rejected a link or inaccessible path.");
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            throw new IOException("codingagent.json could not be safely read within the file byte limit.");
        }
        catch (JsonException)
        {
            // Do not expose configuration values, private paths, nested parser/OS errors or exception Data.
            throw new InvalidOperationException("codingagent.json 格式无效。");
        }
    }

    private static IReadOnlyList<string> ValidateArguments(
        string root,
        string expectedVerb,
        IReadOnlyList<string> configured)
    {
        if (!CommandArgumentPolicy.TryValidate(configured, out var argumentPolicyError))
            throw new InvalidOperationException($"质量命令参数超过生产安全边界：{argumentPolicyError}");
        if (configured.Count == 0 || !configured[0].Equals(expectedVerb, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"质量命令必须以 dotnet {expectedVerb} 开始。");

        var result = new List<string> { expectedVerb };
        string? pendingOption = null;
        foreach (var raw in configured.Skip(1))
        {
            ValidateRawArgument(raw);
            if (pendingOption is not null)
            {
                ValidateOptionValue(root, pendingOption, raw);
                pendingOption = null;
                result.Add(raw);
                continue;
            }

            if (raw.StartsWith('-'))
            {
                var parts = raw.Split('=', 2);
                var name = parts[0];
                if (!AllowedOptions.Contains(name))
                    throw new InvalidOperationException($"质量命令参数不在白名单：{name}");
                if (parts.Length == 2)
                {
                    if (!ValueOptions.Contains(name) || string.IsNullOrWhiteSpace(parts[1]))
                        throw new InvalidOperationException($"质量命令参数不接受内联值：{name}");
                    ValidateOptionValue(root, name, parts[1]);
                }
                else if (ValueOptions.Contains(name))
                {
                    pendingOption = name;
                }
                result.Add(raw);
                continue;
            }

            ValidateRelativePath(root, raw, "质量命令项目路径");
            result.Add(raw);
        }
        if (pendingOption is not null) throw new InvalidOperationException($"质量命令选项缺少值：{pendingOption}");
        return result;
    }

    private static IReadOnlyList<string> ValidateFormatArguments(
        string root,
        string gate,
        IReadOnlyList<string> configured)
    {
        if (!CommandArgumentPolicy.TryValidate(configured, out var argumentPolicyError))
            throw new InvalidOperationException($"{gate} 门禁参数超过生产安全边界：{argumentPolicyError}");
        if (configured.Count == 0 || !configured[0].Equals("format", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{gate} 门禁必须以 dotnet format 开始。");

        var result = new List<string> { "format" };
        string? pendingOption = null;
        var workspaceSeen = false;
        var subcommandSeen = false;
        var verifyNoChanges = false;
        foreach (var raw in configured.Skip(1))
        {
            ValidateRawArgument(raw);
            if (pendingOption is not null)
            {
                ValidateFormatOptionValue(root, pendingOption, raw);
                pendingOption = null;
                result.Add(raw);
                continue;
            }

            if (raw.StartsWith('-'))
            {
                var parts = raw.Split('=', 2);
                var name = parts[0];
                if (!AllowedFormatOptions.Contains(name))
                    throw new InvalidOperationException($"{gate} 门禁参数不在白名单：{name}");
                if (name.Equals("--verify-no-changes", StringComparison.OrdinalIgnoreCase)) verifyNoChanges = true;
                if (parts.Length == 2)
                {
                    if (!FormatValueOptions.Contains(name) || string.IsNullOrWhiteSpace(parts[1]))
                        throw new InvalidOperationException($"{gate} 门禁参数不接受内联值：{name}");
                    ValidateFormatOptionValue(root, name, parts[1]);
                }
                else if (FormatValueOptions.Contains(name))
                {
                    pendingOption = name;
                }
                result.Add(raw);
                continue;
            }

            if (!subcommandSeen && raw is "whitespace" or "style" or "analyzers")
            {
                subcommandSeen = true;
                result.Add(raw);
                continue;
            }
            if (workspaceSeen) throw new InvalidOperationException($"{gate} 门禁只能指定一个 solution/project 路径。");
            ValidateRelativePath(root, raw, $"{gate} 门禁工作区路径");
            workspaceSeen = true;
            result.Add(raw);
        }

        if (pendingOption is not null) throw new InvalidOperationException($"{gate} 门禁选项缺少值：{pendingOption}");
        if (!verifyNoChanges)
            throw new InvalidOperationException($"{gate} 门禁必须包含 --verify-no-changes，验证阶段不得修改工作区。");
        if (gate == "lint" && !subcommandSeen)
            throw new InvalidOperationException("lint 门禁必须选择 dotnet format analyzers、style 或 whitespace 子命令。");
        return result;
    }

    private static void ValidateOptionValue(string root, string option, string value)
    {
        ValidateRawArgument(value);
        switch (option.ToLowerInvariant())
        {
            case "--results-directory":
                ValidateRelativePath(root, value, option);
                break;
            case "--configuration":
            case "-c":
            case "--framework":
            case "-f":
                if (!Regex.IsMatch(value, "^[A-Za-z0-9_.-]{1,100}$", RegexOptions.CultureInvariant))
                    throw new InvalidOperationException($"质量命令选项值无效：{option}");
                break;
            case "--verbosity":
            case "-v":
                ValidateChoice(option, value, "quiet", "q", "minimal", "m", "normal", "n", "detailed", "d", "diagnostic", "diag");
                break;
            case "--logger":
                if (!Regex.IsMatch(value, "^[A-Za-z0-9_.-]{1,64}$", RegexOptions.CultureInvariant))
                    throw new InvalidOperationException("logger 只允许内置名称，禁止携带输出路径或参数。");
                break;
            case "--collect":
                if (!Regex.IsMatch(value, "^[A-Za-z0-9 ._-]{1,100}$", RegexOptions.CultureInvariant))
                    throw new InvalidOperationException("collect 数据收集器名称无效。");
                break;
            case "--filter":
                if (value.Length > 1024) throw new InvalidOperationException("test filter 过长。");
                break;
        }
    }

    private static void ValidateFormatOptionValue(string root, string option, string value)
    {
        ValidateRawArgument(value);
        switch (option.ToLowerInvariant())
        {
            case "--include":
            case "--exclude":
                ValidateRelativePath(root, value, option);
                break;
            case "--severity":
                ValidateChoice(option, value, "info", "warn", "error");
                break;
            case "--verbosity":
            case "-v":
                ValidateChoice(option, value, "quiet", "q", "minimal", "m", "normal", "n", "detailed", "d", "diagnostic", "diag");
                break;
            case "--diagnostics":
                if (!Regex.IsMatch(value, "^[A-Za-z]{1,12}[0-9]{1,8}(,[A-Za-z]{1,12}[0-9]{1,8})*$", RegexOptions.CultureInvariant))
                    throw new InvalidOperationException("diagnostics 只允许逗号分隔的诊断 ID。");
                break;
        }
    }

    private static void ValidateChoice(string option, string value, params string[] choices)
    {
        if (!choices.Contains(value, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"质量命令选项值无效：{option}={value}");
    }

    private static void ValidateRawArgument(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.ContainsAny(['\r', '\n', '\0']) || raw.StartsWith('@'))
            throw new InvalidOperationException("质量命令包含非法参数。");
    }

    private static void ValidateRelativePath(string root, string value, string description)
    {
        if (Path.IsPathRooted(value)) throw new InvalidOperationException($"{description}必须是相对路径。");
        var fullRoot = Path.GetFullPath(root);
        var full = Path.GetFullPath(Path.Combine(fullRoot, value));
        var relative = Path.GetRelativePath(fullRoot, full);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new InvalidOperationException($"{description}越界。");

        var current = fullRoot;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (string.IsNullOrWhiteSpace(segment) || segment == ".") continue;
            current = Path.Combine(current, segment);
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException($"{description}不能经过符号链接或目录连接点。");
        }
    }

    private static void PopulateTestCounts(CommandResult result)
    {
        // Never retain partially parsed or prepopulated counts as discovery evidence.
        // The existing no-tests gate fails closed when this bounded parser rejects.
        result.TotalTests = result.PassedTests = result.FailedTests = result.SkippedTests = null;
        if (result.StandardOutput is { Length: > AgentOptions.MaximumCommandOutputLength } ||
            result.StandardError is { Length: > AgentOptions.MaximumCommandOutputLength })
            return;

        try
        {
            var text = result.StandardOutput + "\n" + result.StandardError;
            var match = FailedFirstTestSummaryPattern.Match(text);
            if (!match.Success)
                match = TotalFirstTestSummaryPattern.Match(text);
            if (!match.Success ||
                !int.TryParse(match.Groups["total"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var total) ||
                !int.TryParse(match.Groups["passed"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var passed) ||
                !int.TryParse(match.Groups["failed"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var failed) ||
                !int.TryParse(match.Groups["skipped"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var skipped))
                return;

            result.TotalTests = total;
            result.PassedTests = passed;
            result.FailedTests = failed;
            result.SkippedTests = skipped;
        }
        catch (RegexMatchTimeoutException)
        {
            // Do not expose the exception's input or mistake exhausted parsing for success.
        }
    }

    private sealed class CodingAgentQualityConfiguration
    {
        public List<string>? Restore { get; set; }
        public List<string>? Build { get; set; }
        public List<string>? Test { get; set; }
        public List<string>? Format { get; set; }
        public List<string>? Lint { get; set; }
        public List<string> RequiredGates { get; set; } = [];
    }
}

internal static class StringExtensions
{
    public static bool ContainsAny(this string value, IEnumerable<char> characters) => characters.Any(value.Contains);
}



