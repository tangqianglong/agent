using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace CodingAgent.CsiProbe;

internal static partial class CsiProbeCommand
{
    internal const string ProbeSchema = "coding-agent-csi-probe/v1";
    internal const string CanaryFileName = ".coding-agent-csi-canary-v1.json";
    internal const string ReattachFileName = ".coding-agent-csi-reattached-v1.json";
    private const int CanaryBytes = 32;
    private const int MinimumHoldSeconds = 60;
    private const int MaximumHoldSeconds = 3600;
    private const int MaximumRecordBytes = 4096;

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        try
        {
            var options = Parse(args);
            ProbeResult result = options.Mode switch
            {
                ProbeMode.Write => WriteCanary(options.Workspace, options.AttemptId),
                ProbeMode.Read => ReadCanary(options.Workspace, options.AttemptId),
                _ => throw new InvalidOperationException("Unsupported probe mode."),
            };

            await output.WriteLineAsync(SerializeResult(result));
            await output.FlushAsync(cancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(options.HoldSeconds), cancellationToken);
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 130;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or CryptographicException or JsonException or PlatformNotSupportedException)
        {
            await error.WriteLineAsync($"CSI probe failed: {exception.Message}");
            return 1;
        }
    }

    internal static ProbeResult WriteCanary(string workspace, Guid attemptId)
    {
        workspace = ValidateWorkspace(workspace);
        string finalPath = Path.Combine(workspace, CanaryFileName);
        string reattachPath = Path.Combine(workspace, ReattachFileName);
        RejectExistingPath(finalPath, "canary");
        RejectExistingPath(reattachPath, "reattach marker");

        byte[] canary = RandomNumberGenerator.GetBytes(CanaryBytes);
        string digest = Convert.ToHexStringLower(SHA256.HashData(canary));
        byte[] record = SerializeCanaryRecord(attemptId, canary, digest);
        AtomicPublish(workspace, finalPath, record);
        CryptographicOperations.ZeroMemory(canary);
        return new ProbeResult("write", attemptId, digest, CanaryBytes, "file-flush-and-directory-fsync");
    }

    internal static ProbeResult ReadCanary(string workspace, Guid attemptId)
    {
        workspace = ValidateWorkspace(workspace);
        string canaryPath = Path.Combine(workspace, CanaryFileName);
        string reattachPath = Path.Combine(workspace, ReattachFileName);
        RejectExistingPath(reattachPath, "reattach marker");

        byte[] record = ReadNoFollow(canaryPath, MaximumRecordBytes);
        CanaryRecord parsed = ParseCanaryRecord(record);
        if (parsed.AttemptId != attemptId)
        {
            CryptographicOperations.ZeroMemory(parsed.Canary);
            throw new IOException("Canary attempt identity does not match the requested lifecycle attempt.");
        }

        string digest = Convert.ToHexStringLower(SHA256.HashData(parsed.Canary));
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(digest),
                Encoding.ASCII.GetBytes(parsed.CanarySha256)))
        {
            CryptographicOperations.ZeroMemory(parsed.Canary);
            throw new CryptographicException("Canary digest verification failed after reattach.");
        }

        CryptographicOperations.ZeroMemory(parsed.Canary);
        byte[] marker = SerializeReattachRecord(attemptId, digest);
        AtomicPublish(workspace, reattachPath, marker);
        return new ProbeResult("read", attemptId, digest, CanaryBytes, "file-flush-and-directory-fsync");
    }

    internal static ProbeOptions Parse(string[] args)
    {
        if (args.Length != 7 || args[0] is not ("write" or "read"))
        {
            throw new ArgumentException(
                "Usage: CodingAgent.CsiProbe <write|read> --workspace /workspace --attempt-id <uuid> --hold-seconds <60..3600>.");
        }

        if (args[1] != "--workspace" || args[3] != "--attempt-id" || args[5] != "--hold-seconds")
        {
            throw new ArgumentException("CSI probe arguments must use the reviewed exact order.");
        }

        if (!Guid.TryParseExact(args[4], "D", out Guid attemptId)
            || attemptId == Guid.Empty
            || attemptId.ToString("D", CultureInfo.InvariantCulture) != args[4])
        {
            throw new ArgumentException("CSI probe attempt ID must be a non-zero canonical lowercase UUID.");
        }

        if (!int.TryParse(args[6], NumberStyles.None, CultureInfo.InvariantCulture, out int holdSeconds)
            || holdSeconds is < MinimumHoldSeconds or > MaximumHoldSeconds)
        {
            throw new ArgumentException($"CSI probe hold duration must be {MinimumHoldSeconds}..{MaximumHoldSeconds} seconds.");
        }

        return new ProbeOptions(
            args[0] == "write" ? ProbeMode.Write : ProbeMode.Read,
            ValidateWorkspaceArgument(args[2]),
            attemptId,
            holdSeconds);
    }

    private static string ValidateWorkspaceArgument(string workspace)
    {
        if (workspace != "/workspace")
        {
            throw new ArgumentException("CSI probe workspace must be exactly /workspace.");
        }
        return workspace;
    }

    private static string ValidateWorkspace(string workspace)
    {
        workspace = ValidateWorkspaceArgument(workspace);
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("CSI probe requires Linux filesystem semantics.");
        }

        if (Path.GetFullPath(workspace) != "/workspace")
        {
            throw new ArgumentException("CSI probe workspace canonicalization changed unexpectedly.");
        }

        var information = new DirectoryInfo(workspace);
        if (!information.Exists || information.LinkTarget is not null || information.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException("CSI probe workspace must be an existing non-link directory.");
        }

        using SafeFileHandle handle = OpenNoFollow(workspace, directory: true);
        return workspace;
    }

    private static void RejectExistingPath(string path, string label)
    {
        if (File.Exists(path) || Directory.Exists(path))
        {
            throw new IOException($"CSI probe {label} path already exists; the attempt cannot be replayed ambiguously.");
        }
    }

    private static void AtomicPublish(string directory, string finalPath, byte[] content)
    {
        string temporaryPath = Path.Combine(directory, $".coding-agent-csi-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(
                       temporaryPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 4096,
                       options: FileOptions.WriteThrough))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, finalPath, overwrite: false);
            FsyncDirectory(directory);
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (IOException)
            {
                // A surviving ambiguous temporary file is intentionally left for operator inspection.
            }
            catch (UnauthorizedAccessException)
            {
                // Preserve the original failure; the fresh-PVC contract rejects reuse.
            }
        }
    }

    private static byte[] SerializeCanaryRecord(Guid attemptId, byte[] canary, string digest)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", ProbeSchema);
            writer.WriteString("attemptId", attemptId);
            writer.WriteBase64String("canary", canary);
            writer.WriteString("canarySha256", digest);
            writer.WriteEndObject();
        }

        return AppendLf(buffer.WrittenSpan);
    }

    private static byte[] SerializeReattachRecord(Guid attemptId, string digest)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", ProbeSchema);
            writer.WriteString("attemptId", attemptId);
            writer.WriteString("canarySha256", digest);
            writer.WriteBoolean("reattached", true);
            writer.WriteEndObject();
        }

        return AppendLf(buffer.WrittenSpan);
    }

    private static string SerializeResult(ProbeResult result)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", ProbeSchema);
            writer.WriteString("mode", result.Mode);
            writer.WriteString("attemptId", result.AttemptId);
            writer.WriteString("canarySha256", result.CanarySha256);
            writer.WriteNumber("canaryBytes", result.CanaryBytes);
            writer.WriteString("durability", result.Durability);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static CanaryRecord ParseCanaryRecord(byte[] content)
    {
        if (content.Length is 0 or > MaximumRecordBytes || content[^1] != (byte)'\n' || content.AsSpan(0, content.Length - 1).Contains((byte)'\n'))
        {
            throw new JsonException("CSI canary record must be one bounded LF-terminated JSON object.");
        }

        using JsonDocument document = JsonDocument.Parse(content.AsMemory(0, content.Length - 1), new JsonDocumentOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = 8,
        });
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("CSI canary record root must be an object.");
        }

        string[] expectedNames = ["schema", "attemptId", "canary", "canarySha256"];
        int index = 0;
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (index >= expectedNames.Length || property.Name != expectedNames[index])
            {
                throw new JsonException("CSI canary record properties differ from the canonical protocol.");
            }
            index++;
        }
        if (index != expectedNames.Length)
        {
            throw new JsonException("CSI canary record is incomplete.");
        }

        if (root.GetProperty("schema").GetString() != ProbeSchema)
        {
            throw new JsonException("CSI canary record schema is unsupported.");
        }
        string attemptText = root.GetProperty("attemptId").GetString() ?? string.Empty;
        if (!Guid.TryParseExact(attemptText, "D", out Guid attemptId)
            || attemptId == Guid.Empty
            || attemptId.ToString("D", CultureInfo.InvariantCulture) != attemptText)
        {
            throw new JsonException("CSI canary attempt ID is not canonical.");
        }

        byte[] canary = root.GetProperty("canary").GetBytesFromBase64();
        if (canary.Length != CanaryBytes)
        {
            CryptographicOperations.ZeroMemory(canary);
            throw new JsonException("CSI canary has an unexpected length.");
        }
        string digest = root.GetProperty("canarySha256").GetString() ?? string.Empty;
        if (digest.Length != 64 || digest.Any(character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
        {
            CryptographicOperations.ZeroMemory(canary);
            throw new JsonException("CSI canary digest is not canonical SHA-256.");
        }
        return new CanaryRecord(attemptId, canary, digest);
    }

    private static byte[] ReadNoFollow(string path, int maximumBytes)
    {
        using SafeFileHandle handle = OpenNoFollow(path, directory: false);
        using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 4096, isAsync: false);
        if (stream.Length <= 0 || stream.Length > maximumBytes)
        {
            throw new IOException("CSI canary record size is outside the reviewed bound.");
        }
        byte[] content = new byte[stream.Length];
        stream.ReadExactly(content);
        if (stream.ReadByte() != -1)
        {
            throw new IOException("CSI canary record changed while it was read.");
        }
        return content;
    }

    private static SafeFileHandle OpenNoFollow(string path, bool directory)
    {
        int flags = NativeMethods.O_CLOEXEC | NativeMethods.O_NOFOLLOW | (directory ? NativeMethods.O_DIRECTORY : NativeMethods.O_RDONLY);
        int descriptor = NativeMethods.open(path, flags, 0);
        if (descriptor < 0)
        {
            throw new IOException("CSI probe could not open a required path without following links.", new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
        }
        return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
    }

    private static void FsyncDirectory(string directory)
    {
        using SafeFileHandle handle = OpenNoFollow(directory, directory: true);
        if (NativeMethods.fsync(handle) != 0)
        {
            throw new IOException("CSI probe directory fsync failed.", new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
        }
    }

    private static byte[] AppendLf(ReadOnlySpan<byte> content)
    {
        byte[] result = new byte[content.Length + 1];
        content.CopyTo(result);
        result[^1] = (byte)'\n';
        return result;
    }

    internal sealed record ProbeOptions(ProbeMode Mode, string Workspace, Guid AttemptId, int HoldSeconds);
    internal sealed record ProbeResult(string Mode, Guid AttemptId, string CanarySha256, int CanaryBytes, string Durability);
    private sealed record CanaryRecord(Guid AttemptId, byte[] Canary, string CanarySha256);

    internal enum ProbeMode
    {
        Write,
        Read,
    }

    private static partial class NativeMethods
    {
        internal const int O_RDONLY = 0;
        internal const int O_DIRECTORY = 0x10000;
        internal const int O_NOFOLLOW = 0x20000;
        internal const int O_CLOEXEC = 0x80000;

        [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        internal static partial int open(string path, int flags, uint mode);

        [LibraryImport("libc", SetLastError = true)]
        internal static partial int fsync(SafeFileHandle fileDescriptor);
    }
}
