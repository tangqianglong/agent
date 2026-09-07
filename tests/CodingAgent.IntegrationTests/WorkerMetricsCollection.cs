namespace CodingAgent.IntegrationTests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WorkerMetricsCollection
{
    public const string Name = "Worker metrics";
}
