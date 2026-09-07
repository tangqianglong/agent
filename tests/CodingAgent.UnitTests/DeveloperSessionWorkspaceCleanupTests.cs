using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Observability;
using CodingAgent.Infrastructure.Workspaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

[Collection(DeveloperSessionCleanupTelemetryCollection.Name)]
public sealed class DeveloperSessionWorkspaceCleanupTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-developer-cleanup-tests",
        Guid.NewGuid().ToString("N"));
    private readonly MutableTimeProvider time = new(new DateTimeOffset(2026, 8, 18, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task CleanupAsync_ImmediateDeleteSucceeds_DoesNotCreateCustodyRecord()
    {
        var session = CreateSession();
        await File.WriteAllTextAsync(Path.Combine(session, "source.txt"), "content");
        var sut = CreateSut(deleteTree: DeleteTreeAsync);

        await sut.CleanupAsync(session, CancellationToken.None);

        Assert.False(Directory.Exists(session));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Equal(new DeveloperSessionCleanupStatus(0, 0, 0, 0, null),
            await sut.InspectAsync(CancellationToken.None));
    }

    [Fact]
    public void DeveloperSessionCleanupMetrics_RejectUnknownDimensionsWithoutPublishing()
    {
        var attemptsBefore = CollectCleanupTotals(false);
        var quarantineBefore = CollectCleanupTotals(true);
        var reaperBefore = CollectReaperTotals(false);
        var integrityBefore = CollectReaperTotals(true);
        var callbacks = 0;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, current) =>
            {
                if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                    instrument.Name.StartsWith("coding_agent.developer_session_cleanup.", StringComparison.Ordinal))
                {
                    current.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => Interlocked.Increment(ref callbacks));
        listener.Start();

        Assert.False(AgentDiagnostics.TryRecordDeveloperSessionCleanupAttempt("dynamic"));
        Assert.False(AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("dynamic"));
        Assert.False(AgentDiagnostics.TryRecordDeveloperSessionCleanupCustodyIntegrity("dynamic"));
        Assert.Equal(0, callbacks);
        AssertCleanupTotalsEqual(attemptsBefore, CollectCleanupTotals(false));
        AssertCleanupTotalsEqual(quarantineBefore, CollectCleanupTotals(true));
        AssertReaperTotalsEqual(reaperBefore, CollectReaperTotals(false));
        AssertReaperTotalsEqual(integrityBefore, CollectReaperTotals(true));
    }

    [Fact]
    public async Task CleanupAsync_HostileAttemptMetricObserverCannotReplaceSuccessfulDelete()
    {
        var expected = CollectCleanupTotals(false);
        var callbacks = 0;
        using var listener = CreateHostileMetricListener(
            AgentDiagnostics.DeveloperSessionCleanupAttemptMetricName,
            () => Interlocked.Increment(ref callbacks));
        var session = CreateSession();
        var sut = CreateSut(deleteTree: DeleteTreeAsync);

        await sut.CleanupAsync(session, CancellationToken.None);

        Assert.False(Directory.Exists(session));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Equal(0, callbacks);
        var exception = Record.Exception(listener.RecordObservableInstruments);
        Assert.NotNull(exception);
        Assert.Contains("simulated hostile developer-session cleanup metric listener", exception.ToString(), StringComparison.Ordinal);
        Assert.True(callbacks > 0);
        expected["deleted"]++;
        AssertCleanupTotalsEqual(expected, CollectCleanupTotals(false));
    }

    [Fact]
    public async Task CleanupAsync_HostileQuarantineMetricObserverCannotReplaceDurableCustody()
    {
        var expected = CollectCleanupTotals(true);
        var callbacks = 0;
        using var listener = CreateHostileMetricListener(
            AgentDiagnostics.DeveloperSessionCleanupQuarantinedMetricName,
            () => Interlocked.Increment(ref callbacks));
        var session = CreateSession();
        var sut = CreateSut(deleteTree: (_, _) => throw new IOException("locked"));

        await sut.CleanupAsync(session, CancellationToken.None);

        Assert.False(Directory.Exists(session));
        Assert.Single(Directory.EnumerateDirectories(QuarantineRoot));
        Assert.Single(Directory.EnumerateFiles(PendingRoot, "*.json"));
        Assert.Equal(0, callbacks);
        var exception = Record.Exception(listener.RecordObservableInstruments);
        Assert.NotNull(exception);
        Assert.Contains("simulated hostile developer-session cleanup metric listener", exception.ToString(), StringComparison.Ordinal);
        Assert.True(callbacks > 0);
        expected[true]++;
        AssertCleanupTotalsEqual(expected, CollectCleanupTotals(true));
    }

    [Fact]
    public async Task ReapAsync_HostileReaperMetricObserverCannotStopLaterCandidatesOrAlterDurableResults()
    {
        var setup = CreateSut(deleteTree: (_, _) => throw new IOException("locked"));
        for (var index = 0; index < 3; index++)
            await setup.CleanupAsync(CreateSession(), CancellationToken.None);

        var expected = CollectReaperTotals(false);
        var callbacks = 0;
        using var listener = CreateHostileMetricListener(
            AgentDiagnostics.DeveloperSessionCleanupReaperMetricName,
            () => Interlocked.Increment(ref callbacks));
        var sut = CreateSut(deleteTree: DeleteTreeAsync);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(new DeveloperSessionCleanupSweepResult(0, 3, 0, 0), result);
        Assert.Empty(Directory.EnumerateDirectories(QuarantineRoot));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
        Assert.Empty(Directory.EnumerateFiles(SettlingRoot));
        Assert.Equal(0, callbacks);
        var exception = Record.Exception(listener.RecordObservableInstruments);
        Assert.NotNull(exception);
        Assert.Contains("simulated hostile developer-session cleanup metric listener", exception.ToString(), StringComparison.Ordinal);
        Assert.True(callbacks >= 1);
        expected["deleted"] += 3;
        AssertReaperTotalsEqual(expected, CollectReaperTotals(false));
    }

    [Fact]
    public async Task ReapAsync_HostileCustodyIntegrityMetricObserverCannotReplaceDispositionOrStopLaterCandidate()
    {
        var invalidId = Guid.NewGuid();
        var invalid = await CreateChecksummedCustodyAsync(invalidId);
        await MutateRecordAsync(invalid.RecordPath, record => record["contentSha256"] = new string('0', 64));
        var validId = Guid.NewGuid();
        await CreateChecksummedCustodyAsync(validId);

        var expected = CollectReaperTotals(true);
        var callbacks = 0;
        using var listener = CreateHostileMetricListener(
            AgentDiagnostics.DeveloperSessionCleanupCustodyIntegrityMetricName,
            () => Interlocked.Increment(ref callbacks));
        var sut = CreateSut(deleteTree: DeleteTreeAsync);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(new DeveloperSessionCleanupSweepResult(0, 1, 0, 1), result);
        Assert.True(Directory.Exists(invalid.WorkspacePath));
        Assert.False(Directory.Exists(Path.Combine(QuarantineRoot, validId.ToString("N"))));
        Assert.Single(Directory.EnumerateFiles(ExhaustedRoot, "*.json"));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Equal(0, callbacks);
        var exception = Record.Exception(listener.RecordObservableInstruments);
        Assert.NotNull(exception);
        Assert.Contains("simulated hostile developer-session cleanup metric listener", exception.ToString(), StringComparison.Ordinal);
        Assert.True(callbacks >= 1);
        expected["checksum-invalid"] += 1;
        AssertReaperTotalsEqual(expected, CollectReaperTotals(true));
    }

    [Fact]
    public async Task CleanupAsync_DeleteFails_RenamesAndPersistsCustodyRecord()
    {
        var session = CreateSession();
        var sut = CreateSut(deleteTree: (_, _) => throw new IOException("locked"));

        await sut.CleanupAsync(session, CancellationToken.None);

        Assert.False(Directory.Exists(session));
        var quarantine = Assert.Single(Directory.EnumerateDirectories(QuarantineRoot));
        var record = Assert.Single(Directory.EnumerateFiles(PendingRoot, "*.json"));
        Assert.Contains("developer-session-quarantine/", await File.ReadAllTextAsync(record), StringComparison.Ordinal);
        Assert.True(Directory.Exists(quarantine));
    }

    [Fact]
    public async Task ReapAsync_DeletesQuarantineAndCustodyRecord()
    {
        var calls = 0;
        var session = CreateSession();
        var sut = CreateSut(deleteTree: (path, token) =>
        {
            calls++;
            if (calls == 1) throw new IOException("locked");
            return DeleteTreeAsync(path, token);
        });
        await sut.CleanupAsync(session, CancellationToken.None);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.DeletedWorkspaces);
        Assert.False(Directory.EnumerateDirectories(QuarantineRoot).Any());
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
    }

    [Fact]
    public async Task CleanupAsync_QuarantineRenameFails_TracksOriginalSessionForReaper()
    {
        var calls = 0;
        var session = CreateSession();
        var sut = CreateSut(
            deleteTree: (path, token) =>
            {
                calls++;
                if (calls == 1) throw new IOException("locked");
                return DeleteTreeAsync(path, token);
            },
            moveDirectory: (_, _) => throw new IOException("rename blocked"));

        await sut.CleanupAsync(session, CancellationToken.None);
        var record = Assert.Single(Directory.EnumerateFiles(PendingRoot));
        Assert.Contains("developer-sessions/", await File.ReadAllTextAsync(record), StringComparison.Ordinal);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.DeletedWorkspaces);
        Assert.False(Directory.Exists(session));
    }

    [Fact]
    public async Task ReapAsync_RetryFailureThenSuccess_PreservesCustodyUntilDeletion()
    {
        var calls = 0;
        var session = CreateSession();
        var sut = CreateSut(
            Options(retryMaxDelaySeconds: 1),
            (path, token) =>
            {
                calls++;
                if (calls <= 2) throw new IOException("locked");
                return DeleteTreeAsync(path, token);
            });
        await sut.CleanupAsync(session, CancellationToken.None);

        var first = await sut.ReapAsync(CancellationToken.None);
        Assert.Equal(1, first.RetriedRecords);
        Assert.Single(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(SettlingRoot));

        time.Advance(TimeSpan.FromSeconds(2));
        var second = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, second.DeletedWorkspaces);
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
    }

    [Fact]
    public async Task ReapAsync_RetryFailure_SchedulesBackoffFromSettlementTime()
    {
        var calls = 0;
        var attemptStartedAt = time.GetUtcNow();
        var deletionDuration = TimeSpan.FromSeconds(10);
        var session = CreateSession();
        var sut = CreateSut(
            Options(retryMaxDelaySeconds: 1),
            (path, token) =>
            {
                calls++;
                if (calls == 1) throw new IOException("initial lock");
                if (calls == 2)
                {
                    time.Advance(deletionDuration);
                    throw new IOException("reaper lock");
                }

                return DeleteTreeAsync(path, token);
            });
        await sut.CleanupAsync(session, CancellationToken.None);

        var failed = await sut.ReapAsync(CancellationToken.None);

        var settledAt = attemptStartedAt + deletionDuration;
        Assert.Equal(1, failed.RetriedRecords);
        Assert.Equal(2, calls);
        var pending = Assert.Single(Directory.EnumerateFiles(PendingRoot, "*.json"));
        using (var record = JsonDocument.Parse(await File.ReadAllTextAsync(pending)))
        {
            Assert.Equal(settledAt, record.RootElement.GetProperty("lastAttemptAt").GetDateTimeOffset());
            Assert.Equal(settledAt, record.RootElement.GetProperty("updatedAt").GetDateTimeOffset());
            Assert.Equal(settledAt.AddSeconds(1),
                record.RootElement.GetProperty("nextAttemptAt").GetDateTimeOffset());
        }

        var immediate = await sut.ReapAsync(CancellationToken.None);
        Assert.Equal(new DeveloperSessionCleanupSweepResult(0, 0, 0, 0), immediate);
        Assert.Equal(2, calls);

        time.Advance(TimeSpan.FromMilliseconds(999));
        var beforeDue = await sut.ReapAsync(CancellationToken.None);
        Assert.Equal(new DeveloperSessionCleanupSweepResult(0, 0, 0, 0), beforeDue);
        Assert.Equal(2, calls);

        time.Advance(TimeSpan.FromMilliseconds(1));
        var due = await sut.ReapAsync(CancellationToken.None);
        Assert.Equal(1, due.DeletedWorkspaces);
        Assert.Equal(3, calls);
        Assert.Empty(Directory.EnumerateFiles(PendingRoot, "*.json"));
    }

    [Fact]
    public async Task ReapAsync_ClockRegressionDuringFailure_ClampsBackoffToAttemptStart()
    {
        var calls = 0;
        var attemptStartedAt = time.GetUtcNow();
        var session = CreateSession();
        var sut = CreateSut(
            Options(retryMaxDelaySeconds: 1),
            (path, token) =>
            {
                calls++;
                if (calls == 1) throw new IOException("initial lock");
                if (calls == 2)
                {
                    time.Advance(TimeSpan.FromSeconds(-10));
                    throw new IOException("reaper lock");
                }

                return DeleteTreeAsync(path, token);
            });
        await sut.CleanupAsync(session, CancellationToken.None);

        var failed = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, failed.RetriedRecords);
        Assert.Equal(2, calls);
        var pending = Assert.Single(Directory.EnumerateFiles(PendingRoot, "*.json"));
        using (var record = JsonDocument.Parse(await File.ReadAllTextAsync(pending)))
        {
            Assert.Equal(attemptStartedAt, record.RootElement.GetProperty("lastAttemptAt").GetDateTimeOffset());
            Assert.Equal(attemptStartedAt, record.RootElement.GetProperty("updatedAt").GetDateTimeOffset());
            Assert.Equal(attemptStartedAt.AddSeconds(1),
                record.RootElement.GetProperty("nextAttemptAt").GetDateTimeOffset());
        }

        time.Advance(TimeSpan.FromSeconds(10));
        var beforeDue = await sut.ReapAsync(CancellationToken.None);
        Assert.Equal(new DeveloperSessionCleanupSweepResult(0, 0, 0, 0), beforeDue);
        Assert.Equal(2, calls);

        time.Advance(TimeSpan.FromSeconds(1));
        var due = await sut.ReapAsync(CancellationToken.None);
        Assert.Equal(1, due.DeletedWorkspaces);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task ReapAsync_LongEarlierAttempt_AllowsLaterRecordThatBecomesDueDuringSweep()
    {
        var firstOrphanId = Guid.ParseExact("00000000000000000000000000000001", "N");
        var secondOrphanId = Guid.ParseExact("00000000000000000000000000000002", "N");
        var firstLeaf = firstOrphanId.ToString("N");
        var secondLeaf = secondOrphanId.ToString("N");
        var firstWorkspace = Directory.CreateDirectory(Path.Combine(SessionsRoot, firstLeaf)).FullName;
        var secondWorkspace = Directory.CreateDirectory(Path.Combine(SessionsRoot, secondLeaf)).FullName;
        await WriteRecordAsync(
            Path.Combine(PendingRoot, firstOrphanId.ToString("N") + ".json"),
            firstOrphanId,
            $"developer-sessions/{firstLeaf}");
        await WriteRecordAsync(
            Path.Combine(PendingRoot, secondOrphanId.ToString("N") + ".json"),
            secondOrphanId,
            $"developer-sessions/{secondLeaf}",
            time.GetUtcNow().AddSeconds(5));
        var deleteCalls = 0;
        var sut = CreateSut(deleteTree: (path, token) =>
        {
            deleteCalls++;
            if (string.Equals(path, firstWorkspace, StringComparison.OrdinalIgnoreCase))
                time.Advance(TimeSpan.FromSeconds(10));
            return DeleteTreeAsync(path, token);
        });

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(2, result.DeletedWorkspaces);
        Assert.Equal(2, deleteCalls);
        Assert.False(Directory.Exists(firstWorkspace));
        Assert.False(Directory.Exists(secondWorkspace));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot, "*.json"));
    }

    [Fact]
    public async Task ReapAsync_InvalidCustody_RecordsActualSettlementTime()
    {
        var orphanId = Guid.ParseExact("00000000000000000000000000000003", "N");
        var startedAt = time.GetUtcNow();
        var attemptDuration = TimeSpan.FromSeconds(7);
        var leaf = orphanId.ToString("N");
        Directory.CreateDirectory(Path.Combine(SessionsRoot, leaf));
        await WriteRecordAsync(
            Path.Combine(PendingRoot, leaf + ".json"),
            orphanId,
            $"developer-sessions/{leaf}");
        var sut = CreateSut(deleteTree: (_, _) =>
        {
            time.Advance(attemptDuration);
            throw new DeveloperSessionCleanupException("invalid cleanup target");
        });

        var result = await sut.ReapAsync(CancellationToken.None);

        var settledAt = startedAt + attemptDuration;
        Assert.Equal(1, result.ExhaustedRecords);
        var exhausted = Assert.Single(Directory.EnumerateFiles(ExhaustedRoot, "*.json"));
        using var record = JsonDocument.Parse(await File.ReadAllTextAsync(exhausted));
        Assert.Equal(settledAt, record.RootElement.GetProperty("lastAttemptAt").GetDateTimeOffset());
        Assert.Equal(settledAt, record.RootElement.GetProperty("updatedAt").GetDateTimeOffset());
        Assert.Equal("invalid-custody", record.RootElement.GetProperty("lastFailureCode").GetString());
    }

    [Fact]
    public async Task ReapAsync_MaxAttemptsReached_MovesRecordToExhausted()
    {
        var session = CreateSession();
        var sut = CreateSut(
            Options(maxReaperAttempts: 1),
            (_, _) => throw new IOException("locked"));
        await sut.CleanupAsync(session, CancellationToken.None);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.ExhaustedRecords);
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(SettlingRoot));
        Assert.Single(Directory.EnumerateFiles(ExhaustedRoot));
        Assert.True(Directory.EnumerateDirectories(QuarantineRoot).Any());
    }

    [Fact]
    public async Task ReapAsync_MaxAgeReached_MovesRecordToExhausted()
    {
        var session = CreateSession();
        var sut = CreateSut(
            Options(maxOrphanAgeHours: 1),
            (_, _) => throw new IOException("locked"));
        await sut.CleanupAsync(session, CancellationToken.None);
        time.Advance(TimeSpan.FromHours(2));

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.ExhaustedRecords);
        Assert.Single(Directory.EnumerateFiles(ExhaustedRoot));
    }

    [Fact]
    public async Task ReapAsync_UntrackedQuarantine_ReconcilesAndDeletesIt()
    {
        var orphan = Directory.CreateDirectory(Path.Combine(QuarantineRoot, Guid.NewGuid().ToString("N"))).FullName;
        await File.WriteAllTextAsync(Path.Combine(orphan, "source.txt"), "content");
        var sut = CreateSut(deleteTree: DeleteTreeAsync);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.ReconciledRecords);
        Assert.Equal(1, result.DeletedWorkspaces);
        Assert.False(Directory.Exists(orphan));
    }

    [Fact]
    public async Task ReapAsync_StaleProcessingClaim_ReturnsItToPendingAndDeletesIt()
    {
        var calls = 0;
        var session = CreateSession();
        var sut = CreateSut(deleteTree: (path, token) =>
        {
            calls++;
            if (calls == 1) throw new IOException("locked");
            return DeleteTreeAsync(path, token);
        });
        await sut.CleanupAsync(session, CancellationToken.None);
        var pending = Assert.Single(Directory.EnumerateFiles(PendingRoot));
        var processing = Path.Combine(ProcessingRoot, Path.GetFileName(pending));
        File.Move(pending, processing);
        File.SetLastWriteTimeUtc(processing, time.GetUtcNow().AddMinutes(-5).UtcDateTime);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.DeletedWorkspaces);
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
    }

    [Fact]
    public async Task ReapAsync_StaleSettlementAfterCrash_ReturnsItToPendingAndDeletesIt()
    {
        var calls = 0;
        var session = CreateSession();
        var sut = CreateSut(deleteTree: (path, token) =>
        {
            calls++;
            if (calls == 1) throw new IOException("locked");
            return DeleteTreeAsync(path, token);
        });
        await sut.CleanupAsync(session, CancellationToken.None);
        var pending = Assert.Single(Directory.EnumerateFiles(PendingRoot));
        var orphanStem = Path.GetFileNameWithoutExtension(pending);
        var settlement = Path.Combine(SettlingRoot, $"{orphanStem}.{Guid.NewGuid():N}.json");
        File.Move(pending, settlement);
        File.SetLastWriteTimeUtc(settlement, time.GetUtcNow().AddMinutes(-5).UtcDateTime);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.DeletedWorkspaces);
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
        Assert.Empty(Directory.EnumerateFiles(SettlingRoot));
    }

    [Fact]
    public async Task ReapAsync_SettlementDestinationConflict_PreservesOwnedCustodyUntilRecovery()
    {
        var session = CreateSession();
        var setup = CreateSut(deleteTree: (_, _) => throw new IOException("locked"));
        await setup.CleanupAsync(session, CancellationToken.None);
        var trackedWorkspace = Assert.Single(Directory.EnumerateDirectories(QuarantineRoot));
        var pending = Assert.Single(Directory.EnumerateFiles(PendingRoot));
        var deleteCalls = 0;
        var sut = CreateSut(deleteTree: async (path, token) =>
        {
            if (Interlocked.Increment(ref deleteCalls) == 1)
            {
                await File.WriteAllTextAsync(pending, "{not-json", token);
                throw new IOException("locked");
            }
            await DeleteTreeAsync(path, token);
        });

        var conflicted = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(new DeveloperSessionCleanupSweepResult(0, 0, 0, 0), conflicted);
        Assert.Equal(1, deleteCalls);
        Assert.True(Directory.Exists(trackedWorkspace));
        Assert.Single(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
        var settlement = Assert.Single(Directory.EnumerateFiles(SettlingRoot));

        var quarantinedConflict = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, quarantinedConflict.ExhaustedRecords);
        Assert.Equal(1, deleteCalls);
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.True(File.Exists(settlement));
        File.SetLastWriteTimeUtc(settlement, time.GetUtcNow().AddMinutes(-5).UtcDateTime);

        var recovered = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, recovered.DeletedWorkspaces);
        Assert.Equal(2, deleteCalls);
        Assert.False(Directory.Exists(trackedWorkspace));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
        Assert.Empty(Directory.EnumerateFiles(SettlingRoot));
    }

    [Fact]
    public async Task ReapAsync_StaleClaimWithInvalidCanonicalDestination_PreservesClaimBeforeRepublish()
    {
        var session = CreateSession();
        var setup = CreateSut(deleteTree: (_, _) => throw new IOException("locked"));
        await setup.CleanupAsync(session, CancellationToken.None);
        var trackedWorkspace = Assert.Single(Directory.EnumerateDirectories(QuarantineRoot));
        var pending = Assert.Single(Directory.EnumerateFiles(PendingRoot));
        var orphanStem = Path.GetFileNameWithoutExtension(pending);
        var processing = Path.Combine(ProcessingRoot, $"{orphanStem}.{Guid.NewGuid():N}.json");
        File.Move(pending, processing);
        File.SetLastWriteTimeUtc(processing, time.GetUtcNow().AddMinutes(-5).UtcDateTime);
        await File.WriteAllTextAsync(pending, "{not-json");
        var deleteCalls = 0;
        var sut = CreateSut(deleteTree: (path, token) =>
        {
            Interlocked.Increment(ref deleteCalls);
            return DeleteTreeAsync(path, token);
        });

        var conflicted = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, conflicted.ExhaustedRecords);
        Assert.Equal(0, deleteCalls);
        Assert.True(Directory.Exists(trackedWorkspace));
        Assert.True(File.Exists(processing));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));

        var recovered = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, recovered.DeletedWorkspaces);
        Assert.Equal(1, deleteCalls);
        Assert.False(Directory.Exists(trackedWorkspace));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
        Assert.Empty(Directory.EnumerateFiles(SettlingRoot));
    }

    [Fact]
    public async Task InspectAsync_ActiveSettlement_IsReportedAsProcessingCustody()
    {
        var session = CreateSession();
        var sut = CreateSut(deleteTree: (_, _) => throw new IOException("locked"));
        await sut.CleanupAsync(session, CancellationToken.None);
        var pending = Assert.Single(Directory.EnumerateFiles(PendingRoot));
        var orphanStem = Path.GetFileNameWithoutExtension(pending);
        var settlement = Path.Combine(SettlingRoot, $"{orphanStem}.{Guid.NewGuid():N}.json");
        File.Move(pending, settlement);

        var status = await sut.InspectAsync(CancellationToken.None);

        Assert.Equal(0, status.PendingRecords);
        Assert.Equal(1, status.ProcessingRecords);
        Assert.Equal(0, status.ExhaustedRecords);
        Assert.Equal(0, status.CorruptRecords);
        Assert.NotNull(status.OldestPendingCreatedAt);
    }

    [Fact]
    public async Task ReapAsync_StaleClaimTimestampReadDenied_PreservesClaimWithoutThrowing()
    {
        var session = CreateSession();
        var setup = CreateSut(deleteTree: (_, _) => throw new IOException("locked"));
        await setup.CleanupAsync(session, CancellationToken.None);
        var trackedWorkspace = Assert.Single(Directory.EnumerateDirectories(QuarantineRoot));
        var pending = Assert.Single(Directory.EnumerateFiles(PendingRoot, "*.json"));
        var claim = Path.Combine(
            ProcessingRoot,
            $"{Path.GetFileNameWithoutExtension(pending)}.{Guid.NewGuid():N}.json");
        File.Move(pending, claim);
        File.SetLastWriteTimeUtc(claim, time.GetUtcNow().AddMinutes(-5).UtcDateTime);
        var deleteCalls = 0;
        var sut = CreateSut(
            deleteTree: (path, token) =>
            {
                Interlocked.Increment(ref deleteCalls);
                return DeleteTreeAsync(path, token);
            },
            getLastWriteTimeUtc: path =>
                string.Equals(path, claim, StringComparison.Ordinal)
                    ? throw new UnauthorizedAccessException("mtime read denied")
                    : File.GetLastWriteTimeUtc(path));

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(new DeveloperSessionCleanupSweepResult(0, 0, 0, 0), result);
        Assert.Equal(0, deleteCalls);
        Assert.True(Directory.Exists(trackedWorkspace));
        Assert.True(File.Exists(claim));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot, "*.json"));
    }

    [Fact]
    public async Task ReapAsync_StaleClaimRecordReadDenied_PreservesClaimWithoutThrowing()
    {
        var session = CreateSession();
        var setup = CreateSut(deleteTree: (_, _) => throw new IOException("locked"));
        await setup.CleanupAsync(session, CancellationToken.None);
        var trackedWorkspace = Assert.Single(Directory.EnumerateDirectories(QuarantineRoot));
        var pending = Assert.Single(Directory.EnumerateFiles(PendingRoot, "*.json"));
        var claim = Path.Combine(
            ProcessingRoot,
            $"{Path.GetFileNameWithoutExtension(pending)}.{Guid.NewGuid():N}.json");
        File.Move(pending, claim);
        File.SetLastWriteTimeUtc(claim, time.GetUtcNow().AddMinutes(-5).UtcDateTime);
        var deleteCalls = 0;
        var sut = CreateSut(
            deleteTree: (path, token) =>
            {
                Interlocked.Increment(ref deleteCalls);
                return DeleteTreeAsync(path, token);
            },
            beforeReadRecord: path =>
            {
                if (string.Equals(path, claim, StringComparison.Ordinal))
                    throw new UnauthorizedAccessException("claim read denied");
            });

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(new DeveloperSessionCleanupSweepResult(0, 0, 0, 0), result);
        Assert.Equal(0, deleteCalls);
        Assert.True(Directory.Exists(trackedWorkspace));
        Assert.True(File.Exists(claim));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot, "*.json"));
        Assert.Empty(Directory.EnumerateFiles(ExhaustedRoot, "*.corrupt-*.json"));
    }

    [Fact]
    public async Task ReapAsync_StaleCanonicalDestinationReadDenied_PreservesBothCustodies()
    {
        var session = CreateSession();
        var setup = CreateSut(deleteTree: (_, _) => throw new IOException("locked"));
        await setup.CleanupAsync(session, CancellationToken.None);
        var trackedWorkspace = Assert.Single(Directory.EnumerateDirectories(QuarantineRoot));
        var pending = Assert.Single(Directory.EnumerateFiles(PendingRoot, "*.json"));
        var claim = Path.Combine(
            ProcessingRoot,
            $"{Path.GetFileNameWithoutExtension(pending)}.{Guid.NewGuid():N}.json");
        File.Move(pending, claim);
        File.Copy(claim, pending);
        File.SetLastWriteTimeUtc(claim, time.GetUtcNow().AddMinutes(-5).UtcDateTime);
        var deleteCalls = 0;
        var sut = CreateSut(
            deleteTree: (path, token) =>
            {
                Interlocked.Increment(ref deleteCalls);
                return DeleteTreeAsync(path, token);
            },
            beforeReadRecord: path =>
            {
                if (string.Equals(path, pending, StringComparison.Ordinal))
                    throw new UnauthorizedAccessException("destination read denied");
            });

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(new DeveloperSessionCleanupSweepResult(0, 0, 0, 0), result);
        Assert.Equal(0, deleteCalls);
        Assert.True(Directory.Exists(trackedWorkspace));
        Assert.True(File.Exists(claim));
        Assert.True(File.Exists(pending));
        Assert.Empty(Directory.EnumerateFiles(ExhaustedRoot, "*.corrupt-*.json"));
    }

    [Fact]
    public async Task ReapAsync_StaleClaimMoveDenied_PreservesClaimWithoutThrowing()
    {
        var session = CreateSession();
        var setup = CreateSut(deleteTree: (_, _) => throw new IOException("locked"));
        await setup.CleanupAsync(session, CancellationToken.None);
        var trackedWorkspace = Assert.Single(Directory.EnumerateDirectories(QuarantineRoot));
        var pending = Assert.Single(Directory.EnumerateFiles(PendingRoot, "*.json"));
        var claim = Path.Combine(
            ProcessingRoot,
            $"{Path.GetFileNameWithoutExtension(pending)}.{Guid.NewGuid():N}.json");
        File.Move(pending, claim);
        File.SetLastWriteTimeUtc(claim, time.GetUtcNow().AddMinutes(-5).UtcDateTime);
        var deleteCalls = 0;
        var sut = CreateSut(
            deleteTree: (path, token) =>
            {
                Interlocked.Increment(ref deleteCalls);
                return DeleteTreeAsync(path, token);
            },
            moveStaleClaim: (_, _) => throw new UnauthorizedAccessException("stale move denied"));

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(new DeveloperSessionCleanupSweepResult(0, 0, 0, 0), result);
        Assert.Equal(0, deleteCalls);
        Assert.True(Directory.Exists(trackedWorkspace));
        Assert.True(File.Exists(claim));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot, "*.json"));
    }

    [Fact]
    public async Task ReapAsync_StalePreparedDeleteDenied_PreservesArtifactWithoutThrowing()
    {
        Directory.CreateDirectory(SettlingRoot);
        var prepared = Path.Combine(SettlingRoot, $"{Guid.NewGuid():N}.{Guid.NewGuid():N}.prepared");
        await File.WriteAllTextAsync(prepared, "prepared");
        File.SetLastWriteTimeUtc(prepared, time.GetUtcNow().AddMinutes(-5).UtcDateTime);
        var sut = CreateSut(
            deleteTree: DeleteTreeAsync,
            deleteStaleArtifact: path =>
            {
                if (string.Equals(path, prepared, StringComparison.Ordinal))
                    throw new UnauthorizedAccessException("prepared delete denied");
                File.Delete(path);
            });

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(new DeveloperSessionCleanupSweepResult(0, 0, 0, 0), result);
        Assert.True(File.Exists(prepared));
    }

    [Fact]
    public async Task CleanupAsync_DeleteFails_PersistsVersion2ChecksummedCustody()
    {
        var orphanId = Guid.ParseExact("10000000000000000000000000000001", "N");
        var (recordPath, _) = await CreateChecksummedCustodyAsync(orphanId);

        using var record = JsonDocument.Parse(await File.ReadAllTextAsync(recordPath));
        Assert.Equal(2, record.RootElement.GetProperty("schemaVersion").GetInt32());
        var checksum = record.RootElement.GetProperty("contentSha256").GetString();
        Assert.NotNull(checksum);
        Assert.Equal(64, checksum.Length);
        Assert.All(checksum, character =>
            Assert.True(character is >= '0' and <= '9' or >= 'a' and <= 'f'));

        var status = await CreateSut().InspectAsync(CancellationToken.None);
        Assert.Equal(0, status.LegacyActiveRecords);
        Assert.Equal(1, status.IntegrityProtectedActiveRecords);
    }

    [Fact]
    public async Task ReapAsync_LegacyVersion1Retry_UpgradesToChecksummedVersion2()
    {
        var orphanId = Guid.ParseExact("10000000000000000000000000000002", "N");
        var workspace = Path.Combine(SessionsRoot, orphanId.ToString("N"));
        Directory.CreateDirectory(workspace);
        await WriteRecordAsync(
            Path.Combine(PendingRoot, orphanId.ToString("N") + ".json"),
            orphanId,
            $"developer-sessions/{orphanId:N}");
        var before = await CreateSut().InspectAsync(CancellationToken.None);
        Assert.Equal(1, before.LegacyActiveRecords);
        Assert.Equal(0, before.IntegrityProtectedActiveRecords);
        var sut = CreateSut(deleteTree: (_, _) => throw new IOException("still locked"));

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.RetriedRecords);
        Assert.True(Directory.Exists(workspace));
        var pending = Assert.Single(Directory.EnumerateFiles(PendingRoot, "*.json"));
        using var record = JsonDocument.Parse(await File.ReadAllTextAsync(pending));
        Assert.Equal(2, record.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(64, record.RootElement.GetProperty("contentSha256").GetString()!.Length);
        var after = await sut.InspectAsync(CancellationToken.None);
        Assert.Equal(0, after.LegacyActiveRecords);
        Assert.Equal(1, after.IntegrityProtectedActiveRecords);
    }

    [Theory]
    [InlineData("semantic-field")]
    [InlineData("checksum")]
    [InlineData("missing-checksum")]
    [InlineData("noncanonical-checksum")]
    [InlineData("schema-downgrade-with-checksum")]
    [InlineData("future-schema")]
    public async Task ReapAsync_ChecksummedPendingTamper_FailsClosedAndContinuesValidCustody(
        string corruption)
    {
        var corruptOrphanId = Guid.ParseExact("10000000000000000000000000000003", "N");
        var validOrphanId = Guid.ParseExact("10000000000000000000000000000004", "N");
        var (corruptRecord, corruptWorkspace) = await CreateChecksummedCustodyAsync(corruptOrphanId);
        var (_, validWorkspace) = await CreateChecksummedCustodyAsync(validOrphanId);
        await MutateRecordAsync(corruptRecord, record =>
        {
            switch (corruption)
            {
                case "semantic-field":
                    record["lastFailureCode"] = "tampered";
                    break;
                case "checksum":
                    var checksum = record["contentSha256"]!.GetValue<string>();
                    record["contentSha256"] = (checksum[0] == '0' ? "1" : "0") + checksum[1..];
                    break;
                case "missing-checksum":
                    record.Remove("contentSha256");
                    break;
                case "noncanonical-checksum":
                    record["contentSha256"] = new string('A', 64);
                    break;
                case "schema-downgrade-with-checksum":
                    record["schemaVersion"] = 1;
                    break;
                case "future-schema":
                    record["schemaVersion"] = 3;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(corruption), corruption, null);
            }
        });
        var deleteCalls = 0;
        var sut = CreateSut(deleteTree: async (path, token) =>
        {
            Interlocked.Increment(ref deleteCalls);
            await DeleteTreeAsync(path, token);
        });

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.ExhaustedRecords);
        Assert.Equal(1, result.DeletedWorkspaces);
        Assert.Equal(1, deleteCalls);
        Assert.True(Directory.Exists(corruptWorkspace));
        Assert.False(Directory.Exists(validWorkspace));
        Assert.False(File.Exists(corruptRecord));
        Assert.Single(Directory.EnumerateFiles(ExhaustedRoot, "*.corrupt-*.json"));

        var nextSweep = await sut.ReapAsync(CancellationToken.None);
        Assert.Equal(new DeveloperSessionCleanupSweepResult(0, 0, 0, 0), nextSweep);
        Assert.Equal(1, deleteCalls);
        Assert.True(Directory.Exists(corruptWorkspace));
        Assert.False(File.Exists(Path.Combine(PendingRoot, corruptOrphanId.ToString("N") + ".json")));
    }

    [Theory]
    [InlineData("processing", false)]
    [InlineData("settling", false)]
    [InlineData("processing", true)]
    [InlineData("settling", true)]
    public async Task ReapAsync_ChecksummedStaleClaimTamper_FailsClosedWithoutRepublishAndContinues(
        string claimKind,
        bool corruptMoveFails)
    {
        var corruptOrphanId = Guid.ParseExact("10000000000000000000000000000005", "N");
        var validOrphanId = Guid.ParseExact("10000000000000000000000000000006", "N");
        var (pending, corruptWorkspace) = await CreateChecksummedCustodyAsync(corruptOrphanId);
        var (_, validWorkspace) = await CreateChecksummedCustodyAsync(validOrphanId);
        var claimRoot = claimKind switch
        {
            "processing" => ProcessingRoot,
            "settling" => SettlingRoot,
            _ => throw new ArgumentOutOfRangeException(nameof(claimKind), claimKind, null)
        };
        Directory.CreateDirectory(claimRoot);
        var claim = Path.Combine(claimRoot, $"{corruptOrphanId:N}.{Guid.NewGuid():N}.json");
        File.Move(pending, claim);
        await MutateRecordAsync(claim, record => record["lastFailureCode"] = "tampered");
        File.SetLastWriteTimeUtc(claim, time.GetUtcNow().AddMinutes(-5).UtcDateTime);
        var deleteCalls = 0;
        var sut = CreateSut(
            deleteTree: async (path, token) =>
            {
                Interlocked.Increment(ref deleteCalls);
                await DeleteTreeAsync(path, token);
            },
            moveCorruptRecord: corruptMoveFails
                ? (_, _) => throw new UnauthorizedAccessException("corrupt move denied")
                : null);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(corruptMoveFails ? 0 : 1, result.ExhaustedRecords);
        Assert.Equal(1, result.DeletedWorkspaces);
        Assert.Equal(1, deleteCalls);
        Assert.True(Directory.Exists(corruptWorkspace));
        Assert.False(Directory.Exists(validWorkspace));
        Assert.Equal(corruptMoveFails, File.Exists(claim));
        Assert.False(File.Exists(Path.Combine(PendingRoot, corruptOrphanId.ToString("N") + ".json")));
    }

    [Fact]
    public async Task ReapAsync_TamperedCanonicalDestination_CannotAuthorizeStaleClaimDeletion()
    {
        var orphanId = Guid.ParseExact("10000000000000000000000000000007", "N");
        var (pending, workspace) = await CreateChecksummedCustodyAsync(orphanId);
        Directory.CreateDirectory(ProcessingRoot);
        var claim = Path.Combine(ProcessingRoot, $"{orphanId:N}.{Guid.NewGuid():N}.json");
        File.Copy(pending, claim);
        File.SetLastWriteTimeUtc(claim, time.GetUtcNow().AddMinutes(-5).UtcDateTime);
        await MutateRecordAsync(pending, record => record["lastFailureCode"] = "tampered");
        var deleteCalls = 0;
        var sut = CreateSut(deleteTree: (_, _) =>
        {
            Interlocked.Increment(ref deleteCalls);
            return Task.CompletedTask;
        });

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.ExhaustedRecords);
        Assert.Equal(0, result.DeletedWorkspaces);
        Assert.Equal(0, deleteCalls);
        Assert.True(Directory.Exists(workspace));
        Assert.True(File.Exists(claim));
        Assert.False(File.Exists(pending));
        Assert.Single(Directory.EnumerateFiles(ExhaustedRoot, "*.corrupt-*.json"));
    }

    [Fact]
    public async Task ReapAsync_LegacyUpgradePublishOutcomeUnknown_RecognizesVersion2Destination()
    {
        var orphanId = Guid.ParseExact("10000000000000000000000000000008", "N");
        var workspace = Path.Combine(SessionsRoot, orphanId.ToString("N"));
        Directory.CreateDirectory(workspace);
        await WriteRecordAsync(
            Path.Combine(PendingRoot, orphanId.ToString("N") + ".json"),
            orphanId,
            $"developer-sessions/{orphanId:N}");
        var sut = CreateSut(
            deleteTree: (_, _) => throw new IOException("still locked"),
            publishPreparedRecord: (source, destination) =>
            {
                File.Move(source, destination, overwrite: false);
                throw new IOException("publish outcome unknown");
            });

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.RetriedRecords);
        Assert.True(Directory.Exists(workspace));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot, "*.json"));
        Assert.Empty(Directory.EnumerateFiles(SettlingRoot, "*.json"));
        var pending = Assert.Single(Directory.EnumerateFiles(PendingRoot, "*.json"));
        using var record = JsonDocument.Parse(await File.ReadAllTextAsync(pending));
        Assert.Equal(2, record.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(64, record.RootElement.GetProperty("contentSha256").GetString()!.Length);
    }

    [Fact]
    public async Task ReapAsync_LegacyUpgradePrepareFailure_PreservesProcessingCustody()
    {
        var orphanId = Guid.ParseExact("10000000000000000000000000000009", "N");
        var workspace = Path.Combine(SessionsRoot, orphanId.ToString("N"));
        Directory.CreateDirectory(workspace);
        await WriteRecordAsync(
            Path.Combine(PendingRoot, orphanId.ToString("N") + ".json"),
            orphanId,
            $"developer-sessions/{orphanId:N}");
        var sut = CreateSut(
            deleteTree: (_, _) => throw new IOException("still locked"),
            beforeWritePreparedRecord: _ => throw new UnauthorizedAccessException("prepare denied"));

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(new DeveloperSessionCleanupSweepResult(0, 0, 0, 0), result);
        Assert.True(Directory.Exists(workspace));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot, "*.json"));
        var claim = Assert.Single(Directory.EnumerateFiles(ProcessingRoot, "*.json"));
        using var record = JsonDocument.Parse(await File.ReadAllTextAsync(claim));
        Assert.Equal(1, record.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.False(record.RootElement.TryGetProperty("contentSha256", out _));
    }

    [Fact]
    public async Task ReapAsync_StaleCorruptProcessingClaim_FailsClosedWithoutDeletingWorkspace()
    {
        var session = CreateSession();
        var deleteCalls = 0;
        var sut = CreateSut(deleteTree: (_, _) =>
        {
            Interlocked.Increment(ref deleteCalls);
            return Task.CompletedTask;
        });
        Directory.CreateDirectory(ProcessingRoot);
        var claim = Path.Combine(ProcessingRoot, $"{Guid.NewGuid():N}.{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(claim, "{not-json");
        File.SetLastWriteTimeUtc(claim, time.GetUtcNow().AddMinutes(-5).UtcDateTime);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.ExhaustedRecords);
        Assert.Equal(0, deleteCalls);
        Assert.True(Directory.Exists(session));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
        Assert.Single(Directory.EnumerateFiles(ExhaustedRoot, "*.corrupt-*.json"));
    }

    [Fact]
    public async Task ReapAsync_PendingFilenamePayloadIdentityMismatch_FailsClosedBeforeDelete()
    {
        var session = CreateSession();
        var deleteCalls = 0;
        var sut = CreateSut(deleteTree: (_, _) =>
        {
            Interlocked.Increment(ref deleteCalls);
            return Task.CompletedTask;
        });
        var filenameOrphanId = Guid.NewGuid();
        var payloadOrphanId = Guid.NewGuid();
        await WriteRecordAsync(
            Path.Combine(PendingRoot, filenameOrphanId.ToString("N") + ".json"),
            payloadOrphanId,
            $"developer-sessions/{Path.GetFileName(session)}");

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.ExhaustedRecords);
        Assert.Equal(0, deleteCalls);
        Assert.True(Directory.Exists(session));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
        Assert.Single(Directory.EnumerateFiles(ExhaustedRoot, "*.corrupt-*.json"));
    }

    [Fact]
    public async Task ReapAsync_PendingAttemptCountOverflow_FailsClosedAndContinuesValidCustody()
    {
        var corruptOrphanId = Guid.ParseExact("00000000000000000000000000000001", "N");
        var validOrphanId = Guid.ParseExact("00000000000000000000000000000002", "N");
        var corruptWorkspace = Path.Combine(SessionsRoot, corruptOrphanId.ToString("N"));
        var validWorkspace = Path.Combine(SessionsRoot, validOrphanId.ToString("N"));
        Directory.CreateDirectory(corruptWorkspace);
        Directory.CreateDirectory(validWorkspace);
        await WriteRecordAsync(
            Path.Combine(PendingRoot, corruptOrphanId.ToString("N") + ".json"),
            corruptOrphanId,
            $"developer-sessions/{corruptOrphanId:N}",
            reaperAttemptCount: int.MaxValue);
        await WriteRecordAsync(
            Path.Combine(PendingRoot, validOrphanId.ToString("N") + ".json"),
            validOrphanId,
            $"developer-sessions/{validOrphanId:N}");
        var deleteCalls = 0;
        var sut = CreateSut(deleteTree: async (path, token) =>
        {
            Interlocked.Increment(ref deleteCalls);
            await DeleteTreeAsync(path, token);
        });

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.ExhaustedRecords);
        Assert.Equal(1, result.DeletedWorkspaces);
        Assert.Equal(1, deleteCalls);
        Assert.True(Directory.Exists(corruptWorkspace));
        Assert.False(Directory.Exists(validWorkspace));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
        Assert.Single(Directory.EnumerateFiles(ExhaustedRoot, "*.corrupt-*.json"));
    }

    [Fact]
    public async Task ReapAsync_OversizedPendingRecord_FailsClosedAndContinuesValidCustody()
    {
        var corruptOrphanId = Guid.ParseExact("00000000000000000000000000000001", "N");
        var validOrphanId = Guid.ParseExact("00000000000000000000000000000002", "N");
        var corruptWorkspace = Path.Combine(SessionsRoot, corruptOrphanId.ToString("N"));
        var validWorkspace = Path.Combine(SessionsRoot, validOrphanId.ToString("N"));
        Directory.CreateDirectory(corruptWorkspace);
        Directory.CreateDirectory(validWorkspace);
        Directory.CreateDirectory(PendingRoot);
        await File.WriteAllTextAsync(
            Path.Combine(PendingRoot, corruptOrphanId.ToString("N") + ".json"),
            new string('x', 16 * 1024 + 1));
        await WriteRecordAsync(
            Path.Combine(PendingRoot, validOrphanId.ToString("N") + ".json"),
            validOrphanId,
            $"developer-sessions/{validOrphanId:N}");
        var deleteCalls = 0;
        var sut = CreateSut(deleteTree: async (path, token) =>
        {
            Interlocked.Increment(ref deleteCalls);
            await DeleteTreeAsync(path, token);
        });

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.ExhaustedRecords);
        Assert.Equal(1, result.DeletedWorkspaces);
        Assert.Equal(1, deleteCalls);
        Assert.True(Directory.Exists(corruptWorkspace));
        Assert.False(Directory.Exists(validWorkspace));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
        Assert.Single(Directory.EnumerateFiles(ExhaustedRoot, "*.corrupt-*.json"));
    }

    [Theory]
    [InlineData("duplicate-property")]
    [InlineData("unknown-property")]
    [InlineData("case-alias")]
    public async Task ReapAsync_AmbiguousOrUnknownPendingProperty_FailsClosedAndContinuesValidCustody(
        string corruption)
    {
        var corruptOrphanId = Guid.ParseExact("00000000000000000000000000000001", "N");
        var validOrphanId = Guid.ParseExact("00000000000000000000000000000002", "N");
        var corruptWorkspace = Path.Combine(SessionsRoot, corruptOrphanId.ToString("N"));
        var validWorkspace = Path.Combine(SessionsRoot, validOrphanId.ToString("N"));
        Directory.CreateDirectory(corruptWorkspace);
        Directory.CreateDirectory(validWorkspace);
        var corruptRecord = Path.Combine(PendingRoot, corruptOrphanId.ToString("N") + ".json");
        await WriteRecordAsync(
            corruptRecord,
            corruptOrphanId,
            $"developer-sessions/{corruptOrphanId:N}");
        var payload = (await File.ReadAllTextAsync(corruptRecord)).TrimEnd();
        Assert.EndsWith("}", payload, StringComparison.Ordinal);
        var injectedProperty = corruption switch
        {
            "duplicate-property" => "\"reaperAttemptCount\":999",
            "unknown-property" => "\"futureSemantic\":true",
            "case-alias" => "\"ReaperAttemptCount\":999",
            _ => throw new ArgumentOutOfRangeException(nameof(corruption), corruption, null)
        };
        await File.WriteAllTextAsync(corruptRecord, $"{payload[..^1]},{injectedProperty}}}");
        await WriteRecordAsync(
            Path.Combine(PendingRoot, validOrphanId.ToString("N") + ".json"),
            validOrphanId,
            $"developer-sessions/{validOrphanId:N}");
        var deleteCalls = 0;
        var sut = CreateSut(deleteTree: async (path, token) =>
        {
            Interlocked.Increment(ref deleteCalls);
            await DeleteTreeAsync(path, token);
        });

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.ExhaustedRecords);
        Assert.Equal(1, result.DeletedWorkspaces);
        Assert.Equal(1, deleteCalls);
        Assert.True(Directory.Exists(corruptWorkspace));
        Assert.False(Directory.Exists(validWorkspace));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
        Assert.Single(Directory.EnumerateFiles(ExhaustedRoot, "*.corrupt-*.json"));
    }

    [Theory]
    [InlineData("processing")]
    [InlineData("settling")]
    public async Task ReapAsync_OversizedStaleClaim_FailsClosedWithoutRepublishAndContinuesPendingCleanup(
        string claimKind)
    {
        var corruptOrphanId = Guid.ParseExact("00000000000000000000000000000001", "N");
        var validOrphanId = Guid.ParseExact("00000000000000000000000000000002", "N");
        var corruptWorkspace = Path.Combine(SessionsRoot, corruptOrphanId.ToString("N"));
        var validWorkspace = Path.Combine(SessionsRoot, validOrphanId.ToString("N"));
        Directory.CreateDirectory(corruptWorkspace);
        Directory.CreateDirectory(validWorkspace);
        var claimRoot = claimKind switch
        {
            "processing" => ProcessingRoot,
            "settling" => SettlingRoot,
            _ => throw new ArgumentOutOfRangeException(nameof(claimKind), claimKind, null)
        };
        Directory.CreateDirectory(claimRoot);
        var claim = Path.Combine(claimRoot, $"{corruptOrphanId:N}.{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(claim, new string('x', 16 * 1024 + 1));
        File.SetLastWriteTimeUtc(claim, time.GetUtcNow().AddMinutes(-5).UtcDateTime);
        await WriteRecordAsync(
            Path.Combine(PendingRoot, validOrphanId.ToString("N") + ".json"),
            validOrphanId,
            $"developer-sessions/{validOrphanId:N}");
        var deleteCalls = 0;
        var sut = CreateSut(deleteTree: async (path, token) =>
        {
            Interlocked.Increment(ref deleteCalls);
            await DeleteTreeAsync(path, token);
        });

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.ExhaustedRecords);
        Assert.Equal(1, result.DeletedWorkspaces);
        Assert.Equal(1, deleteCalls);
        Assert.True(Directory.Exists(corruptWorkspace));
        Assert.False(Directory.Exists(validWorkspace));
        Assert.False(File.Exists(claim));
        Assert.False(File.Exists(Path.Combine(PendingRoot, corruptOrphanId.ToString("N") + ".json")));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot, "*.json"));
        Assert.Empty(Directory.EnumerateFiles(SettlingRoot, "*.json"));
        Assert.Single(Directory.EnumerateFiles(ExhaustedRoot, "*.corrupt-*.json"));
    }

    [Theory]
    [InlineData("processing")]
    [InlineData("settling")]
    public async Task ReapAsync_OversizedStaleClaimCorruptMoveFails_PreservesActiveCustodyAndContinuesPendingCleanup(
        string claimKind)
    {
        var corruptOrphanId = Guid.ParseExact("00000000000000000000000000000001", "N");
        var validOrphanId = Guid.ParseExact("00000000000000000000000000000002", "N");
        var corruptWorkspace = Path.Combine(SessionsRoot, corruptOrphanId.ToString("N"));
        var validWorkspace = Path.Combine(SessionsRoot, validOrphanId.ToString("N"));
        Directory.CreateDirectory(corruptWorkspace);
        Directory.CreateDirectory(validWorkspace);
        var claimRoot = claimKind switch
        {
            "processing" => ProcessingRoot,
            "settling" => SettlingRoot,
            _ => throw new ArgumentOutOfRangeException(nameof(claimKind), claimKind, null)
        };
        Directory.CreateDirectory(claimRoot);
        var claim = Path.Combine(claimRoot, $"{corruptOrphanId:N}.{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(claim, new string('x', 16 * 1024 + 1));
        File.SetLastWriteTimeUtc(claim, time.GetUtcNow().AddMinutes(-5).UtcDateTime);
        await WriteRecordAsync(
            Path.Combine(PendingRoot, validOrphanId.ToString("N") + ".json"),
            validOrphanId,
            $"developer-sessions/{validOrphanId:N}");
        var deleteCalls = 0;
        var sut = CreateSut(
            deleteTree: async (path, token) =>
            {
                Interlocked.Increment(ref deleteCalls);
                await DeleteTreeAsync(path, token);
            },
            moveCorruptRecord: (_, _) => throw new UnauthorizedAccessException("corrupt move denied"));

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(0, result.ExhaustedRecords);
        Assert.Equal(1, result.DeletedWorkspaces);
        Assert.Equal(1, deleteCalls);
        Assert.True(Directory.Exists(corruptWorkspace));
        Assert.False(Directory.Exists(validWorkspace));
        Assert.True(File.Exists(claim));
        Assert.False(File.Exists(Path.Combine(PendingRoot, corruptOrphanId.ToString("N") + ".json")));
        Assert.Empty(Directory.EnumerateFiles(ExhaustedRoot));
    }

    [Theory]
    [InlineData("updated-before-created")]
    [InlineData("next-before-created")]
    [InlineData("last-before-created")]
    [InlineData("last-after-updated")]
    [InlineData("owner-without-claimed")]
    [InlineData("claimed-without-owner")]
    [InlineData("claimed-after-updated")]
    public async Task ReapAsync_InvalidTimelineOrClaimPair_FailsClosedBeforeDelete(string corruption)
    {
        var orphanId = Guid.NewGuid();
        var workspace = Path.Combine(SessionsRoot, orphanId.ToString("N"));
        Directory.CreateDirectory(workspace);
        var createdAt = time.GetUtcNow();
        var updatedAt = createdAt;
        var nextAttemptAt = createdAt;
        DateTimeOffset? lastAttemptAt = null;
        string? claimOwner = null;
        DateTimeOffset? claimedAt = null;
        switch (corruption)
        {
            case "updated-before-created":
                updatedAt = createdAt.AddSeconds(-1);
                break;
            case "next-before-created":
                nextAttemptAt = createdAt.AddSeconds(-1);
                break;
            case "last-before-created":
                lastAttemptAt = createdAt.AddSeconds(-1);
                break;
            case "last-after-updated":
                lastAttemptAt = updatedAt.AddSeconds(1);
                break;
            case "owner-without-claimed":
                claimOwner = "worker-a";
                break;
            case "claimed-without-owner":
                claimedAt = createdAt;
                break;
            case "claimed-after-updated":
                claimOwner = "worker-a";
                claimedAt = updatedAt.AddSeconds(1);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(corruption), corruption, null);
        }
        await WriteRecordAsync(
            Path.Combine(PendingRoot, orphanId.ToString("N") + ".json"),
            orphanId,
            $"developer-sessions/{orphanId:N}",
            nextAttemptAt,
            createdAt: createdAt,
            updatedAt: updatedAt,
            lastAttemptAt: lastAttemptAt,
            claimOwner: claimOwner,
            claimedAt: claimedAt);
        var deleteCalls = 0;
        var sut = CreateSut(deleteTree: (_, _) =>
        {
            Interlocked.Increment(ref deleteCalls);
            return Task.CompletedTask;
        });

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.ExhaustedRecords);
        Assert.Equal(0, deleteCalls);
        Assert.True(Directory.Exists(workspace));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
        Assert.Single(Directory.EnumerateFiles(ExhaustedRoot, "*.corrupt-*.json"));
    }

    [Fact]
    public async Task ReapAsync_MaxPersistedAttemptCount_FailureSaturatesAndExhausts()
    {
        var orphanId = Guid.NewGuid();
        var workspace = Path.Combine(SessionsRoot, orphanId.ToString("N"));
        Directory.CreateDirectory(workspace);
        await WriteRecordAsync(
            Path.Combine(PendingRoot, orphanId.ToString("N") + ".json"),
            orphanId,
            $"developer-sessions/{orphanId:N}",
            reaperAttemptCount: 1_000);
        var sut = CreateSut(
            Options(maxReaperAttempts: 1_000),
            (_, _) => throw new IOException("still locked"));

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.ExhaustedRecords);
        Assert.True(Directory.Exists(workspace));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
        var exhausted = Assert.Single(Directory.EnumerateFiles(ExhaustedRoot, "*.json"));
        Assert.DoesNotContain(".corrupt-", Path.GetFileName(exhausted), StringComparison.Ordinal);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(exhausted));
        Assert.Equal(1_000, document.RootElement.GetProperty("reaperAttemptCount").GetInt32());
    }

    [Fact]
    public async Task ReapAsync_StaleProcessingFilenamePayloadIdentityMismatch_FailsClosedBeforeRepublish()
    {
        var session = CreateSession();
        var deleteCalls = 0;
        var sut = CreateSut(deleteTree: (_, _) =>
        {
            Interlocked.Increment(ref deleteCalls);
            return Task.CompletedTask;
        });
        var filenameOrphanId = Guid.NewGuid();
        var payloadOrphanId = Guid.NewGuid();
        var claim = Path.Combine(
            ProcessingRoot,
            $"{filenameOrphanId:N}.{Guid.NewGuid():N}.json");
        await WriteRecordAsync(
            claim,
            payloadOrphanId,
            $"developer-sessions/{Path.GetFileName(session)}");
        File.SetLastWriteTimeUtc(claim, time.GetUtcNow().AddMinutes(-5).UtcDateTime);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.ExhaustedRecords);
        Assert.Equal(0, deleteCalls);
        Assert.True(Directory.Exists(session));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
        Assert.Single(Directory.EnumerateFiles(ExhaustedRoot, "*.corrupt-*.json"));
    }

    [Fact]
    public async Task ReapAsync_PendingOrphanPathIdentityMismatch_FailsClosedBeforeDelete()
    {
        var session = CreateSession();
        var deleteCalls = 0;
        var sut = CreateSut(deleteTree: (_, _) =>
        {
            Interlocked.Increment(ref deleteCalls);
            return Task.CompletedTask;
        });
        var targetOrphanId = Guid.ParseExact(Path.GetFileName(session), "N");
        var custodyOrphanId = Guid.NewGuid();
        while (custodyOrphanId == targetOrphanId) custodyOrphanId = Guid.NewGuid();
        await WriteRecordAsync(
            Path.Combine(PendingRoot, custodyOrphanId.ToString("N") + ".json"),
            custodyOrphanId,
            $"developer-sessions/{Path.GetFileName(session)}");

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.ExhaustedRecords);
        Assert.Equal(0, deleteCalls);
        Assert.True(Directory.Exists(session));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
        Assert.Single(Directory.EnumerateFiles(ExhaustedRoot, "*.corrupt-*.json"));
    }

    [Fact]
    public async Task ReapAsync_StaleProcessingOrphanPathIdentityMismatch_FailsClosedBeforeRepublish()
    {
        var session = CreateSession();
        var deleteCalls = 0;
        var sut = CreateSut(deleteTree: (_, _) =>
        {
            Interlocked.Increment(ref deleteCalls);
            return Task.CompletedTask;
        });
        var targetOrphanId = Guid.ParseExact(Path.GetFileName(session), "N");
        var custodyOrphanId = Guid.NewGuid();
        while (custodyOrphanId == targetOrphanId) custodyOrphanId = Guid.NewGuid();
        var claim = Path.Combine(ProcessingRoot, $"{custodyOrphanId:N}.{Guid.NewGuid():N}.json");
        await WriteRecordAsync(
            claim,
            custodyOrphanId,
            $"developer-sessions/{Path.GetFileName(session)}");
        File.SetLastWriteTimeUtc(claim, time.GetUtcNow().AddMinutes(-5).UtcDateTime);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.ExhaustedRecords);
        Assert.Equal(0, deleteCalls);
        Assert.True(Directory.Exists(session));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
        Assert.Single(Directory.EnumerateFiles(ExhaustedRoot, "*.corrupt-*.json"));
    }

    [Fact]
    public async Task ReapAsync_CorruptRecord_DoesNotTouchWorkspaceAndFailsClosed()
    {
        var session = CreateSession();
        var sut = CreateSut(deleteTree: DeleteTreeAsync);
        await sut.CleanupAsync(Path.Combine(SessionsRoot, Guid.NewGuid().ToString("N")), CancellationToken.None);
        var record = Path.Combine(PendingRoot, Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(record, "{not-json");

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.ExhaustedRecords);
        Assert.True(Directory.Exists(session));
        Assert.Single(Directory.EnumerateFiles(ExhaustedRoot, "*.corrupt-*.json"));
    }

    [Fact]
    public async Task ReapAsync_CorruptPendingMoveFails_PreservesActiveCustodyWithoutExhaustedCount()
    {
        var session = CreateSession();
        Directory.CreateDirectory(PendingRoot);
        var record = Path.Combine(PendingRoot, Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(record, "{not-json");
        var sut = CreateSut(
            deleteTree: DeleteTreeAsync,
            moveCorruptRecord: (_, _) => throw new IOException("corrupt move blocked"));

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(0, result.ExhaustedRecords);
        Assert.True(File.Exists(record));
        Assert.True(Directory.Exists(session));
        Assert.Empty(Directory.EnumerateFiles(ExhaustedRoot));
        var status = await sut.InspectAsync(CancellationToken.None);
        Assert.Equal(1, status.PendingRecords);
        Assert.Equal(0, status.ExhaustedRecords);
        Assert.Equal(1, status.CorruptRecords);
    }

    [Fact]
    public async Task ReapAsync_CorruptStaleClaimMoveFails_PreservesActiveCustodyWithoutExhaustedCount()
    {
        Directory.CreateDirectory(ProcessingRoot);
        var claim = Path.Combine(ProcessingRoot, $"{Guid.NewGuid():N}.{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(claim, "{not-json");
        File.SetLastWriteTimeUtc(claim, time.GetUtcNow().AddMinutes(-5).UtcDateTime);
        var sut = CreateSut(
            deleteTree: DeleteTreeAsync,
            moveCorruptRecord: (_, _) => throw new UnauthorizedAccessException("corrupt move denied"));

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(0, result.ExhaustedRecords);
        Assert.True(File.Exists(claim));
        Assert.Empty(Directory.EnumerateFiles(ExhaustedRoot));
        var status = await sut.InspectAsync(CancellationToken.None);
        Assert.Equal(1, status.ProcessingRecords);
        Assert.Equal(0, status.ExhaustedRecords);
        Assert.Equal(1, status.CorruptRecords);
    }

    [Fact]
    public async Task ReapAsync_CorruptPendingMoveLosesSourceRace_DoesNotReportExhausted()
    {
        Directory.CreateDirectory(PendingRoot);
        var record = Path.Combine(PendingRoot, Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(record, "{not-json");
        var sut = CreateSut(
            deleteTree: DeleteTreeAsync,
            moveCorruptRecord: (source, _) =>
            {
                File.Delete(source);
                throw new FileNotFoundException("another reaper moved the corrupt record", source);
            });

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(0, result.ExhaustedRecords);
        Assert.False(File.Exists(record));
        Assert.Empty(Directory.EnumerateFiles(ExhaustedRoot));
    }

    [Fact]
    public async Task ReapAsync_BatchSizeOne_CorruptPrefixAcrossRestart_DoesNotStarveLaterValidRecord()
    {
        var options = Options();
        options.ReaperBatchSize = 1;
        var deleteCalls = 0;
        Task DeleteAfterRegistrationAsync(string path, CancellationToken cancellationToken)
        {
            deleteCalls++;
            if (deleteCalls == 1) throw new IOException("locked during registration");
            return DeleteTreeAsync(path, cancellationToken);
        }

        var sut = CreateSut(
            options,
            DeleteAfterRegistrationAsync,
            moveCorruptRecord: (_, _) => throw new IOException("corrupt move blocked"));
        var session = Directory.CreateDirectory(Path.Combine(SessionsRoot, "fair-scan-valid")).FullName;
        await sut.CleanupAsync(session, CancellationToken.None);
        var validRecord = Assert.Single(Directory.EnumerateFiles(PendingRoot, "*.json"));
        var validName = Path.GetFileName(validRecord);
        for (var index = 1; index <= 4; index++)
        {
            var corruptName = $"{index:x32}.json";
            Assert.True(StringComparer.Ordinal.Compare(corruptName, validName) < 0);
            await File.WriteAllTextAsync(Path.Combine(PendingRoot, corruptName), "{not-json");
        }

        var first = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(0, first.DeletedWorkspaces);
        Assert.True(File.Exists(validRecord));
        Assert.True(File.Exists(Path.Combine(CleanupRoot, "pending-scan.cursor")));

        var restarted = CreateSut(
            options,
            DeleteAfterRegistrationAsync,
            moveCorruptRecord: (_, _) => throw new IOException("corrupt move blocked"));
        var second = await restarted.ReapAsync(CancellationToken.None);

        Assert.Equal(1, second.DeletedWorkspaces);
        Assert.False(File.Exists(validRecord));
        Assert.Empty(Directory.EnumerateDirectories(QuarantineRoot));
        Assert.Equal(4, Directory.EnumerateFiles(PendingRoot, "*.json").Count());
    }

    [Fact]
    public async Task ReapAsync_BatchSizeOne_StaleClaimCorruptPrefixAcrossRestart_DoesNotStarveLaterValidClaim()
    {
        var options = Options();
        options.ReaperBatchSize = 1;
        Directory.CreateDirectory(ProcessingRoot);
        var validOrphanId = Guid.ParseExact("ffffffffffffffffffffffffffffffff", "N");
        var validClaimId = Guid.ParseExact("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", "N");
        var validWorkspace = Directory.CreateDirectory(
            Path.Combine(QuarantineRoot, validOrphanId.ToString("N"))).FullName;
        await File.WriteAllTextAsync(Path.Combine(validWorkspace, "source.txt"), "content");
        var validClaim = Path.Combine(ProcessingRoot, $"{validOrphanId:N}.{validClaimId:N}.json");
        await WriteRecordAsync(
            validClaim,
            validOrphanId,
            $"developer-session-quarantine/{validOrphanId:N}");
        File.SetLastWriteTimeUtc(validClaim, time.GetUtcNow().AddMinutes(-5).UtcDateTime);

        var corruptClaims = new List<string>();
        for (var index = 1; index <= 4; index++)
        {
            var orphanId = Guid.ParseExact(index.ToString("x32"), "N");
            var claimId = Guid.ParseExact((index + 16).ToString("x32"), "N");
            var claim = Path.Combine(ProcessingRoot, $"{orphanId:N}.{claimId:N}.json");
            Assert.True(
                StringComparer.Ordinal.Compare(Path.GetFileName(claim), Path.GetFileName(validClaim)) < 0);
            await File.WriteAllTextAsync(claim, "{not-json");
            File.SetLastWriteTimeUtc(claim, time.GetUtcNow().AddMinutes(-5).UtcDateTime);
            corruptClaims.Add(claim);
        }

        var sut = CreateSut(
            options,
            DeleteTreeAsync,
            moveCorruptRecord: (_, _) => throw new IOException("corrupt move blocked"));

        var first = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(0, first.DeletedWorkspaces);
        Assert.True(File.Exists(validClaim));
        Assert.True(Directory.Exists(validWorkspace));
        var cursorPath = Path.Combine(CleanupRoot, "processing-scan.cursor");
        Assert.Equal(
            Path.GetFileName(corruptClaims.MaxBy(Path.GetFileName, StringComparer.Ordinal)!),
            await File.ReadAllTextAsync(cursorPath));

        var restarted = CreateSut(
            options,
            DeleteTreeAsync,
            moveCorruptRecord: (_, _) => throw new IOException("corrupt move blocked"));
        var second = await restarted.ReapAsync(CancellationToken.None);

        Assert.Equal(1, second.DeletedWorkspaces);
        Assert.False(File.Exists(validClaim));
        Assert.False(Directory.Exists(validWorkspace));
        Assert.Equal(4, Directory.EnumerateFiles(ProcessingRoot, "*.json").Count());
    }

    [Fact]
    public async Task ReapAsync_AdministrativeStaleClaimScan_DoesNotReadBeyondBoundedWindow()
    {
        var options = Options();
        options.ReaperBatchSize = 1;
        Directory.CreateDirectory(ProcessingRoot);
        for (var index = 1; index <= 7; index++)
        {
            var orphanId = Guid.ParseExact(index.ToString("x32"), "N");
            var claimId = Guid.ParseExact((index + 16).ToString("x32"), "N");
            var claim = Path.Combine(ProcessingRoot, $"{orphanId:N}.{claimId:N}.json");
            await File.WriteAllTextAsync(claim, "{not-json");
            File.SetLastWriteTimeUtc(claim, time.GetUtcNow().AddMinutes(-5).UtcDateTime);
        }

        var processingReads = 0;
        var sut = CreateSut(
            options,
            DeleteTreeAsync,
            moveCorruptRecord: (_, _) => throw new IOException("corrupt move blocked"),
            beforeReadRecord: path =>
            {
                if (string.Equals(
                        Path.GetDirectoryName(path),
                        ProcessingRoot,
                        OperatingSystem.IsWindows()
                            ? StringComparison.OrdinalIgnoreCase
                            : StringComparison.Ordinal))
                    processingReads++;
            });

        await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(4, processingReads);
        Assert.Equal(7, Directory.EnumerateFiles(ProcessingRoot, "*.json").Count());
    }

    [Fact]
    public async Task ReapAsync_ProcessingEnumerationDenied_SkipsFaultedRootAndContinuesPendingCleanup()
    {
        var deleteCalls = 0;
        Task DeleteAfterRegistrationAsync(string path, CancellationToken cancellationToken)
        {
            deleteCalls++;
            if (deleteCalls == 1) throw new IOException("locked during registration");
            return DeleteTreeAsync(path, cancellationToken);
        }

        IEnumerable<string> EnumerateFiles(string path, string pattern, SearchOption searchOption) =>
            string.Equals(
                path,
                ProcessingRoot,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                ? YieldThenThrowUnauthorized(
                    Path.Combine(path, $"{Guid.NewGuid():N}.{Guid.NewGuid():N}.json"),
                    "processing enumeration denied")
                : Directory.EnumerateFiles(path, pattern, searchOption);

        var session = CreateSession();
        var sut = CreateSut(
            deleteTree: DeleteAfterRegistrationAsync,
            enumerateScanFiles: EnumerateFiles);
        await sut.CleanupAsync(session, CancellationToken.None);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.DeletedWorkspaces);
        Assert.Equal(2, deleteCalls);
        Assert.False(Directory.Exists(session));
        Assert.Empty(Directory.EnumerateDirectories(QuarantineRoot));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot, "*.json"));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot, "*.json"));
    }

    [Fact]
    public async Task ReapAsync_QuarantineEnumerationDenied_SkipsFaultedRootAndContinuesPendingCleanup()
    {
        var deleteCalls = 0;
        Task DeleteAfterRegistrationAsync(string path, CancellationToken cancellationToken)
        {
            deleteCalls++;
            if (deleteCalls == 1) throw new IOException("locked during registration");
            return DeleteTreeAsync(path, cancellationToken);
        }

        IEnumerable<string> EnumerateDirectories(string path, string pattern, SearchOption searchOption)
        {
            if (!string.Equals(
                    path,
                    QuarantineRoot,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return Directory.EnumerateDirectories(path, pattern, searchOption);

            var directory = Directory.EnumerateDirectories(path, pattern, searchOption).Single();
            return YieldThenThrowUnauthorized(directory, "quarantine enumeration denied");
        }

        var session = CreateSession();
        var sut = CreateSut(
            deleteTree: DeleteAfterRegistrationAsync,
            enumerateScanDirectories: EnumerateDirectories);
        await sut.CleanupAsync(session, CancellationToken.None);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.DeletedWorkspaces);
        Assert.Equal(2, deleteCalls);
        Assert.False(Directory.Exists(session));
        Assert.Empty(Directory.EnumerateDirectories(QuarantineRoot));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot, "*.json"));
    }

    [Fact]
    public async Task ReapAsync_PendingEnumerationDenied_DiscardsPartialWindowAndPreservesCustody()
    {
        var deleteCalls = 0;
        Task DeleteAfterRegistrationAsync(string path, CancellationToken cancellationToken)
        {
            deleteCalls++;
            throw new IOException("locked");
        }

        string? pendingRecord = null;
        IEnumerable<string> EnumerateFiles(string path, string pattern, SearchOption searchOption) =>
            string.Equals(
                path,
                PendingRoot,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                ? YieldThenThrowUnauthorized(pendingRecord!, "pending enumeration denied")
                : Directory.EnumerateFiles(path, pattern, searchOption);

        var session = CreateSession();
        var sut = CreateSut(
            deleteTree: DeleteAfterRegistrationAsync,
            enumerateScanFiles: EnumerateFiles);
        await sut.CleanupAsync(session, CancellationToken.None);
        pendingRecord = Directory.EnumerateFiles(PendingRoot, "*.json").Single();

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(new DeveloperSessionCleanupSweepResult(0, 0, 0, 0), result);
        Assert.Equal(1, deleteCalls);
        Assert.True(File.Exists(pendingRecord));
        Assert.Single(Directory.EnumerateDirectories(QuarantineRoot));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot, "*.json"));
    }

    [Fact]
    public async Task ReapAsync_BatchSizeOne_QuarantinePrefixAcrossRestart_DoesNotStarveLaterUntrackedDirectory()
    {
        var options = Options();
        options.ReaperBatchSize = 1;
        Directory.CreateDirectory(QuarantineRoot);
        var invalidDirectories = new List<string>();
        for (var index = 1; index <= 4; index++)
        {
            invalidDirectories.Add(Directory.CreateDirectory(
                Path.Combine(QuarantineRoot, $"{index:x32}.invalid")).FullName);
        }

        var validDirectory = Directory.CreateDirectory(Path.Combine(QuarantineRoot, "zzzz-valid")).FullName;
        await File.WriteAllTextAsync(Path.Combine(validDirectory, "source.txt"), "content");

        var sut = CreateSut(options, DeleteTreeAsync);
        var first = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(4, first.ExhaustedRecords);
        Assert.Equal(0, first.ReconciledRecords);
        Assert.True(Directory.Exists(validDirectory));
        var cursorPath = Path.Combine(CleanupRoot, "quarantine-scan.cursor");
        Assert.Equal(
            Path.GetFileName(invalidDirectories.MaxBy(Path.GetFileName, StringComparer.Ordinal)!),
            await File.ReadAllTextAsync(cursorPath));

        var restarted = CreateSut(options, DeleteTreeAsync);
        var second = await restarted.ReapAsync(CancellationToken.None);

        Assert.Equal(1, second.ReconciledRecords);
        Assert.Equal(1, second.DeletedWorkspaces);
        Assert.False(Directory.Exists(validDirectory));
        Assert.Equal(4, invalidDirectories.Count(Directory.Exists));
    }

    [Fact]
    public async Task ReapAsync_QuarantineRegistrationDenied_PreservesFaultedDirectoryAndContinuesSweep()
    {
        var faultedLeaf = "aaa-registration-denied";
        var validLeaf = "zzz-registration-valid";
        var faultedDirectory = Directory.CreateDirectory(Path.Combine(QuarantineRoot, faultedLeaf)).FullName;
        var validDirectory = Directory.CreateDirectory(Path.Combine(QuarantineRoot, validLeaf)).FullName;
        await File.WriteAllTextAsync(Path.Combine(faultedDirectory, "source.txt"), "preserve");
        await File.WriteAllTextAsync(Path.Combine(validDirectory, "source.txt"), "delete");
        var sut = CreateSut(
            deleteTree: DeleteTreeAsync,
            beforeRegisterRecord: relativePath =>
            {
                if (string.Equals(
                        relativePath,
                        $"developer-session-quarantine/{faultedLeaf}",
                        StringComparison.Ordinal))
                    throw new UnauthorizedAccessException("registration denied");
            });

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.ReconciledRecords);
        Assert.Equal(1, result.DeletedWorkspaces);
        Assert.True(Directory.Exists(faultedDirectory));
        Assert.False(Directory.Exists(validDirectory));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot, "*.json"));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot, "*.json"));
    }

    [Fact]
    public async Task ReapAsync_FairScanWindow_DoesNotExceedClaimBatchSize()
    {
        var options = Options();
        options.ReaperBatchSize = 1;
        var deleteCalls = 0;
        Task DeleteAfterRegistrationAsync(string path, CancellationToken cancellationToken)
        {
            deleteCalls++;
            if (deleteCalls <= 2) throw new IOException("locked during registration");
            return DeleteTreeAsync(path, cancellationToken);
        }

        var sut = CreateSut(options, DeleteAfterRegistrationAsync);
        await sut.CleanupAsync(CreateSession(), CancellationToken.None);
        await sut.CleanupAsync(CreateSession(), CancellationToken.None);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.DeletedWorkspaces);
        Assert.Single(Directory.EnumerateFiles(PendingRoot, "*.json"));
        Assert.Single(Directory.EnumerateDirectories(QuarantineRoot));
    }

    [Fact]
    public async Task ReapAsync_PendingRecordReadDenied_PreservesCustodyAndContinuesSweep()
    {
        var deleteCalls = 0;
        Task DeleteAfterRegistrationAsync(string path, CancellationToken cancellationToken)
        {
            deleteCalls++;
            if (deleteCalls <= 2) throw new IOException("locked during registration");
            return DeleteTreeAsync(path, cancellationToken);
        }

        string? deniedRecord = null;
        var sut = CreateSut(
            deleteTree: DeleteAfterRegistrationAsync,
            beforeReadRecord: path =>
            {
                if (string.Equals(path, deniedRecord, StringComparison.Ordinal))
                    throw new UnauthorizedAccessException("pending read denied");
            });
        await sut.CleanupAsync(CreateSession(), CancellationToken.None);
        await sut.CleanupAsync(CreateSession(), CancellationToken.None);
        deniedRecord = Directory.EnumerateFiles(PendingRoot, "*.json")
            .OrderBy(path => path, StringComparer.Ordinal)
            .First();

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.DeletedWorkspaces);
        Assert.Equal(3, deleteCalls);
        Assert.True(File.Exists(deniedRecord));
        Assert.Single(Directory.EnumerateFiles(PendingRoot, "*.json"));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot, "*.json"));
        Assert.Empty(Directory.EnumerateFiles(ExhaustedRoot, "*.corrupt-*.json"));
        Assert.Single(Directory.EnumerateDirectories(QuarantineRoot));
    }

    [Fact]
    public async Task ReapAsync_PendingClaimMoveDenied_PreservesPendingCustodyWithoutThrowing()
    {
        var deleteCalls = 0;
        Task DeleteAfterRegistrationAsync(string path, CancellationToken cancellationToken)
        {
            deleteCalls++;
            if (deleteCalls == 1) throw new IOException("locked during registration");
            return DeleteTreeAsync(path, cancellationToken);
        }

        var session = CreateSession();
        var sut = CreateSut(
            deleteTree: DeleteAfterRegistrationAsync,
            movePendingRecord: (_, _) => throw new UnauthorizedAccessException("claim move denied"));
        await sut.CleanupAsync(session, CancellationToken.None);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(0, result.DeletedWorkspaces);
        Assert.Equal(1, deleteCalls);
        Assert.False(Directory.Exists(session));
        Assert.Single(Directory.EnumerateDirectories(QuarantineRoot));
        Assert.Single(Directory.EnumerateFiles(PendingRoot, "*.json"));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot, "*.json"));
    }

    [Fact]
    public async Task ReapAsync_SettlementMoveDeniedAfterDelete_PreservesProcessingCustodyWithoutThrowing()
    {
        var deleteCalls = 0;
        Task DeleteAfterRegistrationAsync(string path, CancellationToken cancellationToken)
        {
            deleteCalls++;
            if (deleteCalls == 1) throw new IOException("locked during registration");
            return DeleteTreeAsync(path, cancellationToken);
        }

        var session = CreateSession();
        var sut = CreateSut(
            deleteTree: DeleteAfterRegistrationAsync,
            moveClaimToSettlement: (_, _) => throw new UnauthorizedAccessException("settlement move denied"));
        await sut.CleanupAsync(session, CancellationToken.None);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(0, result.DeletedWorkspaces);
        Assert.Equal(2, deleteCalls);
        Assert.False(Directory.Exists(session));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot, "*.json"));
        Assert.Single(Directory.EnumerateFiles(ProcessingRoot, "*.json"));
        Assert.Empty(Directory.EnumerateFiles(SettlingRoot, "*.json"));
        Assert.Equal(1, (await sut.InspectAsync(CancellationToken.None)).ProcessingRecords);
    }

    [Fact]
    public async Task ReapAsync_SettlementTimestampRefreshDenied_DoesNotMisclassifyOwnedClaimAsLost()
    {
        var deleteCalls = 0;
        Task DeleteAfterRegistrationAsync(string path, CancellationToken cancellationToken)
        {
            deleteCalls++;
            if (deleteCalls == 1) throw new IOException("locked during registration");
            return DeleteTreeAsync(path, cancellationToken);
        }

        var session = CreateSession();
        var sut = CreateSut(
            deleteTree: DeleteAfterRegistrationAsync,
            setLastWriteTimeUtc: (path, timestamp) =>
            {
                if (string.Equals(Path.GetDirectoryName(path), SettlingRoot, StringComparison.Ordinal))
                    throw new UnauthorizedAccessException("settlement timestamp denied");
                File.SetLastWriteTimeUtc(path, timestamp);
            });
        await sut.CleanupAsync(session, CancellationToken.None);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.DeletedWorkspaces);
        Assert.Equal(2, deleteCalls);
        Assert.False(Directory.Exists(session));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot, "*.json"));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot, "*.json"));
        Assert.Empty(Directory.EnumerateFiles(SettlingRoot, "*.json"));
    }

    [Fact]
    public async Task ReapAsync_SettlementPrepareWriteDenied_PreservesProcessingCustodyWithoutThrowing()
    {
        var deleteCalls = 0;
        Task DeleteAfterRegistrationAsync(string path, CancellationToken cancellationToken)
        {
            deleteCalls++;
            throw new IOException("locked");
        }

        var session = CreateSession();
        var sut = CreateSut(
            deleteTree: DeleteAfterRegistrationAsync,
            beforeWritePreparedRecord: _ =>
                throw new UnauthorizedAccessException("prepared write denied"));
        await sut.CleanupAsync(session, CancellationToken.None);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(new DeveloperSessionCleanupSweepResult(0, 0, 0, 0), result);
        Assert.Equal(2, deleteCalls);
        Assert.False(Directory.Exists(session));
        Assert.Single(Directory.EnumerateDirectories(QuarantineRoot));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot, "*.json"));
        Assert.Single(Directory.EnumerateFiles(ProcessingRoot, "*.json"));
        Assert.Empty(Directory.EnumerateFiles(SettlingRoot, "*.json"));
        Assert.Empty(Directory.EnumerateFiles(SettlingRoot, "*.prepared"));
    }

    [Fact]
    public async Task ReapAsync_SettlementPublishDenied_PreservesFencedCustodyWithoutThrowing()
    {
        var deleteCalls = 0;
        Task DeleteAfterRegistrationAsync(string path, CancellationToken cancellationToken)
        {
            deleteCalls++;
            throw new IOException("locked");
        }

        var session = CreateSession();
        var sut = CreateSut(
            deleteTree: DeleteAfterRegistrationAsync,
            publishPreparedRecord: (_, _) =>
                throw new UnauthorizedAccessException("publish denied"));
        await sut.CleanupAsync(session, CancellationToken.None);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(new DeveloperSessionCleanupSweepResult(0, 0, 0, 0), result);
        Assert.Equal(2, deleteCalls);
        Assert.Single(Directory.EnumerateDirectories(QuarantineRoot));
        Assert.Empty(Directory.EnumerateFiles(PendingRoot, "*.json"));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot, "*.json"));
        Assert.Single(Directory.EnumerateFiles(SettlingRoot, "*.json"));
        Assert.Empty(Directory.EnumerateFiles(SettlingRoot, "*.prepared"));
    }

    [Fact]
    public async Task ReapAsync_SettlementPublishOutcomeUnknownButDestinationValid_CompletesIdempotently()
    {
        var deleteCalls = 0;
        Task DeleteAfterRegistrationAsync(string path, CancellationToken cancellationToken)
        {
            deleteCalls++;
            throw new IOException("locked");
        }

        var session = CreateSession();
        var sut = CreateSut(
            deleteTree: DeleteAfterRegistrationAsync,
            publishPreparedRecord: (source, destination) =>
            {
                File.Move(source, destination, overwrite: false);
                throw new IOException("publish outcome unknown");
            });
        await sut.CleanupAsync(session, CancellationToken.None);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.RetriedRecords);
        Assert.Equal(2, deleteCalls);
        Assert.Single(Directory.EnumerateDirectories(QuarantineRoot));
        Assert.Single(Directory.EnumerateFiles(PendingRoot, "*.json"));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot, "*.json"));
        Assert.Empty(Directory.EnumerateFiles(SettlingRoot, "*.json"));
        Assert.Empty(Directory.EnumerateFiles(SettlingRoot, "*.prepared"));
    }

    [Fact]
    public async Task ReapAsync_SettlementDestinationReadDeniedAfterUnknownPublish_PreservesBothCustodies()
    {
        var deleteCalls = 0;
        Task DeleteAfterRegistrationAsync(string path, CancellationToken cancellationToken)
        {
            deleteCalls++;
            throw new IOException("locked");
        }

        var publishAttempted = false;
        string? publishedDestination = null;
        var session = CreateSession();
        var sut = CreateSut(
            deleteTree: DeleteAfterRegistrationAsync,
            beforeReadRecord: path =>
            {
                if (publishAttempted &&
                    string.Equals(path, publishedDestination, StringComparison.Ordinal))
                    throw new UnauthorizedAccessException("published destination read denied");
            },
            publishPreparedRecord: (source, destination) =>
            {
                File.Move(source, destination, overwrite: false);
                publishedDestination = destination;
                publishAttempted = true;
                throw new IOException("publish outcome unknown");
            });
        await sut.CleanupAsync(session, CancellationToken.None);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(new DeveloperSessionCleanupSweepResult(0, 0, 0, 0), result);
        Assert.Equal(2, deleteCalls);
        Assert.NotNull(publishedDestination);
        Assert.True(File.Exists(publishedDestination));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot, "*.json"));
        Assert.Single(Directory.EnumerateFiles(SettlingRoot, "*.json"));
        Assert.Empty(Directory.EnumerateFiles(SettlingRoot, "*.prepared"));
        Assert.Single(Directory.EnumerateDirectories(QuarantineRoot));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("C:/outside")]
    [InlineData("developer-sessions/leaf/child")]
    public async Task ReapAsync_InvalidCustodyPath_NeverDeletesOutsideManagedRoots(string relativePath)
    {
        var outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
        await File.WriteAllTextAsync(Path.Combine(outside, "keep.txt"), "keep");
        var sut = CreateSut(deleteTree: DeleteTreeAsync);
        await sut.CleanupAsync(Path.Combine(SessionsRoot, Guid.NewGuid().ToString("N")), CancellationToken.None);
        await WriteRecordAsync(relativePath);

        var result = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, result.ExhaustedRecords);
        Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
    }

    [Fact]
    public async Task CleanupAsync_PathOutsideManagedSessionsRoot_IsRejected()
    {
        var outside = Directory.CreateDirectory(Path.Combine(root, "outside", Guid.NewGuid().ToString("N"))).FullName;
        var sut = CreateSut(deleteTree: DeleteTreeAsync);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            sut.CleanupAsync(outside, CancellationToken.None));

        Assert.True(Directory.Exists(outside));
    }

    [Fact]
    public async Task ReapAsync_CancellationDuringClaim_ReturnsRecordToPending()
    {
        var calls = 0;
        var session = CreateSession();
        var cancellation = new CancellationTokenSource();
        var sut = CreateSut(deleteTree: (_, _) =>
        {
            calls++;
            if (calls == 1) throw new IOException("locked");
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        });
        await sut.CleanupAsync(session, CancellationToken.None);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.ReapAsync(cancellation.Token));

        Assert.Single(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
    }

    [Fact]
    public async Task ReapAsync_ConcurrentProcesses_ClaimAndDeleteOnlyOnce()
    {
        var session = CreateSession();
        var setup = CreateSut(deleteTree: (_, _) => throw new IOException("locked"));
        await setup.CleanupAsync(session, CancellationToken.None);
        var deleteCount = 0;
        async Task DeleteOnce(string path, CancellationToken token)
        {
            Interlocked.Increment(ref deleteCount);
            await Task.Delay(50, token);
            await DeleteTreeAsync(path, token);
        }
        var first = CreateSut(deleteTree: DeleteOnce);
        var second = CreateSut(deleteTree: DeleteOnce);

        await Task.WhenAll(
            first.ReapAsync(CancellationToken.None),
            second.ReapAsync(CancellationToken.None));

        Assert.Equal(1, deleteCount);
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
    }

    [Fact]
    public async Task ReapAsync_StaleQuarantineEnumeration_DoesNotRecreateCustodyAfterDeletion()
    {
        var session = CreateSession();
        var setup = CreateSut(deleteTree: (_, _) => throw new IOException("locked"));
        await setup.CleanupAsync(session, CancellationToken.None);
        var deleteCount = 0;
        Task DeleteOnce(string path, CancellationToken token)
        {
            Interlocked.Increment(ref deleteCount);
            return DeleteTreeAsync(path, token);
        }

        var quarantineSnapshotTaken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var continueStaleScan = new ManualResetEventSlim(false);
        var staleScanner = CreateSut(
            deleteTree: DeleteOnce,
            enumerateScanDirectories: (scanRoot, pattern, searchOption) =>
            {
                var snapshot = Directory.EnumerateDirectories(scanRoot, pattern, searchOption).ToArray();
                if (!string.Equals(scanRoot, QuarantineRoot, StringComparison.OrdinalIgnoreCase))
                    return snapshot;

                quarantineSnapshotTaken.TrySetResult();
                Assert.True(continueStaleScan.Wait(TimeSpan.FromSeconds(5)));
                return snapshot;
            });
        var staleSweep = Task.Run(() => staleScanner.ReapAsync(CancellationToken.None));
        await quarantineSnapshotTaken.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            File.Delete(Assert.Single(Directory.EnumerateFiles(PendingRoot, "*.json")));
            await DeleteTreeAsync(
                Assert.Single(Directory.EnumerateDirectories(QuarantineRoot)),
                CancellationToken.None);
        }
        finally
        {
            continueStaleScan.Set();
        }

        await staleSweep;

        Assert.Equal(0, deleteCount);
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
    }

    [Fact]
    public async Task ReapAsync_ExclusiveLease_PreventsTakeoverWhenClaimTimestampIsForcedStale()
    {
        var session = CreateSession();
        var setup = CreateSut(deleteTree: (_, _) => throw new IOException("locked"));
        await setup.CleanupAsync(session, CancellationToken.None);

        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = CreateSut(
            deleteTree: async (path, token) =>
            {
                firstEntered.TrySetResult();
                await releaseFirst.Task.WaitAsync(token);
                await DeleteTreeAsync(path, token);
            },
            processingClaimHeartbeatInterval: TimeSpan.FromSeconds(9));
        var firstSweep = first.ReapAsync(CancellationToken.None);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var originalClaim = Assert.Single(Directory.EnumerateFiles(ProcessingRoot, "*.json"));
        File.SetLastWriteTimeUtc(originalClaim, time.GetUtcNow().AddMinutes(-5).UtcDateTime);

        var contenderDeleteCalls = 0;
        var contender = CreateSut(
            deleteTree: (path, token) =>
            {
                Interlocked.Increment(ref contenderDeleteCalls);
                return DeleteTreeAsync(path, token);
            },
            processingClaimHeartbeatInterval: TimeSpan.FromSeconds(9));
        var contenderResult = await contender.ReapAsync(CancellationToken.None);

        Assert.Equal(new DeveloperSessionCleanupSweepResult(0, 0, 0, 0), contenderResult);
        Assert.Equal(0, contenderDeleteCalls);
        Assert.True(File.Exists(originalClaim));

        releaseFirst.TrySetResult();
        var firstResult = await firstSweep.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, firstResult.DeletedWorkspaces);
        Assert.Empty(Directory.EnumerateFiles(PendingRoot));
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
        Assert.Empty(Directory.EnumerateFiles(SettlingRoot));
    }

    [Fact]
    public async Task ReapAsync_HeartbeatPreventsPrematureStaleTakeover()
    {
        var session = CreateSession();
        var setup = CreateSut(deleteTree: (_, _) => throw new IOException("locked"));
        await setup.CleanupAsync(session, CancellationToken.None);

        var deleteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = CreateSut(
            deleteTree: async (path, token) =>
            {
                deleteEntered.TrySetResult();
                await releaseDelete.Task.WaitAsync(token);
                await DeleteTreeAsync(path, token);
            },
            processingClaimHeartbeatInterval: TimeSpan.FromMilliseconds(20));
        var ownerSweep = owner.ReapAsync(CancellationToken.None);
        await deleteEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var claim = Assert.Single(Directory.EnumerateFiles(ProcessingRoot, "*.json"));
        var cutoff = time.GetUtcNow().AddSeconds(-10).UtcDateTime;
        File.SetLastWriteTimeUtc(claim, time.GetUtcNow().AddMinutes(-5).UtcDateTime);

        using (var refreshTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            while (File.GetLastWriteTimeUtc(claim) <= cutoff)
                await Task.Delay(TimeSpan.FromMilliseconds(10), refreshTimeout.Token);
        }

        var replacementDeleteCalls = 0;
        var contender = CreateSut(
            deleteTree: (path, token) =>
            {
                Interlocked.Increment(ref replacementDeleteCalls);
                return DeleteTreeAsync(path, token);
            });
        var contenderResult = await contender.ReapAsync(CancellationToken.None);

        Assert.Equal(new DeveloperSessionCleanupSweepResult(0, 0, 0, 0), contenderResult);
        Assert.Equal(0, replacementDeleteCalls);
        Assert.True(File.Exists(claim));

        releaseDelete.TrySetResult();
        var ownerResult = await ownerSweep.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, ownerResult.DeletedWorkspaces);
        Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
        Assert.Empty(Directory.EnumerateFiles(SettlingRoot));
    }

    [Fact]
    public async Task ReapAsync_InvalidQuarantineLeaf_FailsClosedWithoutBlockingValidCleanup()
    {
        var invalid = Directory.CreateDirectory(Path.Combine(QuarantineRoot, "invalid.leaf")).FullName;
        var valid = Directory.CreateDirectory(Path.Combine(QuarantineRoot, Guid.NewGuid().ToString("N"))).FullName;
        await File.WriteAllTextAsync(Path.Combine(invalid, "keep.txt"), "keep");
        await File.WriteAllTextAsync(Path.Combine(valid, "delete.txt"), "delete");
        var sut = CreateSut(deleteTree: DeleteTreeAsync);

        var first = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(1, first.ReconciledRecords);
        Assert.Equal(1, first.DeletedWorkspaces);
        Assert.Equal(1, first.ExhaustedRecords);
        Assert.True(Directory.Exists(invalid));
        Assert.True(File.Exists(Path.Combine(invalid, "keep.txt")));
        Assert.False(Directory.Exists(valid));
        var marker = Assert.Single(Directory.EnumerateFiles(ExhaustedRoot, "*.corrupt-*.json"));
        var markerPayload = await File.ReadAllTextAsync(marker);
        Assert.DoesNotContain("invalid.leaf", markerPayload, StringComparison.Ordinal);
        Assert.DoesNotContain(QuarantineRoot, markerPayload, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, (await sut.InspectAsync(CancellationToken.None)).CorruptRecords);

        var second = await sut.ReapAsync(CancellationToken.None);

        Assert.Equal(0, second.ExhaustedRecords);
        Assert.Single(Directory.EnumerateFiles(ExhaustedRoot, "*.corrupt-*.json"));
        Assert.True(Directory.Exists(invalid));
    }

    [Fact]
    public async Task InspectAsync_ActiveCorruptRecord_DoesNotMakeExhaustedCountNegative()
    {
        var sut = CreateSut(deleteTree: DeleteTreeAsync);
        await sut.CleanupAsync(Path.Combine(SessionsRoot, Guid.NewGuid().ToString("N")), CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(PendingRoot, Guid.NewGuid().ToString("N") + ".json"), "bad");

        var status = await sut.InspectAsync(CancellationToken.None);

        Assert.Equal(0, status.ExhaustedRecords);
        Assert.Equal(1, status.CorruptRecords);
    }

    [Fact]
    public async Task InspectAsync_BacklogBeyondBound_ReportsTruncatedLowerBounds()
    {
        var options = Options();
        options.HealthMaxPendingRecords = 1;
        Directory.CreateDirectory(PendingRoot);
        for (var index = 1; index <= 4; index++)
            await File.WriteAllTextAsync(Path.Combine(PendingRoot, $"{index:x32}.json"), "{not-json");
        var sut = CreateSut(options, DeleteTreeAsync);

        var status = await sut.InspectAsync(CancellationToken.None);

        Assert.True(status.InspectionTruncated);
        Assert.Equal(3, status.PendingRecords);
        Assert.Equal(2, status.CorruptRecords);
        Assert.Null(status.OldestPendingCreatedAt);
    }

    [Theory]
    [InlineData("deleted", false)]
    [InlineData("deleted", true)]
    [InlineData("retry-success", false)]
    [InlineData("retry-success", true)]
    [InlineData("retry-custody", false)]
    [InlineData("retry-custody", true)]
    [InlineData("quarantine-renamed", false)]
    [InlineData("quarantine-renamed", true)]
    [InlineData("quarantine-original", false)]
    [InlineData("quarantine-original", true)]
    public async Task CleanupAsync_BlockingObserverCannotDelayDeletionOrCustodyHandoff(string scenario, bool throws)
    {
        _ = AgentDiagnostics.Meter;
        var quarantineMetric = scenario.StartsWith("quarantine-", StringComparison.Ordinal);
        var renamed = scenario != "quarantine-original";
        object dimension = quarantineMetric ? renamed : scenario == "deleted" ? "deleted" : "retry";
        var metricName = quarantineMetric
            ? AgentDiagnostics.DeveloperSessionCleanupQuarantinedMetricName
            : AgentDiagnostics.DeveloperSessionCleanupAttemptMetricName;
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseObserver = new ManualResetEventSlim();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName && instrument.Name == metricName)
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            if (tags.Length != 1 || !Equals(tags[0].Value, dimension))
                return;
            observed.TrySetResult();
            if (throws)
                throw new InvalidOperationException("test immediate cleanup observer failure");
            releaseObserver.Wait();
        });
        listener.Start();
        var session = CreateSession();
        await File.WriteAllTextAsync(Path.Combine(session, "owned-fixture.txt"), "retained until authorized cleanup");
        var options = Options();
        options.ImmediateDeleteAttempts = scenario == "retry-success" ? 2 : 1;
        var deleteCalls = 0;
        var sut = CreateSut(options, deleteTree: (path, token) =>
        {
            var call = Interlocked.Increment(ref deleteCalls);
            if (scenario != "deleted" && call == 1)
                throw new IOException("synthetic locked fixture");
            return DeleteTreeAsync(path, token);
        }, moveDirectory: renamed ? Directory.Move : (_, _) => throw new IOException("synthetic rename refusal"));
        Task? collection = null;
        Task? cleanup = null;
        try
        {
            collection = Task.Factory.StartNew(() => { _ = Record.Exception(listener.RecordObservableInstruments); },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            cleanup = Task.Factory.StartNew(() => sut.CleanupAsync(session, CancellationToken.None),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
            await observed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await cleanup.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(scenario == "retry-success" ? 2 : 1, deleteCalls);
            var custody = scenario is not ("deleted" or "retry-success");
            if (custody)
            {
                var record = Assert.Single(Directory.EnumerateFiles(PendingRoot, "*.json"));
                using var payload = JsonDocument.Parse(await File.ReadAllTextAsync(record));
                Assert.Equal(1, payload.RootElement.GetProperty("immediateAttemptCount").GetInt32());
                Assert.Equal(0, payload.RootElement.GetProperty("reaperAttemptCount").GetInt32());
                Assert.StartsWith(renamed ? "developer-session-quarantine/" : "developer-sessions/",
                    payload.RootElement.GetProperty("relativePath").GetString(), StringComparison.Ordinal);
                Assert.Equal(!renamed, Directory.Exists(session));
                Assert.Equal(renamed ? 1 : 0, Directory.EnumerateDirectories(QuarantineRoot).Count());
                Assert.Equal(1, (await sut.InspectAsync(CancellationToken.None)).PendingRecords);
                // A new cleaner must recover the durable record while the measurement listener remains blocked.
                var recovered = await CreateSut().ReapAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Equal(1, recovered.DeletedWorkspaces);
                Assert.Equal(0, recovered.RetriedRecords);
                Assert.Equal(0, recovered.ExhaustedRecords);
                Assert.False(Directory.Exists(session));
                Assert.Empty(Directory.EnumerateDirectories(QuarantineRoot));
            }
            else
            {
                Assert.False(Directory.Exists(session));
                Assert.Empty(Directory.EnumerateDirectories(QuarantineRoot));
            }
            Assert.Empty(Directory.EnumerateFiles(PendingRoot));
            Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
            Assert.Equal(new DeveloperSessionCleanupStatus(0, 0, 0, 0, null),
                await sut.InspectAsync(CancellationToken.None));
            Assert.False(releaseObserver.IsSet);
            if (!throws)
                Assert.False(collection.IsCompleted);
        }
        finally
        {
            releaseObserver.Set();
            try
            {
                if (cleanup is not null)
                    await cleanup.WaitAsync(TimeSpan.FromSeconds(3));
            }
            finally
            {
                if (collection is not null)
                    await collection.WaitAsync(TimeSpan.FromSeconds(3));
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CleanupCounter_PreservesObservableIdentityAndExactlyTwoTypedSeries(bool quarantine)
    {
        Instrument? published = null;
        _ = AgentDiagnostics.Meter;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, _) =>
            {
                if (instrument.Meter.Name == AgentDiagnostics.SourceName && instrument.Name == CleanupMetricName(quarantine))
                    published = instrument;
            }
        };
        listener.Start();
        var counter = Assert.IsType<ObservableCounter<long>>(published);
        Assert.Same(AgentDiagnostics.Meter, counter.Meter);
        Assert.Equal("CodingAgent", counter.Meter.Name);
        Assert.Equal("1.0.0", counter.Meter.Version);
        Assert.Equal(CleanupMetricName(quarantine), counter.Name);
        Assert.Equal(quarantine ? "{custody}" : "{attempt}", counter.Unit);
        Assert.Equal(2, CollectCleanupTotals(quarantine).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupCounter_ConcurrentRecordingAndRepeatedCollectionPreserveTypedTotals(bool quarantine)
    {
        var expected = CollectCleanupTotals(quarantine);
        for (var round = 0; round < 3; round++)
        {
            await Task.WhenAll(Enumerable.Range(0, 128).Select(index => Task.Run(() =>
                Assert.True(RecordCleanupTotal(quarantine, index % 2 == 1)))));
            foreach (var dimension in CleanupDimensions(quarantine))
                expected[dimension] += 64;
            AssertCleanupTotalsEqual(expected, CollectCleanupTotals(quarantine));
            AssertCleanupTotalsEqual(expected, CollectCleanupTotals(quarantine));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CleanupCounter_RecordsWithoutListenerAndPreservesTypedTotalsAcrossReconnect(bool quarantine)
    {
        var expected = CollectCleanupTotals(quarantine);
        for (var index = 0; index < 2; index++)
        {
            Assert.True(RecordCleanupTotal(quarantine, index == 1));
            expected[CleanupDimensions(quarantine)[index]]++;
            AssertCleanupTotalsEqual(expected, CollectCleanupTotals(quarantine));
        }
        AssertCleanupTotalsEqual(expected, CollectCleanupTotals(quarantine));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("dynamic-workspace")]
    [InlineData(" deleted ")]
    public void CleanupCounter_UnknownAttemptCannotAlterAnySeries(string? outcome)
    {
        var attempts = CollectCleanupTotals(false);
        var quarantine = CollectCleanupTotals(true);
        Assert.False(AgentDiagnostics.TryRecordDeveloperSessionCleanupAttempt(outcome!));
        AssertCleanupTotalsEqual(attempts, CollectCleanupTotals(false));
        AssertCleanupTotalsEqual(quarantine, CollectCleanupTotals(true));
    }

    private static string CleanupMetricName(bool quarantine) => quarantine
        ? AgentDiagnostics.DeveloperSessionCleanupQuarantinedMetricName
        : AgentDiagnostics.DeveloperSessionCleanupAttemptMetricName;

    private static object[] CleanupDimensions(bool quarantine) => quarantine
        ? [false, true]
        : ["deleted", "retry"];

    private static bool RecordCleanupTotal(bool quarantine, bool second) => quarantine
        ? AgentDiagnostics.TryRecordDeveloperSessionCleanupQuarantined(second)
        : AgentDiagnostics.TryRecordDeveloperSessionCleanupAttempt(second ? "retry" : "deleted");

    private static Dictionary<object, long> CollectCleanupTotals(bool quarantine)
    {
        _ = AgentDiagnostics.Meter;
        var totals = new Dictionary<object, long>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, current) =>
            {
                if (instrument.Meter.Name == AgentDiagnostics.SourceName && instrument.Name == CleanupMetricName(quarantine))
                    current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            Assert.Equal(1, tags.Length);
            Assert.Equal(quarantine ? "renamed" : "outcome", tags[0].Key);
            object dimension = quarantine ? Assert.IsType<bool>(tags[0].Value) : Assert.IsType<string>(tags[0].Value);
            Assert.Contains(dimension, CleanupDimensions(quarantine));
            Assert.True(value >= 0);
            Assert.True(totals.TryAdd(dimension, value));
        });
        listener.Start();
        listener.RecordObservableInstruments();
        Assert.Equal(2, totals.Count);
        return totals;
    }

    private static void AssertCleanupTotalsEqual(IReadOnlyDictionary<object, long> expected, IReadOnlyDictionary<object, long> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        foreach (var (dimension, value) in expected)
            Assert.Equal(value, actual[dimension]);
    }

    [Theory]
    [InlineData("deleted", false)]
    [InlineData("deleted", true)]
    [InlineData("retry", false)]
    [InlineData("retry", true)]
    [InlineData("exhausted", false)]
    [InlineData("exhausted", true)]
    [InlineData("corrupt", false)]
    [InlineData("corrupt", true)]
    [InlineData("legacy-read", false)]
    [InlineData("legacy-read", true)]
    [InlineData("checksum-invalid", false)]
    [InlineData("checksum-invalid", true)]
    [InlineData("unsupported-schema", false)]
    [InlineData("unsupported-schema", true)]
    public async Task ReapAsync_BlockingObserverCannotDelayDispositionCandidatesOrRelease(string scenario, bool throws)
    {
        // All records and workspaces are owned synthetic fixtures beneath this test's temporary root.
        var first = await CreateChecksummedCustodyAsync(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var second = await CreateChecksummedCustodyAsync(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var third = await CreateChecksummedCustodyAsync(Guid.Parse("00000000-0000-0000-0000-000000000003"));
        var integrity = scenario is "legacy-read" or "checksum-invalid" or "unsupported-schema";
        var invalid = scenario is "corrupt" or "checksum-invalid" or "unsupported-schema";
        if (scenario is "corrupt" or "checksum-invalid")
            await MutateRecordAsync(first.RecordPath, record => record["contentSha256"] = new string('0', 64));
        else if (scenario == "unsupported-schema")
            await MutateRecordAsync(first.RecordPath, record => record["schemaVersion"] = 99);
        else if (scenario == "legacy-read")
            await MutateRecordAsync(first.RecordPath, record =>
            {
                record["schemaVersion"] = 1;
                record.Remove("contentSha256");
            });

        _ = AgentDiagnostics.Meter;
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseObserver = new ManualResetEventSlim(false);
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, current) =>
            {
                var metric = integrity ? AgentDiagnostics.DeveloperSessionCleanupCustodyIntegrityMetricName
                    : AgentDiagnostics.DeveloperSessionCleanupReaperMetricName;
                if (instrument.Meter.Name == AgentDiagnostics.SourceName && instrument.Name == metric)
                    current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            if (tags.Length != 1 || tags[0].Key != "outcome" || !Equals(tags[0].Value, scenario))
                return;
            observed.TrySetResult();
            if (throws)
                throw new InvalidOperationException("synthetic reaper/custody observer failure");
            releaseObserver.Wait();
        });
        listener.Start();
        var deletedPaths = new List<string>();
        var sut = CreateSut(options: Options(maxReaperAttempts: scenario == "exhausted" ? 1 : 3), deleteTree: (path, token) =>
        {
            deletedPaths.Add(path);
            if (path == first.WorkspacePath && scenario is "retry" or "exhausted")
                throw new IOException("synthetic locked custody fixture");
            return DeleteTreeAsync(path, token);
        });
        Task? collection = null;
        Task<DeveloperSessionCleanupSweepResult>? sweep = null;
        try
        {
            collection = Task.Factory.StartNew(() => { _ = Record.Exception(listener.RecordObservableInstruments); },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            sweep = Task.Factory.StartNew(() => sut.ReapAsync(CancellationToken.None),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
            await observed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var result = await sweep.WaitAsync(TimeSpan.FromSeconds(2));
            var retained = invalid || scenario is "retry" or "exhausted";
            var retried = scenario == "retry" ? 1 : 0;
            var exhausted = invalid || scenario == "exhausted" ? 1 : 0;
            Assert.Equal(new DeveloperSessionCleanupSweepResult(0, retained ? 2 : 3, retried, exhausted), result);
            Assert.Equal(retained, Directory.Exists(first.WorkspacePath));
            Assert.False(Directory.Exists(second.WorkspacePath));
            Assert.False(Directory.Exists(third.WorkspacePath));
            Assert.Equal(invalid ? 2 : 3, deletedPaths.Count);
            if (invalid)
                Assert.DoesNotContain(first.WorkspacePath, deletedPaths);
            Assert.Equal(retried, Directory.EnumerateFiles(PendingRoot, "*.json").Count());
            Assert.Equal(exhausted, Directory.EnumerateFiles(ExhaustedRoot, "*.json").Count());
            Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
            Assert.Empty(Directory.EnumerateFiles(SettlingRoot));
            if (scenario is "retry" or "exhausted")
            {
                var record = Assert.Single(Directory.EnumerateFiles(retried == 1 ? PendingRoot : ExhaustedRoot, "*.json"));
                using var payload = JsonDocument.Parse(await File.ReadAllTextAsync(record));
                Assert.Equal(1, payload.RootElement.GetProperty("reaperAttemptCount").GetInt32());
                Assert.Equal(JsonValueKind.Null, payload.RootElement.GetProperty("claimOwner").ValueKind);
                Assert.Equal(JsonValueKind.Null, payload.RootElement.GetProperty("claimedAt").ValueKind);
            }
            // Reuse the same in-memory gate, then prove a new cleaner can acquire the persisted lease.
            var status = await sut.InspectAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(retried, status.PendingRecords);
            Assert.Equal(scenario == "exhausted" ? 1 : 0, status.ExhaustedRecords);
            Assert.Equal(invalid ? 1 : 0, status.CorruptRecords);
            Assert.Equal(new DeveloperSessionCleanupSweepResult(0, 0, 0, 0),
                await sut.ReapAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)));
            if (retried == 1)
                time.Advance(TimeSpan.FromSeconds(3));
            var recovered = await CreateSut().ReapAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(new DeveloperSessionCleanupSweepResult(0, retried, 0, 0), recovered);
            Assert.Equal(invalid || scenario == "exhausted", Directory.Exists(first.WorkspacePath));
            Assert.Empty(Directory.EnumerateFiles(PendingRoot));
            Assert.Empty(Directory.EnumerateFiles(ProcessingRoot));
            Assert.Empty(Directory.EnumerateFiles(SettlingRoot));
            Assert.False(releaseObserver.IsSet);
            if (!throws)
                Assert.False(collection.IsCompleted);
        }
        finally
        {
            releaseObserver.Set();
            try
            {
                if (sweep is not null)
                    await sweep.WaitAsync(TimeSpan.FromSeconds(3));
            }
            finally
            {
                if (collection is not null)
                    await collection.WaitAsync(TimeSpan.FromSeconds(3));
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReaperCounter_PreservesIdentityAndExactFiniteSeries(bool integrity)
    {
        _ = AgentDiagnostics.Meter;
        Instrument? published = null;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, _) =>
            {
                if (instrument.Meter.Name == AgentDiagnostics.SourceName && instrument.Name == ReaperMetricName(integrity))
                    published = instrument;
            }
        };
        listener.Start();
        var counter = Assert.IsType<ObservableCounter<long>>(published);
        Assert.Same(AgentDiagnostics.Meter, counter.Meter);
        Assert.Equal("CodingAgent", counter.Meter.Name);
        Assert.Equal("1.0.0", counter.Meter.Version);
        Assert.Equal(integrity ? "{record}" : "{outcome}", counter.Unit);
        Assert.Equal(integrity ? 3 : 39, CollectReaperTotals(integrity).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReaperCounter_ConcurrentRecordingAndCollectionPreserveAllSeries(bool integrity)
    {
        var expected = CollectReaperTotals(integrity);
        var dimensions = ReaperDimensions(integrity);
        const int iterations = 1560;
        var writers = Task.Run(() => Parallel.For(0, iterations, index =>
            Assert.True(RecordReaperTotal(integrity, dimensions[index % dimensions.Length]))));
        for (var sample = 0; sample < 12; sample++)
        {
            var snapshot = CollectReaperTotals(integrity);
            foreach (var (outcome, value) in snapshot)
                Assert.True(value >= expected[outcome]);
        }
        await writers.WaitAsync(TimeSpan.FromSeconds(5));
        for (var index = 0; index < iterations; index++)
            expected[dimensions[index % dimensions.Length]]++;
        AssertReaperTotalsEqual(expected, CollectReaperTotals(integrity));
        AssertReaperTotalsEqual(expected, CollectReaperTotals(integrity));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReaperCounter_AllOutcomesRecordedWithoutListenerSurviveReconnect(bool integrity)
    {
        var expected = CollectReaperTotals(integrity);
        foreach (var outcome in ReaperDimensions(integrity))
        {
            Assert.True(RecordReaperTotal(integrity, outcome));
            expected[outcome]++;
            AssertReaperTotalsEqual(expected, CollectReaperTotals(integrity));
        }
        AssertReaperTotalsEqual(expected, CollectReaperTotals(integrity));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReaperCounter_EveryRecorderRemainsIndependentOfHostileCollection(bool integrity, bool throws)
    {
        var expected = CollectReaperTotals(integrity);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, current) =>
            {
                if (instrument.Meter.Name == AgentDiagnostics.SourceName && instrument.Name == ReaperMetricName(integrity))
                    current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            entered.TrySetResult();
            if (throws)
                throw new InvalidOperationException("synthetic cumulative reaper observer failure");
            release.Wait();
        });
        listener.Start();
        var collect = Task.Factory.StartNew(() => Record.Exception(listener.RecordObservableInstruments),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task? record = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            record = Task.Factory.StartNew(() =>
            {
                foreach (var outcome in ReaperDimensions(integrity))
                    Assert.True(RecordReaperTotal(integrity, outcome));
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await record.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(release.IsSet);
            if (!throws)
                Assert.False(collect.IsCompleted);
        }
        finally
        {
            release.Set();
            if (record is not null)
                await record.WaitAsync(TimeSpan.FromSeconds(3));
            var exception = await collect.WaitAsync(TimeSpan.FromSeconds(3));
            if (throws)
                Assert.Contains("synthetic cumulative reaper observer failure", Assert.IsAssignableFrom<Exception>(exception).ToString(), StringComparison.Ordinal);
            else
                Assert.Null(exception);
        }
        listener.Dispose();
        foreach (var outcome in ReaperDimensions(integrity))
            expected[outcome]++;
        AssertReaperTotalsEqual(expected, CollectReaperTotals(integrity));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, "")]
    [InlineData(false, " deleted ")]
    [InlineData(false, "dynamic-workspace")]
    [InlineData(true, null)]
    [InlineData(true, "")]
    [InlineData(true, " legacy-read ")]
    [InlineData(true, "dynamic-workspace")]
    public void ReaperCounter_UnknownOutcomeCannotAlterAnySeries(bool integrity, string? outcome)
    {
        var reaper = CollectReaperTotals(false);
        var custody = CollectReaperTotals(true);
        Assert.False(RecordReaperTotal(integrity, outcome!));
        AssertReaperTotalsEqual(reaper, CollectReaperTotals(false));
        AssertReaperTotalsEqual(custody, CollectReaperTotals(true));
    }

    private static string ReaperMetricName(bool integrity) => integrity
        ? AgentDiagnostics.DeveloperSessionCleanupCustodyIntegrityMetricName
        : AgentDiagnostics.DeveloperSessionCleanupReaperMetricName;

    private static bool RecordReaperTotal(bool integrity, string outcome) => integrity
        ? AgentDiagnostics.TryRecordDeveloperSessionCleanupCustodyIntegrity(outcome)
        : AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome(outcome);

    private static Dictionary<string, long> CollectReaperTotals(bool integrity)
    {
        _ = AgentDiagnostics.Meter;
        var totals = new Dictionary<string, long>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, current) =>
            {
                if (instrument.Meter.Name == AgentDiagnostics.SourceName && instrument.Name == ReaperMetricName(integrity))
                    current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            Assert.Equal(1, tags.Length);
            Assert.Equal("outcome", tags[0].Key);
            var outcome = Assert.IsType<string>(tags[0].Value);
            Assert.Contains(outcome, ReaperDimensions(integrity));
            Assert.True(value >= 0);
            Assert.True(totals.TryAdd(outcome, value));
        });
        listener.Start();
        listener.RecordObservableInstruments();
        Assert.Equal(integrity ? 3 : 39, totals.Count);
        return totals;
    }

    private static void AssertReaperTotalsEqual(IReadOnlyDictionary<string, long> expected, IReadOnlyDictionary<string, long> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        foreach (var (outcome, value) in expected)
            Assert.Equal(value, actual[outcome]);
    }

    private static string[] ReaperDimensions(bool integrity) => integrity
        ? ["legacy-read", "checksum-invalid", "unsupported-schema"]
        :
        [
            "claim-lost",
            "deleted",
            "exhausted",
            "retry",
            "invalid",
            "invalid-quarantine",
            "quarantine-disappeared",
            "reconciled",
            "quarantine-reconcile-failed",
            "stale-recovery-metadata-failed",
            "stale-prepared-delete-failed",
            "stale-claim-race",
            "stale-claim-transition-failed",
            "claim-race",
            "claim-move-failed",
            "settlement-conflict",
            "settlement-prepare-failed",
            "settlement-publish-failed",
            "settlement-destination-read-failed",
            "settlement-move-failed",
            "settlement-timestamp-refresh-failed",
            "settlement-claim-lost",
            "pending-record-read-race",
            "pending-record-read-failed",
            "stale-claim-read-race",
            "stale-claim-read-failed",
            "stale-destination-read-race",
            "stale-destination-read-failed",
            "pending-scan-enumeration-failed",
            "administrative-scan-enumeration-failed",
            "administrative-scan-cursor-read-failed",
            "administrative-scan-cursor-write-failed",
            "scan-cursor-read-failed",
            "scan-cursor-write-failed",
            "corrupt-move-failed",
            "corrupt",
            "corrupt-claim",
            "reaper-lease-unavailable",
            "sweep-error"
        ];

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private static MeterListener CreateHostileMetricListener(string metricName, Action observed)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, current) =>
            {
                if (instrument.Meter.Name == AgentDiagnostics.SourceName && instrument.Name == metricName)
                    current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            observed();
            throw new InvalidOperationException("simulated hostile developer-session cleanup metric listener");
        });
        listener.Start();
        return listener;
    }

    private DeveloperSessionWorkspaceCleanup CreateSut(
        DeveloperSessionCleanupOptions? options = null,
        Func<string, CancellationToken, Task>? deleteTree = null,
        Action<string, string>? moveDirectory = null,
        TimeSpan? processingClaimHeartbeatInterval = null,
        Action<string, string>? moveCorruptRecord = null,
        Action<string, string>? movePendingRecord = null,
        Action<string, string>? moveClaimToSettlement = null,
        Action<string, string>? moveStaleClaim = null,
        Action<string>? deleteStaleArtifact = null,
        Action<string>? beforeReadRecord = null,
        Action<string>? beforeRegisterRecord = null,
        Action<string>? beforeWritePreparedRecord = null,
        Action<string, string>? publishPreparedRecord = null,
        Func<string, DateTime>? getLastWriteTimeUtc = null,
        Action<string, DateTime>? setLastWriteTimeUtc = null,
        Func<string, string, SearchOption, IEnumerable<string>>? enumerateScanFiles = null,
        Func<string, string, SearchOption, IEnumerable<string>>? enumerateScanDirectories = null) =>
        new(
            new AgentOptions { WorkspaceRoot = ManagedRoot },
            options ?? Options(),
            NullLogger<DeveloperSessionWorkspaceCleanup>.Instance,
            deleteTree ?? DeleteTreeAsync,
            moveDirectory ?? Directory.Move,
            time,
            processingClaimHeartbeatInterval,
            moveCorruptRecord,
            movePendingRecord,
            moveClaimToSettlement,
            moveStaleClaim,
            deleteStaleArtifact,
            beforeReadRecord,
            beforeRegisterRecord,
            beforeWritePreparedRecord,
            publishPreparedRecord,
            getLastWriteTimeUtc,
            setLastWriteTimeUtc,
            enumerateScanFiles,
            enumerateScanDirectories);

    private string CreateSession()
    {
        var session = Path.Combine(SessionsRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(session);
        return session;
    }

    private async Task<(string RecordPath, string WorkspacePath)> CreateChecksummedCustodyAsync(Guid orphanId)
    {
        var session = Path.Combine(SessionsRoot, orphanId.ToString("N"));
        Directory.CreateDirectory(session);
        var sut = CreateSut(deleteTree: (_, _) => throw new IOException("locked"));
        await sut.CleanupAsync(session, CancellationToken.None);
        return (
            Path.Combine(PendingRoot, orphanId.ToString("N") + ".json"),
            Path.Combine(QuarantineRoot, orphanId.ToString("N")));
    }

    private static async Task MutateRecordAsync(string path, Action<JsonObject> mutation)
    {
        var record = JsonNode.Parse(await File.ReadAllTextAsync(path))?.AsObject()
                     ?? throw new InvalidOperationException("Cleanup custody test record was empty.");
        mutation(record);
        await File.WriteAllTextAsync(path, record.ToJsonString());
    }

    private Task WriteRecordAsync(string relativePath)
    {
        var orphanId = Guid.NewGuid();
        return WriteRecordAsync(
            Path.Combine(PendingRoot, orphanId.ToString("N") + ".json"),
            orphanId,
            relativePath);
    }

    private async Task WriteRecordAsync(
        string destinationPath,
        Guid payloadOrphanId,
        string relativePath,
        DateTimeOffset? nextAttemptAt = null,
        int immediateAttemptCount = 1,
        int reaperAttemptCount = 0,
        DateTimeOffset? createdAt = null,
        DateTimeOffset? updatedAt = null,
        DateTimeOffset? lastAttemptAt = null,
        string? claimOwner = null,
        DateTimeOffset? claimedAt = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        var effectiveCreatedAt = createdAt ?? time.GetUtcNow();
        var effectiveUpdatedAt = updatedAt ?? time.GetUtcNow();
        var payload = new
        {
            schemaVersion = 1,
            orphanId = payloadOrphanId,
            relativePath,
            createdAt = effectiveCreatedAt,
            updatedAt = effectiveUpdatedAt,
            nextAttemptAt = nextAttemptAt ?? time.GetUtcNow(),
            immediateAttemptCount,
            reaperAttemptCount,
            lastFailureCode = "test",
            lastAttemptAt,
            claimOwner,
            claimedAt
        };
        await File.WriteAllTextAsync(destinationPath, JsonSerializer.Serialize(payload));
    }

    private static DeveloperSessionCleanupOptions Options(
        int maxReaperAttempts = 3,
        int maxOrphanAgeHours = 24,
        int retryMaxDelaySeconds = 2) => new()
        {
            Enabled = true,
            ImmediateDeleteAttempts = 1,
            ImmediateRetryDelayMilliseconds = 0,
            ReaperPollIntervalSeconds = 30,
            ReaperBatchSize = 32,
            MaxReaperAttempts = maxReaperAttempts,
            MaxOrphanAgeHours = maxOrphanAgeHours,
            RetryBaseDelaySeconds = 1,
            RetryMaxDelaySeconds = retryMaxDelaySeconds,
            ProcessingClaimTimeoutSeconds = 10,
            HealthMaxPendingRecords = 100
        };

    private static IEnumerable<string> YieldThenThrowUnauthorized(string entry, string message)
    {
        yield return entry;
        throw new UnauthorizedAccessException(message);
    }

    private static Task DeleteTreeAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        return Task.CompletedTask;
    }

    private string ManagedRoot => Path.Combine(root, "managed");
    private string SessionsRoot => Path.Combine(ManagedRoot, "developer-sessions");
    private string QuarantineRoot => Path.Combine(ManagedRoot, "developer-session-quarantine");
    private string CleanupRoot => Path.Combine(ManagedRoot, "developer-session-cleanup");
    private string PendingRoot => Path.Combine(CleanupRoot, "pending");
    private string ProcessingRoot => Path.Combine(CleanupRoot, "processing");
    private string SettlingRoot => Path.Combine(CleanupRoot, "settling");
    private string ExhaustedRoot => Path.Combine(CleanupRoot, "exhausted");

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset current = utcNow;

        public override DateTimeOffset GetUtcNow() => current;

        public void Advance(TimeSpan duration) => current += duration;
    }
}


