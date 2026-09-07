namespace CodingAgent.UnitTests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DurableCommandTelemetryCollection
{
    public const string Name = "Durable command telemetry";
}
