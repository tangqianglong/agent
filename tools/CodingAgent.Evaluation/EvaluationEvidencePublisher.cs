namespace CodingAgent.Evaluation;

internal static class EvaluationEvidencePublisher
{
    internal const long MaximumEvidenceBytes = 16 * 1024 * 1024;
    private const string TemporaryPrefix = ".coding-agent-evaluation-evidence-";
    private static readonly EvaluationArtifactPublicationOptions PublicationOptions = new(
        "Evaluation evidence",
        "Evaluation evidence output parent",
        TemporaryPrefix,
        MaximumEvidenceBytes);

    internal static void ValidateDestination(string outputPath) =>
        EvaluationArtifactPublisher.ValidateDestination(outputPath, PublicationOptions);

    internal static Task PublishAsync(
        string outputPath,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken,
        Func<string, string, CancellationToken, ValueTask>? beforePublish = null) =>
        EvaluationArtifactPublisher.PublishAsync(
            outputPath,
            content,
            PublicationOptions,
            cancellationToken,
            beforePublish);
}
