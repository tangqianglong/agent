using System.Collections.ObjectModel;
using System.Text.Json;
using CodingAgent.Application.Abstractions;

namespace CodingAgent.Application.Configuration;

public sealed class AgentCommandAuthorizationRuleOptions
{
    public string AllowVerbs { get; set; } = string.Empty;
    public string RequireApprovalVerbs { get; set; } = string.Empty;
    public string DenyVerbs { get; set; } = string.Empty;
}

/// <summary>
/// Deterministic, versioned authorization policy applied after the non-overridable command hard
/// policy. Production configuration must explicitly classify every reviewed dotnet/git verb and
/// use a default-deny fallback.
/// </summary>
public sealed class AgentCommandAuthorizationOptions
{
    public const string SectionName = "AgentCommandAuthorization";

    public string DefaultDisposition { get; set; } = nameof(CommandAuthorizationDisposition.Deny);

    public Dictionary<string, AgentCommandAuthorizationRuleOptions> Rules { get; set; } =
        AgentCommandAuthorizationPolicyContract.CreateDefaultRules();
}

public static class AgentCommandAuthorizationPolicyContract
{
    public const int MaximumRules = AgentCommandCapabilityPolicyContract.MaximumCapabilities;
    public const int MaximumVerbsPerRule = AgentCommandCapabilityPolicyContract.MaximumAllowedVerbsPerCapability;
    public const int MaximumTokenCharacters = AgentCommandCapabilityPolicyContract.MaximumTokenCharacters;
    public const string PolicyContractId = "command-authorization-policy/configured-exact-verbs/v1";

    public static Dictionary<string, AgentCommandAuthorizationRuleOptions> CreateDefaultRules() =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["dotnet"] = new AgentCommandAuthorizationRuleOptions
            {
                AllowVerbs = string.Join(',', AgentCommandCapabilityPolicyContract.DotnetAllowedVerbs)
            },
            ["git"] = new AgentCommandAuthorizationRuleOptions
            {
                AllowVerbs = string.Join(',', AgentCommandCapabilityPolicyContract.GitAllowedVerbs)
            }
        };

    public static bool IsValid(AgentCommandAuthorizationOptions? options)
    {
        if (options is null ||
            !TryParseDisposition(options.DefaultDisposition, out _) ||
            options.Rules is null ||
            options.Rules.Count is < 1 or > MaximumRules)
            return false;

        var executables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (executable, rule) in options.Rules)
        {
            if (!IsExecutableToken(executable) || !executables.Add(executable) || rule is null ||
                !TryParseTokens(rule.AllowVerbs, out var allowed) ||
                !TryParseTokens(rule.RequireApprovalVerbs, out var approval) ||
                !TryParseTokens(rule.DenyVerbs, out var denied) ||
                allowed.Count + approval.Count + denied.Count == 0)
                return false;

            var classified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (allowed.Any(verb => !classified.Add(verb)) ||
                approval.Any(verb => !classified.Add(verb)) ||
                denied.Any(verb => !classified.Add(verb)))
                return false;
        }

        return true;
    }

    public static bool IsProductionWorkerPolicy(AgentCommandAuthorizationOptions? options)
    {
        if (!IsValid(options) ||
            !TryParseDisposition(options!.DefaultDisposition, out var fallback) ||
            fallback != CommandAuthorizationDisposition.Deny ||
            !HasExactSet(options.Rules.Keys, ["dotnet", "git"]) ||
            !options.Rules.TryGetValue("dotnet", out var dotnet) ||
            !options.Rules.TryGetValue("git", out var git))
            return false;

        return HasExactClassification(dotnet, AgentCommandCapabilityPolicyContract.DotnetAllowedVerbs) &&
               HasExactClassification(git, AgentCommandCapabilityPolicyContract.GitAllowedVerbs);
    }

    public static CommandAuthorizationDisposition ParseDisposition(string value)
    {
        if (!TryParseDisposition(value, out var disposition))
            throw new InvalidOperationException("Command authorization disposition is invalid.");
        return disposition;
    }

    public static IReadOnlyList<string> ParseTokens(string? value)
    {
        if (!TryParseTokens(value, out var tokens))
            throw new InvalidOperationException("Command authorization verb list is invalid.");
        return tokens;
    }

    private static bool HasExactClassification(
        AgentCommandAuthorizationRuleOptions rule,
        IEnumerable<string> expected)
    {
        var classified = ParseTokens(rule.AllowVerbs)
            .Concat(ParseTokens(rule.RequireApprovalVerbs))
            .Concat(ParseTokens(rule.DenyVerbs));
        return HasExactSet(classified, expected);
    }

    private static bool TryParseDisposition(
        string? value,
        out CommandAuthorizationDisposition disposition) =>
        Enum.TryParse(value, ignoreCase: true, out disposition) && Enum.IsDefined(disposition);

    private static bool TryParseTokens(string? value, out IReadOnlyList<string> tokens)
    {
        var parsed = string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parsed.Length > MaximumVerbsPerRule)
        {
            tokens = [];
            return false;
        }

        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in parsed)
        {
            if (!IsPolicyToken(token) || !unique.Add(token))
            {
                tokens = [];
                return false;
            }
        }

        tokens = parsed;
        return true;
    }

    private static bool IsExecutableToken(string value)
    {
        if (!IsPolicyToken(value))
            return false;
        return value.All(character =>
            character is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-');
    }

    private static bool IsPolicyToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumTokenCharacters)
            return false;
        return value.All(character =>
            character is >= '!' and <= '~' && character is not ('/' or '\\'));
    }

    private static bool HasExactSet(IEnumerable<string> actual, IEnumerable<string> expected) =>
        actual.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(expected);
}

/// <summary>
/// Immutable exact-verb policy with deny &gt; require-approval &gt; allow classification. Invalid
/// configuration is rejected by the constructor, and the complete canonical policy receives one
/// stable SHA-256 identity that is frozen into durable command approval bindings.
/// </summary>
public sealed class ConfiguredCommandAuthorizationPolicy : ICommandAuthorizationPolicy
{
    public const string AllowReasonCode = "command-authorization-rule-allow";
    public const string DenyReasonCode = "command-authorization-rule-deny";
    public const string RequireApprovalReasonCode = "command-authorization-rule-require-approval";
    public const string FallbackAllowReasonCode = "command-authorization-fallback-allow";
    public const string FallbackDenyReasonCode = "command-authorization-fallback-deny";
    public const string FallbackRequireApprovalReasonCode = "command-authorization-fallback-require-approval";

    private static readonly JsonSerializerOptions CanonicalJsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IReadOnlyDictionary<string, EffectiveRule> rules;
    private readonly CommandAuthorizationDisposition fallback;

    public ConfiguredCommandAuthorizationPolicy(AgentCommandAuthorizationOptions options)
    {
        if (!AgentCommandAuthorizationPolicyContract.IsValid(options))
            throw new ArgumentException("Command authorization policy is invalid.", nameof(options));

        fallback = AgentCommandAuthorizationPolicyContract.ParseDisposition(options.DefaultDisposition);
        var effectiveRules = options.Rules
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                pair => pair.Key.ToLowerInvariant(),
                pair => new EffectiveRule(
                    ToCanonicalSet(pair.Value.AllowVerbs),
                    ToCanonicalSet(pair.Value.RequireApprovalVerbs),
                    ToCanonicalSet(pair.Value.DenyVerbs)),
                StringComparer.OrdinalIgnoreCase);
        rules = new ReadOnlyDictionary<string, EffectiveRule>(effectiveRules);

        var descriptor = new EffectivePolicyDescriptor(
            AgentCommandAuthorizationPolicyContract.PolicyContractId,
            CommandAuthorizationPolicyContract.CurrentSchemaVersion,
            fallback.ToString().ToLowerInvariant(),
            effectiveRules.Select(pair => new EffectiveRuleDescriptor(
                pair.Key,
                pair.Value.Allow.Order(StringComparer.Ordinal).ToArray(),
                pair.Value.RequireApproval.Order(StringComparer.Ordinal).ToArray(),
                pair.Value.Deny.Order(StringComparer.Ordinal).ToArray())).ToArray());
        var canonicalIdentity = JsonSerializer.Serialize(descriptor, CanonicalJsonOptions);
        PolicySha256 = CommandPolicyEvaluationContract.ComputeStablePolicySha256(canonicalIdentity);
    }

    public string PolicySha256 { get; }

    public CommandAuthorizationEvaluation Evaluate(ShellCommand normalizedCommand)
    {
        ArgumentNullException.ThrowIfNull(normalizedCommand);

        var executable = normalizedCommand.FileName?.ToLowerInvariant() ?? string.Empty;
        var verb = normalizedCommand.Arguments is { Count: > 0 }
            ? normalizedCommand.Arguments[0].ToLowerInvariant()
            : string.Empty;

        if (rules.TryGetValue(executable, out var rule))
        {
            if (rule.Deny.Contains(verb))
                return Create(CommandAuthorizationDisposition.Deny, DenyReasonCode);
            if (rule.RequireApproval.Contains(verb))
                return Create(CommandAuthorizationDisposition.RequireApproval, RequireApprovalReasonCode);
            if (rule.Allow.Contains(verb))
                return Create(CommandAuthorizationDisposition.Allow, AllowReasonCode);
        }

        return Create(fallback, fallback switch
        {
            CommandAuthorizationDisposition.Allow => FallbackAllowReasonCode,
            CommandAuthorizationDisposition.Deny => FallbackDenyReasonCode,
            CommandAuthorizationDisposition.RequireApproval => FallbackRequireApprovalReasonCode,
            _ => throw new InvalidOperationException("Unsupported command authorization fallback.")
        });
    }

    private CommandAuthorizationEvaluation Create(
        CommandAuthorizationDisposition disposition,
        string reasonCode) =>
        new(
            disposition,
            CommandAuthorizationPolicyContract.CurrentSchemaVersion,
            reasonCode,
            PolicySha256);

    private static IReadOnlySet<string> ToCanonicalSet(string? value) =>
        AgentCommandAuthorizationPolicyContract.ParseTokens(value)
            .Select(token => token.ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);

    private sealed record EffectiveRule(
        IReadOnlySet<string> Allow,
        IReadOnlySet<string> RequireApproval,
        IReadOnlySet<string> Deny);

    private sealed record EffectivePolicyDescriptor(
        string ContractId,
        short SchemaVersion,
        string DefaultDisposition,
        IReadOnlyList<EffectiveRuleDescriptor> Rules);

    private sealed record EffectiveRuleDescriptor(
        string Executable,
        IReadOnlyList<string> Allow,
        IReadOnlyList<string> RequireApproval,
        IReadOnlyList<string> Deny);
}
