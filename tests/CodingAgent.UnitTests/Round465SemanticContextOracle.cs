using System.Text;
using CodingAgent.Domain.Models;

namespace CodingAgent.UnitTests;

/// <summary>把可序列化语义图压缩为适合 LLM 的确定性文本上下文。</summary>
internal static class Round465SemanticContextOracle
{
    public static string FormatOverview(ProjectIndex index, int maxSymbols = 500)
    {
        var builder = new StringBuilder()
            .AppendLine(index.SemanticSummary)
            .AppendLine("Project dependency graph:");

        foreach (var project in index.Projects.Take(100))
        {
            builder.Append("- ").Append(project.RelativePath)
                .Append(" | tfm=").Append(string.Join(',', project.TargetFrameworks))
                .Append(" | projectRefs=").Append(string.Join(',', project.ProjectReferences))
                .Append(" | packages=").AppendLine(string.Join(',', project.PackageReferences.Select(item => $"{item.Name}@{item.Version}")));
        }

        builder.AppendLine("Important declared symbols:");
        foreach (var symbol in index.Symbols
                     .Where(item => item.Kind is "Class" or "Interface" or "Struct" or "Record" or "Enum" or "Delegate")
                     .OrderBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(item => item.Line)
                     .Take(maxSymbols))
        {
            builder.Append("- ").Append(symbol.Kind).Append(' ').Append(symbol.QualifiedName)
                .Append(" @ ").Append(symbol.RelativePath).Append(':').Append(symbol.Line);
            if (symbol.BaseTypes.Count > 0) builder.Append(" | bases=").Append(string.Join(',', symbol.BaseTypes));
            if (symbol.Interfaces.Count > 0) builder.Append(" | interfaces=").Append(string.Join(',', symbol.Interfaces));
            builder.AppendLine();
        }

        return builder.ToString();
    }

    public static string FormatForFiles(ProjectIndex index, IEnumerable<string> filePaths, int maxEdges = 300)
    {
        var paths = filePaths.Select(NormalizePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var symbols = index.Symbols.Where(item => paths.Contains(item.RelativePath)).ToArray();
        var symbolIds = symbols.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var builder = new StringBuilder().AppendLine("Roslyn semantic context for selected files:");

        foreach (var symbol in symbols.OrderBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Line))
        {
            builder.Append("- DEFINE ").Append(symbol.Kind).Append(' ').Append(symbol.QualifiedName)
                .Append(" @ ").Append(symbol.RelativePath).Append(':').Append(symbol.Line);
            if (symbol.Interfaces.Count > 0) builder.Append(" implements ").Append(string.Join(", ", symbol.Interfaces));
            if (symbol.BaseTypes.Count > 0) builder.Append(" extends ").Append(string.Join(", ", symbol.BaseTypes));
            builder.AppendLine();
        }

        foreach (var edge in index.CallGraph
                     .Where(item => paths.Contains(item.RelativePath) ||
                                    symbolIds.Contains(item.CallerSymbolId) ||
                                    symbolIds.Contains(item.CalleeSymbolId))
                     .DistinctBy(item => $"{item.CallerSymbolId}|{item.CalleeSymbolId}|{item.RelativePath}|{item.Line}")
                     .Take(maxEdges))
        {
            builder.Append("- CALL ").Append(edge.CallerQualifiedName).Append(" -> ").Append(edge.CalleeQualifiedName)
                .Append(" @ ").Append(edge.RelativePath).Append(':').AppendLine(edge.Line.ToString());
        }

        var inboundReferences = index.SymbolReferences
            .Where(item => symbolIds.Contains(item.TargetSymbolId) && !paths.Contains(item.RelativePath))
            .Take(maxEdges);
        foreach (var reference in inboundReferences)
        {
            builder.Append("- INBOUND ").Append(reference.ReferenceKind).Append(" from ")
                .Append(reference.RelativePath).Append(':').Append(reference.Line)
                .Append(" to ").AppendLine(reference.TargetQualifiedName);
        }

        return builder.ToString();
    }

    private static string NormalizePath(string path) => path.Replace('\\', '/');
}
