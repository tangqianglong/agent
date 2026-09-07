using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.Infrastructure.Agents;

public sealed class DeveloperActionValidator
{
    public void Validate(DeveloperAction action, DeveloperSession session, DeveloperExecutionBudget budget, IReadOnlyCollection<string> allowedPaths)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (session.Round >= budget.MaxRounds) throw new InvalidOperationException("Developer 工具轮数已达到硬上限。");
        switch (action)
        {
            case SearchTextAction value:
                Require(value.Query, "SearchText.query");
                if (session.Searches >= budget.MaxSearches) throw new InvalidOperationException("搜索次数已达到硬上限。");
                break;
            case ListFilesAction:
                if (session.Searches >= budget.MaxSearches) throw new InvalidOperationException("文件枚举次数已达到搜索硬上限。");
                break;
            case ReadFileAction value:
                ValidateRelativePath(value.FilePath);
                if (session.ReadFiles >= budget.MaxReadFiles) throw new InvalidOperationException("读取文件数已达到硬上限。");
                break;
            case ReadFileRangeAction value:
                ValidateRelativePath(value.FilePath);
                if (value.StartLine < 1 || value.EndLine < value.StartLine || value.EndLine - value.StartLine > 2000) Reject("ReadFileRange 行范围非法或过大。");
                if (session.ReadFiles >= budget.MaxReadFiles) throw new InvalidOperationException("读取文件数已达到硬上限。");
                break;
            case FindSymbolAction value:
                Require(value.Query, "FindSymbol.query");
                if (session.Searches >= budget.MaxSearches) throw new InvalidOperationException("搜索次数已达到硬上限。");
                break;
            case FindReferencesAction value:
                Require(value.SymbolId, "FindReferences.symbolId");
                if (session.Searches >= budget.MaxSearches) throw new InvalidOperationException("搜索次数已达到硬上限。");
                break;
            case InspectProjectAction value:
                if (!string.IsNullOrWhiteSpace(value.ProjectPath)) ValidateRelativePath(value.ProjectPath);
                if (session.Searches >= budget.MaxSearches) throw new InvalidOperationException("检查次数已达到硬上限。");
                break;
            case ApplyTextEditsAction value:
                if (session.Writes >= budget.MaxWrites) throw new InvalidOperationException("写入次数已达到硬上限。");
                if (value.Edits.Count is < 1 or > AgentOptions.MaximumTextEditsPerAction) Reject("单轮 TextEdit 数量必须在 1..50。");
                foreach (var edit in value.Edits) ValidateWritePath(edit.FilePath, allowedPaths);
                break;
            case BuildAction:
                if (session.Builds >= budget.MaxBuilds) throw new InvalidOperationException("构建次数已达到硬上限。");
                break;
            case TestAction value:
                if (!string.IsNullOrWhiteSpace(value.ProjectPath)) ValidateRelativePath(value.ProjectPath);
                if (session.Tests >= budget.MaxTests) throw new InvalidOperationException("测试次数已达到硬上限。");
                break;
            case ReadTeamMessagesAction value:
                if (value.AfterSequence < 0 || value.Limit is < 1 or > 100) Reject("ReadTeamMessages 参数非法。");
                if (session.TeamMessages >= budget.MaxTeamMessages) throw new InvalidOperationException("团队消息操作次数已达到硬上限。");
                break;
            case SendTeamMessageAction value:
                Require(value.Content, "SendTeamMessage.content");
                if (value.Content.Length > 4_000) Reject("团队消息不能超过 4000 个字符。");
                if (value.RecipientRole?.Length > 100) Reject("RecipientRole 不能超过 100 个字符。");
                if (session.TeamMessages >= budget.MaxTeamMessages) throw new InvalidOperationException("团队消息操作次数已达到硬上限。");
                break;
            case FinishAction:
            case GetDiffAction:
            case AbortAction:
                break;
            default:
                throw new InvalidOperationException($"未知 DeveloperAction：{action.GetType().Name}");
        }
    }

    private static void ValidateWritePath(string path, IReadOnlyCollection<string> allowedPaths)
    {
        var normalized = ValidateRelativePath(path);
        if (!GlobMatcher.IsMatch(normalized, allowedPaths))
            Reject($"PATH_OUTSIDE_ALLOWED_PATHS: 写入路径超出 AllowedPaths：{path}");
    }

    private static string ValidateRelativePath(string path)
    {
        // Tool paths are portable protocol values: C:foo is drive-relative, not workspace-relative.
        // Reject foreign roots before normalization; never turn a rooted path into a relative one.
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) ||
            path[0] is '/' or '\\' ||
            (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':'))
            Reject("RELATIVE_PATH_REQUIRED: 工具路径必须是相对项目根目录的路径，禁止盘符、根路径或工作区绝对路径。");
        var normalized = path.Replace('\\', '/');
        if (normalized.Split('/').Any(x => x is "" or "." or ".."))
            Reject($"INVALID_RELATIVE_PATH: 工具路径包含非法片段：{path}");
        return normalized;
    }

    private static void Require(string value, string field)
    {
        if (string.IsNullOrWhiteSpace(value)) Reject($"{field} 不能为空。");
    }

    private static void Reject(string message) => throw new DeveloperActionRejectedException(message);
}

public sealed class DeveloperActionRejectedException(string message) : InvalidOperationException(message);


