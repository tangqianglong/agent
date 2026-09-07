using System.ComponentModel.DataAnnotations;

namespace CodingAgent.Api.Contracts;

public sealed class PostConversationMessageRequest
{
    public Guid? RunId { get; set; }

    [Required, MinLength(1), MaxLength(100)]
    public string Role { get; set; } = "User";

    [MaxLength(100)]
    public string? RecipientRole { get; set; }

    [Required, MinLength(1), MaxLength(4_000)]
    public string Content { get; set; } = string.Empty;
}
