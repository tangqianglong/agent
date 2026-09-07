namespace CodingAgent.Infrastructure.Projects;

/// <summary>枚举项目文件时拒绝遍历符号链接、目录连接点和其他 reparse point。</summary>
internal static class SafeFileTree
{
    internal const string EntryLimitExceededMessage =
        "项目文件树条目数量超过允许上限，已拒绝继续枚举。";

    public static IEnumerable<string> EnumerateFiles(
        string root,
        IReadOnlySet<string> ignoredDirectories,
        int maxEntries,
        CancellationToken cancellationToken = default,
        bool rejectLinks = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        var normalizedRoot = SafePathGuard.ValidateExistingDirectory(root);
        var pending = new Stack<string>();
        var observedEntries = 0;
        pending.Push(normalizedRoot);

        while (pending.TryPop(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            SafePathGuard.EnsureContainedPath(normalizedRoot, current, targetMustExist: true);
            if (SafePathGuard.IsReparsePoint(current))
                throw new UnauthorizedAccessException("目录枚举遇到符号链接、连接点或 reparse point，已拒绝继续。");

            List<string> entries = new(Math.Min(maxEntries - observedEntries, 4_096));
            IEnumerator<string> enumerator;
            try
            {
                enumerator = Directory.EnumerateFileSystemEntries(current, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = false,
                    IgnoreInaccessible = false,
                    ReturnSpecialDirectories = false,
                    AttributesToSkip = 0
                }).GetEnumerator();
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
            {
                throw CreateEnumerationException(exception);
            }

            using (enumerator)
            {
                while (MoveNext(enumerator))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (observedEntries >= maxEntries)
                        throw new IOException(EntryLimitExceededMessage);
                    observedEntries++;
                    entries.Add(enumerator.Current);
                }
            }

            // 目录可能在枚举期间被替换；消费结果前再次验证当前目录。
            SafePathGuard.EnsureContainedPath(normalizedRoot, current, targetMustExist: true);
            if (SafePathGuard.IsReparsePoint(current))
                throw new UnauthorizedAccessException("目录在枚举期间被替换为链接，已拒绝继续。");

            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var normalizedEntry = Path.GetFullPath(entry);
                if (!SafePathGuard.IsContained(normalizedEntry, normalizedRoot))
                    throw new UnauthorizedAccessException("目录枚举产生了项目根目录之外的路径，已拒绝继续。");

                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(normalizedEntry);
                }
                catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
                {
                    throw CreateEnumerationException(exception);
                }

                // 默认仍跳过链接；要求完整发现的调用方必须拒绝，而不能把链接当成空子树。
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    if (rejectLinks)
                        throw new UnauthorizedAccessException("目录枚举遇到链接条目，已拒绝继续。");
                    continue;
                }
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (!ignoredDirectories.Contains(Path.GetFileName(normalizedEntry))) pending.Push(normalizedEntry);
                    continue;
                }

                SafePathGuard.EnsureContainedPath(normalizedRoot, normalizedEntry, targetMustExist: true);
                yield return normalizedEntry;
            }
        }
    }

    internal static bool IsLink(string path, bool isDirectory)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if (isDirectory != ((attributes & FileAttributes.Directory) != 0)) return true;
            return (attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            throw CreateEnumerationException(exception);
        }
    }

    private static bool MoveNext(IEnumerator<string> enumerator)
    {
        try
        {
            return enumerator.MoveNext();
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            throw CreateEnumerationException(exception);
        }
    }

    private static Exception CreateEnumerationException(Exception inner) => inner switch
    {
        UnauthorizedAccessException => new UnauthorizedAccessException("无法安全枚举项目文件，已拒绝继续。", inner),
        _ => new IOException("无法安全枚举项目文件，已拒绝继续。", inner)
    };
}
