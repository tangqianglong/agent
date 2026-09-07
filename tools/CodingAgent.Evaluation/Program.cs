namespace CodingAgent.Evaluation;

internal static class EvaluationProgram
{
    public static Task<int> Main(string[] args) =>
        EvaluationCommand.RunAsync(
            args,
            Console.Out,
            Console.Error,
            CancellationToken.None);
}
