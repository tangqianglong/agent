namespace CodingAgent.Api.Failpoints;

/// <summary>The zero-allocation default used when the failpoint harness is disabled.</summary>
public sealed class DisabledAgentFailpoint : IAgentFailpoint
{
    public static DisabledAgentFailpoint Instance { get; } = new();

    private DisabledAgentFailpoint()
    {
    }

    public ValueTask HitAsync(string name, CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;
}
