namespace CodingAgent.Api.Conversations;

/// <summary>Implemented by conversation stores that must validate external persistence before serving traffic.</summary>
public interface IConversationStoreInitializer
{
    Task InitializeAsync(CancellationToken cancellationToken);
}
