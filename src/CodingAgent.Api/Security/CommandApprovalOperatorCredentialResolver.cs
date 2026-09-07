using System.Net;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Api.Configuration;
using Microsoft.Net.Http.Headers;

namespace CodingAgent.Api.Security;

internal readonly record struct CommandApprovalOperatorCredentialResolution(
    ApiKeyCredentialResolutionStatus Status,
    string? CredentialIdSha256,
    string? ActorSha256,
    string? AuthorizationSha256,
    CommandApprovalOperatorRole? Role,
    string? ProjectScopeSha256,
    string? AuthenticatedPartitionKey,
    DateTimeOffset? NotBeforeUtc,
    DateTimeOffset? EffectiveEndUtc)
{
    public bool IsAuthenticated => Status == ApiKeyCredentialResolutionStatus.Authenticated;
    public bool CanRead => IsAuthenticated && Role is CommandApprovalOperatorRole.Reader or
        CommandApprovalOperatorRole.Denier or CommandApprovalOperatorRole.Approver;
    public bool CanGrant => IsAuthenticated && Role == CommandApprovalOperatorRole.Approver;
    public bool CanDeny => IsAuthenticated && Role is CommandApprovalOperatorRole.Denier or
        CommandApprovalOperatorRole.Approver;

    public bool IsActive(DateTimeOffset now) =>
        IsAuthenticated &&
        NotBeforeUtc is { } notBeforeUtc &&
        EffectiveEndUtc is { } effectiveEndUtc &&
        notBeforeUtc <= now &&
        effectiveEndUtc > now;
}

internal readonly record struct CommandApprovalOperatorCredentialCoverage(
    bool Enabled,
    int ProjectScopeCount,
    int ActiveCredentialCount,
    int RevokedCredentialCount,
    int ScheduledRevocationCount,
    TimeSpan MinimumApproverCoverage,
    TimeSpan RequiredCoverage,
    bool CentralRevocationEnabled,
    DateTimeOffset? CentralRevocationObservedAtUtc,
    long? CentralRevocationHighWatermark,
    int CentrallyRevokedCredentialCount)
{
    public bool HasRequiredCoverage =>
        Enabled && ProjectScopeCount > 0 && MinimumApproverCoverage >= RequiredCoverage;
}

/// <summary>
/// Freezes the isolated scoped operator credential set, exposes only SHA-256 identities, and optionally
/// fails every authenticated request closed against the central SQL revocation ledger.
/// </summary>
public sealed class CommandApprovalOperatorCredentialResolver
{
    private const string AuthorizationContract = "command-approval-operator-authorization/v1";
    private readonly object _requestCacheKey = new();
    private readonly object _dynamicRequestCacheKey = new();
    private readonly bool _enabled;
    private readonly string _apiKeyHeaderName;
    private readonly CommandApprovalOperatorCredentialRevocationMode _revocationMode;
    private readonly ConfiguredCredential[] _configuredCredentials;
    private readonly string[] _configuredCredentialIds;
    private readonly HashSet<string> _configuredCredentialIdSet;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _requiredCoverage;
    private readonly ICommandApprovalOperatorCredentialRevocationSource _revocationSource;

    public CommandApprovalOperatorCredentialResolver(AgentCommandApprovalOperatorOptions options)
        : this(options, TimeProvider.System)
    {
    }

    public CommandApprovalOperatorCredentialResolver(
        AgentCommandApprovalOperatorOptions options,
        TimeProvider timeProvider)
        : this(
            options,
            timeProvider,
            options.CredentialRevocationMode ==
                CommandApprovalOperatorCredentialRevocationMode.ConfigurationOnly
                ? new ConfigurationOnlyCommandApprovalOperatorCredentialRevocationSource(timeProvider)
                : throw new InvalidOperationException(
                    "SqlServer credential revocation mode requires an explicit central revocation source."))
    {
    }

    public CommandApprovalOperatorCredentialResolver(
        AgentCommandApprovalOperatorOptions options,
        TimeProvider timeProvider,
        ICommandApprovalOperatorCredentialRevocationSource revocationSource)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(revocationSource);

        _timeProvider = timeProvider;
        _revocationSource = revocationSource;
        _requiredCoverage = TimeSpan.FromSeconds(options.CredentialExpiryWarningSeconds);
        _enabled = options.Enabled;
        _revocationMode = options.CredentialRevocationMode;
        _apiKeyHeaderName = options.ApiKeyHeaderName ?? string.Empty;
        if (!Enum.IsDefined(_revocationMode))
        {
            throw new InvalidOperationException(
                "AgentCommandApprovalOperator:CredentialRevocationMode is invalid.");
        }

        if (_enabled &&
            (string.IsNullOrWhiteSpace(_apiKeyHeaderName) ||
             _apiKeyHeaderName.Equals(HeaderNames.Authorization, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                "AgentCommandApprovalOperator:ApiKeyHeaderName must be a non-Authorization HTTP header name.");
        }

        if (_enabled && !options.HasValidScopedCredentials())
        {
            throw new InvalidOperationException(
                "Enabled command-approval operator credentials must have a bounded number of unique canonical credential IDs, unique strong keys, " +
                "explicit actor/role/scope bindings, bounded UTC validity windows, and canonical optional revocation times; " +
                "legacy ApiKey/ApiKeys settings are not accepted.");
        }

        _configuredCredentials = _enabled
            ? options.Credentials.Select(CreateConfiguredCredential).ToArray()
            : [];
        _configuredCredentialIds = _configuredCredentials
            .Select(credential => credential.CredentialIdSha256)
            .Order(StringComparer.Ordinal)
            .ToArray();
        _configuredCredentialIdSet = _configuredCredentialIds.ToHashSet(StringComparer.Ordinal);

        if (_enabled && !GetCredentialCoverage(_timeProvider.GetUtcNow(), null).HasRequiredCoverage)
        {
            throw new InvalidOperationException(
                "Enabled command-approval operator credentials must provide continuous active Approver coverage " +
                "for every configured project scope through the expiry-warning horizon.");
        }
    }

    internal bool Enabled => _enabled;
    internal string ApiKeyHeaderName => _apiKeyHeaderName;
    internal CommandApprovalOperatorCredentialRevocationMode RevocationMode => _revocationMode;

    internal CommandApprovalOperatorCredentialResolution Resolve(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var now = _timeProvider.GetUtcNow();
        if (context.Items.TryGetValue(_requestCacheKey, out var cached) &&
            cached is CommandApprovalOperatorCredentialResolution resolution)
        {
            if (resolution.IsAuthenticated && !resolution.IsActive(now))
            {
                resolution = Invalid();
                context.Items[_requestCacheKey] = resolution;
            }

            return resolution;
        }

        resolution = ResolveCore(context.Request, now);
        context.Items[_requestCacheKey] = resolution;
        return resolution;
    }

    internal async Task<CommandApprovalOperatorCredentialResolution> ResolveAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        var configuredResolution = Resolve(context);
        if (!configuredResolution.IsAuthenticated ||
            _revocationMode == CommandApprovalOperatorCredentialRevocationMode.ConfigurationOnly)
        {
            return configuredResolution;
        }

        CommandApprovalOperatorCredentialResolution centralResolution;
        if (context.Items.TryGetValue(_dynamicRequestCacheKey, out var cached) &&
            cached is Task<CommandApprovalOperatorCredentialResolution> cachedTask)
        {
            centralResolution = await cachedTask.WaitAsync(cancellationToken);
        }
        else
        {
            var task = ResolveCentralAsync(configuredResolution, cancellationToken);
            context.Items[_dynamicRequestCacheKey] = task;
            centralResolution = await task;
        }

        // Successful I/O or an already completed cached Task need not observe cancellation.
        // Do not admit canceled callers just because the revocation lookup succeeded.
        cancellationToken.ThrowIfCancellationRequested();

        // A credential may leave its configured window while the ledger is awaited.
        // Reuse Resolve so an already observed invalid request cannot revive on UTC rollback.
        return centralResolution.IsAuthenticated && !Resolve(context).IsAuthenticated
            ? Invalid()
            : centralResolution;
    }

    internal string GetRateLimitPartitionKey(HttpContext context)
    {
        var resolution = Resolve(context);
        if (resolution.IsAuthenticated)
            return resolution.AuthenticatedPartitionKey!;

        var address = NormalizeRemoteAddress(context.Connection.RemoteIpAddress);
        return $"operator:unauthenticated:{address}";
    }

    internal static string ComputeAuthorizationSha256(
        string actorSha256,
        CommandApprovalOperatorRole role,
        string projectScopeSha256)
    {
        if (!AgentCommandApprovalOperatorOptions.IsCanonicalLowerSha256(actorSha256))
            throw new ArgumentException("Actor identity must be a canonical lowercase SHA-256.", nameof(actorSha256));
        if (!Enum.IsDefined(role))
            throw new ArgumentOutOfRangeException(nameof(role));
        if (!AgentCommandApprovalOperatorOptions.IsCanonicalLowerSha256(projectScopeSha256))
            throw new ArgumentException("Project scope must be a canonical lowercase SHA-256.", nameof(projectScopeSha256));

        var preimage = Encoding.ASCII.GetBytes(
            $"{AuthorizationContract}\0{actorSha256}\0{(byte)role}\0{projectScopeSha256}");
        try
        {
            return Convert.ToHexString(SHA256.HashData(preimage)).ToLowerInvariant();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(preimage);
        }
    }

    internal CommandApprovalOperatorCredentialCoverage GetCredentialCoverage() =>
        GetCredentialCoverage(_timeProvider.GetUtcNow(), null);

    internal async Task<CommandApprovalOperatorCredentialCoverage> GetCredentialCoverageAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_enabled ||
            _revocationMode == CommandApprovalOperatorCredentialRevocationMode.ConfigurationOnly)
        {
            return GetCredentialCoverage(_timeProvider.GetUtcNow(), null);
        }

        var snapshot = await ReadValidatedSnapshotAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var centrallyRevokedIds = snapshot.Revocations
            .Select(revocation => revocation.CredentialIdSha256)
            .ToHashSet(StringComparer.Ordinal);
        return GetCredentialCoverage(
            _timeProvider.GetUtcNow(),
            new CentralRevocationState(snapshot, centrallyRevokedIds));
    }

    private async Task<CommandApprovalOperatorCredentialResolution> ResolveCentralAsync(
        CommandApprovalOperatorCredentialResolution configuredResolution,
        CancellationToken cancellationToken)
    {
        var snapshot = await ReadValidatedSnapshotAsync(cancellationToken);
        return snapshot.Revocations.Any(revocation =>
            revocation.CredentialIdSha256.Equals(
                configuredResolution.CredentialIdSha256,
                StringComparison.Ordinal))
            ? Invalid()
            : configuredResolution;
    }

    private async Task<CommandApprovalOperatorCredentialRevocationSnapshot> ReadValidatedSnapshotAsync(
        CancellationToken cancellationToken)
    {
        CommandApprovalOperatorCredentialRevocationSnapshot snapshot;
        try
        {
            snapshot = await _revocationSource.GetRevocationsAsync(
                _configuredCredentialIds,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (CommandApprovalOperatorCredentialRevocationUnavailableException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not (
            OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            throw new CommandApprovalOperatorCredentialRevocationUnavailableException(exception);
        }

        if (snapshot is null || snapshot.ObservedAtUtc.Offset != TimeSpan.Zero ||
            snapshot.HighWatermark < 0 || snapshot.Revocations is null ||
            snapshot.Revocations.Count > _configuredCredentialIds.Length)
        {
            throw new CommandApprovalOperatorCredentialRevocationUnavailableException();
        }

        var observedIds = new HashSet<string>(StringComparer.Ordinal);
        long previousSequence = 0;
        foreach (var revocation in snapshot.Revocations)
        {
            if (revocation is null ||
                revocation.Sequence <= previousSequence ||
                revocation.Sequence > snapshot.HighWatermark ||
                !AgentCommandApprovalOperatorOptions.IsCanonicalLowerSha256(
                    revocation.CredentialIdSha256) ||
                !_configuredCredentialIdSet.Contains(revocation.CredentialIdSha256) ||
                !observedIds.Add(revocation.CredentialIdSha256) ||
                revocation.RevokedAtUtc.Offset != TimeSpan.Zero ||
                revocation.RevokedAtUtc > snapshot.ObservedAtUtc)
            {
                throw new CommandApprovalOperatorCredentialRevocationUnavailableException();
            }

            previousSequence = revocation.Sequence;
        }

        return snapshot;
    }

    private CommandApprovalOperatorCredentialResolution ResolveCore(
        HttpRequest request,
        DateTimeOffset now)
    {
        if (!_enabled)
            return Missing();

        if (request.Headers.ContainsKey(HeaderNames.Authorization))
            return Invalid();
        if (!request.Headers.TryGetValue(_apiKeyHeaderName, out var apiKeyValues))
            return Missing();
        if (apiKeyValues.Count != 1)
            return Invalid();

        var candidate = apiKeyValues[0];
        if (candidate is null ||
            !candidate.Equals(candidate.Trim(), StringComparison.Ordinal) ||
            !AgentCommandApprovalOperatorOptions.IsValidApiKeyValue(candidate))
        {
            return Invalid();
        }

        var candidateHash = Hash(candidate);
        ConfiguredCredential? acceptedCredential = null;
        foreach (var configuredCredential in _configuredCredentials)
        {
            if (CryptographicOperations.FixedTimeEquals(candidateHash, configuredCredential.ComparisonHash))
                acceptedCredential ??= configuredCredential;
        }

        CryptographicOperations.ZeroMemory(candidateHash);
        return acceptedCredential is { } accepted && accepted.IsActive(now)
            ? new CommandApprovalOperatorCredentialResolution(
                ApiKeyCredentialResolutionStatus.Authenticated,
                accepted.CredentialIdSha256,
                accepted.ActorSha256,
                accepted.AuthorizationSha256,
                accepted.Role,
                accepted.ProjectScopeSha256,
                accepted.PartitionKey,
                accepted.NotBeforeUtc,
                accepted.EffectiveEndUtc)
            : Invalid();
    }

    private ConfiguredCredential CreateConfiguredCredential(
        AgentCommandApprovalOperatorCredentialOptions credential)
    {
        var comparisonHash = Hash(credential.ApiKey);
        var authorizationSha256 = ComputeAuthorizationSha256(
            credential.ActorSha256,
            credential.Role,
            credential.ProjectScopeSha256);
        var partitionKey = _revocationMode == CommandApprovalOperatorCredentialRevocationMode.SqlServer
            ? $"operator:authenticated:credential-sha256:{credential.CredentialIdSha256}"
            : $"operator:authenticated:authorization-sha256:{authorizationSha256}";
        return new ConfiguredCredential(
            comparisonHash,
            credential.CredentialIdSha256,
            credential.ActorSha256,
            authorizationSha256,
            credential.Role,
            credential.ProjectScopeSha256,
            partitionKey,
            credential.NotBeforeUtc,
            credential.ExpiresAtUtc,
            credential.RevokedAtUtc);
    }

    private CommandApprovalOperatorCredentialCoverage GetCredentialCoverage(
        DateTimeOffset now,
        CentralRevocationState? centralRevocation)
    {
        if (!_enabled)
        {
            return new(
                false,
                0,
                0,
                0,
                0,
                TimeSpan.Zero,
                _requiredCoverage,
                _revocationMode == CommandApprovalOperatorCredentialRevocationMode.SqlServer,
                centralRevocation?.Snapshot.ObservedAtUtc,
                centralRevocation?.Snapshot.HighWatermark,
                centralRevocation?.RevokedCredentialIds.Count ?? 0);
        }

        now = now.ToUniversalTime();
        var centrallyRevokedIds = centralRevocation?.RevokedCredentialIds;
        var scopes = _configuredCredentials
            .Select(credential => credential.ProjectScopeSha256)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var activeCredentialCount = _configuredCredentials.Count(credential =>
            credential.IsActive(now) &&
            !(centrallyRevokedIds?.Contains(credential.CredentialIdSha256) ?? false));
        var revokedCredentialCount = _configuredCredentials.Count(credential => credential.IsRevoked(now));
        var scheduledRevocationCount = _configuredCredentials.Count(credential => credential.IsRevocationScheduled(now));
        TimeSpan? minimumCoverage = null;

        foreach (var scope in scopes)
        {
            DateTimeOffset? coverageEnd = null;
            foreach (var credential in _configuredCredentials
                         .Where(credential =>
                             credential.Role == CommandApprovalOperatorRole.Approver &&
                             credential.ProjectScopeSha256.Equals(scope, StringComparison.Ordinal) &&
                             !(centrallyRevokedIds?.Contains(credential.CredentialIdSha256) ?? false))
                         .OrderBy(credential => credential.NotBeforeUtc)
                         .ThenBy(credential => credential.ExpiresAtUtc))
            {
                var effectiveEndUtc = credential.EffectiveEndUtc;
                if (coverageEnd is null)
                {
                    if (credential.IsActive(now))
                        coverageEnd = effectiveEndUtc;
                    continue;
                }

                if (credential.NotBeforeUtc > coverageEnd.Value)
                    break;
                if (effectiveEndUtc > coverageEnd.Value)
                    coverageEnd = effectiveEndUtc;
            }

            var scopeCoverage = coverageEnd is null ? TimeSpan.Zero : coverageEnd.Value - now;
            if (scopeCoverage < TimeSpan.Zero)
                scopeCoverage = TimeSpan.Zero;
            minimumCoverage = minimumCoverage is null || scopeCoverage < minimumCoverage.Value
                ? scopeCoverage
                : minimumCoverage;
        }

        return new CommandApprovalOperatorCredentialCoverage(
            true,
            scopes.Length,
            activeCredentialCount,
            revokedCredentialCount,
            scheduledRevocationCount,
            minimumCoverage ?? TimeSpan.Zero,
            _requiredCoverage,
            _revocationMode == CommandApprovalOperatorCredentialRevocationMode.SqlServer,
            centralRevocation?.Snapshot.ObservedAtUtc,
            centralRevocation?.Snapshot.HighWatermark,
            centralRevocation?.RevokedCredentialIds.Count ?? 0);
    }

    private static byte[] Hash(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        try
        {
            return SHA256.HashData(bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static string NormalizeRemoteAddress(IPAddress? address)
    {
        if (address is null)
            return "unknown";
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        return address.ToString();
    }

    private static CommandApprovalOperatorCredentialResolution Missing() =>
        new(ApiKeyCredentialResolutionStatus.Missing, null, null, null, null, null, null, null, null);

    private static CommandApprovalOperatorCredentialResolution Invalid() =>
        new(ApiKeyCredentialResolutionStatus.Invalid, null, null, null, null, null, null, null, null);

    private sealed record ConfiguredCredential(
        byte[] ComparisonHash,
        string CredentialIdSha256,
        string ActorSha256,
        string AuthorizationSha256,
        CommandApprovalOperatorRole Role,
        string ProjectScopeSha256,
        string PartitionKey,
        DateTimeOffset NotBeforeUtc,
        DateTimeOffset ExpiresAtUtc,
        DateTimeOffset? RevokedAtUtc)
    {
        public DateTimeOffset EffectiveEndUtc =>
            RevokedAtUtc is { } revokedAtUtc && revokedAtUtc < ExpiresAtUtc
                ? revokedAtUtc
                : ExpiresAtUtc;

        public bool IsActive(DateTimeOffset now) => NotBeforeUtc <= now && EffectiveEndUtc > now;

        public bool IsRevoked(DateTimeOffset now) => RevokedAtUtc is { } revokedAtUtc && revokedAtUtc <= now;

        public bool IsRevocationScheduled(DateTimeOffset now) => RevokedAtUtc is { } revokedAtUtc && revokedAtUtc > now;
    }

    private sealed record CentralRevocationState(
        CommandApprovalOperatorCredentialRevocationSnapshot Snapshot,
        HashSet<string> RevokedCredentialIds);
}
