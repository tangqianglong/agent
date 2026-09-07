namespace CodingAgent.EventRetention;

internal static class Program
{
    public static Task<int> Main(string[] args) =>
        EventRetentionCommand.RunAsync(args, Console.Out, Console.Error, CancellationToken.None);
}
