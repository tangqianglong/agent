namespace CodingAgent.Domain.Models;

/// <summary>
/// 项目的可序列化代码索引。文件全文索引用于补丁生成，Roslyn 语义索引用于理解符号、依赖和调用关系。
/// 该模型不依赖 Roslyn 类型，因此可以安全地跨进程持久化，并为未来的向量数据库保留稳定边界。
/// </summary>
public sealed class ProjectIndex
{
    public string ProjectPath { get; set; } = string.Empty;
    public DateTimeOffset IndexedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<ProjectFileEntry> Files { get; set; } = [];
    public List<ProjectDescriptor> Projects { get; set; } = [];
    public List<ProjectSymbolEntry> Symbols { get; set; } = [];
    public List<ProjectSymbolReference> SymbolReferences { get; set; } = [];
    public List<ProjectCallEdge> CallGraph { get; set; } = [];
    public List<ProjectIndexDiagnostic> Diagnostics { get; set; } = [];
    public string Summary { get; set; } = string.Empty;
    public string SemanticSummary { get; set; } = string.Empty;
}

public sealed class ProjectFileEntry
{
    public string RelativePath { get; set; } = string.Empty;
    public string Extension { get; set; } = string.Empty;
    public long Size { get; set; }
    public DateTimeOffset LastWriteTime { get; set; }
    public string ContentHash { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public bool IsContentTruncated { get; set; }
    public bool IsSensitive { get; set; }
}

/// <summary>一个 csproj 及其项目/包依赖，用于生成解决方案级依赖图。</summary>
public sealed class ProjectDescriptor
{
    public string Name { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public List<string> TargetFrameworks { get; set; } = [];
    public List<string> ProjectReferences { get; set; } = [];
    public List<PackageReferenceEntry> PackageReferences { get; set; } = [];
}

public sealed class PackageReferenceEntry
{
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
}

/// <summary>Roslyn 提取的类型或成员定义。</summary>
public sealed class ProjectSymbolEntry
{
    /// <summary>文档注释 ID（如 T:Demo.UserService / M:Demo.UserService.Register），没有时回退到完整显示名。</summary>
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string QualifiedName { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Accessibility { get; set; } = string.Empty;
    public string Namespace { get; set; } = string.Empty;
    public string? ContainingType { get; set; }
    public string? ReturnType { get; set; }
    public List<string> ParameterTypes { get; set; } = [];
    public List<string> BaseTypes { get; set; } = [];
    public List<string> Interfaces { get; set; } = [];
    public string RelativePath { get; set; } = string.Empty;
    public int Line { get; set; }
    public bool IsTestSymbol { get; set; }
}

/// <summary>源码位置对另一个符号的引用；ReferenceKind 可为 Invocation、ObjectCreation、TypeUsage 或 Inheritance。</summary>
public sealed class ProjectSymbolReference
{
    public string SourceSymbolId { get; set; } = string.Empty;
    public string TargetSymbolId { get; set; } = string.Empty;
    public string TargetQualifiedName { get; set; } = string.Empty;
    public string ReferenceKind { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public int Line { get; set; }
}

/// <summary>方法级调用边，支持从 Controller 追踪到 Service/Repository。</summary>
public sealed class ProjectCallEdge
{
    public string CallerSymbolId { get; set; } = string.Empty;
    public string CallerQualifiedName { get; set; } = string.Empty;
    public string CalleeSymbolId { get; set; } = string.Empty;
    public string CalleeQualifiedName { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public int Line { get; set; }
}

public sealed class ProjectIndexDiagnostic
{
    public string Severity { get; set; } = string.Empty;
    public string Id { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? RelativePath { get; set; }
    public int? Line { get; set; }
}

public sealed class ProjectSearchResult
{
    public string RelativePath { get; set; } = string.Empty;
    public double Score { get; set; }
    public string Snippet { get; set; } = string.Empty;
    public List<string> MatchedSymbols { get; set; } = [];
}
