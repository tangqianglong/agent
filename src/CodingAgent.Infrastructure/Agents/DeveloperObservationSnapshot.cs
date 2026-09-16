using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;

namespace CodingAgent.Infrastructure.Agents;

// Invocation-local custody, not observation/receipt semantic validation. Keep Value private
// to runner-owned consumers; provider callbacks must not receive the detached graph.
internal sealed class DeveloperObservationSnapshot
{
    private readonly DeveloperObservation source;
    private bool integrityLost;

    private DeveloperObservationSnapshot(DeveloperObservation source, DeveloperObservation value)
    {
        this.source = source;
        Value = value;
    }

    internal DeveloperObservation Value { get; }

    internal static DeveloperObservationSnapshot Capture(DeveloperObservation source)
    {
        if (source is null)
            throw new DeveloperSessionStepIntegrityException("Developer tool executor returned a null observation.");
        return new(source, new DeveloperObservation
        {
            ActionType = source.ActionType,
            Success = source.Success,
            ProducedNewInformation = source.ProducedNewInformation,
            Summary = source.Summary,
            Content = source.Content,
            Files = source.Files is null ? null! : new List<string>(source.Files),
            Edits = source.Edits is null ? null! : source.Edits.Select(CopyEdit).ToList(),
            Command = CopyCommand(source.Command),
            CommandVerification = CopyCommandReceipt(source.CommandVerification),
            PatchVerification = CopyPatchReceipt(source.PatchVerification)
        });
    }

    internal void EnsureUnchanged()
    {
        if (!integrityLost && SameObservation(source, Value)) return;
        integrityLost = true;
        // Terminal and payload-free: do not route provider integrity loss into model correction.
        throw new DeveloperSessionStepIntegrityException("Developer runner observation changed during recording.");
    }

    private static TextEditResult CopyEdit(TextEditResult? value) => value is null ? null! : new()
    {
        FilePath = value.FilePath, Operation = value.Operation, OriginalHash = value.OriginalHash,
        NewHash = value.NewHash, UnifiedDiff = value.UnifiedDiff
    };

    private static CommandResult? CopyCommand(CommandResult? value) => value is null ? null : new()
    {
        Status = value.Status, FileName = value.FileName, Arguments = value.Arguments, ExitCode = value.ExitCode,
        StandardOutput = value.StandardOutput, StandardError = value.StandardError, Duration = value.Duration,
        TotalTests = value.TotalTests, PassedTests = value.PassedTests, FailedTests = value.FailedTests, SkippedTests = value.SkippedTests
    };

    private static DeveloperCommandVerificationReceipt? CopyCommandReceipt(DeveloperCommandVerificationReceipt? value) => value is null ? null : new()
    {
        SchemaVersion = value.SchemaVersion, BindingSha256 = value.BindingSha256,
        WorkspaceSnapshotContractId = value.WorkspaceSnapshotContractId, WorkspaceSnapshotSha256 = value.WorkspaceSnapshotSha256,
        AuthenticationContractId = value.AuthenticationContractId, AuthenticationAlgorithm = value.AuthenticationAlgorithm,
        AuthenticationKeyId = value.AuthenticationKeyId, AuthenticationTrustBundleSequence = value.AuthenticationTrustBundleSequence,
        AuthenticationSignatureBase64 = value.AuthenticationSignatureBase64
    };

    private static DeveloperPatchVerificationReceipt? CopyPatchReceipt(DeveloperPatchVerificationReceipt? value) => value is null ? null : new()
    {
        SchemaVersion = value.SchemaVersion, ChangeCount = value.ChangeCount, PatchSetSha256 = value.PatchSetSha256,
        BindingSha256 = value.BindingSha256,
        WorkspaceSnapshotContractId = value.WorkspaceSnapshotContractId, WorkspaceSnapshotSha256 = value.WorkspaceSnapshotSha256,
        AuthenticationContractId = value.AuthenticationContractId, AuthenticationAlgorithm = value.AuthenticationAlgorithm,
        AuthenticationKeyId = value.AuthenticationKeyId, AuthenticationTrustBundleSequence = value.AuthenticationTrustBundleSequence,
        AuthenticationSignatureBase64 = value.AuthenticationSignatureBase64
    };

    // Direct ordinal UTF-16 equality, not JSON identity; preserve nulls and list ordering.
    private static bool SameObservation(DeveloperObservation x, DeveloperObservation y) =>
        x.ActionType == y.ActionType && x.Success == y.Success && x.ProducedNewInformation == y.ProducedNewInformation &&
        x.Summary == y.Summary && x.Content == y.Content &&
        SameList(x.Files, y.Files, static (a, b) => a == b) && SameList(x.Edits, y.Edits, SameEdit) &&
        SameCommand(x.Command, y.Command) && SameCommandReceipt(x.CommandVerification, y.CommandVerification) &&
        SamePatchReceipt(x.PatchVerification, y.PatchVerification);

    private static bool SameList<T>(IReadOnlyList<T>? x, IReadOnlyList<T>? y, Func<T, T, bool> same)
    {
        if (x is null || y is null) return x is null && y is null;
        // A replacement with a different count cannot increase comparison work.
        if (x.Count != y.Count) return false;
        for (var i = 0; i < y.Count; i++) if (!same(x[i], y[i])) return false;
        return true;
    }

    private static bool SameEdit(TextEditResult? x, TextEditResult? y) =>
        x is null || y is null ? x is null && y is null :
        x.FilePath == y.FilePath && x.Operation == y.Operation && x.OriginalHash == y.OriginalHash &&
        x.NewHash == y.NewHash && x.UnifiedDiff == y.UnifiedDiff;

    private static bool SameCommand(CommandResult? x, CommandResult? y) =>
        x is null || y is null ? x is null && y is null :
        x.Status == y.Status && x.FileName == y.FileName && x.Arguments == y.Arguments && x.ExitCode == y.ExitCode &&
        x.StandardOutput == y.StandardOutput && x.StandardError == y.StandardError && x.Duration == y.Duration &&
        x.TotalTests == y.TotalTests && x.PassedTests == y.PassedTests && x.FailedTests == y.FailedTests && x.SkippedTests == y.SkippedTests;

    private static bool SameCommandReceipt(DeveloperCommandVerificationReceipt? x, DeveloperCommandVerificationReceipt? y) =>
        x is null || y is null ? x is null && y is null :
        x.SchemaVersion == y.SchemaVersion && x.BindingSha256 == y.BindingSha256 &&
        x.WorkspaceSnapshotContractId == y.WorkspaceSnapshotContractId && x.WorkspaceSnapshotSha256 == y.WorkspaceSnapshotSha256 &&
        x.AuthenticationContractId == y.AuthenticationContractId && x.AuthenticationAlgorithm == y.AuthenticationAlgorithm &&
        x.AuthenticationKeyId == y.AuthenticationKeyId && x.AuthenticationTrustBundleSequence == y.AuthenticationTrustBundleSequence &&
        x.AuthenticationSignatureBase64 == y.AuthenticationSignatureBase64;

    private static bool SamePatchReceipt(DeveloperPatchVerificationReceipt? x, DeveloperPatchVerificationReceipt? y) =>
        x is null || y is null ? x is null && y is null :
        x.SchemaVersion == y.SchemaVersion && x.ChangeCount == y.ChangeCount && x.PatchSetSha256 == y.PatchSetSha256 &&
        x.BindingSha256 == y.BindingSha256 &&
        x.WorkspaceSnapshotContractId == y.WorkspaceSnapshotContractId && x.WorkspaceSnapshotSha256 == y.WorkspaceSnapshotSha256 &&
        x.AuthenticationContractId == y.AuthenticationContractId && x.AuthenticationAlgorithm == y.AuthenticationAlgorithm &&
        x.AuthenticationKeyId == y.AuthenticationKeyId && x.AuthenticationTrustBundleSequence == y.AuthenticationTrustBundleSequence &&
        x.AuthenticationSignatureBase64 == y.AuthenticationSignatureBase64;
}
