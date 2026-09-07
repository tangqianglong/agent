using CodingAgent.Application.ActionJournal;

namespace CodingAgent.IntegrationTests;

internal static class TestWriterArtifactIdentity
{
    public const short SchemaVersion = AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion;
    public const string Sha256 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    public static AgentWriterArtifactIdentity Identity { get; } = new(SchemaVersion, Sha256);
}
