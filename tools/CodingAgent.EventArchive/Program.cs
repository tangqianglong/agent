namespace CodingAgent.EventArchive;

internal static class Program
{
    public static Task<int> Main(string[] args) =>
        EventArchiveCommand.RunAsync(args, Console.Out, Console.Error, CancellationToken.None);
}
