using System.Text;
using System.Text.Json;
using CodingAgent.LlmTokenLedgerAudit;

namespace CodingAgent.UnitTests;

public sealed class LlmTokenLedgerAuditTests
{
    private const string HandlerVersion = "semantic-kernel-json/v10";
    private const string InputHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string AlternateInputHash = "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff";
    private const string RequestHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string ApprovalEvidenceSha256 = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
    private const string ChangeTicketSha256 = "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd";
    private const string ActorSha256 = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";

    [Fact]
    public void Scan_ConsistentSettledLedger_PassesQuiescentReconciliation()
    {
        var snapshot = CreateSettledSnapshot();

        var report = LlmTokenLedgerAuditScanner.Scan(snapshot, LlmTokenLedgerAuditMode.Quiescent);

        Assert.True(report.Passed);
        Assert.Empty(report.Issues);
        Assert.True(report.IdentityPolicy.SelectOnly);
        Assert.Equal(1, report.Rows.RunAttempts);
        Assert.Equal(1, report.Rows.Operations);
        Assert.Equal(1, report.Rows.Dispatches);
        Assert.Equal(1, report.Rows.SettledDispatches);
        Assert.Equal(new LlmTokenTriple(7, 3, 10), report.Totals.ConsumedOnRunAttempts);
        Assert.Equal(report.Totals.ConsumedOnRunAttempts, report.Totals.SettledDispatchUsage);
        Assert.Equal(64, report.DatasetSha256.Length);
        Assert.Equal(64, report.DatabaseIdentitySha256.Length);
    }

    [Fact]
    public void Scan_OnlineHeldReservation_ReportsExposureWithoutInventingAnIntegrityFailure()
    {
        var snapshot = CreateHeldSnapshot();

        var report = LlmTokenLedgerAuditScanner.Scan(snapshot, LlmTokenLedgerAuditMode.Online);

        Assert.True(report.Passed);
        Assert.Empty(report.Issues);
        Assert.Equal(1, report.Rows.HeldDispatches);
        Assert.Equal(1, report.Rows.RunningRunAttempts);
        Assert.Equal(1, report.Exposure.UnresolvedHeldDispatches);
        Assert.Equal(1, report.Exposure.ExpiredRunningAttemptHeldDispatches);
        Assert.Equal(new LlmTokenTriple(8, 4, 12), report.Exposure.UnresolvedHeldReservations);
    }

    [Fact]
    public void Scan_QuiescentHeldReservation_FailsClosed()
    {
        var snapshot = CreateHeldSnapshot();

        var report = LlmTokenLedgerAuditScanner.Scan(snapshot, LlmTokenLedgerAuditMode.Quiescent);

        Assert.False(report.Passed);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.QuiescentRunningAttempt && issue.Count == 1);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.QuiescentHeldReservation && issue.Count == 1);
    }

    [Fact]
    public void Scan_DriftedRunCounters_ReportsEachAuthoritativeAggregateMismatch()
    {
        var original = CreateSettledSnapshot();
        var run = original.RunAttempts.Single() with
        {
            AuthorizedLlmDispatches = 0,
            ConsumedLlmInputTokens = 0,
            ConsumedLlmOutputTokens = 0,
            ConsumedLlmTotalTokens = 0
        };
        var snapshot = original with { RunAttempts = [run] };

        var report = LlmTokenLedgerAuditScanner.Scan(snapshot, LlmTokenLedgerAuditMode.Online);

        Assert.False(report.Passed);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.RunAuthorizedDispatchesMismatchOperationAggregate);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.RunAuthorizedDispatchesMismatchDispatchRows);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.RunConsumedTokensMismatch);
    }

    [Fact]
    public void Scan_VersionOneRunWithLegacyDispatch_FailsClosedAndCountsLegacyExposure()
    {
        var original = CreateSettledSnapshot();
        var dispatch = original.Dispatches.Single() with
        {
            LlmTokenAccountingVersion = 0,
            TokenAccountingState = null,
            ReservedInputTokens = null,
            ReservedOutputTokens = null,
            ReservedTotalTokens = null,
            InputTokens = null,
            OutputTokens = null,
            TotalTokens = null,
            TokenUsageSettledAt = null
        };
        var run = original.RunAttempts.Single() with
        {
            ConsumedLlmInputTokens = 0,
            ConsumedLlmOutputTokens = 0,
            ConsumedLlmTotalTokens = 0
        };
        var snapshot = original with { RunAttempts = [run], Dispatches = [dispatch] };

        var report = LlmTokenLedgerAuditScanner.Scan(snapshot, LlmTokenLedgerAuditMode.Online);

        Assert.False(report.Passed);
        Assert.Equal(1, report.Exposure.LegacyDispatches);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.DispatchAccountingVersionMismatch);
    }

    [Fact]
    public void Scan_PrivilegedSqlIdentity_IsAnExplicitBlocker()
    {
        var original = CreateSettledSnapshot();
        var snapshot = original with
        {
            Permissions = new LlmTokenLedgerPermissionSnapshot(
                ["object:agent.AgentRunAttempts:UPDATE"])
        };

        var report = LlmTokenLedgerAuditScanner.Scan(snapshot, LlmTokenLedgerAuditMode.Online);

        Assert.False(report.Passed);
        Assert.False(report.IdentityPolicy.SelectOnly);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.IdentityHasMutationPermissions);
    }


    [Fact]
    public void ProtocolVersions_AreVersionTwoWithoutChangingTheExistingNamespace()
    {
        Assert.Equal("coding-agent-llm-token-ledger-audit/v2", LlmTokenLedgerAuditProtocol.CurrentSchemaVersion);
        Assert.Equal("coding-agent-llm-token-ledger-dataset/v2", LlmTokenLedgerAuditProtocol.DatasetSchemaVersion);
        Assert.Equal(HandlerVersion, LlmTokenLedgerAuditProtocol.RecoveryHandlerVersion);
    }

    [Fact]
    public void SqlSource_PermissionIdentityUsesExplicitBinaryCollationBeforeDistinctAndOrdering()
    {
        Assert.StartsWith(
            "SELECT DISTINCT PermissionIdentity COLLATE Latin1_General_100_BIN2 AS PermissionIdentity\nFROM",
            SqlServerLlmTokenLedgerSource.PermissionSql,
            StringComparison.Ordinal);
        Assert.EndsWith(
            ") AS effective_permissions\nORDER BY PermissionIdentity;",
            SqlServerLlmTokenLedgerSource.PermissionSql,
            StringComparison.Ordinal);
        Assert.Equal(
            1,
            SqlServerLlmTokenLedgerSource.PermissionSql.Split(" COLLATE ", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("DATABASE_DEFAULT", SqlServerLlmTokenLedgerSource.PermissionSql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SqlSource_PermissionScanIncludesRecoveryTableMutationSurface()
    {
        Assert.Contains(
            "N'object:agent.AgentLlmTokenReservationRecoveries:' + permission_name",
            SqlServerLlmTokenLedgerSource.PermissionSql,
            StringComparison.Ordinal);
        Assert.Contains(
            "sys.fn_my_permissions(N'agent.AgentLlmTokenReservationRecoveries', N'OBJECT')",
            SqlServerLlmTokenLedgerSource.PermissionSql,
            StringComparison.Ordinal);
        foreach (var permission in new[] { "ALTER", "CONTROL", "DELETE", "INSERT", "TAKE OWNERSHIP", "UPDATE" })
            Assert.Contains($"N'{permission}'", SqlServerLlmTokenLedgerSource.PermissionSql, StringComparison.Ordinal);
        Assert.Contains("sys.database_principals AS target_principal", SqlServerLlmTokenLedgerSource.PermissionSql, StringComparison.Ordinal);
        Assert.Contains("N'USER'", SqlServerLlmTokenLedgerSource.PermissionSql, StringComparison.Ordinal);
        Assert.Contains("user_permission.permission_name = N'IMPERSONATE'", SqlServerLlmTokenLedgerSource.PermissionSql, StringComparison.Ordinal);
        Assert.DoesNotContain("IMPERSONATE ANY USER", SqlServerLlmTokenLedgerSource.PermissionSql, StringComparison.Ordinal);
        Assert.DoesNotContain("N'SERVER'", SqlServerLlmTokenLedgerSource.PermissionSql, StringComparison.Ordinal);
        Assert.Contains(
            "sys.fn_my_permissions(NULL, N'SERVER')",
            SqlServerLlmTokenLedgerSource.ServerPermissionSql,
            StringComparison.Ordinal);
    }

    [Fact]
    public void SqlSource_BroadMetadataVisibilityScansAreVersionAdaptiveAndFailClosed()
    {
        foreach (var permission in new[]
                 {
                     "VIEW DEFINITION",
                     "VIEW SECURITY DEFINITION",
                     "VIEW PERFORMANCE DEFINITION",
                     "VIEW CRYPTOGRAPHICALLY SECURED DEFINITION"
                 })
        {
            Assert.Contains(
                $"N'{permission}'",
                SqlServerLlmTokenLedgerSource.DatabaseMetadataVisibilityPermissionSql,
                StringComparison.Ordinal);
        }
        foreach (var permission in new[]
                 {
                     "VIEW ANY DEFINITION",
                     "VIEW ANY SECURITY DEFINITION",
                     "VIEW ANY PERFORMANCE DEFINITION",
                     "VIEW ANY CRYPTOGRAPHICALLY SECURED DEFINITION"
                 })
        {
            Assert.Contains(
                $"N'{permission}'",
                SqlServerLlmTokenLedgerSource.ServerMetadataVisibilityPermissionSql,
                StringComparison.Ordinal);
        }
        Assert.Contains(
            "sys.fn_my_permissions(NULL, N'DATABASE')",
            SqlServerLlmTokenLedgerSource.DatabaseMetadataVisibilityPermissionSql,
            StringComparison.Ordinal);
        Assert.Contains(
            "sys.fn_my_permissions(NULL, N'SERVER')",
            SqlServerLlmTokenLedgerSource.ServerMetadataVisibilityPermissionSql,
            StringComparison.Ordinal);

        SqlServerLlmTokenLedgerSource.ValidateNoBroadMetadataVisibilityPermissions([]);
        var exception = Assert.Throws<LlmTokenLedgerSourceException>(() =>
            SqlServerLlmTokenLedgerSource.ValidateNoBroadMetadataVisibilityPermissions(
                ["database:VIEW DEFINITION"]));
        Assert.Equal(
            LlmTokenLedgerSourceFailureCode.ExcessiveMetadataVisibilityPermissions,
            exception.FailureCode);
    }

    [Fact]
    public void Scan_ValidReleasedReservation_UsesRecoveryEvidenceWithoutHeldOrReservedExposure()
    {
        var report = LlmTokenLedgerAuditScanner.Scan(
            CreateReleasedSnapshot(),
            LlmTokenLedgerAuditMode.Online);

        Assert.True(report.Passed);
        Assert.Empty(report.Issues);
        Assert.Equal(1, report.Rows.ReleasedDispatches);
        Assert.Equal(1, report.Rows.RecoveryEvidenceRows);
        Assert.Equal(0, report.Rows.HeldDispatches);
        Assert.Equal(0, report.Exposure.UnresolvedHeldDispatches);
        Assert.Equal(LlmTokenTriple.Zero, report.Totals.ReservedOnRunAttempts);
        Assert.Equal(LlmTokenTriple.Zero, report.Totals.HeldDispatchReservations);
        Assert.Equal(LlmTokenTriple.Zero, report.Totals.ConsumedOnRunAttempts);
    }

    [Fact]
    public void Scan_ReleasedReservationWithoutEvidence_FailsClosed()
    {
        var original = CreateReleasedSnapshot();
        var report = LlmTokenLedgerAuditScanner.Scan(
            original with { Recoveries = [] },
            LlmTokenLedgerAuditMode.Online);

        Assert.False(report.Passed);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.ReleasedDispatchMissingRecoveryEvidence);
    }

    [Fact]
    public void Scan_OrphanRecoveryEvidence_ReportsOrphanAndMissingReleasedEvidence()
    {
        var original = CreateReleasedSnapshot();
        var orphan = original.Recoveries.Single() with
        {
            OperationId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc")
        };
        var report = LlmTokenLedgerAuditScanner.Scan(
            original with { Recoveries = [orphan] },
            LlmTokenLedgerAuditMode.Online);

        Assert.False(report.Passed);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.OrphanRecoveryEvidence);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.ReleasedDispatchMissingRecoveryEvidence);
    }

    [Fact]
    public void Scan_ReleasedReservation_AllowsTheSecondExactRequestSideFailurePair()
    {
        var original = CreateReleasedSnapshot();
        const string failureClass = "local_request_body_limit";
        const string errorCode = "request_body_too_large";
        var report = LlmTokenLedgerAuditScanner.Scan(
            original with
            {
                Operations = [original.Operations.Single() with { FailureClass = failureClass, ErrorCode = errorCode }],
                Dispatches = [original.Dispatches.Single() with { FailureClass = failureClass, ErrorCode = errorCode }],
                Recoveries = [original.Recoveries.Single() with { FailureClass = failureClass, ErrorCode = errorCode }]
            },
            LlmTokenLedgerAuditMode.Online);

        Assert.True(report.Passed);
        Assert.Empty(report.Issues);
    }

    [Fact]
    public void Scan_DuplicateRecoveryEvidenceForReleasedDispatch_FailsClosed()
    {
        var original = CreateReleasedSnapshot();
        var recovery = original.Recoveries.Single();
        var report = LlmTokenLedgerAuditScanner.Scan(
            original with
            {
                Recoveries =
                [
                    recovery,
                    recovery with { RecoveryId = Guid.Parse("88888888-8888-8888-8888-888888888888") }
                ]
            },
            LlmTokenLedgerAuditMode.Online);

        Assert.False(report.Passed);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.DuplicateTokenReservationRecoveryDispatch);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.ReleasedDispatchRecoveryMismatch);
    }

    [Fact]
    public void Scan_ReleasedReservationWithUnsupportedFailurePair_FailsClosed()
    {
        var original = CreateReleasedSnapshot();
        const string failureClass = "local_response_buffer_admission";
        const string errorCode = "response_buffer_unavailable";
        var snapshot = original with
        {
            Operations = [original.Operations.Single() with { FailureClass = failureClass, ErrorCode = errorCode }],
            Dispatches = [original.Dispatches.Single() with { FailureClass = failureClass, ErrorCode = errorCode }],
            Recoveries = [original.Recoveries.Single() with { FailureClass = failureClass, ErrorCode = errorCode }]
        };

        var report = LlmTokenLedgerAuditScanner.Scan(snapshot, LlmTokenLedgerAuditMode.Online);

        Assert.False(report.Passed);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.InvalidReleasedDispatchAccounting);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.InvalidRecoveryEvidence);
    }

    [Fact]
    public void Scan_RecoveryReservationArithmeticMismatch_FailsClosed()
    {
        var original = CreateReleasedSnapshot();
        var recovery = original.Recoveries.Single() with { RunReservedTotalTokensAfter = 1 };

        var report = LlmTokenLedgerAuditScanner.Scan(
            original with { Recoveries = [recovery] },
            LlmTokenLedgerAuditMode.Online);

        Assert.False(report.Passed);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.InvalidRecoveryEvidence);
    }

    [Fact]
    public void Scan_RecoveryHashMismatches_FailClosed()
    {
        var original = CreateReleasedSnapshot();
        var recovery = original.Recoveries.Single();
        var inputHashReport = LlmTokenLedgerAuditScanner.Scan(
            original with { Recoveries = [recovery with { OperationInputHash = AlternateInputHash }] },
            LlmTokenLedgerAuditMode.Online);
        var requestHashReport = LlmTokenLedgerAuditScanner.Scan(
            original with { Recoveries = [recovery with { RequestHash = AlternateInputHash }] },
            LlmTokenLedgerAuditMode.Online);

        Assert.False(inputHashReport.Passed);
        Assert.False(requestHashReport.Passed);
        Assert.Contains(
            inputHashReport.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.ReleasedDispatchRecoveryMismatch);
        Assert.Contains(
            requestHashReport.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.ReleasedDispatchRecoveryMismatch);
    }

    [Fact]
    public void Scan_RecoveryRunAndDispatchFenceMismatches_FailClosed()
    {
        var original = CreateReleasedSnapshot();
        var recovery = original.Recoveries.Single();
        var runFenceReport = LlmTokenLedgerAuditScanner.Scan(
            original with
            {
                Recoveries =
                [
                    recovery with
                    {
                        ExpectedRunAttemptFencingToken = recovery.ExpectedRunAttemptFencingToken + 1
                    }
                ]
            },
            LlmTokenLedgerAuditMode.Online);
        var dispatchFenceReport = LlmTokenLedgerAuditScanner.Scan(
            original with
            {
                Recoveries =
                [
                    recovery with
                    {
                        ExpectedDispatchFencingToken = recovery.ExpectedDispatchFencingToken + 1
                    }
                ]
            },
            LlmTokenLedgerAuditMode.Online);

        Assert.False(runFenceReport.Passed);
        Assert.False(dispatchFenceReport.Passed);
        Assert.Contains(
            runFenceReport.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.ReleasedDispatchRecoveryMismatch);
        Assert.Contains(
            dispatchFenceReport.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.ReleasedDispatchRecoveryMismatch);
    }

    [Fact]
    public void Scan_RecoveryOutsideApprovalWindow_FailsClosed()
    {
        var original = CreateReleasedSnapshot();
        var recovery = original.Recoveries.Single();
        var report = LlmTokenLedgerAuditScanner.Scan(
            original with
            {
                Recoveries = [recovery with { AppliedAt = recovery.ApprovalExpiresAt }]
            },
            LlmTokenLedgerAuditMode.Online);

        Assert.False(report.Passed);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.InvalidRecoveryEvidence);
    }

    [Fact]
    public void Scan_QuiescentMode_AllowsValidatedReleasedReservation()
    {
        var report = LlmTokenLedgerAuditScanner.Scan(
            CreateReleasedSnapshot(),
            LlmTokenLedgerAuditMode.Quiescent);

        Assert.True(report.Passed);
        Assert.Empty(report.Issues);
        Assert.Equal(0, report.Rows.RunningRunAttempts);
        Assert.Equal(1, report.Rows.ReleasedDispatches);
    }

    [Fact]
    public void SqlSource_CapabilityReadBindsLoginNamesAndServerSecurityIdentifiers()
    {
        Assert.Contains(
            "ORIGINAL_LOGIN() AS OriginalLogin",
            SqlServerLlmTokenLedgerSource.CapabilitySql,
            StringComparison.Ordinal);
        Assert.Contains(
            "SUSER_SNAME() AS SessionLogin",
            SqlServerLlmTokenLedgerSource.CapabilitySql,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "SUSER_ID()",
            SqlServerLlmTokenLedgerSource.CapabilitySql,
            StringComparison.Ordinal);
        Assert.Contains(
            "sys.dm_exec_sessions AS session_context",
            SqlServerLlmTokenLedgerSource.CapabilitySql,
            StringComparison.Ordinal);
        Assert.Contains(
            "session_context.security_id = session_context.original_security_id",
            SqlServerLlmTokenLedgerSource.CapabilitySql,
            StringComparison.Ordinal);
        Assert.Contains(
            "session_context.session_id = @@SPID",
            SqlServerLlmTokenLedgerSource.CapabilitySql,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "auditor", true)]
    [InlineData("auditor", null, true)]
    [InlineData("", "auditor", true)]
    [InlineData("auditor", " ", true)]
    [InlineData("auditor", "auditor", false)]
    [InlineData("auditor", "auditor", null)]
    public void SqlSource_InitialServerExecutionContextMustBeUnimpersonated(
        string? originalLogin,
        string? sessionLogin,
        bool? serverExecutionContextIsOriginal)
    {
        var capability = new SqlServerLlmTokenLedgerSourceCapability(
            "coding-agent",
            SnapshotIsolationState: 1,
            EngineEdition: 3,
            originalLogin,
            sessionLogin,
            serverExecutionContextIsOriginal);

        var exception = Assert.Throws<LlmTokenLedgerSourceException>(() =>
            SqlServerLlmTokenLedgerSource.ValidateInitialServerExecutionContext(capability));

        Assert.Equal(
            LlmTokenLedgerSourceFailureCode.ImpersonatedServerExecutionContext,
            exception.FailureCode);
    }

    [Fact]
    public void SqlSource_UnimpersonatedInitialServerExecutionContextPasses()
    {
        var capability = new SqlServerLlmTokenLedgerSourceCapability(
            "coding-agent",
            SnapshotIsolationState: 1,
            EngineEdition: 3,
            OriginalLogin: "MicrosoftAccount\auditor@example.test",
            SessionLogin: "DESKTOP-TEST\auditor",
            ServerExecutionContextIsOriginal: true);

        SqlServerLlmTokenLedgerSource.ValidateInitialServerExecutionContext(capability);
    }

    [Fact]
    public void SqlSource_PostReadCapabilityMustRemainIdenticalAndUnimpersonated()
    {
        var beforeRead = new SqlServerLlmTokenLedgerSourceCapability(
            "coding-agent",
            SnapshotIsolationState: 1,
            EngineEdition: 3,
            OriginalLogin: "MicrosoftAccount\auditor@example.test",
            SessionLogin: "DESKTOP-TEST\auditor",
            ServerExecutionContextIsOriginal: true);
        var changedCapabilities = new[]
        {
            beforeRead with { DatabaseName = "other-database" },
            beforeRead with { SnapshotIsolationState = 0 },
            beforeRead with { EngineEdition = 5 },
            beforeRead with { OriginalLogin = "other-login", SessionLogin = "other-login" },
            beforeRead with { SessionLogin = "impersonated-login" },
            beforeRead with { OriginalLogin = null },
            beforeRead with { SessionLogin = null },
            beforeRead with { ServerExecutionContextIsOriginal = false },
            beforeRead with { ServerExecutionContextIsOriginal = null }
        };

        SqlServerLlmTokenLedgerSource.ValidateSourceContextUnchanged(beforeRead, beforeRead);
        foreach (var afterRead in changedCapabilities)
        {
            var exception = Assert.Throws<LlmTokenLedgerSourceException>(() =>
                SqlServerLlmTokenLedgerSource.ValidateSourceContextUnchanged(beforeRead, afterRead));
            Assert.Equal(
                LlmTokenLedgerSourceFailureCode.SourceContextChangedDuringRead,
                exception.FailureCode);
        }
    }

    [Fact]
    public void SqlSource_DatabaseUserImpersonationScan_IncludesCertificateAndAsymmetricKeyUsers()
    {
        Assert.Contains(
            "target_principal.type IN (N'S', N'U', N'G', N'C', N'K', N'E', N'X')",
            SqlServerLlmTokenLedgerSource.PermissionSql,
            StringComparison.Ordinal);
        Assert.Contains(
            "N'database:IMPERSONATE USER'",
            SqlServerLlmTokenLedgerSource.PermissionSql,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(8)]
    public void SqlSource_ServerLoginImpersonationScan_IsRequiredWhenLoginSecurablesExist(
        int engineEdition)
    {
        Assert.True(SqlServerLlmTokenLedgerSource.SupportsLoginSecurablePermissionScan(engineEdition));
        Assert.Contains(
            "N'server:IMPERSONATE LOGIN'",
            SqlServerLlmTokenLedgerSource.ServerLoginImpersonationPermissionSql,
            StringComparison.Ordinal);
        Assert.Contains(
            "N'LOGIN'",
            SqlServerLlmTokenLedgerSource.ServerLoginImpersonationPermissionSql,
            StringComparison.Ordinal);
        Assert.Contains(
            "target_principal.name <> SUSER_SNAME()",
            SqlServerLlmTokenLedgerSource.ServerLoginImpersonationPermissionSql,
            StringComparison.Ordinal);
        Assert.Contains(
            "target_principal.type IN (N'S', N'U', N'G', N'C', N'K', N'E', N'X')",
            SqlServerLlmTokenLedgerSource.ServerLoginImpersonationPermissionSql,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "SUSER_ID()",
            SqlServerLlmTokenLedgerSource.ServerLoginImpersonationPermissionSql,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "target_principal.name +",
            SqlServerLlmTokenLedgerSource.ServerLoginImpersonationPermissionSql,
            StringComparison.Ordinal);
    }

    [Fact]
    public void SqlSource_AzureSqlDatabaseDefersAllServerSecurableEnumeration()
    {
        Assert.False(SqlServerLlmTokenLedgerSource.SupportsLoginSecurablePermissionScan(5));
        Assert.DoesNotContain("N'SERVER'", SqlServerLlmTokenLedgerSource.PermissionSql, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "sys.server_principals",
            SqlServerLlmTokenLedgerSource.PermissionSql,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(9)]
    [InlineData(11)]
    [InlineData(999)]
    public void SqlSource_UnsupportedEngineEditionFailsClosed(int engineEdition)
    {
        var exception = Assert.Throws<LlmTokenLedgerSourceException>(() =>
            SqlServerLlmTokenLedgerSource.SupportsLoginSecurablePermissionScan(engineEdition));

        Assert.Equal(LlmTokenLedgerSourceFailureCode.UnsupportedEngineEdition, exception.FailureCode);
    }

    [Fact]
    public void DatasetHash_IsOrderIndependentButBindsAccountingAndRecoveryValues()
    {
        var settled = CreateSettledSnapshot();
        var held = CreateHeldSnapshot();
        var released = CreateReleasedSnapshot();
        var firstRecovery = released.Recoveries.Single();
        var secondRecovery = firstRecovery with
        {
            RecoveryId = Guid.Parse("99999999-9999-9999-9999-999999999999"),
            ApprovalEvidenceSha256 = AlternateInputHash
        };
        var combined = new LlmTokenLedgerSourceSnapshot(
            settled.CapturedAtUtc,
            settled.DatabaseName,
            new LlmTokenLedgerPermissionSnapshot(
                ["server:ALTER ANY LOGIN", "database:IMPERSONATE USER"]),
            [settled.RunAttempts.Single(), held.RunAttempts.Single(), released.RunAttempts.Single()],
            [settled.Operations.Single(), held.Operations.Single(), released.Operations.Single()],
            [settled.Dispatches.Single(), held.Dispatches.Single(), released.Dispatches.Single()],
            [firstRecovery, secondRecovery]);
        var reordered = combined with
        {
            Permissions = new LlmTokenLedgerPermissionSnapshot(
                combined.Permissions.EffectiveMutationPermissions.Reverse().ToArray()),
            RunAttempts = combined.RunAttempts.Reverse().ToArray(),
            Operations = combined.Operations.Reverse().ToArray(),
            Dispatches = combined.Dispatches.Reverse().ToArray(),
            Recoveries = combined.Recoveries.Reverse().ToArray()
        };
        var changedDispatch = combined.Dispatches[0] with { InputTokens = 6, OutputTokens = 4 };
        var changedAccounting = combined with
        {
            Dispatches = [changedDispatch, combined.Dispatches[1], combined.Dispatches[2]]
        };
        var changedRecovery = combined with
        {
            Recoveries =
            [
                combined.Recoveries[0] with { ActorSha256 = AlternateInputHash },
                combined.Recoveries[1]
            ]
        };

        Assert.Equal(
            LlmTokenLedgerCanonicalJson.ComputeDatasetSha256(combined),
            LlmTokenLedgerCanonicalJson.ComputeDatasetSha256(reordered));
        Assert.NotEqual(
            LlmTokenLedgerCanonicalJson.ComputeDatasetSha256(combined),
            LlmTokenLedgerCanonicalJson.ComputeDatasetSha256(changedAccounting));
        Assert.NotEqual(
            LlmTokenLedgerCanonicalJson.ComputeDatasetSha256(combined),
            LlmTokenLedgerCanonicalJson.ComputeDatasetSha256(changedRecovery));
    }

    [Fact]
    public async Task EvidenceWriter_PublishesCanonicalNewFileAndNeverOverwrites()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"coding-agent-ledger-audit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "evidence.json");
        try
        {
            var report = LlmTokenLedgerAuditScanner.Scan(
                CreateSettledSnapshot(),
                LlmTokenLedgerAuditMode.Quiescent);

            var publication = await LlmTokenLedgerEvidenceWriter.WriteAsync(
                path,
                report,
                CancellationToken.None);

            Assert.True(File.Exists(path));
            Assert.Equal(64, publication.Sha256.Length);
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.Equal((byte)'\n', bytes[^1]);
            using var document = JsonDocument.Parse(bytes);
            Assert.Equal(
                LlmTokenLedgerAuditProtocol.CurrentSchemaVersion,
                document.RootElement.GetProperty("schemaVersion").GetString());
            Assert.DoesNotContain("audit-db", Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);

            await Assert.ThrowsAsync<IOException>(() =>
                LlmTokenLedgerEvidenceWriter.WriteAsync(path, report, CancellationToken.None));
            Assert.Empty(Directory.EnumerateFiles(directory, "*.tmp", SearchOption.TopDirectoryOnly));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Command_RequiresExplicitOperationalMode()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await LlmTokenLedgerAuditCommand.RunAsync(
            [],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(LlmTokenLedgerAuditCommand.UsageErrorExitCode, exitCode);
        Assert.Contains("--mode is required", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Scan_IssueExamplesAreBoundedPerCodeAndGlobally()
    {
        var original = CreateSettledSnapshot();
        var duplicatedRuns = Enumerable.Repeat(original.RunAttempts.Single(), 32).ToArray();
        var snapshot = original with { RunAttempts = duplicatedRuns };

        var report = LlmTokenLedgerAuditScanner.Scan(snapshot, LlmTokenLedgerAuditMode.Online);

        Assert.Contains(
            report.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.DuplicateRunAttemptRow && issue.Count == 31);
        Assert.Equal(
            LlmTokenLedgerAuditProtocol.MaximumExamplesPerIssueCode,
            report.IssueExamples.Count(example =>
                example.Code == LlmTokenLedgerIssueCode.DuplicateRunAttemptRow));
        Assert.True(report.IssueExamples.Count <= LlmTokenLedgerAuditProtocol.MaximumIssueExamples);
    }

    [Fact]
    public async Task Command_HelpDoesNotAcquireSqlSnapshot()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var source = new StubLlmTokenLedgerSource(_ =>
            Task.FromException<LlmTokenLedgerSourceSnapshot>(
                new InvalidOperationException("The source must not be called for --help.")));

        var exitCode = await LlmTokenLedgerAuditCommand.RunWithSourceAsync(
            ["--help"],
            output,
            error,
            source,
            CancellationToken.None);

        Assert.Equal(LlmTokenLedgerAuditCommand.PassedExitCode, exitCode);
        Assert.Contains("Usage:", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, source.ReadCount);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task Command_MissingConnectionStringReturnsSourceFailureWithoutSecretOutput()
    {
        var environmentVariable = $"CODING_AGENT_LEDGER_AUDIT_MISSING_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(environmentVariable, null);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await LlmTokenLedgerAuditCommand.RunAsync(
            ["--mode", "online", "--connection-string-env", environmentVariable],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(LlmTokenLedgerAuditCommand.SourceFailureExitCode, exitCode);
        Assert.Contains("MissingConnectionString", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(environmentVariable, error.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, output.ToString());
    }

    [Fact]
    public async Task Command_PrivilegedIdentityReturnsDedicatedExitCode()
    {
        var snapshot = CreateSettledSnapshot() with
        {
            Permissions = new LlmTokenLedgerPermissionSnapshot(["server:ALTER ANY LOGIN"])
        };
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await LlmTokenLedgerAuditCommand.RunWithSourceAsync(
            ["--mode", "online", "--json"],
            output,
            error,
            SourceReturning(snapshot),
            CancellationToken.None);

        Assert.Equal(LlmTokenLedgerAuditCommand.IdentityPolicyFailureExitCode, exitCode);
        using var document = JsonDocument.Parse(output.ToString());
        Assert.False(document.RootElement.GetProperty("identityPolicy").GetProperty("selectOnly").GetBoolean());
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task Command_ReconciliationFailureReturnsDedicatedExitCode()
    {
        var original = CreateSettledSnapshot();
        var driftedRun = original.RunAttempts.Single() with
        {
            ConsumedLlmInputTokens = 0,
            ConsumedLlmOutputTokens = 0,
            ConsumedLlmTotalTokens = 0
        };
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await LlmTokenLedgerAuditCommand.RunWithSourceAsync(
            ["--mode", "online"],
            output,
            error,
            SourceReturning(original with { RunAttempts = [driftedRun] }),
            CancellationToken.None);

        Assert.Equal(LlmTokenLedgerAuditCommand.ReconciliationFailureExitCode, exitCode);
        Assert.Contains("passed:                         False", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task Command_DatasetLimitReturnsDedicatedExitCode()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var source = new StubLlmTokenLedgerSource(_ =>
            Task.FromException<LlmTokenLedgerSourceSnapshot>(
                new LlmTokenLedgerLimitExceededException("LLM-dispatch", 10)));

        var exitCode = await LlmTokenLedgerAuditCommand.RunWithSourceAsync(
            ["--mode", "online", "--max-rows", "10"],
            output,
            error,
            source,
            CancellationToken.None);

        Assert.Equal(LlmTokenLedgerAuditCommand.DatasetLimitExitCode, exitCode);
        Assert.Contains("LLM-dispatch", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("LlmTokenLedgerLimitExceededException", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Command_MissingEvidenceParentReturnsPublicationFailure()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"coding-agent-ledger-audit-missing-{Guid.NewGuid():N}",
            "evidence.json");
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await LlmTokenLedgerAuditCommand.RunWithSourceAsync(
            ["--mode", "quiescent", "--evidence", path],
            output,
            error,
            SourceReturning(CreateSettledSnapshot()),
            CancellationToken.None);

        Assert.Equal(LlmTokenLedgerAuditCommand.EvidencePublicationFailureExitCode, exitCode);
        Assert.Contains("could not be published atomically", error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(path));
    }

    private static ILlmTokenLedgerSource SourceReturning(LlmTokenLedgerSourceSnapshot snapshot) =>
        new StubLlmTokenLedgerSource(_ => Task.FromResult(snapshot));

    private sealed class StubLlmTokenLedgerSource(
        Func<CancellationToken, Task<LlmTokenLedgerSourceSnapshot>> read) : ILlmTokenLedgerSource
    {
        public int ReadCount { get; private set; }

        public Task<LlmTokenLedgerSourceSnapshot> ReadAsync(
            string connectionStringEnvironmentVariable,
            int commandTimeoutSeconds,
            int maximumRowsPerResultSet,
            CancellationToken cancellationToken)
        {
            ReadCount++;
            return read(cancellationToken);
        }
    }

    private static LlmTokenLedgerSourceSnapshot CreateSettledSnapshot()
    {
        var runAttemptId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var operationId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var capturedAt = new DateTimeOffset(2026, 8, 27, 12, 0, 0, TimeSpan.Zero);
        return new LlmTokenLedgerSourceSnapshot(
            capturedAt,
            "audit-db",
            new LlmTokenLedgerPermissionSnapshot([]),
            [
                new LlmTokenLedgerRunAttemptRecord(
                    runAttemptId,
                    Status: 1,
                    MaxLlmDispatches: 2,
                    AuthorizedLlmDispatches: 1,
                    LlmTokenAccountingVersion: 1,
                    MaxLlmInputTokens: 100,
                    MaxLlmOutputTokens: 100,
                    MaxLlmTotalTokens: 200,
                    ReservedLlmInputTokens: 0,
                    ReservedLlmOutputTokens: 0,
                    ReservedLlmTotalTokens: 0,
                    ConsumedLlmInputTokens: 7,
                    ConsumedLlmOutputTokens: 3,
                    ConsumedLlmTotalTokens: 10,
                    DeadlineAt: capturedAt.AddMinutes(-1),
                    FencingToken: 31)
            ],
            [
                new LlmTokenLedgerOperationRecord(
                    operationId,
                    runAttemptId,
                    RunAttemptExists: true,
                    Status: 3,
                    AuthorizedDispatches: 1,
                    WinnerDispatchNo: 1,
                    HandlerVersion: HandlerVersion,
                    InputHash: InputHash,
                    FailureClass: null,
                    ErrorCode: null,
                    LastFencingToken: 32)
            ],
            [
                new LlmTokenLedgerDispatchRecord(
                    operationId,
                    DispatchNo: 1,
                    runAttemptId,
                    OperationExists: true,
                    RunAttemptExists: true,
                    Status: 2,
                    LlmTokenAccountingVersion: 1,
                    TokenAccountingState: 1,
                    ReservedInputTokens: 8,
                    ReservedOutputTokens: 4,
                    ReservedTotalTokens: 12,
                    InputTokens: 7,
                    OutputTokens: 3,
                    TotalTokens: 10,
                    TokenUsageSettledAt: capturedAt.AddMinutes(-3),
                    AuthorizedAt: capturedAt.AddMinutes(-4),
                    RequestHash: RequestHash,
                    FailureClass: null,
                    ErrorCode: null,
                    LastFencingToken: 32)
            ],
            []);
    }

    private static LlmTokenLedgerSourceSnapshot CreateHeldSnapshot()
    {
        var runAttemptId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var operationId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var capturedAt = new DateTimeOffset(2026, 8, 27, 12, 0, 0, TimeSpan.Zero);
        return new LlmTokenLedgerSourceSnapshot(
            capturedAt,
            "audit-db",
            new LlmTokenLedgerPermissionSnapshot([]),
            [
                new LlmTokenLedgerRunAttemptRecord(
                    runAttemptId,
                    Status: 0,
                    MaxLlmDispatches: 2,
                    AuthorizedLlmDispatches: 1,
                    LlmTokenAccountingVersion: 1,
                    MaxLlmInputTokens: 100,
                    MaxLlmOutputTokens: 100,
                    MaxLlmTotalTokens: 200,
                    ReservedLlmInputTokens: 8,
                    ReservedLlmOutputTokens: 4,
                    ReservedLlmTotalTokens: 12,
                    ConsumedLlmInputTokens: 0,
                    ConsumedLlmOutputTokens: 0,
                    ConsumedLlmTotalTokens: 0,
                    DeadlineAt: capturedAt.AddMinutes(-1),
                    FencingToken: 51)
            ],
            [
                new LlmTokenLedgerOperationRecord(
                    operationId,
                    runAttemptId,
                    RunAttemptExists: true,
                    Status: 1,
                    AuthorizedDispatches: 1,
                    WinnerDispatchNo: null,
                    HandlerVersion: HandlerVersion,
                    InputHash: InputHash,
                    FailureClass: null,
                    ErrorCode: null,
                    LastFencingToken: 52)
            ],
            [
                new LlmTokenLedgerDispatchRecord(
                    operationId,
                    DispatchNo: 1,
                    runAttemptId,
                    OperationExists: true,
                    RunAttemptExists: true,
                    Status: 0,
                    LlmTokenAccountingVersion: 1,
                    TokenAccountingState: 0,
                    ReservedInputTokens: 8,
                    ReservedOutputTokens: 4,
                    ReservedTotalTokens: 12,
                    InputTokens: null,
                    OutputTokens: null,
                    TotalTokens: null,
                    TokenUsageSettledAt: null,
                    AuthorizedAt: capturedAt.AddMinutes(-5),
                    RequestHash: RequestHash,
                    FailureClass: null,
                    ErrorCode: null,
                    LastFencingToken: 52)
            ],
            []);
    }

    private static LlmTokenLedgerSourceSnapshot CreateReleasedSnapshot()
    {
        var runAttemptId = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var operationId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
        var capturedAt = new DateTimeOffset(2026, 8, 27, 12, 0, 0, TimeSpan.Zero);
        const string failureClass = "local_request_buffer_admission";
        const string errorCode = "request_buffer_unavailable";
        const long runFencingToken = 41;
        const long dispatchFencingToken = 42;

        return new LlmTokenLedgerSourceSnapshot(
            capturedAt,
            "audit-db",
            new LlmTokenLedgerPermissionSnapshot([]),
            [
                new LlmTokenLedgerRunAttemptRecord(
                    runAttemptId,
                    Status: 1,
                    MaxLlmDispatches: 2,
                    AuthorizedLlmDispatches: 1,
                    LlmTokenAccountingVersion: 1,
                    MaxLlmInputTokens: 100,
                    MaxLlmOutputTokens: 100,
                    MaxLlmTotalTokens: 200,
                    ReservedLlmInputTokens: 0,
                    ReservedLlmOutputTokens: 0,
                    ReservedLlmTotalTokens: 0,
                    ConsumedLlmInputTokens: 0,
                    ConsumedLlmOutputTokens: 0,
                    ConsumedLlmTotalTokens: 0,
                    DeadlineAt: capturedAt.AddMinutes(-1),
                    FencingToken: runFencingToken)
            ],
            [
                new LlmTokenLedgerOperationRecord(
                    operationId,
                    runAttemptId,
                    RunAttemptExists: true,
                    Status: 4,
                    AuthorizedDispatches: 1,
                    WinnerDispatchNo: null,
                    HandlerVersion: HandlerVersion,
                    InputHash: InputHash,
                    FailureClass: failureClass,
                    ErrorCode: errorCode,
                    LastFencingToken: dispatchFencingToken)
            ],
            [
                new LlmTokenLedgerDispatchRecord(
                    operationId,
                    DispatchNo: 1,
                    runAttemptId,
                    OperationExists: true,
                    RunAttemptExists: true,
                    Status: 4,
                    LlmTokenAccountingVersion: 1,
                    TokenAccountingState: 2,
                    ReservedInputTokens: 8,
                    ReservedOutputTokens: 4,
                    ReservedTotalTokens: 12,
                    InputTokens: null,
                    OutputTokens: null,
                    TotalTokens: null,
                    TokenUsageSettledAt: null,
                    AuthorizedAt: capturedAt.AddMinutes(-5),
                    RequestHash: RequestHash,
                    FailureClass: failureClass,
                    ErrorCode: errorCode,
                    LastFencingToken: dispatchFencingToken)
            ],
            [
                new LlmTokenReservationRecoveryRecord(
                    RecoveryId: Guid.Parse("77777777-7777-7777-7777-777777777777"),
                    RunAttemptId: runAttemptId,
                    OperationId: operationId,
                    DispatchNo: 1,
                    RecoveryContractVersion: 1,
                    HandlerVersion: HandlerVersion,
                    OperationInputHash: InputHash,
                    RequestHash: RequestHash,
                    ExpectedRunAttemptFencingToken: runFencingToken,
                    ExpectedDispatchFencingToken: dispatchFencingToken,
                    ReservedInputTokens: 8,
                    ReservedOutputTokens: 4,
                    ReservedTotalTokens: 12,
                    RunReservedInputTokensBefore: 8,
                    RunReservedOutputTokensBefore: 4,
                    RunReservedTotalTokensBefore: 12,
                    RunReservedInputTokensAfter: 0,
                    RunReservedOutputTokensAfter: 0,
                    RunReservedTotalTokensAfter: 0,
                    FailureClass: failureClass,
                    ErrorCode: errorCode,
                    ApprovalEvidenceSha256: ApprovalEvidenceSha256,
                    ChangeTicketSha256: ChangeTicketSha256,
                    ActorSha256: ActorSha256,
                    ApprovalIssuedAt: capturedAt.AddMinutes(-10),
                    ApprovalExpiresAt: capturedAt.AddMinutes(50),
                    AppliedAt: capturedAt.AddMinutes(-1))
            ]);
    }
}
