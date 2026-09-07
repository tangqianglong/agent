using CodingAgent.Api.Coordination;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerProjectLockProviderTests(SqlServerAgentJobStoreDatabase database)
{
    [Fact]
    public void Provider_UsesDedicatedSessionOwnedExclusiveApplicationLock()
    {
        var source = File.ReadAllText(FindSourceFile());

        Assert.Contains("Pooling = false", source, StringComparison.Ordinal);
        Assert.Contains("ConnectRetryCount = 0", source, StringComparison.Ordinal);
        Assert.Contains("sys.sp_getapplock", source, StringComparison.Ordinal);
        Assert.Contains("@LockMode = N'Exclusive'", source, StringComparison.Ordinal);
        Assert.Contains("@LockOwner = N'Session'", source, StringComparison.Ordinal);
        Assert.Contains("@LockTimeout = @LockTimeout", source, StringComparison.Ordinal);
        Assert.Contains("SqlDbType.Int", source, StringComparison.Ordinal);
        Assert.Contains("AcquireCommandTimeoutMarginSeconds = 15", source, StringComparison.Ordinal);
        Assert.Contains(
            "command.CommandTimeout = checked(lockTimeoutMilliseconds / 1000 + AcquireCommandTimeoutMarginSeconds)",
            source,
            StringComparison.Ordinal);
        Assert.Contains("ExecuteReaderAsync", source, StringComparison.Ordinal);
        Assert.Contains("@Result AS [LockResult]", source, StringComparison.Ordinal);
        Assert.Contains("AS [LockMode]", source, StringComparison.Ordinal);
        Assert.Contains("SET NOCOUNT ON;", source, StringComparison.Ordinal);
        Assert.DoesNotContain("@LockTimeout = -1", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ExecuteScalarAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Convert.ToInt32", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Convert.ToString", source, StringComparison.Ordinal);
        Assert.Contains("sys.sp_releaseapplock", source, StringComparison.Ordinal);
        Assert.Contains("APPLOCK_MODE", source, StringComparison.Ordinal);
        Assert.DoesNotContain("APPLOCK_TEST", source, StringComparison.Ordinal);
        Assert.Contains("LeaseLostToken", source, StringComparison.Ordinal);
        Assert.Contains("EnsureActiveAsync", source, StringComparison.Ordinal);
        Assert.Contains("PeriodicTimer", source, StringComparison.Ordinal);
        Assert.Contains("CancellationTokenSource _operationalLifetime", source, StringComparison.Ordinal);
        Assert.Contains("LeaseLossNotificationController _leaseLossNotification", source, StringComparison.Ordinal);
        Assert.Contains("_operationalLifetime.Token", source, StringComparison.Ordinal);
        Assert.Contains("_source.CancelAsync()", source, StringComparison.Ordinal);
        Assert.Contains("TaskContinuationOptions.OnlyOnFaulted", source, StringComparison.Ordinal);
        Assert.Contains("ReleaseAfterLeaseCleanup", source, StringComparison.Ordinal);
        Assert.Contains("() => BeginTerminalConnectionAbort(connection)", source, StringComparison.Ordinal);
        Assert.Contains("AbortWithoutThrowing(abort)", source, StringComparison.Ordinal);
        Assert.DoesNotContain("static () => { }", source, StringComparison.Ordinal);
        Assert.DoesNotContain("_leaseLostToken = _leaseLifetime.Token", source, StringComparison.Ordinal);
        Assert.DoesNotContain("CancelWithoutThrowing(_leaseLossNotification", source, StringComparison.Ordinal);
        Assert.Equal(
            1,
            source.Split("_leaseLossNotification.Token", StringSplitOptions.None).Length - 1);
        Assert.Contains("GetRepositoryRootAsync", source, StringComparison.Ordinal);
    }


    [Theory]
    [InlineData(0)]
    [InlineData(301)]
    public void Constructor_RejectsOutOfRangeSqlAcquireTimeout(int timeoutSeconds)
    {
        var options = new SourceMutationLockOptions
        {
            SqlAcquireTimeoutSeconds = timeoutSeconds
        };

        var exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SqlServerProjectLockProvider(
                "Server=127.0.0.1;Database=CodingAgent;Integrated Security=true;Encrypt=false",
                new RepositoryRootGitTool(Path.GetTempPath()),
                options));

        Assert.Equal("options", exception.ParamName);
        Assert.Equal(timeoutSeconds, exception.ActualValue);
        Assert.Contains("between 1 and 300 seconds", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(121)]
    public void Constructor_RejectsOutOfRangeSqlCleanupTimeout(int timeoutSeconds)
    {
        var options = new SourceMutationLockOptions
        {
            SqlCleanupTimeoutSeconds = timeoutSeconds
        };

        var exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SqlServerProjectLockProvider(
                "Server=127.0.0.1;Database=CodingAgent;Integrated Security=true;Encrypt=false",
                new RepositoryRootGitTool(Path.GetTempPath()),
                options));

        Assert.Equal("options", exception.ParamName);
        Assert.Equal(timeoutSeconds, exception.ActualValue);
        Assert.Contains("between 1 and 120 seconds", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AcquisitionProbeFailureRemainsAuthoritativeWhenLeaseCleanupTimesOut()
    {
        var probeFailure = new InvalidOperationException("injected acquisition ownership probe failure");
        var allowDisposeToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new AcquisitionFailureSession(probeFailure, allowDisposeToFinish.Task);
        var options = new SourceMutationLockOptions
        {
            IdentityMode = SourceMutationLockIdentityMode.Explicit,
            SqlCleanupTimeoutSeconds = 1
        };
        var provider = new SqlServerProjectLockProvider(
            "Server=127.0.0.1;Database=CodingAgent;Integrated Security=true;Encrypt=false",
            new RepositoryRootGitTool(Path.GetTempPath()),
            options,
            (_, _, _, cleanupTimeout, _) =>
            {
                Assert.Equal(TimeSpan.FromSeconds(1), cleanupTimeout);
                return Task.FromResult<ISqlServerProjectLockSession>(session);
            });

        try
        {
            var exception = await Assert.ThrowsAsync<ProjectLockLeaseLostException>(() =>
                provider.AcquireAsync(
                    new ProjectLockRequest(Path.GetTempPath(), "tenant-a/repository-42"),
                    CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(3)));

            Assert.Same(probeFailure, exception.InnerException);
            Assert.DoesNotContain("cleanup exceeded", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(1, session.AbortCount);
            Assert.Equal(1, session.ReleaseCount);
            Assert.Equal(1, session.DisposeCount);
        }
        finally
        {
            allowDisposeToFinish.TrySetResult();
        }
    }

    [Fact]
    public async Task FailedSessionAcquisitionCleanup_DisposeFailureAborts()
    {
        var disposeFailure = new InvalidOperationException(
            "injected raw acquisition connection dispose failure");
        var disposeCount = 0;
        var abortCount = 0;

        await SqlServerProjectLockSession.TryDisposeFailedAcquisitionAsync(
            () =>
            {
                Interlocked.Increment(ref disposeCount);
                throw disposeFailure;
            },
            () => Interlocked.Increment(ref abortCount),
            TimeSpan.FromSeconds(1));

        Assert.Equal(1, Volatile.Read(ref disposeCount));
        Assert.Equal(1, Volatile.Read(ref abortCount));
    }

    [Fact]
    public async Task FailedSessionAcquisitionCleanup_DisposeCancellationAborts()
    {
        var disposeCount = 0;
        var abortCount = 0;

        await SqlServerProjectLockSession.TryDisposeFailedAcquisitionAsync(
            () =>
            {
                Interlocked.Increment(ref disposeCount);
                throw new OperationCanceledException(
                    "injected raw acquisition connection dispose cancellation");
            },
            () => Interlocked.Increment(ref abortCount),
            TimeSpan.FromSeconds(1));

        Assert.Equal(1, Volatile.Read(ref disposeCount));
        Assert.Equal(1, Volatile.Read(ref abortCount));
    }

    [Fact]
    public async Task FailedSessionAcquisitionCleanup_AbortFailureIsSuppressed()
    {
        var disposeCount = 0;
        var abortCount = 0;

        await SqlServerProjectLockSession.TryDisposeFailedAcquisitionAsync(
            () =>
            {
                Interlocked.Increment(ref disposeCount);
                throw new InvalidOperationException(
                    "injected raw acquisition connection dispose failure");
            },
            () =>
            {
                Interlocked.Increment(ref abortCount);
                throw new InvalidOperationException(
                    "injected raw acquisition connection abort failure");
            },
            TimeSpan.FromSeconds(1));

        Assert.Equal(1, Volatile.Read(ref disposeCount));
        Assert.Equal(1, Volatile.Read(ref abortCount));
    }

    [Fact]
    public async Task FailedSessionAcquisitionCleanup_SuccessfulDisposeDoesNotAbort()
    {
        var disposeCount = 0;
        var abortCount = 0;

        await SqlServerProjectLockSession.TryDisposeFailedAcquisitionAsync(
            () => Interlocked.Increment(ref disposeCount),
            () => Interlocked.Increment(ref abortCount),
            TimeSpan.FromSeconds(1));

        Assert.Equal(1, Volatile.Read(ref disposeCount));
        Assert.Equal(0, Volatile.Read(ref abortCount));
    }

    [Fact]
    public async Task FailedSessionAcquisitionCleanup_DisposeTimeoutAbortsAndReturnsBoundedly()
    {
        var disposeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDisposeToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeCount = 0;
        var abortCount = 0;

        try
        {
            var startedAt = TimeProvider.System.GetTimestamp();
            await SqlServerProjectLockSession.TryDisposeFailedAcquisitionAsync(
                () =>
                {
                    Interlocked.Increment(ref disposeCount);
                    disposeStarted.TrySetResult();
                    try
                    {
                        allowDisposeToFinish.Task.GetAwaiter().GetResult();
                    }
                    finally
                    {
                        disposeFinished.TrySetResult();
                    }
                },
                () => Interlocked.Increment(ref abortCount),
                TimeSpan.FromMilliseconds(100)).WaitAsync(TimeSpan.FromSeconds(2));
            var elapsed = TimeProvider.System.GetElapsedTime(startedAt);

            await disposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(
                elapsed < TimeSpan.FromSeconds(1),
                $"Failed acquisition cleanup exceeded the bounded return budget: {elapsed}.");
            Assert.Equal(1, Volatile.Read(ref disposeCount));
            Assert.Equal(1, Volatile.Read(ref abortCount));
        }
        finally
        {
            allowDisposeToFinish.TrySetResult();
            await disposeFinished.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }
    [Fact]
    public async Task LeaseConstructionFailure_SessionDisposeFailureAbortsAndPreservesFailure()
    {
        var constructionFailure = new InvalidOperationException(
            "injected lease construction subscription failure");
        var disposeFailure = new InvalidOperationException(
            "injected acquisition session dispose failure");
        var session = new LeaseConstructionFailureSession(
            constructionFailure,
            Task.FromException(disposeFailure));
        var provider = CreateExplicitProvider(session);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.AcquireAsync(
                new ProjectLockRequest(Path.GetTempPath(), "tenant-a/repository-42"),
                CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(3)));

        Assert.Same(constructionFailure, exception);
        Assert.Equal(1, session.SubscriptionCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(1, session.AbortCount);
        Assert.Equal(0, session.ReleaseCount);
    }

    [Fact]
    public async Task LeaseConstructionFailure_SynchronousSessionDisposeThrowAbortsAndPreservesFailure()
    {
        var constructionFailure = new InvalidOperationException(
            "injected lease construction subscription failure");
        var disposeFailure = new InvalidOperationException(
            "injected synchronous acquisition session dispose failure");
        var session = new LeaseConstructionFailureSession(
            constructionFailure,
            Task.CompletedTask,
            synchronousDisposeFailure: disposeFailure);
        var provider = CreateExplicitProvider(session);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.AcquireAsync(
                new ProjectLockRequest(Path.GetTempPath(), "tenant-a/repository-42"),
                CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(3)));

        Assert.Same(constructionFailure, exception);
        Assert.Equal(1, session.SubscriptionCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(1, session.AbortCount);
        Assert.Equal(0, session.ReleaseCount);
    }

    [Fact]
    public async Task LeaseConstructionFailure_AbortFailureDoesNotReplaceFailure()
    {
        var constructionFailure = new InvalidOperationException(
            "injected lease construction subscription failure");
        var disposeFailure = new InvalidOperationException(
            "injected acquisition session dispose failure");
        var abortFailure = new InvalidOperationException(
            "injected acquisition session abort failure");
        var session = new LeaseConstructionFailureSession(
            constructionFailure,
            Task.FromException(disposeFailure),
            abortFailure);
        var provider = CreateExplicitProvider(session);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.AcquireAsync(
                new ProjectLockRequest(Path.GetTempPath(), "tenant-a/repository-42"),
                CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(3)));

        Assert.Same(constructionFailure, exception);
        Assert.Equal(1, session.SubscriptionCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(1, session.AbortCount);
        Assert.Equal(0, session.ReleaseCount);
    }

    [Fact]
    public async Task LeaseConstructionFailure_SuccessfulSessionDisposeDoesNotAbort()
    {
        var constructionFailure = new InvalidOperationException(
            "injected lease construction subscription failure");
        var session = new LeaseConstructionFailureSession(
            constructionFailure,
            Task.CompletedTask);
        var provider = CreateExplicitProvider(session);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.AcquireAsync(
                new ProjectLockRequest(Path.GetTempPath(), "tenant-a/repository-42"),
                CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(3)));

        Assert.Same(constructionFailure, exception);
        Assert.Equal(1, session.SubscriptionCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(0, session.AbortCount);
        Assert.Equal(0, session.ReleaseCount);
    }

    [Fact]
    public async Task LeaseConstructionFailure_SessionDisposeTimeoutAbortsAndPreservesFailure()
    {
        var constructionFailure = new InvalidOperationException(
            "injected lease construction subscription failure");
        var allowDisposeToFinish = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new LeaseConstructionFailureSession(
            constructionFailure,
            allowDisposeToFinish.Task);
        var provider = CreateExplicitProvider(session);

        try
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                provider.AcquireAsync(
                    new ProjectLockRequest(Path.GetTempPath(), "tenant-a/repository-42"),
                    CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(3)));

            Assert.Same(constructionFailure, exception);
            Assert.Equal(1, session.SubscriptionCount);
            Assert.Equal(1, session.DisposeCount);
            Assert.Equal(1, session.AbortCount);
            Assert.Equal(0, session.ReleaseCount);
        }
        finally
        {
            allowDisposeToFinish.TrySetResult();
        }
    }

    private static SqlServerProjectLockProvider CreateExplicitProvider(
        ISqlServerProjectLockSession session)
    {
        var options = new SourceMutationLockOptions
        {
            IdentityMode = SourceMutationLockIdentityMode.Explicit,
            SqlCleanupTimeoutSeconds = 1
        };
        return new SqlServerProjectLockProvider(
            "Server=127.0.0.1;Database=CodingAgent;Integrated Security=true;Encrypt=false",
            new RepositoryRootGitTool(Path.GetTempPath()),
            options,
            (_, _, _, cleanupTimeout, _) =>
            {
                Assert.Equal(TimeSpan.FromSeconds(1), cleanupTimeout);
                return Task.FromResult(session);
            });
    }

    [Fact]
    public void ExplicitResource_IsVersionedHashedAndDoesNotExposeOpaqueIdentity()
    {
        const string identity = "tenant-secret/storage-α/repository-42";

        var resource = SqlServerProjectLockProvider.CreateExplicitResource(identity);
        var equivalent = SqlServerProjectLockProvider.CreateExplicitResource(
            " tenant-secret/storage-α/repository-42 ");
        var differentCase = SqlServerProjectLockProvider.CreateExplicitResource(
            "Tenant-secret/storage-α/repository-42");

        Assert.StartsWith("coding-agent:source:v2:", resource, StringComparison.Ordinal);
        Assert.Equal(resource, equivalent);
        Assert.NotEqual(resource, differentCase);
        Assert.DoesNotContain(identity, resource, StringComparison.Ordinal);
        Assert.Matches("^coding-agent:source:v2:[0-9a-f]{64}$", resource);
    }

    [Fact]
    public void ProductionSqlCompositionRoot_ReplacesProjectLockProviderWithSqlServerProvider()
    {
        var source = NormalizeWhitespace(File.ReadAllText(FindProgramFile()));
        var sourceMutationLockValidatorSource = NormalizeWhitespace(
            File.ReadAllText(FindSourceMutationLockOptionsValidatorFile()));
        var sqlRegistrationBlock = ExtractRequiredBlock(source, "if (UsesSqlServerActionJournal())");

        Assert.Contains(
            "Validate(options => !builder.Environment.IsProduction() || options.UsesSqlServer, \"Production requires AgentJournal:Provider=SqlServer.\")",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "builder.Services.AddSingleton(sp => new SqlServerProjectLockProvider(",
            sqlRegistrationBlock,
            StringComparison.Ordinal);
        Assert.Contains(
            "builder.Services.AddSingleton(sp => sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<SourceMutationLockOptions>>().Value);",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "sp.GetRequiredService<SourceMutationLockOptions>()",
            sqlRegistrationBlock,
            StringComparison.Ordinal);
        Assert.Contains(
            "Production API and Worker roles require SourceMutationLock:IdentityMode=Explicit.",
            sourceMutationLockValidatorSource,
            StringComparison.Ordinal);
        Assert.Contains(
            "Production API requires SourceMutationLock:RequireSignedBindings=true.",
            sourceMutationLockValidatorSource,
            StringComparison.Ordinal);
        Assert.Contains(
            "builder.Services.Replace(ServiceDescriptor.Singleton<IProjectLockProvider>(sp => sp.GetRequiredService<SqlServerProjectLockProvider>()));",
            sqlRegistrationBlock,
            StringComparison.Ordinal);

        var baseRegistration = source.IndexOf("builder.Services.AddCodingAgent(builder.Configuration, runsWorker, builder.Environment.IsProduction());", StringComparison.Ordinal);
        var sqlReplacement = source.IndexOf(
            "builder.Services.Replace(ServiceDescriptor.Singleton<IProjectLockProvider>",
            StringComparison.Ordinal);
        Assert.True(baseRegistration >= 0, "Program.cs must register the base CodingAgent services.");
        Assert.True(
            sqlReplacement > baseRegistration,
            "The SQL Server IProjectLockProvider replacement must run after AddCodingAgent registers the local provider.");
    }

    [Fact]
    public void WorkerSqlCompositionRoot_RegistersProjectLockValidatorBeforeAgentJobManager()
    {
        var source = NormalizeWhitespace(File.ReadAllText(FindProgramFile()));
        const string validatorCondition =
            "if (UsesSqlServerActionJournal() && runsWorker) { builder.Services.AddHostedService<SqlServerProjectLockStartupValidator>();";
        const string validatorRegistration =
            "builder.Services.AddHostedService<SqlServerProjectLockStartupValidator>();";
        const string managerRegistration = "builder.Services.AddSingleton<AgentJobManager>();";
        const string managerHostedService =
            "builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentJobManager>());";

        Assert.Contains(validatorCondition, source, StringComparison.Ordinal);

        var validatorIndex = source.IndexOf(validatorRegistration, StringComparison.Ordinal);
        var managerRegistrationIndex = source.IndexOf(managerRegistration, StringComparison.Ordinal);
        var managerHostedServiceIndex = source.IndexOf(managerHostedService, StringComparison.Ordinal);

        Assert.True(validatorIndex >= 0, "The Worker SQL path must register SqlServerProjectLockStartupValidator.");
        Assert.True(managerRegistrationIndex >= 0, "Program.cs must register AgentJobManager.");
        Assert.True(managerHostedServiceIndex >= 0, "Program.cs must register AgentJobManager as a hosted service.");
        Assert.True(
            validatorIndex < managerRegistrationIndex && managerRegistrationIndex < managerHostedServiceIndex,
            "SqlServerProjectLockStartupValidator must be registered before AgentJobManager so lock permissions are validated before the Worker claim loop starts.");
    }


    [SqlServerConfiguredFact]
    public async Task ExplicitIdentity_SameSourceAcrossDifferentMountPathsIsSerializedAcrossProviderInstances()
    {
        Assert.True(database.IsAvailable, "Configured SQL fixture did not produce an available database.");
        var firstPath = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-sql-project-lock-explicit-a",
            Guid.NewGuid().ToString("N"));
        var secondPath = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-sql-project-lock-explicit-b",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(firstPath);
        Directory.CreateDirectory(secondPath);
        try
        {
            var options = new SourceMutationLockOptions
            {
                IdentityMode = SourceMutationLockIdentityMode.Explicit
            };
            var firstProvider = new SqlServerProjectLockProvider(
                database.ConnectionString!,
                new RepositoryRootGitTool(firstPath),
                options);
            var secondProvider = new SqlServerProjectLockProvider(
                database.ConnectionString!,
                new RepositoryRootGitTool(secondPath),
                options);
            const string identity = "tenant-a/storage-7/repository-42";

            await using var first = await firstProvider.AcquireAsync(
                new ProjectLockRequest(firstPath, identity),
                CancellationToken.None);
            var secondAcquire = secondProvider.AcquireAsync(
                new ProjectLockRequest(secondPath, identity),
                CancellationToken.None).AsTask();
            await Task.Delay(150);
            Assert.False(secondAcquire.IsCompleted);

            await first.DisposeAsync();
            await using var second = await secondAcquire.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (Directory.Exists(firstPath)) Directory.Delete(firstPath, recursive: true);
            if (Directory.Exists(secondPath)) Directory.Delete(secondPath, recursive: true);
        }
    }

    [SqlServerConfiguredFact]
    public async Task ExplicitIdentity_DifferentSourcesAtSamePathAreIndependent()
    {
        Assert.True(database.IsAvailable, "Configured SQL fixture did not produce an available database.");
        var path = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-sql-project-lock-explicit-independent",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            var options = new SourceMutationLockOptions
            {
                IdentityMode = SourceMutationLockIdentityMode.Explicit
            };
            var firstProvider = new SqlServerProjectLockProvider(
                database.ConnectionString!,
                new RepositoryRootGitTool(path),
                options);
            var secondProvider = new SqlServerProjectLockProvider(
                database.ConnectionString!,
                new RepositoryRootGitTool(path),
                options);

            await using var first = await firstProvider.AcquireAsync(
                new ProjectLockRequest(path, "tenant-a/repository-42"),
                CancellationToken.None);
            await using var second = await secondProvider.AcquireAsync(
                new ProjectLockRequest(path, "tenant-b/repository-42"),
                CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }

    [SqlServerConfiguredFact]
    public async Task SameRepositorySubdirectories_AreSerializedAcrossProviderInstances()
    {
        Assert.True(database.IsAvailable, "Configured SQL fixture did not produce an available database.");
        var repositoryRoot = Path.Combine(Path.GetTempPath(), "coding-agent-sql-project-lock", Guid.NewGuid().ToString("N"));
        var firstPath = Path.Combine(repositoryRoot, "src", "one");
        var secondPath = Path.Combine(repositoryRoot, "tests", "two");
        Directory.CreateDirectory(firstPath);
        Directory.CreateDirectory(secondPath);
        try
        {
            var git = new RepositoryRootGitTool(repositoryRoot);
            var firstProvider = new SqlServerProjectLockProvider(database.ConnectionString!, git);
            var secondProvider = new SqlServerProjectLockProvider(database.ConnectionString!, git);

            await using var first = await firstProvider.AcquireAsync(firstPath, CancellationToken.None);
            var secondAcquire = secondProvider.AcquireAsync(secondPath, CancellationToken.None).AsTask();
            await Task.Delay(150);
            Assert.False(secondAcquire.IsCompleted);

            await first.DisposeAsync();
            await using var second = await secondAcquire.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (Directory.Exists(repositoryRoot))
                Directory.Delete(repositoryRoot, recursive: true);
        }
    }

    [SqlServerConfiguredFact]
    public async Task KilledOwningSession_CancelsLeaseAndFailsClosed()
    {
        Assert.True(database.IsAvailable, "Configured SQL fixture did not produce an available database.");
        var repositoryRoot = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-sql-project-lock-kill",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repositoryRoot);
        try
        {
            var existingSessions = await GetLockSessionIdsAsync(database.ConnectionString!);
            var provider = new SqlServerProjectLockProvider(
                database.ConnectionString!,
                new RepositoryRootGitTool(repositoryRoot));
            await using var lease = await provider.AcquireAsync(repositoryRoot, CancellationToken.None);

            var owningSession = await WaitForNewLockSessionAsync(
                database.ConnectionString!,
                existingSessions,
                TimeSpan.FromSeconds(5));
            await KillSessionAsync(database.ConnectionString!, owningSession);
            await WaitForCancellationAsync(lease.LeaseLostToken, TimeSpan.FromSeconds(10));

            await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
                () => lease.EnsureActiveAsync(CancellationToken.None).AsTask());
        }
        finally
        {
            if (Directory.Exists(repositoryRoot))
                Directory.Delete(repositoryRoot, recursive: true);
        }
    }

    private static async Task<HashSet<int>> GetLockSessionIdsAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT session_id
            FROM sys.dm_exec_sessions
            WHERE program_name = N'CodingAgent.SourceMutationLock'
              AND session_id <> @@SPID;
            """;
        var sessions = new HashSet<int>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            sessions.Add(reader.GetInt16(0));
        return sessions;
    }

    private static async Task<int> WaitForNewLockSessionAsync(
        string connectionString,
        HashSet<int> existingSessions,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        do
        {
            var current = await GetLockSessionIdsAsync(connectionString);
            var added = current.Except(existingSessions).ToArray();
            if (added.Length == 1)
                return added[0];
            if (added.Length > 1)
            {
                throw new InvalidOperationException(
                    $"Expected one new source lock SQL session, but found {added.Length}.");
            }

            await Task.Delay(50);
        }
        while (DateTimeOffset.UtcNow < deadline);

        throw new TimeoutException("The SQL source lock session was not visible before the timeout.");
    }

    private static async Task KillSessionAsync(string connectionString, int sessionId)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"KILL {sessionId};";
        await command.ExecuteNonQueryAsync();
    }

    private static async Task WaitForCancellationAsync(CancellationToken token, TimeSpan timeout)
    {
        if (token.IsCancellationRequested)
            return;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(static state =>
        {
            ((TaskCompletionSource)state!).TrySetResult();
        }, completion);
        await completion.Task.WaitAsync(timeout);
    }
    private static string FindProgramFile() => RepositoryTestPaths.GetRepositoryFile(
        "src",
        "CodingAgent.Api",
        "Program.cs");

    private static string FindSourceMutationLockOptionsValidatorFile() => RepositoryTestPaths.GetRepositoryFile(
        "src",
        "CodingAgent.Api",
        "Configuration",
        "SourceMutationLockOptionsValidator.cs");

    private static string NormalizeWhitespace(string source) =>
        string.Join(" ", source.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string ExtractRequiredBlock(string source, string marker)
    {
        var markerIndex = source.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(markerIndex >= 0, $"Could not locate '{marker}' in Program.cs.");

        var openingBrace = source.IndexOf('{', markerIndex + marker.Length);
        Assert.True(openingBrace >= 0, $"Could not locate the block opened by '{marker}' in Program.cs.");

        var depth = 0;
        for (var index = openingBrace; index < source.Length; index++)
        {
            switch (source[index])
            {
                case '{':
                    depth++;
                    break;
                case '}':
                    depth--;
                    if (depth == 0)
                        return source[openingBrace..(index + 1)];
                    break;
            }
        }

        throw new InvalidOperationException($"Could not locate the block closed by '{marker}' in Program.cs.");
    }

    private static string FindSourceFile() => RepositoryTestPaths.GetRepositoryFile(
        "src",
        "CodingAgent.Api",
        "Coordination",
        "SqlServerProjectLockProvider.cs");

    private sealed class LeaseConstructionFailureSession(
        Exception constructionFailure,
        Task disposeTask,
        Exception? abortFailure = null,
        Exception? synchronousDisposeFailure = null)
        : ISqlServerProjectLockSession
    {
        private int _abortCount;
        private int _disposeCount;
        private int _releaseCount;
        private int _subscriptionCount;

        public event Action? ConnectionLost
        {
            add
            {
                Interlocked.Increment(ref _subscriptionCount);
                throw constructionFailure;
            }
            remove { }
        }

        public bool IsOpen => true;

        public int AbortCount => Volatile.Read(ref _abortCount);

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public int ReleaseCount => Volatile.Read(ref _releaseCount);

        public int SubscriptionCount => Volatile.Read(ref _subscriptionCount);

        public Task ProbeOwnershipAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The lease must not probe after construction fails.");

        public Task ReleaseAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _releaseCount);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            if (synchronousDisposeFailure is not null)
                throw synchronousDisposeFailure;

            return new ValueTask(disposeTask);
        }

        public void Abort()
        {
            Interlocked.Increment(ref _abortCount);
            if (abortFailure is not null)
                throw abortFailure;
        }
    }

    private sealed class AcquisitionFailureSession(Exception probeFailure, Task disposeTask)
        : ISqlServerProjectLockSession
    {
        private int _abortCount;
        private int _disposeCount;
        private int _releaseCount;

        public event Action? ConnectionLost
        {
            add { }
            remove { }
        }

        public bool IsOpen => true;

        public int AbortCount => Volatile.Read(ref _abortCount);

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public int ReleaseCount => Volatile.Read(ref _releaseCount);

        public Task ProbeOwnershipAsync(CancellationToken cancellationToken) =>
            Task.FromException(probeFailure);

        public Task ReleaseAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _releaseCount);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            return new ValueTask(disposeTask);
        }

        public void Abort() => Interlocked.Increment(ref _abortCount);
    }

    private sealed class RepositoryRootGitTool(string repositoryRoot) : IGitTool
    {
        public Task<bool> IsRepositoryAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<string?> GetHeadShaAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(new string('a', 40));

        public Task<CommandResult> DiffAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(Succeeded("diff"));

        public Task<CommandResult> CommitAsync(
            string projectPath,
            string message,
            IReadOnlyCollection<string> relativePaths,
            CancellationToken cancellationToken) =>
            Task.FromResult(Succeeded("commit"));

        public Task<string?> GetRepositoryRootAsync(
            string projectPath,
            CancellationToken cancellationToken) =>
            Task.FromResult<string?>(repositoryRoot);

        private static CommandResult Succeeded(string arguments) => new()
        {
            Status = CommandExecutionStatus.Succeeded,
            FileName = "git",
            Arguments = arguments,
            ExitCode = 0
        };
    }
}

