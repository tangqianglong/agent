using System.Text;

namespace CodingAgent.Application.Configuration;

/// <summary>
/// Selects the namespace used for source-mutation locks. Switching between modes changes the lock
/// resource namespace and therefore requires draining older Workers before deploying the new mode.
/// </summary>
public enum SourceMutationLockIdentityMode
{
    /// <summary>Legacy node-local canonical repository/path identity. Intended for development only.</summary>
    Path = 0,

    /// <summary>Control-plane supplied stable source identity. Required for production Workers.</summary>
    Explicit = 1
}

public sealed class SourceMutationLockOptions
{
    // A configured key must never silently alias replacement-character key bytes.
    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    public const string SectionName = "SourceMutationLock";
    public const int MinSqlAcquireTimeoutSeconds = 1;
    public const int MaxSqlAcquireTimeoutSeconds = 300;
    public const int MinSqlCleanupTimeoutSeconds = 1;
    public const int MaxSqlCleanupTimeoutSeconds = 120;

    public SourceMutationLockIdentityMode IdentityMode { get; set; } = SourceMutationLockIdentityMode.Path;

    /// <summary>
    /// Maximum server-side wait for the session-scoped SQL application lock. Production acquisition
    /// must be bounded independently from HTTP/job cancellation so a disconnected caller cannot leave
    /// a Worker waiting forever inside <c>sp_getapplock</c>.
    /// </summary>
    public int SqlAcquireTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// One total custody window for stopping ownership monitoring, acquiring the command gate,
    /// releasing the application lock, and closing the dedicated non-pooled SQL session. Expiration
    /// fails closed and initiates a best-effort terminal session abort; it never proves server-side
    /// release.
    /// </summary>
    public int SqlCleanupTimeoutSeconds { get; set; } = 15;

    /// <summary>
    /// Requires durable atomic source integration to hold Git-native HEAD and index transactions
    /// while the checked-out worktree is being patched and validated. Production Workers must enable
    /// this in addition to owning the repository mount exclusively.
    /// </summary>
    public bool RequireGitWorktreeCustody { get; set; }

    public int GitWorktreeCustodyAcquireTimeoutSeconds { get; set; } = 10;

    /// <summary>
    /// Requires the API submission to carry an HMAC binding over projectPath and sourceIdentity.
    /// This prevents an API-key holder that is not the trusted source control plane from inventing
    /// a different lock identity for the same path.
    /// </summary>
    public bool RequireSignedBindings { get; set; }

    public string BindingSignatureHeaderName { get; set; } = "X-Agent-Source-Binding-Signature";

    /// <summary>Rotatable HMAC keys. These belong on API hosts only and must not be exposed to Workers.</summary>
    public List<string> BindingSigningKeys { get; set; } = [];

    public IReadOnlyList<string> GetConfiguredBindingSigningKeys() => BindingSigningKeys
        .Where(value => !string.IsNullOrWhiteSpace(value))
        .Select(value => value.Trim())
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    public bool HasStrongBindingSigningKeys()
    {
        var keys = GetConfiguredBindingSigningKeys();
        try
        {
            return keys.Count > 0 && keys.All(key => StrictUtf8.GetByteCount(key) >= 32);
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }
}
