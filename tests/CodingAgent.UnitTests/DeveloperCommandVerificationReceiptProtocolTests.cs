using System.Text.Json;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed class DeveloperCommandVerificationReceiptProtocolTests
{
    private static readonly Guid WorkspaceId =
        Guid.Parse("2d840061-a0ba-4a64-85e9-8d74f3708447");
    private static readonly Guid WorkspaceGeneration =
        Guid.Parse("b9aaee23-afc9-4b09-8534-b6ef8194eb54");
    private const string SessionIdentity =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string WorkspaceSnapshot =
        "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public void Create_ExactBindingRoundTrips()
    {
        var operation = CreateOperation("build");
        var command = CreateCommand("build", "compiled", string.Empty);

        var receipt = DeveloperCommandVerificationReceiptProtocol.Create(
            "build",
            SessionIdentity,
            operation,
            command);

        Assert.Equal(DeveloperCommandVerificationReceiptProtocol.LegacySchemaVersion, receipt.SchemaVersion);
        Assert.Equal(64, receipt.BindingSha256.Length);
        Assert.Equal(receipt.BindingSha256.ToLowerInvariant(), receipt.BindingSha256);
        Assert.True(DeveloperCommandVerificationReceiptProtocol.Matches(
            receipt,
            "build",
            SessionIdentity,
            operation,
            command));
    }

    [Fact]
    public void CreateSnapshotBound_ExactBindingRoundTripsAndRequiresExactSnapshot()
    {
        var operation = CreateOperation("build");
        var command = CreateCommand("build", "compiled", string.Empty);

        var receipt = DeveloperCommandVerificationReceiptProtocol.Create(
            "build",
            SessionIdentity,
            operation,
            command,
            WorkspaceSnapshot);

        Assert.Equal(DeveloperCommandVerificationReceiptProtocol.CurrentSchemaVersion, receipt.SchemaVersion);
        Assert.Equal(DeveloperCommandVerificationReceiptProtocol.WorkspaceSnapshotContractId, receipt.WorkspaceSnapshotContractId);
        Assert.Equal(WorkspaceSnapshot, receipt.WorkspaceSnapshotSha256);
        Assert.True(DeveloperCommandVerificationReceiptProtocol.Matches(
            receipt,
            "build",
            SessionIdentity,
            operation,
            command));
        Assert.True(DeveloperCommandVerificationReceiptProtocol.Matches(
            receipt,
            "build",
            SessionIdentity,
            operation,
            command,
            WorkspaceSnapshot));
        Assert.False(DeveloperCommandVerificationReceiptProtocol.Matches(
            receipt,
            "build",
            SessionIdentity,
            operation,
            command,
            new string('b', 64)));
    }

    [Fact]
    public void SnapshotBinding_DistinguishesCanonicalLogicalArgumentVectors()
    {
        var operation = CreateOperation("build");
        var single = CreateCommand(
            CommandDisplay.FormatProcessArguments(["a b"]),
            "compiled",
            string.Empty);
        var split = CreateCommand(
            CommandDisplay.FormatProcessArguments(["\"a", "b\""]),
            "compiled",
            string.Empty);

        var singleReceipt = DeveloperCommandVerificationReceiptProtocol.Create(
            "build",
            SessionIdentity,
            operation,
            single,
            WorkspaceSnapshot);
        var splitReceipt = DeveloperCommandVerificationReceiptProtocol.Create(
            "build",
            SessionIdentity,
            operation,
            split,
            WorkspaceSnapshot);

        Assert.NotEqual(single.Arguments, split.Arguments);
        Assert.NotEqual(singleReceipt.BindingSha256, splitReceipt.BindingSha256);
        Assert.False(DeveloperCommandVerificationReceiptProtocol.Matches(
            singleReceipt,
            "build",
            SessionIdentity,
            operation,
            split,
            WorkspaceSnapshot));
    }

    [Fact]
    public void SnapshotBoundMatches_RejectsMalformedOrTamperedSnapshotMetadata()
    {
        var operation = CreateOperation("test");
        var command = CreateCommand("test", "passed", string.Empty);
        var receipt = DeveloperCommandVerificationReceiptProtocol.Create(
            "test",
            SessionIdentity,
            operation,
            command,
            WorkspaceSnapshot);

        receipt.WorkspaceSnapshotContractId = "workspace-input/v2";
        Assert.False(DeveloperCommandVerificationReceiptProtocol.Matches(
            receipt, "test", SessionIdentity, operation, command, WorkspaceSnapshot));

        receipt.WorkspaceSnapshotContractId = DeveloperCommandVerificationReceiptProtocol.WorkspaceSnapshotContractId;
        receipt.WorkspaceSnapshotSha256 = WorkspaceSnapshot.ToUpperInvariant();
        Assert.False(DeveloperCommandVerificationReceiptProtocol.Matches(
            receipt, "test", SessionIdentity, operation, command, WorkspaceSnapshot));
    }

    [Theory]
    [InlineData("not-a-sha256")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void CreateSnapshotBound_RejectsMalformedSnapshot(string snapshot)
    {
        Assert.Throws<ArgumentException>(() => DeveloperCommandVerificationReceiptProtocol.Create(
            "build",
            SessionIdentity,
            CreateOperation("build"),
            CreateCommand("build", "compiled", string.Empty),
            snapshot));
    }

    [Fact]
    public void CreateAndMatches_RejectNullCommandTextInsteadOfCollidingWithEmpty()
    {
        var operation = CreateOperation("build");
        var command = CreateCommand("build", string.Empty, string.Empty);

        command.StandardOutput = null!;
        Assert.Throws<ArgumentException>(() => DeveloperCommandVerificationReceiptProtocol.Create(
            "build", SessionIdentity, operation, command, WorkspaceSnapshot));

        command.StandardOutput = string.Empty;
        command.StandardError = null!;
        Assert.Throws<ArgumentException>(() => DeveloperCommandVerificationReceiptProtocol.Create(
            "build", SessionIdentity, operation, command, WorkspaceSnapshot));

        command.StandardError = string.Empty;
        var receipt = DeveloperCommandVerificationReceiptProtocol.Create(
            "build", SessionIdentity, operation, command, WorkspaceSnapshot);

        command.StandardOutput = null!;
        Assert.False(DeveloperCommandVerificationReceiptProtocol.Matches(
            receipt, "build", SessionIdentity, operation, command, WorkspaceSnapshot));

        command.StandardOutput = string.Empty;
        command.StandardError = null!;
        Assert.False(DeveloperCommandVerificationReceiptProtocol.Matches(
            receipt, "build", SessionIdentity, operation, command, WorkspaceSnapshot));
    }

    [Fact]
    public void LegacyReceiptJson_RemainsFrozenAndContainsNoSnapshotOrRawCommandData()
    {
        var command = CreateCommand("build", "sensitive stdout", "sensitive stderr");
        command.FileName = @"C:\private\dotnet.exe";
        var receipt = DeveloperCommandVerificationReceiptProtocol.Create(
            "build",
            SessionIdentity,
            CreateOperation("build"),
            command);

        var json = JsonSerializer.Serialize(receipt);

        Assert.DoesNotContain("WorkspaceSnapshot", json, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive stdout", json, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive stderr", json, StringComparison.Ordinal);
        Assert.DoesNotContain("private", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Matches_RejectsActionAndOperationDrift()
    {
        var command = CreateCommand("build", "compiled", string.Empty);
        var receipt = DeveloperCommandVerificationReceiptProtocol.Create(
            "build",
            SessionIdentity,
            CreateOperation("build"),
            command);

        Assert.False(DeveloperCommandVerificationReceiptProtocol.Matches(
            receipt,
            "test",
            SessionIdentity,
            CreateOperation("test"),
            command));
        Assert.False(DeveloperCommandVerificationReceiptProtocol.Matches(
            receipt,
            "build",
            SessionIdentity,
            new DurableOperationContext(
                "developer.session.round-previous",
                "build",
                "developer-session/test",
                WorkspaceId,
                WorkspaceGeneration),
            command));
    }

    [Fact]
    public void Matches_RejectsSessionAndWorkspaceIncarnationDrift()
    {
        var command = CreateCommand("test", "passed", string.Empty);
        var operation = CreateOperation("test");
        var receipt = DeveloperCommandVerificationReceiptProtocol.Create(
            "test",
            SessionIdentity,
            operation,
            command);

        Assert.False(DeveloperCommandVerificationReceiptProtocol.Matches(
            receipt,
            "test",
            new string('a', 64),
            operation,
            command));
        Assert.False(DeveloperCommandVerificationReceiptProtocol.Matches(
            receipt,
            "test",
            SessionIdentity,
            new DurableOperationContext(
                operation.NodeKey,
                operation.ActionKey,
                operation.WorkingDirectoryIdentity,
                operation.WorkspaceId,
                Guid.Parse("f972d68c-3ad1-41ae-95d1-d5e9c451bbce")),
            command));
    }

    [Fact]
    public void Matches_RejectsTerminalCommandResultDrift()
    {
        var operation = CreateOperation("test");
        var command = CreateCommand("test", "passed", string.Empty);
        var receipt = DeveloperCommandVerificationReceiptProtocol.Create(
            "test",
            SessionIdentity,
            operation,
            command);

        command.StandardOutput = "different output";
        Assert.False(DeveloperCommandVerificationReceiptProtocol.Matches(
            receipt,
            "test",
            SessionIdentity,
            operation,
            command));

        command.StandardOutput = "passed";
        command.PassedTests = 2;
        Assert.False(DeveloperCommandVerificationReceiptProtocol.Matches(
            receipt,
            "test",
            SessionIdentity,
            operation,
            command));
    }

    [Theory]
    [InlineData(0, "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData(1, "not-a-sha256")]
    [InlineData(2, "ABCDEF6789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF")]
    public void Matches_RejectsMalformedOrUnsupportedReceipt(short schemaVersion, string binding)
    {
        var receipt = new DeveloperCommandVerificationReceipt
        {
            SchemaVersion = schemaVersion,
            BindingSha256 = binding
        };

        Assert.False(DeveloperCommandVerificationReceiptProtocol.Matches(
            receipt,
            "build",
            SessionIdentity,
            CreateOperation("build"),
            CreateCommand("build", "compiled", string.Empty)));
    }

    [Fact]
    public void Create_RejectsUnsupportedOrUnboundInputs()
    {
        var command = CreateCommand("build", "compiled", string.Empty);
        var unbound = new DurableOperationContext(
            "developer.session.round-1",
            "build",
            "developer-session/test");

        Assert.Throws<ArgumentException>(() =>
            DeveloperCommandVerificationReceiptProtocol.Create(
                "searchText",
                SessionIdentity,
                CreateOperation("build"),
                command));
        Assert.Throws<ArgumentException>(() =>
            DeveloperCommandVerificationReceiptProtocol.Create(
                "build",
                SessionIdentity.ToUpperInvariant(),
                CreateOperation("build"),
                command));
        Assert.Throws<ArgumentException>(() =>
            DeveloperCommandVerificationReceiptProtocol.Create(
                "build",
                SessionIdentity,
                unbound,
                command));
    }

    private static DurableOperationContext CreateOperation(string actionType) =>
        new(
            "developer.session.round-1",
            actionType,
            "developer-session/test",
            WorkspaceId,
            WorkspaceGeneration);

    private static CommandResult CreateCommand(
        string arguments,
        string standardOutput,
        string standardError) => new()
        {
            Status = CommandExecutionStatus.Succeeded,
            FileName = "dotnet",
            Arguments = arguments,
            ExitCode = 0,
            StandardOutput = standardOutput,
            StandardError = standardError,
            Duration = TimeSpan.FromSeconds(3),
            TotalTests = arguments == "test" ? 1 : null,
            PassedTests = arguments == "test" ? 1 : null,
            FailedTests = arguments == "test" ? 0 : null,
            SkippedTests = arguments == "test" ? 0 : null
        };
}
