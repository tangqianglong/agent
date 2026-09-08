namespace CodingAgent.Api.Conversations;

// Queue expiration is terminal only before a byte lease is granted and before SQL opens.
internal sealed class ConversationPayloadAdmissionTimeoutException()
    : TimeoutException("The conversation payload admission wait expired.");
