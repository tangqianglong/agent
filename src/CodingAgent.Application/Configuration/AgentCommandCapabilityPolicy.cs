namespace CodingAgent.Application.Configuration;

/// <summary>
/// Declarative executable capability. The executable key lives in
/// <see cref="AgentSecurityOptions.CommandCapabilities"/>; every command must also pass the
/// coarse <see cref="AgentSecurityOptions.AllowedExecutables"/> kill switch.
/// </summary>
public sealed class AgentCommandCapabilityOptions
{
    public string AllowedVerbs { get; set; } = string.Empty;
    public bool RequireIsolation { get; set; }
    public bool RequireWorkspaceContainment { get; set; } = true;
    public string EnvironmentPolicy { get; set; } = AgentCommandEnvironmentPolicyIds.None;
    public string DeniedArgumentPrefixes { get; set; } = string.Empty;
}

/// <summary>Reviewed command-environment profiles selectable by declarative capability policy.</summary>
public static class AgentCommandEnvironmentPolicyIds
{
    public const string None = "none";
    public const string GitHardenedV1 = "git-hardened/v1";

    public static bool IsSupported(string? value) =>
        value is None or GitHardenedV1;
}

/// <summary>
/// Canonical command-capability schema and the stricter Production Worker profile.
/// Keeping this contract in the application layer lets startup validation reject policy drift
/// before any executable backend or model request is created.
/// </summary>
public static class AgentCommandCapabilityPolicyContract
{
    public const int MaximumCapabilities = 16;
    public const int MaximumAllowedVerbsPerCapability = 64;
    public const int MaximumDeniedPrefixesPerCapability = 64;
    public const int MaximumTokenCharacters = 128;
    public const int MaximumWorkspaceRoots = 32;

    public static readonly IReadOnlyList<string> DotnetAllowedVerbs =
        ["restore", "build", "test", "format", "--info", "--version"];

    public static readonly IReadOnlyList<string> GitAllowedVerbs =
    [
        "status", "diff", "rev-parse", "symbolic-ref", "log", "check-attr", "grep",
        "ls-tree", "read-tree", "write-tree", "commit-tree", "update-ref", "show-ref",
        "add", "commit", "worktree", "branch", "cherry-pick"
    ];

    public static readonly IReadOnlyList<string> DotnetDeniedArgumentPrefixes =
        ["--interactive", "--source", "--configfile", "--packages"];

    public static readonly IReadOnlyList<string> GitDeniedArgumentPrefixes =
    [
        "--no-index", "--ext-diff", "--textconv", "--open-files-in-pager", "--upload-pack",
        "--receive-pack", "--strategy", "--strategy-option", "--gpg-sign", "--show-signature",
        "--exec", "--git-dir", "--work-tree", "--namespace", "--config-env", "-S"
    ];

    public static Dictionary<string, AgentCommandCapabilityOptions> CreateDefaultCapabilities() =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["dotnet"] = new AgentCommandCapabilityOptions
            {
                AllowedVerbs = string.Join(',', DotnetAllowedVerbs),
                RequireIsolation = false,
                RequireWorkspaceContainment = true,
                EnvironmentPolicy = AgentCommandEnvironmentPolicyIds.None,
                DeniedArgumentPrefixes = string.Join(',', DotnetDeniedArgumentPrefixes)
            },
            ["git"] = new AgentCommandCapabilityOptions
            {
                AllowedVerbs = string.Join(',', GitAllowedVerbs),
                RequireIsolation = false,
                RequireWorkspaceContainment = true,
                EnvironmentPolicy = AgentCommandEnvironmentPolicyIds.GitHardenedV1,
                DeniedArgumentPrefixes = string.Join(',', GitDeniedArgumentPrefixes)
            }
        };

    public static bool IsValid(AgentSecurityOptions? options)
    {
        if (options is null ||
            options.AllowedWorkspaceRoots is null ||
            options.AllowedExecutables is null ||
            options.CommandCapabilities is null ||
            options.AllowedWorkspaceRoots.Count > MaximumWorkspaceRoots ||
            options.CommandCapabilities.Count is < 1 or > MaximumCapabilities)
            return false;

        if (!HasDistinctValidTokens(options.AllowedExecutables, MaximumCapabilities) ||
            options.AllowedWorkspaceRoots.Any(root =>
                string.IsNullOrWhiteSpace(root) || HasControlCharacter(root)))
            return false;

        var allowedExecutables = options.AllowedExecutables.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (allowedExecutables.Any(executable => !options.CommandCapabilities.ContainsKey(executable)))
            return false;

        foreach (var (executable, capability) in options.CommandCapabilities)
        {
            if (!IsExecutableToken(executable) ||
                capability is null ||
                !AgentCommandEnvironmentPolicyIds.IsSupported(capability.EnvironmentPolicy) ||
                capability.EnvironmentPolicy == AgentCommandEnvironmentPolicyIds.GitHardenedV1 &&
                !executable.Equals("git", StringComparison.OrdinalIgnoreCase) ||
                !TryParseTokens(
                    capability.AllowedVerbs,
                    MaximumAllowedVerbsPerCapability,
                    out _) ||
                !TryParseTokens(
                    capability.DeniedArgumentPrefixes,
                    MaximumDeniedPrefixesPerCapability,
                    out _))
                return false;
        }

        return true;
    }

    public static bool IsProductionWorkerPolicy(AgentSecurityOptions? options)
    {
        if (!IsValid(options) || options!.AllowedWorkspaceRoots.Count == 0)
            return false;

        if (!HasExactSet(options.AllowedExecutables, ["dotnet", "git"]) ||
            !HasExactSet(options.CommandCapabilities.Keys, ["dotnet", "git"]) ||
            !options.CommandCapabilities.TryGetValue("dotnet", out var dotnet) ||
            !options.CommandCapabilities.TryGetValue("git", out var git))
            return false;

        return dotnet.RequireIsolation &&
               dotnet.RequireWorkspaceContainment &&
               dotnet.EnvironmentPolicy == AgentCommandEnvironmentPolicyIds.None &&
               HasExactSet(ParseTokens(dotnet.AllowedVerbs), DotnetAllowedVerbs) &&
               ContainsRequiredSet(ParseTokens(dotnet.DeniedArgumentPrefixes), DotnetDeniedArgumentPrefixes) &&
               !git.RequireIsolation &&
               git.RequireWorkspaceContainment &&
               git.EnvironmentPolicy == AgentCommandEnvironmentPolicyIds.GitHardenedV1 &&
               HasExactSet(ParseTokens(git.AllowedVerbs), GitAllowedVerbs) &&
               ContainsRequiredSet(ParseTokens(git.DeniedArgumentPrefixes), GitDeniedArgumentPrefixes);
    }

    public static IReadOnlyList<string> ParseTokens(string value)
    {
        if (!TryParseTokens(value, int.MaxValue, out var tokens))
            throw new InvalidOperationException("Command capability token list is invalid.");
        return tokens;
    }

    private static bool TryParseTokens(string? value, int maximumCount, out string[] tokens)
    {
        tokens = string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length is < 1 || tokens.Length > maximumCount)
            return false;

        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in tokens)
        {
            if (!IsPolicyToken(token) || !unique.Add(token))
                return false;
        }

        return true;
    }

    private static bool HasDistinctValidTokens(IReadOnlyCollection<string>? values, int maximumCount)
    {
        if (values is null || values.Count < 1 || values.Count > maximumCount)
            return false;

        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values)
        {
            if (!IsPolicyToken(value) || !unique.Add(value))
                return false;
        }

        return true;
    }

    private static bool IsExecutableToken(string value)
    {
        if (!IsPolicyToken(value))
            return false;
        foreach (var character in value)
        {
            if (character is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-'))
                return false;
        }
        return true;
    }

    private static bool IsPolicyToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumTokenCharacters)
            return false;
        foreach (var character in value)
        {
            if (character < '!' || character > '~' || character is '/' or '\\')
                return false;
        }
        return true;
    }

    private static bool HasControlCharacter(string value) =>
        value.Any(character => character is '\0' or '\r' or '\n');

    private static bool HasExactSet(IEnumerable<string> actual, IEnumerable<string> expected) =>
        actual.ToHashSet(StringComparer.OrdinalIgnoreCase)
            .SetEquals(expected);

    private static bool ContainsRequiredSet(IEnumerable<string> actual, IEnumerable<string> required)
    {
        var values = actual.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return required.All(values.Contains);
    }
}

