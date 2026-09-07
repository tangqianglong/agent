using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Execution;
using CodingAgent.Application.Utilities;

namespace CodingAgent.CommandCapture;

public static class CommandCaptureCommand
{
    private const string CaptureMode = "capture";
    private const string ReadManifestMode = "read-manifest";
    private const string ReadStreamMode = "read-stream";
    private const string SetPrivPath = "/usr/bin/setpriv";
    private const string DotnetPath = "/usr/bin/dotnet";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    public static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        Stream standardOutput,
        TextWriter standardError,
        CancellationToken cancellationToken,
        string? artifactDirectoryOverride = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(standardOutput);
        ArgumentNullException.ThrowIfNull(standardError);
        var artifactDirectory = artifactDirectoryOverride ?? CommandCaptureContract.ArtifactDirectory;

        try
        {
            if (args.Count == 0) return Usage(standardError);
            return args[0] switch
            {
                CaptureMode => await CaptureAsync(args, artifactDirectory, cancellationToken),
                ReadManifestMode => await ReadManifestAsync(args, artifactDirectory, standardOutput, cancellationToken),
                ReadStreamMode => await ReadStreamAsync(args, artifactDirectory, standardOutput, cancellationToken),
                SandboxRuntimeProbeCommand.Mode => await SandboxRuntimeProbeCommand.RunAsync(
                    args,
                    standardOutput,
                    cancellationToken),
                _ => Usage(standardError)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return CommandCaptureContract.CaptureFailureExitCode;
        }
        catch (Exception exception)
        {
            await standardError.WriteLineAsync($"command-capture failed closed: {exception.GetType().Name}");
            return CommandCaptureContract.CaptureFailureExitCode;
        }
    }

    private static async Task<int> CaptureAsync(
        IReadOnlyList<string> args,
        string artifactDirectory,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Capture mode requires Linux.");
        if (args.Count < 9 || args[7] != "--" || args[8] != DotnetPath)
            throw new ArgumentException("Capture arguments are invalid.");

        var operationId = args[1];
        var commandSha256 = args[2];
        var maxRetainedCharacters = ParsePositiveInt32(args[3], "max retained characters");
        var maxTransferCharacters = ParsePositiveInt64(args[4], "max transfer characters");
        var uid = ParsePositiveUInt32(args[5], "uid");
        var gid = ParsePositiveUInt32(args[6], "gid");
        if (!IsOperationId(operationId) || !CommandCaptureContract.IsLowerSha256(commandSha256))
            throw new ArgumentException("Capture identity is invalid.");
        if (maxTransferCharacters < maxRetainedCharacters || maxTransferCharacters > 1_200_000)
            throw new ArgumentOutOfRangeException(nameof(args), "Capture transfer bound is invalid.");

        PrepareArtifactDirectory(artifactDirectory);
        var startedAt = DateTimeOffset.UtcNow;
        var stdoutBuffer = new StreamCaptureBuffer(maxRetainedCharacters);
        var stderrBuffer = new StreamCaptureBuffer(maxRetainedCharacters);
        string? failureCode = null;
        int? exitCode = null;

        using var process = CreateChildProcess(args.Skip(9).ToArray(), uid, gid);
        try
        {
            if (!process.Start())
            {
                failureCode = "child-start-failed";
            }
            else
            {
                var failure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var stdoutTask = ReadBoundedAsync(
                    process.StandardOutput,
                    stdoutBuffer,
                    maxTransferCharacters,
                    "stdout-read-failed",
                    failure);
                var stderrTask = ReadBoundedAsync(
                    process.StandardError,
                    stderrBuffer,
                    maxTransferCharacters,
                    "stderr-read-failed",
                    failure);
                var exitTask = process.WaitForExitAsync(cancellationToken);
                var first = await Task.WhenAny(exitTask, failure.Task);
                if (ReferenceEquals(first, failure.Task))
                {
                    failureCode = await failure.Task;
                    TryKill(process);
                }

                try
                {
                    await exitTask.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                }
                catch (Exception exception) when (exception is TimeoutException or InvalidOperationException)
                {
                    failureCode ??= "child-settlement-failed";
                    TryKill(process);
                }

                await AwaitReaderAsync(stdoutTask, failure);
                await AwaitReaderAsync(stderrTask, failure);
                if (failureCode is null && failure.Task.IsCompleted)
                    failureCode = await failure.Task;
                if (failureCode is null)
                    exitCode = process.ExitCode;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            failureCode ??= exception is InvalidOperationException or System.ComponentModel.Win32Exception
                ? "child-start-failed"
                : "child-capture-failed";
            TryKill(process);
        }

        var finishedAt = DateTimeOffset.UtcNow;
        var stdout = stdoutBuffer.ToString();
        var stderr = stderrBuffer.ToString();
        await WriteArtifactAsync(
            artifactDirectory,
            operationId,
            commandSha256,
            exitCode,
            startedAt,
            finishedAt,
            stdoutBuffer,
            stderrBuffer,
            stdout,
            stderr,
            failureCode,
            cancellationToken);

        if (failureCode is not null) return CommandCaptureContract.CaptureFailureExitCode;
        return exitCode is >= 0 and <= 255 ? exitCode.Value : CommandCaptureContract.CaptureFailureExitCode;
    }

    private static Process CreateChildProcess(IReadOnlyList<string> commandArguments, uint uid, uint gid)
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = SetPrivPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = StrictUtf8,
                StandardErrorEncoding = StrictUtf8,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        process.StartInfo.ArgumentList.Add($"--reuid={uid}");
        process.StartInfo.ArgumentList.Add($"--regid={gid}");
        process.StartInfo.ArgumentList.Add("--clear-groups");
        process.StartInfo.ArgumentList.Add("--no-new-privs");
        process.StartInfo.ArgumentList.Add(DotnetPath);
        foreach (var argument in commandArguments)
            process.StartInfo.ArgumentList.Add(argument);
        return process;
    }

    private static async Task ReadBoundedAsync(
        StreamReader reader,
        StreamCaptureBuffer capture,
        long maxTransferCharacters,
        string readFailureCode,
        TaskCompletionSource<string> failure)
    {
        var rented = ArrayPool<char>.Shared.Rent(4096);
        try
        {
            while (true)
            {
                int read;
                try
                {
                    read = await reader.ReadAsync(rented.AsMemory(0, rented.Length), CancellationToken.None);
                }
                catch (Exception)
                {
                    failure.TrySetResult(readFailureCode);
                    return;
                }
                if (read == 0) return;
                capture.Append(rented.AsSpan(0, read));
                if (capture.TotalCharacters > maxTransferCharacters)
                {
                    failure.TrySetResult("output-read-limit-exceeded");
                    return;
                }
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static async Task AwaitReaderAsync(Task reader, TaskCompletionSource<string> failure)
    {
        try
        {
            await reader.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception)
        {
            failure.TrySetResult("child-output-settlement-failed");
        }
    }

    private static async Task WriteArtifactAsync(
        string artifactDirectory,
        string operationId,
        string commandSha256,
        int? exitCode,
        DateTimeOffset startedAt,
        DateTimeOffset finishedAt,
        StreamCaptureBuffer stdoutCapture,
        StreamCaptureBuffer stderrCapture,
        string stdout,
        string stderr,
        string? failureCode,
        CancellationToken cancellationToken)
    {
        var stdoutBytes = StrictUtf8.GetBytes(stdout);
        var stderrBytes = StrictUtf8.GetBytes(stderr);
        var manifest = new CommandCaptureManifest
        {
            Schema = CommandCaptureContract.Schema,
            OperationId = operationId,
            CommandSha256 = commandSha256,
            Completed = true,
            ExitCode = failureCode is null ? exitCode : null,
            StartedAtUtc = startedAt,
            FinishedAtUtc = finishedAt,
            StandardOutput = CreateStreamManifest(stdoutCapture, stdout, stdoutBytes),
            StandardError = CreateStreamManifest(stderrCapture, stderr, stderrBytes),
            CaptureFailureCode = failureCode
        };
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
        if (manifestBytes.Length > CommandCaptureContract.MaximumManifestUtf8Bytes)
            throw new IOException("Capture manifest exceeded its hard size bound.");

        await WriteNewFileAsync(Path.Combine(artifactDirectory, "stdout.tmp"), stdoutBytes, cancellationToken);
        await WriteNewFileAsync(Path.Combine(artifactDirectory, "stderr.tmp"), stderrBytes, cancellationToken);
        File.Move(
            Path.Combine(artifactDirectory, "stdout.tmp"),
            Path.Combine(artifactDirectory, CommandCaptureContract.StandardOutputFileName));
        File.Move(
            Path.Combine(artifactDirectory, "stderr.tmp"),
            Path.Combine(artifactDirectory, CommandCaptureContract.StandardErrorFileName));
        await WriteNewFileAsync(Path.Combine(artifactDirectory, "manifest.tmp"), manifestBytes, cancellationToken);
        File.Move(
            Path.Combine(artifactDirectory, "manifest.tmp"),
            Path.Combine(artifactDirectory, CommandCaptureContract.ManifestFileName));
        FlushDirectory(artifactDirectory);
    }

    private static CommandCaptureStreamManifest CreateStreamManifest(
        StreamCaptureBuffer capture,
        string retained,
        byte[] retainedBytes) => new()
        {
            TotalCharacters = capture.TotalCharacters,
            RetainedCharacters = retained.Length,
            RetainedUtf8Bytes = retainedBytes.Length,
            Truncated = capture.IsTruncated,
            RetainedSha256 = Convert.ToHexString(SHA256.HashData(retainedBytes)).ToLowerInvariant()
        };

    private static async Task WriteNewFileAsync(string path, byte[] value, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Capture writes require Linux.");
        await using var stream = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.WriteThrough);
        await stream.WriteAsync(value, cancellationToken);
        await stream.FlushAsync(cancellationToken);
        stream.Flush(flushToDisk: true);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static async Task<int> ReadManifestAsync(
        IReadOnlyList<string> args,
        string artifactDirectory,
        Stream standardOutput,
        CancellationToken cancellationToken)
    {
        if (args.Count != 1) throw new ArgumentException("read-manifest accepts no arguments.");
        var path = GetRegularArtifactPath(artifactDirectory, CommandCaptureContract.ManifestFileName);
        var info = new FileInfo(path);
        if (info.Length is <= 0 or > CommandCaptureContract.MaximumManifestUtf8Bytes)
            throw new IOException("Capture manifest size is invalid.");
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        _ = StrictUtf8.GetString(bytes);
        await standardOutput.WriteAsync(bytes, cancellationToken);
        return 0;
    }

    private static async Task<int> ReadStreamAsync(
        IReadOnlyList<string> args,
        string artifactDirectory,
        Stream standardOutput,
        CancellationToken cancellationToken)
    {
        if (args.Count != 3 || args[1] is not ("stdout" or "stderr"))
            throw new ArgumentException("read-stream requires stdout|stderr and a maximum character count.");
        var maxCharacters = ParsePositiveInt32(args[2], "maximum character count");
        var fileName = args[1] == "stdout"
            ? CommandCaptureContract.StandardOutputFileName
            : CommandCaptureContract.StandardErrorFileName;
        var path = GetRegularArtifactPath(artifactDirectory, fileName);
        var info = new FileInfo(path);
        if (info.Length < 0 || info.Length > checked((long)maxCharacters * 4))
            throw new IOException("Capture stream size is invalid.");
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        var text = StrictUtf8.GetString(bytes);
        if (text.Length > maxCharacters)
            throw new IOException("Capture stream character count is invalid.");
        await standardOutput.WriteAsync(bytes, cancellationToken);
        return 0;
    }

    private static string GetRegularArtifactPath(string directory, string fileName)
    {
        var root = Path.GetFullPath(directory);
        var path = Path.GetFullPath(Path.Combine(root, fileName));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            !File.Exists(path) ||
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Capture artifact path is invalid.");
        return path;
    }

    private static void PrepareArtifactDirectory(string artifactDirectory)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Capture writes require Linux.");
        if (Directory.Exists(artifactDirectory) && Directory.EnumerateFileSystemEntries(artifactDirectory).Any())
            throw new IOException("Capture artifact directory is not empty.");
        Directory.CreateDirectory(artifactDirectory);
        File.SetUnixFileMode(
            artifactDirectory,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        FlushDirectory(artifactDirectory);
        var parentDirectory = Directory.GetParent(Path.GetFullPath(artifactDirectory))
            ?? throw new IOException("Capture artifact parent directory is invalid.");
        FlushDirectory(parentDirectory.FullName);
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
            // Container-level deadline cleanup remains the final safety boundary.
        }
    }

    private static void FlushDirectory(string directory)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Directory fsync requires Linux.");
        const int openReadOnly = 0;
        const int openDirectory = 0x10000;
        const int openCloseOnExec = 0x80000;
        var descriptor = open(directory, openReadOnly | openDirectory | openCloseOnExec);
        if (descriptor < 0)
            throw new IOException("Could not open the capture artifact directory for fsync.");
        try
        {
            if (fsync(descriptor) != 0)
                throw new IOException("Could not fsync the capture artifact directory.");
        }
        finally
        {
            _ = close(descriptor);
        }
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "open")]
    private static extern int open(string path, int flags);

    [DllImport("libc", SetLastError = true, EntryPoint = "fsync")]
    private static extern int fsync(int descriptor);

    [DllImport("libc", SetLastError = true, EntryPoint = "close")]
    private static extern int close(int descriptor);
    private static int ParsePositiveInt32(string value, string name) =>
        int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : throw new ArgumentException($"Invalid {name}.");

    private static long ParsePositiveInt64(string value, string name) =>
        long.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : throw new ArgumentException($"Invalid {name}.");

    private static uint ParsePositiveUInt32(string value, string name) =>
        uint.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : throw new ArgumentException($"Invalid {name}.");

    private static bool IsOperationId(string value) =>
        value.Length == 32 && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static int Usage(TextWriter error)
    {
        error.WriteLine("Usage: capture|read-manifest|read-stream");
        return 64;
    }

    private sealed class StreamCaptureBuffer(int maxCharacters)
    {
        private readonly BoundedTextBuffer _buffer = new(maxCharacters);
        public long TotalCharacters { get; private set; }
        public bool IsTruncated => _buffer.IsTruncated;

        public void Append(ReadOnlySpan<char> value)
        {
            TotalCharacters = checked(TotalCharacters + value.Length);
            _buffer.Append(value);
        }

        public override string ToString() => _buffer.ToString();
    }
}






