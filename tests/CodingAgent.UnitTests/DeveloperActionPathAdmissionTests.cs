using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class DeveloperActionPathAdmissionTests
{
    public static IEnumerable<object[]> RootedPaths()
    {
        string[] paths = [
            @"C:\outside.cs", "c:/outside.cs", @"C:outside.cs", "c:",
            "/outside.cs", "/", @"\outside.cs", @"\",
            @"\\server\share\outside.cs", "//server/share/outside.cs",
            @"\\?\C:\outside.cs", @"\\?\UNC\server\share\outside.cs",
            @"\\.\C:\outside.cs", @"\??\C:\outside.cs"
        ];
        for (var kind = 0; kind < 7; kind++)
            foreach (var path in paths) yield return [kind, path];
    }

    public static IEnumerable<object[]> RelativePaths()
    {
        string[] paths = ["src/File.cs", @"src\File.cs", @"src/tests\File.cs", "src/测试 file.cs"];
        for (var kind = 0; kind < 7; kind++)
            foreach (var path in paths) yield return [kind, path];
    }

    public static IEnumerable<object[]> InvalidFragments()
    {
        string[] paths = ["./src/File.cs", "src/../File.cs", @"src\..\File.cs", "src//File.cs"];
        for (var kind = 0; kind < 7; kind++)
            foreach (var path in paths) yield return [kind, path];
    }

    public static IEnumerable<object[]> RequiredEmptyPaths()
    {
        foreach (var kind in new[] { 0, 1, 4, 5, 6 })
            foreach (var path in new[] { "", " ", "\t" }) yield return [kind, path];
    }

    public static IEnumerable<object[]> OptionalEmptyPaths()
    {
        foreach (var kind in new[] { 2, 3 })
            foreach (var path in new string?[] { null, "", " " }) yield return [kind, path!];
    }

    [Theory, MemberData(nameof(RootedPaths))]
    public void AllPathActions_RejectPortableRootsEvenWithUnrestrictedWriteGlob(int kind, string path)
    {
        var action = CreateAction(kind, path);
        var error = Assert.Throws<DeveloperActionRejectedException>(() => Validate(action, "**"));
        Assert.StartsWith("RELATIVE_PATH_REQUIRED:", error.Message, StringComparison.Ordinal);
        Assert.Equal(path, GetPath(action));
    }

    [Theory, MemberData(nameof(RelativePaths))]
    public void AllPathActions_AcceptRelativeSeparatorsWithoutRewritingActionPayload(int kind, string path)
    {
        var action = CreateAction(kind, path);
        Validate(action, "src/**");
        Assert.Equal(path, GetPath(action));
    }

    [Theory, MemberData(nameof(InvalidFragments))]
    public void AllPathActions_StillRejectTraversalAndEmptyFragments(int kind, string path)
    {
        var error = Assert.Throws<DeveloperActionRejectedException>(() => Validate(CreateAction(kind, path), "**"));
        Assert.StartsWith("INVALID_RELATIVE_PATH:", error.Message, StringComparison.Ordinal);
    }

    [Theory, MemberData(nameof(RequiredEmptyPaths))]
    public void RequiredPaths_StillRejectBlankInput(int kind, string path)
    {
        var error = Assert.Throws<DeveloperActionRejectedException>(() => Validate(CreateAction(kind, path), "**"));
        Assert.StartsWith("RELATIVE_PATH_REQUIRED:", error.Message, StringComparison.Ordinal);
    }

    [Theory, MemberData(nameof(OptionalEmptyPaths))]
    public void OptionalProjectPaths_PreserveNoProjectSelection(int kind, string? path)
    {
        var action = CreateAction(kind, path!);
        Validate(action, "**");
        Assert.Equal(path, GetPath(action));
    }

    [Theory, InlineData(4), InlineData(5), InlineData(6)]
    public void EditOperations_StillEnforceAllowedPathsAfterSeparatorNormalization(int kind)
    {
        var error = Assert.Throws<DeveloperActionRejectedException>(() => Validate(CreateAction(kind, @"private\File.cs"), "src/**"));
        Assert.StartsWith("PATH_OUTSIDE_ALLOWED_PATHS:", error.Message, StringComparison.Ordinal);
    }

    [Theory, InlineData(4), InlineData(5), InlineData(6)]
    public void EditBatch_RejectsForeignRootAfterAValidFirstEdit(int kind)
    {
        var action = (ApplyTextEditsAction)CreateAction(kind, "src/Allowed.cs");
        action.Edits.Add(new TextEdit { FilePath = @"C:outside.cs", Operation = action.Edits[0].Operation });
        var error = Assert.Throws<DeveloperActionRejectedException>(() => Validate(action, "**"));
        Assert.StartsWith("RELATIVE_PATH_REQUIRED:", error.Message, StringComparison.Ordinal);
        Assert.Equal("src/Allowed.cs", action.Edits[0].FilePath);
        Assert.Equal(@"C:outside.cs", action.Edits[1].FilePath);
    }

    [Fact]
    public void PortableRootsAreRejectedBeforeNormalizationWithoutStrippingOrMutatingPaths()
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
            "src", "CodingAgent.Infrastructure", "Agents", "DeveloperActionValidator.cs"));
        var start = source.IndexOf("private static string ValidateRelativePath(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = source.IndexOf("private static void Require(", start, StringComparison.Ordinal);
        Assert.True(end > start);
        var method = source[start..end];
        const string leadingRoot = "path[0] is '/' or '\\\\'";
        const string drivePrefix = "path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':'";
        Assert.Contains(leadingRoot, method, StringComparison.Ordinal);
        Assert.Contains(drivePrefix, method, StringComparison.Ordinal);
        Assert.Contains("Path.IsPathRooted(path)", method, StringComparison.Ordinal);
        var rejection = method.IndexOf("Reject(\"RELATIVE_PATH_REQUIRED:", StringComparison.Ordinal);
        var normalization = method.IndexOf("var normalized = path.Replace(", StringComparison.Ordinal);
        Assert.True(rejection > method.IndexOf(leadingRoot, StringComparison.Ordinal));
        Assert.True(rejection > method.IndexOf(drivePrefix, StringComparison.Ordinal));
        Assert.True(normalization > rejection);
        Assert.DoesNotContain("TrimStart", method, StringComparison.Ordinal);
        Assert.DoesNotContain("Path.GetFullPath", method, StringComparison.Ordinal);
        Assert.DoesNotContain("catch", method, StringComparison.Ordinal);
    }

    internal static DeveloperAction CreateAction(int kind, string path) => kind switch
    {
        0 => new ReadFileAction { FilePath = path },
        1 => new ReadFileRangeAction { FilePath = path, StartLine = 1, EndLine = 2 },
        2 => new InspectProjectAction { ProjectPath = path },
        3 => new TestAction { ProjectPath = path },
        4 or 5 or 6 => new ApplyTextEditsAction
        {
            Edits = [new TextEdit
            {
                FilePath = path,
                Operation = kind == 4 ? PatchOperation.Create : kind == 5 ? PatchOperation.Update : PatchOperation.Delete,
                ExpectedFileHash = kind == 4 ? null : "owned476-hash",
                OldText = kind == 4 ? null : "old",
                Replacement = kind == 6 ? null : "public class Owned476 {}"
            }]
        },
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string? GetPath(DeveloperAction action) => action switch
    {
        ReadFileAction value => value.FilePath,
        ReadFileRangeAction value => value.FilePath,
        InspectProjectAction value => value.ProjectPath,
        TestAction value => value.ProjectPath,
        ApplyTextEditsAction value => Assert.Single(value.Edits).FilePath,
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    private static void Validate(DeveloperAction action, string pattern) =>
        new DeveloperActionValidator().Validate(action, new DeveloperSession(), new DeveloperExecutionBudget(), [pattern]);
}
