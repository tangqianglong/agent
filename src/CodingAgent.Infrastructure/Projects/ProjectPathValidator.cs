using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;

namespace CodingAgent.Infrastructure.Projects;

/// <summary>集中执行路径规范化、允许根目录和链接穿越检查。</summary>
public sealed class ProjectPathValidator(AgentSecurityOptions options) : IProjectPathValidator
{
    private readonly string[] _allowedRoots = options.AllowedWorkspaceRoots
        .Where(x => !string.IsNullOrWhiteSpace(x))
        .Select(Path.GetFullPath)
        .ToArray();

    public string ValidateAndNormalize(string projectPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        if (_allowedRoots.Length == 0)
            throw new InvalidOperationException("未配置 AgentSecurity:AllowedWorkspaceRoots，出于安全原因拒绝访问文件系统。");

        var normalized = Path.GetFullPath(projectPath);
        var allowedRoot = _allowedRoots.FirstOrDefault(root => SafePathGuard.IsContained(normalized, root));
        if (allowedRoot is null)
            throw new UnauthorizedAccessException($"项目路径不在允许的工作区根目录中：{normalized}");

        SensitiveFilePolicy.EnsureProjectRootAllowedForModelRead(normalized);
        var validatedAllowedRoot = SafePathGuard.ValidateExistingDirectory(allowedRoot);
        SafePathGuard.EnsureContainedPath(validatedAllowedRoot, normalized, targetMustExist: true);
        return SafePathGuard.ValidateExistingDirectory(normalized);
    }

    public string ResolveContainedPath(string projectPath, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        if (Path.IsPathRooted(relativePath)) throw new UnauthorizedAccessException("文件路径必须是相对路径。");

        var root = ValidateAndNormalize(projectPath);
        var target = Path.GetFullPath(Path.Combine(root, relativePath));
        if (!SafePathGuard.IsContained(target, root)) throw new UnauthorizedAccessException($"路径越界：{relativePath}");
        SafePathGuard.EnsureContainedPath(root, target, targetMustExist: false);
        return target;
    }
}
