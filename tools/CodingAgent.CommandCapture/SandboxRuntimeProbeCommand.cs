using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodingAgent.CommandCapture;

internal static partial class SandboxRuntimeProbeCommand
{
    internal const string Mode = "sandbox-probe";
    internal const string Schema = "coding-agent-sandbox-runtime-probe/v1";
    private const string ProcStatusPath = "/proc/self/status";
    private const string ProcMountInfoPath = "/proc/self/mountinfo";
    private const string ProcCgroupPath = "/proc/self/cgroup";
    private const string CgroupRoot = "/sys/fs/cgroup";
    private const string CaptureArtifactDirectory = "/run/codingagent-result/artifact";
    private const string ResultMountRoot = "/run/codingagent-result";
    private const int MaximumProcFileBytes = 1_048_576;
    private const int MaximumOverlayLowerDirectoryOptionChars = 65_536;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Regex CapabilityValue = CapabilityRegex();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    internal static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        Stream standardOutput,
        CancellationToken cancellationToken)
    {
        if (args.Count != 8 || args[0] != Mode)
            throw new ArgumentException("Sandbox runtime probe arguments are invalid.");
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Sandbox runtime probe requires Linux.");

        var expectedUid = ParsePositiveUInt32(args[1], "uid");
        var expectedGid = ParsePositiveUInt32(args[2], "gid");
        var expectedMemoryBytes = ParsePositiveInt64(args[3], "memory bytes");
        var expectedPids = ParsePositiveInt64(args[4], "pids limit");
        var expectedCpuMilliCores = ParsePositiveInt64(args[5], "cpu millicores");
        var expectedTempFileSystemBytes = ParsePositiveInt64(args[6], "temporary filesystem bytes");
        var expectedWorkspace = args[7];
        if (!expectedWorkspace.StartsWith("/", StringComparison.Ordinal) ||
            Path.GetFullPath(expectedWorkspace) != expectedWorkspace)
            throw new ArgumentException("Sandbox runtime probe workspace is invalid.");

        var status = ParseKeyValueFile(ReadBoundedText(ProcStatusPath), ':', maximumEntries: 256);
        var mounts = ParseMountInfo(ReadBoundedText(ProcMountInfoPath));
        var rootMount = GetSingleMount(mounts, "/");
        var tempMount = GetSingleMount(mounts, "/tmp");
        var cgroupDirectory = ResolveCgroupDirectory(ReadBoundedText(ProcCgroupPath));
        var memoryLimitBytes = ReadPositiveOrZeroInt64(Path.Combine(cgroupDirectory, "memory.max"));
        var swapLimitBytes = ReadPositiveOrZeroInt64(Path.Combine(cgroupDirectory, "memory.swap.max"));
        var pidsLimit = ReadPositiveOrZeroInt64(Path.Combine(cgroupDirectory, "pids.max"));
        var (cpuQuotaMicroseconds, cpuPeriodMicroseconds) = ReadCpuLimit(Path.Combine(cgroupDirectory, "cpu.max"));
        var interfaces = NetworkInterface.GetAllNetworkInterfaces();

        var uid = getuid();
        var effectiveUid = geteuid();
        var gid = getgid();
        var effectiveGid = getegid();
        var noNewPrivileges = ReadInt32(status, "NoNewPrivs") == 1;
        var seccompMode = ReadInt32(status, "Seccomp");
        var capabilitySetsZero =
            IsZeroCapability(status, "CapInh") &&
            IsZeroCapability(status, "CapPrm") &&
            IsZeroCapability(status, "CapEff") &&
            IsZeroCapability(status, "CapAmb");
        var rootMountReadOnly = rootMount.MountOptions.Contains("ro") &&
                                !rootMount.MountOptions.Contains("rw");
        var tempFileSystemBytes = ParseTmpfsSize(tempMount.SuperOptions);
        var tempMountValid = tempMount.FileSystemType == "tmpfs" &&
                             tempMount.MountOptions.Contains("rw") &&
                             tempMount.AllOptions.Contains("nosuid") &&
                             tempMount.AllOptions.Contains("nodev") &&
                             tempMount.AllOptions.Contains("noexec") &&
                             tempFileSystemBytes == expectedTempFileSystemBytes;
        var loopbackOnly = interfaces.Length == 1 &&
                           string.Equals(interfaces[0].Name, "lo", StringComparison.Ordinal) &&
                           interfaces[0].NetworkInterfaceType == NetworkInterfaceType.Loopback;
        var currentWorkspace = Directory.GetCurrentDirectory();
        var workspaceWriteSucceeded = string.Equals(currentWorkspace, expectedWorkspace, StringComparison.Ordinal) &&
                                      TryWriteAndDelete(expectedWorkspace);
        var tempWriteSucceeded = TryWriteAndDelete("/tmp");
        var captureArtifactDenied = IsDirectoryEnumerationDenied(CaptureArtifactDirectory);
        var resultRootWriteDenied = IsFileCreationDenied(ResultMountRoot);

        var failedChecks = new List<string>();
        if (uid != expectedUid || effectiveUid != expectedUid || gid != expectedGid || effectiveGid != expectedGid)
            failedChecks.Add("identity");
        if (!noNewPrivileges) failedChecks.Add("no-new-privileges");
        if (seccompMode != 2) failedChecks.Add("seccomp-filter");
        if (!capabilitySetsZero) failedChecks.Add("capability-drop");
        if (!rootMountReadOnly) failedChecks.Add("root-read-only");
        if (!tempMountValid) failedChecks.Add("tmpfs-policy");
        if (memoryLimitBytes != expectedMemoryBytes) failedChecks.Add("memory-limit");
        if (swapLimitBytes != 0) failedChecks.Add("swap-limit");
        if (pidsLimit != expectedPids) failedChecks.Add("pids-limit");
        if (cpuQuotaMicroseconds <= 0 || cpuPeriodMicroseconds <= 0 ||
            checked(cpuQuotaMicroseconds * 1000) != checked(cpuPeriodMicroseconds * expectedCpuMilliCores))
            failedChecks.Add("cpu-limit");
        if (!loopbackOnly) failedChecks.Add("network-none");
        if (!workspaceWriteSucceeded) failedChecks.Add("workspace-write");
        if (!tempWriteSucceeded) failedChecks.Add("tmp-write");
        if (!captureArtifactDenied) failedChecks.Add("capture-artifact-isolation");
        if (!resultRootWriteDenied) failedChecks.Add("result-root-isolation");

        var report = new SandboxRuntimeProbeReport(
            Schema,
            failedChecks.Count == 0,
            new SandboxRuntimeProbeExpected(
                expectedUid,
                expectedGid,
                expectedMemoryBytes,
                expectedPids,
                expectedCpuMilliCores,
                expectedTempFileSystemBytes,
                expectedWorkspace),
            new SandboxRuntimeProbeObserved(
                uid,
                effectiveUid,
                gid,
                effectiveGid,
                noNewPrivileges,
                seccompMode,
                capabilitySetsZero,
                rootMountReadOnly,
                tempMountValid,
                tempFileSystemBytes,
                memoryLimitBytes,
                swapLimitBytes,
                pidsLimit,
                cpuQuotaMicroseconds,
                cpuPeriodMicroseconds,
                interfaces.Length,
                loopbackOnly,
                workspaceWriteSucceeded,
                tempWriteSucceeded,
                captureArtifactDenied,
                resultRootWriteDenied),
            failedChecks);
        var payload = JsonSerializer.SerializeToUtf8Bytes(report, JsonOptions);
        await standardOutput.WriteAsync(payload, cancellationToken);
        await standardOutput.WriteAsync("\n"u8.ToArray(), cancellationToken);
        return report.Passed ? 0 : 5;
    }

    private static string ReadBoundedText(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            FileOptions.SequentialScan);
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        while (true)
        {
            var read = stream.Read(chunk, 0, chunk.Length);
            if (read == 0) break;
            if (buffer.Length + read > MaximumProcFileBytes)
                throw new IOException("Sandbox runtime probe input exceeds its byte limit.");
            buffer.Write(chunk, 0, read);
        }
        var bytes = buffer.ToArray();
        if (bytes.AsSpan().IndexOf((byte)0) >= 0)
            throw new IOException("Sandbox runtime probe input contains NUL.");
        return StrictUtf8.GetString(bytes);
    }

    private static IReadOnlyDictionary<string, string> ParseKeyValueFile(
        string content,
        char separator,
        int maximumEntries)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0) continue;
            var index = line.IndexOf(separator);
            if (index <= 0 || values.Count >= maximumEntries ||
                !values.TryAdd(line[..index], line[(index + 1)..].Trim()))
                throw new IOException("Sandbox runtime probe key-value input is invalid.");
        }
        return values;
    }

    private static IReadOnlyList<MountEntry> ParseMountInfo(string content)
    {
        var mounts = new List<MountEntry>();
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0) continue;
            if (mounts.Count >= 4096) throw new IOException("Sandbox mount table is too large.");
            var separator = line.IndexOf(" - ", StringComparison.Ordinal);
            if (separator <= 0) throw new IOException("Sandbox mount table is invalid.");
            var left = line[..separator].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var right = line[(separator + 3)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (left.Length < 6 || right.Length < 3)
                throw new IOException("Sandbox mount table entry is invalid.");
            var mountPoint = DecodeMountInfoValue(left[4]);
            var mountOptions = ParseOptions(left[5]);
            var superOptions = ParseOptions(
                right[2], allowOverlayLowerDirectory: right[0] == "overlay");
            mounts.Add(new MountEntry(
                mountPoint,
                right[0],
                mountOptions,
                superOptions,
                new HashSet<string>(mountOptions.Concat(superOptions), StringComparer.Ordinal)));
        }
        return mounts;
    }

    private static MountEntry GetSingleMount(IReadOnlyList<MountEntry> mounts, string mountPoint)
    {
        var matches = mounts.Where(entry => entry.MountPoint == mountPoint).ToArray();
        return matches.Length == 1
            ? matches[0]
            : throw new IOException("Sandbox required mount is missing or duplicated.");
    }

    private static string DecodeMountInfoValue(string value)
    {
        var result = value
            .Replace("\\040", " ", StringComparison.Ordinal)
            .Replace("\\011", "\t", StringComparison.Ordinal)
            .Replace("\\012", "\n", StringComparison.Ordinal)
            .Replace("\\134", "\\", StringComparison.Ordinal);
        if (result.IndexOfAny(['\0', '\r', '\n']) >= 0)
            throw new IOException("Sandbox mount point is invalid.");
        return result;
    }

    private static HashSet<string> ParseOptions(string value, bool allowOverlayLowerDirectory = false)
    {
        var options = value.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        // Overlay layer lists are bounded kernel metadata, not security flags. Keep the
        // original bound everywhere else, including per-mount options and tmpfs size.
        if (options.Count == 0 || options.Any(option => option.Length >
                (allowOverlayLowerDirectory && option.StartsWith("lowerdir=", StringComparison.Ordinal)
                    ? MaximumOverlayLowerDirectoryOptionChars
                    : 128)))
            throw new IOException("Sandbox mount options are invalid.");
        return options;
    }

    private static long ParseTmpfsSize(IReadOnlySet<string> superOptions)
    {
        var values = superOptions.Where(option => option.StartsWith("size=", StringComparison.Ordinal)).ToArray();
        if (values.Length != 1) throw new IOException("Sandbox tmpfs size is missing or duplicated.");
        var raw = values[0][5..];
        long multiplier = 1;
        if (raw.EndsWith('k'))
        {
            multiplier = 1024;
            raw = raw[..^1];
        }
        else if (raw.EndsWith('m'))
        {
            multiplier = 1024 * 1024;
            raw = raw[..^1];
        }
        else if (raw.EndsWith('g'))
        {
            multiplier = 1024L * 1024 * 1024;
            raw = raw[..^1];
        }
        return long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? checked(parsed * multiplier)
            : throw new IOException("Sandbox tmpfs size is invalid.");
    }

    private static string ResolveCgroupDirectory(string content)
    {
        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length != 1 || !lines[0].StartsWith("0::/", StringComparison.Ordinal))
            throw new IOException("Sandbox cgroup v2 identity is invalid.");
        var relative = lines[0][3..].TrimStart('/');
        var root = Path.GetFullPath(CgroupRoot);
        var path = Path.GetFullPath(Path.Combine(root, relative));
        if (path != root && !path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new IOException("Sandbox cgroup path escapes its root.");
        return path;
    }

    private static long ReadPositiveOrZeroInt64(string path)
    {
        var value = ReadBoundedText(path).Trim();
        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0
            ? parsed
            : throw new IOException("Sandbox cgroup limit is invalid.");
    }

    private static (long Quota, long Period) ReadCpuLimit(string path)
    {
        var fields = ReadBoundedText(path).Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (fields.Length != 2 ||
            !long.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var quota) || quota <= 0 ||
            !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var period) || period <= 0)
            throw new IOException("Sandbox CPU limit is invalid.");
        return (quota, period);
    }

    private static int ReadInt32(IReadOnlyDictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var value) &&
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new IOException("Sandbox process status is incomplete.");

    private static bool IsZeroCapability(IReadOnlyDictionary<string, string> values, string key)
    {
        if (!values.TryGetValue(key, out var value) || !CapabilityValue.IsMatch(value))
            throw new IOException("Sandbox process capability status is invalid.");
        return value.All(character => character == '0');
    }

    private static bool TryWriteAndDelete(string directory)
    {
        var path = Path.Combine(directory, ".coding-agent-sandbox-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var stream = new FileStream(
                       path,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 1,
                       FileOptions.WriteThrough))
            {
                stream.WriteByte(0x5a);
                stream.Flush(flushToDisk: true);
            }
            File.Delete(path);
            return !File.Exists(path);
        }
        catch
        {
            try { File.Delete(path); } catch { }
            return false;
        }
    }

    private static bool IsDirectoryEnumerationDenied(string path)
    {
        try
        {
            _ = Directory.EnumerateFileSystemEntries(path).Take(1).ToArray();
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool IsFileCreationDenied(string directory)
    {
        var path = Path.Combine(directory, ".coding-agent-sandbox-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.WriteByte(0x5a);
            stream.Flush(flushToDisk: true);
            stream.Dispose();
            File.Delete(path);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static uint ParsePositiveUInt32(string value, string name) =>
        uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : throw new ArgumentException($"Invalid {name}.");

    private static long ParsePositiveInt64(string value, string name) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : throw new ArgumentException($"Invalid {name}.");

    [GeneratedRegex("^[0-9a-fA-F]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex CapabilityRegex();

    [DllImport("libc", EntryPoint = "getuid")]
    private static extern uint getuid();

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint geteuid();

    [DllImport("libc", EntryPoint = "getgid")]
    private static extern uint getgid();

    [DllImport("libc", EntryPoint = "getegid")]
    private static extern uint getegid();

    private sealed record MountEntry(
        string MountPoint,
        string FileSystemType,
        IReadOnlySet<string> MountOptions,
        IReadOnlySet<string> SuperOptions,
        IReadOnlySet<string> AllOptions);

    private sealed record SandboxRuntimeProbeReport(
        string Schema,
        bool Passed,
        SandboxRuntimeProbeExpected Expected,
        SandboxRuntimeProbeObserved Observed,
        IReadOnlyList<string> FailedChecks);

    private sealed record SandboxRuntimeProbeExpected(
        uint Uid,
        uint Gid,
        long MemoryLimitBytes,
        long PidsLimit,
        long CpuMilliCores,
        long TempFileSystemBytes,
        string Workspace);

    private sealed record SandboxRuntimeProbeObserved(
        uint Uid,
        uint EffectiveUid,
        uint Gid,
        uint EffectiveGid,
        bool NoNewPrivileges,
        int SeccompMode,
        bool CapabilitySetsZero,
        bool RootMountReadOnly,
        bool TempMountValid,
        long TempFileSystemBytes,
        long MemoryLimitBytes,
        long SwapLimitBytes,
        long PidsLimit,
        long CpuQuotaMicroseconds,
        long CpuPeriodMicroseconds,
        int NetworkInterfaceCount,
        bool LoopbackOnly,
        bool WorkspaceWriteSucceeded,
        bool TempWriteSucceeded,
        bool CaptureArtifactDenied,
        bool ResultRootWriteDenied);
}
