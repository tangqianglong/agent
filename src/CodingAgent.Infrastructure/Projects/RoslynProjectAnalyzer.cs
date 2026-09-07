using System.Collections.Immutable;
using System.Xml;
using System.Xml.Linq;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CodingAgent.Infrastructure.Projects;

/// <summary>
/// 使用 Roslyn 构建解决方案级轻量语义图。
/// 第一版刻意不使用 MSBuildWorkspace：它无需加载用户项目中的自定义构建任务，索引失败也不会阻断全文索引。
/// 后续可以在受控 Worker 中替换为 MSBuildWorkspace，以获得条件编译和生成代码的完整语义。
/// </summary>
internal sealed class RoslynProjectAnalyzer(AgentOptions options)
{
    private static readonly Lazy<ImmutableArray<MetadataReference>> PlatformReferences =
        new(CreatePlatformReferencesCore, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly SymbolDisplayFormat QualifiedDisplayFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeContainingType |
                       SymbolDisplayMemberOptions.IncludeParameters |
                       SymbolDisplayMemberOptions.IncludeType,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes |
                              SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public async Task EnrichAsync(ProjectIndex index, CancellationToken cancellationToken)
    {
        var remainingSourceCharacters = options.MaxSemanticSourceCharacters;
        ArgumentOutOfRangeException.ThrowIfLessThan(remainingSourceCharacters, 1, nameof(options.MaxSemanticSourceCharacters));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(remainingSourceCharacters,
            AgentOptions.MaximumSemanticSourceCharacters, nameof(options.MaxSemanticSourceCharacters));
        BuildProjectDependencyGraph(index);

        var sourceFiles = index.Files
            .Where(file => !file.IsSensitive && file.Extension.Equals(".cs", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (sourceFiles.Length == 0)
        {
            index.SemanticSummary = "No C# source files were available for semantic indexing.";
            return;
        }

        var syntaxTrees = new List<SyntaxTree>(sourceFiles.Length);
        foreach (var file in sourceFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullPath = Path.Combine(index.ProjectPath, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            // 第二次读取仍使用 no-follow 句柄和 canonical path 校验；I/O/权限异常必须 fail closed。
            var safeFile = await SafeFileAccess.ReadAllTextAsync(index.ProjectPath, fullPath, options.MaxIndexFileBytes, cancellationToken);
            if (safeFile is null)
                throw new IOException("语义索引文件在扫描后超过安全大小限制，已拒绝继续。");
            // Derived symbols/diagnostics are model context too. Re-admit the same decoded
            // snapshot that will be parsed, never a cached flag, truncated prefix or timestamp.
            SensitiveFilePolicy.EnsureContentAllowedForModelRead(safeFile.Content);
            if (!string.Equals(TextContentHasher.Compute(safeFile.Content), file.ContentHash, StringComparison.Ordinal))
                throw new IOException("Semantic source content changed after indexing; rebuild the project index.");
            // Display truncation is not a bound on Roslyn's retained full source. Charge the
            // admitted decoded snapshot before parsing; subtraction cannot overflow or wrap.
            if (safeFile.Content.Length > remainingSourceCharacters)
                throw new IOException("Semantic source text exceeds the configured character budget; reduce the project scope or increase Agent:MaxSemanticSourceCharacters.");
            remainingSourceCharacters -= safeFile.Content.Length;
            syntaxTrees.Add(CSharpSyntaxTree.ParseText(
                safeFile.Content,
                CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview),
                path: file.RelativePath,
                cancellationToken: cancellationToken));
        }

        if (syntaxTrees.Count == 0)
        {
            index.SemanticSummary = "C# files were discovered, but none could be parsed.";
            return;
        }

        var compilation = CSharpCompilation.Create(
            assemblyName: "CodingAgent.SemanticIndex",
            syntaxTrees: syntaxTrees,
            references: PlatformReferences.Value,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));

        foreach (var tree in syntaxTrees)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var model = compilation.GetSemanticModel(tree, ignoreAccessibility: true);
            var root = await tree.GetRootAsync(cancellationToken);
            IndexDeclarations(index, model, root, cancellationToken);
            IndexReferences(index, model, root, cancellationToken);
        }

        foreach (var diagnostic in compilation.GetDiagnostics(cancellationToken)
                     .Where(item => item.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
                     .Take(Math.Max(0, options.MaxSemanticDiagnostics - index.Diagnostics.Count)))
        {
            var span = diagnostic.Location.GetLineSpan();
            AddDiagnostic(
                index,
                diagnostic.Severity.ToString(),
                diagnostic.Id,
                diagnostic.GetMessage(),
                diagnostic.Location.IsInSource ? NormalizePath(span.Path) : null,
                diagnostic.Location.IsInSource ? span.StartLinePosition.Line + 1 : null);
        }

        index.SemanticSummary =
            $"Roslyn indexed {index.Symbols.Count} symbols, {index.SymbolReferences.Count} references, " +
            $"{index.CallGraph.Count} call edges and {index.Projects.Count} projects; " +
            $"captured {index.Diagnostics.Count} diagnostics.";
    }

    private void IndexDeclarations(ProjectIndex index, SemanticModel model, SyntaxNode root, CancellationToken cancellationToken)
    {
        foreach (var node in root.DescendantNodesAndSelf())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (index.Symbols.Count >= options.MaxSemanticSymbols) return;

            switch (node)
            {
                case BaseTypeDeclarationSyntax:
                case DelegateDeclarationSyntax:
                case MethodDeclarationSyntax:
                case ConstructorDeclarationSyntax:
                case PropertyDeclarationSyntax:
                case IndexerDeclarationSyntax:
                case EventDeclarationSyntax:
                case OperatorDeclarationSyntax:
                case ConversionOperatorDeclarationSyntax:
                    AddSymbol(index, model.GetDeclaredSymbol(node, cancellationToken), node);
                    break;
                case VariableDeclaratorSyntax variable when
                    variable.Parent?.Parent is FieldDeclarationSyntax or EventFieldDeclarationSyntax:
                    AddSymbol(index, model.GetDeclaredSymbol(variable, cancellationToken), variable);
                    break;
            }
        }
    }

    private void IndexReferences(ProjectIndex index, SemanticModel model, SyntaxNode root, CancellationToken cancellationToken)
    {
        foreach (var node in root.DescendantNodes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (index.SymbolReferences.Count >= options.MaxSemanticReferences) return;

            switch (node)
            {
                case InvocationExpressionSyntax invocation:
                    AddReference(index, model, invocation, invocation.Expression, "Invocation", includeCallEdge: true, cancellationToken);
                    break;
                case ObjectCreationExpressionSyntax creation:
                    AddReference(index, model, creation, creation, "ObjectCreation", includeCallEdge: true, cancellationToken);
                    break;
                case ImplicitObjectCreationExpressionSyntax implicitCreation:
                    AddReference(index, model, implicitCreation, implicitCreation, "ObjectCreation", includeCallEdge: true, cancellationToken);
                    break;
                case SimpleBaseTypeSyntax baseType:
                    AddReference(index, model, baseType, baseType.Type, "Inheritance", includeCallEdge: false, cancellationToken);
                    break;
                case TypeSyntax typeSyntax when IsUsefulTypeUsage(typeSyntax):
                    AddTypeReference(index, model, typeSyntax, cancellationToken);
                    break;
            }
        }
    }

    private static bool IsUsefulTypeUsage(TypeSyntax typeSyntax)
    {
        if (typeSyntax.Parent is SimpleBaseTypeSyntax) return false;
        return typeSyntax.Parent is VariableDeclarationSyntax or ParameterSyntax or PropertyDeclarationSyntax or
            MethodDeclarationSyntax or ObjectCreationExpressionSyntax or CastExpressionSyntax or TypeOfExpressionSyntax or
            DefaultExpressionSyntax or TypeArgumentListSyntax;
    }

    private static void AddSymbol(ProjectIndex index, ISymbol? symbol, SyntaxNode declaration)
    {
        if (symbol is null || symbol.IsImplicitlyDeclared) return;

        var location = declaration.GetLocation().GetLineSpan();
        var containingType = symbol.ContainingType?.ToDisplayString(QualifiedDisplayFormat);
        var namedType = symbol as INamedTypeSymbol;
        var method = symbol as IMethodSymbol;
        var property = symbol as IPropertySymbol;

        index.Symbols.Add(new ProjectSymbolEntry
        {
            Id = GetSymbolId(symbol),
            Name = symbol.Name,
            QualifiedName = symbol.ToDisplayString(QualifiedDisplayFormat),
            Kind = GetSymbolKind(symbol),
            Accessibility = symbol.DeclaredAccessibility.ToString(),
            Namespace = symbol.ContainingNamespace?.IsGlobalNamespace == false
                ? symbol.ContainingNamespace.ToDisplayString()
                : string.Empty,
            ContainingType = containingType,
            ReturnType = method?.ReturnType.ToDisplayString(QualifiedDisplayFormat) ??
                         property?.Type.ToDisplayString(QualifiedDisplayFormat),
            ParameterTypes = method?.Parameters.Select(parameter => parameter.Type.ToDisplayString(QualifiedDisplayFormat)).ToList() ?? [],
            BaseTypes = namedType is null ? [] : EnumerateBaseTypes(namedType).ToList(),
            Interfaces = namedType?.AllInterfaces.Select(item => item.ToDisplayString(QualifiedDisplayFormat)).Distinct().ToList() ?? [],
            RelativePath = NormalizePath(location.Path),
            Line = location.StartLinePosition.Line + 1,
            IsTestSymbol = IsTestSymbol(symbol, location.Path)
        });
    }

    private static IEnumerable<string> EnumerateBaseTypes(INamedTypeSymbol type)
    {
        for (var current = type.BaseType; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
            yield return current.ToDisplayString(QualifiedDisplayFormat);
    }

    private static void AddReference(
        ProjectIndex index,
        SemanticModel model,
        SyntaxNode locationNode,
        SyntaxNode symbolNode,
        string kind,
        bool includeCallEdge,
        CancellationToken cancellationToken)
    {
        var target = ResolveSymbol(model.GetSymbolInfo(symbolNode, cancellationToken));
        if (target is null) return;

        var source = model.GetEnclosingSymbol(locationNode.SpanStart, cancellationToken);
        var lineSpan = locationNode.GetLocation().GetLineSpan();
        index.SymbolReferences.Add(new ProjectSymbolReference
        {
            SourceSymbolId = source is null ? string.Empty : GetSymbolId(source),
            TargetSymbolId = GetSymbolId(target),
            TargetQualifiedName = target.ToDisplayString(QualifiedDisplayFormat),
            ReferenceKind = kind,
            RelativePath = NormalizePath(lineSpan.Path),
            Line = lineSpan.StartLinePosition.Line + 1
        });

        if (!includeCallEdge || source is null) return;
        index.CallGraph.Add(new ProjectCallEdge
        {
            CallerSymbolId = GetSymbolId(source),
            CallerQualifiedName = source.ToDisplayString(QualifiedDisplayFormat),
            CalleeSymbolId = GetSymbolId(target),
            CalleeQualifiedName = target.ToDisplayString(QualifiedDisplayFormat),
            RelativePath = NormalizePath(lineSpan.Path),
            Line = lineSpan.StartLinePosition.Line + 1
        });
    }

    private static void AddTypeReference(ProjectIndex index, SemanticModel model, TypeSyntax typeSyntax, CancellationToken cancellationToken)
    {
        var target = model.GetTypeInfo(typeSyntax, cancellationToken).Type;
        if (target is null || target.TypeKind == TypeKind.Error) return;

        var source = model.GetEnclosingSymbol(typeSyntax.SpanStart, cancellationToken);
        var lineSpan = typeSyntax.GetLocation().GetLineSpan();
        var reference = new ProjectSymbolReference
        {
            SourceSymbolId = source is null ? string.Empty : GetSymbolId(source),
            TargetSymbolId = GetSymbolId(target),
            TargetQualifiedName = target.ToDisplayString(QualifiedDisplayFormat),
            ReferenceKind = "TypeUsage",
            RelativePath = NormalizePath(lineSpan.Path),
            Line = lineSpan.StartLinePosition.Line + 1
        };

        // 同一类型语法经常包含嵌套 NameSyntax，只保留唯一引用以控制索引大小。
        if (!index.SymbolReferences.Any(item =>
                item.RelativePath.Equals(reference.RelativePath, StringComparison.OrdinalIgnoreCase) &&
                item.Line == reference.Line &&
                item.SourceSymbolId == reference.SourceSymbolId &&
                item.TargetSymbolId == reference.TargetSymbolId &&
                item.ReferenceKind == reference.ReferenceKind))
            index.SymbolReferences.Add(reference);
    }

    private static ISymbol? ResolveSymbol(SymbolInfo info) =>
        info.Symbol ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null);

    private static string GetSymbolId(ISymbol symbol) =>
        symbol.GetDocumentationCommentId() ?? symbol.ToDisplayString(QualifiedDisplayFormat);

    private static string GetSymbolKind(ISymbol symbol) => symbol switch
    {
        INamedTypeSymbol type => type.TypeKind.ToString(),
        IMethodSymbol method => method.MethodKind.ToString(),
        _ => symbol.Kind.ToString()
    };

    private static bool IsTestSymbol(ISymbol symbol, string path)
    {
        if (path.Contains("test", StringComparison.OrdinalIgnoreCase)) return true;
        return symbol.GetAttributes().Any(attribute =>
            attribute.AttributeClass?.Name is "FactAttribute" or "TheoryAttribute" or "TestAttribute" or "TestMethodAttribute");
    }

    private static ImmutableArray<MetadataReference> CreatePlatformReferencesCore()
    {
        var trustedAssemblies = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (string.IsNullOrWhiteSpace(trustedAssemblies)) return [];

        return trustedAssemblies.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => MetadataReference.CreateFromFile(path))
            .ToImmutableArray<MetadataReference>();
    }

    private static void BuildProjectDependencyGraph(ProjectIndex index)
    {
        foreach (var projectFile in index.Files.Where(file => !file.IsSensitive && file.Extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                // Repository project XML is untrusted data, never an entity or DTD source.
                // Keep parsing within the already-admitted text and do not resolve resources.
                using var text = new StringReader(projectFile.Content);
                using var reader = XmlReader.Create(text, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    IgnoreWhitespace = true, // Match XDocument.Parse with LoadOptions.None.
                    MaxCharactersInDocument = Math.Max(1, projectFile.Content.Length)
                });
                var document = XDocument.Load(reader, LoadOptions.None);
                var descriptor = new ProjectDescriptor
                {
                    Name = Path.GetFileNameWithoutExtension(projectFile.RelativePath),
                    RelativePath = projectFile.RelativePath,
                    TargetFrameworks = ReadTargetFrameworks(document),
                    ProjectReferences = document.Descendants()
                        .Where(element => element.Name.LocalName == "ProjectReference")
                        .Select(element => NormalizeProjectReference(index.ProjectPath, projectFile.RelativePath, element.Attribute("Include")?.Value))
                        .Where(value => !string.IsNullOrWhiteSpace(value))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                    PackageReferences = document.Descendants()
                        .Where(element => element.Name.LocalName == "PackageReference")
                        .Select(element => new PackageReferenceEntry
                        {
                            Name = element.Attribute("Include")?.Value ?? element.Attribute("Update")?.Value ?? string.Empty,
                            Version = element.Attribute("Version")?.Value ??
                                      element.Elements().FirstOrDefault(child => child.Name.LocalName == "Version")?.Value ?? string.Empty
                        })
                        .Where(reference => !string.IsNullOrWhiteSpace(reference.Name))
                        .ToList()
                };
                index.Projects.Add(descriptor);
            }
            catch (Exception exception) when (exception is System.Xml.XmlException or InvalidOperationException)
            {
                // Parser messages may echo repository-controlled names, values or locations.
                AddDiagnostic(index, "Warning", "INDEX002",
                    "Project XML was rejected by the safe dependency parser.", projectFile.RelativePath, null);
            }
        }
    }

    private static List<string> ReadTargetFrameworks(XDocument document)
    {
        return document.Descendants()
            .Where(element => element.Name.LocalName is "TargetFramework" or "TargetFrameworks")
            .SelectMany(element => element.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string NormalizeProjectReference(string root, string projectRelativePath, string? include)
    {
        if (string.IsNullOrWhiteSpace(include)) return string.Empty;
        var projectDirectory = Path.GetDirectoryName(Path.Combine(root, projectRelativePath)) ?? root;
        // MSBuild Include accepts both separators; resolve dot segments only after translating
        // that logical path. Do not rewrite root: backslashes can be literal Unix directory names.
        var includePath = include.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(projectDirectory, includePath));
        return Path.GetRelativePath(root, fullPath).Replace('\\', '/');
    }

    private static void AddDiagnostic(ProjectIndex index, string severity, string id, string message, string? path, int? line)
    {
        index.Diagnostics.Add(new ProjectIndexDiagnostic
        {
            Severity = severity,
            Id = id,
            Message = message,
            RelativePath = path,
            Line = line
        });
    }

    private static string NormalizePath(string path) => path.Replace('\\', '/');
}

