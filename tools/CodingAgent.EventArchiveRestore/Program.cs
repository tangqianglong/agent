namespace CodingAgent.EventArchiveRestore;

internal static class Program
{
    public static Task<int> Main(string[] args) =>
        EventArchiveRestoreCommand.RunAsync(args, Console.Out, Console.Error, CancellationToken.None);
}
