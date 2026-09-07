using System.Text.Json;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;

namespace CodingAgent.UnitTests;

public sealed class DeveloperPatchVerificationReceiptProtocolTests
{
    private static readonly Guid WorkspaceId =
        Guid.Parse("4a859985-f848-4a70-809f-fd45e472b9f4");
    private static readonly Guid WorkspaceGeneration =
        Guid.Parse("746a276c-5718-49b7-bf9e-a37fe95b8108");
    private const string SessionIdentity =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string WorkspaceSnapshot =
        "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public void Create_ExactPatchSetBindingRoundTrips()
    {
        var changes = CreateChanges();
        var operation = CreateOperation();

        var receipt = DeveloperPatchVerificationReceiptProtocol.Create(
            SessionIdentity,
            operation,
            changes);

        Assert.Equal(DeveloperPatchVerificationReceiptProtocol.LegacySchemaVersion, receipt.SchemaVersion);
        Assert.Equal(changes.Count, receipt.ChangeCount);
        Assert.Equal(64, receipt.PatchSetSha256.Length);
        Assert.Equal(64, receipt.BindingSha256.Length);
        Assert.True(DeveloperPatchVerificationReceiptProtocol.Matches(
            receipt,
            SessionIdentity,
            operation,
            changes));
    }

    [Fact]
    public void CreateSnapshotBound_ExactPatchSetBindingRoundTripsAndRequiresExactSnapshot()
    {
        var changes = CreateChanges();
        var operation = CreateOperation();

        var receipt = DeveloperPatchVerificationReceiptProtocol.Create(
            SessionIdentity,
            operation,
            changes,
            WorkspaceSnapshot);

        Assert.Equal(DeveloperPatchVerificationReceiptProtocol.CurrentSchemaVersion, receipt.SchemaVersion);
        Assert.Equal(DeveloperPatchVerificationReceiptProtocol.WorkspaceSnapshotContractId, receipt.WorkspaceSnapshotContractId);
        Assert.Equal(WorkspaceSnapshot, receipt.WorkspaceSnapshotSha256);
        Assert.True(DeveloperPatchVerificationReceiptProtocol.Matches(
            receipt,
            SessionIdentity,
            operation,
            changes));
        Assert.True(DeveloperPatchVerificationReceiptProtocol.Matches(
            receipt,
            SessionIdentity,
            operation,
            changes,
            WorkspaceSnapshot));
        Assert.False(DeveloperPatchVerificationReceiptProtocol.Matches(
            receipt,
            SessionIdentity,
            operation,
            changes,
            new string('b', 64)));
    }

    [Fact]
    public void SnapshotBoundMatches_RejectsMalformedOrTamperedSnapshotMetadata()
    {
        var operation = CreateOperation();
        var changes = CreateChanges();
        var receipt = DeveloperPatchVerificationReceiptProtocol.Create(
            SessionIdentity,
            operation,
            changes,
            WorkspaceSnapshot);

        receipt.WorkspaceSnapshotContractId = "workspace-input/v2";
        Assert.False(DeveloperPatchVerificationReceiptProtocol.Matches(
            receipt, SessionIdentity, operation, changes, WorkspaceSnapshot));

        receipt.WorkspaceSnapshotContractId = DeveloperPatchVerificationReceiptProtocol.WorkspaceSnapshotContractId;
        receipt.WorkspaceSnapshotSha256 = WorkspaceSnapshot.ToUpperInvariant();
        Assert.False(DeveloperPatchVerificationReceiptProtocol.Matches(
            receipt, SessionIdentity, operation, changes, WorkspaceSnapshot));
    }

    [Theory]
    [InlineData("not-a-sha256")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void CreateSnapshotBound_RejectsMalformedSnapshot(string snapshot)
    {
        Assert.Throws<ArgumentException>(() => DeveloperPatchVerificationReceiptProtocol.Create(
            SessionIdentity,
            CreateOperation(),
            CreateChanges(),
            snapshot));
    }

    [Fact]
    public void LegacyReceiptJson_RemainsFrozenAndContainsNoSnapshotOrRawPatchData()
    {
        var receipt = DeveloperPatchVerificationReceiptProtocol.Create(
            SessionIdentity,
            CreateOperation(),
            CreateChanges());

        var json = JsonSerializer.Serialize(receipt);

        Assert.DoesNotContain("WorkspaceSnapshot", json, StringComparison.Ordinal);
        Assert.DoesNotContain("old\n", json, StringComparison.Ordinal);
        Assert.DoesNotContain("class Second", json, StringComparison.Ordinal);
        Assert.DoesNotContain("src/First.cs", json, StringComparison.Ordinal);
    }

    [Fact]
    public void PatchSetDigest_IsOrderIndependentButContentSensitive()
    {
        var changes = CreateChanges();
        var reversed = changes.AsEnumerable().Reverse().ToArray();

        var expected = DeveloperPatchVerificationReceiptProtocol.ComputePatchSetSha256(changes);
        Assert.Equal(expected, DeveloperPatchVerificationReceiptProtocol.ComputePatchSetSha256(reversed));

        reversed[0].NewContent += "// drift\n";
        Assert.NotEqual(expected, DeveloperPatchVerificationReceiptProtocol.ComputePatchSetSha256(reversed));
    }

    [Fact]
    public void Matches_RejectsPatchAndCountDrift()
    {
        var changes = CreateChanges();
        var receipt = DeveloperPatchVerificationReceiptProtocol.Create(
            SessionIdentity,
            CreateOperation(),
            changes);

        changes[0].UnifiedDiff += "tampered";
        Assert.False(DeveloperPatchVerificationReceiptProtocol.Matches(
            receipt,
            SessionIdentity,
            CreateOperation(),
            changes));

        changes[0].UnifiedDiff = "@@ -1 +1 @@\n-old\n+new\n";
        receipt.ChangeCount++;
        Assert.False(DeveloperPatchVerificationReceiptProtocol.Matches(
            receipt,
            SessionIdentity,
            CreateOperation(),
            changes));
    }

    [Fact]
    public void Matches_RejectsSessionOperationAndWorkspaceDrift()
    {
        var changes = CreateChanges();
        var operation = CreateOperation();
        var receipt = DeveloperPatchVerificationReceiptProtocol.Create(
            SessionIdentity,
            operation,
            changes);

        Assert.False(DeveloperPatchVerificationReceiptProtocol.Matches(
            receipt,
            new string('a', 64),
            operation,
            changes));
        Assert.False(DeveloperPatchVerificationReceiptProtocol.Matches(
            receipt,
            SessionIdentity,
            operation with { },
            changes.Concat([new FilePatch
            {
                FilePath = "src/Third.cs",
                Operation = PatchOperation.Create,
                NewContent = "class Third {}\n",
                UnifiedDiff = "+++ b/src/Third.cs\n"
            }]).ToArray()));
        Assert.False(DeveloperPatchVerificationReceiptProtocol.Matches(
            receipt,
            SessionIdentity,
            new DurableOperationContext(
                operation.NodeKey + ".other",
                operation.ActionKey,
                operation.WorkingDirectoryIdentity,
                operation.WorkspaceId,
                operation.WorkspaceGeneration),
            changes));
        Assert.False(DeveloperPatchVerificationReceiptProtocol.Matches(
            receipt,
            SessionIdentity,
            new DurableOperationContext(
                operation.NodeKey,
                operation.ActionKey,
                operation.WorkingDirectoryIdentity,
                operation.WorkspaceId,
                Guid.Parse("090acfa1-b98c-4d1d-9cdb-bcb874f55973")),
            changes));
    }

    [Theory]
    [InlineData(0, "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData(1, "not-a-sha256")]
    [InlineData(2, "ABCDEF6789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF")]
    public void Matches_RejectsMalformedOrUnsupportedReceipt(short schemaVersion, string binding)
    {
        var receipt = new DeveloperPatchVerificationReceipt
        {
            SchemaVersion = schemaVersion,
            ChangeCount = 2,
            PatchSetSha256 = new string('b', 64),
            BindingSha256 = binding
        };

        Assert.False(DeveloperPatchVerificationReceiptProtocol.Matches(
            receipt,
            SessionIdentity,
            CreateOperation(),
            CreateChanges()));
    }

    [Fact]
    public void Create_RejectsUnboundWrongActionAndNonCanonicalPatchInputs()
    {
        var changes = CreateChanges();
        Assert.Throws<ArgumentException>(() => DeveloperPatchVerificationReceiptProtocol.Create(
            SessionIdentity.ToUpperInvariant(),
            CreateOperation(),
            changes));
        Assert.Throws<ArgumentException>(() => DeveloperPatchVerificationReceiptProtocol.Create(
            SessionIdentity,
            new DurableOperationContext("developer.session.round-1", "getdiff", "developer-session/test"),
            changes));
        Assert.Throws<ArgumentException>(() => DeveloperPatchVerificationReceiptProtocol.Create(
            SessionIdentity,
            CreateOperation("build"),
            changes));

        changes[0].FilePath = "../escape.cs";
        Assert.Throws<ArgumentException>(() => DeveloperPatchVerificationReceiptProtocol.Create(
            SessionIdentity,
            CreateOperation(),
            changes));
    }

    [Fact]
    public void Create_AllowsEmptyPatchReceiptButItCannotSatisfyNonEmptyCompletionPolicy()
    {
        var receipt = DeveloperPatchVerificationReceiptProtocol.Create(
            SessionIdentity,
            CreateOperation(),
            Array.Empty<FilePatch>());

        Assert.Equal(0, receipt.ChangeCount);
        Assert.True(DeveloperPatchVerificationReceiptProtocol.Matches(
            receipt,
            SessionIdentity,
            CreateOperation(),
            Array.Empty<FilePatch>()));
    }

    private static DurableOperationContext CreateOperation(string action = "getdiff") =>
        new(
            "developer.session.round-1",
            action,
            "developer-session/test",
            WorkspaceId,
            WorkspaceGeneration);

    private static List<FilePatch> CreateChanges() =>
    [
        new FilePatch
        {
            FilePath = "src/First.cs",
            Operation = PatchOperation.Update,
            OriginalContentHash = new string('a', 64),
            OriginalContent = "old\n",
            NewContent = "new\n",
            UnifiedDiff = "@@ -1 +1 @@\n-old\n+new\n",
            Reason = "fix"
        },
        new FilePatch
        {
            FilePath = "src/Second.cs",
            Operation = PatchOperation.Create,
            NewContent = "class Second {}\n",
            UnifiedDiff = "+++ b/src/Second.cs\n",
            Reason = "add"
        }
    ];
}
