using System.Data;
using System.Data.Common;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Observability;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.Coordination;

/// <summary>
/// Cross-process exclusive source mutation lease backed by SQL Server <c>sp_getapplock</c>.
/// The lease owns a dedicated, non-pooled SQL session and continuously proves that the session
/// still owns the application lock. Connection loss cancels <see cref="IProjectLockLease.LeaseLostToken"/>
/// and every mutation must call <see cref="IProjectLockLease.EnsureActiveAsync"/> immediately before
/// touching the filesystem or Git repository.
/// </summary>
internal delegate Task<ISqlServerProjectLockSession> SqlServerProjectLockSessionFactory(
    string connectionString,
    string resource,
    int lockTimeoutMilliseconds,
    TimeSpan cleanupTimeout,
    CancellationToken cancellationToken);

public sealed class SqlServerProjectLockProvider
    : IProjectLockProvider
{
    private const string PathResourcePrefix = "coding-agent:source:v1:";
    private const string ValidationResource = "coding-agent:source:validation:v1";
    private static readonly TimeSpan OwnershipProbeInterval = TimeSpan.FromSeconds(2);
    private readonly string _connectionString;
    private readonly IGitTool _gitTool;
    private readonly SourceMutationLockIdentityMode _identityMode;
    private readonly int _sqlAcquireTimeoutMilliseconds;
    private readonly TimeSpan _sqlCleanupTimeout;
    private readonly SqlServerProjectLockSessionFactory _sessionFactory;

    public SqlServerProjectLockProvider(string connectionString, IGitTool gitTool)
        : this(
            connectionString,
            gitTool,
            new SourceMutationLockOptions(),
            SqlServerProjectLockSession.AcquireAsync)
    {
    }

    public SqlServerProjectLockProvider(
        string connectionString,
        IGitTool gitTool,
        SourceMutationLockOptions options)
        : this(connectionString, gitTool, options, SqlServerProjectLockSession.AcquireAsync)
    {
    }

    internal SqlServerProjectLockProvider(
        string connectionString,
        IGitTool gitTool,
        SourceMutationLockOptions options,
        SqlServerProjectLockSessionFactory sessionFactory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _gitTool = gitTool ?? throw new ArgumentNullException(nameof(gitTool));
        ArgumentNullException.ThrowIfNull(options);
        // One provider must never split its lock namespace when the shared options object changes.
        // A mode switch requires a new provider and coordinated draining of older Workers.
        _identityMode = options.IdentityMode;
        if (options.SqlAcquireTimeoutSeconds is
            < SourceMutationLockOptions.MinSqlAcquireTimeoutSeconds or
            > SourceMutationLockOptions.MaxSqlAcquireTimeoutSeconds)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.SqlAcquireTimeoutSeconds,
                "The SQL source mutation lock acquisition timeout must be between 1 and 300 seconds.");
        }

        if (options.SqlCleanupTimeoutSeconds is
            < SourceMutationLockOptions.MinSqlCleanupTimeoutSeconds or
            > SourceMutationLockOptions.MaxSqlCleanupTimeoutSeconds)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.SqlCleanupTimeoutSeconds,
                "The SQL source mutation lock cleanup timeout must be between 1 and 120 seconds.");
        }

        _sqlAcquireTimeoutMilliseconds = checked(options.SqlAcquireTimeoutSeconds * 1000);
        _sqlCleanupTimeout = TimeSpan.FromSeconds(options.SqlCleanupTimeoutSeconds);
        _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));

        var builder = new SqlConnectionStringBuilder(connectionString)
        {
            Pooling = false,
            ConnectRetryCount = 0,
            ApplicationName = "CodingAgent.SourceMutationLock"
        };
        _connectionString = builder.ConnectionString;
    }

    public ValueTask<IProjectLockLease> AcquireAsync(
        string projectPath,
        CancellationToken cancellationToken) =>
        AcquireAsync(new ProjectLockRequest(projectPath), cancellationToken);

    public async ValueTask<IProjectLockLease> AcquireAsync(
        ProjectLockRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ProjectPath);
        var resource = _identityMode switch
        {
            SourceMutationLockIdentityMode.Path => await ResolvePathResourceAsync(
                request.ProjectPath,
                cancellationToken),
            SourceMutationLockIdentityMode.Explicit => CreateExplicitResource(
                request.SourceIdentity ?? throw new InvalidOperationException(
                    "SourceMutationLock:IdentityMode=Explicit requires AgentRunRequest.SourceIdentity.")),
            _ => throw new InvalidOperationException(
                $"Unsupported source mutation lock identity mode '{_identityMode}'.")
        };
        return await AcquireResourceAsync(resource, cancellationToken);
    }

    /// <summary>Proves at host startup that the runtime identity can acquire, probe, and release app locks.</summary>
    public async Task ValidateAsync(CancellationToken cancellationToken)
    {
        await using var lease = await AcquireResourceAsync(
            ValidationResource,
            cancellationToken);
        await lease.EnsureActiveAsync(cancellationToken);
    }

    private async Task<IProjectLockLease> AcquireResourceAsync(
        string resource,
        CancellationToken cancellationToken)
    {
        var session = await _sessionFactory(
            _connectionString,
            resource,
            _sqlAcquireTimeoutMilliseconds,
            _sqlCleanupTimeout,
            cancellationToken);
        SqlServerProjectLockLease? lease = null;
        try
        {
            lease = new SqlServerProjectLockLease(
                session,
                resource,
                OwnershipProbeInterval,
                _sqlCleanupTimeout);
            await lease.EnsureActiveAsync(cancellationToken);
            return lease;
        }
        catch
        {
            try
            {
                if (lease is not null)
                    await lease.DisposeAsync();
                else
                    await TryCleanupSessionAfterAcquisitionFailureAsync(session);
            }
            catch
            {
                // Cleanup is bounded and best effort. Preserve the acquisition failure as the
                // authoritative result; a cleanup timeout cannot rewrite why acquisition failed.
            }

            throw;
        }
    }

    private async Task TryCleanupSessionAfterAcquisitionFailureAsync(
        ISqlServerProjectLockSession session)
    {
        var disposeTask = Task.Run(
            async () => await session.DisposeAsync(),
            CancellationToken.None);
        try
        {
            await disposeTask.WaitAsync(_sqlCleanupTimeout);
        }
        catch (TimeoutException)
        {
            ObserveInBackground(disposeTask);
            AbortSessionWithoutThrowing(session);
        }
        catch
        {
            // A failed asynchronous dispose cannot prove that the dedicated SQL connection was
            // terminated. Abort is terminal best effort; the acquisition failure stays authoritative.
            AbortSessionWithoutThrowing(session);
        }
    }

    private static void AbortSessionWithoutThrowing(ISqlServerProjectLockSession session)
    {
        try
        {
            session.Abort();
        }
        catch
        {
            // The lease-construction/acquisition failure remains authoritative.
        }
    }


    private static void ObserveInBackground(Task task) =>
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    internal static string CreateExplicitResource(string sourceIdentity) =>
        SourceMutationLockResource.CreateExplicit(sourceIdentity);

    private async Task<string> ResolvePathResourceAsync(
        string projectPath,
        CancellationToken cancellationToken)
    {
        var canonicalPath = Path.GetFullPath(projectPath);
        var repositoryRoot = await _gitTool.GetRepositoryRootAsync(canonicalPath, cancellationToken);
        if (!string.IsNullOrWhiteSpace(repositoryRoot))
            canonicalPath = Path.GetFullPath(repositoryRoot);

        canonicalPath = NormalizePathIdentity(canonicalPath);
        var digest = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(canonicalPath))).ToLowerInvariant();
        return PathResourcePrefix + digest;
    }

    private static string NormalizePathIdentity(string path)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))
            .Replace('\\', '/');
        return OperatingSystem.IsWindows() ? normalized.ToUpperInvariant() : normalized;
    }
}

internal interface ISqlServerProjectLockSession : IAsyncDisposable
{
    event Action? ConnectionLost;

    bool IsOpen { get; }

    Task ProbeOwnershipAsync(CancellationToken cancellationToken);

    Task ReleaseAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Initiates terminal best-effort session closure without waiting for provider I/O. Implementations
    /// must return promptly and must keep any late asynchronous fault observed.
    /// </summary>
    void Abort();
}

internal sealed class SqlServerProjectLockSession : ISqlServerProjectLockSession
{
    private const int OperationalCommandTimeoutSeconds = 15;
    private const int AcquireCommandTimeoutMarginSeconds = 15;
    private readonly SqlConnection _connection;
    private readonly string _resource;
    private int _abortStarted;
    private int _disposed;
    private int _stateChangeDetached;

    private SqlServerProjectLockSession(SqlConnection connection, string resource)
    {
        _connection = connection;
        _resource = resource;
        _connection.StateChange += OnConnectionStateChange;
    }

    public event Action? ConnectionLost;

    public bool IsOpen =>
        Volatile.Read(ref _disposed) == 0 && _connection.State == ConnectionState.Open;

    public static async Task<ISqlServerProjectLockSession> AcquireAsync(
        string connectionString,
        string resource,
        int lockTimeoutMilliseconds,
        TimeSpan cleanupTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);
        if (lockTimeoutMilliseconds is < 1000 or > 300_000 || lockTimeoutMilliseconds % 1000 != 0)
            throw new ArgumentOutOfRangeException(nameof(lockTimeoutMilliseconds));
        if (cleanupTimeout <= TimeSpan.Zero || cleanupTimeout > TimeSpan.FromSeconds(120))
            throw new ArgumentOutOfRangeException(nameof(cleanupTimeout));

        var connection = new SqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = checked(lockTimeoutMilliseconds / 1000 + AcquireCommandTimeoutMarginSeconds);
            command.CommandText = """
                SET NOCOUNT ON;
                DECLARE @Result int;
                EXEC @Result = sys.sp_getapplock
                    @Resource = @Resource,
                    @LockMode = N'Exclusive',
                    @LockOwner = N'Session',
                    @LockTimeout = @LockTimeout,
                    @DbPrincipal = N'public';
                SELECT
                    @Result AS [LockResult],
                    CONVERT(nvarchar(32), APPLOCK_MODE(N'public', @Resource, N'Session')) AS [LockMode];
                """;
            command.Parameters.Add(new SqlParameter("@Resource", SqlDbType.NVarChar, 255)
            {
                Value = resource
            });
            command.Parameters.Add(new SqlParameter("@LockTimeout", SqlDbType.Int)
            {
                Value = lockTimeoutMilliseconds
            });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await SqlServerProjectLockResponseProtocol.ReadAcquireAsync(
                reader,
                resource,
                cancellationToken);

            return new SqlServerProjectLockSession(connection, resource);
        }
        catch
        {
            await TryDisposeFailedAcquisitionAsync(connection, cleanupTimeout);
            throw;
        }
    }

    public async Task ProbeOwnershipAsync(CancellationToken cancellationToken)
    {
        ThrowIfClosed();
        await using var command = _connection.CreateCommand();
        command.CommandTimeout = OperationalCommandTimeoutSeconds;
        command.CommandText = """
            SET NOCOUNT ON;
            SELECT CONVERT(nvarchar(32), APPLOCK_MODE(N'public', @Resource, N'Session')) AS [LockMode];
            """;
        command.Parameters.Add(new SqlParameter("@Resource", SqlDbType.NVarChar, 255)
        {
            Value = _resource
        });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await SqlServerProjectLockResponseProtocol.ReadOwnershipProbeAsync(
            reader,
            _resource,
            cancellationToken);
    }

    public async Task ReleaseAsync(CancellationToken cancellationToken)
    {
        ThrowIfClosed();
        await using var command = _connection.CreateCommand();
        command.CommandTimeout = OperationalCommandTimeoutSeconds;
        command.CommandText = """
            SET NOCOUNT ON;
            DECLARE @Result int;
            EXEC @Result = sys.sp_releaseapplock
                @Resource = @Resource,
                @LockOwner = N'Session',
                @DbPrincipal = N'public';
            SELECT
                @Result AS [LockResult],
                CONVERT(nvarchar(32), APPLOCK_MODE(N'public', @Resource, N'Session')) AS [LockMode];
            """;
        command.Parameters.Add(new SqlParameter("@Resource", SqlDbType.NVarChar, 255)
        {
            Value = _resource
        });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await SqlServerProjectLockResponseProtocol.ReadReleaseAsync(
            reader,
            _resource,
            cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        DetachStateChangeHandler();
        await _connection.DisposeAsync();
    }

    public void Abort()
    {
        if (Interlocked.Exchange(ref _abortStarted, 1) != 0)
            return;

        Interlocked.Exchange(ref _disposed, 1);
        DetachStateChangeHandler();
        BeginTerminalConnectionAbort(_connection);
    }

    private void DetachStateChangeHandler()
    {
        if (Interlocked.Exchange(ref _stateChangeDetached, 1) == 0)
            _connection.StateChange -= OnConnectionStateChange;
    }

    private static Task TryDisposeFailedAcquisitionAsync(
        SqlConnection connection,
        TimeSpan cleanupTimeout) =>
        TryDisposeFailedAcquisitionAsync(
            connection.Dispose,
            () => BeginTerminalConnectionAbort(connection),
            cleanupTimeout);

    internal static async Task TryDisposeFailedAcquisitionAsync(
        Action dispose,
        Action abort,
        TimeSpan cleanupTimeout)
    {
        ArgumentNullException.ThrowIfNull(dispose);
        ArgumentNullException.ThrowIfNull(abort);

        var disposeTask = Task.Run(dispose, CancellationToken.None);
        try
        {
            await disposeTask.WaitAsync(cleanupTimeout);
        }
        catch (TimeoutException)
        {
            ObserveInBackground(disposeTask);
            AbortWithoutThrowing(abort);
        }
        catch
        {
            AbortWithoutThrowing(abort);
        }
    }

    private static void AbortWithoutThrowing(Action abort)
    {
        try
        {
            abort();
        }
        catch
        {
            // The original connection-open, command, receipt, or cancellation failure remains authoritative.
        }
    }

    private static void BeginTerminalConnectionAbort(SqlConnection connection) =>
        _ = BeginTerminalConnectionAbort(connection.Close, connection.Dispose);

    internal static Task BeginTerminalConnectionAbort(Action close, Action dispose)
    {
        ArgumentNullException.ThrowIfNull(close);
        ArgumentNullException.ThrowIfNull(dispose);

        // Include queued work, and retain ownership until the entire Close/finally-Dispose settles.
        // Primitive accounting cannot invoke even cold instrument-publication callbacks here.
        AgentSqlTerminalAbortDiagnostics.Begin();
        Task task;
        try
        {
            task = Task.Run(
                () =>
                {
                    var failed = true;
                    try
                    {
                        try
                        {
                            close();
                        }
                        finally
                        {
                            dispose();
                        }
                        failed = false;
                    }
                    finally
                    {
                        AgentSqlTerminalAbortDiagnostics.Settle(failed);
                    }
                },
                CancellationToken.None);
        }
        catch
        {
            AgentSqlTerminalAbortDiagnostics.Settle(failed: true);
            throw;
        }

        ObserveInBackground(task);
        return task;
    }


    private static void ObserveInBackground(Task task) =>
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private void ThrowIfClosed()
    {
        if (!IsOpen)
        {
            throw new ProjectLockLeaseLostException(
                $"The SQL session that owned the source mutation lease is not open. Resource='{_resource}'.");
        }
    }

    private void OnConnectionStateChange(object sender, StateChangeEventArgs args)
    {
        if (Volatile.Read(ref _disposed) == 0 && args.CurrentState is ConnectionState.Broken or ConnectionState.Closed)
            ConnectionLost?.Invoke();
    }
}

internal static class SqlServerProjectLockResponseProtocol
{
    private const string ExclusiveMode = "Exclusive";
    private const string NoLockMode = "NoLock";
    private static readonly ResponseColumn[] LockReceiptColumns =
    [
        new("LockResult", typeof(int)),
        new("LockMode", typeof(string))
    ];
    private static readonly ResponseColumn[] OwnershipProbeColumns =
    [
        new("LockMode", typeof(string))
    ];

    internal static async Task ReadAcquireAsync(
        DbDataReader reader,
        string resource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);
        var invalid = InvalidResponseFactory("acquisition", resource);
        var (result, mode) = await ReadLockReceiptAsync(
            reader,
            LockReceiptColumns,
            invalid,
            cancellationToken);

        switch (result)
        {
            case 0:
            case 1:
                break;
            case -1:
                throw new TimeoutException(
                    $"SQL Server timed out while waiting for source mutation lock '{resource}'.");
            case -2:
                throw new OperationCanceledException(
                    $"SQL Server canceled source mutation lock acquisition. Resource='{resource}'.");
            case -3:
                throw new InvalidOperationException(
                    $"SQL Server chose source mutation lock acquisition as a deadlock victim. Resource='{resource}'.");
            case -999:
                throw new InvalidOperationException(
                    $"SQL Server rejected source mutation lock acquisition parameters. Resource='{resource}'.");
            default:
                throw invalid($"unsupported LockResult {result}");
        }

        if (!string.Equals(mode, ExclusiveMode, StringComparison.Ordinal))
            throw invalid($"LockMode '{mode}' is not the canonical '{ExclusiveMode}' token");
    }

    internal static async Task ReadOwnershipProbeAsync(
        DbDataReader reader,
        string resource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);
        static ProjectLockLeaseLostException InvalidProbe(string resource, string detail) =>
            new($"SQL Server source mutation lock ownership probe returned an invalid response ({detail}). Resource='{resource}'.");

        var invalid = new Func<string, Exception>(detail => InvalidProbe(resource, detail));
        ValidateColumns(reader, OwnershipProbeColumns, invalid);
        if (!await reader.ReadAsync(cancellationToken))
            throw invalid("expected exactly one row but received none");
        var mode = ReadRequiredString(reader, 0, "LockMode", invalid);
        await ValidateEndAsync(reader, invalid, cancellationToken);

        if (!string.Equals(mode, ExclusiveMode, StringComparison.Ordinal))
            throw invalid($"LockMode '{mode}' is not the canonical '{ExclusiveMode}' token");
    }

    internal static async Task ReadReleaseAsync(
        DbDataReader reader,
        string resource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);
        var invalid = InvalidResponseFactory("release", resource);
        var (result, mode) = await ReadLockReceiptAsync(
            reader,
            LockReceiptColumns,
            invalid,
            cancellationToken);

        switch (result)
        {
            case 0:
                break;
            case -999:
                throw new InvalidOperationException(
                    $"SQL Server rejected source mutation lock release parameters. Resource='{resource}'.");
            default:
                throw invalid($"unsupported LockResult {result}");
        }

        if (!string.Equals(mode, NoLockMode, StringComparison.Ordinal))
            throw invalid($"LockMode '{mode}' is not the canonical '{NoLockMode}' token after release");
    }

    private static async Task<(int Result, string Mode)> ReadLockReceiptAsync(
        DbDataReader reader,
        IReadOnlyList<ResponseColumn> expectedColumns,
        Func<string, Exception> invalid,
        CancellationToken cancellationToken)
    {
        ValidateColumns(reader, expectedColumns, invalid);
        if (!await reader.ReadAsync(cancellationToken))
            throw invalid("expected exactly one row but received none");

        var result = ReadRequiredInt32(reader, 0, "LockResult", invalid);
        var mode = ReadRequiredString(reader, 1, "LockMode", invalid);
        await ValidateEndAsync(reader, invalid, cancellationToken);
        return (result, mode);
    }

    private static void ValidateColumns(
        DbDataReader reader,
        IReadOnlyList<ResponseColumn> expectedColumns,
        Func<string, Exception> invalid)
    {
        if (reader.FieldCount != expectedColumns.Count)
        {
            throw invalid(
                $"expected {expectedColumns.Count} columns but received {reader.FieldCount}");
        }

        for (var ordinal = 0; ordinal < expectedColumns.Count; ordinal++)
        {
            var expected = expectedColumns[ordinal];
            var actualName = reader.GetName(ordinal);
            if (!string.Equals(actualName, expected.Name, StringComparison.Ordinal))
            {
                throw invalid(
                    $"column {ordinal} was named '{actualName}' instead of '{expected.Name}'");
            }

            var actualType = reader.GetFieldType(ordinal);
            if (actualType != expected.Type)
            {
                throw invalid(
                    $"column '{expected.Name}' used CLR type '{actualType.FullName}' instead of '{expected.Type.FullName}'");
            }
        }
    }

    private static int ReadRequiredInt32(
        DbDataReader reader,
        int ordinal,
        string name,
        Func<string, Exception> invalid)
    {
        if (reader.IsDBNull(ordinal))
            throw invalid($"column '{name}' was NULL");
        return reader.GetInt32(ordinal);
    }

    private static string ReadRequiredString(
        DbDataReader reader,
        int ordinal,
        string name,
        Func<string, Exception> invalid)
    {
        if (reader.IsDBNull(ordinal))
            throw invalid($"column '{name}' was NULL");
        return reader.GetString(ordinal);
    }

    private static async Task ValidateEndAsync(
        DbDataReader reader,
        Func<string, Exception> invalid,
        CancellationToken cancellationToken)
    {
        if (await reader.ReadAsync(cancellationToken))
            throw invalid("expected exactly one row but received more than one");
        if (await reader.NextResultAsync(cancellationToken))
            throw invalid("received an unexpected additional result set");
    }

    private static Func<string, Exception> InvalidResponseFactory(string operation, string resource) =>
        detail => new InvalidOperationException(
            $"SQL Server source mutation lock {operation} returned an invalid response ({detail}). Resource='{resource}'.");

    private readonly record struct ResponseColumn(string Name, Type Type);
}

internal interface ISqlServerProjectLockCommandGate
{
    Task WaitAsync(CancellationToken cancellationToken);

    void Release();
}

internal sealed class SemaphoreSlimProjectLockCommandGate : ISqlServerProjectLockCommandGate
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    public Task WaitAsync(CancellationToken cancellationToken) =>
        _semaphore.WaitAsync(cancellationToken);

    public void Release() => _semaphore.Release();
}

internal interface ISqlServerProjectLockCleanupDispatcher
{
    Task RunAsync(Func<Task> operation, string phase);
}

internal sealed class SqlServerProjectLockCleanupDispatchUnavailableException(
    string phase,
    int maximumConcurrentOperations)
    : InvalidOperationException(
        $"SQL source mutation lease cleanup could not start a provider operation because " +
        $"the bounded cleanup dispatcher is saturated. Phase='{phase}'. " +
        $"MaximumConcurrentOperations='{maximumConcurrentOperations}'. " +
        "Server-side release or session cleanup completion is unconfirmed.")
{
    public string Phase { get; } = phase;

    public int MaximumConcurrentOperations { get; } = maximumConcurrentOperations;
}

internal sealed class BoundedLongRunningSqlServerProjectLockCleanupDispatcher
    : ISqlServerProjectLockCleanupDispatcher
{
    internal const int DefaultMaximumConcurrentOperations = 64;
    internal static readonly BoundedLongRunningSqlServerProjectLockCleanupDispatcher Shared =
        new(DefaultMaximumConcurrentOperations);

    private readonly SemaphoreSlim _admission;
    private readonly int _maximumConcurrentOperations;

    internal BoundedLongRunningSqlServerProjectLockCleanupDispatcher(int maximumConcurrentOperations)
    {
        if (maximumConcurrentOperations <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumConcurrentOperations));

        _maximumConcurrentOperations = maximumConcurrentOperations;
        _admission = new SemaphoreSlim(maximumConcurrentOperations, maximumConcurrentOperations);
    }

    public Task RunAsync(Func<Task> operation, string phase)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentException.ThrowIfNullOrWhiteSpace(phase);
        if (!_admission.Wait(0))
        {
            AgentDiagnostics.TryRecordSqlProjectLockCleanupDispatchRejection(phase);
            return Task.FromException(
                new SqlServerProjectLockCleanupDispatchUnavailableException(
                    phase,
                    _maximumConcurrentOperations));
        }

        var telemetryAdmission = AgentDiagnostics.TryChangeSqlProjectLockCleanupDispatchInUse(1);
        try
        {
            return Task.Factory.StartNew(
                async () =>
                {
                    try
                    {
                        await operation().ConfigureAwait(false);
                    }
                    finally
                    {
                        if (telemetryAdmission)
                            AgentDiagnostics.TryChangeSqlProjectLockCleanupDispatchInUse(-1);
                        _admission.Release();
                    }
                },
                CancellationToken.None,
                TaskCreationOptions.DenyChildAttach | TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();
        }
        catch
        {
            if (telemetryAdmission)
                AgentDiagnostics.TryChangeSqlProjectLockCleanupDispatchInUse(-1);
            _admission.Release();
            throw;
        }
    }
}

internal sealed class SqlServerProjectLockLease : IProjectLockLease
{
    private const int Active = 0;
    private const int Lost = 1;
    private const int Disposing = 2;
    private const int Disposed = 3;
    private static readonly TimeSpan DefaultCleanupTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MaximumCleanupTimeout = TimeSpan.FromSeconds(120);
    private static readonly Exception LeaseLossWithoutCause = new InvalidOperationException(
        "The SQL source mutation lease was lost without exception evidence.");

    private readonly ISqlServerProjectLockSession _session;
    private readonly string _resource;
    private readonly TimeSpan _probeInterval;
    private readonly TimeSpan _cleanupTimeout;
    private readonly ISqlServerProjectLockCommandGate _commandGate;
    private readonly ISqlServerProjectLockCleanupDispatcher _cleanupDispatcher;
    private readonly TimeProvider _cleanupTimeProvider;
    // Keep timer/gate cancellation private and synchronous; provider/consumer callbacks use isolated signals.
    private readonly CancellationTokenSource _operationalLifetime = new();
    private readonly LeaseLossNotificationController _leaseLossNotification = new();
    private readonly Task _monitor;
    private readonly object _disposeSync = new();
    private Task? _disposeTask;
    private Exception? _leaseLossCause;
    private int _state = Active;

    public SqlServerProjectLockLease(
        ISqlServerProjectLockSession session,
        string resource,
        TimeSpan probeInterval)
        : this(session, resource, probeInterval, DefaultCleanupTimeout) { }

    public SqlServerProjectLockLease(
        ISqlServerProjectLockSession session,
        string resource,
        TimeSpan probeInterval,
        TimeSpan cleanupTimeout)
        : this(
            session,
            resource,
            probeInterval,
            cleanupTimeout,
            new SemaphoreSlimProjectLockCommandGate(),
            BoundedLongRunningSqlServerProjectLockCleanupDispatcher.Shared)
    { }

    internal SqlServerProjectLockLease(
        ISqlServerProjectLockSession session,
        string resource,
        TimeSpan probeInterval,
        TimeSpan cleanupTimeout,
        ISqlServerProjectLockCommandGate commandGate)
        : this(
            session,
            resource,
            probeInterval,
            cleanupTimeout,
            commandGate,
            BoundedLongRunningSqlServerProjectLockCleanupDispatcher.Shared)
    { }

    internal SqlServerProjectLockLease(
        ISqlServerProjectLockSession session,
        string resource,
        TimeSpan probeInterval,
        TimeSpan cleanupTimeout,
        ISqlServerProjectLockCommandGate commandGate,
        ISqlServerProjectLockCleanupDispatcher cleanupDispatcher)
        : this(session, resource, probeInterval, cleanupTimeout, commandGate, cleanupDispatcher, TimeProvider.System)
    { }

    internal SqlServerProjectLockLease(
        ISqlServerProjectLockSession session,
        string resource,
        TimeSpan probeInterval,
        TimeSpan cleanupTimeout,
        ISqlServerProjectLockCommandGate commandGate,
        ISqlServerProjectLockCleanupDispatcher cleanupDispatcher,
        TimeProvider cleanupTimeProvider)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);
        if (probeInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(probeInterval));
        if (cleanupTimeout <= TimeSpan.Zero || cleanupTimeout > MaximumCleanupTimeout)
            throw new ArgumentOutOfRangeException(nameof(cleanupTimeout));

        _resource = resource;
        _probeInterval = probeInterval;
        _cleanupTimeout = cleanupTimeout;
        _commandGate = commandGate ?? throw new ArgumentNullException(nameof(commandGate));
        _cleanupDispatcher = cleanupDispatcher ?? throw new ArgumentNullException(nameof(cleanupDispatcher));
        _cleanupTimeProvider = cleanupTimeProvider ?? throw new ArgumentNullException(nameof(cleanupTimeProvider));
        _session.ConnectionLost += OnConnectionLost;
        _monitor = MonitorOwnershipAsync();
    }

    public CancellationToken LeaseLostToken => _leaseLossNotification.Token;

    public async ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
    {
        ThrowIfNotActive();
        cancellationToken.ThrowIfCancellationRequested();

        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _operationalLifetime.Token);
        using var probeInterruption = new LeaseLossNotificationController(
            _operationalLifetime.Token, cancellationToken);
        var gateHeld = false;
        ExceptionDispatchInfo? pendingFailure = null;
        Exception? pendingEvidence = null;
        var pendingMeansLeaseLoss = false;
        try
        {
            await _commandGate.WaitAsync(linkedCancellation.Token);
            gateHeld = true;
            ThrowIfNotActive();
            cancellationToken.ThrowIfCancellationRequested();
            await _session.ProbeOwnershipAsync(probeInterruption.Token);
            ThrowIfNotActive();
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException exception) when (_operationalLifetime.IsCancellationRequested)
        {
            var leaseLoss = LeaseLost(
                "The SQL source mutation lease stopped while ownership was being verified.",
                exception);
            pendingFailure = ExceptionDispatchInfo.Capture(leaseLoss);
            pendingEvidence = exception;
            pendingMeansLeaseLoss = true;
        }
        catch (ProjectLockLeaseLostException exception)
        {
            pendingFailure = ExceptionDispatchInfo.Capture(exception);
            pendingEvidence = exception;
            pendingMeansLeaseLoss = true;
        }
        catch (OperationCanceledException exception)
        {
            pendingFailure = ExceptionDispatchInfo.Capture(exception);
            pendingEvidence = exception;
        }
        catch (Exception exception)
        {
            var leaseLoss = LeaseLost(
                "The SQL source mutation lease could not prove continued ownership.",
                exception);
            pendingFailure = ExceptionDispatchInfo.Capture(leaseLoss);
            pendingEvidence = exception;
            pendingMeansLeaseLoss = true;
        }

        Exception? gateReleaseFailure = null;
        if (gateHeld)
        {
            try
            {
                _commandGate.Release();
            }
            catch (Exception exception)
            {
                gateReleaseFailure = exception;
            }
        }

        if (gateReleaseFailure is not null)
        {
            var evidence = pendingEvidence is null
                ? gateReleaseFailure
                : new AggregateException(
                    "Ownership verification and command-gate release both failed.",
                    pendingEvidence,
                    gateReleaseFailure);
            var leaseLoss = LeaseLost(
                "The SQL source mutation lease could not release its command gate after ownership verification.",
                evidence);
            MarkLost(evidence);
            throw leaseLoss;
        }

        if (pendingFailure is not null)
        {
            if (pendingMeansLeaseLoss)
                MarkLost(pendingEvidence);

            pendingFailure.Throw();
        }

        // Gate release is an external boundary too. Preserve recorded failures above,
        // then reject state/caller changes observed before returning verification success.
        ThrowIfNotActive();
        cancellationToken.ThrowIfCancellationRequested();
    }

    public ValueTask DisposeAsync()
    {
        Task task;
        TaskCompletionSource? owner = null;
        lock (_disposeSync)
        {
            if (_disposeTask is null)
            {
                owner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                // Revoke admission before publishing the shared disposal task. The cleanup
                // worker may not run immediately; physical custody/cancellation stay there.
                Interlocked.Exchange(ref _state, Disposing);
                _disposeTask = owner.Task;
            }

            task = _disposeTask;
        }

        if (owner is not null)
        {
            // Provider implementations are allowed to block before returning Task/ValueTask. Never
            // execute graceful cleanup invocation on the DisposeAsync caller's thread or depend on
            // an available ThreadPool worker to begin custody release during worker starvation.
            _ = StartLongRunningAsync(() => CompleteDisposeAsync(owner));
        }

        return new ValueTask(task);
    }

    private async Task CompleteDisposeAsync(TaskCompletionSource completion)
    {
        try
        {
            await DisposeCoreAsync();
            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
    }

    private async Task DisposeCoreAsync()
    {
        var cleanupStarted = _cleanupTimeProvider.GetTimestamp();
        var progress = new CleanupProgress(_cleanupTimeProvider, cleanupStarted);
        ProjectLockCleanupTimeoutDiagnostics? timeoutDiagnostics = null;
        var cleanupLifetime = new CancellationTokenSource(_cleanupTimeout, _cleanupTimeProvider);
        // The custody deadline is private. Provider cancellation callbacks may block or throw;
        // they must never execute on its timer delivery path or delay the deadline waiter.
        var cleanupNotification = new LeaseLossNotificationController();
        var deadlineNotification = cleanupLifetime.Token.UnsafeRegister(
            static state => ((LeaseLossNotificationController)state!).Signal(), cleanupNotification);
        var providerCleanupToken = cleanupNotification.Token;
        List<Task>? abandonedTasks = null;
        List<Exception>? failures = null;
        string? timeoutPhase = null;
        Exception? timeoutCause = null;
        CleanupPhaseOutcome? sessionDisposeOutcome = null;
        var gateHeld = false;

        void AddFailure(Exception exception) => (failures ??= []).Add(exception);

        void PreserveAbandoned(Task task)
        {
            if (task.IsCompleted)
            {
                if (task.IsFaulted)
                    _ = task.Exception;
                return;
            }

            (abandonedTasks ??= []).Add(task);
            ObserveInBackground(task);
        }

        void RecordTimeout(string phase, Exception? cause = null)
        {
            if (timeoutPhase is not null)
                return;

            // Capture once, before gate release/Abort or abandoned provider settlement can
            // consume more time. Published elapsed/progress evidence never changes later.
            timeoutDiagnostics = progress.Capture();
            timeoutPhase = phase;
            timeoutCause = cause;
        }

        // Timer callbacks can be delivered late. Elapsed monotonic time, not delivery of
        // the cancellation notification, decides whether any cleanup work is still authorized.
        bool DeadlineExpired() => cleanupLifetime.IsCancellationRequested ||
            _cleanupTimeProvider.GetElapsedTime(cleanupStarted) >= _cleanupTimeout;

        bool StartPhase(string phase)
        {
            progress.StartPhase(phase);
            if (!DeadlineExpired())
                return true;

            RecordTimeout(phase);
            return false;
        }

        async Task<CleanupPhaseOutcome> AwaitPhaseAsync(Task task, string phase, Action? onSuccess = null)
        {
            try
            {
                await task.WaitAsync(cleanupLifetime.Token);
                // A completed Task can bypass WaitAsync cancellation. Preserve acquired
                // resource ownership before classifying a late success as a timeout.
                onSuccess?.Invoke();
                progress.Observe(phase, "completed");
                if (!StartPhase(phase))
                    return CleanupPhaseOutcome.TimedOut;
                return CleanupPhaseOutcome.Succeeded;
            }
            catch (OperationCanceledException exception) when (DeadlineExpired())
            {
                PreserveAbandoned(task);
                RecordTimeout(phase, exception);
                return CleanupPhaseOutcome.TimedOut;
            }
            catch (Exception exception)
            {
                AddFailure(exception);
                progress.Observe(phase, "failed");
                if (!StartPhase(phase))
                    return CleanupPhaseOutcome.TimedOut;
                return CleanupPhaseOutcome.Failed;
            }
        }

        async Task<CleanupPhaseOutcome> RunPhaseAsync(Func<Task> operation, string phase, Action? onSuccess = null)
        {
            if (!StartPhase(phase))
                return CleanupPhaseOutcome.TimedOut;

            progress.Observe(phase, "waiting");
            Task task;
            try
            {
                task = operation();
            }
            catch (OperationCanceledException exception) when (DeadlineExpired())
            {
                RecordTimeout(phase, exception);
                return CleanupPhaseOutcome.TimedOut;
            }
            catch (Exception exception)
            {
                AddFailure(exception);
                progress.Observe(phase, "failed");
                if (!StartPhase(phase))
                    return CleanupPhaseOutcome.TimedOut;
                return CleanupPhaseOutcome.Failed;
            }

            return await AwaitPhaseAsync(task, phase, onSuccess);
        }

        Task DispatchWithinDeadlineAsync(Func<Task> operation, string phase)
        {
            progress.Observe(phase, "dispatch-pending");
            return _cleanupDispatcher.RunAsync(() =>
            {
                // Admission or worker scheduling may consume the remaining budget. Check
                // again on the worker before invoking a possibly blocking SQL provider.
                if (DeadlineExpired())
                    throw new OperationCanceledException(
                        "SQL cleanup deadline elapsed before the dispatched provider operation could start.",
                        cleanupLifetime.Token);
                progress.Observe(phase, "invoking-provider");
                var task = operation();
                progress.Observe(phase, "awaiting-provider");
                return task;
            }, phase);
        }

        Exception? BuildTimeoutEvidence()
        {
            if (failures is not { Count: > 0 })
                return timeoutCause;
            if (failures.Count == 1)
                return failures[0];

            return new AggregateException(
                "Multiple failures occurred during SQL source mutation lease cleanup before terminal outcome publication.",
                failures);
        }

        CancelWithoutThrowing(_operationalLifetime);
        _leaseLossNotification.Signal();
        _session.ConnectionLost -= OnConnectionLost;

        try
        {
            if (StartPhase("monitor"))
            {
                progress.Observe("monitor", "waiting");
                await AwaitPhaseAsync(_monitor, "monitor");
            }

            if (timeoutPhase is null)
            {
                await RunPhaseAsync(
                    () => _commandGate.WaitAsync(providerCleanupToken),
                    "command-gate",
                    onSuccess: () => gateHeld = true);
            }

            if (timeoutPhase is null && gateHeld && _session.IsOpen)
            {
                await RunPhaseAsync(
                    () => DispatchWithinDeadlineAsync(
                        () => _session.ReleaseAsync(providerCleanupToken),
                        "release"),
                    "release");
            }

            if (timeoutPhase is null)
            {
                sessionDisposeOutcome = await RunPhaseAsync(
                    () => DispatchWithinDeadlineAsync(
                        async () => await _session.DisposeAsync(),
                        "session-dispose"),
                    "session-dispose");
            }
        }
        finally
        {
            if (gateHeld)
            {
                try
                {
                    _commandGate.Release();
                }
                catch (Exception exception)
                {
                    AddFailure(exception);
                }
            }

            if (timeoutPhase is not null || sessionDisposeOutcome == CleanupPhaseOutcome.Failed)
            {
                try
                {
                    _session.Abort();
                }
                catch
                {
                    // Abort is terminal best effort. Timeout or graceful cleanup evidence is already
                    // authoritative and must remain stable for every disposal caller.
                }
            }

            Volatile.Write(ref _state, Disposed);
            _leaseLossNotification.ReleaseAfterLeaseCleanup();
            ReleaseCleanupLifetime(cleanupLifetime, cleanupNotification, deadlineNotification, abandonedTasks);
        }

        // Custody timeout is the terminal incident classification. Earlier cleanup failures are evidence,
        // never a wrapper that can hide the unconfirmed-release result from operators or automation.
        if (timeoutPhase is not null)
            throw CleanupTimeout(timeoutPhase, timeoutDiagnostics!, BuildTimeoutEvidence());
        if (failures is { Count: 1 })
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures is { Count: > 1 })
            throw new AggregateException(
                "Multiple failures occurred while releasing the SQL source mutation lease.",
                failures);
    }

    private enum CleanupPhaseOutcome
    {
        Succeeded,
        Failed,
        TimedOut
    }

    private ProjectLockCleanupTimeoutException CleanupTimeout(
        string phase,
        ProjectLockCleanupTimeoutDiagnostics diagnostics,
        Exception? innerException) =>
        new(
            $"SQL source mutation lease cleanup exceeded its total custody window. " +
            $"Resource='{_resource}'. Phase='{phase}'. TotalCleanupTimeout='{_cleanupTimeout}'. " +
            $"CleanupElapsed='{diagnostics.CleanupElapsed:c}'. PhaseElapsed='{diagnostics.PhaseElapsed:c}'. " +
            $"LastObservedOperationStage='{diagnostics.OperationStage}'. " +
            "server-side release is unconfirmed.",
            phase,
            _cleanupTimeout,
            innerException,
            diagnostics);

    private sealed class CleanupProgress(TimeProvider timeProvider, long cleanupStarted)
    {
        private readonly object _sync = new();
        private string? _phase;
        private readonly long _cleanupStarted = cleanupStarted;
        private long _phaseStarted = cleanupStarted;
        private string _stage = "not-started";

        public void StartPhase(string phase)
        {
            var timestamp = timeProvider.GetTimestamp();
            lock (_sync)
            {
                // StartPhase also rechecks the deadline after completion. That must not
                // reset the actual phase start or discard observed completion/failure.
                if (_phase == phase)
                    return;
                _phase = phase;
                _phaseStarted = timestamp;
                _stage = "not-started";
            }
        }

        public void Observe(string phase, string stage)
        {
            lock (_sync)
            {
                // An abandoned worker may finish after the coordinator changes phase.
                if (_phase == phase)
                    _stage = stage;
            }
        }

        public ProjectLockCleanupTimeoutDiagnostics Capture()
        {
            var timestamp = timeProvider.GetTimestamp();
            long phaseStarted;
            string stage;
            lock (_sync)
            {
                phaseStarted = _phaseStarted;
                stage = _stage;
            }
            // No external clock/provider/observer code executes under the progress lock.
            return new(timeProvider.GetElapsedTime(_cleanupStarted, timestamp),
                timeProvider.GetElapsedTime(phaseStarted, timestamp), stage);
        }
    }

    private static void ReleaseCleanupLifetime(
        CancellationTokenSource cleanupLifetime,
        LeaseLossNotificationController cleanupNotification,
        CancellationTokenRegistration deadlineNotification,
        IReadOnlyCollection<Task>? abandonedTasks)
    {
        void Release()
        {
            deadlineNotification.Dispose();
            cleanupLifetime.Dispose();
            // Retain the provider token until both pending operations and asynchronous
            // cancellation callbacks settle, without holding up the terminal cleanup result.
            cleanupNotification.ReleaseAfterLeaseCleanup();
        }

        if (abandonedTasks is null || abandonedTasks.Count == 0)
        {
            Release();
            return;
        }

        var settlement = Task.WhenAll(abandonedTasks);
        if (settlement.IsCompleted)
        {
            _ = settlement.Exception;
            Release();
            return;
        }

        _ = settlement.ContinueWith(
            static (completed, state) =>
            {
                _ = completed.Exception;
                ((Action)state!).Invoke();
            },
            (Action)Release,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static Task StartLongRunningAsync(Func<Task> operation) =>
        Task.Factory.StartNew(
            operation,
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach | TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();

    private static void ObserveInBackground(Task task) =>
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private async Task MonitorOwnershipAsync()
    {
        using var timer = new PeriodicTimer(_probeInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(_operationalLifetime.Token))
            {
                using var probeInterruption = new LeaseLossNotificationController(_operationalLifetime.Token);
                var gateHeld = false;
                var stopMonitoring = false;
                Exception? ownershipFailure = null;
                try
                {
                    await _commandGate.WaitAsync(_operationalLifetime.Token);
                    gateHeld = true;
                    if (Volatile.Read(ref _state) != Active)
                    {
                        stopMonitoring = true;
                    }
                    else
                    {
                        await _session.ProbeOwnershipAsync(probeInterruption.Token);
                        if (Volatile.Read(ref _state) != Active)
                            stopMonitoring = true;
                    }
                }
                catch (OperationCanceledException) when (_operationalLifetime.IsCancellationRequested)
                {
                    stopMonitoring = true;
                }
                catch (Exception exception)
                {
                    ownershipFailure = exception;
                }

                Exception? gateReleaseFailure = null;
                if (gateHeld)
                {
                    try
                    {
                        _commandGate.Release();
                    }
                    catch (Exception exception)
                    {
                        gateReleaseFailure = exception;
                    }
                }

                if (gateReleaseFailure is not null)
                {
                    var evidence = ownershipFailure is null
                        ? gateReleaseFailure
                        : new AggregateException(
                            "Ownership monitoring and command-gate release both failed.",
                            ownershipFailure,
                            gateReleaseFailure);
                    MarkLost(evidence);
                    return;
                }

                if (ownershipFailure is not null)
                {
                    MarkLost(ownershipFailure);
                    return;
                }

                if (stopMonitoring)
                    return;
            }
        }
        catch (OperationCanceledException) when (_operationalLifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            MarkLost(exception);
        }
    }

    private void OnConnectionLost() => MarkLost();

    private void MarkLost(Exception? cause = null)
    {
        Interlocked.CompareExchange(
            ref _leaseLossCause,
            cause ?? LeaseLossWithoutCause,
            null);
        if (Interlocked.CompareExchange(ref _state, Lost, Active) != Active)
            return;

        // Fail closed internally first, then notify consumers without executing their callbacks inline.
        CancelWithoutThrowing(_operationalLifetime);
        _leaseLossNotification.Signal();
    }

    private void ThrowIfNotActive()
    {
        var state = Volatile.Read(ref _state);
        if (state == Active)
            return;

        var message = state switch
        {
            Lost => "The SQL source mutation lease is no longer active.",
            Disposing => "The SQL source mutation lease is being released.",
            Disposed => "The SQL source mutation lease has already been released.",
            _ => "The SQL source mutation lease is in an invalid lifecycle state."
        };
        var publishedCause = state == Lost ? Volatile.Read(ref _leaseLossCause) : null;
        var innerException = publishedCause is not null &&
            !ReferenceEquals(publishedCause, LeaseLossWithoutCause)
            ? publishedCause
            : null;
        throw LeaseLost(message, innerException);
    }

    private static void CancelWithoutThrowing(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (AggregateException)
        {
            // Internal cancellation failures must not suppress lease state transition or public notification.
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private sealed class LeaseLossNotificationController : IDisposable
    {
        private readonly object _sync = new();
        private readonly CancellationTokenSource _source = new();
        private readonly CancellationToken _token;
        private readonly CancellationTokenRegistration _operationalRegistration;
        private readonly CancellationTokenRegistration _callerRegistration;
        private Task? _cancellationTask;
        private bool _released;

        public LeaseLossNotificationController(
            CancellationToken operationalToken = default,
            CancellationToken callerToken = default)
        {
            _token = _source.Token;
            // Only trusted Signal callbacks run on the parent cancellation path. A linked
            // CTS would run arbitrary provider callbacks there, and its registration disposal
            // could wait on those callbacks even after the provider operation has settled.
            _operationalRegistration = operationalToken.UnsafeRegister(
                static state => ((LeaseLossNotificationController)state!).Signal(), this);
            _callerRegistration = callerToken.UnsafeRegister(
                static state => ((LeaseLossNotificationController)state!).Signal(), this);
        }

        public CancellationToken Token => _token;

        public void Signal()
        {
            Task cancellationTask;
            lock (_sync)
            {
                if (_released || _cancellationTask is not null)
                    return;

                try
                {
                    cancellationTask = _source.CancelAsync();
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                _cancellationTask = cancellationTask;
            }

            _ = cancellationTask.ContinueWith(
                static completed => _ = completed.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        public void Dispose() => ReleaseAfterLeaseCleanup();

        public void ReleaseAfterLeaseCleanup()
        {
            Task? cancellationTask;
            lock (_sync)
            {
                if (_released)
                    return;

                _released = true;
                cancellationTask = _cancellationTask;
            }

            // Unregister outside the lock: a concurrent parent callback may be entering Signal.
            // These registrations invoke only Signal, never provider or consumer callbacks.
            _operationalRegistration.Dispose();
            _callerRegistration.Dispose();
            if (cancellationTask is null || cancellationTask.IsCompleted)
            {
                _source.Dispose();
                return;
            }

            _ = cancellationTask.ContinueWith(
                static (completed, state) =>
                {
                    _ = completed.Exception;
                    ((CancellationTokenSource)state!).Dispose();
                },
                _source,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private ProjectLockLeaseLostException LeaseLost(string message, Exception? innerException = null) =>
        new($"{message} Resource='{_resource}'.", innerException);
}

