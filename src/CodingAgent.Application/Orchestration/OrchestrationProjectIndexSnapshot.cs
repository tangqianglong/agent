using CodingAgent.Domain.Models;

namespace CodingAgent.Application.Orchestration;

// Own the indexer's graph before any callback can retain or edit execution authority. Give
// each collaborator a separate view; mutable DTOs and their lists are not read-only records.
// Strings are immutable and can be shared. Preserve null metadata/collections rather than
// silently normalizing them or adding a new admission policy at this ownership boundary.
internal static class OrchestrationProjectIndexSnapshot
{
    internal static ProjectIndex Capture(ProjectIndex index) => new()
    {
        ProjectPath = index.ProjectPath,
        IndexedAt = index.IndexedAt,
        Files = Copy(index.Files, file => new ProjectFileEntry
        {
            RelativePath = file.RelativePath,
            Extension = file.Extension,
            Size = file.Size,
            LastWriteTime = file.LastWriteTime,
            ContentHash = file.ContentHash,
            Content = file.Content,
            IsContentTruncated = file.IsContentTruncated,
            IsSensitive = file.IsSensitive
        }),
        Projects = Copy(index.Projects, project => new ProjectDescriptor
        {
            Name = project.Name,
            RelativePath = project.RelativePath,
            TargetFrameworks = project.TargetFrameworks?.ToList()!,
            ProjectReferences = project.ProjectReferences?.ToList()!,
            PackageReferences = Copy(project.PackageReferences, package => new PackageReferenceEntry
            {
                Name = package.Name,
                Version = package.Version
            })
        }),
        Symbols = Copy(index.Symbols, symbol => new ProjectSymbolEntry
        {
            Id = symbol.Id,
            Name = symbol.Name,
            QualifiedName = symbol.QualifiedName,
            Kind = symbol.Kind,
            Accessibility = symbol.Accessibility,
            Namespace = symbol.Namespace,
            ContainingType = symbol.ContainingType,
            ReturnType = symbol.ReturnType,
            ParameterTypes = symbol.ParameterTypes?.ToList()!,
            BaseTypes = symbol.BaseTypes?.ToList()!,
            Interfaces = symbol.Interfaces?.ToList()!,
            RelativePath = symbol.RelativePath,
            Line = symbol.Line,
            IsTestSymbol = symbol.IsTestSymbol
        }),
        SymbolReferences = Copy(index.SymbolReferences, reference => new ProjectSymbolReference
        {
            SourceSymbolId = reference.SourceSymbolId,
            TargetSymbolId = reference.TargetSymbolId,
            TargetQualifiedName = reference.TargetQualifiedName,
            ReferenceKind = reference.ReferenceKind,
            RelativePath = reference.RelativePath,
            Line = reference.Line
        }),
        CallGraph = Copy(index.CallGraph, edge => new ProjectCallEdge
        {
            CallerSymbolId = edge.CallerSymbolId,
            CallerQualifiedName = edge.CallerQualifiedName,
            CalleeSymbolId = edge.CalleeSymbolId,
            CalleeQualifiedName = edge.CalleeQualifiedName,
            RelativePath = edge.RelativePath,
            Line = edge.Line
        }),
        Diagnostics = Copy(index.Diagnostics, diagnostic => new ProjectIndexDiagnostic
        {
            Severity = diagnostic.Severity,
            Id = diagnostic.Id,
            Message = diagnostic.Message,
            RelativePath = diagnostic.RelativePath,
            Line = diagnostic.Line
        }),
        Summary = index.Summary,
        SemanticSummary = index.SemanticSummary
    };

    private static List<T> Copy<T>(List<T>? values, Func<T, T> capture) where T : class =>
        values?.Select(value => value is null ? null! : capture(value)).ToList()!;
}
