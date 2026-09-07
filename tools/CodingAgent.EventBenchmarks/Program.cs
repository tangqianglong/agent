namespace CodingAgent.EventBenchmarks;

public static class BenchmarkProgram
{
    public static Task<int> Main(string[] args) =>
        EventBenchmarkCommand.RunAsync(
            args,
            Console.Out,
            Console.Error,
            CancellationToken.None);
}
