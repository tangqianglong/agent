namespace CodingAgent.Application.ActionJournal;

/// <summary>
/// Content-addressed identity of the exact application artifact that writes durable journal state.
/// The schema version identifies the canonical content-tree algorithm; the digest identifies the
/// actual bytes loaded by the host. Protocol version strings are not artifact identities.
/// </summary>
public sealed record AgentWriterArtifactIdentity(short SchemaVersion, string Sha256);

public static class AgentWriterArtifactIdentityProtocol
{
    public const short CurrentSchemaVersion = 1;

    public static bool IsValid(AgentWriterArtifactIdentity? identity) =>
        identity is not null &&
        identity.SchemaVersion == CurrentSchemaVersion &&
        IsCanonicalSha256(identity.Sha256);

    public static bool IsCanonicalSha256(string? value) =>
        value is { Length: 64 } &&
        value.All(character =>
            character is >= '0' and <= '9' or >= 'a' and <= 'f');
}
