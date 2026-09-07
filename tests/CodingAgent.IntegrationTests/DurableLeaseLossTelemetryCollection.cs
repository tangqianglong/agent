namespace CodingAgent.IntegrationTests;

// AgentDiagnostics instruments and MeterListener callbacks are process-wide. A deliberately
// hostile listener must not run beside unrelated telemetry tests.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DurableLeaseLossTelemetryCollection
{
    public const string Name = "Durable lease-loss telemetry";
}
