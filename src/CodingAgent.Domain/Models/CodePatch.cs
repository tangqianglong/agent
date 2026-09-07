namespace CodingAgent.Domain.Models;

/// <summary>DeveloperAgent 生成的结构化修改提案。Agent 本身不直接写入文件。</summary>
public sealed class CodePatch
{
    public string WorkItemId { get; set; } = string.Empty;
    public string AuthorRole { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string? BaseCommitSha { get; set; }
    public List<FilePatch> Changes { get; set; } = [];
    public List<string> SuggestedCommands { get; set; } = [];
}

/// <summary>
/// 单文件补丁。MVP 使用完整旧/新内容保证可确定应用，同时保留 UnifiedDiff 便于审查和后续 Git Patch 演进。
/// </summary>
public sealed class FilePatch
{
    public string FilePath { get; set; } = string.Empty;
    public PatchOperation Operation { get; set; }
    public string? OriginalContentHash { get; set; }
    public string? OriginalContent { get; set; }
    public string? NewContent { get; set; }
    public string UnifiedDiff { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
}

/// <summary>补丁应用后生成的回滚令牌。</summary>
public sealed class PatchRollbackToken
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string ProjectPath { get; init; } = string.Empty;
    public List<FileSnapshot> Snapshots { get; init; } = [];
}

public sealed class FileSnapshot
{
    public string RelativePath { get; init; } = string.Empty;
    public bool Existed { get; init; }
    public byte[]? Content { get; init; }

    // Exact state committed by ApplyAsync. Null means an old/unknown token, which must not
    // authorize a blind compensating write. This is process-local evidence, not a durable receipt.
    public bool? AppliedExists { get; init; }
    public long AppliedLength { get; init; }
    public string? AppliedContentSha256 { get; init; }
}
