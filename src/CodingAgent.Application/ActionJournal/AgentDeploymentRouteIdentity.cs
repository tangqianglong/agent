namespace CodingAgent.Application.ActionJournal;

/// <summary>
/// Content-addressed identity of one independently admitted Worker deployment route. The digest is
/// the SHA-256 of the exact signed target-environment attestation bytes used by both submitters and
/// Workers. A protocol version, image tag, Deployment name, Pod name, or mutable configuration value
/// is not a deployment route identity.
/// </summary>
public sealed record AgentDeploymentRouteIdentity(short SchemaVersion, string Sha256);

public static class AgentDeploymentRouteIdentityProtocol
{
    public const short CurrentSchemaVersion = 1;

    public static bool IsValid(AgentDeploymentRouteIdentity? identity) =>
        identity is not null &&
        identity.SchemaVersion == CurrentSchemaVersion &&
        AgentWriterArtifactIdentityProtocol.IsCanonicalSha256(identity.Sha256);
}
