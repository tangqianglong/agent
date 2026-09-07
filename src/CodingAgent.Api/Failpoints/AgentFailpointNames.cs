namespace CodingAgent.Api.Failpoints;

/// <summary>
/// Stable names for failpoints used by the durable action journal recovery tests.
/// </summary>
public static class AgentFailpointNames
{
    public const string AfterLlmResponseBeforeCheckpoint = "after_llm_response_before_checkpoint";
    public const string AfterToolDispatchBeforeObservation = "after_tool_dispatch_before_observation";
    public const string AfterNodeCheckpointBeforeEventPublish = "after_node_checkpoint_before_event_publish";
}
