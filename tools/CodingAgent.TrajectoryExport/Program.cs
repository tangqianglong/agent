namespace CodingAgent.TrajectoryExport;

public static class TrajectoryExportProgram
{
    public static Task<int> Main(string[] args) =>
        TrajectoryExportCommand.RunAsync(
            args,
            Console.Out,
            Console.Error,
            CancellationToken.None);
}
