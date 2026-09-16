using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;

namespace CodingAgent.Infrastructure.Tools;

// Invocation-local custody, not a public wire model or a concurrency/sandbox boundary.
// The executor admits edit count and metadata cost before copying this graph.
internal sealed class DeveloperToolActionSnapshot
{
    private readonly DeveloperAction source;
    private bool integrityLost;

    private DeveloperToolActionSnapshot(DeveloperAction source, DeveloperAction value)
    {
        this.source = source;
        Value = value;
    }

    // Keep this value private when it is an integrity reference. Provider dispatch needs a
    // second guarded copy. Strings are immutable; edit lists and objects are deep-copied.
    internal DeveloperAction Value { get; }

    internal static DeveloperToolActionSnapshot Capture(DeveloperAction source)
    {
        DeveloperAction value = source switch
        {
            SearchTextAction x => new SearchTextAction { Query = x.Query, PathGlob = x.PathGlob, Limit = x.Limit },
            ListFilesAction x => new ListFilesAction { PathGlob = x.PathGlob },
            ReadFileAction x => new ReadFileAction { FilePath = x.FilePath },
            ReadFileRangeAction x => new ReadFileRangeAction { FilePath = x.FilePath, StartLine = x.StartLine, EndLine = x.EndLine },
            FindSymbolAction x => new FindSymbolAction { Query = x.Query, Limit = x.Limit },
            FindReferencesAction x => new FindReferencesAction { SymbolId = x.SymbolId, Limit = x.Limit },
            InspectProjectAction x => new InspectProjectAction { ProjectPath = x.ProjectPath },
            ApplyTextEditsAction x => new ApplyTextEditsAction { Edits = x.Edits.Select(CopyEdit).ToList() },
            GetDiffAction => new GetDiffAction(),
            BuildAction => new BuildAction(),
            TestAction x => new TestAction { ProjectPath = x.ProjectPath },
            ReadTeamMessagesAction x => new ReadTeamMessagesAction { AfterSequence = x.AfterSequence, Limit = x.Limit },
            SendTeamMessageAction x => new SendTeamMessageAction { Content = x.Content, RecipientRole = x.RecipientRole },
            FinishAction x => new FinishAction { Summary = x.Summary },
            AbortAction x => new AbortAction { Message = x.Message },
            _ => throw new InvalidOperationException($"不支持的 DeveloperAction：{source.GetType().Name}")
        };
        value.Reason = source.Reason;
        return new DeveloperToolActionSnapshot(source, value);
    }

    internal void EnsureUnchanged(string message = "Developer tool action changed after admission.")
    {
        if (!integrityLost && SameAction(source, Value)) return;
        integrityLost = true;
        // Outside model-correctable exceptions and optional receipt-signing fallback.
        // Never include action payloads, paths or secret-bearing callback data in this error.
        throw new DeveloperSessionStepIntegrityException(message);
    }

    private static TextEdit CopyEdit(TextEdit x) => new()
    {
        FilePath = x.FilePath, Operation = x.Operation, ExpectedFileHash = x.ExpectedFileHash,
        OldText = x.OldText, StartLine = x.StartLine, StartColumn = x.StartColumn,
        EndLine = x.EndLine, EndColumn = x.EndColumn, Replacement = x.Replacement, Reason = x.Reason
    };

    // Direct ordinal equality preserves exact UTF-16, including unpaired surrogates.
    // A JSON serialize/deserialize round trip would not preserve every such value.
    private static bool SameAction(DeveloperAction source, DeveloperAction value) =>
        source.GetType() == value.GetType() && source.Reason == value.Reason && ((source, value) switch
        {
            (SearchTextAction x, SearchTextAction y) => x.Query == y.Query && x.PathGlob == y.PathGlob && x.Limit == y.Limit,
            (ListFilesAction x, ListFilesAction y) => x.PathGlob == y.PathGlob,
            (ReadFileAction x, ReadFileAction y) => x.FilePath == y.FilePath,
            (ReadFileRangeAction x, ReadFileRangeAction y) => x.FilePath == y.FilePath && x.StartLine == y.StartLine && x.EndLine == y.EndLine,
            (FindSymbolAction x, FindSymbolAction y) => x.Query == y.Query && x.Limit == y.Limit,
            (FindReferencesAction x, FindReferencesAction y) => x.SymbolId == y.SymbolId && x.Limit == y.Limit,
            (InspectProjectAction x, InspectProjectAction y) => x.ProjectPath == y.ProjectPath,
            (ApplyTextEditsAction x, ApplyTextEditsAction y) => SameEdits(x.Edits, y.Edits),
            (GetDiffAction, GetDiffAction) or (BuildAction, BuildAction) => true,
            (TestAction x, TestAction y) => x.ProjectPath == y.ProjectPath,
            (ReadTeamMessagesAction x, ReadTeamMessagesAction y) => x.AfterSequence == y.AfterSequence && x.Limit == y.Limit,
            (SendTeamMessageAction x, SendTeamMessageAction y) => x.Content == y.Content && x.RecipientRole == y.RecipientRole,
            (FinishAction x, FinishAction y) => x.Summary == y.Summary,
            (AbortAction x, AbortAction y) => x.Message == y.Message,
            _ => false
        });

    private static bool SameEdits(List<TextEdit>? source, List<TextEdit>? value)
    {
        // Check shape before traversal: replacement with an oversized/null list cannot add work.
        if (source is null || value is null || source.Count != value.Count) return false;
        for (var i = 0; i < value.Count; i++)
        {
            var x = source[i]; var y = value[i];
            if (x is null || y is null || x.FilePath != y.FilePath || x.Operation != y.Operation ||
                x.ExpectedFileHash != y.ExpectedFileHash || x.OldText != y.OldText ||
                x.StartLine != y.StartLine || x.StartColumn != y.StartColumn ||
                x.EndLine != y.EndLine || x.EndColumn != y.EndColumn ||
                x.Replacement != y.Replacement || x.Reason != y.Reason) return false;
        }
        return true;
    }
}
