using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;

namespace CodingAgent.Infrastructure.Execution;

internal sealed record DockerClientTlsMaterialIdentity(
    string CaCertificateBundleSha256,
    int CaCertificateCount,
    string ClientCertificateBundleSha256,
    int ClientCertificateCount,
    string ClientLeafCertificateSha256,
    string ClientPublicKeySpkiSha256);

internal sealed record DockerClientTlsMaterialSnapshot(
    DockerClientTlsMaterialIdentity Identity,
    string CaCertificatePath,
    string ClientCertificatePath,
    string ClientKeyPath);

internal interface IDockerClientTlsMaterialIdentityProvider
{
    DockerClientTlsMaterialIdentity ResolveAndVerify();
    DockerClientTlsMaterialSnapshot ResolveSnapshotAndVerify();
}

/// <summary>
/// Loads the explicit Docker mutual-TLS material with bounded, no-link file handling. The returned
/// identity contains only public certificate material. Private-key bytes prove the client leaf binding
/// and are copied only to a process-lifetime, access-restricted snapshot; they are never included in
/// durable identity, fingerprints, logs, or reports.
/// </summary>
internal sealed class DockerClientTlsMaterialIdentityProvider : IDockerClientTlsMaterialIdentityProvider, IDisposable
{
    internal const int MaximumCertificateFileBytes = 1_048_576;
    internal const int MaximumPrivateKeyFileBytes = 262_144;
    internal const int MaximumCaCertificates =
        CommandTargetEnvironmentContractProtocol.MaximumDockerTlsCaCertificates;
    internal const int MaximumClientCertificates =
        CommandTargetEnvironmentContractProtocol.MaximumDockerTlsClientCertificates;
    internal const string ClientAuthenticationOid = "1.3.6.1.5.5.7.3.2";
    internal const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";
    internal const string SnapshotOwnerFileName = "owner.lock";
    internal const string SnapshotRootCoordinationFileName = ".custody.lock";
    internal const int MaximumSnapshotDirectories = 256;
    internal static readonly TimeSpan SnapshotReaperMinimumAge = TimeSpan.FromMinutes(5);

    private const int MaximumSnapshotEntries = 4;
    private const int MaximumOwnerFileBytes = 512;
    private const string SnapshotOwnerProtocol = "coding-agent-docker-tls-snapshot-owner-v1";
    private const string SnapshotDirectoryPrefix = "tls-v1-";
    private const string SnapshotRootCoordinationProtocol = "coding-agent-docker-tls-snapshot-root-v1\n";
    private static readonly TimeSpan RootCoordinationTimeout = TimeSpan.FromSeconds(5);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly StringComparer PathNameComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
    private readonly AgentExecutionOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly string _snapshotRootPath;
    private readonly string? _windowsOwnerSid;
    private readonly Lazy<DockerClientTlsMaterialSnapshot> _snapshot;
    private readonly object _snapshotSync = new();
    private readonly long _currentProcessStartUtcTicks;
    private readonly int _currentProcessSessionId;
    private FileStream? _snapshotOwnerLease;
    private string? _snapshotDirectoryPath;
    private int _disposed;

    public DockerClientTlsMaterialIdentityProvider(AgentExecutionOptions options)
        : this(options, TimeProvider.System)
    { }

    internal DockerClientTlsMaterialIdentityProvider(
        AgentExecutionOptions options,
        TimeProvider timeProvider,
        string? snapshotRootPath = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _snapshotRootPath = Path.GetFullPath(snapshotRootPath ??
            Path.Combine(Path.GetTempPath(), "CodingAgent", "docker-tls-snapshots-v3"));
        _windowsOwnerSid = OperatingSystem.IsWindows() ? GetCurrentWindowsOwnerSid() : null;
        (_currentProcessStartUtcTicks, _currentProcessSessionId) = GetCurrentProcessIdentity();
        _snapshot = new Lazy<DockerClientTlsMaterialSnapshot>(
            ResolveInitialSnapshot,
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public DockerClientTlsMaterialIdentity ResolveAndVerify() =>
        ResolveSnapshotAndVerify().Identity;

    public DockerClientTlsMaterialSnapshot ResolveSnapshotAndVerify()
    {
        lock (_snapshotSync)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            var expected = _snapshot.Value;
            ValidateSnapshotSecurity(expected);
            var snapshotIdentity = ResolveMaterial(
                expected.CaCertificatePath,
                expected.ClientCertificatePath,
                expected.ClientKeyPath,
                static (identity, _, _, _) => identity);
            if (!IdentityEquals(expected.Identity, snapshotIdentity))
                throw new InvalidOperationException("Docker mutual-TLS snapshot identity changed.");

            var current = ResolveCurrentMaterial(
                static (identity, _, _, _) => identity);
            if (!IdentityEquals(expected.Identity, current))
                throw new InvalidOperationException("Docker mutual-TLS material identity changed.");
            ValidateSnapshotSecurity(expected);
            return expected;
        }
    }

    private DockerClientTlsMaterialSnapshot ResolveInitialSnapshot() =>
        ResolveCurrentMaterial(CreateSnapshot);

    private TResult ResolveCurrentMaterial<TResult>(
        Func<DockerClientTlsMaterialIdentity, char[], char[], char[], TResult> projector)
    {
        if (!_options.HasValidExplicitDockerClientProfile())
            throw new InvalidOperationException("Docker mutual-TLS client profile is not complete and canonical.");

        return ResolveMaterial(
            _options.DockerTlsCaCertificatePath,
            _options.DockerTlsClientCertificatePath,
            _options.DockerTlsClientKeyPath,
            projector);
    }

    private TResult ResolveMaterial<TResult>(
        string caCertificatePath,
        string clientCertificatePath,
        string clientKeyPath,
        Func<DockerClientTlsMaterialIdentity, char[], char[], char[], TResult> projector)
    {
        ArgumentNullException.ThrowIfNull(projector);
        var caPem = ReadPemFile(
            caCertificatePath,
            MaximumCertificateFileBytes,
            privateKey: false);
        var clientPem = ReadPemFile(
            clientCertificatePath,
            MaximumCertificateFileBytes,
            privateKey: false);
        var keyPem = ReadPemFile(
            clientKeyPath,
            MaximumPrivateKeyFileBytes,
            privateKey: true);
        try
        {
            ValidateCertificatePem(caPem, MaximumCaCertificates, "CA");
            ValidateCertificatePem(clientPem, MaximumClientCertificates, "client");
            ValidatePrivateKeyPem(keyPem);
            using var caCertificates = ImportCertificates(caPem, MaximumCaCertificates, "CA");
            using var clientCertificates = ImportCertificates(
                clientPem,
                MaximumClientCertificates,
                "client");
            using var clientWithPrivateKey = CreateClientCertificateWithPrivateKey(clientPem, keyPem);

            var now = _timeProvider.GetUtcNow();
            ValidateCaCertificates(caCertificates.Certificates, now);
            ValidateClientCertificates(clientCertificates.Certificates, now);
            ValidateClientCertificateChain(
                caCertificates.Certificates,
                clientCertificates.Certificates,
                now);

            var leaf = clientCertificates.Certificates[0];
            if (!CryptographicOperations.FixedTimeEquals(leaf.RawDataMemory.Span, clientWithPrivateKey.RawDataMemory.Span))
            {
                throw new InvalidOperationException(
                    "Docker client private key did not bind to the first client certificate.");
            }

            ValidateSupportedPrivateKey(clientWithPrivateKey);
            var caBundleSha256 = ComputeCertificateBundleSha256(
                "coding-agent/docker-tls-ca-trust-set/v1",
                caCertificates.Certificates,
                setSemantic: true);
            var clientBundleSha256 = ComputeCertificateBundleSha256(
                "coding-agent/docker-tls-client-chain/v1",
                clientCertificates.Certificates,
                setSemantic: false);
            var leafSha256 = Hash(leaf.RawDataMemory.Span);
            var publicKeySpkiSha256 = Hash(leaf.PublicKey.ExportSubjectPublicKeyInfo());

            var identity = new DockerClientTlsMaterialIdentity(
                caBundleSha256,
                caCertificates.Certificates.Count,
                clientBundleSha256,
                clientCertificates.Certificates.Count,
                leafSha256,
                publicKeySpkiSha256);
            return projector(identity, caPem, clientPem, keyPem);
        }
        catch (Exception exception) when (exception is CryptographicException or DecoderFallbackException)
        {
            throw new InvalidOperationException("Docker mutual-TLS material is invalid.", exception);
        }
        finally
        {
            Array.Clear(keyPem);
        }
    }

    private DockerClientTlsMaterialSnapshot CreateSnapshot(
        DockerClientTlsMaterialIdentity identity,
        char[] caPem,
        char[] clientPem,
        char[] keyPem)
    {
        EnsureSnapshotRoot();
        using var rootLease = AcquireRootCoordinationLease();
        ValidateSnapshotRootSecurity(rootLease);
        var retainedSnapshotDirectories = ReapStaleSnapshotDirectories();
        if (retainedSnapshotDirectories >= MaximumSnapshotDirectories)
        {
            throw new UnauthorizedAccessException(
                "Docker TLS snapshot root is at its bounded directory capacity.");
        }

        var nonce = RandomNumberGenerator.GetHexString(64).ToLowerInvariant();
        var directoryPath = Path.Combine(
            _snapshotRootPath,
            CreateSnapshotDirectoryName(Environment.ProcessId, _currentProcessStartUtcTicks, nonce));
        FileStream? ownerLease = null;
        try
        {
            CreatePrivateDirectory(directoryPath);
            ownerLease = CreateSnapshotOwnerLease(directoryPath, nonce);
            var caPath = Path.Combine(directoryPath, "ca.pem");
            var clientPath = Path.Combine(directoryPath, "cert.pem");
            var keyPath = Path.Combine(directoryPath, "key.pem");
            WritePrivateSnapshotFile(caPath, caPem);
            WritePrivateSnapshotFile(clientPath, clientPem);
            WritePrivateSnapshotFile(keyPath, keyPem);
            var snapshot = new DockerClientTlsMaterialSnapshot(identity, caPath, clientPath, keyPath);
            ValidateSnapshotSecurity(snapshot, ownerLease);
            _snapshotDirectoryPath = directoryPath;
            _snapshotOwnerLease = ownerLease;
            ownerLease = null;
            return snapshot;
        }
        catch
        {
            ownerLease?.Dispose();
            try
            {
                DeleteSnapshotDirectorySafely(directoryPath, requireComplete: false);
            }
            catch (Exception exception) when (IsBestEffortCleanupException(exception))
            {
                // Preserve the original snapshot creation failure.
            }
            throw;
        }
    }

    private void EnsureSnapshotRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            if (!Directory.Exists(_snapshotRootPath))
            {
                try
                {
                    CreatePrivateWindowsDirectory(_snapshotRootPath, _windowsOwnerSid!);
                }
                catch (IOException) when (Directory.Exists(_snapshotRootPath))
                {
                    // A peer process using the same service identity won the create race.
                }
            }
            ValidateDirectoryPath(_snapshotRootPath);
            EnsurePrivateWindowsDirectory(_snapshotRootPath, _windowsOwnerSid!);
        }
        else
        {
            if (!Directory.Exists(_snapshotRootPath))
            {
                Directory.CreateDirectory(
                    _snapshotRootPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            ValidateDirectoryPath(_snapshotRootPath);
            EnsurePrivateUnixDirectory(_snapshotRootPath);
        }

        EnsureRootCoordinationFile();
    }

    private void EnsureRootCoordinationFile()
    {
        var path = Path.Combine(_snapshotRootPath, SnapshotRootCoordinationFileName);
        if (!File.Exists(path))
        {
            try
            {
                WritePrivateControlFile(path, SnapshotRootCoordinationProtocol);
            }
            catch (IOException) when (File.Exists(path))
            {
                // A peer process completed the same namespace initialization first.
            }
        }
        ValidatePrivateFile(path, _snapshotRootPath, ownerFullControl: true);
    }

    private FileStream AcquireRootCoordinationLease()
    {
        var path = Path.Combine(_snapshotRootPath, SnapshotRootCoordinationFileName);
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    4096,
                    FileOptions.WriteThrough);
                try
                {
                    ValidatePrivateFile(path, _snapshotRootPath, ownerFullControl: true);
                    if (!ReadBoundedUtf8(stream, MaximumOwnerFileBytes, "Docker TLS snapshot root custody file")
                        .Equals(SnapshotRootCoordinationProtocol, StringComparison.Ordinal))
                    {
                        throw new UnauthorizedAccessException(
                            "Docker TLS snapshot root custody protocol is invalid.");
                    }
                    stream.Position = 0;
                    return stream;
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
            }
            catch (IOException) when (stopwatch.Elapsed < RootCoordinationTimeout)
            {
                Thread.Sleep(25);
            }
        }
    }

    private void ValidateSnapshotRootSecurity(FileStream rootLease)
    {
        ValidateDirectoryPath(_snapshotRootPath);
        if (OperatingSystem.IsWindows())
            EnsurePrivateWindowsDirectory(_snapshotRootPath, _windowsOwnerSid!);
        else
            EnsurePrivateUnixDirectory(_snapshotRootPath);

        var rootLeasePath = Path.Combine(_snapshotRootPath, SnapshotRootCoordinationFileName);
        if (!Path.GetFullPath(rootLease.Name).Equals(
                Path.GetFullPath(rootLeasePath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("Docker TLS snapshot root custody identity drifted.");
        }
        ValidatePrivateFile(rootLeasePath, _snapshotRootPath, ownerFullControl: true);
    }

    private int ReapStaleSnapshotDirectories()
    {
        var entries = new DirectoryInfo(_snapshotRootPath)
            .EnumerateFileSystemInfos()
            .Take(MaximumSnapshotDirectories + 2)
            .ToArray();
        if (entries.Length > MaximumSnapshotDirectories + 1)
        {
            throw new UnauthorizedAccessException(
                "Docker TLS snapshot root exceeds its bounded directory limit.");
        }

        var coordinationFileFound = false;
        var retainedSnapshotDirectories = 0;
        foreach (var entry in entries)
        {
            entry.Refresh();
            if (PathNameComparer.Equals(entry.Name, SnapshotRootCoordinationFileName))
            {
                if (coordinationFileFound || entry is not FileInfo)
                {
                    throw new UnauthorizedAccessException(
                        "Docker TLS snapshot root custody entry is invalid.");
                }
                coordinationFileFound = true;
                ValidatePrivateFile(entry.FullName, _snapshotRootPath, ownerFullControl: true);
                continue;
            }

            if (entry is not DirectoryInfo directory ||
                directory.LinkTarget is not null ||
                (directory.Attributes & FileAttributes.ReparsePoint) != 0 ||
                !TryParseSnapshotDirectoryName(
                    directory.Name,
                    out var processId,
                    out var processStartUtcTicks,
                    out var nonce))
            {
                throw new UnauthorizedAccessException(
                    "Docker TLS snapshot root contains an unmanaged filesystem entry.");
            }

            if (TryReapStaleSnapshotDirectory(directory, processId, processStartUtcTicks, nonce))
                retainedSnapshotDirectories++;
        }

        if (!coordinationFileFound)
            throw new UnauthorizedAccessException("Docker TLS snapshot root custody entry is missing.");
        return retainedSnapshotDirectories;
    }

    private bool TryReapStaleSnapshotDirectory(
        DirectoryInfo directory,
        int processId,
        long processStartUtcTicks,
        string nonce)
    {
        ValidateDirectoryPath(directory.FullName);
        if (OperatingSystem.IsWindows())
            EnsurePrivateWindowsDirectory(directory.FullName, _windowsOwnerSid!);
        else
            EnsurePrivateUnixDirectory(directory.FullName);

        var now = _timeProvider.GetUtcNow();
        var lastWrite = new DateTimeOffset(directory.LastWriteTimeUtc, TimeSpan.Zero);
        if (lastWrite > now)
        {
            throw new UnauthorizedAccessException(
                "Docker TLS snapshot residue has a future filesystem timestamp.");
        }
        if (now - lastWrite < SnapshotReaperMinimumAge)
            return true;

        var ownerState = GetSnapshotOwnerState(processId, processStartUtcTicks, expectedSessionId: null);
        if (ownerState == SnapshotOwnerState.Live)
            return true;
        if (ownerState == SnapshotOwnerState.Unknown)
        {
            throw new UnauthorizedAccessException(
                "Docker TLS snapshot ownership could not be proven stale.");
        }

        var files = ValidateSnapshotDirectoryEntries(directory.FullName, requireComplete: false);
        if (files.TryGetValue(SnapshotOwnerFileName, out var ownerPath))
        {
            FileStream ownerLease;
            try
            {
                ownerLease = new FileStream(
                    ownerPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.None,
                    4096,
                    FileOptions.SequentialScan);
            }
            catch (IOException)
            {
                // The process incarnation marker is stale, but a live holder still owns custody.
                return true;
            }

            using (ownerLease)
            {
                ValidatePrivateFile(ownerPath, directory.FullName, ownerFullControl: false);
                var metadata = ParseSnapshotOwnerMetadata(ReadBoundedUtf8(
                    ownerLease,
                    MaximumOwnerFileBytes,
                    "Docker TLS snapshot owner file"));
                if (metadata.ProcessId != processId ||
                    metadata.ProcessStartUtcTicks != processStartUtcTicks ||
                    !metadata.Nonce.Equals(nonce, StringComparison.Ordinal))
                {
                    throw new UnauthorizedAccessException(
                        "Docker TLS snapshot owner metadata does not match its directory identity.");
                }

                var created = new DateTimeOffset(metadata.CreatedUtcTicks, TimeSpan.Zero);
                if (created > now)
                {
                    throw new UnauthorizedAccessException(
                        "Docker TLS snapshot owner metadata has a future creation time.");
                }
                if (now - created < SnapshotReaperMinimumAge)
                    return true;

                ownerState = GetSnapshotOwnerState(
                    metadata.ProcessId,
                    metadata.ProcessStartUtcTicks,
                    metadata.ProcessSessionId);
                if (ownerState == SnapshotOwnerState.Live)
                    return true;
                if (ownerState == SnapshotOwnerState.Unknown)
                {
                    throw new UnauthorizedAccessException(
                        "Docker TLS snapshot owner metadata could not be proven stale.");
                }
            }
        }

        DeleteSnapshotDirectorySafely(directory.FullName, requireComplete: false);
        if (Directory.Exists(directory.FullName))
        {
            throw new UnauthorizedAccessException(
                "A proven-stale Docker TLS snapshot residue failed safe cleanup.");
        }
        return false;
    }

    private void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            CreatePrivateWindowsDirectory(path, _windowsOwnerSid!);
            ValidateDirectoryPath(path);
            EnsurePrivateWindowsDirectory(path, _windowsOwnerSid!);
            return;
        }

        Directory.CreateDirectory(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        ValidateDirectoryPath(path);
        EnsurePrivateUnixDirectory(path);
    }

    private FileStream CreateSnapshotOwnerLease(string directoryPath, string nonce)
    {
        var path = Path.Combine(directoryPath, SnapshotOwnerFileName);
        var contents = CreateSnapshotOwnerContent(
            Environment.ProcessId,
            _currentProcessStartUtcTicks,
            _currentProcessSessionId,
            nonce,
            _timeProvider.GetUtcNow().UtcTicks);
        var bytes = StrictUtf8.GetBytes(contents);
        FileStream? stream = null;
        try
        {
            stream = new FileStream(
                path,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                4096,
                FileOptions.WriteThrough);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
            if (OperatingSystem.IsWindows())
                SetPrivateWindowsFileSecurity(path, _windowsOwnerSid!, ownerReadOnly: true);
            else
                File.SetUnixFileMode(path, UnixFileMode.UserRead);
            ValidatePrivateFile(path, directoryPath, ownerFullControl: false);
            stream.Position = 0;
            return stream;
        }
        catch
        {
            stream?.Dispose();
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private void WritePrivateSnapshotFile(string path, ReadOnlySpan<char> contents)
    {
        var byteCount = StrictUtf8.GetByteCount(contents);
        var bytes = new byte[byteCount];
        try
        {
            StrictUtf8.GetBytes(contents, bytes);
            using (var stream = new FileStream(
                       path,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       4096,
                       FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            if (OperatingSystem.IsWindows())
                SetPrivateWindowsFileSecurity(path, _windowsOwnerSid!, ownerReadOnly: true);
            else
                File.SetUnixFileMode(path, UnixFileMode.UserRead);
            ValidatePrivateFile(path, Path.GetDirectoryName(path)!, ownerFullControl: false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private void WritePrivateControlFile(string path, string contents)
    {
        var bytes = StrictUtf8.GetBytes(contents);
        try
        {
            using (var stream = new FileStream(
                       path,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       4096,
                       FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
                if (OperatingSystem.IsWindows())
                    SetPrivateWindowsFileSecurity(path, _windowsOwnerSid!, ownerReadOnly: false);
                else
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private void ValidateSnapshotSecurity(DockerClientTlsMaterialSnapshot snapshot)
    {
        var ownerLease = _snapshotOwnerLease ??
            throw new InvalidOperationException("Docker TLS snapshot owner custody is missing.");
        ValidateSnapshotSecurity(snapshot, ownerLease);
    }

    private void ValidateSnapshotSecurity(
        DockerClientTlsMaterialSnapshot snapshot,
        FileStream ownerLease)
    {
        ValidateDirectoryPath(_snapshotRootPath);
        if (OperatingSystem.IsWindows())
            EnsurePrivateWindowsDirectory(_snapshotRootPath, _windowsOwnerSid!);
        else
            EnsurePrivateUnixDirectory(_snapshotRootPath);
        ValidatePrivateFile(
            Path.Combine(_snapshotRootPath, SnapshotRootCoordinationFileName),
            _snapshotRootPath,
            ownerFullControl: true);

        var directoryPath = Path.GetDirectoryName(snapshot.CaCertificatePath) ??
            throw new InvalidOperationException("Docker TLS snapshot path has no parent directory.");
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!string.Equals(Path.GetDirectoryName(directoryPath), _snapshotRootPath, comparison) ||
            !TryParseSnapshotDirectoryName(
                Path.GetFileName(directoryPath),
                out var processId,
                out var processStartUtcTicks,
                out var nonce) ||
            processId != Environment.ProcessId ||
            processStartUtcTicks != _currentProcessStartUtcTicks ||
            !string.Equals(snapshot.CaCertificatePath, Path.Combine(directoryPath, "ca.pem"), comparison) ||
            !string.Equals(snapshot.ClientCertificatePath, Path.Combine(directoryPath, "cert.pem"), comparison) ||
            !string.Equals(snapshot.ClientKeyPath, Path.Combine(directoryPath, "key.pem"), comparison))
        {
            throw new InvalidOperationException("Docker TLS snapshot path identity drifted.");
        }

        ValidateDirectoryPath(directoryPath);
        if (OperatingSystem.IsWindows())
            EnsurePrivateWindowsDirectory(directoryPath, _windowsOwnerSid!);
        else
            EnsurePrivateUnixDirectory(directoryPath);

        var files = ValidateSnapshotDirectoryEntries(directoryPath, requireComplete: true);
        ValidateSnapshotOwnerLease(
            ownerLease,
            files[SnapshotOwnerFileName],
            new SnapshotOwnerMetadata(
                Environment.ProcessId,
                _currentProcessStartUtcTicks,
                _currentProcessSessionId,
                nonce,
                CreatedUtcTicks: 0));
    }

    private Dictionary<string, string> ValidateSnapshotDirectoryEntries(
        string directoryPath,
        bool requireComplete)
    {
        var expectedNames = new HashSet<string>(
            [SnapshotOwnerFileName, "ca.pem", "cert.pem", "key.pem"],
            PathNameComparer);
        var observed = new Dictionary<string, string>(PathNameComparer);
        var entries = new DirectoryInfo(directoryPath)
            .EnumerateFileSystemInfos()
            .Take(MaximumSnapshotEntries + 1)
            .ToArray();
        if (entries.Length > MaximumSnapshotEntries)
        {
            throw new UnauthorizedAccessException(
                "Docker TLS snapshot contains too many filesystem entries.");
        }

        foreach (var entry in entries)
        {
            if (entry is not FileInfo file ||
                !expectedNames.Remove(file.Name) ||
                !observed.TryAdd(file.Name, file.FullName))
            {
                throw new UnauthorizedAccessException(
                    "Docker TLS snapshot contains an unexpected filesystem entry.");
            }
            ValidatePrivateFile(file.FullName, directoryPath, ownerFullControl: false);
            var maximumBytes = file.Name switch
            {
                SnapshotOwnerFileName => MaximumOwnerFileBytes,
                "key.pem" => MaximumPrivateKeyFileBytes,
                _ => MaximumCertificateFileBytes
            };
            if (file.Length > maximumBytes || (requireComplete && file.Length <= 0))
            {
                throw new UnauthorizedAccessException(
                    "Docker TLS snapshot file length is outside its managed bound.");
            }
        }

        if (requireComplete && expectedNames.Count != 0)
            throw new InvalidOperationException("Docker TLS snapshot is missing a required file.");
        return observed;
    }

    private void ValidateSnapshotOwnerLease(
        FileStream ownerLease,
        string ownerPath,
        SnapshotOwnerMetadata expected)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!Path.GetFullPath(ownerLease.Name).Equals(Path.GetFullPath(ownerPath), comparison))
            throw new UnauthorizedAccessException("Docker TLS snapshot owner custody identity drifted.");
        ValidatePrivateFile(ownerPath, Path.GetDirectoryName(ownerPath)!, ownerFullControl: false);

        var metadata = ParseSnapshotOwnerMetadata(ReadBoundedUtf8(
            ownerLease,
            MaximumOwnerFileBytes,
            "Docker TLS snapshot owner file"));
        if (metadata.ProcessId != expected.ProcessId ||
            metadata.ProcessStartUtcTicks != expected.ProcessStartUtcTicks ||
            metadata.ProcessSessionId != expected.ProcessSessionId ||
            !metadata.Nonce.Equals(expected.Nonce, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("Docker TLS snapshot owner custody metadata drifted.");
        }

        try
        {
            using var competingLease = new FileStream(
                ownerPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.None,
                1,
                FileOptions.None);
            throw new UnauthorizedAccessException(
                "Docker TLS snapshot owner custody is no longer bound to its path.");
        }
        catch (IOException)
        {
            // The provider's process-lifetime handle still exclusively owns the path.
        }
    }

    private void ValidatePrivateFile(string path, string expectedParent, bool ownerFullControl)
    {
        var file = new FileInfo(path);
        file.Refresh();
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!file.Exists || file.LinkTarget is not null ||
            (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            !string.Equals(file.DirectoryName, expectedParent, comparison))
        {
            throw new InvalidOperationException(
                "Docker TLS snapshot file is not a regular file in the expected directory.");
        }

        if (OperatingSystem.IsWindows())
            EnsurePrivateWindowsFile(path, _windowsOwnerSid!, ownerFullControl);
        else if (ownerFullControl)
            EnsurePrivateUnixWritableFile(path);
        else
            EnsurePrivateUnixFile(path);
    }

    internal static string CreateSnapshotDirectoryName(
        int processId,
        long processStartUtcTicks,
        string nonce)
    {
        if (processId <= 0 ||
            processStartUtcTicks < 0 ||
            processStartUtcTicks > DateTime.MaxValue.Ticks ||
            nonce.Length != 64 ||
            !IsLowerHex(nonce))
        {
            throw new ArgumentException("Docker TLS snapshot directory identity is invalid.");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{SnapshotDirectoryPrefix}{processId}-{processStartUtcTicks:x16}-{nonce}");
    }

    internal static bool TryParseSnapshotDirectoryName(
        string name,
        out int processId,
        out long processStartUtcTicks,
        out string nonce)
    {
        processId = 0;
        processStartUtcTicks = 0;
        nonce = string.Empty;
        if (!name.StartsWith(SnapshotDirectoryPrefix, StringComparison.Ordinal))
            return false;

        var parts = name[SnapshotDirectoryPrefix.Length..].Split('-', StringSplitOptions.None);
        if (parts.Length != 3 ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out processId) ||
            processId <= 0 ||
            !parts[0].Equals(processId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) ||
            parts[1].Length != 16 ||
            !IsLowerHex(parts[1]) ||
            !ulong.TryParse(parts[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var ticks) ||
            ticks > (ulong)DateTime.MaxValue.Ticks ||
            parts[2].Length != 64 ||
            !IsLowerHex(parts[2]))
        {
            processId = 0;
            processStartUtcTicks = 0;
            return false;
        }

        processStartUtcTicks = checked((long)ticks);
        nonce = parts[2];
        return true;
    }

    internal static string CreateSnapshotOwnerContent(
        int processId,
        long processStartUtcTicks,
        int processSessionId,
        string nonce,
        long createdUtcTicks)
    {
        _ = CreateSnapshotDirectoryName(processId, processStartUtcTicks, nonce);
        if (processSessionId < -1 || createdUtcTicks < 0 || createdUtcTicks > DateTime.MaxValue.Ticks)
            throw new ArgumentException("Docker TLS snapshot owner metadata is invalid.");
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{SnapshotOwnerProtocol}\n" +
            $"pid={processId}\n" +
            $"process-start-utc-ticks={processStartUtcTicks}\n" +
            $"process-session-id={processSessionId}\n" +
            $"nonce={nonce}\n" +
            $"created-utc-ticks={createdUtcTicks}\n");
    }

    private static SnapshotOwnerMetadata ParseSnapshotOwnerMetadata(string contents)
    {
        var lines = contents.Split('\n', StringSplitOptions.None);
        if (lines.Length != 7 ||
            lines[0] != SnapshotOwnerProtocol ||
            lines[6].Length != 0 ||
            !TryParseCanonicalInt32(lines[1], "pid=", minimum: 1, out var processId) ||
            !TryParseCanonicalInt64(
                lines[2],
                "process-start-utc-ticks=",
                minimum: 0,
                maximum: DateTime.MaxValue.Ticks,
                out var processStartUtcTicks) ||
            !TryParseCanonicalInt32(lines[3], "process-session-id=", minimum: -1, out var processSessionId) ||
            !lines[4].StartsWith("nonce=", StringComparison.Ordinal) ||
            lines[4].Length != "nonce=".Length + 64 ||
            !IsLowerHex(lines[4]["nonce=".Length..]) ||
            !TryParseCanonicalInt64(
                lines[5],
                "created-utc-ticks=",
                minimum: 0,
                maximum: DateTime.MaxValue.Ticks,
                out var createdUtcTicks))
        {
            throw new UnauthorizedAccessException("Docker TLS snapshot owner metadata is malformed.");
        }

        return new SnapshotOwnerMetadata(
            processId,
            processStartUtcTicks,
            processSessionId,
            lines[4]["nonce=".Length..],
            createdUtcTicks);
    }

    private static bool TryParseCanonicalInt32(
        string value,
        string prefix,
        int minimum,
        out int parsed)
    {
        parsed = 0;
        if (!value.StartsWith(prefix, StringComparison.Ordinal) ||
            !int.TryParse(value.AsSpan(prefix.Length), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out parsed) ||
            parsed < minimum)
        {
            return false;
        }
        return value.AsSpan(prefix.Length).SequenceEqual(
            parsed.ToString(CultureInfo.InvariantCulture));
    }

    private static bool TryParseCanonicalInt64(
        string value,
        string prefix,
        long minimum,
        long maximum,
        out long parsed)
    {
        parsed = 0;
        if (!value.StartsWith(prefix, StringComparison.Ordinal) ||
            !long.TryParse(value.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out parsed) ||
            parsed < minimum ||
            parsed > maximum)
        {
            return false;
        }
        return value.AsSpan(prefix.Length).SequenceEqual(
            parsed.ToString(CultureInfo.InvariantCulture));
    }

    private SnapshotOwnerState GetSnapshotOwnerState(
        int processId,
        long processStartUtcTicks,
        int? expectedSessionId)
    {
        if (processId == Environment.ProcessId)
        {
            if (processStartUtcTicks != _currentProcessStartUtcTicks)
                return SnapshotOwnerState.Stale;
            return expectedSessionId is null or < 0 || expectedSessionId == _currentProcessSessionId
                ? SnapshotOwnerState.Live
                : SnapshotOwnerState.Stale;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited)
                return SnapshotOwnerState.Stale;
            if (process.StartTime.ToUniversalTime().Ticks != processStartUtcTicks)
                return SnapshotOwnerState.Stale;
            if (expectedSessionId is >= 0 && process.SessionId != expectedSessionId)
                return SnapshotOwnerState.Stale;
            return SnapshotOwnerState.Live;
        }
        catch (ArgumentException)
        {
            return SnapshotOwnerState.Stale;
        }
        catch (InvalidOperationException)
        {
            return SnapshotOwnerState.Stale;
        }
        catch (Exception exception) when (exception is Win32Exception or NotSupportedException)
        {
            return SnapshotOwnerState.Unknown;
        }
    }

    private static (long StartUtcTicks, int SessionId) GetCurrentProcessIdentity()
    {
        using var process = Process.GetCurrentProcess();
        var startUtcTicks = process.StartTime.ToUniversalTime().Ticks;
        try
        {
            return (startUtcTicks, process.SessionId);
        }
        catch (Exception exception) when (exception is Win32Exception or NotSupportedException)
        {
            return (startUtcTicks, -1);
        }
    }

    private static bool IsLowerHex(string value)
    {
        foreach (var character in value)
        {
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
        }
        return true;
    }

    private static string ReadBoundedUtf8(FileStream stream, int maximumBytes, string purpose)
    {
        if (!stream.CanSeek)
            throw new UnauthorizedAccessException($"{purpose} is not seekable.");
        var length = stream.Length;
        if (length is <= 0 || length > maximumBytes)
            throw new UnauthorizedAccessException($"{purpose} has an invalid length.");

        var bytes = new byte[checked((int)length)];
        try
        {
            stream.Position = 0;
            stream.ReadExactly(bytes);
            if (bytes.AsSpan().Contains((byte)0))
                throw new UnauthorizedAccessException($"{purpose} contains a NUL byte.");
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw new UnauthorizedAccessException($"{purpose} is not strict UTF-8.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static void ValidateDirectoryPath(string path)
    {
        var directory = new DirectoryInfo(path);
        directory.Refresh();
        if (!directory.Exists || directory.LinkTarget is not null ||
            (directory.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("Docker TLS snapshot directory is not a regular directory.");
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static void EnsurePrivateUnixDirectory(string path)
    {
        if (File.GetUnixFileMode(path) !=
            (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute))
        {
            throw new UnauthorizedAccessException("Docker TLS snapshot directory permissions must remain 0700.");
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static void EnsurePrivateUnixFile(string path)
    {
        if (File.GetUnixFileMode(path) != UnixFileMode.UserRead)
            throw new UnauthorizedAccessException("Docker TLS snapshot file permissions must remain 0400.");
    }

    [UnsupportedOSPlatform("windows")]
    private static void EnsurePrivateUnixWritableFile(string path)
    {
        if (File.GetUnixFileMode(path) != (UnixFileMode.UserRead | UnixFileMode.UserWrite))
            throw new UnauthorizedAccessException("Docker TLS snapshot custody file permissions must remain 0600.");
    }

    [SupportedOSPlatform("windows")]
    private static string GetCurrentWindowsOwnerSid() =>
        WindowsIdentity.GetCurrent().User?.Value ??
        throw new InvalidOperationException("The current Windows process identity does not have an owner SID.");

    [SupportedOSPlatform("windows")]
    private static IReadOnlyDictionary<string, FileSystemRights> GetPrivateWindowsRules(
        string ownerSid,
        bool ownerFullControl)
    {
        var rules = new Dictionary<string, FileSystemRights>(StringComparer.Ordinal)
        {
            [new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value] = FileSystemRights.FullControl,
            [new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value] = FileSystemRights.FullControl
        };
        rules[ownerSid] = ownerFullControl || rules.ContainsKey(ownerSid)
            ? FileSystemRights.FullControl
            : FileSystemRights.Read | FileSystemRights.Synchronize;
        return rules;
    }

    [SupportedOSPlatform("windows")]
    private static void CreatePrivateWindowsDirectory(string path, string ownerSid)
    {
        var security = new DirectorySecurity();
        ConfigurePrivateWindowsSecurity(security, ownerSid, isDirectory: true, ownerReadOnly: false);
        security.CreateDirectory(path);
    }

    [SupportedOSPlatform("windows")]
    private static void SetPrivateWindowsFileSecurity(
        string path,
        string ownerSid,
        bool ownerReadOnly)
    {
        var security = new FileSecurity();
        ConfigurePrivateWindowsSecurity(security, ownerSid, isDirectory: false, ownerReadOnly);
        new FileInfo(path).SetAccessControl(security);
    }

    [SupportedOSPlatform("windows")]
    private static void ConfigurePrivateWindowsSecurity(
        FileSystemSecurity security,
        string ownerSid,
        bool isDirectory,
        bool ownerReadOnly)
    {
        security.SetOwner(new SecurityIdentifier(ownerSid));
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var expected = GetPrivateWindowsRules(
            ownerSid,
            ownerFullControl: isDirectory || !ownerReadOnly);
        foreach (var pair in expected)
        {
            var sid = new SecurityIdentifier(pair.Key);
            var rule = isDirectory
                ? new FileSystemAccessRule(
                    sid,
                    pair.Value,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow)
                : new FileSystemAccessRule(sid, pair.Value, AccessControlType.Allow);
            security.AddAccessRule(rule);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void EnsurePrivateWindowsDirectory(string path, string ownerSid) =>
        EnsurePrivateWindowsSecurity(
            new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access),
            ownerSid,
            isDirectory: true,
            ownerFullControl: true);

    [SupportedOSPlatform("windows")]
    private static void EnsurePrivateWindowsFile(
        string path,
        string ownerSid,
        bool ownerFullControl) =>
        EnsurePrivateWindowsSecurity(
            new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access),
            ownerSid,
            isDirectory: false,
            ownerFullControl);

    [SupportedOSPlatform("windows")]
    private static void EnsurePrivateWindowsSecurity(
        FileSystemSecurity security,
        string ownerSid,
        bool isDirectory,
        bool ownerFullControl)
    {
        var expected = GetPrivateWindowsRules(ownerSid, ownerFullControl);
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner ||
            !owner.Value.Equals(ownerSid, StringComparison.Ordinal) ||
            !security.AreAccessRulesProtected)
        {
            throw new UnauthorizedAccessException("Docker TLS snapshot Windows owner or DACL protection drifted.");
        }

        var rules = security
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToArray();
        if (rules.Length != expected.Count)
            throw new UnauthorizedAccessException("Docker TLS snapshot Windows DACL contains an unexpected rule.");

        var observed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            var sid = ((SecurityIdentifier)rule.IdentityReference).Value;
            if (!expected.TryGetValue(sid, out var rights) ||
                !observed.Add(sid) ||
                rule.AccessControlType != AccessControlType.Allow ||
                rule.FileSystemRights != rights ||
                rule.IsInherited ||
                rule.PropagationFlags != PropagationFlags.None ||
                rule.InheritanceFlags != (isDirectory
                    ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit
                    : InheritanceFlags.None))
            {
                throw new UnauthorizedAccessException(
                    $"Docker TLS snapshot Windows DACL contains an unsafe rule: " +
                    $"rights={rule.FileSystemRights}, expected={rights}, " +
                    $"inheritance={rule.InheritanceFlags}, propagation={rule.PropagationFlags}, " +
                    $"inherited={rule.IsInherited}, type={rule.AccessControlType}.");
            }
        }
    }

    public void Dispose()
    {
        FileStream? ownerLease;
        string? path;
        lock (_snapshotSync)
        {
            if (_disposed != 0)
                return;
            _disposed = 1;
            ownerLease = _snapshotOwnerLease;
            _snapshotOwnerLease = null;
            path = _snapshotDirectoryPath;
            _snapshotDirectoryPath = null;
        }

        ownerLease?.Dispose();
        if (path is not null)
            TryDeleteSnapshotDirectory(path);
    }

    private void TryDeleteSnapshotDirectory(string path)
    {
        try
        {
            EnsureSnapshotRoot();
            using var rootLease = AcquireRootCoordinationLease();
            ValidateSnapshotRootSecurity(rootLease);
            DeleteSnapshotDirectorySafely(path, requireComplete: false);
        }
        catch (Exception exception) when (IsBestEffortCleanupException(exception))
        {
            // Best-effort disposal must not obscure the original execution result.
        }
    }

    private static bool IsBestEffortCleanupException(Exception exception) =>
        exception is IOException or
            UnauthorizedAccessException or
            ArgumentException or
            InvalidOperationException or
            NotSupportedException or
            System.Security.SecurityException;

    private void DeleteSnapshotDirectorySafely(string path, bool requireComplete)
    {
        var fullPath = Path.GetFullPath(path);
        var expectedParent = Path.GetFullPath(_snapshotRootPath);
        if (!string.Equals(
                Path.GetDirectoryName(fullPath),
                expectedParent,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
            !TryParseSnapshotDirectoryName(Path.GetFileName(fullPath), out _, out _, out _))
        {
            throw new UnauthorizedAccessException("Docker TLS snapshot cleanup path escaped its root.");
        }

        if (!Directory.Exists(fullPath))
            return;
        ValidateDirectoryPath(fullPath);
        if (OperatingSystem.IsWindows())
            EnsurePrivateWindowsDirectory(fullPath, _windowsOwnerSid!);
        else
            EnsurePrivateUnixDirectory(fullPath);
        var files = ValidateSnapshotDirectoryEntries(fullPath, requireComplete);
        foreach (var fileName in new[] { "key.pem", "cert.pem", "ca.pem", SnapshotOwnerFileName })
        {
            if (files.TryGetValue(fileName, out var filePath))
                File.Delete(filePath);
        }
        Directory.Delete(fullPath, recursive: false);
    }

    private enum SnapshotOwnerState
    {
        Live,
        Stale,
        Unknown
    }

    private sealed record SnapshotOwnerMetadata(
        int ProcessId,
        long ProcessStartUtcTicks,
        int ProcessSessionId,
        string Nonce,
        long CreatedUtcTicks);

    private static void ValidateCertificatePem(
        ReadOnlySpan<char> pem,
        int maximumCount,
        string purpose)
    {
        var count = ValidatePemBlocks(
            pem,
            static label => label.SequenceEqual("CERTIFICATE"),
            $"Docker {purpose} certificate bundle contains an unsupported PEM block.");
        if (count is < 1 || count > maximumCount)
        {
            throw new InvalidOperationException(
                $"Docker {purpose} certificate bundle contains an invalid certificate count.");
        }
    }

    private static void ValidatePrivateKeyPem(ReadOnlySpan<char> pem)
    {
        var count = ValidatePemBlocks(
            pem,
            static label =>
                label.SequenceEqual("PRIVATE KEY") ||
                label.SequenceEqual("RSA PRIVATE KEY") ||
                label.SequenceEqual("EC PRIVATE KEY"),
            "Docker client private key contains an unsupported or encrypted PEM block.");
        if (count != 1)
            throw new InvalidOperationException("Docker client private key must contain exactly one key.");
    }

    private static int ValidatePemBlocks(
        ReadOnlySpan<char> pem,
        Func<ReadOnlySpan<char>, bool> isAllowedLabel,
        string invalidBlockMessage)
    {
        var count = 0;
        var offset = 0;
        while (offset < pem.Length)
        {
            var remaining = pem[offset..];
            if (!PemEncoding.TryFind(remaining, out var fields))
            {
                if (!IsAsciiWhitespace(remaining))
                    throw new InvalidOperationException(invalidBlockMessage);
                break;
            }

            var locationStart = fields.Location.Start.GetOffset(remaining.Length);
            if (!IsAsciiWhitespace(remaining[..locationStart]))
                throw new InvalidOperationException(invalidBlockMessage);
            if (!isAllowedLabel(remaining[fields.Label]))
                throw new InvalidOperationException(invalidBlockMessage);

            count++;
            offset += fields.Location.End.GetOffset(remaining.Length);
        }
        return count;
    }

    private static bool IsAsciiWhitespace(ReadOnlySpan<char> value)
    {
        foreach (var character in value)
        {
            if (character is not (' ' or '\t' or '\r' or '\n'))
                return false;
        }
        return true;
    }

    private static CertificateCollectionLease ImportCertificates(
        ReadOnlySpan<char> pem,
        int maximumCount,
        string purpose)
    {
        var collection = new X509Certificate2Collection();
        try
        {
            collection.ImportFromPem(pem);
            if (collection.Count is < 1 || collection.Count > maximumCount)
            {
                throw new InvalidOperationException(
                    $"Docker {purpose} certificate bundle contains an invalid certificate count.");
            }

            var certificates = collection.Cast<X509Certificate2>().ToArray();
            var fingerprints = new HashSet<string>(StringComparer.Ordinal);
            foreach (var certificate in certificates)
            {
                if (!fingerprints.Add(Hash(certificate.RawDataMemory.Span)))
                    throw new InvalidOperationException($"Docker {purpose} certificate bundle contains a duplicate certificate.");
            }
            return new CertificateCollectionLease(certificates);
        }
        catch
        {
            foreach (var certificate in collection)
                certificate.Dispose();
            throw;
        }
    }

    private static X509Certificate2 CreateClientCertificateWithPrivateKey(
        ReadOnlySpan<char> certificatePem,
        ReadOnlySpan<char> privateKeyPem)
    {
        var certificate = X509Certificate2.CreateFromPem(certificatePem, privateKeyPem);
        if (!certificate.HasPrivateKey)
        {
            certificate.Dispose();
            throw new InvalidOperationException("Docker client certificate has no private key.");
        }
        return certificate;
    }

    private static void ValidateCaCertificates(
        IReadOnlyList<X509Certificate2> certificates,
        DateTimeOffset now)
    {
        foreach (var certificate in certificates)
        {
            ValidateCertificateTime(certificate, now, "CA");
            var constraints = GetSingleExtension<X509BasicConstraintsExtension>(certificate);
            if (constraints is null || !constraints.CertificateAuthority)
                throw new InvalidOperationException("Docker CA bundle contains a non-CA certificate.");

            var keyUsage = GetSingleExtension<X509KeyUsageExtension>(certificate);
            if (keyUsage is not null &&
                (keyUsage.KeyUsages & X509KeyUsageFlags.KeyCertSign) == 0)
            {
                throw new InvalidOperationException("Docker CA certificate cannot sign certificates.");
            }
        }
    }

    private static void ValidateClientCertificates(
        IReadOnlyList<X509Certificate2> certificates,
        DateTimeOffset now)
    {
        var leaf = certificates[0];
        ValidateCertificateTime(leaf, now, "client leaf");
        var constraints = GetSingleExtension<X509BasicConstraintsExtension>(leaf);
        if (constraints?.CertificateAuthority == true)
            throw new InvalidOperationException("Docker client leaf certificate cannot be a CA certificate.");

        var keyUsage = GetSingleExtension<X509KeyUsageExtension>(leaf);
        if (keyUsage is not null && (keyUsage.KeyUsages & X509KeyUsageFlags.DigitalSignature) == 0)
            throw new InvalidOperationException("Docker client certificate must permit digital signatures.");

        var enhancedKeyUsage = GetSingleExtension<X509EnhancedKeyUsageExtension>(leaf);
        if (enhancedKeyUsage is null || enhancedKeyUsage.EnhancedKeyUsages.Count != 1 ||
            !string.Equals(
                enhancedKeyUsage.EnhancedKeyUsages[0]?.Value,
                ClientAuthenticationOid,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Docker client certificate must be dedicated to TLS client authentication.");
        }

        for (var index = 1; index < certificates.Count; index++)
        {
            var certificate = certificates[index];
            ValidateCertificateTime(certificate, now, "client chain");
            var chainConstraints = GetSingleExtension<X509BasicConstraintsExtension>(certificate);
            if (chainConstraints is null || !chainConstraints.CertificateAuthority)
                throw new InvalidOperationException("Docker client certificate chain contains a non-CA issuer.");
        }
    }

    private static void ValidateClientCertificateChain(
        IReadOnlyList<X509Certificate2> caCertificates,
        IReadOnlyList<X509Certificate2> clientCertificates,
        DateTimeOffset now)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.VerificationTime = now.UtcDateTime;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ClientAuthenticationOid));
        foreach (var certificate in caCertificates)
            chain.ChainPolicy.CustomTrustStore.Add(certificate);
        for (var index = 1; index < clientCertificates.Count; index++)
            chain.ChainPolicy.ExtraStore.Add(clientCertificates[index]);

        if (!chain.Build(clientCertificates[0]) || chain.ChainElements.Count < 2)
        {
            throw new InvalidOperationException(
                "Docker client certificate chain does not build to the configured CA trust set.");
        }

        var trustAnchor = chain.ChainElements[^1].Certificate;
        if (!ContainsCertificate(caCertificates, trustAnchor))
        {
            throw new InvalidOperationException(
                "Docker client certificate chain did not terminate at a configured CA certificate.");
        }

        foreach (var element in chain.ChainElements.Cast<X509ChainElement>().Skip(1))
        {
            if (!ContainsCertificate(caCertificates, element.Certificate) &&
                !ContainsCertificate(clientCertificates, element.Certificate))
            {
                throw new InvalidOperationException(
                    "Docker client certificate chain used certificate material outside the configured snapshot.");
            }
        }

        for (var index = 1; index < clientCertificates.Count; index++)
        {
            if (!ContainsCertificate(chain.ChainElements, clientCertificates[index]))
            {
                throw new InvalidOperationException(
                    "Docker client certificate bundle contains a certificate outside the verified chain.");
            }
        }
    }

    private static bool ContainsCertificate(
        IEnumerable<X509Certificate2> certificates,
        X509Certificate2 candidate)
    {
        foreach (var certificate in certificates)
        {
            if (CryptographicOperations.FixedTimeEquals(
                    certificate.RawDataMemory.Span,
                    candidate.RawDataMemory.Span))
            {
                return true;
            }
        }
        return false;
    }

    private static bool ContainsCertificate(
        X509ChainElementCollection elements,
        X509Certificate2 candidate)
    {
        foreach (var element in elements)
        {
            if (CryptographicOperations.FixedTimeEquals(
                    element.Certificate.RawDataMemory.Span,
                    candidate.RawDataMemory.Span))
            {
                return true;
            }
        }
        return false;
    }

    private static void ValidateCertificateTime(
        X509Certificate2 certificate,
        DateTimeOffset now,
        string purpose)
    {
        var notBefore = new DateTimeOffset(certificate.NotBefore.ToUniversalTime(), TimeSpan.Zero);
        var notAfter = new DateTimeOffset(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero);
        if (now < notBefore || now >= notAfter)
            throw new InvalidOperationException($"Docker {purpose} certificate is not currently valid.");
    }

    private static TExtension? GetSingleExtension<TExtension>(X509Certificate2 certificate)
        where TExtension : X509Extension
    {
        TExtension? result = null;
        foreach (var extension in certificate.Extensions)
        {
            if (extension is not TExtension typed)
                continue;
            if (result is not null)
                throw new InvalidOperationException("Docker certificate contains a duplicate security extension.");
            result = typed;
        }
        return result;
    }

    private static void ValidateSupportedPrivateKey(X509Certificate2 certificate)
    {
        using var rsa = certificate.GetRSAPrivateKey();
        if (rsa is not null)
        {
            if (rsa.KeySize < 2048)
                throw new InvalidOperationException("Docker client RSA private key must be at least 2048 bits.");
            return;
        }
        using var ecdsa = certificate.GetECDsaPrivateKey();
        if (ecdsa is not null)
        {
            if (ecdsa.KeySize is not (256 or 384 or 521))
                throw new InvalidOperationException("Docker client ECDSA private key curve is not supported.");
            return;
        }
        throw new InvalidOperationException("Docker client private key algorithm is not supported.");
    }

    private static bool IdentityEquals(
        DockerClientTlsMaterialIdentity left,
        DockerClientTlsMaterialIdentity right) =>
        string.Equals(left.CaCertificateBundleSha256, right.CaCertificateBundleSha256, StringComparison.Ordinal) &&
        left.CaCertificateCount == right.CaCertificateCount &&
        string.Equals(left.ClientCertificateBundleSha256, right.ClientCertificateBundleSha256, StringComparison.Ordinal) &&
        left.ClientCertificateCount == right.ClientCertificateCount &&
        string.Equals(left.ClientLeafCertificateSha256, right.ClientLeafCertificateSha256, StringComparison.Ordinal) &&
        string.Equals(left.ClientPublicKeySpkiSha256, right.ClientPublicKeySpkiSha256, StringComparison.Ordinal);

    private static string ComputeCertificateBundleSha256(
        string domain,
        IReadOnlyList<X509Certificate2> certificates,
        bool setSemantic)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, Encoding.UTF8.GetBytes(domain));
        Span<byte> count = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(count, certificates.Count);
        hash.AppendData(count);
        IEnumerable<X509Certificate2> orderedCertificates = setSemantic
            ? certificates.OrderBy(
                static certificate => Hash(certificate.RawDataMemory.Span),
                StringComparer.Ordinal)
            : certificates;
        foreach (var certificate in orderedCertificates)
            Append(hash, certificate.RawDataMemory.Span);
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static void Append(IncrementalHash hash, ReadOnlySpan<byte> value)
    {
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(length, value.Length);
        hash.AppendData(length);
        hash.AppendData(value);
    }

    private static string Hash(ReadOnlySpan<byte> value) =>
        Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();

    private static char[] ReadPemFile(string path, int maximumBytes, bool privateKey)
    {
        ValidateFilePath(path, privateKey);
        var bytes = new byte[maximumBytes + 1];
        var count = 0;
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                4096,
                FileOptions.SequentialScan);
            while (count < bytes.Length)
            {
                var read = stream.Read(bytes, count, bytes.Length - count);
                if (read == 0)
                    break;
                count += read;
            }
            if (count == 0 || count > maximumBytes || stream.ReadByte() >= 0)
                throw new InvalidOperationException("Docker TLS material file is empty or exceeds its size limit.");

            ValidateFilePath(path, privateKey);
            var characters = new char[StrictUtf8.GetCharCount(bytes, 0, count)];
            StrictUtf8.GetChars(bytes, 0, count, characters, 0);
            if (characters.AsSpan().IndexOf('\0') >= 0)
                throw new InvalidOperationException("Docker TLS material contains a NUL character.");
            return characters;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or NotSupportedException or
            ArgumentException or DecoderFallbackException)
        {
            throw new InvalidOperationException("Docker TLS material file could not be read safely.", exception);
        }
        finally
        {
            if (privateKey)
                CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static void ValidateFilePath(string path, bool privateKey)
    {
        if (!AgentExecutionOptions.IsCanonicalAbsoluteDockerClientPath(path))
            throw new InvalidOperationException("Docker TLS material path is not canonical and absolute.");

        var file = new FileInfo(path);
        file.Refresh();
        if (!file.Exists || file.LinkTarget is not null ||
            (file.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("Docker TLS material must be a regular non-link file.");
        }

        for (var directory = file.Directory; directory is not null; directory = directory.Parent)
        {
            directory.Refresh();
            if (directory.LinkTarget is not null ||
                (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException("Docker TLS material path cannot traverse a linked directory.");
            }
        }

        if (privateKey && !OperatingSystem.IsWindows())
            ValidatePrivateKeyUnixMode(path);
    }

    [UnsupportedOSPlatform("windows")]
    private static void ValidatePrivateKeyUnixMode(string path)
    {
        var mode = File.GetUnixFileMode(path);
        const UnixFileMode forbidden =
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.UserExecute;
        if ((mode & forbidden) != 0 || (mode & UnixFileMode.UserRead) == 0)
        {
            throw new InvalidOperationException("Docker client private key file permissions are too broad.");
        }
    }

    private sealed class CertificateCollectionLease : IDisposable
    {
        public CertificateCollectionLease(IReadOnlyList<X509Certificate2> certificates) =>
            Certificates = certificates;

        public IReadOnlyList<X509Certificate2> Certificates { get; }

        public void Dispose()
        {
            foreach (var certificate in Certificates)
                certificate.Dispose();
        }
    }
}
