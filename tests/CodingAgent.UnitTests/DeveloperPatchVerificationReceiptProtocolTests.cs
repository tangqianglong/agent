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

    [Theory]
    [InlineData(nameof(FilePatch.OriginalContentHash), "c7ec9e9170b812feb28a8251d42963d50699f80ff13514a1e6b4f330c8d5dc30")]
    [InlineData(nameof(FilePatch.OriginalContent), "17ae80027accb9b2da0ec4b5614712b31b324cdd7cf5c888e4a210e3214803af")]
    [InlineData(nameof(FilePatch.NewContent), "a643376b7ee39fda605574488980d9ac485fad8de6e7675ce680aa6d07c1c8ec")]
    [InlineData(nameof(FilePatch.UnifiedDiff), "1a8204c318f083a59e85a845548a0005b4b6fe0416b1e2e72874f1aa6aa53233")]
    [InlineData(nameof(FilePatch.Reason), "b0529dcc75f845990878c4707446204c76d90f73dca2f3ea3b994fedb8bce291")]
    public void CreateAndMatches_RejectMalformedUtf16InsteadOfCollidingWithReplacement(
        string field,
        string replacementPatchSet)
    {
        var changes = new[] { CreateChanges()[0] };
        var operation = CreateOperation();
        SetPatchText(changes[0], field, "\uFFFD");

        var receipt = DeveloperPatchVerificationReceiptProtocol.Create(
            SessionIdentity,
            operation,
            changes);

        Assert.Equal(replacementPatchSet, receipt.PatchSetSha256);
        Assert.True(DeveloperPatchVerificationReceiptProtocol.Matches(
            receipt,
            SessionIdentity,
            operation,
            changes));

        SetPatchText(changes[0], field, "\uD800");
        Assert.Throws<ArgumentException>(() => DeveloperPatchVerificationReceiptProtocol.Create(
            SessionIdentity,
            operation,
            changes));
        Assert.False(DeveloperPatchVerificationReceiptProtocol.Matches(
            receipt,
            SessionIdentity,
            operation,
            changes));
    }

    [Theory]
    [InlineData(nameof(FilePatch.UnifiedDiff), "92a83a7327bb5efa5df9834d10eaaa83986938de4e03695d5e9b27589735e099")]
    [InlineData(nameof(FilePatch.Reason), "21c2edf1243c13206d2bfbaa6be5a8c95907d2ad35be27733cb9a7e10ed661be")]
    public void CreateAndMatches_RejectNullRequiredTextInsteadOfCollidingWithEmpty(
        string field,
        string emptyPatchSet)
    {
        var changes = new[] { CreateChanges()[0] };
        var operation = CreateOperation();
        SetPatchText(changes[0], field, string.Empty);

        var receipt = DeveloperPatchVerificationReceiptProtocol.Create(
            SessionIdentity,
            operation,
            changes);

        Assert.Equal(emptyPatchSet, receipt.PatchSetSha256);
        Assert.True(DeveloperPatchVerificationReceiptProtocol.Matches(
            receipt,
            SessionIdentity,
            operation,
            changes));

        SetPatchText(changes[0], field, null);
        Assert.Throws<ArgumentException>(() => DeveloperPatchVerificationReceiptProtocol.Create(
            SessionIdentity,
            operation,
            changes));
        Assert.False(DeveloperPatchVerificationReceiptProtocol.Matches(
            receipt,
            SessionIdentity,
            operation,
            changes));
    }

    [Fact]
    public void Create_AllowsWellFormedSurrogatePairsInPatchText()
    {
        var changes = CreateChanges();
        var change = changes[0];
        change.FilePath = "src/\U0001F680.cs";
        change.OriginalContentHash = "hash-\U0001F680";
        change.OriginalContent = "old \U0001F680";
        change.NewContent = "new \U0001F680";
        change.UnifiedDiff = "diff \U0001F680";
        change.Reason = "reason \U0001F680";

        var receipt = DeveloperPatchVerificationReceiptProtocol.Create(
            SessionIdentity,
            CreateOperation(),
            changes);

        Assert.True(DeveloperPatchVerificationReceiptProtocol.Matches(
            receipt,
            SessionIdentity,
            CreateOperation(),
            changes));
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

    private static void SetPatchText(FilePatch change, string field, string? value)
    {
        switch (field)
        {
            case nameof(FilePatch.OriginalContentHash):
                change.OriginalContentHash = value;
                break;
            case nameof(FilePatch.OriginalContent):
                change.OriginalContent = value;
                break;
            case nameof(FilePatch.NewContent):
                change.NewContent = value;
                break;
            case nameof(FilePatch.UnifiedDiff):
                change.UnifiedDiff = value!;
                break;
            case nameof(FilePatch.Reason):
                change.Reason = value!;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(field), field, null);
        }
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
