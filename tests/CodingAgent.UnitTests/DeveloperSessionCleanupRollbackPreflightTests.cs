using System.Diagnostics;
using System.Text;
using CodingAgent.DeveloperSessionCleanupPreflight;

namespace CodingAgent.UnitTests;

public sealed class DeveloperSessionCleanupRollbackPreflightTests
{
    private static readonly DateTimeOffset GeneratedAt =
        new(2026, 8, 22, 12, 0, 0, TimeSpan.Zero);

    public static TheoryData<string, DeveloperSessionCleanupRollbackPreflightIssueCode> Blockers =>
        new()
        {
            { "active", DeveloperSessionCleanupRollbackPreflightIssueCode.ActiveSessionEntries },
            { "quarantine", DeveloperSessionCleanupRollbackPreflightIssueCode.QuarantineEntries },
            { "pending", DeveloperSessionCleanupRollbackPreflightIssueCode.PendingCustodyRecords },
            { "processing", DeveloperSessionCleanupRollbackPreflightIssueCode.ProcessingCustodyRecords },
            { "settling", DeveloperSessionCleanupRollbackPreflightIssueCode.SettlingCustodyRecords },
            { "prepared", DeveloperSessionCleanupRollbackPreflightIssueCode.PreparedSettlementArtifacts },
            { "exhausted", DeveloperSessionCleanupRollbackPreflightIssueCode.ExhaustedCustodyRecords }
        };

    public static TheoryData<string> OpaqueCustodyPayloads =>
        new()
        {
            "not-json",
            "{\"schemaVersion\":999,\"future\":true}",
            "{\"schemaVersion\":2,\"contentSha256\":\"corrupt\"}"
        };

    public static TheoryData<string> UnknownArtifacts =>
        new()
        {
            "cleanup-file",
            "cleanup-directory",
            "state-file",
            "state-directory"
        };

    public static TheoryData<string, byte[]> InvalidCursors =>
        new()
        {
            { "pending-scan.cursor", [] },
            { "pending-scan.cursor", [0xff, 0xfe] },
            {
                "pending-scan.cursor",
                Encoding.UTF8.GetBytes(new string('x',
                    DeveloperSessionCleanupRollbackPreflightLimits.MaximumPendingCursorBytes + 1))
            },
            { "processing-scan.cursor", Encoding.UTF8.GetBytes("nested/leaf") },
            { "processing-scan.cursor", Encoding.UTF8.GetBytes("nested\\leaf") },
            { "processing-scan.cursor", Encoding.UTF8.GetBytes("leaf\u007f") },
            { "processing-scan.cursor", Encoding.UTF8.GetBytes("..") },
            { "processing-scan.cursor", [0xef, 0xbb, 0xbf, 0x61] }
        };

    [Fact]
    public async Task EmptyWorkspaceRoot_IsCleanAndDoesNotCreateAdministrativeDirectories()
    {
        using var temporary = new TemporaryDirectory();

        var report = await ScanAsync(temporary.Root);

        Assert.True(report.ScanCompleted);
        Assert.True(report.StableSnapshot);
        Assert.Equal(GeneratedAt, report.GeneratedAtUtc);
        Assert.Equal(
            DeveloperSessionCleanupRollbackPreflightReportProtocol.CurrentSchemaVersion,
            report.SchemaVersion);
        Assert.Equal(0, report.EntriesScanned);
        Assert.Empty(report.Issues);
        Assert.Empty(Directory.EnumerateFileSystemEntries(temporary.Root));
    }

    [Fact]
    public async Task MissingWorkspaceRoot_IsIncomplete()
    {
        using var temporary = new TemporaryDirectory();
        var missing = Path.Combine(temporary.Root, "missing");

        var exception = await Assert.ThrowsAsync<DeveloperSessionCleanupRollbackScanException>(
            () => ScanAsync(missing));

        Assert.Equal(
            DeveloperSessionCleanupRollbackScanFailureCode.WorkspaceRootMissing,
            exception.FailureCode);
        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public async Task WorkspaceRootFile_IsRejected()
    {
        using var temporary = new TemporaryDirectory();
        var file = Path.Combine(temporary.Root, "workspace-file");
        await File.WriteAllTextAsync(file, "not a directory");

        var exception = await Assert.ThrowsAsync<DeveloperSessionCleanupRollbackScanException>(
            () => ScanAsync(file));

        Assert.Equal(
            DeveloperSessionCleanupRollbackScanFailureCode.UnsafeWorkspaceRoot,
            exception.FailureCode);
    }

    [Fact]
    public async Task WorkspaceRootReparsePoint_IsRejected()
    {
        using var temporary = new TemporaryDirectory();
        var target = Path.Combine(temporary.Root, "target");
        var link = Path.Combine(temporary.Root, "workspace-link");
        Directory.CreateDirectory(target);
        CreateDirectoryReparsePoint(link, target);

        try
        {
            var exception = await Assert.ThrowsAsync<DeveloperSessionCleanupRollbackScanException>(
                () => ScanAsync(link));

            Assert.Equal(
                DeveloperSessionCleanupRollbackScanFailureCode.UnsafeWorkspaceRoot,
                exception.FailureCode);
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Theory]
    [MemberData(nameof(Blockers))]
    public async Task KnownArtifact_BlocksRollback(
        string artifact,
        DeveloperSessionCleanupRollbackPreflightIssueCode expectedIssue)
    {
        using var temporary = new TemporaryDirectory();
        CreateKnownBlocker(temporary.Root, artifact);

        var report = await ScanAsync(temporary.Root);

        Assert.True(report.ScanCompleted);
        Assert.True(report.StableSnapshot);
        var issue = Assert.Single(report.Issues);
        Assert.Equal(expectedIssue, issue.Code);
        Assert.Equal(1, issue.Count);
    }

    [Theory]
    [MemberData(nameof(OpaqueCustodyPayloads))]
    public async Task CustodyJson_BlocksWithoutParsingOrTrustingItsPayload(string payload)
    {
        using var temporary = new TemporaryDirectory();
        var pending = CreateStateDirectory(temporary.Root, "pending");
        await File.WriteAllTextAsync(Path.Combine(pending, "opaque.json"), payload);

        var report = await ScanAsync(temporary.Root);

        Assert.Equal(1, report.PendingCustodyRecords);
        Assert.Equal(
            DeveloperSessionCleanupRollbackPreflightIssueCode.PendingCustodyRecords,
            Assert.Single(report.Issues).Code);
    }

    [Theory]
    [MemberData(nameof(UnknownArtifacts))]
    public async Task UnknownAdministrativeArtifact_BlocksRollback(string artifact)
    {
        using var temporary = new TemporaryDirectory();
        var cleanup = Path.Combine(temporary.Root, "developer-session-cleanup");
        Directory.CreateDirectory(cleanup);
        switch (artifact)
        {
            case "cleanup-file":
                await File.WriteAllTextAsync(Path.Combine(cleanup, "unknown.tmp"), "opaque");
                break;
            case "cleanup-directory":
                Directory.CreateDirectory(Path.Combine(cleanup, "unknown"));
                break;
            case "state-file":
                var pendingFileRoot = CreateStateDirectory(temporary.Root, "pending");
                await File.WriteAllTextAsync(Path.Combine(pendingFileRoot, "unknown.tmp"), "opaque");
                break;
            case "state-directory":
                var pendingDirectoryRoot = CreateStateDirectory(temporary.Root, "pending");
                Directory.CreateDirectory(Path.Combine(pendingDirectoryRoot, "nested"));
                break;
            default:
                throw new InvalidOperationException("Unknown test case.");
        }

        var report = await ScanAsync(temporary.Root);

        Assert.Equal(1, report.UnknownAdministrativeArtifacts);
        Assert.Equal(
            DeveloperSessionCleanupRollbackPreflightIssueCode.UnknownAdministrativeArtifacts,
            Assert.Single(report.Issues).Code);
    }

    [Fact]
    public async Task KnownCursorArtifacts_AreAllowedWhenStrictlyValid()
    {
        using var temporary = new TemporaryDirectory();
        var cleanup = Path.Combine(temporary.Root, "developer-session-cleanup");
        Directory.CreateDirectory(cleanup);
        await File.WriteAllTextAsync(
            Path.Combine(cleanup, "pending-scan.cursor"),
            $"{Guid.NewGuid():N}.json",
            new UTF8Encoding(false));
        foreach (var cursor in new[]
                 {
                     "processing-scan.cursor",
                     "settling-scan.cursor",
                     "prepared-scan.cursor",
                     "quarantine-scan.cursor"
                 })
        {
            await File.WriteAllTextAsync(
                Path.Combine(cleanup, cursor),
                "safe-leaf.json",
                new UTF8Encoding(false));
        }

        var report = await ScanAsync(temporary.Root);

        Assert.Equal(5, report.CursorArtifacts);
        Assert.Equal(0, report.InvalidCursorArtifacts);
        Assert.Empty(report.Issues);
    }

    [Theory]
    [MemberData(nameof(InvalidCursors))]
    public async Task MalformedOrUnsafeCursor_BlocksRollback(string cursorName, byte[] payload)
    {
        using var temporary = new TemporaryDirectory();
        var cleanup = Path.Combine(temporary.Root, "developer-session-cleanup");
        Directory.CreateDirectory(cleanup);
        await File.WriteAllBytesAsync(Path.Combine(cleanup, cursorName), payload);

        var report = await ScanAsync(temporary.Root);

        Assert.Equal(1, report.CursorArtifacts);
        Assert.Equal(1, report.InvalidCursorArtifacts);
        Assert.Equal(
            DeveloperSessionCleanupRollbackPreflightIssueCode.InvalidCursorArtifacts,
            Assert.Single(report.Issues).Code);
    }

    [Fact]
    public async Task EntryLimitExceeded_IsIncompleteWithoutUnboundedEnumeration()
    {
        using var temporary = new TemporaryDirectory();
        var sessions = Path.Combine(temporary.Root, "developer-sessions");
        Directory.CreateDirectory(sessions);
        await File.WriteAllTextAsync(Path.Combine(sessions, "one"), "1");
        await File.WriteAllTextAsync(Path.Combine(sessions, "two"), "2");

        var exception = await Assert.ThrowsAsync<DeveloperSessionCleanupRollbackScanException>(
            () => DeveloperSessionCleanupRollbackPreflightScanner.ScanAsync(
                Options(temporary.Root, maximumEntries: 1),
                new FixedTimeProvider(GeneratedAt)));

        Assert.Equal(
            DeveloperSessionCleanupRollbackScanFailureCode.EntryLimitExceeded,
            exception.FailureCode);
    }

    [Fact]
    public async Task MutationBetweenSnapshots_FailsClosedAsUnstable()
    {
        using var temporary = new TemporaryDirectory();

        var exception = await Assert.ThrowsAsync<DeveloperSessionCleanupRollbackScanException>(
            () => DeveloperSessionCleanupRollbackPreflightScanner.ScanCoreAsync(
                Options(temporary.Root),
                new FixedTimeProvider(GeneratedAt),
                CancellationToken.None,
                (snapshot, _) =>
                {
                    if (snapshot == 1)
                    {
                        var sessions = Path.Combine(temporary.Root, "developer-sessions");
                        Directory.CreateDirectory(sessions);
                        File.WriteAllText(Path.Combine(sessions, "sensitive-session-name"), "active");
                    }

                    return Task.CompletedTask;
                },
                static (_, _) => Task.CompletedTask));

        Assert.Equal(
            DeveloperSessionCleanupRollbackScanFailureCode.SnapshotChangedDuringScan,
            exception.FailureCode);
    }

    [Fact]
    public async Task ReparsePointInsideAdministrativeTree_IsRejected()
    {
        using var temporary = new TemporaryDirectory();
        var target = Path.Combine(temporary.Root, "target");
        var sessions = Path.Combine(temporary.Root, "developer-sessions");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(sessions);
        var link = Path.Combine(sessions, "session-link");
        CreateDirectoryReparsePoint(link, target);

        try
        {
            var exception = await Assert.ThrowsAsync<DeveloperSessionCleanupRollbackScanException>(
                () => ScanAsync(temporary.Root));

            Assert.Equal(
                DeveloperSessionCleanupRollbackScanFailureCode.UnsafeAdministrativeLayout,
                exception.FailureCode);
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    private static void CreateDirectoryReparsePoint(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("/d");
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("mklink");
        startInfo.ArgumentList.Add("/J");
        startInfo.ArgumentList.Add(link);
        startInfo.ArgumentList.Add(target);
        using var process = Process.Start(startInfo) ??
            throw new InvalidOperationException("Could not start junction creation helper.");
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Could not create test junction (exit code {process.ExitCode}).");
        }
    }

    private static Task<DeveloperSessionCleanupRollbackPreflightReport> ScanAsync(string root) =>
        DeveloperSessionCleanupRollbackPreflightScanner.ScanAsync(
            Options(root),
            new FixedTimeProvider(GeneratedAt));

    private static DeveloperSessionCleanupRollbackPreflightOptions Options(
        string root,
        int maximumEntries = 100) =>
        new(
            root,
            maximumEntries,
            TimeSpan.Zero,
            false,
            false);

    private static void CreateKnownBlocker(string root, string artifact)
    {
        switch (artifact)
        {
            case "active":
                Directory.CreateDirectory(Path.Combine(root, "developer-sessions", "session"));
                break;
            case "quarantine":
                Directory.CreateDirectory(
                    Path.Combine(root, "developer-session-quarantine", "orphan"));
                break;
            case "pending":
                File.WriteAllText(Path.Combine(CreateStateDirectory(root, "pending"), "item.json"), "opaque");
                break;
            case "processing":
                File.WriteAllText(Path.Combine(CreateStateDirectory(root, "processing"), "item.json"), "opaque");
                break;
            case "settling":
                File.WriteAllText(Path.Combine(CreateStateDirectory(root, "settling"), "item.json"), "opaque");
                break;
            case "prepared":
                File.WriteAllText(Path.Combine(CreateStateDirectory(root, "settling"), "item.prepared"), "opaque");
                break;
            case "exhausted":
                File.WriteAllText(Path.Combine(CreateStateDirectory(root, "exhausted"), "item.json"), "opaque");
                break;
            default:
                throw new InvalidOperationException("Unknown blocker test case.");
        }
    }

    private static string CreateStateDirectory(string root, string state)
    {
        var stateRoot = Path.Combine(root, "developer-session-cleanup", state);
        Directory.CreateDirectory(stateRoot);
        return stateRoot;
    }

    private sealed class FixedTimeProvider(DateTimeOffset nowUtc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => nowUtc;
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "coding-agent-cleanup-rollback-preflight-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Dispose()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }
}
