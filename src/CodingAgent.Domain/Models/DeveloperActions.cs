using System.Text.Json.Serialization;

namespace CodingAgent.Domain.Models;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(SearchTextAction), "searchText")]
[JsonDerivedType(typeof(ListFilesAction), "listFiles")]
[JsonDerivedType(typeof(ReadFileAction), "readFile")]
[JsonDerivedType(typeof(ReadFileRangeAction), "readFileRange")]
[JsonDerivedType(typeof(FindSymbolAction), "findSymbol")]
[JsonDerivedType(typeof(FindReferencesAction), "findReferences")]
[JsonDerivedType(typeof(InspectProjectAction), "inspectProject")]
[JsonDerivedType(typeof(ApplyTextEditsAction), "applyTextEdits")]
[JsonDerivedType(typeof(GetDiffAction), "getDiff")]
[JsonDerivedType(typeof(BuildAction), "build")]
[JsonDerivedType(typeof(TestAction), "test")]
[JsonDerivedType(typeof(ReadTeamMessagesAction), "readTeamMessages")]
[JsonDerivedType(typeof(SendTeamMessageAction), "sendTeamMessage")]
[JsonDerivedType(typeof(FinishAction), "finish")]
[JsonDerivedType(typeof(AbortAction), "abort")]
public abstract class DeveloperAction
{
    public string Reason { get; set; } = string.Empty;
}

public sealed class SearchTextAction : DeveloperAction { public string Query { get; set; } = string.Empty; public string? PathGlob { get; set; } public int Limit { get; set; } = 20; }
public sealed class ListFilesAction : DeveloperAction { public string? PathGlob { get; set; } }
public sealed class ReadFileAction : DeveloperAction { public string FilePath { get; set; } = string.Empty; }
public sealed class ReadFileRangeAction : DeveloperAction { public string FilePath { get; set; } = string.Empty; public int StartLine { get; set; } = 1; public int EndLine { get; set; } = 200; }
public sealed class FindSymbolAction : DeveloperAction { public string Query { get; set; } = string.Empty; public int Limit { get; set; } = 20; }
public sealed class FindReferencesAction : DeveloperAction { public string SymbolId { get; set; } = string.Empty; public int Limit { get; set; } = 50; }
public sealed class InspectProjectAction : DeveloperAction { public string? ProjectPath { get; set; } }
public sealed class ApplyTextEditsAction : DeveloperAction { public List<TextEdit> Edits { get; set; } = []; }
public sealed class GetDiffAction : DeveloperAction { }
public sealed class BuildAction : DeveloperAction { }
public sealed class TestAction : DeveloperAction { public string? ProjectPath { get; set; } }
public sealed class ReadTeamMessagesAction : DeveloperAction { public long AfterSequence { get; set; } public int Limit { get; set; } = 20; }
public sealed class SendTeamMessageAction : DeveloperAction { public string Content { get; set; } = string.Empty; public string? RecipientRole { get; set; } }
public sealed class FinishAction : DeveloperAction { public string Summary { get; set; } = string.Empty; }
public sealed class AbortAction : DeveloperAction { public string Message { get; set; } = string.Empty; }

public sealed class TextEdit
{
    public string FilePath { get; set; } = string.Empty;
    public PatchOperation Operation { get; set; } = PatchOperation.Update;
    public string? ExpectedFileHash { get; set; }
    public string? OldText { get; set; }
    public int? StartLine { get; set; }
    public int? StartColumn { get; set; }
    public int? EndLine { get; set; }
    public int? EndColumn { get; set; }
    public string? Replacement { get; set; }
    public string Reason { get; set; } = string.Empty;
}

public sealed class TextEditResult
{
    public string FilePath { get; set; } = string.Empty;
    public PatchOperation Operation { get; set; }
    public string? OriginalHash { get; set; }
    public string? NewHash { get; set; }
    public string UnifiedDiff { get; set; } = string.Empty;
}

public sealed class DeveloperObservation
{
    public string ActionType { get; set; } = string.Empty;
    public bool Success { get; set; }
    public bool ProducedNewInformation { get; set; }
    public string Summary { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public List<string> Files { get; set; } = [];
    public List<TextEditResult> Edits { get; set; } = [];
    public CommandResult? Command { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeveloperCommandVerificationReceipt? CommandVerification { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeveloperPatchVerificationReceipt? PatchVerification { get; set; }
}

public sealed class DeveloperCommandVerificationReceipt
{
    public short SchemaVersion { get; set; }
    public string BindingSha256 { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkspaceSnapshotContractId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkspaceSnapshotSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AuthenticationContractId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AuthenticationAlgorithm { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AuthenticationKeyId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? AuthenticationTrustBundleSequence { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AuthenticationSignatureBase64 { get; set; }
}

public sealed class DeveloperPatchVerificationReceipt
{
    public short SchemaVersion { get; set; }
    public int ChangeCount { get; set; }
    public string PatchSetSha256 { get; set; } = string.Empty;
    public string BindingSha256 { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkspaceSnapshotContractId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkspaceSnapshotSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AuthenticationContractId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AuthenticationAlgorithm { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AuthenticationKeyId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? AuthenticationTrustBundleSequence { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AuthenticationSignatureBase64 { get; set; }
}

public sealed class DeveloperSession
{
    public Guid SessionId { get; set; } = Guid.NewGuid();
    public string WorkItemId { get; set; } = string.Empty;
    public int Round { get; set; }
    public int LlmCalls { get; set; }
    public int ReadFiles { get; set; }
    public int Searches { get; set; }
    public int Writes { get; set; }
    public int Builds { get; set; }
    public int Tests { get; set; }
    public int TeamMessages { get; set; }
    public bool DiffInspected { get; set; }
    public bool HasChanges { get; set; }
    public int WorkspaceMutationGeneration { get; set; }
    public int LastSuccessfulBuildGeneration { get; set; } = -1;
    public int LastSuccessfulTestGeneration { get; set; } = -1;
    public int LastCommandBackedBuildGeneration { get; set; } = -1;
    public int LastCommandBackedTestGeneration { get; set; } = -1;
    public int LastBoundCommandBuildGeneration { get; set; } = -1;
    public int LastBoundCommandTestGeneration { get; set; } = -1;
    public int LastBoundPatchGeneration { get; set; } = -1;
    public int LastBoundPatchChangeCount { get; set; }
    public string LastBoundPatchSetSha256 { get; set; } = string.Empty;
    public int LastSnapshotBoundBuildGeneration { get; set; } = -1;
    public int LastSnapshotBoundTestGeneration { get; set; } = -1;
    public int LastSnapshotBoundPatchGeneration { get; set; } = -1;
    public int LastAuthenticatedBuildGeneration { get; set; } = -1;
    public int LastAuthenticatedTestGeneration { get; set; } = -1;
    public int LastAuthenticatedPatchGeneration { get; set; } = -1;
    public string LastBuildWorkspaceSnapshotSha256 { get; set; } = string.Empty;
    public string LastTestWorkspaceSnapshotSha256 { get; set; } = string.Empty;
    public string LastPatchWorkspaceSnapshotSha256 { get; set; } = string.Empty;
    public List<DeveloperObservation> Observations { get; set; } = [];
}

public sealed class DeveloperExecutionBudget
{
    public int MaxRounds { get; set; } = 24;
    public int MaxReadFiles { get; set; } = 40;
    public int MaxSearches { get; set; } = 20;
    public int MaxWrites { get; set; } = 12;
    public int MaxBuilds { get; set; } = 4;
    public int MaxTests { get; set; } = 4;
    public int MaxTeamMessages { get; set; } = 8;
    public int MaxLlmCalls { get; set; } = 24;
    public int MaxRepeatedActions { get; set; } = 2;
    public int MaxActionCyclePeriod { get; set; } = 5;
    public int ActionCycleRequiredRepeats { get; set; } = 4;
    public int MaxConsecutiveNoProgressActions { get; set; } = 4;
    public int MaxObservationCharacters { get; set; } = 60_000;
    public int MaxTotalPromptCharacters { get; set; } = 500_000;
}

