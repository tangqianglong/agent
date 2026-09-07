namespace CodingAgent.IntegrationTests;

// AgentDiagnostics instruments and MeterListener callbacks are process-wide. A deliberately
// hostile listener must not run beside unrelated telemetry tests.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class JobRunCompletionTelemetryCollection
{
    public const string Name = "Job-run completion telemetry";
}
