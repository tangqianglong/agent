using CodingAgent.Application.Abstractions;

namespace CodingAgent.Api.Conversations;

/// <summary>Fails host startup when the configured distributed conversation store is unavailable or incompatible.</summary>
public sealed class ConversationStoreStartupValidator(IConversationMemory conversationMemory) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) =>
        conversationMemory is IConversationStoreInitializer initializer
            ? initializer.InitializeAsync(cancellationToken)
            : Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
