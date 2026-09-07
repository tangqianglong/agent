using System.Security;
using System.Security.Cryptography;
using System.Text;

namespace CodingAgent.DeveloperSessionCleanupPreflight;

public static class DeveloperSessionCleanupRollbackPreflightScanner
{
    private const string SessionsDirectoryName = "developer-sessions";
    private const string QuarantineDirectoryName = "developer-session-quarantine";
    private const string CleanupDirectoryName = "developer-session-cleanup";
    private const string PendingDirectoryName = "pending";
    private const string ProcessingDirectoryName = "processing";
    private const string SettlingDirectoryName = "settling";
    private const string ExhaustedDirectoryName = "exhausted";
    private const string PendingCursorFileName = "pending-scan.cursor";
    private const string ProcessingCursorFileName = "processing-scan.cursor";
    private const string SettlingCursorFileName = "settling-scan.cursor";
    private const string PreparedCursorFileName = "prepared-scan.cursor";
    private const string QuarantineCursorFileName = "quarantine-scan.cursor";

    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    public static Task<DeveloperSessionCleanupRollbackPreflightReport> ScanAsync(
        DeveloperSessionCleanupRollbackPreflightOptions options,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default) =>
        ScanCoreAsync(options, timeProvider, cancellationToken, null, null);

    internal static async Task<DeveloperSessionCleanupRollbackPreflightReport> ScanCoreAsync(
        DeveloperSessionCleanupRollbackPreflightOptions options,
        TimeProvider? timeProvider,
        CancellationToken cancellationToken,
        Func<int, CancellationToken, Task>? afterSnapshot,
        Func<TimeSpan, CancellationToken, Task>? delay)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);
        timeProvider ??= TimeProvider.System;
        delay ??= static (duration, token) => Task.Delay(duration, token);

        var generatedAtUtc = timeProvider.GetUtcNow();
        var first = await CaptureSnapshotAsync(options, cancellationToken);
        if (afterSnapshot is not null)
            await afterSnapshot(1, cancellationToken);

        if (options.StabilityDelay > TimeSpan.Zero)
            await delay(options.StabilityDelay, cancellationToken);

        var second = await CaptureSnapshotAsync(options, cancellationToken);
        if (afterSnapshot is not null)
            await afterSnapshot(2, cancellationToken);

        if (!CryptographicOperations.FixedTimeEquals(first.Fingerprint, second.Fingerprint))
        {
            throw new DeveloperSessionCleanupRollbackScanException(
                DeveloperSessionCleanupRollbackScanFailureCode.SnapshotChangedDuringScan);
        }

        return BuildReport(generatedAtUtc, second);
    }

    private static void ValidateOptions(DeveloperSessionCleanupRollbackPreflightOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.WorkspaceRoot) ||
            !Path.IsPathFullyQualified(options.WorkspaceRoot))
        {
            throw new DeveloperSessionCleanupRollbackScanException(
                DeveloperSessionCleanupRollbackScanFailureCode.UnsafeWorkspaceRoot);
        }

        if (options.MaximumEntries is < 1 or > DeveloperSessionCleanupRollbackPreflightLimits.MaximumAllowedEntries ||
            options.StabilityDelay < TimeSpan.Zero ||
            options.StabilityDelay > TimeSpan.FromMilliseconds(
                DeveloperSessionCleanupRollbackPreflightLimits.MaximumStabilityDelayMilliseconds))
        {
            throw new ArgumentOutOfRangeException(nameof(options));
        }
    }

    private static async Task<CleanupSnapshot> CaptureSnapshotAsync(
        DeveloperSessionCleanupRollbackPreflightOptions options,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string workspaceRoot;
        try
        {
            workspaceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.WorkspaceRoot));
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
        {
            throw new DeveloperSessionCleanupRollbackScanException(
                DeveloperSessionCleanupRollbackScanFailureCode.UnsafeWorkspaceRoot,
                exception);
        }

        EnsureWorkspaceRoot(workspaceRoot);
        var accumulator = new SnapshotAccumulator(options.MaximumEntries);

        await ScanBlockingRootAsync(
            Path.Combine(workspaceRoot, SessionsDirectoryName),
            "sessions",
            static snapshot => snapshot.ActiveSessionEntries++,
            accumulator,
            cancellationToken);
        await ScanBlockingRootAsync(
            Path.Combine(workspaceRoot, QuarantineDirectoryName),
            "quarantine",
            static snapshot => snapshot.QuarantineEntries++,
            accumulator,
            cancellationToken);
        await ScanCleanupRootAsync(
            Path.Combine(workspaceRoot, CleanupDirectoryName),
            accumulator,
            cancellationToken);

        return accumulator.ToSnapshot();
    }

    private static void EnsureWorkspaceRoot(string workspaceRoot)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(workspaceRoot);
        }
        catch (Exception exception) when (
            exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new DeveloperSessionCleanupRollbackScanException(
                DeveloperSessionCleanupRollbackScanFailureCode.WorkspaceRootMissing,
                exception);
        }
        catch (Exception exception) when (IsReadFailure(exception))
        {
            throw new DeveloperSessionCleanupRollbackScanException(
                DeveloperSessionCleanupRollbackScanFailureCode.EnumerationFailed,
                exception);
        }

        if ((attributes & FileAttributes.Directory) == 0 || IsUnsafeEntry(attributes))
        {
            throw new DeveloperSessionCleanupRollbackScanException(
                DeveloperSessionCleanupRollbackScanFailureCode.UnsafeWorkspaceRoot);
        }
    }

    private static async Task ScanBlockingRootAsync(
        string rootPath,
        string category,
        Action<SnapshotAccumulator> countEntry,
        SnapshotAccumulator accumulator,
        CancellationToken cancellationToken)
    {
        var state = TryReadAdministrativeDirectory(rootPath);
        accumulator.AddDescriptor($"root:{category}:{state.Exists}:{state.LastWriteTicks}");
        if (!state.Exists)
            return;

        foreach (var entry in EnumerateTopLevel(rootPath, accumulator, cancellationToken))
        {
            var metadata = ReadEntryMetadata(entry);
            EnsureSafeAdministrativeEntry(metadata.Attributes);
            countEntry(accumulator);
            accumulator.AddDescriptor(DescribeEntry(category, entry, metadata));
        }

        await Task.CompletedTask;
    }

    private static async Task ScanCleanupRootAsync(
        string cleanupRoot,
        SnapshotAccumulator accumulator,
        CancellationToken cancellationToken)
    {
        var cleanupState = TryReadAdministrativeDirectory(cleanupRoot);
        accumulator.AddDescriptor(
            $"root:cleanup:{cleanupState.Exists}:{cleanupState.LastWriteTicks}");
        if (!cleanupState.Exists)
            return;

        var stateDirectories = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in EnumerateTopLevel(cleanupRoot, accumulator, cancellationToken))
        {
            var leaf = Path.GetFileName(entry);
            var metadata = ReadEntryMetadata(entry);
            EnsureSafeAdministrativeEntry(metadata.Attributes);
            accumulator.AddDescriptor(DescribeEntry("cleanup", entry, metadata));

            if (IsStateDirectoryName(leaf))
            {
                if (!metadata.IsDirectory)
                    ThrowUnsafeLayout();
                stateDirectories.Add(leaf, entry);
                continue;
            }

            if (TryGetCursorLimit(leaf, out var cursorLimit, out var pendingCursor))
            {
                if (metadata.IsDirectory)
                    ThrowUnsafeLayout();
                accumulator.CursorArtifacts++;
                var cursor = await ReadBoundedFileAsync(entry, cursorLimit, cancellationToken);
                accumulator.AddDescriptor(
                    $"cursor:{leaf}:{cursor.IsOversized}:{Convert.ToHexString(SHA256.HashData(cursor.Bytes))}");
                if (!IsValidCursor(cursor, pendingCursor))
                    accumulator.InvalidCursorArtifacts++;
                continue;
            }

            accumulator.UnknownAdministrativeArtifacts++;
        }

        foreach (var stateDirectory in stateDirectories.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            await ScanStateDirectoryAsync(
                stateDirectory.Key,
                stateDirectory.Value,
                accumulator,
                cancellationToken);
        }
    }

    private static async Task ScanStateDirectoryAsync(
        string stateName,
        string statePath,
        SnapshotAccumulator accumulator,
        CancellationToken cancellationToken)
    {
        foreach (var entry in EnumerateTopLevel(statePath, accumulator, cancellationToken))
        {
            var metadata = ReadEntryMetadata(entry);
            EnsureSafeAdministrativeEntry(metadata.Attributes);
            accumulator.AddDescriptor(DescribeEntry($"state:{stateName}", entry, metadata));

            if (metadata.IsDirectory)
            {
                accumulator.UnknownAdministrativeArtifacts++;
                continue;
            }

            var leaf = Path.GetFileName(entry);
            if (stateName == SettlingDirectoryName &&
                leaf.EndsWith(".prepared", StringComparison.Ordinal))
            {
                accumulator.PreparedSettlementArtifacts++;
                continue;
            }

            if (!leaf.EndsWith(".json", StringComparison.Ordinal))
            {
                accumulator.UnknownAdministrativeArtifacts++;
                continue;
            }

            switch (stateName)
            {
                case PendingDirectoryName:
                    accumulator.PendingCustodyRecords++;
                    break;
                case ProcessingDirectoryName:
                    accumulator.ProcessingCustodyRecords++;
                    break;
                case SettlingDirectoryName:
                    accumulator.SettlingCustodyRecords++;
                    break;
                case ExhaustedDirectoryName:
                    accumulator.ExhaustedCustodyRecords++;
                    break;
                default:
                    accumulator.UnknownAdministrativeArtifacts++;
                    break;
            }
        }

        await Task.CompletedTask;
    }

    private static AdministrativeDirectoryState TryReadAdministrativeDirectory(string path)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (Exception exception) when (
            exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return new AdministrativeDirectoryState(false, 0);
        }
        catch (Exception exception) when (IsReadFailure(exception))
        {
            throw new DeveloperSessionCleanupRollbackScanException(
                DeveloperSessionCleanupRollbackScanFailureCode.EnumerationFailed,
                exception);
        }

        if ((attributes & FileAttributes.Directory) == 0 || IsUnsafeEntry(attributes))
            ThrowUnsafeLayout();

        return new AdministrativeDirectoryState(true, GetLastWriteTicks(path));
    }

    private static IReadOnlyList<string> EnumerateTopLevel(
        string path,
        SnapshotAccumulator accumulator,
        CancellationToken cancellationToken)
    {
        var entries = new List<string>();
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(
                         path,
                         "*",
                         SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                accumulator.AddEntry();
                entries.Add(entry);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DeveloperSessionCleanupRollbackScanException)
        {
            throw;
        }
        catch (Exception exception) when (IsReadFailure(exception))
        {
            throw new DeveloperSessionCleanupRollbackScanException(
                DeveloperSessionCleanupRollbackScanFailureCode.EnumerationFailed,
                exception);
        }

        return entries;
    }

    private static EntryMetadata ReadEntryMetadata(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            var length = isDirectory ? -1 : new FileInfo(path).Length;
            return new EntryMetadata(
                attributes,
                isDirectory,
                length,
                GetLastWriteTicks(path));
        }
        catch (Exception exception) when (IsReadFailure(exception))
        {
            throw new DeveloperSessionCleanupRollbackScanException(
                DeveloperSessionCleanupRollbackScanFailureCode.EnumerationFailed,
                exception);
        }
    }

    private static long GetLastWriteTicks(string path)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path).Ticks;
        }
        catch (Exception exception) when (IsReadFailure(exception))
        {
            throw new DeveloperSessionCleanupRollbackScanException(
                DeveloperSessionCleanupRollbackScanFailureCode.EnumerationFailed,
                exception);
        }
    }

    private static async Task<BoundedFile> ReadBoundedFileAsync(
        string path,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                4 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var buffer = new byte[maximumBytes + 1];
            var length = 0;
            while (length < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken);
                if (read == 0)
                    break;
                length += read;
            }

            return new BoundedFile(buffer.AsSpan(0, length).ToArray(), length > maximumBytes);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsReadFailure(exception))
        {
            throw new DeveloperSessionCleanupRollbackScanException(
                DeveloperSessionCleanupRollbackScanFailureCode.EnumerationFailed,
                exception);
        }
    }

    private static bool IsValidCursor(BoundedFile cursor, bool pendingCursor)
    {
        if (cursor.IsOversized || cursor.Bytes.Length == 0)
            return false;

        string value;
        try
        {
            value = StrictUtf8.GetString(cursor.Bytes);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        if (value.Length == 0 || value[0] == '\uFEFF')
            return false;

        return pendingCursor
            ? IsCanonicalPendingRecordFileName(value)
            : IsSafeAdministrativeCursor(value);
    }

    private static bool IsCanonicalPendingRecordFileName(string value)
    {
        if (value.Length != 37 ||
            !value.EndsWith(".json", StringComparison.Ordinal) ||
            !IsSafeLeaf(value))
        {
            return false;
        }

        var stem = value[..^5];
        return Guid.TryParseExact(stem, "N", out var orphanId) &&
               orphanId != Guid.Empty &&
               string.Equals(stem, orphanId.ToString("N"), StringComparison.Ordinal);
    }

    private static bool IsSafeAdministrativeCursor(string value) =>
        value.Length <= DeveloperSessionCleanupRollbackPreflightLimits.MaximumAdministrativeCursorBytes &&
        IsSafeLeaf(value);

    private static bool IsSafeLeaf(string value) =>
        value.Length > 0 &&
        value is not "." and not ".." &&
        string.Equals(value, Path.GetFileName(value), StringComparison.Ordinal) &&
        value.All(character =>
            !char.IsControl(character) && character is not '/' and not '\\');

    private static bool IsStateDirectoryName(string leaf) =>
        leaf is PendingDirectoryName or ProcessingDirectoryName or
            SettlingDirectoryName or ExhaustedDirectoryName;

    private static bool TryGetCursorLimit(
        string leaf,
        out int maximumBytes,
        out bool pendingCursor)
    {
        pendingCursor = false;
        switch (leaf)
        {
            case PendingCursorFileName:
                maximumBytes = DeveloperSessionCleanupRollbackPreflightLimits.MaximumPendingCursorBytes;
                pendingCursor = true;
                return true;
            case ProcessingCursorFileName or SettlingCursorFileName or
                PreparedCursorFileName or QuarantineCursorFileName:
                maximumBytes = DeveloperSessionCleanupRollbackPreflightLimits.MaximumAdministrativeCursorBytes;
                return true;
            default:
                maximumBytes = 0;
                return false;
        }
    }

    private static string DescribeEntry(string category, string path, EntryMetadata metadata) =>
        $"entry:{category}:{Path.GetFileName(path)}:{(int)metadata.Attributes}:{metadata.Length}:{metadata.LastWriteTicks}";

    private static void EnsureSafeAdministrativeEntry(FileAttributes attributes)
    {
        if (IsUnsafeEntry(attributes))
            ThrowUnsafeLayout();
    }

    private static bool IsUnsafeEntry(FileAttributes attributes) =>
        (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0;

    private static void ThrowUnsafeLayout() =>
        throw new DeveloperSessionCleanupRollbackScanException(
            DeveloperSessionCleanupRollbackScanFailureCode.UnsafeAdministrativeLayout);

    private static bool IsReadFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SecurityException;

    private static DeveloperSessionCleanupRollbackPreflightReport BuildReport(
        DateTimeOffset generatedAtUtc,
        CleanupSnapshot snapshot)
    {
        var issues = new List<DeveloperSessionCleanupRollbackPreflightIssue>();
        AddIssue(
            issues,
            DeveloperSessionCleanupRollbackPreflightIssueCode.ActiveSessionEntries,
            snapshot.ActiveSessionEntries,
            "The active Developer-session workspace root is not empty.",
            "Freeze submissions, drain every old Worker, and remove sessions only through the normal lifecycle.");
        AddIssue(
            issues,
            DeveloperSessionCleanupRollbackPreflightIssueCode.QuarantineEntries,
            snapshot.QuarantineEntries,
            "The Developer-session quarantine root is not empty.",
            "Complete or explicitly disposition every quarantined workspace before rollback.");
        AddIssue(
            issues,
            DeveloperSessionCleanupRollbackPreflightIssueCode.PendingCustodyRecords,
            snapshot.PendingCustodyRecords,
            "Pending cleanup custody records remain.",
            "Run the schema-v2 cleanup reaper to completion before rollback.");
        AddIssue(
            issues,
            DeveloperSessionCleanupRollbackPreflightIssueCode.ProcessingCustodyRecords,
            snapshot.ProcessingCustodyRecords,
            "Claimed cleanup custody records remain in processing.",
            "Keep old Workers drained and allow stale-claim recovery and reaping to settle.");
        AddIssue(
            issues,
            DeveloperSessionCleanupRollbackPreflightIssueCode.SettlingCustodyRecords,
            snapshot.SettlingCustodyRecords,
            "Cleanup custody records remain in settlement.",
            "Finish settlement recovery with the current schema-v2 Worker before rollback.");
        AddIssue(
            issues,
            DeveloperSessionCleanupRollbackPreflightIssueCode.PreparedSettlementArtifacts,
            snapshot.PreparedSettlementArtifacts,
            "Prepared cleanup settlement artifacts remain.",
            "Recover or safely disposition prepared settlements with the current Worker.");
        AddIssue(
            issues,
            DeveloperSessionCleanupRollbackPreflightIssueCode.ExhaustedCustodyRecords,
            snapshot.ExhaustedCustodyRecords,
            "Exhausted or corrupt cleanup custody records remain.",
            "Investigate and explicitly disposition every exhausted record before rollback.");
        AddIssue(
            issues,
            DeveloperSessionCleanupRollbackPreflightIssueCode.InvalidCursorArtifacts,
            snapshot.InvalidCursorArtifacts,
            "One or more bounded cleanup scan cursors are malformed or unsafe.",
            "Stop old Workers, investigate cursor corruption, and restore a known-safe administrative state.");
        AddIssue(
            issues,
            DeveloperSessionCleanupRollbackPreflightIssueCode.UnknownAdministrativeArtifacts,
            snapshot.UnknownAdministrativeArtifacts,
            "Unknown files or directories exist in the cleanup administrative tree.",
            "Stop old Workers and explicitly classify or remove every unknown artifact before rollback.");

        return new DeveloperSessionCleanupRollbackPreflightReport(
            DeveloperSessionCleanupRollbackPreflightReportProtocol.CurrentSchemaVersion,
            generatedAtUtc,
            true,
            null,
            true,
            snapshot.EntriesScanned,
            snapshot.ActiveSessionEntries,
            snapshot.QuarantineEntries,
            snapshot.PendingCustodyRecords,
            snapshot.ProcessingCustodyRecords,
            snapshot.SettlingCustodyRecords,
            snapshot.PreparedSettlementArtifacts,
            snapshot.ExhaustedCustodyRecords,
            snapshot.CursorArtifacts,
            snapshot.InvalidCursorArtifacts,
            snapshot.UnknownAdministrativeArtifacts,
            issues);
    }

    private static void AddIssue(
        ICollection<DeveloperSessionCleanupRollbackPreflightIssue> issues,
        DeveloperSessionCleanupRollbackPreflightIssueCode code,
        long count,
        string description,
        string remediation)
    {
        if (count > 0)
            issues.Add(new(code, count, description, remediation));
    }

    private sealed class SnapshotAccumulator(int maximumEntries)
    {
        private readonly List<string> _descriptors = [];

        public long EntriesScanned { get; private set; }
        public long ActiveSessionEntries { get; set; }
        public long QuarantineEntries { get; set; }
        public long PendingCustodyRecords { get; set; }
        public long ProcessingCustodyRecords { get; set; }
        public long SettlingCustodyRecords { get; set; }
        public long PreparedSettlementArtifacts { get; set; }
        public long ExhaustedCustodyRecords { get; set; }
        public long CursorArtifacts { get; set; }
        public long InvalidCursorArtifacts { get; set; }
        public long UnknownAdministrativeArtifacts { get; set; }

        public void AddEntry()
        {
            EntriesScanned++;
            if (EntriesScanned > maximumEntries)
            {
                throw new DeveloperSessionCleanupRollbackScanException(
                    DeveloperSessionCleanupRollbackScanFailureCode.EntryLimitExceeded);
            }
        }

        public void AddDescriptor(string descriptor) => _descriptors.Add(descriptor);

        public CleanupSnapshot ToSnapshot()
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> length = stackalloc byte[sizeof(int)];
            foreach (var descriptor in _descriptors.Order(StringComparer.Ordinal))
            {
                var payload = StrictUtf8.GetBytes(descriptor);
                BitConverter.TryWriteBytes(length, payload.Length);
                hash.AppendData(length);
                hash.AppendData(payload);
            }

            return new CleanupSnapshot(
                hash.GetHashAndReset(),
                EntriesScanned,
                ActiveSessionEntries,
                QuarantineEntries,
                PendingCustodyRecords,
                ProcessingCustodyRecords,
                SettlingCustodyRecords,
                PreparedSettlementArtifacts,
                ExhaustedCustodyRecords,
                CursorArtifacts,
                InvalidCursorArtifacts,
                UnknownAdministrativeArtifacts);
        }
    }

    private sealed record CleanupSnapshot(
        byte[] Fingerprint,
        long EntriesScanned,
        long ActiveSessionEntries,
        long QuarantineEntries,
        long PendingCustodyRecords,
        long ProcessingCustodyRecords,
        long SettlingCustodyRecords,
        long PreparedSettlementArtifacts,
        long ExhaustedCustodyRecords,
        long CursorArtifacts,
        long InvalidCursorArtifacts,
        long UnknownAdministrativeArtifacts);

    private readonly record struct AdministrativeDirectoryState(bool Exists, long LastWriteTicks);
    private readonly record struct EntryMetadata(
        FileAttributes Attributes,
        bool IsDirectory,
        long Length,
        long LastWriteTicks);
    private sealed record BoundedFile(byte[] Bytes, bool IsOversized);
}
