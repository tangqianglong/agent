using System.Data;
using System.Diagnostics;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.CommitRetentionRecovery;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.UnitTests;

public sealed class CommitRetentionRecoveryTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 8, 28, 6, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Protocol_ReplayTupleAndStoredProceduresArePinnedExactly()
    {
        Assert.Equal("openai-transport/v8", CommitRetentionRecoveryProtocol.TransportVersion);
        Assert.Equal("semantic-kernel-json/v10", CommitRetentionRecoveryProtocol.HandlerVersion);
        Assert.Equal(
            "bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec",
            CommitRetentionRecoveryProtocol.ReplayManifestSha256);
        Assert.Equal(
            "agent.GetRetainedGitReferenceForRecovery",
            CommitRetentionRecoveryProtocol.GetStoredProcedureName);
        Assert.Equal(
            "agent.RecordRetainedGitReferenceRecovery",
            CommitRetentionRecoveryProtocol.RecordStoredProcedureName);
    }

    [Fact]
    public async Task Approval_CanonicalRoundTripBindsRawAndCanonicalSha256()
    {
        await using var directory = new TemporaryDirectory();
        var approval = CreateApproval();
        var (path, sha256) = await WriteApprovalAsync(directory.Path, approval);

        var document = await CommitRetentionRecoveryJson.LoadApprovalAsync(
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
    public async Task Approval_TrailingNewlineIsRejectedAsNonCanonical()
    {
        await using var directory = new TemporaryDirectory();
        var canonical = CommitRetentionRecoveryJson.SerializeApproval(CreateApproval());
        var nonCanonical = canonical.Concat([(byte)'\n']).ToArray();
        var path = Path.Combine(directory.Path, "approval.json");
        await File.WriteAllBytesAsync(path, nonCanonical);

        var exception = await Assert.ThrowsAsync<RecoveryInputException>(() =>
            CommitRetentionRecoveryJson.LoadApprovalAsync(
                path,
                CommitRetentionRecoveryProtocol.ComputeSha256Hex(nonCanonical),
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
            CommitRetentionRecoveryJson.LoadApprovalAsync(
                path,
                Hash('f'),
                Now,
                CancellationToken.None));

        Assert.Equal(RecoveryInputFailureKind.Conflict, exception.FailureKind);
        Assert.Equal("ApprovalEnvelopeSha256Mismatch", exception.Code);
    }

    [Fact]
    public async Task Approval_ExpiredAtCurrentInstantIsConflict()
    {
        await using var directory = new TemporaryDirectory();
        var approval = CreateApproval() with
        {
            ApprovalIssuedAt = Now.AddMinutes(-5),
            ApprovalExpiresAt = Now
        };
        var (path, sha256) = await WriteApprovalAsync(directory.Path, approval);

        var exception = await Assert.ThrowsAsync<RecoveryInputException>(() =>
            CommitRetentionRecoveryJson.LoadApprovalAsync(
                path,
                sha256,
                Now,
                CancellationToken.None));

        Assert.Equal(RecoveryInputFailureKind.Conflict, exception.FailureKind);
        Assert.Equal("ApprovalExpiredOrInvalid", exception.Code);
    }

    [Fact]
    public void PublisherPolicy_LocalPublisherIsNeverTrusted()
    {
        var approval = CreateApprovalDocument();
        var local = CreatePublisherAttestation(
            approval,
            CommitRetentionRecoveryProtocol.LocalPublisher,
            new byte[32]);

        var decision = CommitRetentionRecoveryPublisherPolicy.Authorize(
            local,
            approval,
            Now,
            _ => throw new InvalidOperationException("Local publisher must not read trust config."));

        Assert.False(decision.IsAuthorized);
        Assert.Equal("LocalPublisherNotTrusted", decision.Code);
    }

    [Fact]
    public void PublisherPolicy_ValidProtectedWorkflowHmacIsAuthorized()
    {
        var key = Enumerable.Range(1, 32).Select(value => (byte)value).ToArray();
        var approval = CreateApprovalDocument();
        var attestation = CreatePublisherAttestation(
            approval,
            CommitRetentionRecoveryProtocol.ProtectedWorkflowPublisher,
            key);
        var environment = CreateTrustedEnvironment(key);

        var decision = CommitRetentionRecoveryPublisherPolicy.Authorize(
            attestation,
            approval,
            Now,
            name => environment.GetValueOrDefault(name));

        Assert.True(decision.IsAuthorized);
        Assert.Equal("ProtectedWorkflowPublisherAuthorized", decision.Code);
    }

    [Theory]
    [InlineData("repository")]
    [InlineData("workflow")]
    [InlineData("environment")]
    public void PublisherPolicy_HmacBindsRepositoryWorkflowAndEnvironment(string claim)
    {
        var key = Enumerable.Range(40, 32).Select(value => (byte)value).ToArray();
        var approval = CreateApprovalDocument();
        var signed = CreatePublisherAttestation(
            approval,
            CommitRetentionRecoveryProtocol.ProtectedWorkflowPublisher,
            key);
        var environment = CreateTrustedEnvironment(key);
        var tampered = claim switch
        {
            "repository" => signed with { Repository = "example/other-repository" },
            "workflow" => signed with
            {
                WorkflowRef = "example/coding-agent/.github/workflows/other.yml@refs/heads/main"
            },
            _ => signed with { ProtectedEnvironment = "other-production-environment" }
        };
        environment[claim switch
        {
            "repository" => CommitRetentionRecoveryProtocol.TrustedRepositoryEnvironmentVariable,
            "workflow" => CommitRetentionRecoveryProtocol.TrustedWorkflowRefEnvironmentVariable,
            _ => CommitRetentionRecoveryProtocol.TrustedEnvironmentEnvironmentVariable
        }] = claim switch
        {
            "repository" => tampered.Repository,
            "workflow" => tampered.WorkflowRef,
            _ => tampered.ProtectedEnvironment
        };

        var decision = CommitRetentionRecoveryPublisherPolicy.Authorize(
            tampered,
            approval,
            Now,
            name => environment.GetValueOrDefault(name));

        Assert.False(decision.IsAuthorized);
        Assert.Equal("PublisherAttestationMacInvalid", decision.Code);
    }

    [Fact]
    public async Task Command_DryRunDoesNotReadConnectionOrTouchDatabaseGitOrEvidencePublisher()
    {
        await using var directory = new TemporaryDirectory();
        var fixture = await CreateCommandFixtureAsync(
            directory.Path,
            RepositoryPathIdentity.Compute(directory.Path));
        var environmentReads = new List<string>();
        var services = new CommitRetentionRecoveryCommandServices(
            new FixedTimeProvider(Now),
            name =>
            {
                environmentReads.Add(name);
                return null;
            },
            _ => throw new InvalidOperationException("Dry-run must not create a database."),
            _ => throw new InvalidOperationException("Dry-run must not create Git."),
            new ThrowingEvidencePublisher());
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await RunCommandAsync(fixture, services, output, error);

        Assert.Equal(CommitRetentionRecoveryCommand.SuccessExitCode, exitCode);
        Assert.Empty(environmentReads);
        Assert.Contains("\"mode\":\"dry-run\"", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"databaseCalled\":false", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"gitCalled\":false", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task Command_RepositoryIdentityMismatchFailsBeforeExternalDependencies()
    {
        await using var directory = new TemporaryDirectory();
        var fixture = await CreateCommandFixtureAsync(directory.Path, Hash('e'));
        var services = new CommitRetentionRecoveryCommandServices(
            new FixedTimeProvider(Now),
            _ => throw new InvalidOperationException("Identity mismatch must not read environment."),
            _ => throw new InvalidOperationException("Identity mismatch must not create DB."),
            _ => throw new InvalidOperationException("Identity mismatch must not create Git."),
            new ThrowingEvidencePublisher());
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await RunCommandAsync(fixture, services, output, error);

        Assert.Equal(CommitRetentionRecoveryCommand.ConflictExitCode, exitCode);
        Assert.Contains("RepositoryIdentityMismatch", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, output.ToString());
    }

    [Theory]
    [InlineData("freeze", "AdmissionFreezeEvidenceSha256Mismatch")]
    [InlineData("drain", "WorkerDrainEvidenceSha256Mismatch")]
    [InlineData("fence", "WorkerFenceEvidenceSha256Mismatch")]
    public async Task Command_FreezeDrainAndFenceHashesFailClosed(
        string evidence,
        string expectedCode)
    {
        await using var directory = new TemporaryDirectory();
        var fixture = await CreateCommandFixtureAsync(
            directory.Path,
            RepositoryPathIdentity.Compute(directory.Path));
        var path = evidence switch
        {
            "freeze" => fixture.FreezePath,
            "drain" => fixture.DrainPath,
            _ => fixture.FencePath
        };
        await File.WriteAllTextAsync(path, "tampered");
        var services = new CommitRetentionRecoveryCommandServices(
            new FixedTimeProvider(Now),
            _ => null,
            _ => throw new InvalidOperationException("Hash mismatch must not create DB."),
            _ => throw new InvalidOperationException("Hash mismatch must not create Git."),
            new ThrowingEvidencePublisher());
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await RunCommandAsync(fixture, services, output, error);

        Assert.Equal(CommitRetentionRecoveryCommand.ConflictExitCode, exitCode);
        Assert.Contains(expectedCode, error.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, output.ToString());
    }

    [Fact]
    public async Task Reconcile_MissingReferenceCompletesWithoutDelete()
    {
        var git = new StubGit();
        git.Inspections.Enqueue(Inspection(GitInspectionStatus.Missing));

        var result = await CommitRetentionRecoveryCommand.ReconcileAsync(
            git,
            "repository",
            CreateApproval(),
            CancellationToken.None);

        Assert.True(result.Completed);
        Assert.Equal("reference-already-missing", result.OutcomeCode);
        Assert.Equal(CommitRetentionRecoveryDeleteStatus.NotAttempted, result.DeleteStatus);
        Assert.Equal(0, git.DeleteCalls);
    }

    [Fact]
    public async Task Reconcile_CompareDeleteRequiresMissingAfterInspection()
    {
        var approval = CreateApproval();
        var git = new StubGit
        {
            DeleteResult = Update(GitReferenceUpdateStatus.Updated)
        };
        git.Inspections.Enqueue(Inspection(GitInspectionStatus.Found, approval.ExpectedObjectId));
        git.Inspections.Enqueue(Inspection(GitInspectionStatus.Missing));

        var result = await CommitRetentionRecoveryCommand.ReconcileAsync(
            git,
            "repository",
            approval,
            CancellationToken.None);

        Assert.True(result.Completed);
        Assert.Equal("reference-deleted", result.OutcomeCode);
        Assert.Equal(CommitRetentionRecoveryDeleteStatus.Updated, result.DeleteStatus);
        Assert.Equal(1, git.DeleteCalls);
        Assert.Equal(2, git.InspectCalls);
    }

    [Fact]
    public async Task Reconcile_MovedReferenceIsRetainedWithoutDelete()
    {
        var git = new StubGit();
        git.Inspections.Enqueue(Inspection(GitInspectionStatus.Found, Hash('c')));

        var result = await CommitRetentionRecoveryCommand.ReconcileAsync(
            git,
            "repository",
            CreateApproval(),
            CancellationToken.None);

        Assert.False(result.Completed);
        Assert.Equal("reference-moved", result.OutcomeCode);
        Assert.Equal(Hash('c'), result.BeforeObjectId);
        Assert.Equal(0, git.DeleteCalls);
    }

    [Fact]
    public async Task Reconcile_IndeterminateDeleteAndFailedVerificationRemainIncomplete()
    {
        var approval = CreateApproval();
        var git = new StubGit
        {
            DeleteResult = Update(GitReferenceUpdateStatus.Indeterminate)
        };
        git.Inspections.Enqueue(Inspection(GitInspectionStatus.Found, approval.ExpectedObjectId));
        git.Inspections.Enqueue(Inspection(GitInspectionStatus.Failed));

        var result = await CommitRetentionRecoveryCommand.ReconcileAsync(
            git,
            "repository",
            approval,
            CancellationToken.None);

        Assert.False(result.Completed);
        Assert.Equal("delete-outcome-indeterminate", result.OutcomeCode);
        Assert.Equal(CommitRetentionRecoveryObservationStatus.Failed, result.AfterStatus);
        Assert.Equal(CommitRetentionRecoveryDeleteStatus.Indeterminate, result.DeleteStatus);
    }

    [Fact]
    public async Task Command_ExistingRecoveryIdSkipsMutationAndRepublishesEvidence()
    {
        await using var directory = new TemporaryDirectory();
        var fixture = await CreateCommandFixtureAsync(
            directory.Path,
            RepositoryPathIdentity.Compute(directory.Path));
        var key = Enumerable.Range(80, 32).Select(value => (byte)value).ToArray();
        var attestation = CreatePublisherAttestation(
            fixture.ApprovalDocument,
            CommitRetentionRecoveryProtocol.ProtectedWorkflowPublisher,
            key);
        var attestationPath = Path.Combine(directory.Path, "publisher.json");
        await File.WriteAllBytesAsync(
            attestationPath,
            CommitRetentionRecoveryJson.SerializePublisherAttestation(attestation));
        var environment = CreateTrustedEnvironment(key);
        environment[CommitRetentionRecoveryProtocol.ConnectionStringEnvironmentVariable] =
            "Server=not-used;Password=not-used;";
        var observation = new CommitRetentionRecoveryObservation(
            CommitRetentionRecoveryObservationStatus.Missing,
            null,
            CommitRetentionRecoveryDeleteStatus.NotAttempted,
            CommitRetentionRecoveryObservationStatus.Missing,
            null,
            "reference-already-missing",
            true);
        var existing = new CommitRetentionRecoveryDatabaseResult(
            false,
            fixture.ApprovalDocument.Approval.RecoveryId,
            fixture.ApprovalDocument.Approval.RetentionId,
            fixture.ApprovalDocument.Approval.ExpectedRevision + 1,
            4,
            Now.AddMinutes(-1),
            observation);
        var session = new StubSession();
        var database = new StubDatabase(new(session, existing));
        var git = new StubGit { RepositoryRoot = directory.Path };
        var publisher = new StubEvidencePublisher();
        var services = new CommitRetentionRecoveryCommandServices(
            new FixedTimeProvider(Now),
            name => environment.GetValueOrDefault(name),
            _ => database,
            _ => git,
            publisher);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await RunCommandAsync(
            fixture,
            services,
            output,
            error,
            apply: true,
            attestationPath,
            Path.Combine(directory.Path, "recovery-evidence.json"));

        Assert.Equal(CommitRetentionRecoveryCommand.SuccessExitCode, exitCode);
        Assert.Equal(1, database.OpenCalls);
        Assert.Equal(1, git.RepositoryRootCalls);
        Assert.Equal(0, git.SafetyCalls);
        Assert.Equal(0, git.InspectCalls);
        Assert.Equal(0, git.DeleteCalls);
        Assert.Equal(0, session.RecordCalls);
        Assert.Equal(1, publisher.ValidateCalls);
        Assert.Equal(1, publisher.PublishCalls);
        Assert.Equal(existing.RecoveryId, publisher.PublishedEvidence!.RecoveryId);
        Assert.Contains("\"evidencePublished\":true", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task EvidencePublisher_ExclusivePublicationDoesNotOverwriteCompetitor()
    {
        await using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "evidence.json");
        var publisher = new CommitRetentionRecoveryEvidencePublisher();
        var target = publisher.ValidateTarget(path);
        await File.WriteAllTextAsync(path, "competitor-owned");

        var exception = await Assert.ThrowsAsync<
            CommitRetentionRecoveryEvidencePublicationException>(() =>
                publisher.PublishAsync(target, CreateEvidence(), CancellationToken.None));

        Assert.Equal("EvidenceTargetAlreadyExists", exception.Code);
        Assert.Equal("competitor-owned", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public void SqlApprovalParametersAreExactAndBindSourceLockResource()
    {
        var approval = CreateApproval();
        using var command = new SqlCommand();

        SqlServerCommitRetentionRecoveryDatabase.AddApprovalParameters(
            command,
            approval,
            Hash('9'));

        string[] expectedNames =
        [
            "@RecoveryId",
            "@RetentionId",
            "@ExpectedRevision",
            "@JobId",
            "@RunId",
            "@RunAttemptId",
            "@WorkspaceId",
            "@WorkspaceGeneration",
            "@RepositoryIdentity",
            "@SourceLockIdentity",
            "@SourceLockResource",
            "@ReferenceName",
            "@ExpectedObjectId",
            "@ExpectedAdmissionControlVersion",
            "@RecoveryContractVersion",
            "@TransportVersion",
            "@HandlerVersion",
            "@ReplayManifestSha256",
            "@ApprovalEnvelopeSha256",
            "@AdmissionFreezeEvidenceSha256",
            "@WorkerDrainEvidenceSha256",
            "@WorkerFenceEvidenceSha256",
            "@ApprovalEvidenceSha256",
            "@ChangeTicketSha256",
            "@ActorSha256",
            "@ApprovalIssuedAt",
            "@ApprovalExpiresAt"
        ];
        var actualNames = command.Parameters
            .Cast<SqlParameter>()
            .Select(parameter => parameter.ParameterName)
            .ToArray();

        Assert.Equal(27, command.Parameters.Count);
        Assert.Equal(expectedNames, actualNames);
        var sourceLock = Assert.IsType<SqlParameter>(command.Parameters["@SourceLockResource"]);
        Assert.Equal(SqlDbType.NVarChar, sourceLock.SqlDbType);
        Assert.Equal(255, sourceLock.Size);
        Assert.Equal(ParameterDirection.Input, sourceLock.Direction);
        Assert.Equal(
            SourceMutationLockResource.CreateExplicit(approval.SourceLockIdentity),
            sourceLock.Value);
    }

    [Fact]
    public async Task RestrictedGitShell_AllowsOnlyReviewedArgumentShapes()
    {
        await using var directory = new TemporaryDirectory();
        var shell = new CommitRetentionRecoveryGitShell(directory.Path);
        var environment = CreateGitEnvironment(directory.Path);
        ShellCommand[] allowed =
        [
            GitCommand(directory.Path, environment, "rev-parse", "--show-toplevel"),
            GitCommand(directory.Path, environment, "rev-parse", "--git-common-dir"),
            GitCommand(directory.Path, environment,
                "ls-tree", "-z", "--name-only", "HEAD", "--", ".gitattributes"),
            GitCommand(directory.Path, environment,
                "grep", "-I", "-n", "-E", "pattern", "HEAD", "--",
                ".gitattributes", "README.md"),
            GitCommand(directory.Path, environment,
                "show-ref", "--verify", "--quiet", "refs/heads/recovery"),
            GitCommand(directory.Path, environment,
                "show-ref", "--verify", "--hash", "refs/heads/recovery"),
            GitCommand(directory.Path, environment,
                "update-ref", "-d", "refs/heads/recovery", Hash('b'))
        ];

        foreach (var command in allowed)
        {
            var result = await shell.ExecuteAsync(command, CancellationToken.None);
            Assert.NotEqual(CommandExecutionStatus.Rejected, result.Status);
        }

        ShellCommand[] rejected =
        [
            GitCommand(directory.Path, environment,
                "ls-tree", "-z", "--name-only", "HEAD", "--"),
            GitCommand(directory.Path, environment,
                "grep", "-I", "-n", "-E", "pattern", "HEAD", "--", ".gitattributes"),
            new("git", ["rev-parse", "--show-toplevel"], directory.Path,
                EnvironmentVariables: environment, ClearInheritedEnvironment: false),
            GitCommand(Path.GetDirectoryName(directory.Path)!, environment,
                "rev-parse", "--show-toplevel"),
            GitCommand(directory.Path, environment, "rev-parse", "--show-toplevel\nstatus"),
            GitCommand(directory.Path, environment, "status")
        ];

        foreach (var command in rejected)
        {
            var result = await shell.ExecuteAsync(command, CancellationToken.None);
            Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        }
    }

    [Fact]
    public async Task RestrictedGitShell_DrainsOversizedOutputAndFailsClosed()
    {
        await using var directory = new TemporaryDirectory();
        Assert.Equal(0, await RunGitProcessAsync(directory.Path, "init"));
        await File.WriteAllTextAsync(
            Path.Combine(directory.Path, ".gitattributes"),
            string.Concat(Enumerable.Repeat("x\n", 20_000)));
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "README.md"), "bounded\n");
        Assert.Equal(0, await RunGitProcessAsync(directory.Path, "add", ".gitattributes", "README.md"));
        Assert.Equal(0, await RunGitProcessAsync(
            directory.Path,
            "-c", "user.name=Recovery Test",
            "-c", "user.email=recovery@example.invalid",
            "commit", "-m", "oversized grep fixture"));
        var shell = new CommitRetentionRecoveryGitShell(directory.Path);
        var command = GitCommand(
            directory.Path,
            CreateGitEnvironment(directory.Path),
            "grep", "-I", "-n", "-E", "x", "HEAD", "--",
            ".gitattributes", "README.md");

        var result = await shell.ExecuteAsync(command, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(25));

        Assert.Equal(CommandExecutionStatus.Failed, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.StandardOutput);
        Assert.Equal("Git command output exceeded the recovery bound.", result.StandardError);
    }

    private static CommitRetentionRecoveryApproval CreateApproval(
        string? repositoryIdentity = null,
        string? admissionFreezeEvidenceSha256 = null,
        string? workerDrainEvidenceSha256 = null,
        string? workerFenceEvidenceSha256 = null) => new(
        CommitRetentionRecoveryProtocol.ApprovalSchemaVersion,
        CommitRetentionRecoveryProtocol.RecoveryContractVersion,
        CommitRetentionRecoveryProtocol.TransportVersion,
        CommitRetentionRecoveryProtocol.HandlerVersion,
        CommitRetentionRecoveryProtocol.ReplayManifestSha256,
        Guid.Parse("11111111-1111-4111-8111-111111111111"),
        Guid.Parse("22222222-2222-4222-8222-222222222222"),
        7,
        Guid.Parse("33333333-3333-4333-8333-333333333333"),
        Guid.Parse("44444444-4444-4444-8444-444444444444"),
        Guid.Parse("55555555-5555-4555-8555-555555555555"),
        Guid.Parse("66666666-6666-4666-8666-666666666666"),
        Guid.Parse("77777777-7777-4777-8777-777777777777"),
        repositoryIdentity ?? Hash('a'),
        "tenant/repository-42",
        "refs/heads/coding-agent/retained/recovery-test",
        Hash('b'),
        11,
        admissionFreezeEvidenceSha256 ?? Hash('c'),
        workerDrainEvidenceSha256 ?? Hash('d'),
        workerFenceEvidenceSha256 ?? Hash('e'),
        Hash('f'),
        Hash('1'),
        Hash('2'),
        Now.AddMinutes(-5),
        Now.AddHours(1));

    private static CommitRetentionRecoveryApprovalDocument CreateApprovalDocument()
    {
        var approval = CreateApproval();
        var bytes = CommitRetentionRecoveryJson.SerializeApproval(approval);
        return new(
            approval,
            CommitRetentionRecoveryProtocol.ComputeSha256Hex(bytes),
            bytes);
    }

    private static CommitRetentionRecoveryPublisherAttestation CreatePublisherAttestation(
        CommitRetentionRecoveryApprovalDocument approvalDocument,
        string publisher,
        byte[] key)
    {
        var attestation = new CommitRetentionRecoveryPublisherAttestation(
            CommitRetentionRecoveryProtocol.PublisherAttestationSchemaVersion,
            publisher,
            "example/coding-agent",
            "example/coding-agent/.github/workflows/recover.yml@refs/heads/main",
            Hash('9'),
            123456789,
            2,
            "production-retention-recovery",
            approvalDocument.Sha256,
            approvalDocument.Approval.RecoveryId,
            Now.AddMinutes(-1),
            Now.AddMinutes(5),
            Hash('0'));
        return attestation with
        {
            MacSha256 = CommitRetentionRecoveryJson.ComputePublisherMacSha256(attestation, key)
        };
    }

    private static Dictionary<string, string> CreateTrustedEnvironment(byte[] key) => new()
    {
        [CommitRetentionRecoveryProtocol.PublisherHmacKeyEnvironmentVariable] =
            Convert.ToBase64String(key),
        [CommitRetentionRecoveryProtocol.TrustedRepositoryEnvironmentVariable] =
            "example/coding-agent",
        [CommitRetentionRecoveryProtocol.TrustedWorkflowRefEnvironmentVariable] =
            "example/coding-agent/.github/workflows/recover.yml@refs/heads/main",
        [CommitRetentionRecoveryProtocol.TrustedEnvironmentEnvironmentVariable] =
            "production-retention-recovery"
    };

    private static async Task<(string Path, string Sha256)> WriteApprovalAsync(
        string directory,
        CommitRetentionRecoveryApproval approval)
    {
        var bytes = CommitRetentionRecoveryJson.SerializeApproval(approval);
        var path = Path.Combine(directory, $"approval-{Guid.NewGuid():N}.json");
        await File.WriteAllBytesAsync(path, bytes);
        return (path, CommitRetentionRecoveryProtocol.ComputeSha256Hex(bytes));
    }

    private static async Task<CommandFixture> CreateCommandFixtureAsync(
        string directory,
        string repositoryIdentity)
    {
        var freezePath = Path.Combine(directory, "freeze.json");
        var drainPath = Path.Combine(directory, "drain.json");
        var fencePath = Path.Combine(directory, "fence.json");
        var freezeBytes = Encoding.UTF8.GetBytes("{\"freeze\":true}");
        var drainBytes = Encoding.UTF8.GetBytes("{\"drained\":true}");
        var fenceBytes = Encoding.UTF8.GetBytes("{\"fenced\":true}");
        await File.WriteAllBytesAsync(freezePath, freezeBytes);
        await File.WriteAllBytesAsync(drainPath, drainBytes);
        await File.WriteAllBytesAsync(fencePath, fenceBytes);
        var approval = CreateApproval(
            repositoryIdentity,
            CommitRetentionRecoveryProtocol.ComputeSha256Hex(freezeBytes),
            CommitRetentionRecoveryProtocol.ComputeSha256Hex(drainBytes),
            CommitRetentionRecoveryProtocol.ComputeSha256Hex(fenceBytes));
        var approvalBytes = CommitRetentionRecoveryJson.SerializeApproval(approval);
        var approvalDocument = new CommitRetentionRecoveryApprovalDocument(
            approval,
            CommitRetentionRecoveryProtocol.ComputeSha256Hex(approvalBytes),
            approvalBytes);
        var approvalPath = Path.Combine(directory, "approval.json");
        await File.WriteAllBytesAsync(approvalPath, approvalBytes);
        return new(
            directory,
            approvalPath,
            freezePath,
            drainPath,
            fencePath,
            approvalDocument);
    }

    private static Task<int> RunCommandAsync(
        CommandFixture fixture,
        CommitRetentionRecoveryCommandServices services,
        TextWriter output,
        TextWriter error,
        bool apply = false,
        string? attestationPath = null,
        string? evidencePath = null)
    {
        var arguments = new List<string>
        {
            "--repository-root", fixture.RepositoryRoot,
            "--approval-envelope", fixture.ApprovalPath,
            "--approval-envelope-sha256", fixture.ApprovalDocument.Sha256,
            "--admission-freeze-evidence", fixture.FreezePath,
            "--worker-drain-evidence", fixture.DrainPath,
            "--worker-fence-evidence", fixture.FencePath
        };
        if (apply)
        {
            arguments.Add("--publisher-attestation");
            arguments.Add(attestationPath ?? throw new ArgumentNullException(nameof(attestationPath)));
            arguments.Add("--apply");
            arguments.Add("--evidence");
            arguments.Add(evidencePath ?? throw new ArgumentNullException(nameof(evidencePath)));
        }
        return CommitRetentionRecoveryCommand.RunAsync(
            arguments,
            output,
            error,
            services,
            CancellationToken.None);
    }

    private static CommitRetentionRecoveryEvidence CreateEvidence() => new(
        CommitRetentionRecoveryProtocol.EvidenceSchemaVersion,
        Hash('8'),
        Guid.Parse("11111111-1111-4111-8111-111111111111"),
        Guid.Parse("22222222-2222-4222-8222-222222222222"),
        Hash('a'),
        "refs/heads/coding-agent/retained/recovery-test",
        Hash('b'),
        true,
        8,
        4,
        Now,
        CommitRetentionRecoveryObservationStatus.Missing,
        null,
        CommitRetentionRecoveryDeleteStatus.NotAttempted,
        CommitRetentionRecoveryObservationStatus.Missing,
        null,
        "reference-already-missing",
        true);

    private static GitReferenceInspectionResult Inspection(
        GitInspectionStatus status,
        string? objectId = null) => new()
        {
            Status = status,
            ReferenceName = "refs/heads/coding-agent/retained/recovery-test",
            ObjectId = objectId
        };

    private static GitReferenceUpdateResult Update(GitReferenceUpdateStatus status) => new()
    {
        Status = status,
        ReferenceName = "refs/heads/coding-agent/retained/recovery-test"
    };

    private static ShellCommand GitCommand(
        string repositoryRoot,
        IReadOnlyDictionary<string, string?> environment,
        params string[] arguments) => new(
        "git",
        arguments,
        repositoryRoot,
        TimeSpan.FromSeconds(10),
        environment,
        ClearInheritedEnvironment: true);

    private static Dictionary<string, string?> CreateGitEnvironment(string home)
    {
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = Environment.GetEnvironmentVariable("PATH"),
            ["HOME"] = home,
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_TERMINAL_PROMPT"] = "0"
        };
        if (OperatingSystem.IsWindows())
        {
            environment["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot");
            environment["WINDIR"] = Environment.GetEnvironmentVariable("WINDIR");
        }
        return environment;
    }

    private static async Task<int> RunGitProcessAsync(
        string workingDirectory,
        params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = startInfo };
        Assert.True(process.Start(), "git process did not start");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await Task.WhenAll(stdout, stderr);
        return process.ExitCode;
    }

    private static string Hash(char value) => new(value, 64);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class ThrowingEvidencePublisher : ICommitRetentionRecoveryEvidencePublisher
    {
        public CommitRetentionRecoveryEvidenceTarget ValidateTarget(string path) =>
            throw new InvalidOperationException("Evidence target must not be validated.");

        public Task PublishAsync(
            CommitRetentionRecoveryEvidenceTarget target,
            CommitRetentionRecoveryEvidence evidence,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Evidence must not be published.");
    }

    private sealed class StubGit : ICommitRetentionRecoveryGit
    {
        public Queue<GitReferenceInspectionResult> Inspections { get; } = new();
        public bool RepositorySafe { get; init; } = true;
        public string? RepositoryRoot { get; init; }
        public GitReferenceUpdateResult DeleteResult { get; init; } =
            Update(GitReferenceUpdateStatus.Failed);
        public int RepositoryRootCalls { get; private set; }
        public int SafetyCalls { get; private set; }
        public int InspectCalls { get; private set; }
        public int DeleteCalls { get; private set; }

        public Task<string?> GetRepositoryRootAsync(
            string repositoryPath,
            CancellationToken cancellationToken)
        {
            RepositoryRootCalls++;
            return Task.FromResult<string?>(RepositoryRoot ?? repositoryPath);
        }

        public Task<bool> ValidateRepositorySafetyAsync(
            string repositoryRoot,
            CancellationToken cancellationToken)
        {
            SafetyCalls++;
            return Task.FromResult(RepositorySafe);
        }

        public Task<GitReferenceInspectionResult> InspectReferenceAsync(
            string repositoryRoot,
            string referenceName,
            CancellationToken cancellationToken)
        {
            InspectCalls++;
            return Task.FromResult(
                Inspections.Count == 0
                    ? Inspection(GitInspectionStatus.Failed)
                    : Inspections.Dequeue());
        }

        public Task<GitReferenceUpdateResult> DeleteReferenceIfMatchesAsync(
            string repositoryRoot,
            string referenceName,
            string expectedObjectId,
            CancellationToken cancellationToken)
        {
            DeleteCalls++;
            return Task.FromResult(DeleteResult);
        }
    }

    private sealed class StubDatabase(CommitRetentionRecoverySessionOpenResult result) :
        ICommitRetentionRecoveryDatabase
    {
        public int OpenCalls { get; private set; }

        public Task<CommitRetentionRecoverySessionOpenResult> OpenAsync(
            CommitRetentionRecoveryApproval approval,
            string approvalEnvelopeSha256,
            CancellationToken cancellationToken)
        {
            OpenCalls++;
            return Task.FromResult(result);
        }
    }

    private sealed class StubSession : ICommitRetentionRecoverySession
    {
        public int RecordCalls { get; private set; }

        public Task<CommitRetentionRecoveryDatabaseResult> RecordAsync(
            CommitRetentionRecoveryObservation observation,
            CancellationToken cancellationToken)
        {
            RecordCalls++;
            throw new InvalidOperationException("Existing recovery must not be recorded again.");
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubEvidencePublisher : ICommitRetentionRecoveryEvidencePublisher
    {
        public int ValidateCalls { get; private set; }
        public int PublishCalls { get; private set; }
        public CommitRetentionRecoveryEvidence? PublishedEvidence { get; private set; }

        public CommitRetentionRecoveryEvidenceTarget ValidateTarget(string path)
        {
            ValidateCalls++;
            return new(path, Path.GetDirectoryName(path)!, default);
        }

        public Task PublishAsync(
            CommitRetentionRecoveryEvidenceTarget target,
            CommitRetentionRecoveryEvidence evidence,
            CancellationToken cancellationToken)
        {
            PublishCalls++;
            PublishedEvidence = evidence;
            return Task.CompletedTask;
        }
    }

    private sealed record CommandFixture(
        string RepositoryRoot,
        string ApprovalPath,
        string FreezePath,
        string DrainPath,
        string FencePath,
        CommitRetentionRecoveryApprovalDocument ApprovalDocument);

    private sealed class TemporaryDirectory : IAsyncDisposable
    {
        internal TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"coding-agent-commit-retention-recovery-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        internal string Path { get; }

        public ValueTask DisposeAsync()
        {
            if (!Directory.Exists(Path))
                return ValueTask.CompletedTask;

            if (OperatingSystem.IsWindows())
            {
                foreach (var file in Directory.EnumerateFiles(
                    Path,
                    "*",
                    SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                foreach (var child in Directory.EnumerateDirectories(
                    Path,
                    "*",
                    SearchOption.AllDirectories))
                {
                    File.SetAttributes(child, FileAttributes.Directory);
                }
            }
            Directory.Delete(Path, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
