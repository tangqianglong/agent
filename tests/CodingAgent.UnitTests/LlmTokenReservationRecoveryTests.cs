using System.Data;
using System.Text.Json;
using CodingAgent.LlmTokenReservationRecovery;
using Microsoft.Data.SqlClient;

namespace CodingAgent.UnitTests;

public sealed class LlmTokenReservationRecoveryTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 8, 27, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Protocol_ReplayTupleIsPinnedExactly()
    {
        Assert.Equal("openai-transport/v8", LlmTokenReservationRecoveryProtocol.TransportVersion);
        Assert.Equal("semantic-kernel-json/v10", LlmTokenReservationRecoveryProtocol.HandlerVersion);
        Assert.Equal(
            "bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec",
            LlmTokenReservationRecoveryProtocol.ReplayManifestSha256);
        Assert.Equal(
            "agent.ReleaseAgentLlmPreDispatchTokenReservation",
            LlmTokenReservationRecoveryProtocol.StoredProcedureName);
    }

    [Fact]
    public async Task Approval_CanonicalRoundTripBindsRawAndCanonicalSha256()
    {
        await using var directory = new TemporaryDirectory();
        var approval = CreateApproval();
        var (path, sha256) = await WriteApprovalAsync(directory.Path, approval);

        var document = await LlmTokenReservationRecoveryJson.LoadApprovalAsync(
            path,
            sha256,
            Now,
            CancellationToken.None);

        Assert.Equal(approval, document.Approval);
        Assert.Equal(sha256, document.Sha256);
        Assert.Equal(await File.ReadAllBytesAsync(path), document.CanonicalBytes);
        Assert.DoesNotContain((byte)'\n', document.CanonicalBytes);
    }

    [Fact]
    public async Task Approval_WhitespaceOrTrailingNewlineIsRejectedAsNonCanonical()
    {
        await using var directory = new TemporaryDirectory();
        var canonical = LlmTokenReservationRecoveryJson.SerializeApproval(CreateApproval());
        var nonCanonical = canonical.Concat([(byte)'\n']).ToArray();
        var path = System.IO.Path.Combine(directory.Path, "approval.json");
        await File.WriteAllBytesAsync(path, nonCanonical);
        var sha256 = LlmTokenReservationRecoveryProtocol.ComputeSha256Hex(nonCanonical);

        var exception = await Assert.ThrowsAsync<RecoveryInputException>(() =>
            LlmTokenReservationRecoveryJson.LoadApprovalAsync(
                path,
                sha256,
                Now,
                CancellationToken.None));

        Assert.Equal(RecoveryInputFailureKind.Source, exception.FailureKind);
        Assert.Equal("ApprovalEnvelopeNotCanonical", exception.Code);
    }

    [Fact]
    public async Task Approval_ExpectedSha256MismatchIsConflict()
    {
        await using var directory = new TemporaryDirectory();
        var (path, _) = await WriteApprovalAsync(directory.Path, CreateApproval());

        var exception = await Assert.ThrowsAsync<RecoveryInputException>(() =>
            LlmTokenReservationRecoveryJson.LoadApprovalAsync(
                path,
                Hash('f'),
                Now,
                CancellationToken.None));

        Assert.Equal(RecoveryInputFailureKind.Conflict, exception.FailureKind);
        Assert.Equal("ApprovalEnvelopeSha256Mismatch", exception.Code);
    }

    [Fact]
    public async Task Approval_UnsupportedContractVersionIsRejected()
    {
        var exception = await LoadInvalidApprovalAsync(
            CreateApproval() with { RecoveryContractVersion = 2 });

        Assert.Equal("RecoveryContractVersionUnsupported", exception.Code);
    }

    [Theory]
    [InlineData("transport")]
    [InlineData("handler")]
    [InlineData("manifest")]
    public async Task Approval_ReplayTupleCannotBeChanged(string field)
    {
        var approval = CreateApproval();
        approval = field switch
        {
            "transport" => approval with { TransportVersion = "openai-transport/v9" },
            "handler" => approval with { HandlerVersion = "semantic-kernel-json/v11" },
            _ => approval with { ReplayManifestSha256 = Hash('e') }
        };

        var exception = await LoadInvalidApprovalAsync(approval);

        Assert.Equal("ReplayTupleMismatch", exception.Code);
    }

    [Theory]
    [InlineData("recovery")]
    [InlineData("run")]
    [InlineData("operation")]
    public async Task Approval_EmptyGuidIsRejected(string field)
    {
        var approval = CreateApproval();
        approval = field switch
        {
            "recovery" => approval with { RecoveryId = Guid.Empty },
            "run" => approval with { RunAttemptId = Guid.Empty },
            _ => approval with { OperationId = Guid.Empty }
        };

        var exception = await LoadInvalidApprovalAsync(approval);

        Assert.EndsWith("IdInvalid", exception.Code, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("operation")]
    [InlineData("request")]
    [InlineData("approval")]
    [InlineData("ticket")]
    [InlineData("actor")]
    public async Task Approval_HashesMustBeLowercaseSha256(string field)
    {
        var approval = CreateApproval();
        approval = field switch
        {
            "operation" => approval with { OperationInputHash = Hash('A') },
            "request" => approval with { RequestHash = Hash('A') },
            "approval" => approval with { ApprovalEvidenceSha256 = Hash('A') },
            "ticket" => approval with { ChangeTicketSha256 = Hash('A') },
            _ => approval with { ActorSha256 = Hash('A') }
        };

        var exception = await LoadInvalidApprovalAsync(approval);

        Assert.Equal("ApprovalHashInvalid", exception.Code);
    }

    [Fact]
    public async Task Approval_InvalidReservationArithmeticIsRejected()
    {
        var exception = await LoadInvalidApprovalAsync(
            CreateApproval() with { ReservedTotalTokens = 11 });

        Assert.Equal("ReservationArithmeticInvalid", exception.Code);
    }

    [Fact]
    public async Task Approval_InvalidRunBeforeAfterArithmeticIsRejected()
    {
        var exception = await LoadInvalidApprovalAsync(
            CreateApproval() with { RunReservedTotalTokensAfter = 31 });

        Assert.Equal("ReservationArithmeticInvalid", exception.Code);
    }
    [Theory]
    [InlineData("runFence")]
    [InlineData("dispatchFence")]
    [InlineData("dispatchNo")]
    public async Task Approval_DispatchAndFencingValuesMustBePositive(string field)
    {
        var approval = CreateApproval();
        approval = field switch
        {
            "runFence" => approval with { ExpectedRunAttemptFencingToken = 0 },
            "dispatchFence" => approval with { ExpectedDispatchFencingToken = -1 },
            _ => approval with { DispatchNo = 0 }
        };

        var exception = await LoadInvalidApprovalAsync(approval);

        Assert.Equal("DispatchOrFencingValueInvalid", exception.Code);
    }

    [Theory]
    [InlineData("local_request_buffer_admission", "request_buffer_unavailable")]
    [InlineData("local_request_body_limit", "request_body_too_large")]
    public async Task Approval_OnlyExactRequestSideFailurePairsAreAccepted(
        string failureClass,
        string errorCode)
    {
        await using var directory = new TemporaryDirectory();
        var approval = CreateApproval() with
        {
            FailureClass = failureClass,
            ErrorCode = errorCode
        };
        var (path, sha256) = await WriteApprovalAsync(directory.Path, approval);

        var document = await LlmTokenReservationRecoveryJson.LoadApprovalAsync(
            path,
            sha256,
            Now,
            CancellationToken.None);

        Assert.Equal(failureClass, document.Approval.FailureClass);
        Assert.Equal(errorCode, document.Approval.ErrorCode);
    }

    [Theory]
    [InlineData("local_response_buffer_admission", "response_buffer_unavailable")]
    [InlineData("local_response_body_limit", "raw_response_too_large")]
    [InlineData("provider_http_definitive", "provider_400")]
    [InlineData("local_request_buffer_admission", "request_body_too_large")]
    public async Task Approval_OtherOrCrossedFailurePairsAreRejected(
        string failureClass,
        string errorCode)
    {
        var exception = await LoadInvalidApprovalAsync(CreateApproval() with
        {
            FailureClass = failureClass,
            ErrorCode = errorCode
        });

        Assert.Equal("FailurePairNotRecoverable", exception.Code);
    }

    [Fact]
    public async Task Approval_Exactly86400SecondWindowIsAccepted()
    {
        await using var directory = new TemporaryDirectory();
        var issuedAt = Now.AddHours(-1);
        var approval = CreateApproval() with
        {
            ApprovalIssuedAt = issuedAt,
            ApprovalExpiresAt = issuedAt.AddSeconds(86400)
        };
        var (path, sha256) = await WriteApprovalAsync(directory.Path, approval);

        var document = await LlmTokenReservationRecoveryJson.LoadApprovalAsync(
            path,
            sha256,
            Now,
            CancellationToken.None);

        Assert.Equal(approval, document.Approval);
    }

    [Fact]
    public async Task Approval_WindowLongerThan86400SecondsIsRejected()
    {
        var issuedAt = Now.AddHours(-1);
        var exception = await LoadInvalidApprovalAsync(CreateApproval() with
        {
            ApprovalIssuedAt = issuedAt,
            ApprovalExpiresAt = issuedAt.AddSeconds(86400).AddTicks(1)
        });

        Assert.Equal("ApprovalWindowInvalid", exception.Code);
    }

    [Fact]
    public async Task Approval_ExpiredAtCurrentInstantIsRejected()
    {
        var exception = await LoadInvalidApprovalAsync(CreateApproval() with
        {
            ApprovalIssuedAt = Now.AddHours(-1),
            ApprovalExpiresAt = Now
        });

        Assert.Equal("ApprovalExpired", exception.Code);
    }

    [Fact]
    public async Task Approval_FutureIssuanceIsRejected()
    {
        var exception = await LoadInvalidApprovalAsync(CreateApproval() with
        {
            ApprovalIssuedAt = Now.AddTicks(1),
            ApprovalExpiresAt = Now.AddHours(1)
        });

        Assert.Equal("ApprovalIssuedInFuture", exception.Code);
    }

    [Fact]
    public async Task Approval_FileSymbolicLinkOrReparsePointIsRejected()
    {
        await using var directory = new TemporaryDirectory();
        var (targetPath, sha256) = await WriteApprovalAsync(
            directory.Path,
            CreateApproval());
        var linkPath = System.IO.Path.Combine(directory.Path, "approval-link.json");
        if (!FileSecurityTestHelpers.TryCreateFileSymbolicLink(linkPath, targetPath))
            return;

        try
        {
            var exception = await Assert.ThrowsAsync<RecoveryInputException>(() =>
                LlmTokenReservationRecoveryJson.LoadApprovalAsync(
                    linkPath,
                    sha256,
                    Now,
                    CancellationToken.None));

            Assert.Equal(RecoveryInputFailureKind.Source, exception.FailureKind);
            Assert.Equal("ApprovalEnvelopeReadFailure", exception.Code);
        }
        finally
        {
            File.Delete(linkPath);
        }
    }

    [Fact]
    public async Task Approval_ParentReparsePointIsRejected()
    {
        await using var directory = new TemporaryDirectory();
        var targetDirectory = Directory.CreateDirectory(
            System.IO.Path.Combine(directory.Path, "approval-target"));
        var (targetPath, sha256) = await WriteApprovalAsync(
            targetDirectory.FullName,
            CreateApproval());
        var linkDirectory = System.IO.Path.Combine(directory.Path, "approval-parent-link");
        if (!FileSecurityTestHelpers.TryCreateDirectoryJunctionOrSymbolicLink(
                linkDirectory,
                targetDirectory.FullName))
        {
            return;
        }

        try
        {
            var exception = await Assert.ThrowsAsync<RecoveryInputException>(() =>
                LlmTokenReservationRecoveryJson.LoadApprovalAsync(
                    System.IO.Path.Combine(linkDirectory, System.IO.Path.GetFileName(targetPath)),
                    sha256,
                    Now,
                    CancellationToken.None));

            Assert.Equal(RecoveryInputFailureKind.Source, exception.FailureKind);
            Assert.Equal("ApprovalEnvelopeReadFailure", exception.Code);
        }
        finally
        {
            FileSecurityTestHelpers.DeleteDirectoryLinkIfPresent(linkDirectory);
        }
    }

    [Fact]
    public async Task PublisherAttestation_FileSymbolicLinkOrReparsePointIsRejected()
    {
        await using var directory = new TemporaryDirectory();
        var approvalDocument = CreateApprovalDocument();
        var attestation = CreatePublisherAttestation(
            approvalDocument,
            LlmTokenReservationRecoveryProtocol.ProtectedWorkflowPublisher,
            Enumerable.Range(1, 32).Select(value => (byte)value).ToArray());
        var targetPath = System.IO.Path.Combine(directory.Path, "publisher-target.json");
        await File.WriteAllBytesAsync(
            targetPath,
            LlmTokenReservationRecoveryJson.SerializePublisherAttestation(attestation));
        var linkPath = System.IO.Path.Combine(directory.Path, "publisher-link.json");
        if (!FileSecurityTestHelpers.TryCreateFileSymbolicLink(linkPath, targetPath))
            return;

        try
        {
            var exception = await Assert.ThrowsAsync<RecoveryInputException>(() =>
                LlmTokenReservationRecoveryJson.LoadPublisherAttestationAsync(
                    linkPath,
                    CancellationToken.None));

            Assert.Equal(RecoveryInputFailureKind.Source, exception.FailureKind);
            Assert.Equal("PublisherAttestationReadFailure", exception.Code);
        }
        finally
        {
            File.Delete(linkPath);
        }
    }

    [Fact]
    public void RecoveryInput_ReplacementOrMutationDuringReadFailsClosed()
    {
        using var directory = new TemporaryDirectorySync();
        var livePath = System.IO.Path.Combine(directory.Path, "live.json");
        var replacementPath = System.IO.Path.Combine(directory.Path, "replacement.json");
        var original = Enumerable.Repeat((byte)'A', 8 * 1024).ToArray();
        var replacement = Enumerable.Repeat((byte)'B', original.Length).ToArray();
        File.WriteAllBytes(livePath, original);
        File.WriteAllBytes(replacementPath, replacement);
        var replacementApplied = false;
        var replacementPrevented = false;
        byte[]? snapshot = null;
        Exception? failure = null;

        try
        {
            snapshot = LlmTokenReservationRecoveryFileSafety.ReadStableRegularFile(
                livePath,
                original.Length,
                CancellationToken.None,
                phase =>
                {
                    if (phase != LlmTokenReservationRecoveryFileReadPhase.InitialSnapshotRead)
                        return;

                    try
                    {
                        File.Move(replacementPath, livePath, overwrite: true);
                        replacementApplied = true;
                    }
                    catch (Exception exception) when (
                        exception is IOException or UnauthorizedAccessException)
                    {
                        replacementPrevented = true;
                    }
                });
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            failure = exception;
        }

        Assert.True(replacementApplied || replacementPrevented);
        if (replacementApplied)
        {
            Assert.NotNull(failure);
            Assert.Null(snapshot);
        }
        else
        {
            Assert.True(replacementPrevented);
            Assert.Null(failure);
            Assert.Equal(original, snapshot);
        }
    }

    [Fact]
    public void EvidencePublisher_RejectsReparsePointParent()
    {
        using var directory = new TemporaryDirectorySync();
        var targetDirectory = Directory.CreateDirectory(
            System.IO.Path.Combine(directory.Path, "evidence-target"));
        var linkDirectory = System.IO.Path.Combine(directory.Path, "evidence-parent-link");
        if (!FileSecurityTestHelpers.TryCreateDirectoryJunctionOrSymbolicLink(
                linkDirectory,
                targetDirectory.FullName))
        {
            return;
        }

        try
        {
            var publisher = new LlmTokenReservationRecoveryEvidencePublisher();
            var exception = Assert.Throws<
                LlmTokenReservationRecoveryEvidencePublicationException>(() =>
                publisher.ValidateTarget(
                    System.IO.Path.Combine(linkDirectory, "evidence.json")));

            Assert.Equal("EvidencePathUnsafe", exception.Code);
        }
        finally
        {
            FileSecurityTestHelpers.DeleteDirectoryLinkIfPresent(linkDirectory);
        }
    }

    [Fact]
    public async Task EvidencePublisher_BindsParentIdentityAcrossPreflightAndPublication()
    {
        await using var directory = new TemporaryDirectory();
        var parentPath = System.IO.Path.Combine(directory.Path, "evidence-parent");
        Directory.CreateDirectory(parentPath);
        var evidencePath = System.IO.Path.Combine(parentPath, "evidence.json");
        var publisher = new LlmTokenReservationRecoveryEvidencePublisher();
        var target = publisher.ValidateTarget(evidencePath);
        Directory.Move(parentPath, parentPath + "-original");
        Directory.CreateDirectory(parentPath);
        var evidence = new LlmTokenReservationRecoveryEvidence(
            LlmTokenReservationRecoveryProtocol.EvidenceSchemaVersion,
            Hash('a'),
            true,
            Guid.NewGuid(),
            Now);

        var exception = await Assert.ThrowsAsync<
            LlmTokenReservationRecoveryEvidencePublicationException>(() =>
            publisher.PublishAsync(target, evidence, CancellationToken.None));

        Assert.Equal("EvidenceAtomicPublicationFailed", exception.Code);
        Assert.False(File.Exists(evidencePath));
    }

    [Fact]
    public void PublisherPolicy_LocalPublisherIsNeverTrusted()
    {
        var approvalDocument = CreateApprovalDocument();
        var attestation = CreatePublisherAttestation(
            approvalDocument,
            LlmTokenReservationRecoveryProtocol.LocalPublisher,
            new byte[32]);

        var decision = LlmTokenReservationRecoveryPublisherPolicy.Authorize(
            attestation,
            approvalDocument,
            Now,
            _ => null);

        Assert.False(decision.IsAuthorized);
        Assert.Equal("LocalPublisherNotTrusted", decision.Code);
    }

    [Fact]
    public void PublisherPolicy_ProtectedWorkflowWithBoundMacAndAllowlistIsAuthorized()
    {
        var key = Enumerable.Range(1, 32).Select(value => (byte)value).ToArray();
        var approvalDocument = CreateApprovalDocument();
        var attestation = CreatePublisherAttestation(
            approvalDocument,
            LlmTokenReservationRecoveryProtocol.ProtectedWorkflowPublisher,
            key);
        var environment = CreateTrustedEnvironment(key);

        var decision = LlmTokenReservationRecoveryPublisherPolicy.Authorize(
            attestation,
            approvalDocument,
            Now,
            name => environment.GetValueOrDefault(name));

        Assert.True(decision.IsAuthorized);
        Assert.Equal("ProtectedWorkflowPublisherAuthorized", decision.Code);
    }

    [Fact]
    public void PublisherPolicy_TamperedMacFailsClosed()
    {
        var key = Enumerable.Repeat((byte)0x5a, 32).ToArray();
        var approvalDocument = CreateApprovalDocument();
        var attestation = CreatePublisherAttestation(
            approvalDocument,
            LlmTokenReservationRecoveryProtocol.ProtectedWorkflowPublisher,
            key) with
        { MacSha256 = Hash('0') };
        var environment = CreateTrustedEnvironment(key);

        var decision = LlmTokenReservationRecoveryPublisherPolicy.Authorize(
            attestation,
            approvalDocument,
            Now,
            name => environment.GetValueOrDefault(name));

        Assert.False(decision.IsAuthorized);
        Assert.Equal("PublisherAttestationMacInvalid", decision.Code);
    }

    [Fact]
    public async Task Command_HelpPublishesTheReviewedProductionSafetyContract()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var databaseCreated = false;
        var services = new LlmTokenReservationRecoveryCommandServices(
            new FixedTimeProvider(Now),
            _ => throw new InvalidOperationException("environment must not be read for help"),
            _ =>
            {
                databaseCreated = true;
                throw new InvalidOperationException("database must not be created for help");
            },
            new LlmTokenReservationRecoveryEvidencePublisher());

        var exitCode = await LlmTokenReservationRecoveryCommand.RunAsync(
            ["--help"],
            output,
            error,
            services,
            CancellationToken.None);

        var help = output.ToString();
        Assert.Equal(LlmTokenReservationRecoveryCommand.SuccessExitCode, exitCode);
        Assert.False(databaseCreated);
        Assert.Equal(string.Empty, error.ToString());
        Assert.Contains(
            "Production LLM token reservation recovery (dry-run by default)",
            help,
            StringComparison.Ordinal);
        Assert.Contains(
            "Apply requires a canonical github-protected-workflow/v1 publisher attestation.",
            help,
            StringComparison.Ordinal);
        Assert.Contains(
            "A local/v1 publisher is never authorized for apply.",
            help,
            StringComparison.Ordinal);
        Assert.Contains(
            "Without --apply, no connection string is read and no database command is created.",
            help,
            StringComparison.Ordinal);
        Assert.Contains(
            "Apply uses only CODING_AGENT_LLM_TOKEN_RESERVATION_RECOVERY_CONNECTION_STRING.",
            help,
            StringComparison.Ordinal);
        Assert.Contains(
            "Apply publishes evidence only to a new path after the database result is validated.",
            help,
            StringComparison.Ordinal);
        Assert.Contains(
            "Exit codes: 0 success, 2 usage, 3 source, 4 conflict, 5 policy, 6 database, 7 publication.",
            help,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Command_DefaultDryRunNeverReadsConnectionOrCallsDatabase()
    {
        await using var directory = new TemporaryDirectory();
        var (approvalPath, sha256) = await WriteApprovalAsync(directory.Path, CreateApproval());
        var database = new StubDatabase(_ => throw new InvalidOperationException("must not run"));
        var environmentReads = new List<string>();
        var services = new LlmTokenReservationRecoveryCommandServices(
            new FixedTimeProvider(Now),
            name =>
            {
                environmentReads.Add(name);
                return null;
            },
            _ => database,
            new LlmTokenReservationRecoveryEvidencePublisher());
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await LlmTokenReservationRecoveryCommand.RunAsync(
            [
                "--approval-envelope", approvalPath,
                "--approval-envelope-sha256", sha256
            ],
            output,
            error,
            services,
            CancellationToken.None);

        Assert.Equal(LlmTokenReservationRecoveryCommand.SuccessExitCode, exitCode);
        Assert.Equal(0, database.CallCount);
        Assert.DoesNotContain(
            LlmTokenReservationRecoveryProtocol.ConnectionStringEnvironmentVariable,
            environmentReads);
        Assert.Contains("\"mode\":\"dry-run\"", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"databaseCalled\":false", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("wasApplied", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("\"status\":\"applied\"", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task Command_ApplyRejectsLocalPublisherBeforeConnectionOrDatabase()
    {
        await using var directory = new TemporaryDirectory();
        var approvalDocument = CreateApprovalDocument();
        var approvalPath = System.IO.Path.Combine(directory.Path, "approval.json");
        await File.WriteAllBytesAsync(approvalPath, approvalDocument.CanonicalBytes);
        var localAttestation = CreatePublisherAttestation(
            approvalDocument,
            LlmTokenReservationRecoveryProtocol.LocalPublisher,
            new byte[32]);
        var attestationPath = System.IO.Path.Combine(directory.Path, "publisher.json");
        await File.WriteAllBytesAsync(
            attestationPath,
            LlmTokenReservationRecoveryJson.SerializePublisherAttestation(localAttestation));
        var evidencePath = System.IO.Path.Combine(directory.Path, "evidence.json");
        var database = new StubDatabase(_ => throw new InvalidOperationException("must not run"));
        var services = new LlmTokenReservationRecoveryCommandServices(
            new FixedTimeProvider(Now),
            _ => null,
            _ => database,
            new LlmTokenReservationRecoveryEvidencePublisher());
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await RunApplyAsync(
            approvalPath,
            approvalDocument.Sha256,
            attestationPath,
            evidencePath,
            services,
            output,
            error);

        Assert.Equal(LlmTokenReservationRecoveryCommand.PolicyExitCode, exitCode);
        Assert.Equal(0, database.CallCount);
        Assert.Contains("LocalPublisherNotTrusted", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, output.ToString());
    }

    [Fact]
    public async Task Command_ProtectedApplyCallsProcedureOnceAndPublishesCanonicalEvidence()
    {
        await using var directory = new TemporaryDirectory();
        var key = Enumerable.Range(20, 32).Select(value => (byte)value).ToArray();
        var approvalDocument = CreateApprovalDocument();
        var approvalPath = System.IO.Path.Combine(directory.Path, "approval.json");
        await File.WriteAllBytesAsync(approvalPath, approvalDocument.CanonicalBytes);
        var attestation = CreatePublisherAttestation(
            approvalDocument,
            LlmTokenReservationRecoveryProtocol.ProtectedWorkflowPublisher,
            key);
        var attestationPath = System.IO.Path.Combine(directory.Path, "publisher.json");
        await File.WriteAllBytesAsync(
            attestationPath,
            LlmTokenReservationRecoveryJson.SerializePublisherAttestation(attestation));
        var evidencePath = System.IO.Path.Combine(directory.Path, "evidence.json");
        var appliedAt = Now.AddSeconds(1);
        var database = new StubDatabase(_ => Task.FromResult(
            new LlmTokenReservationRecoveryDatabaseResult(
                true,
                approvalDocument.Approval.RecoveryId,
                appliedAt)));
        var environment = CreateTrustedEnvironment(key);
        environment[LlmTokenReservationRecoveryProtocol.ConnectionStringEnvironmentVariable] =
            "Server=secret-host;Password=super-secret;";
        var services = new LlmTokenReservationRecoveryCommandServices(
            new FixedTimeProvider(Now),
            name => environment.GetValueOrDefault(name),
            _ => database,
            new LlmTokenReservationRecoveryEvidencePublisher());
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await RunApplyAsync(
            approvalPath,
            approvalDocument.Sha256,
            attestationPath,
            evidencePath,
            services,
            output,
            error);

        Assert.Equal(LlmTokenReservationRecoveryCommand.SuccessExitCode, exitCode);
        Assert.Equal(1, database.CallCount);
        Assert.True(File.Exists(evidencePath));
        var evidenceBytes = await File.ReadAllBytesAsync(evidencePath);
        using var evidence = JsonDocument.Parse(evidenceBytes);
        Assert.Equal(
            approvalDocument.Sha256,
            evidence.RootElement.GetProperty("approvalEnvelopeSha256").GetString());
        Assert.True(evidence.RootElement.GetProperty("wasApplied").GetBoolean());
        Assert.Equal(
            approvalDocument.Approval.RecoveryId.ToString("D"),
            evidence.RootElement.GetProperty("recoveryId").GetString());
        Assert.Equal(
            LlmTokenReservationRecoveryProtocol.FormatTimestamp(appliedAt),
            evidence.RootElement.GetProperty("appliedAt").GetString());
        Assert.Equal(
            evidenceBytes,
            LlmTokenReservationRecoveryJson.SerializeEvidence(
                new LlmTokenReservationRecoveryEvidence(
                    LlmTokenReservationRecoveryProtocol.EvidenceSchemaVersion,
                    approvalDocument.Sha256,
                    true,
                    approvalDocument.Approval.RecoveryId,
                    appliedAt)));
        Assert.DoesNotContain("super-secret", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"status\":\"applied\"", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task Command_IdempotentDatabaseResultAlsoPublishesEvidence()
    {
        await using var directory = new TemporaryDirectory();
        var setup = await CreateProtectedApplySetupAsync(directory.Path);
        var evidencePath = System.IO.Path.Combine(directory.Path, "idempotent-evidence.json");
        var database = new StubDatabase(_ => Task.FromResult(
            new LlmTokenReservationRecoveryDatabaseResult(
                false,
                setup.ApprovalDocument.Approval.RecoveryId,
                Now)));
        var services = new LlmTokenReservationRecoveryCommandServices(
            new FixedTimeProvider(Now),
            name => setup.Environment.GetValueOrDefault(name),
            _ => database,
            new LlmTokenReservationRecoveryEvidencePublisher());
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await RunApplyAsync(
            setup.ApprovalPath,
            setup.ApprovalDocument.Sha256,
            setup.AttestationPath,
            evidencePath,
            services,
            output,
            error);

        Assert.Equal(LlmTokenReservationRecoveryCommand.SuccessExitCode, exitCode);
        Assert.Equal(1, database.CallCount);
        using var evidence = JsonDocument.Parse(await File.ReadAllBytesAsync(evidencePath));
        Assert.False(evidence.RootElement.GetProperty("wasApplied").GetBoolean());
        Assert.Contains("\"status\":\"idempotent\"", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }
    [Fact]
    public async Task EvidencePublisher_NeverOverwritesExistingEvidence()
    {
        await using var directory = new TemporaryDirectory();
        var path = System.IO.Path.Combine(directory.Path, "evidence.json");
        var publisher = new LlmTokenReservationRecoveryEvidencePublisher();
        var target = publisher.ValidateTarget(path);
        await File.WriteAllTextAsync(path, "original");
        var evidence = new LlmTokenReservationRecoveryEvidence(
            LlmTokenReservationRecoveryProtocol.EvidenceSchemaVersion,
            Hash('a'),
            true,
            Guid.NewGuid(),
            Now);

        var exception = await Assert.ThrowsAsync<
            LlmTokenReservationRecoveryEvidencePublicationException>(() =>
            publisher.PublishAsync(target, evidence, CancellationToken.None));

        Assert.Equal("EvidenceTargetAlreadyExists", exception.Code);
        Assert.Equal("original", await File.ReadAllTextAsync(path));
        Assert.Empty(Directory.EnumerateFiles(directory.Path, "*.tmp"));
    }

    [Fact]
    public async Task Command_PublicationFailureAfterCommitRequiresManualReconciliationAndNoRetry()
    {
        await using var directory = new TemporaryDirectory();
        var setup = await CreateProtectedApplySetupAsync(directory.Path);
        var database = new StubDatabase(_ => Task.FromResult(
            new LlmTokenReservationRecoveryDatabaseResult(
                false,
                setup.ApprovalDocument.Approval.RecoveryId,
                Now)));
        var publisher = new StubEvidencePublisher(
            _ => { },
            (_, _, _) => throw new LlmTokenReservationRecoveryEvidencePublicationException(
                "InjectedPublicationFailure"));
        var services = new LlmTokenReservationRecoveryCommandServices(
            new FixedTimeProvider(Now),
            name => setup.Environment.GetValueOrDefault(name),
            _ => database,
            publisher);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await RunApplyAsync(
            setup.ApprovalPath,
            setup.ApprovalDocument.Sha256,
            setup.AttestationPath,
            System.IO.Path.Combine(directory.Path, "evidence.json"),
            services,
            output,
            error);

        Assert.Equal(LlmTokenReservationRecoveryCommand.PublicationExitCode, exitCode);
        Assert.Equal(1, database.CallCount);
        Assert.Equal(1, publisher.PublishCount);
        Assert.Contains("database transaction succeeded", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("manual reconciliation required", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("do not retry", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, output.ToString());
    }

    [Fact]
    public void SqlCommand_UsesOnlyStoredProcedureAndWideExplicitInputParameters()
    {
        var approval = CreateApproval();
        using var connection = new SqlConnection();
        using var command = SqlServerLlmTokenReservationRecoveryDatabase.CreateCommand(
            connection,
            approval);

        Assert.Equal(CommandType.StoredProcedure, command.CommandType);
        Assert.Equal(
            LlmTokenReservationRecoveryProtocol.StoredProcedureName,
            command.CommandText);
        Assert.DoesNotContain("UPDATE", command.CommandText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("INSERT", command.CommandText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(26, command.Parameters.Count);
        Assert.All(
            command.Parameters.Cast<SqlParameter>(),
            parameter => Assert.Equal(ParameterDirection.Input, parameter.Direction));

        AssertParameter(command, "@HandlerVersion", SqlDbType.NVarChar, 256);
        AssertParameter(command, "@OperationInputHash", SqlDbType.VarChar, 128);
        AssertParameter(command, "@RequestHash", SqlDbType.VarChar, 128);
        AssertParameter(command, "@FailureClass", SqlDbType.NVarChar, 256);
        AssertParameter(command, "@ErrorCode", SqlDbType.NVarChar, 512);
        AssertParameter(command, "@ApprovalEvidenceSha256", SqlDbType.VarChar, 128);
        AssertParameter(command, "@ChangeTicketSha256", SqlDbType.VarChar, 128);
        AssertParameter(command, "@ActorSha256", SqlDbType.VarChar, 128);
        Assert.Equal((byte)7, ((SqlParameter)command.Parameters["@ApprovalIssuedAt"]).Scale);
        Assert.Equal((byte)7, ((SqlParameter)command.Parameters["@ApprovalExpiresAt"]).Scale);
    }

    [Fact]
    public async Task StoredProcedureResultProtocol_ExactSingleRowSingleResultPasses()
    {
        var approval = CreateApproval();
        using var reader = CreateResultReader(CreateValidResultTable(approval.RecoveryId));

        var result = await SqlServerLlmTokenReservationRecoveryDatabase.ReadResultAsync(
            reader,
            approval.RecoveryId);

        Assert.True(result.WasApplied);
        Assert.Equal(approval.RecoveryId, result.RecoveryId);
        Assert.Equal(Now, result.AppliedAt);
    }

    [Fact]
    public async Task StoredProcedureResultProtocol_NoRowFailsClosed()
    {
        var approval = CreateApproval();
        var table = CreateValidResultTable(approval.RecoveryId);
        table.Rows.Clear();
        using var reader = CreateResultReader(table);

        var exception = await Assert.ThrowsAsync<LlmTokenReservationRecoveryDatabaseException>(
            () => SqlServerLlmTokenReservationRecoveryDatabase.ReadResultAsync(
                reader,
                approval.RecoveryId));

        AssertDatabaseFailure(exception, "StoredProcedureReturnedNoResult");
    }

    [Fact]
    public async Task StoredProcedureResultProtocol_AdditionalRowFailsClosed()
    {
        var approval = CreateApproval();
        var table = CreateValidResultTable(approval.RecoveryId);
        table.Rows.Add(false, approval.RecoveryId, Now);
        using var reader = CreateResultReader(table);

        var exception = await Assert.ThrowsAsync<LlmTokenReservationRecoveryDatabaseException>(
            () => SqlServerLlmTokenReservationRecoveryDatabase.ReadResultAsync(
                reader,
                approval.RecoveryId));

        AssertDatabaseFailure(exception, "StoredProcedureReturnedAdditionalRow");
    }

    [Fact]
    public async Task StoredProcedureResultProtocol_AdditionalResultSetFailsClosed()
    {
        var approval = CreateApproval();
        using var reader = CreateResultReader(
            CreateValidResultTable(approval.RecoveryId),
            new DataTable("Unexpected"));

        var exception = await Assert.ThrowsAsync<LlmTokenReservationRecoveryDatabaseException>(
            () => SqlServerLlmTokenReservationRecoveryDatabase.ReadResultAsync(
                reader,
                approval.RecoveryId));

        AssertDatabaseFailure(exception, "StoredProcedureReturnedAdditionalResultSet");
    }

    [Fact]
    public async Task StoredProcedureResultProtocol_ExtraColumnFailsClosed()
    {
        var approval = CreateApproval();
        var table = CreateValidResultTable(approval.RecoveryId);
        table.Columns.Add("Unexpected", typeof(int));
        table.Rows[0]["Unexpected"] = 1;
        using var reader = CreateResultReader(table);

        var exception = await Assert.ThrowsAsync<LlmTokenReservationRecoveryDatabaseException>(
            () => SqlServerLlmTokenReservationRecoveryDatabase.ReadResultAsync(
                reader,
                approval.RecoveryId));

        AssertDatabaseFailure(exception, "StoredProcedureResultSchemaInvalid");
    }

    [Fact]
    public async Task StoredProcedureResultProtocol_ReorderedColumnsFailClosed()
    {
        var approval = CreateApproval();
        var table = new DataTable("RecoveryResult");
        table.Columns.Add("RecoveryId", typeof(Guid));
        table.Columns.Add("WasApplied", typeof(bool));
        table.Columns.Add("AppliedAt", typeof(DateTimeOffset));
        table.Rows.Add(approval.RecoveryId, true, Now);
        using var reader = CreateResultReader(table);

        var exception = await Assert.ThrowsAsync<LlmTokenReservationRecoveryDatabaseException>(
            () => SqlServerLlmTokenReservationRecoveryDatabase.ReadResultAsync(
                reader,
                approval.RecoveryId));

        AssertDatabaseFailure(exception, "StoredProcedureResultSchemaInvalid");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task StoredProcedureResultProtocol_NullValueFailsClosed(int nullOrdinal)
    {
        var approval = CreateApproval();
        var table = CreateValidResultTable(approval.RecoveryId);
        table.Rows[0][nullOrdinal] = DBNull.Value;
        using var reader = CreateResultReader(table);

        var exception = await Assert.ThrowsAsync<LlmTokenReservationRecoveryDatabaseException>(
            () => SqlServerLlmTokenReservationRecoveryDatabase.ReadResultAsync(
                reader,
                approval.RecoveryId));

        AssertDatabaseFailure(exception, "StoredProcedureResultInvalid");
    }

    [Fact]
    public async Task StoredProcedureResultProtocol_TypeDriftFailsClosed()
    {
        var approval = CreateApproval();
        var table = new DataTable("RecoveryResult");
        table.Columns.Add("WasApplied", typeof(int));
        table.Columns.Add("RecoveryId", typeof(string));
        table.Columns.Add("AppliedAt", typeof(DateTime));
        table.Rows.Add(1, approval.RecoveryId.ToString("D"), Now.UtcDateTime);
        using var reader = CreateResultReader(table);

        var exception = await Assert.ThrowsAsync<LlmTokenReservationRecoveryDatabaseException>(
            () => SqlServerLlmTokenReservationRecoveryDatabase.ReadResultAsync(
                reader,
                approval.RecoveryId));

        AssertDatabaseFailure(exception, "StoredProcedureResultSchemaInvalid");
    }

    [Fact]
    public async Task StoredProcedureResultProtocol_RecoveryIdentityMismatchFailsClosed()
    {
        var approval = CreateApproval();
        using var reader = CreateResultReader(CreateValidResultTable(Guid.NewGuid()));

        var exception = await Assert.ThrowsAsync<LlmTokenReservationRecoveryDatabaseException>(
            () => SqlServerLlmTokenReservationRecoveryDatabase.ReadResultAsync(
                reader,
                approval.RecoveryId));

        AssertDatabaseFailure(exception, "StoredProcedureRecoveryIdMismatch");
    }

    [Fact]
    public async Task StoredProcedureResultProtocol_DefaultAppliedAtFailsClosed()
    {
        var approval = CreateApproval();
        var table = CreateValidResultTable(approval.RecoveryId);
        table.Rows[0]["AppliedAt"] = default(DateTimeOffset);
        using var reader = CreateResultReader(table);

        var exception = await Assert.ThrowsAsync<LlmTokenReservationRecoveryDatabaseException>(
            () => SqlServerLlmTokenReservationRecoveryDatabase.ReadResultAsync(
                reader,
                approval.RecoveryId));

        AssertDatabaseFailure(exception, "StoredProcedureResultInvalid");
    }

    [Theory]
    [InlineData(51356)]
    [InlineData(51357)]
    [InlineData(51358)]
    [InlineData(51359)]
    [InlineData(51360)]
    public void SqlFailureClassification_EnvelopeAndApprovalWindowRejectionsArePolicy(
        int errorNumber)
    {
        var exception =
            SqlServerLlmTokenReservationRecoveryDatabase.ClassifySqlFailure(errorNumber);

        Assert.Equal(
            LlmTokenReservationRecoveryDatabaseFailureKind.Policy,
            exception.FailureKind);
        Assert.Equal($"StoredProcedurePolicy{errorNumber}", exception.Code);
    }

    [Theory]
    [InlineData(51361)]
    [InlineData(51362)]
    [InlineData(51363)]
    [InlineData(51364)]
    [InlineData(51365)]
    [InlineData(51366)]
    [InlineData(51367)]
    [InlineData(51368)]
    public void SqlFailureClassification_LedgerStateRejectionsAreConflict(int errorNumber)
    {
        var exception =
            SqlServerLlmTokenReservationRecoveryDatabase.ClassifySqlFailure(errorNumber);

        Assert.Equal(
            LlmTokenReservationRecoveryDatabaseFailureKind.Conflict,
            exception.FailureKind);
        Assert.Equal($"StoredProcedureConflict{errorNumber}", exception.Code);
    }

    [Theory]
    [InlineData(1205)]
    [InlineData(51350)]
    [InlineData(51355)]
    public void SqlFailureClassification_OtherSqlFailuresRemainDatabaseErrors(int errorNumber)
    {
        var exception =
            SqlServerLlmTokenReservationRecoveryDatabase.ClassifySqlFailure(errorNumber);

        Assert.Equal(
            LlmTokenReservationRecoveryDatabaseFailureKind.Database,
            exception.FailureKind);
        Assert.Equal("DatabaseOperationFailed", exception.Code);
    }

    [Fact]
    public async Task Command_MissingApprovalSourceUsesSourceExitCode()
    {
        await using var directory = new TemporaryDirectory();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var missingPath = System.IO.Path.Combine(directory.Path, "missing-approval.json");

        var exitCode = await LlmTokenReservationRecoveryCommand.RunAsync(
            [
                "--approval-envelope", missingPath,
                "--approval-envelope-sha256", Hash('a')
            ],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(LlmTokenReservationRecoveryCommand.SourceExitCode, exitCode);
        Assert.Contains("source_error", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, output.ToString());
    }
    [Fact]
    public async Task Command_ExitCodesAreStableAndSeparated()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = await LlmTokenReservationRecoveryCommand.RunAsync(
            [],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(2, LlmTokenReservationRecoveryCommand.UsageExitCode);
        Assert.Equal(3, LlmTokenReservationRecoveryCommand.SourceExitCode);
        Assert.Equal(4, LlmTokenReservationRecoveryCommand.ConflictExitCode);
        Assert.Equal(5, LlmTokenReservationRecoveryCommand.PolicyExitCode);
        Assert.Equal(6, LlmTokenReservationRecoveryCommand.DatabaseExitCode);
        Assert.Equal(7, LlmTokenReservationRecoveryCommand.PublicationExitCode);
        Assert.Equal(LlmTokenReservationRecoveryCommand.UsageExitCode, exitCode);
    }

    [Fact]
    public async Task Command_PolicyConflictAndDatabaseFailuresUseDifferentExitCodes()
    {
        await using var directory = new TemporaryDirectory();
        var setup = await CreateProtectedApplySetupAsync(directory.Path);

        var policyFailure = await RunWithDatabaseFailureAsync(
            setup,
            directory.Path,
            new LlmTokenReservationRecoveryDatabaseException(
                LlmTokenReservationRecoveryDatabaseFailureKind.Policy,
                "InjectedPolicyFailure"));
        var conflictFailure = await RunWithDatabaseFailureAsync(
            setup,
            directory.Path,
            new LlmTokenReservationRecoveryDatabaseException(
                LlmTokenReservationRecoveryDatabaseFailureKind.Conflict,
                "InjectedConflict"));
        var databaseFailure = await RunWithDatabaseFailureAsync(
            setup,
            directory.Path,
            new LlmTokenReservationRecoveryDatabaseException(
                LlmTokenReservationRecoveryDatabaseFailureKind.Database,
                "InjectedDatabaseFailure"));

        Assert.Equal(LlmTokenReservationRecoveryCommand.PolicyExitCode, policyFailure.ExitCode);
        Assert.Contains("policy_error", policyFailure.Error, StringComparison.Ordinal);
        Assert.Equal(LlmTokenReservationRecoveryCommand.ConflictExitCode, conflictFailure.ExitCode);
        Assert.Contains("conflict_error", conflictFailure.Error, StringComparison.Ordinal);
        Assert.Equal(LlmTokenReservationRecoveryCommand.DatabaseExitCode, databaseFailure.ExitCode);
        Assert.Contains("database_error", databaseFailure.Error, StringComparison.Ordinal);
    }

    private static async Task<RecoveryInputException> LoadInvalidApprovalAsync(
        LlmTokenReservationRecoveryApproval approval)
    {
        await using var directory = new TemporaryDirectory();
        var (path, sha256) = await WriteApprovalAsync(directory.Path, approval);
        return await Assert.ThrowsAsync<RecoveryInputException>(() =>
            LlmTokenReservationRecoveryJson.LoadApprovalAsync(
                path,
                sha256,
                Now,
                CancellationToken.None));
    }

    private static DataTable CreateValidResultTable(
        Guid recoveryId,
        DateTimeOffset? appliedAt = null)
    {
        var table = new DataTable("RecoveryResult");
        table.Columns.Add("WasApplied", typeof(bool));
        table.Columns.Add("RecoveryId", typeof(Guid));
        table.Columns.Add("AppliedAt", typeof(DateTimeOffset));
        table.Rows.Add(true, recoveryId, appliedAt ?? Now);
        return table;
    }

    private static DataTableReader CreateResultReader(params DataTable[] tables) => new(tables);

    private static void AssertDatabaseFailure(
        LlmTokenReservationRecoveryDatabaseException exception,
        string expectedCode)
    {
        Assert.Equal(LlmTokenReservationRecoveryDatabaseFailureKind.Database, exception.FailureKind);
        Assert.Equal(expectedCode, exception.Code);
    }

    private static LlmTokenReservationRecoveryApproval CreateApproval() => new(
        LlmTokenReservationRecoveryProtocol.ApprovalSchemaVersion,
        LlmTokenReservationRecoveryProtocol.RecoveryContractVersion,
        LlmTokenReservationRecoveryProtocol.TransportVersion,
        LlmTokenReservationRecoveryProtocol.HandlerVersion,
        LlmTokenReservationRecoveryProtocol.ReplayManifestSha256,
        Guid.Parse("11111111-1111-4111-8111-111111111111"),
        Guid.Parse("22222222-2222-4222-8222-222222222222"),
        Guid.Parse("33333333-3333-4333-8333-333333333333"),
        1,
        Hash('a'),
        Hash('b'),
        41,
        43,
        4,
        6,
        10,
        20,
        30,
        50,
        16,
        24,
        40,
        "local_request_buffer_admission",
        "request_buffer_unavailable",
        Hash('c'),
        Hash('d'),
        Hash('e'),
        Now.AddMinutes(-5),
        Now.AddHours(1));

    private static LlmTokenReservationRecoveryApprovalDocument CreateApprovalDocument()
    {
        var approval = CreateApproval();
        var bytes = LlmTokenReservationRecoveryJson.SerializeApproval(approval);
        return new(
            approval,
            LlmTokenReservationRecoveryProtocol.ComputeSha256Hex(bytes),
            bytes);
    }

    private static LlmTokenReservationRecoveryPublisherAttestation CreatePublisherAttestation(
        LlmTokenReservationRecoveryApprovalDocument approvalDocument,
        string publisher,
        byte[] key)
    {
        var attestation = new LlmTokenReservationRecoveryPublisherAttestation(
            LlmTokenReservationRecoveryProtocol.PublisherAttestationSchemaVersion,
            publisher,
            "example/coding-agent",
            "example/coding-agent/.github/workflows/recover.yml@refs/heads/main",
            Hash('9'),
            123456789,
            2,
            "production-token-recovery",
            approvalDocument.Sha256,
            approvalDocument.Approval.RecoveryId,
            Now.AddMinutes(-1),
            Now.AddMinutes(5),
            Hash('0'));
        return attestation with
        {
            MacSha256 = LlmTokenReservationRecoveryJson.ComputePublisherMacSha256(
                attestation,
                key)
        };
    }

    private static Dictionary<string, string> CreateTrustedEnvironment(byte[] key) => new()
    {
        [LlmTokenReservationRecoveryProtocol.PublisherHmacKeyEnvironmentVariable] =
            Convert.ToBase64String(key),
        [LlmTokenReservationRecoveryProtocol.TrustedRepositoryEnvironmentVariable] =
            "example/coding-agent",
        [LlmTokenReservationRecoveryProtocol.TrustedWorkflowRefEnvironmentVariable] =
            "example/coding-agent/.github/workflows/recover.yml@refs/heads/main",
        [LlmTokenReservationRecoveryProtocol.TrustedEnvironmentEnvironmentVariable] =
            "production-token-recovery"
    };

    private static async Task<(string Path, string Sha256)> WriteApprovalAsync(
        string directory,
        LlmTokenReservationRecoveryApproval approval)
    {
        var bytes = LlmTokenReservationRecoveryJson.SerializeApproval(approval);
        var path = System.IO.Path.Combine(directory, $"approval-{Guid.NewGuid():N}.json");
        await File.WriteAllBytesAsync(path, bytes);
        return (path, LlmTokenReservationRecoveryProtocol.ComputeSha256Hex(bytes));
    }

    private static async Task<ProtectedApplySetup> CreateProtectedApplySetupAsync(string directory)
    {
        var key = Enumerable.Range(70, 32).Select(value => (byte)value).ToArray();
        var approvalDocument = CreateApprovalDocument();
        var approvalPath = System.IO.Path.Combine(directory, $"approval-{Guid.NewGuid():N}.json");
        await File.WriteAllBytesAsync(approvalPath, approvalDocument.CanonicalBytes);
        var attestation = CreatePublisherAttestation(
            approvalDocument,
            LlmTokenReservationRecoveryProtocol.ProtectedWorkflowPublisher,
            key);
        var attestationPath = System.IO.Path.Combine(
            directory,
            $"publisher-{Guid.NewGuid():N}.json");
        await File.WriteAllBytesAsync(
            attestationPath,
            LlmTokenReservationRecoveryJson.SerializePublisherAttestation(attestation));
        var environment = CreateTrustedEnvironment(key);
        environment[LlmTokenReservationRecoveryProtocol.ConnectionStringEnvironmentVariable] =
            "Server=not-printed;Password=not-printed;";
        return new(approvalDocument, approvalPath, attestationPath, environment);
    }

    private static Task<int> RunApplyAsync(
        string approvalPath,
        string approvalSha256,
        string attestationPath,
        string evidencePath,
        LlmTokenReservationRecoveryCommandServices services,
        TextWriter output,
        TextWriter error) =>
        LlmTokenReservationRecoveryCommand.RunAsync(
            [
                "--approval-envelope", approvalPath,
                "--approval-envelope-sha256", approvalSha256,
                "--publisher-attestation", attestationPath,
                "--apply",
                "--evidence", evidencePath
            ],
            output,
            error,
            services,
            CancellationToken.None);

    private static async Task<(int ExitCode, string Error)> RunWithDatabaseFailureAsync(
        ProtectedApplySetup setup,
        string directory,
        LlmTokenReservationRecoveryDatabaseException exception)
    {
        var database = new StubDatabase(_ => Task.FromException<
            LlmTokenReservationRecoveryDatabaseResult>(exception));
        var services = new LlmTokenReservationRecoveryCommandServices(
            new FixedTimeProvider(Now),
            name => setup.Environment.GetValueOrDefault(name),
            _ => database,
            new LlmTokenReservationRecoveryEvidencePublisher());
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = await RunApplyAsync(
            setup.ApprovalPath,
            setup.ApprovalDocument.Sha256,
            setup.AttestationPath,
            System.IO.Path.Combine(directory, $"evidence-{Guid.NewGuid():N}.json"),
            services,
            output,
            error);
        return (exitCode, error.ToString());
    }

    private static void AssertParameter(
        SqlCommand command,
        string name,
        SqlDbType type,
        int size)
    {
        var parameter = (SqlParameter)command.Parameters[name];
        Assert.Equal(type, parameter.SqlDbType);
        Assert.Equal(size, parameter.Size);
        Assert.Equal(ParameterDirection.Input, parameter.Direction);
    }

    private static string Hash(char value) => new(value, 64);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubDatabase(
        Func<LlmTokenReservationRecoveryApproval,
            Task<LlmTokenReservationRecoveryDatabaseResult>> apply) :
        ILlmTokenReservationRecoveryDatabase
    {
        public int CallCount { get; private set; }

        public Task<LlmTokenReservationRecoveryDatabaseResult> ApplyAsync(
            LlmTokenReservationRecoveryApproval approval,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return apply(approval);
        }
    }

    private sealed class StubEvidencePublisher(
        Action<string> validate,
        Func<string, LlmTokenReservationRecoveryEvidence, CancellationToken, Task> publish) :
        ILlmTokenReservationRecoveryEvidencePublisher
    {
        public int PublishCount { get; private set; }

        public LlmTokenReservationRecoveryEvidenceTarget ValidateTarget(string path)
        {
            validate(path);
            return new(
                path,
                System.IO.Path.GetDirectoryName(path)!,
                default);
        }

        public Task PublishAsync(
            LlmTokenReservationRecoveryEvidenceTarget target,
            LlmTokenReservationRecoveryEvidence evidence,
            CancellationToken cancellationToken)
        {
            PublishCount++;
            return publish(target.FullPath, evidence, cancellationToken);
        }
    }

    private sealed record ProtectedApplySetup(
        LlmTokenReservationRecoveryApprovalDocument ApprovalDocument,
        string ApprovalPath,
        string AttestationPath,
        Dictionary<string, string> Environment);

    private sealed class TemporaryDirectorySync : IDisposable
    {
        internal TemporaryDirectorySync()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"coding-agent-token-recovery-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        internal string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }

    private sealed class TemporaryDirectory : IAsyncDisposable
    {
        internal TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"coding-agent-token-recovery-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        internal string Path { get; }

        public ValueTask DisposeAsync()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
