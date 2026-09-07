namespace CodingAgent.Domain.Models;

/// <summary>ReviewerAgent 的结构化审查结果。</summary>
public sealed class ReviewResult
{
    public bool Approved { get; set; }
    public string ReviewerRole { get; set; } = "CodeReviewer";
    public string Summary { get; set; } = string.Empty;
    public List<ReviewIssue> Issues { get; set; } = [];
}

public sealed class ReviewIssue
{
    public string FilePath { get; set; } = string.Empty;
    public int? Line { get; set; }
    public ReviewSeverity Severity { get; set; }
    public ReviewCategory Category { get; set; }
    public string Problem { get; set; } = string.Empty;
    public string Suggestion { get; set; } = string.Empty;
}
