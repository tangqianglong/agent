namespace CodingAgent.Api.Conversations;

// Thrown only before a payload waiter is admitted, never for an ambiguous SQL outcome.
internal sealed class ConversationPayloadAdmissionRejectedException()
    : InvalidOperationException("The conversation payload admission queue is full.");
