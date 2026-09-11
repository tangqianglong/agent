using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.Infrastructure.Tools;

public sealed class FileTool(IProjectPathValidator pathValidator, IProjectIndexer indexer, AgentOptions options) : IFileTool
{
    private static readonly IReadOnlySet<string> IgnoredDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    { "bin", "obj", ".git", ".vs", "node_modules", "TestResults", ".agent-workspaces", "coding-agent-workspaces" };

    public Task<IReadOnlyList<string>> ListFilesAsync(string projectPath, CancellationToken cancellationToken)
    {
        var root = pathValidator.ValidateAndNormalize(projectPath);
        var files = new List<string>(Math.Min(options.MaxWorkspaceFiles, 4_096));
        foreach (var file in SafeFileTree.EnumerateFiles(
                     root,
                     IgnoredDirectories,
                     options.MaxProjectTreeEntries,
                     cancellationToken))
        {
            if (SensitiveFilePolicy.IsSensitive(root, file)) continue;
            if (files.Count >= options.MaxWorkspaceFiles)
                throw new IOException("可列出的项目文件数量超过允许上限，已拒绝继续。");
            files.Add(Path.GetRelativePath(root, file).Replace('\\', '/'));
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<string>>(files);
    }

    public async Task<string> ReadFileAsync(string projectPath, string relativePath, CancellationToken cancellationToken)
    {
        var root = pathValidator.ValidateAndNormalize(projectPath);
        var target = pathValidator.ResolveContainedPath(root, relativePath);
        SensitiveFilePolicy.EnsureAllowedForModelRead(root, target);
        var file = await SafeFileAccess.ReadAllTextAsync(root, target, options.MaxIndexFileBytes, cancellationToken);
        if (file is null) throw CreateModelReadLimitException();
        SensitiveFilePolicy.EnsureContentAllowedForModelRead(file.Content);
        return file.Content;
    }

    public async Task<IReadOnlyList<ProjectSearchResult>> SearchFilesAsync(string projectPath, string query, int limit, CancellationToken cancellationToken)
    {
        // Reject query amplification before filesystem scanning or semantic index construction.
        ProjectSearchAdmission.ValidateAndTokenize(query, limit, cancellationToken);
        var root = pathValidator.ValidateAndNormalize(projectPath);
        cancellationToken.ThrowIfCancellationRequested();
        var index = await indexer.BuildIndexAsync(root, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var results = await indexer.SearchAsync(index, query, limit, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return results;
    }

    public async Task<string> ComputeFileHashAsync(string projectPath, string relativePath, CancellationToken cancellationToken)
    {
        var root = pathValidator.ValidateAndNormalize(projectPath);
        var target = pathValidator.ResolveContainedPath(root, relativePath);
        SensitiveFilePolicy.EnsureAllowedForModelRead(root, target);
        var file = await SafeFileAccess.ReadAllTextAsync(root, target, options.MaxIndexFileBytes, cancellationToken);
        if (file is null) throw CreateModelReadLimitException();
        SensitiveFilePolicy.EnsureContentAllowedForModelRead(file.Content);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(file.Content)));
    }

    private static IOException CreateModelReadLimitException() =>
        new("文件超过允许的模型读取大小限制，已拒绝读取。");
}
