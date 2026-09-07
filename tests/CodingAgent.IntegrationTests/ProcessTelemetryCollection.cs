namespace CodingAgent.IntegrationTests;

// AgentDiagnostics instruments and OpenTelemetry listeners are process-wide. Running the
// wire/export suite beside hostile-listener tests can make unrelated Add/ForceFlush calls fail.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessTelemetryCollection
{
    public const string Name = "Process telemetry";
}
