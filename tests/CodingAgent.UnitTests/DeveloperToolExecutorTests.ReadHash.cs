using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed partial class DeveloperToolExecutorTests
{
    [Theory]
    [InlineData("utf8", false)]
    [InlineData("utf8-bom", false)]
    [InlineData("utf16-le", false)]
    [InlineData("utf16-be", false)]
    [InlineData("utf32-le", false)]
    [InlineData("utf32-be", false)]
    [InlineData("utf8", true)]
    [InlineData("utf8-bom", true)]
    [InlineData("utf16-le", true)]
    [InlineData("utf16-be", true)]
    [InlineData("utf32-le", true)]
    [InlineData("utf32-be", true)]
    public async Task ReadTools_ReturnFullTextEditHashBeforeRangeFormatting(string encodingName, bool range)
    {
        const string baseline = "// 数据 😀\r\npublic static class Calculator { public static int Add() { return 0; } }\r\n// tail\r\n";
        Encoding encoding = encodingName switch
        {
            "utf8" => new UTF8Encoding(false),
            "utf8-bom" => new UTF8Encoding(true),
            "utf16-le" => new UnicodeEncoding(false, true),
            "utf16-be" => new UnicodeEncoding(true, true),
            "utf32-le" => new UTF32Encoding(false, true),
            "utf32-be" => new UTF32Encoding(true, true),
            _ => throw new ArgumentOutOfRangeException(nameof(encodingName))
        };
        var sourceFile = Path.Combine(_source, "src", "Update.cs");
        var sourceBytes = encoding.GetPreamble().Concat(encoding.GetBytes(baseline)).ToArray();
        await File.WriteAllBytesAsync(sourceFile, sourceBytes);
        var (tools, _) = CreateSut();
        var session = await tools.OpenAsync(CreateContext(), CancellationToken.None);
        try
        {
            var read = await tools.ExecuteAsync(session, range
                ? new ReadFileRangeAction { FilePath = "src/Update.cs", StartLine = 2, EndLine = 2 }
                : new ReadFileAction { FilePath = "src/Update.cs" }, CancellationToken.None);
            Assert.True(read.Success);
            var expectedHash = ReadHashFromObservation(read);
            Assert.Equal(Hash(baseline), expectedHash); // UTF-8 decoded text, not BOM/raw bytes/range.
            Assert.Equal(range ? "     2: " + baseline.Split("\r\n")[1] : baseline, read.Content);
            var edited = await tools.ExecuteAsync(session, HashAuthorizedEdit(expectedHash), CancellationToken.None);
            Assert.True(edited.Success);
            var patched = baseline.Replace("return 0;", "return 1;", StringComparison.Ordinal);
            Assert.Equal(Hash(patched), Assert.Single(edited.Edits).NewHash);
            Assert.Equal(encoding.GetPreamble().Concat(encoding.GetBytes(patched)).ToArray(),
                await File.ReadAllBytesAsync(Path.Combine(session.WorkingPath, "src", "Update.cs")));
            Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(sourceFile));
        }
        finally
        {
            await tools.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task ReadFile_TruncatedContentRetainsHashOfCompleteText()
    {
        var baseline = "// " + new string('x', 2048) + "\r\npublic static int Value() { return 0; }\r\n";
        await File.WriteAllTextAsync(Path.Combine(_source, "src", "Update.cs"), baseline);
        var options = new AgentOptions
        {
            WorkspaceRoot = Path.Combine(_root, "managed-workspaces"),
            MaxDeveloperObservationCharacters = 1000
        };
        var (tools, _) = CreateSut(options: options);
        var session = await tools.OpenAsync(CreateContext(), CancellationToken.None);
        try
        {
            var read = await tools.ExecuteAsync(session,
                new ReadFileAction { FilePath = "src/Update.cs" }, CancellationToken.None);
            Assert.True(read.Success);
            Assert.InRange(read.Content.Length, 1, options.MaxDeveloperObservationCharacters);
            Assert.NotEqual(baseline, read.Content);
            var expectedHash = ReadHashFromObservation(read);
            Assert.Equal(Hash(baseline), expectedHash);
            Assert.NotEqual(Hash(read.Content), expectedHash);
            Assert.True((await tools.ExecuteAsync(session,
                HashAuthorizedEdit(expectedHash), CancellationToken.None)).Success);
        }
        finally
        {
            await tools.CloseAsync(session, CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunSession_EditUsesOnlyHashExposedToModelByReadTool(bool range)
    {
        // The model double has no source hash or index content. It must copy the actual
        // observation from its prompt. Commands remain simulated; file tools/signing are real.
        const string baseline = "public static class Calculator { public static int Value() { return 0; } }\n";
        var sourceFile = Path.Combine(_source, "src", "Update.cs");
        await File.WriteAllTextAsync(sourceFile, baseline);
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("read-hash");
        using var authenticator = fixture.CreateAuthenticator(
            key, 1, new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var options = new AgentOptions
        {
            WorkspaceRoot = Path.Combine(_root, "managed-workspaces"),
            RequireAuthenticatedDeveloperVerificationBeforeFinish = true
        };
        var store = new LocalDeveloperSessionCheckpointStore();
        var accessor = new AgentExecutionLeaseAccessor();
        var workspace = DeveloperDurableOperationContextFactory.CreateWorkspace(
            Guid.NewGuid(), Guid.NewGuid(), "developer/step-1/candidate-1");
        var context = CreateContext() with { CommandWorkspace = workspace };
        Assert.Empty(context.ProjectIndex.Files);
        var (tools, dotnet) = CreateSut(options: options,
            executionLeaseAccessor: accessor, sessionCheckpointStore: store,
            receiptAuthenticator: authenticator);
        var model = new ReadHashJsonClient(range);
        var agent = new DeveloperAgent(model, options, tools,
            conversationMemory: null, promptMemoryGate: null, receiptAuthenticator: authenticator);
        CodePatch patch;
        using (accessor.Push(CreateLease()))
            patch = await agent.RunSessionAsync(context, Guid.NewGuid(),
                NullAgentRunProgressReporter.Instance, CancellationToken.None);
        Assert.Equal(6, model.Calls);
        Assert.Equal(Hash(baseline), model.CopiedHash);
        Assert.Equal(["restore", "build", "test"], dotnet.Calls);
        var change = Assert.Single(patch.Changes);
        Assert.Equal("src/Update.cs", change.FilePath);
        Assert.Equal(Hash(baseline), change.OriginalContentHash);
        Assert.Equal(baseline.Replace("return 0;", "return 1;", StringComparison.Ordinal), change.NewContent);
        Assert.Equal(baseline, await File.ReadAllTextAsync(sourceFile));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(options.WorkspaceRoot, "developer-sessions")));
    }

    private static string ReadHashFromObservation(DeveloperObservation observation)
    {
        // Keep Content's existing plain text/range contract. Identity is an explicit token
        // in the existing Summary, so no observation JSON schema/replay tuple change is needed.
        var match = Regex.Match(observation.Summary, @"expectedFileHash=([A-F0-9]{64})$",
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        Assert.True(match.Success, "Successful file reads must expose the full decoded-text edit hash.");
        return match.Groups[1].Value;
    }

    private static ApplyTextEditsAction HashAuthorizedEdit(string expectedHash) => new()
    {
        Edits = [new TextEdit
        {
            FilePath = "src/Update.cs", Operation = PatchOperation.Update,
            ExpectedFileHash = expectedHash, OldText = "return 0;", Replacement = "return 1;"
        }]
    };

    private sealed class ReadHashJsonClient(bool range) : IAgentJsonClient
    {
        public int Calls { get; private set; }
        public string? CopiedHash { get; private set; }

        public Task<T> CompleteAsync<T>(string systemPrompt, string userPrompt, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(typeof(DeveloperAction), typeof(T));
            Assert.Contains("expectedFileHash", systemPrompt, StringComparison.Ordinal);
            DeveloperAction action;
            switch (++Calls)
            {
                case 1:
                    action = range
                        ? new ReadFileRangeAction { FilePath = "src/Update.cs", StartLine = 1, EndLine = 1 }
                        : new ReadFileAction { FilePath = "src/Update.cs" };
                    break;
                case 2:
                    const string prefix = "OBSERVATION ";
                    var observationLine = Assert.Single(userPrompt.Split(Environment.NewLine),
                        line => line.StartsWith(prefix, StringComparison.Ordinal));
                    var observation = JsonSerializer.Deserialize<DeveloperObservation>(observationLine[prefix.Length..]);
                    Assert.NotNull(observation);
                    Assert.True(observation.Success);
                    CopiedHash = ReadHashFromObservation(observation);
                    action = HashAuthorizedEdit(CopiedHash);
                    break;
                case 3: action = new BuildAction(); break;
                case 4: action = new TestAction(); break;
                case 5: action = new GetDiffAction(); break;
                case 6: action = new FinishAction { Summary = "edited using the returned read hash" }; break;
                default: throw new InvalidOperationException("Unexpected model round.");
            }
            return Task.FromResult((T)(object)action);
        }
    }
}
