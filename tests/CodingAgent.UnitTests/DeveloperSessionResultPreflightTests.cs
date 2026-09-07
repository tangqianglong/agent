using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.DeveloperSessionResultPreflight;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.UnitTests;

public sealed class DeveloperSessionResultPreflightTests
{
    private static readonly DateTimeOffset GeneratedAt =
        new(2026, 8, 18, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Scanner_CleanMixedRowsCountsSchemasAndCompletedResults()
    {
        var current = DeveloperSessionCompletionArtifactProtocol.Create(CreatePatch("old\r\n", "new\r\n"));
        var legacy = CreateLegacyArtifact();
        var currentId = Guid.NewGuid();
        var legacyId = Guid.NewGuid();
        var preparedId = Guid.NewGuid();
        var currentGeneration = Guid.NewGuid();
        var legacyGeneration = Guid.NewGuid();
        var preparedGeneration = Guid.NewGuid();
        var source = new FakeRecordSource(
        [
            Completed(currentId, currentGeneration, current),
            Completed(legacyId, legacyGeneration, legacy),
            CheckpointOnly(
                preparedId,
                preparedGeneration,
                DeveloperSessionCheckpointState.Prepared)
        ]);

        var report = await DeveloperSessionResultPreflightScanner.ScanAsync(
            source,
            new FixedTimeProvider(GeneratedAt));

        Assert.True(report.ScanCompleted);
        Assert.Null(report.ScanFailureCode);
        Assert.Equal(
            DeveloperSessionResultPreflightReportProtocol.CurrentSchemaVersion,
            report.SchemaVersion);
        Assert.Equal(GeneratedAt, report.GeneratedAtUtc);
        Assert.Equal(3, report.RecordsScanned);
        Assert.Equal(3, report.CheckpointsScanned);
        Assert.Equal(2, report.CompletionResultsScanned);
        Assert.Equal(2, report.CompletedCheckpoints);
        Assert.Equal(2, report.CompatibleCompletedResults);
        Assert.Empty(report.Issues);
        Assert.Collection(
            report.SchemaDistribution,
            schema =>
            {
                Assert.Equal((short)1, schema.SchemaVersion);
                Assert.Equal(1, schema.Count);
            },
            schema =>
            {
                Assert.Equal((short)2, schema.SchemaVersion);
                Assert.Equal(1, schema.Count);
            });
    }

    [Fact]
    public async Task Scanner_AggregatesCouplingEnvelopeAndArtifactBlockers()
    {
        var valid = DeveloperSessionCompletionArtifactProtocol.Create(CreatePatch());
        var generation = Guid.NewGuid();
        var missingResultId = Guid.NewGuid();
        var unexpectedId = Guid.NewGuid();
        var unsupportedId = Guid.NewGuid();
        var corruptId = Guid.NewGuid();
        var mismatchId = Guid.NewGuid();
        var orphanId = Guid.NewGuid();
        var unsupported = valid with { SchemaVersion = 99 };
        var corrupt = valid with { PatchHash = new string('0', 64) };

        var report = await DeveloperSessionResultPreflightScanner.ScanAsync(
            new FakeRecordSource(
            [
                CheckpointOnly(
                    missingResultId,
                    generation,
                    DeveloperSessionCheckpointState.Completed),
                WithResult(
                    unexpectedId,
                    generation,
                    DeveloperSessionCheckpointState.Materialized,
                    unexpectedId,
                    generation,
                    valid),
                Completed(unsupportedId, generation, unsupported),
                Completed(corruptId, generation, corrupt),
                WithResult(
                    mismatchId,
                    generation,
                    DeveloperSessionCheckpointState.Completed,
                    mismatchId,
                    Guid.NewGuid(),
                    valid),
                new DeveloperSessionResultRecord
                {
                    ResultSessionId = orphanId,
                    ResultSessionGeneration = generation,
                    SchemaVersion = valid.SchemaVersion,
                    PatchPayloadByteLength = PayloadByteLength(valid.PatchPayload),
                    PatchPayload = valid.PatchPayload,
                    PatchHash = valid.PatchHash
                },
                new DeveloperSessionResultRecord
                {
                    CheckpointSessionId = Guid.Empty,
                    CheckpointSessionGeneration = Guid.Empty,
                    CheckpointState = 250,
                    ResultSessionId = Guid.Empty,
                    ResultSessionGeneration = Guid.Empty
                }
            ]),
            new FixedTimeProvider(GeneratedAt));

        Assert.True(report.ScanCompleted);
        Assert.Equal(7, report.RecordsScanned);
        Assert.Equal(6, report.CheckpointsScanned);
        Assert.Equal(6, report.CompletionResultsScanned);
        Assert.Equal(4, report.CompletedCheckpoints);
        Assert.Equal(0, report.CompatibleCompletedResults);
        AssertIssue(report, DeveloperSessionResultPreflightIssueCode.MissingCompletionResult, 1);
        AssertIssue(report, DeveloperSessionResultPreflightIssueCode.UnexpectedCompletionResult, 1);
        AssertIssue(report, DeveloperSessionResultPreflightIssueCode.UnsupportedArtifactSchema, 1);
        AssertIssue(report, DeveloperSessionResultPreflightIssueCode.InvalidCompletionArtifact, 1);
        AssertIssue(report, DeveloperSessionResultPreflightIssueCode.SessionGenerationMismatch, 1);
        AssertIssue(report, DeveloperSessionResultPreflightIssueCode.MissingCheckpoint, 1);
        AssertIssue(report, DeveloperSessionResultPreflightIssueCode.InvalidCheckpointIdentity, 1);
        AssertIssue(report, DeveloperSessionResultPreflightIssueCode.InvalidCheckpointState, 1);
        AssertIssue(report, DeveloperSessionResultPreflightIssueCode.InvalidResultEnvelope, 1);
    }

    [Fact]
    public async Task Scanner_OversizedPayloadIsBlockedWithoutLoadingSourceText()
    {
        var sessionId = Guid.NewGuid();
        var generation = Guid.NewGuid();
        var report = await DeveloperSessionResultPreflightScanner.ScanAsync(
            new FakeRecordSource(
            [
                new DeveloperSessionResultRecord
                {
                    CheckpointSessionId = sessionId,
                    CheckpointSessionGeneration = generation,
                    CheckpointState = (byte)DeveloperSessionCheckpointState.Completed,
                    ResultSessionId = sessionId,
                    ResultSessionGeneration = generation,
                    SchemaVersion = DeveloperSessionCompletionArtifactProtocol.CurrentSchemaVersion,
                    PatchPayloadByteLength =
                        DeveloperSessionResultPreflightLimits.MaximumPatchPayloadBytes + sizeof(char),
                    PatchPayload = null,
                    PatchHash = new string('0', 64)
                }
            ]),
            new FixedTimeProvider(GeneratedAt));

        Assert.True(report.ScanCompleted);
        Assert.Equal(0, report.CompatibleCompletedResults);
        AssertIssue(report, DeveloperSessionResultPreflightIssueCode.OversizedResultPayload, 1);
        Assert.DoesNotContain(
            report.Issues,
            issue => issue.Code == DeveloperSessionResultPreflightIssueCode.InvalidResultEnvelope);
    }

    [Fact]
    public async Task Scanner_PartialReadFailureIsIncompleteAndNeverAuthorizesPartialCounts()
    {
        var artifact = DeveloperSessionCompletionArtifactProtocol.Create(CreatePatch());
        var sessionId = Guid.NewGuid();
        var generation = Guid.NewGuid();
        var source = new FakeRecordSource(
            [Completed(sessionId, generation, artifact)],
            new DeveloperSessionResultScanException(
                DeveloperSessionResultScanFailureCode.QueryFailed,
                new InvalidOperationException("Server=private;Password=secret")));

        var report = await DeveloperSessionResultPreflightScanner.ScanAsync(
            source,
            new FixedTimeProvider(GeneratedAt));

        Assert.False(report.ScanCompleted);
        Assert.Equal("QueryFailed", report.ScanFailureCode);
        Assert.Equal(1, report.RecordsScanned);
        Assert.Equal(1, report.CompatibleCompletedResults);
        Assert.Empty(report.Issues);
    }

    [Fact]
    public async Task Command_BlockedReportDoesNotEmitPayloadPathOrSessionIdentity()
    {
        var valid = DeveloperSessionCompletionArtifactProtocol.Create(CreatePatch());
        var secretPath = "src/../../private-key.cs";
        var secretContent = "TOP-SECRET-PAYLOAD";
        var forgedPayload = valid.PatchPayload
            .Replace("src/example.cs", secretPath, StringComparison.Ordinal)
            .Replace("\"newContent\":\"new\"", $"\"newContent\":\"{secretContent}\"", StringComparison.Ordinal);
        var forged = valid with
        {
            PatchPayload = forgedPayload,
            PatchHash = DeveloperSessionCompletionArtifactProtocol.ComputeSha256(forgedPayload)
        };
        var sessionId = Guid.NewGuid();
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await DeveloperSessionResultPreflightCommand.RunAsync(
            [],
            output,
            error,
            CancellationToken.None,
            _ => new FakeRecordSource([Completed(sessionId, Guid.NewGuid(), forged)]),
            new FixedTimeProvider(GeneratedAt));

        Assert.Equal(DeveloperSessionResultPreflightCommand.IncompatibleExitCode, exitCode);
        Assert.Contains("InvalidCompletionArtifact: 1", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretPath, output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretContent, output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(sessionId.ToString(), output.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task Command_IncompleteJsonReportUsesSafeFailureCategoryOnly()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await DeveloperSessionResultPreflightCommand.RunAsync(
            ["--json"],
            output,
            error,
            CancellationToken.None,
            _ => new FakeRecordSource(
                [],
                new DeveloperSessionResultScanException(
                    DeveloperSessionResultScanFailureCode.ConnectionFailed,
                    new InvalidOperationException("Server=private;Password=secret"))),
            new FixedTimeProvider(GeneratedAt));

        Assert.Equal(DeveloperSessionResultPreflightCommand.ScanIncompleteExitCode, exitCode);
        Assert.Contains(
            $"\"schemaVersion\": \"{DeveloperSessionResultPreflightReportProtocol.CurrentSchemaVersion}\"",
            output.ToString(),
            StringComparison.Ordinal);
        Assert.Contains("\"scanCompleted\": false", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"scanFailureCode\": \"ConnectionFailed\"", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Server=private", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Password=secret", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Theory]
    [InlineData("--connection-string")]
    [InlineData("--connection-string-env")]
    [InlineData("--connection-string-env", "NOT-VALID-NAME")]
    [InlineData("--timeout-seconds", "0")]
    [InlineData("--timeout-seconds", "7201")]
    public async Task Command_RejectsUnsafeOrInvalidArguments(params string[] args)
    {
        var factoryCalled = false;
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await DeveloperSessionResultPreflightCommand.RunAsync(
            args,
            output,
            error,
            CancellationToken.None,
            _ =>
            {
                factoryCalled = true;
                return new FakeRecordSource([]);
            });

        Assert.Equal(DeveloperSessionResultPreflightCommand.UsageErrorExitCode, exitCode);
        Assert.False(factoryCalled);
        Assert.Contains("Usage:", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void SqlQuery_IsSingleSelectFullOuterJoinWithBoundedPayloadAndNoMutationTokens()
    {
        var query = SqlServerDeveloperSessionResultRecordSource.Query;
        var normalized = System.Text.RegularExpressions.Regex.Replace(query, @"\s+", " ").Trim();

        Assert.StartsWith("SELECT ", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Single(
            System.Text.RegularExpressions.Regex.Matches(
                query,
                @"(?i)\bSELECT\b",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant));
        Assert.Contains(
            "FULL OUTER JOIN agent.AgentDeveloperSessionResults AS result_row",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "DATALENGTH(result_row.PatchPayload)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            $"DATALENGTH(result_row.PatchPayload) <= {DeveloperSessionResultPreflightLimits.MaximumPatchPayloadBytes}",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "ORDER BY COALESCE(checkpoint_row.SessionId, result_row.SessionId)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(
            @"(?i)\b(?:INSERT|UPDATE|DELETE|MERGE|EXEC(?:UTE)?|CREATE|ALTER|DROP|TRUNCATE)\b",
            query);
    }

    [Fact]
    public void SqlConnectionString_OverridesMutableReadSafetySettings()
    {
        var result = SqlServerDeveloperSessionResultRecordSource.BuildReadOnlyConnectionString(
            "Server=localhost;Database=agent;User Id=reader;Password=test-only;" +
            "Application Intent=ReadWrite;Pooling=true;Connect Retry Count=3;Application Name=legacy");
        var builder = new SqlConnectionStringBuilder(result);

        Assert.Equal(ApplicationIntent.ReadOnly, builder.ApplicationIntent);
        Assert.False(builder.Pooling);
        Assert.Equal(0, builder.ConnectRetryCount);
        Assert.Equal("CodingAgent.DeveloperSessionResultPreflight", builder.ApplicationName);
        Assert.Equal("reader", builder.UserID);
    }

    private static void AssertIssue(
        DeveloperSessionResultPreflightReport report,
        DeveloperSessionResultPreflightIssueCode code,
        long count)
    {
        var issue = Assert.Single(report.Issues, item => item.Code == code);
        Assert.Equal(count, issue.Count);
    }

    private static DeveloperSessionResultRecord Completed(
        Guid sessionId,
        Guid generation,
        DeveloperSessionCompletionArtifact artifact) =>
        WithResult(
            sessionId,
            generation,
            DeveloperSessionCheckpointState.Completed,
            sessionId,
            generation,
            artifact);

    private static DeveloperSessionResultRecord CheckpointOnly(
        Guid sessionId,
        Guid generation,
        DeveloperSessionCheckpointState state) => new()
        {
            CheckpointSessionId = sessionId,
            CheckpointSessionGeneration = generation,
            CheckpointState = (byte)state
        };

    private static DeveloperSessionResultRecord WithResult(
        Guid checkpointSessionId,
        Guid checkpointGeneration,
        DeveloperSessionCheckpointState state,
        Guid resultSessionId,
        Guid resultGeneration,
        DeveloperSessionCompletionArtifact artifact) => new()
        {
            CheckpointSessionId = checkpointSessionId,
            CheckpointSessionGeneration = checkpointGeneration,
            CheckpointState = (byte)state,
            ResultSessionId = resultSessionId,
            ResultSessionGeneration = resultGeneration,
            SchemaVersion = artifact.SchemaVersion,
            PatchPayloadByteLength = PayloadByteLength(artifact.PatchPayload),
            PatchPayload = artifact.PatchPayload,
            PatchHash = artifact.PatchHash
        };

    private static DeveloperSessionCompletionArtifact CreateLegacyArtifact()
    {
        var payload = CanonicalJsonV1.Serialize(CreatePatch("old\n", "new\n"));
        return new DeveloperSessionCompletionArtifact
        {
            SchemaVersion = DeveloperSessionCompletionArtifactProtocol.LegacyNormalizedSchemaVersion,
            PatchPayload = payload,
            PatchHash = DeveloperSessionCompletionArtifactProtocol.ComputeSha256(payload)
        };
    }

    private static CodePatch CreatePatch(string original = "old", string updated = "new") => new()
    {
        WorkItemId = "work-item",
        AuthorRole = "developer",
        Summary = "persisted patch",
        Changes =
        [
            new FilePatch
            {
                FilePath = "src/example.cs",
                Operation = PatchOperation.Update,
                OriginalContentHash = Hash(original),
                OriginalContent = original,
                NewContent = updated,
                UnifiedDiff = "@@ -1 +1 @@",
                Reason = "test"
            }
        ],
        SuggestedCommands = ["dotnet test"]
    };

    private static long PayloadByteLength(string payload) => payload.Length * sizeof(char);

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class FakeRecordSource(
        IReadOnlyList<DeveloperSessionResultRecord> records,
        DeveloperSessionResultScanException? failure = null)
        : IDeveloperSessionResultRecordSource
    {
        public async IAsyncEnumerable<DeveloperSessionResultRecord> ReadAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return record;
            }

            if (failure is not null)
                throw failure;
        }
    }
}

