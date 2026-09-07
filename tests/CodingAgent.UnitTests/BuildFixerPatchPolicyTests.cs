using CodingAgent.Application.Orchestration;
using CodingAgent.Domain.Models;

namespace CodingAgent.UnitTests;

public sealed class BuildFixerPatchPolicyTests
{
    [Theory]
    [MemberData(nameof(SuspiciousPatches))]
    public void BuildFixer_RejectsTestWeakening(string relative, PatchOperation operation, string oldText, string? newText, string expectedMessage)
    {
        var step = new TaskStep { RequiredRole = "BuildFixer" };
        var source = new ProjectFileEntry { RelativePath = relative, Content = oldText, ContentHash = "HASH" };
        var patch = new FilePatch
        {
            FilePath = relative,
            Operation = operation,
            OriginalContent = oldText,
            OriginalContentHash = "HASH",
            NewContent = newText
        };

        var error = Assert.Throws<InvalidOperationException>(() => AgentOrchestrator.ValidateTestIntegrity(step, relative, patch, source));

        Assert.Contains(expectedMessage, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildFixer_AllowsRealAssertionFixWithoutWeakeningTests()
    {
        const string oldText = "[Fact] public void Adds() { Assert.Equal(3, Add(1, 1)); }";
        const string newText = "[Fact] public void Adds() { Assert.Equal(2, Add(1, 1)); }";
        var step = new TaskStep { RequiredRole = "BuildFixer" };
        var source = new ProjectFileEntry { RelativePath = "tests/MathChecks.cs", Content = oldText };
        var patch = new FilePatch { FilePath = source.RelativePath, Operation = PatchOperation.Update, OriginalContent = oldText, NewContent = newText };

        AgentOrchestrator.ValidateTestIntegrity(step, source.RelativePath, patch, source);
    }

    public static IEnumerable<object?[]> SuspiciousPatches()
    {
        yield return ["tests/MathChecks.cs", PatchOperation.Delete, "[Fact] public void Adds() {}", null, "禁止删除"];
        yield return ["tests/MathChecks.cs", PatchOperation.Update, "[Fact] public void Adds() {}", "[Fact(Skip = \"broken\")] public void Adds() {}", "Skip/Ignore"];
        yield return ["tests/MathChecks.cs", PatchOperation.Update, "[Fact] public void Adds() { Assert.Equal(2, value); }", "[Fact] public void Adds() { Assert.True(true); }", "无效断言"];
        yield return ["Checks.csproj", PatchOperation.Update, "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>", "<Project><PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup></Project>", "IsTestProject"];
        yield return ["App.csproj", PatchOperation.Update, "<Project />", "<Project><ItemGroup><Compile Remove=\"Tests/**/*.cs\" /></ItemGroup></Project>", "排除测试"];
        yield return ["Repo.sln", PatchOperation.Update, "Project(\"x\") = \"App\", \"App.csproj\"\nProject(\"x\") = \"Checks.Tests\", \"Checks.Tests.csproj\"", "Project(\"x\") = \"App\", \"App.csproj\"", "移除测试项目"];
        yield return ["Checks.csproj", PatchOperation.Update, "<PackageReference Include=\"Microsoft.NET.Test.Sdk\" />", "<Project />", "删除测试依赖"];
    }
}
