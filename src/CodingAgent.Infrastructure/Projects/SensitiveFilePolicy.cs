namespace CodingAgent.Infrastructure.Projects;

/// <summary>识别不应被发送给模型、出现在文件列表或进入项目索引的凭据和密钥文件。</summary>
internal static class SensitiveFilePolicy
{
    // Shared with indexing: keep the existing heuristic consistent at every file-read boundary.
    private static readonly string[] SensitiveMarkers =
    ["api_key", "apikey", "api-key", "password", "clientsecret", "client_secret", "privatekey", "access_token", "refresh_token",
        // Armor uses a space in PRIVATE KEY, unlike the legacy privatekey marker.
        // Match the label suffix for algorithm/encryption variants and BEGIN/END-only
        // fragments. Admission must not depend on a filename or successful key decoding.
        "private key-----", "private key block-----",
        // PuTTY PPK is not PEM: deny its versioned header even in renamed files,
        // encrypted keys or incomplete fragments, without parsing private material.
        "putty-user-key-file-"];

    public static bool ContainsSensitiveContent(string content) =>
        SensitiveMarkers.Any(marker => content.Contains(marker, StringComparison.OrdinalIgnoreCase));

    public static void EnsureContentAllowedForModelRead(string content)
    {
        if (ContainsSensitiveContent(content))
            throw new UnauthorizedAccessException("File content is sensitive and cannot be sent to the model.");
    }

    private static readonly IReadOnlySet<string> SensitiveExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    { ".pem", ".key", ".pfx", ".p12", ".ppk" };

    private static readonly IReadOnlySet<string> SensitiveFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // Git metadata is not model input: configs may carry authorization headers, and
        // a linked-worktree .git file can reveal private gitdir paths. Deny both forms.
        ".git", ".npmrc", ".pnpmrc", ".yarnrc", ".yarnrc.yml", ".netrc", ".git-credentials",
        // libpq standard password files use colon-delimited values without key labels.
        ".pgpass", "pgpass.conf",
        "nuget.config", "id_rsa", "id_ed25519", "credentials", "secrets",
        "credentials.json", "credentials.yml", "credentials.yaml", "credentials.xml", "credentials.toml", "credentials.ini",
        "secrets.json", "secrets.yml", "secrets.yaml", "secrets.xml", "secrets.toml", "secrets.ini",
        "application_default_credentials.json", "azureprofile.json", "accesstokens.json", "auth.json",
        "terraform.tfstate", "terraform.tfstate.backup"
    };

    private static readonly IReadOnlySet<string> SensitiveDirectoryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    { ".git", ".aws", ".azure", ".gcloud", ".kube", ".docker", ".oci", ".secrets", ".credentials", "secrets", "credentials" };

    public static void EnsureProjectRootAllowedForModelRead(string projectRoot)
    {
        // Relative file rules lose their reserved ancestor when callers rebase the project.
        // Check the full lexical ancestry, including ancestors above the workspace allowlist.
        for (var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
             directory is not null; directory = Path.GetDirectoryName(directory))
        {
            if (SensitiveDirectoryNames.Contains(Path.GetFileName(directory)))
                throw new UnauthorizedAccessException("Project root is inside a reserved metadata or credential directory.");
        }
    }

    public static bool IsSensitive(string projectRoot, string fullPath)
    {
        var normalizedRoot = Path.GetFullPath(projectRoot);
        var normalizedPath = Path.GetFullPath(fullPath);
        if (!SafePathGuard.IsContained(normalizedPath, normalizedRoot)) return true;

        var relativePath = Path.GetRelativePath(normalizedRoot, normalizedPath);
        return IsSensitiveRelativePath(relativePath);
    }

    public static bool IsSensitiveRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath)) return true;

        var segments = relativePath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, '/', '\\'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or "..")) return true;
        if (segments.Take(segments.Length - 1).Any(SensitiveDirectoryNames.Contains)) return true;

        var fileName = segments[^1];
        if (fileName.Equals(".env", StringComparison.OrdinalIgnoreCase) ||
            fileName.StartsWith(".env.", StringComparison.OrdinalIgnoreCase))
            return true;
        if (SensitiveExtensions.Contains(Path.GetExtension(fileName))) return true;
        if (SensitiveFileNames.Contains(fileName)) return true;

        if (fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
            (fileName.Contains("service-account", StringComparison.OrdinalIgnoreCase) ||
             fileName.Contains("service_account", StringComparison.OrdinalIgnoreCase) ||
             fileName.EndsWith("-credentials.json", StringComparison.OrdinalIgnoreCase) ||
             fileName.EndsWith("_credentials.json", StringComparison.OrdinalIgnoreCase) ||
             fileName.EndsWith("-secrets.json", StringComparison.OrdinalIgnoreCase) ||
             fileName.EndsWith("_secrets.json", StringComparison.OrdinalIgnoreCase)))
            return true;

        return false;
    }

    public static void EnsureAllowedForModelRead(string projectRoot, string fullPath)
    {
        if (IsSensitive(projectRoot, fullPath))
            throw new UnauthorizedAccessException("请求的文件属于敏感凭据类型，拒绝读取或发送给模型。");
    }
}
