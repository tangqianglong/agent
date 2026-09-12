using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.Infrastructure.Tools;

/// <summary>
/// Canonical fail-closed evaluator for every command guard that must run before execute,
/// reconciliation, or external-execution cleanup reaches a backend.
/// </summary>
public sealed class CommandHardPolicyEvaluator : ICommandHardPolicyEvaluator
{
    private const string EffectivePolicyContractId = "command-hard-policy/effective/v1";
    private const string ArgumentPolicyContractId = "command-argument-policy/v2";
    private const string PathPolicyContractId = "safe-workspace-path-policy/v1";

    private readonly HashSet<string> _allowedExecutables;
    private readonly IReadOnlyDictionary<string, AgentCommandCapabilityOptions> _capabilities;
    private readonly string[] _allowedWorkspaceRoots;
    private readonly ICommandExecutionBackend _backend;
    private readonly IProjectPathValidator _pathValidator;
    private readonly string _policySha256;

    public CommandHardPolicyEvaluator(
        AgentSecurityOptions security,
        ICommandExecutionBackend backend,
        IProjectPathValidator pathValidator)
    {
        ArgumentNullException.ThrowIfNull(security);
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(pathValidator);
        if (!AgentCommandCapabilityPolicyContract.IsValid(security))
            throw new InvalidOperationException("AgentSecurity command capability policy is invalid.");

        _allowedExecutables = security.AllowedExecutables.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _capabilities = security.CommandCapabilities.ToDictionary(
            pair => pair.Key,
            pair => new AgentCommandCapabilityOptions
            {
                AllowedVerbs = pair.Value.AllowedVerbs,
                RequireIsolation = pair.Value.RequireIsolation,
                RequireWorkspaceContainment = pair.Value.RequireWorkspaceContainment,
                EnvironmentPolicy = pair.Value.EnvironmentPolicy,
                DeniedArgumentPrefixes = pair.Value.DeniedArgumentPrefixes
            },
            StringComparer.OrdinalIgnoreCase);
        _allowedWorkspaceRoots = security.AllowedWorkspaceRoots
            .Select(Path.GetFullPath)
            .Distinct(OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal)
            .ToArray();
        _backend = backend;
        _pathValidator = pathValidator;
        _policySha256 = ComputeEffectivePolicySha256();
    }

    public CommandHardPolicyEvaluation Evaluate(ShellCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var rawFileName = command.FileName?.Trim() ?? string.Empty;
        var executable = Path.GetFileNameWithoutExtension(rawFileName).ToLowerInvariant();
        if (!TrySnapshotArguments(command.Arguments, out var arguments, out var argumentPolicyError))
        {
            return Deny(
                CommandHardPolicyReasonCodes.ArgumentsInvalid,
                argumentPolicyError);
        }

        // Read-only interfaces do not confer ownership. Validate and dispatch the same detached
        // values, even when a policy callback or a later backend admission awaits caller mutation.
        // Capture environment before callbacks but preserve the existing denial precedence below.
        var environmentSnapshotValid = TrySnapshotEnvironment(command.EnvironmentVariables, out var environment);
        command = command with { Arguments = arguments, EnvironmentVariables = environment };

        if (HasForbiddenArgumentCharacters(command.Arguments))
        {
            return Deny(
                CommandHardPolicyReasonCodes.ArgumentsContainControlCharacters,
                "Command arguments contain forbidden control characters.");
        }

        AgentCommandCapabilityOptions? capability = null;
        if (rawFileName.Length == 0 || Path.IsPathRooted(rawFileName) ||
            rawFileName.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, '\\', '/']) >= 0 ||
            !IsSupportedExecutableName(rawFileName, executable))
        {
            return Deny(
                CommandHardPolicyReasonCodes.ExecutableNameRejected,
                "只允许使用不含路径的受信任命令名。");
        }

        if (!_allowedExecutables.Contains(executable) ||
            !_capabilities.TryGetValue(executable, out capability) ||
            !IsVerbAllowed(capability, command.Arguments))
        {
            return Deny(
                CommandHardPolicyReasonCodes.CapabilityRejected,
                "命令未获得声明式 capability 授权。");
        }

        if (capability.RequireIsolation && !_backend.IsIsolated(executable))
        {
            return Deny(
                CommandHardPolicyReasonCodes.IsolationRequired,
                "命令 capability 要求隔离执行，但当前后端不提供该隔离边界。");
        }

        if (HasDeniedArgument(capability, command.Arguments))
        {
            return Deny(
                CommandHardPolicyReasonCodes.ArgumentRejected,
                "命令参数被声明式 capability 拒绝。");
        }

        if (!environmentSnapshotValid || !HasValidEnvironment(
                command.EnvironmentVariables,
                command.ClearInheritedEnvironment,
                capability.EnvironmentPolicy))
        {
            return Deny(
                CommandHardPolicyReasonCodes.EnvironmentRejected,
                "环境变量或继承模式不符合命令 capability。");
        }

        try
        {
            var workingDirectory = capability.RequireWorkspaceContainment
                ? _pathValidator.ValidateAndNormalize(command.WorkingDirectory)
                : SafePathGuard.ValidateExistingDirectory(command.WorkingDirectory);
            if (!TryValidateArgumentPaths(command.Arguments, workingDirectory))
            {
                return Deny(
                    CommandHardPolicyReasonCodes.ArgumentPathRejected,
                    "命令参数包含越出允许工作区或经过链接跳转的路径。");
            }

            return new CommandHardPolicyEvaluation(
                CommandHardPolicyDisposition.Pass,
                command with { FileName = executable, WorkingDirectory = workingDirectory },
                CommandHardPolicyContract.CurrentSchemaVersion,
                CommandHardPolicyReasonCodes.Passed,
                null,
                _policySha256);
        }
        catch (Exception exception) when (exception is
                   ArgumentException or
                   UnauthorizedAccessException or
                   IOException or
                   NotSupportedException)
        {
            return Deny(
                CommandHardPolicyReasonCodes.WorkingDirectoryRejected,
                "命令工作目录不在允许工作区中或无法安全验证。");
        }
    }

    private static bool TrySnapshotArguments(
        IReadOnlyList<string>? source,
        out IReadOnlyList<string> arguments,
        out string error)
    {
        arguments = Array.Empty<string>();
        error = "Command arguments could not be safely captured.";
        if (source is null)
        {
            error = "Command arguments are required.";
            return false;
        }

        try
        {
            var count = source.Count;
            if (count < 0)
                return false;
            if (count > CommandArgumentPolicy.MaximumArgumentCount)
            {
                error = $"Command argument count exceeds the production maximum of {CommandArgumentPolicy.MaximumArgumentCount}.";
                return false;
            }

            var snapshot = new string[count];
            for (var index = 0; index < count; index++)
                snapshot[index] = source[index];
            if (!CommandArgumentPolicy.TryValidate(snapshot, out error))
                return false;

            arguments = Array.AsReadOnly(snapshot);
            return true;
        }
        catch (Exception exception) when (exception is
                   ArgumentException or
                   InvalidOperationException or
                   IndexOutOfRangeException or
                   NotSupportedException)
        {
            return false;
        }
    }

    private static bool TrySnapshotEnvironment(
        IReadOnlyDictionary<string, string?>? source,
        out IReadOnlyDictionary<string, string?>? environment)
    {
        environment = null;
        if (source is null)
            return true;

        try
        {
            var count = source.Count;
            if (count is < 0 or > CommandExecutionEnvironmentFingerprintLimits.MaximumEnvironmentVariables)
                return false;

            var snapshot = new Dictionary<string, string?>(count, StringComparer.Ordinal);
            using var enumerator = source.GetEnumerator();
            if (enumerator is null)
                return false;
            while (enumerator.MoveNext())
            {
                // A hostile or concurrently modified collection may disagree with Count. Inspect
                // at most the bounded declared number of entries and one end-of-sequence check.
                if (snapshot.Count >= count)
                    return false;
                var pair = enumerator.Current;
                if (pair.Key is null ||
                    pair.Key.Length > CommandExecutionEnvironmentFingerprintLimits.MaximumEnvironmentNameCharacters ||
                    pair.Value?.Length > CommandExecutionEnvironmentFingerprintLimits.MaximumEnvironmentValueCharacters ||
                    !snapshot.TryAdd(pair.Key, pair.Value))
                {
                    return false;
                }
            }

            if (snapshot.Count != count)
                return false;
            environment = new ReadOnlyDictionary<string, string?>(snapshot);
            return true;
        }
        catch (Exception exception) when (exception is
                   ArgumentException or
                   InvalidOperationException or
                   IndexOutOfRangeException or
                   NotSupportedException)
        {
            return false;
        }
    }

    private CommandHardPolicyEvaluation Deny(string reasonCode, string safeRejectionMessage) =>
        new(
            CommandHardPolicyDisposition.Deny,
            null,
            CommandHardPolicyContract.CurrentSchemaVersion,
            reasonCode,
            safeRejectionMessage,
            _policySha256);

    private string ComputeEffectivePolicySha256()
    {
        var allowedExecutables = _allowedExecutables
            .Select(executable => executable.ToLowerInvariant())
            .OrderBy(executable => executable, StringComparer.Ordinal)
            .ToArray();
        var capabilities = _capabilities
            .Select(pair => new EffectiveCapabilityDescriptor(
                pair.Key.ToLowerInvariant(),
                AgentCommandCapabilityPolicyContract.ParseTokens(pair.Value.AllowedVerbs)
                    .Select(token => token.ToLowerInvariant())
                    .OrderBy(token => token, StringComparer.Ordinal)
                    .ToArray(),
                pair.Value.RequireIsolation,
                pair.Value.RequireWorkspaceContainment,
                pair.Value.EnvironmentPolicy,
                AgentCommandCapabilityPolicyContract.ParseTokens(pair.Value.DeniedArgumentPrefixes)
                    .Select(token => token.ToLowerInvariant())
                    .OrderBy(token => token, StringComparer.Ordinal)
                    .ToArray(),
                _backend.IsIsolated(pair.Key)))
            .OrderBy(capability => capability.Executable, StringComparer.Ordinal)
            .ToArray();
        var rootHashes = _allowedWorkspaceRoots
            .Select(NormalizePolicyPath)
            .Select(ComputeSha256)
            .OrderBy(hash => hash, StringComparer.Ordinal)
            .ToArray();
        var descriptor = new EffectiveHardPolicyDescriptor(
            EffectivePolicyContractId,
            CommandHardPolicyContract.CurrentSchemaVersion,
            allowedExecutables,
            capabilities,
            rootHashes,
            _backend.Name.Trim().ToLowerInvariant(),
            ArgumentPolicyContractId,
            PathPolicyContractId);

        return Convert.ToHexString(SHA256.HashData(CanonicalJsonV1.SerializeToUtf8Bytes(descriptor)))
            .ToLowerInvariant();
    }

    private static string NormalizePolicyPath(string path)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))
            .Replace('\\', '/')
            .Normalize(NormalizationForm.FormC);
        return OperatingSystem.IsWindows() ? normalized.ToLowerInvariant() : normalized;
    }

    private static string ComputeSha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool IsSupportedExecutableName(string rawFileName, string executable)
    {
        if (string.IsNullOrWhiteSpace(executable))
            return false;
        var extension = Path.GetExtension(rawFileName);
        return extension.Length == 0 || extension.Equals(".exe", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsVerbAllowed(
        AgentCommandCapabilityOptions capability,
        IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0)
            return false;
        return AgentCommandCapabilityPolicyContract.ParseTokens(capability.AllowedVerbs)
            .Contains(arguments[0], StringComparer.OrdinalIgnoreCase);
    }

    private static bool HasDeniedArgument(
        AgentCommandCapabilityOptions capability,
        IReadOnlyList<string> arguments)
    {
        for (var index = 1; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            foreach (var prefix in AgentCommandCapabilityPolicyContract.ParseTokens(capability.DeniedArgumentPrefixes))
            {
                if (argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    private static bool HasForbiddenArgumentCharacters(IReadOnlyList<string> arguments) =>
        arguments.Any(argument => argument.IndexOfAny(['\0', '\r', '\n']) >= 0);

    private static bool HasValidEnvironment(
        IReadOnlyDictionary<string, string?>? environment,
        bool clearInheritedEnvironment,
        string environmentPolicy) =>
        environmentPolicy switch
        {
            AgentCommandEnvironmentPolicyIds.None =>
                !clearInheritedEnvironment && (environment is null || environment.Count == 0),
            AgentCommandEnvironmentPolicyIds.GitHardenedV1 =>
                clearInheritedEnvironment && GitCommandEnvironmentPolicy.IsAuthorized(environment),
            _ => false
        };

    private bool TryValidateArgumentPaths(IReadOnlyList<string> arguments, string workingDirectory)
    {
        for (var index = 1; index < arguments.Count; index++)
        {
            if (!TryGetPathCandidate(arguments[index], out var candidate))
                continue;

            string target;
            try
            {
                target = Path.GetFullPath(
                    Path.IsPathRooted(candidate)
                        ? candidate
                        : Path.Combine(workingDirectory, candidate));
            }
            catch (Exception exception) when (exception is
                       ArgumentException or
                       NotSupportedException or
                       PathTooLongException)
            {
                return false;
            }

            var allowedRoot = _allowedWorkspaceRoots.FirstOrDefault(root =>
                SafePathGuard.IsContained(target, root));
            if (allowedRoot is null)
                return false;

            try
            {
                var validatedRoot = SafePathGuard.ValidateExistingDirectory(allowedRoot);
                SafePathGuard.EnsureContainedPath(validatedRoot, target, targetMustExist: false);
            }
            catch (Exception exception) when (exception is
                       ArgumentException or
                       UnauthorizedAccessException or
                       IOException or
                       NotSupportedException)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryGetPathCandidate(string argument, out string candidate)
    {
        candidate = argument;
        if (candidate.Length == 0 || candidate == "--" || candidate.StartsWith(":(", StringComparison.Ordinal))
            return false;

        if (candidate[0] == '-')
        {
            var separator = candidate.IndexOf('=');
            if (separator < 0 || separator == candidate.Length - 1)
                return false;
            candidate = candidate[(separator + 1)..];
        }

        if (candidate.StartsWith(":(", StringComparison.Ordinal) ||
            candidate.Contains("://", StringComparison.Ordinal) &&
            Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && uri.Scheme.Length > 1)
        {
            return false;
        }

        return Path.IsPathRooted(candidate) ||
               candidate.StartsWith($".{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
               candidate.StartsWith($".{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal) ||
               candidate.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, '\\', '/']) >= 0;
    }

    private sealed record EffectiveHardPolicyDescriptor(
        string ContractId,
        short SchemaVersion,
        IReadOnlyList<string> AllowedExecutables,
        IReadOnlyList<EffectiveCapabilityDescriptor> Capabilities,
        IReadOnlyList<string> AllowedWorkspaceRootSha256,
        string Backend,
        string ArgumentPolicyContractId,
        string PathPolicyContractId);

    private sealed record EffectiveCapabilityDescriptor(
        string Executable,
        IReadOnlyList<string> AllowedVerbs,
        bool RequireIsolation,
        bool RequireWorkspaceContainment,
        string EnvironmentPolicy,
        IReadOnlyList<string> DeniedArgumentPrefixes,
        bool BackendIsolated);
}
