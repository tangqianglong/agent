using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Application.Evaluation;
using Microsoft.Win32.SafeHandles;

namespace CodingAgent.Evaluation;

internal static class EvaluationFixtureRegistryVerifier
{
    internal const long MaximumRegistryBytes = 4L * 1024 * 1024;

    private const uint GenericRead = 0x80000000;
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileShareRead = 0x00000001;
    private const uint OpenExisting = 3;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagSequentialScan = 0x08000000;
    private const int FileAttributeDirectory = 0x10;
    private const int FileAttributeReparsePoint = 0x400;
    private const int LinuxONoFollow = 0x20000;
    private const int LinuxODirectory = 0x10000;
    private const int LinuxOCloseOnExec = 0x80000;
    private const int LinuxONonBlock = 0x800;
    private const int AtEmptyPath = 0x1000;
    private const int AtSymlinkNoFollow = 0x100;
    private const uint StatxBasicStats = 0x07ff;
    private const uint StatxType = 0x0001;
    private const uint StatxNlink = 0x0004;
    private const uint StatxIno = 0x0100;
    private const uint StatxSize = 0x0200;
    private const ushort UnixFileTypeMask = 0xf000;
    private const ushort UnixRegularFile = 0x8000;
    private const ushort UnixDirectory = 0x4000;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonDocumentOptions StrictDocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 128
    };
    private static readonly JsonSerializerOptions StrictRegistryJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static async Task<AgentEvaluationFixtureVerification> VerifyAsync(
        string fixtureRoot,
        string registryPath,
        AgentEvaluationSuite suite,
        CancellationToken cancellationToken,
        Func<string, CancellationToken, ValueTask>? beforeStableReread = null,
        Func<string, CancellationToken, ValueTask>? afterInitialDirectoryIdentityCapture = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fixtureRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(registryPath);
        ArgumentNullException.ThrowIfNull(suite);

        var root = Path.GetFullPath(fixtureRoot);
        var registry = Path.GetFullPath(registryPath);
        if (IsWithin(registry, root))
            throw new EvaluationInputException("Fixture registry artifact must be outside the immutable fixture root.");

        var rootIdentity = InspectFixtureRoot(root);
        if (afterInitialDirectoryIdentityCapture is not null)
            await afterInitialDirectoryIdentityCapture(root, cancellationToken);
        EnsureStableFixtureRoot(root, rootIdentity);

        var registryRead = await ReadStableFileAsync(
            registry,
            root: null,
            MaximumRegistryBytes,
            captureBytes: true,
            beforeStableReread: null,
            cancellationToken);
        EnsureStableFixtureRoot(root, rootIdentity);
        var registryBytes = registryRead.Bytes ?? throw new InvalidOperationException("Fixture registry bytes were not captured.");
        EnsureCanonicalRegistryEncoding(registryBytes);

        AgentEvaluationFixtureRegistry fixtureRegistry;
        using (var document = JsonDocument.Parse(registryBytes, StrictDocumentOptions))
        {
            EnsureNoDuplicateProperties(document.RootElement, "$");
            fixtureRegistry = document.RootElement.Deserialize<AgentEvaluationFixtureRegistry>(StrictRegistryJsonOptions)
                ?? throw new EvaluationInputException("Fixture registry is empty.");
        }

        ValidateRegistryContract(fixtureRegistry, suite);
        EnsureStableFixtureRoot(root, rootIdentity);
        var actualFiles = EnumerateExactFixtureSet(root, rootIdentity);
        var expectedPaths = fixtureRegistry.Fixtures.Select(entry => entry.Path).ToArray();
        var actualPaths = actualFiles.Keys.Order(StringComparer.Ordinal).ToArray();
        if (!expectedPaths.SequenceEqual(actualPaths, StringComparer.Ordinal))
            throw new EvaluationInputException("Fixture root file set does not exactly match the reviewed registry.");

        long verifiedBytes = 0;
        var verifiedEntries = new List<AgentEvaluationFixtureEntry>(fixtureRegistry.Fixtures.Count);
        var verifiedReads = new Dictionary<string, StableFileRead>(fixtureRegistry.Fixtures.Count, StringComparer.Ordinal);
        foreach (var expected in fixtureRegistry.Fixtures)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureStableFixtureRoot(root, rootIdentity);
            var read = await ReadStableFileAsync(
                actualFiles[expected.Path],
                rootIdentity.CanonicalPath,
                AgentEvaluationContract.MaximumFixtureFileBytes,
                captureBytes: false,
                beforeStableReread,
                cancellationToken);
            EnsureStableFixtureRoot(root, rootIdentity);
            if (read.Length != expected.Length || !string.Equals(read.Sha256, expected.Sha256, StringComparison.Ordinal))
                throw new EvaluationInputException($"Fixture file length or SHA-256 does not match the registry: {expected.Path}");
            if (verifiedBytes > AgentEvaluationContract.MaximumFixtureTotalBytes - read.Length)
                throw new EvaluationInputException("Fixture root exceeds the maximum verified byte budget.");
            verifiedBytes += read.Length;
            verifiedEntries.Add(new AgentEvaluationFixtureEntry
            {
                Path = expected.Path,
                Kind = "file",
                Length = read.Length,
                Sha256 = read.Sha256
            });
            verifiedReads.Add(expected.Path, read);
        }

        if (verifiedBytes != fixtureRegistry.TotalBytes)
            throw new EvaluationInputException("Verified fixture byte total does not match the registry.");

        EnsureStableFixtureRoot(root, rootIdentity);
        var finalFiles = EnumerateExactFixtureSet(root, rootIdentity);
        var finalPaths = finalFiles.Keys.Order(StringComparer.Ordinal).ToArray();
        if (!expectedPaths.SequenceEqual(finalPaths, StringComparer.Ordinal))
            throw new EvaluationInputException("Fixture root file set changed during verification.");
        foreach (var expected in fixtureRegistry.Fixtures)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureStableFixtureRoot(root, rootIdentity);
            var finalRead = await ReadFilePassAsync(
                finalFiles[expected.Path],
                rootIdentity.CanonicalPath,
                AgentEvaluationContract.MaximumFixtureFileBytes,
                captureBytes: false,
                cancellationToken);
            EnsureStableFixtureRoot(root, rootIdentity);
            var verifiedRead = verifiedReads[expected.Path];
            if (!string.Equals(verifiedRead.Identity, finalRead.Identity, StringComparison.Ordinal) ||
                verifiedRead.Length != finalRead.Length ||
                !string.Equals(verifiedRead.Sha256, finalRead.Sha256, StringComparison.Ordinal))
                throw new EvaluationInputException("Fixture file changed after stable verification.");
        }

        EnsureStableFixtureRoot(root, rootIdentity);
        var terminalFiles = EnumerateExactFixtureSet(root, rootIdentity);
        var terminalPaths = terminalFiles.Keys.Order(StringComparer.Ordinal).ToArray();
        if (!expectedPaths.SequenceEqual(terminalPaths, StringComparer.Ordinal))
            throw new EvaluationInputException("Fixture root file set changed during verification.");

        var verifiedDigest = AgentEvaluationContract.ComputeFixtureSetDigest(verifiedEntries);
        if (!string.Equals(verifiedDigest, fixtureRegistry.FixtureDigest, StringComparison.Ordinal) ||
            !string.Equals(verifiedDigest, suite.FixtureDigest, StringComparison.Ordinal))
            throw new EvaluationInputException("Verified fixture commitment does not match the registry and suite.");

        EnsureStableFixtureRoot(root, rootIdentity);
        return new AgentEvaluationFixtureVerification
        {
            RegistryId = fixtureRegistry.RegistryId,
            RegistryVersion = fixtureRegistry.RegistryVersion,
            SuiteId = fixtureRegistry.SuiteId,
            SuiteVersion = fixtureRegistry.SuiteVersion,
            RegistryArtifactSha256 = registryRead.Sha256,
            VerifiedFixtureDigest = verifiedDigest,
            TotalFiles = verifiedEntries.Count,
            TotalBytes = verifiedBytes
        };
    }

    private static void ValidateRegistryContract(
        AgentEvaluationFixtureRegistry registry,
        AgentEvaluationSuite suite)
    {
        if (!string.Equals(registry.SchemaVersion, AgentEvaluationContract.FixtureRegistrySchemaVersion, StringComparison.Ordinal))
            throw new EvaluationInputException($"Fixture registry schema must be {AgentEvaluationContract.FixtureRegistrySchemaVersion}.");
        if (!AgentEvaluationContract.IsSafeIdentifier(registry.RegistryId) ||
            !AgentEvaluationContract.IsSafeIdentifier(registry.RegistryVersion))
            throw new EvaluationInputException("Fixture registry id and version must use the canonical identifier grammar.");
        if (!string.Equals(registry.SuiteId, suite.SuiteId, StringComparison.Ordinal) ||
            !string.Equals(registry.SuiteVersion, suite.SuiteVersion, StringComparison.Ordinal))
            throw new EvaluationInputException("Fixture registry suite binding does not match the reviewed suite.");
        if (!AgentEvaluationContract.IsSha256Digest(registry.FixtureDigest) ||
            !string.Equals(registry.FixtureDigest, suite.FixtureDigest, StringComparison.Ordinal))
            throw new EvaluationInputException("Fixture registry digest does not match the reviewed suite fixture digest.");
        if (registry.Fixtures is null || registry.Fixtures.Count is < 1 or > AgentEvaluationContract.MaximumFixtureFiles)
            throw new EvaluationInputException($"Fixture registry must contain between 1 and {AgentEvaluationContract.MaximumFixtureFiles} files.");
        if (registry.TotalFiles != registry.Fixtures.Count)
            throw new EvaluationInputException("Fixture registry totalFiles does not match its file entries.");

        string? previousPath = null;
        long totalBytes = 0;
        foreach (var fixture in registry.Fixtures)
        {
            if (fixture is null)
                throw new EvaluationInputException("Fixture registry cannot contain null entries.");
            ValidateCanonicalFixturePath(fixture.Path);
            if (previousPath is not null && StringComparer.Ordinal.Compare(previousPath, fixture.Path) >= 0)
                throw new EvaluationInputException("Fixture registry paths must be unique and strictly ordinal-sorted.");
            previousPath = fixture.Path;
            if (!string.Equals(fixture.Kind, "file", StringComparison.Ordinal))
                throw new EvaluationInputException("Fixture registry entries must have kind 'file'.");
            if (fixture.Length < 0 || fixture.Length > AgentEvaluationContract.MaximumFixtureFileBytes)
                throw new EvaluationInputException("Fixture registry entry length is outside the supported range.");
            if (!AgentEvaluationContract.IsSha256Digest(fixture.Sha256))
                throw new EvaluationInputException("Fixture registry entry digest must be canonical sha256:<lowercase-hex>.");
            if (totalBytes > AgentEvaluationContract.MaximumFixtureTotalBytes - fixture.Length)
                throw new EvaluationInputException("Fixture registry exceeds the maximum total byte budget.");
            totalBytes += fixture.Length;
        }

        if (registry.TotalBytes != totalBytes)
            throw new EvaluationInputException("Fixture registry totalBytes does not match its entries.");
        var declaredDigest = AgentEvaluationContract.ComputeFixtureSetDigest(registry.Fixtures);
        if (!string.Equals(declaredDigest, registry.FixtureDigest, StringComparison.Ordinal))
            throw new EvaluationInputException("Fixture registry aggregate digest does not match its canonical entries.");
    }

    internal static SortedDictionary<string, string> EnumerateExactFixtureSet(
        string root,
        StableDirectoryRead expectedRoot,
        string operation = "verification")
    {
        EnsureStableFixtureRoot(root, expectedRoot, operation);
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var pending = new Stack<(string FullPath, string RelativePath, int Depth)>();
        pending.Push((root, string.Empty, 0));

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            var directory = new DirectoryInfo(current.FullPath);
            ValidateFileSystemInfo(directory, expectDirectory: true);
            var entries = directory.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly)
                .OrderByDescending(entry => entry.Name, StringComparer.Ordinal)
                .ToArray();
            foreach (var entry in entries)
            {
                ValidateSafeComponent(entry.Name);
                ValidateFileSystemInfo(entry, expectDirectory: entry is DirectoryInfo);
                var relative = string.IsNullOrEmpty(current.RelativePath)
                    ? entry.Name
                    : current.RelativePath + "/" + entry.Name;
                ValidateCanonicalFixturePath(relative);
                if (entry is DirectoryInfo childDirectory)
                {
                    var depth = current.Depth + 1;
                    if (depth >= AgentEvaluationContract.MaximumFixtureDepth)
                        throw new EvaluationInputException("Fixture root exceeds the maximum directory depth.");
                    pending.Push((childDirectory.FullName, relative, depth));
                    continue;
                }

                if (entry is not FileInfo file)
                    throw new EvaluationInputException("Fixture root contains an unsupported file-system entry.");
                if (files.Count >= AgentEvaluationContract.MaximumFixtureFiles)
                    throw new EvaluationInputException("Fixture root exceeds the maximum file count.");
                files.Add(relative, file.FullName);
            }
        }

        if (files.Count == 0)
            throw new EvaluationInputException("Fixture root must contain at least one regular file.");
        EnsureStableFixtureRoot(root, expectedRoot, operation);
        return files;
    }

    internal static StableDirectoryRead InspectFixtureRoot(string root)
    {
        var directory = new DirectoryInfo(root);
        if (!directory.Exists)
            throw new EvaluationInputException("Fixture root does not exist.");
        ValidateFileSystemInfo(directory, expectDirectory: true);
        return InspectStableDirectory(root, "Fixture root");
    }

    internal static void EnsureStableFixtureRoot(
        string root,
        StableDirectoryRead expected,
        string operation = "verification")
    {
        var actual = InspectFixtureRoot(root);
        if (!string.Equals(expected.Identity, actual.Identity, StringComparison.Ordinal) ||
            !PathEquals(expected.CanonicalPath, actual.CanonicalPath))
        {
            throw new EvaluationInputException(
                $"Fixture root directory identity changed during {operation}.");
        }
    }

    private static void ValidateFileSystemInfo(FileSystemInfo info, bool expectDirectory)
    {
        info.Refresh();
        if (!info.Exists)
            throw new EvaluationInputException("Fixture root changed during verification.");
        var attributes = info.Attributes;
        if (info.LinkTarget is not null || (attributes & FileAttributes.ReparsePoint) != 0)
            throw new EvaluationInputException("Fixture root cannot contain symbolic links or reparse points.");
        if ((attributes & (FileAttributes.Hidden | FileAttributes.Device)) != 0)
            throw new EvaluationInputException("Fixture root cannot contain hidden or special file-system entries.");
        var isDirectory = (attributes & FileAttributes.Directory) != 0;
        if (isDirectory != expectDirectory)
            throw new EvaluationInputException("Fixture root entry type changed during verification.");
    }

    private static void ValidateCanonicalFixturePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > AgentEvaluationContract.MaximumFixturePathUtf8Bytes ||
            path.StartsWith("/", StringComparison.Ordinal) || path.StartsWith('\\') ||
            path.Contains('\\') || path.Contains(':') ||
            StrictUtf8.GetByteCount(path) > AgentEvaluationContract.MaximumFixturePathUtf8Bytes)
            throw new EvaluationInputException("Fixture registry contains a non-canonical relative path.");
        var segments = path.Split('/', StringSplitOptions.None);
        if (segments.Length is < 1 or > AgentEvaluationContract.MaximumFixtureDepth)
            throw new EvaluationInputException("Fixture registry path depth is outside the supported range.");
        foreach (var segment in segments)
            ValidateSafeComponent(segment);
    }

    private static void ValidateSafeComponent(string component)
    {
        if (component.Length is < 1 or > 128 || !char.IsAsciiLetterOrDigit(component[0]) ||
            component.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '.' and not '_' and not '-'))
            throw new EvaluationInputException("Fixture paths must use safe, visible ASCII components.");
    }

    private static void EnsureCanonicalRegistryEncoding(byte[] bytes)
    {
        if (bytes.Length == 0)
            throw new EvaluationInputException("Fixture registry is empty.");
        if (bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }))
            throw new EvaluationInputException("Fixture registry must be UTF-8 without a byte-order mark.");
        if (bytes.AsSpan().Contains((byte)0))
            throw new EvaluationInputException("Fixture registry cannot contain NUL bytes.");
        if (bytes.AsSpan().Contains((byte)'\r'))
            throw new EvaluationInputException("Fixture registry must use LF line endings.");
        try
        {
            _ = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new EvaluationInputException("Fixture registry must contain valid UTF-8 JSON.");
        }
    }

    private static void EnsureNoDuplicateProperties(JsonElement element, string path)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new EvaluationInputException($"Fixture registry contains duplicate property '{property.Name}' at {path}.");
                EnsureNoDuplicateProperties(property.Value, path + "." + property.Name);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in element.EnumerateArray())
                EnsureNoDuplicateProperties(item, $"{path}[{index++}]");
        }
    }

    internal static async Task<StableFileRead> ReadStableFileAsync(
        string path,
        string? root,
        long maximumBytes,
        bool captureBytes,
        Func<string, CancellationToken, ValueTask>? beforeStableReread,
        CancellationToken cancellationToken)
    {
        var first = await ReadFilePassAsync(path, root, maximumBytes, captureBytes, cancellationToken);
        if (beforeStableReread is not null)
            await beforeStableReread(path, cancellationToken);
        var second = await ReadFilePassAsync(path, root, maximumBytes, captureBytes: false, cancellationToken);
        if (!string.Equals(first.Identity, second.Identity, StringComparison.Ordinal) ||
            first.Length != second.Length ||
            !string.Equals(first.Sha256, second.Sha256, StringComparison.Ordinal))
            throw new EvaluationInputException("Evaluation artifact changed during stable verification.");
        return first;
    }

    internal static async Task<StableFileRead> ReadFilePassAsync(
        string path,
        string? root,
        long maximumBytes,
        bool captureBytes,
        CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(path);
        using var handle = OpenNoFollow(fullPath, isDirectory: false);
        var before = GetIdentity(handle);
        ValidateOpenedFile(handle, before, fullPath, root, maximumBytes);

        byte[]? captured = captureBytes ? new byte[checked((int)before.Length)] : null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var rented = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            long offset = 0;
            while (offset < before.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var requested = (int)Math.Min(rented.Length, before.Length - offset);
                var read = await RandomAccess.ReadAsync(handle, rented.AsMemory(0, requested), offset, cancellationToken);
                if (read == 0)
                    throw new EvaluationInputException("Evaluation artifact was truncated during verification.");
                hash.AppendData(rented, 0, read);
                if (captured is not null)
                    Buffer.BlockCopy(rented, 0, captured, checked((int)offset), read);
                offset += read;
            }
            if (await RandomAccess.ReadAsync(handle, rented.AsMemory(0, 1), before.Length, cancellationToken) != 0)
                throw new EvaluationInputException("Evaluation artifact grew during verification.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }

        var after = GetIdentity(handle);
        if (!before.Equals(after))
            throw new EvaluationInputException("Evaluation artifact metadata changed during verification.");
        ValidateOpenedFile(handle, after, fullPath, root, maximumBytes);
        return new StableFileRead(
            before.StableId,
            before.Length,
            "sha256:" + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(),
            captured);
    }

    internal static StableDirectoryRead InspectStableDirectory(
        string path,
        string artifactName = "Evaluation directory")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactName);
        var fullPath = Path.GetFullPath(path);
        using var handle = OpenNoFollow(fullPath, isDirectory: true);
        var before = GetIdentity(handle);
        if (!before.IsDirectory || before.IsRegularFile)
            throw new EvaluationInputException($"{artifactName} must be a directory.");
        var attributes = File.GetAttributes(handle);
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new EvaluationInputException($"{artifactName} must not be a symbolic link or reparse point.");
        var canonical = GetCanonicalPath(handle);
        if (!PathEquals(canonical, fullPath))
            throw new EvaluationInputException($"{artifactName} resolves through a path alias.");
        var after = GetIdentity(handle);
        if (!before.Equals(after))
            throw new EvaluationInputException($"{artifactName} changed during identity verification.");
        return new StableDirectoryRead(before.StableId, canonical);
    }

    private static void ValidateOpenedFile(
        SafeFileHandle handle,
        NativeFileIdentity identity,
        string expectedPath,
        string? root,
        long maximumBytes)
    {
        if (!identity.IsRegularFile || identity.IsDirectory)
            throw new EvaluationInputException("Evaluation artifact must be a regular file.");
        if (identity.LinkCount != 1)
            throw new EvaluationInputException("Evaluation artifacts and fixture files cannot be hard-linked.");
        if (identity.Length < 0 || identity.Length > maximumBytes)
            throw new EvaluationInputException($"Evaluation artifact exceeds the {maximumBytes}-byte limit.");
        var attributes = File.GetAttributes(handle);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new EvaluationInputException("Evaluation artifact must be a non-reparse regular file.");
        var canonical = GetCanonicalPath(handle);
        if (!PathEquals(canonical, expectedPath))
            throw new EvaluationInputException("Evaluation artifact path changed or resolves through an alias.");
        if (root is not null && !IsWithin(canonical, root))
            throw new EvaluationInputException("Fixture file escaped the verified fixture root.");
    }

    private static SafeFileHandle OpenNoFollow(string path, bool isDirectory)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var handle = CreateFileW(
                    path,
                    isDirectory ? FileReadAttributes : GenericRead,
                    FileShareRead,
                    IntPtr.Zero,
                    OpenExisting,
                    FileFlagOpenReparsePoint | (isDirectory ? FileFlagBackupSemantics : FileFlagSequentialScan),
                    IntPtr.Zero);
                if (handle.IsInvalid)
                {
                    var error = Marshal.GetLastPInvokeError();
                    handle.Dispose();
                    throw new Win32Exception(error);
                }
                return handle;
            }
            if (OperatingSystem.IsLinux())
            {
                var flags = LinuxONoFollow | LinuxOCloseOnExec | (isDirectory ? LinuxODirectory : LinuxONonBlock);
                var descriptor = open(path, flags);
                if (descriptor < 0)
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
            }
            throw new PlatformNotSupportedException("Fail-closed fixture verification currently supports Windows and Linux runners only.");
        }
        catch (Exception exception) when (exception is Win32Exception or IOException or UnauthorizedAccessException)
        {
            throw new EvaluationInputException("Evaluation artifact could not be opened without following links.");
        }
    }

    private static NativeFileIdentity GetIdentity(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!GetFileInformationByHandle(handle, out var info))
                throw new EvaluationInputException("Unable to inspect evaluation artifact identity.");
            var length = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
            var stableId = $"win:{info.VolumeSerialNumber:x8}:{info.FileIndexHigh:x8}{info.FileIndexLow:x8}";
            var version = $"{info.LastWriteTime.HighDateTime:x8}{info.LastWriteTime.LowDateTime:x8}";
            var isDirectory = (info.FileAttributes & FileAttributeDirectory) != 0;
            var isRegular = !isDirectory && (info.FileAttributes & FileAttributeReparsePoint) == 0;
            return new NativeFileIdentity(stableId, info.NumberOfLinks, length, version, isRegular, isDirectory);
        }

        if (OperatingSystem.IsLinux())
        {
            if (statx(
                    checked((int)handle.DangerousGetHandle()),
                    string.Empty,
                    AtEmptyPath | AtSymlinkNoFollow,
                    StatxBasicStats,
                    out var info) != 0)
                throw new EvaluationInputException("Unable to inspect evaluation artifact identity.");
            const uint requiredMask = StatxType | StatxNlink | StatxIno | StatxSize;
            if ((info.Mask & requiredMask) != requiredMask)
                throw new EvaluationInputException("File system did not provide the identity metadata required for fail-closed verification.");
            var fileType = (ushort)(info.Mode & UnixFileTypeMask);
            var stableId = $"linux:{info.DeviceMajor:x8}:{info.DeviceMinor:x8}:{info.Inode:x16}";
            var version = $"{info.ChangeTime.Seconds}:{info.ChangeTime.Nanoseconds}:{info.ModificationTime.Seconds}:{info.ModificationTime.Nanoseconds}";
            return new NativeFileIdentity(
                stableId,
                info.LinkCount,
                checked((long)info.Size),
                version,
                fileType == UnixRegularFile,
                fileType == UnixDirectory);
        }

        throw new PlatformNotSupportedException("Fail-closed fixture verification currently supports Windows and Linux runners only.");
    }

    private static string GetCanonicalPath(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
        {
            var capacity = 512;
            while (capacity <= 32 * 1024)
            {
                var buffer = new StringBuilder(capacity);
                var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
                if (length == 0)
                    throw new EvaluationInputException("Unable to resolve the canonical evaluation artifact path.");
                if (length < buffer.Capacity)
                    return Path.GetFullPath(RemoveWindowsDevicePrefix(buffer.ToString()));
                capacity = checked((int)length + 1);
            }
            throw new EvaluationInputException("Canonical evaluation artifact path exceeds the supported length.");
        }

        if (OperatingSystem.IsLinux())
        {
            var descriptor = checked((int)handle.DangerousGetHandle());
            var target = new FileInfo($"/proc/self/fd/{descriptor}").LinkTarget;
            if (string.IsNullOrWhiteSpace(target) || target.EndsWith(" (deleted)", StringComparison.Ordinal))
                throw new EvaluationInputException("Unable to resolve a stable canonical evaluation artifact path.");
            return Path.GetFullPath(target);
        }

        throw new PlatformNotSupportedException("Fail-closed fixture verification currently supports Windows and Linux runners only.");
    }

    private static string RemoveWindowsDevicePrefix(string path)
    {
        const string uncPrefix = @"\\?\UNC\";
        const string devicePrefix = @"\\?\";
        if (path.StartsWith(uncPrefix, StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[uncPrefix.Length..];
        return path.StartsWith(devicePrefix, StringComparison.OrdinalIgnoreCase)
            ? path[devicePrefix.Length..]
            : path;
    }

    private static bool IsWithin(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) &&
               relative != ".." &&
               !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
               !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool PathEquals(string left, string right) =>
        string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal sealed record StableFileRead(string Identity, long Length, string Sha256, byte[]? Bytes);
    internal sealed record StableDirectoryRead(string Identity, string CanonicalPath);
    private sealed record NativeFileIdentity(
        string StableId,
        uint LinkCount,
        long Length,
        string Version,
        bool IsRegularFile,
        bool IsDirectory);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public FileTime CreationTime;
        public FileTime LastAccessTime;
        public FileTime LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StatxTimestamp
    {
        public long Seconds;
        public uint Nanoseconds;
        public int Reserved;
    }

    [StructLayout(LayoutKind.Sequential, Size = 256)]
    private struct Statx
    {
        public uint Mask;
        public uint BlockSize;
        public ulong Attributes;
        public uint LinkCount;
        public uint UserId;
        public uint GroupId;
        public ushort Mode;
        public ushort Spare0;
        public ulong Inode;
        public ulong Size;
        public ulong Blocks;
        public ulong AttributesMask;
        public StatxTimestamp AccessTime;
        public StatxTimestamp BirthTime;
        public StatxTimestamp ChangeTime;
        public StatxTimestamp ModificationTime;
        public uint DeviceIdMajor;
        public uint DeviceIdMinor;
        public uint DeviceMajor;
        public uint DeviceMinor;
        public ulong MountId;
        public uint DirectIoMemoryAlignment;
        public uint DirectIoOffsetAlignment;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle file,
        out ByHandleFileInformation information);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle file,
        StringBuilder path,
        uint pathLength,
        uint flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int open(string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(
        int directoryFileDescriptor,
        string path,
        int flags,
        uint mask,
        out Statx buffer);
}
