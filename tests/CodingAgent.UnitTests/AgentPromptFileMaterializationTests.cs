using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class AgentPromptFileMaterializationTests
{
    private const string Path = "src/README.md";
    private const string NextPath = "src/ZZZREADME.md";
    private const int LargeCharacters = 4 * 1024 * 1024;
    private const long AllocationCeiling = 512 * 1024;

    public static IEnumerable<object[]> RejectedFiles() =>
        from role in new[] { "Planner", "Reviewer", "Developer" }
        from field in new[] { "content", "hash" }
        from unicode in new[] { false, true }
        select new object[] { role, field, unicode };

    [Theory]
    [MemberData(nameof(RejectedFiles))]
    public void FileBlocks_RejectedOptionalTextIsNotMaterialized(string role, string field, bool unicode)
    {
        // Own the input before measurement. This is incremental managed allocation on the
        // calling thread, not RSS, a benchmark or a bound on index construction/other threads.
        var large = new string(unicode ? '中' : 'x', LargeCharacters);
        var scenario = Scenario.Create(role, field == "content" ? large : "small",
            field == "hash" ? large : "hash", required: false);
        Assert.Null(scenario.Invoke()); // Warm the same fully synchronous production path.
        scenario.ResetEvidence();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var error = scenario.Invoke();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(error);
        Assert.InRange(allocated, 0, AllocationCeiling);
        var prompt = Assert.Single(scenario.Client.Prompts);
        Assert.DoesNotContain(large, prompt, StringComparison.Ordinal);
        if (role != "Planner" || field == "content")
            Assert.DoesNotContain(BlockPrefix(role, Path), prompt, StringComparison.Ordinal);
        AssertReservation(scenario);
    }

    [Theory]
    [InlineData("content", false)]
    [InlineData("content", true)]
    [InlineData("hash", false)]
    [InlineData("hash", true)]
    public void FileBlocks_RequiredDeveloperFileFailsBeforeMaterialization(string field, bool unicode)
    {
        var large = new string(unicode ? '中' : 'x', LargeCharacters);
        var scenario = Scenario.Create("Developer", field == "content" ? large : "small",
            field == "hash" ? large : "hash");
        Assert.IsType<InvalidOperationException>(scenario.Invoke());
        scenario.ResetEvidence();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var error = scenario.Invoke();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Contains("目标文件", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
        Assert.InRange(allocated, 0, AllocationCeiling);
        Assert.Empty(scenario.Client.Prompts);
        AssertReservation(scenario);
    }

    public static IEnumerable<object[]> AcceptedFiles() =>
        from role in new[] { "Planner", "Reviewer", "Developer" }
        from shape in new[] { "ascii", "unicode", "empty", "null-hash" }
        select new object[] { role, shape };

    [Theory]
    [MemberData(nameof(AcceptedFiles))]
    public void FileBlocks_AcceptedBytesAndOperationIdentityStayUnchanged(string role, string shape)
    {
        var content = shape switch { "unicode" => "中文 😀\r\nline2", "empty" => "", _ => "source-line\nnext-line" };
        var hash = shape == "null-hash" ? null : "exact-hash";
        var scenario = Scenario.Create(role, content, hash);
        Assert.Null(scenario.Invoke());
        var prompt = Assert.Single(scenario.Client.Prompts);
        Assert.Contains(Block(role, Path, content, hash), prompt, StringComparison.Ordinal);
        Assert.Equal(ExpectedOperation(role, scenario), Assert.Single(scenario.Client.Operations));
        AssertReservation(scenario);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public void FileBlocks_DeveloperSectionBudgetCountsExactUtf16AndDelimiters(int delta, bool unicode)
    {
        var content = new string(unicode ? '中' : 'a', 257) + "😀";
        var scenario = Scenario.Create("Developer", content);
        var block = Block("Developer", Path, content, "hash");
        scenario.Options.MaxDeveloperContextCharacters = block.Length + delta;
        var error = scenario.Invoke();
        if (delta < 0)
        {
            Assert.IsType<InvalidOperationException>(error);
            Assert.Empty(scenario.Client.Prompts);
        }
        else
        {
            Assert.Null(error);
            Assert.Contains(block, Assert.Single(scenario.Client.Prompts), StringComparison.Ordinal);
        }
        AssertReservation(scenario);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    public void FileBlocks_PlannerRemainingBudgetPreservesAllOrNothingAppend(int delta, bool unicode)
    {
        var content = new string(unicode ? '中' : 'a', 1024) + "😀";
        var scenario = Scenario.Create("Planner", content);
        Assert.Null(scenario.Invoke());
        var block = Block("Planner", Path, content, "hash");
        var full = Assert.Single(scenario.Client.Prompts);
        var prefix = full.IndexOf(block, StringComparison.Ordinal);
        Assert.True(prefix >= 0);
        scenario.Options.MaxAgentPromptCharacters = prefix + block.Length + delta;
        scenario.ResetEvidence();
        Assert.Null(scenario.Invoke());
        var actual = Assert.Single(scenario.Client.Prompts);
        Assert.Equal(delta < 0 ? full[..prefix] : full, actual);
        AssertReservation(scenario);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FileBlocks_ReviewerRejectionDoesNotAppendPartialHeader(bool unicode)
    {
        var content = new string(unicode ? '中' : 'a', 1024) + "😀";
        var scenario = Scenario.Create("Reviewer", content);
        Assert.Null(scenario.Invoke());
        var block = Block("Reviewer", Path, content, "hash");
        var full = Assert.Single(scenario.Client.Prompts);
        var prefix = full.IndexOf(block, StringComparison.Ordinal);
        Assert.True(prefix >= 0);
        scenario.Options.MaxAgentPromptCharacters = prefix + block.Length - 1;
        scenario.ResetEvidence();
        Assert.Null(scenario.Invoke());
        Assert.Equal(full.Remove(prefix, block.Length), Assert.Single(scenario.Client.Prompts));
        AssertReservation(scenario);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    public void FileBlocks_ReviewerFinalPromptHardLimitIsNotRelaxed(int delta, bool unicode)
    {
        var scenario = Scenario.Create("Reviewer", new string(unicode ? '中' : 'a', 512));
        Assert.Null(scenario.Invoke());
        var full = Assert.Single(scenario.Client.Prompts);
        scenario.Options.MaxAgentPromptCharacters = full.Length + delta;
        scenario.ResetEvidence();
        var error = scenario.Invoke();
        if (delta < 0)
        {
            Assert.IsType<InvalidOperationException>(error);
            Assert.Empty(scenario.Client.Prompts);
        }
        else
        {
            Assert.Null(error);
            Assert.Equal(full, Assert.Single(scenario.Client.Prompts));
        }
        AssertReservation(scenario);
    }

    [Theory]
    [InlineData("Planner")]
    [InlineData("Reviewer")]
    [InlineData("Developer")]
    public void FileBlocks_ExistingSkipVersusBreakAndLaterFileSemanticsStayUnchanged(string role)
    {
        var scenario = Scenario.Create(role, new string('x', 10_000), required: false, followup: true);
        Assert.Null(scenario.Invoke());
        var prompt = Assert.Single(scenario.Client.Prompts);
        Assert.DoesNotContain(BlockPrefix(role, Path), prompt, StringComparison.Ordinal);
        if (role == "Reviewer") Assert.DoesNotContain(BlockPrefix(role, NextPath), prompt, StringComparison.Ordinal);
        else Assert.Contains(Block(role, NextPath, "selected-next", "hash"), prompt, StringComparison.Ordinal);
        AssertReservation(scenario);
    }

    [Theory]
    [InlineData("Planner")]
    [InlineData("Reviewer")]
    [InlineData("Developer")]
    public void FileBlocks_ClientExceptionAndReservationDisposalStayUnchanged(string role)
    {
        var scenario = Scenario.Create(role, "small");
        var failure = new IOException("model failure");
        scenario.Client.Failure = failure;
        Assert.Same(failure, scenario.Invoke());
        AssertReservation(scenario);
    }

    private static void AssertReservation(Scenario scenario)
    {
        Assert.Equal(1, scenario.Gate.Acquires);
        Assert.Equal(1, scenario.Gate.Disposals);
        Assert.Equal(scenario.Options.MaxAgentPromptCharacters, scenario.Gate.LastWeight);
    }

    private static string BlockPrefix(string role, string path) => role switch
    {
        "Planner" => $"\n--- {path} ---\n",
        "Reviewer" => $"\n--- CURRENT TARGET {path} SHA256=",
        _ => $"\n--- FILE {path} SHA256="
    };

    private static string Block(string role, string path, string content, string? hash) => role switch
    {
        "Planner" => $"\n--- {path} ---\n{content}{Environment.NewLine}",
        "Reviewer" => $"\n--- CURRENT TARGET {path} SHA256={hash} ---\n{content}\n--- END CURRENT TARGET ---\n",
        _ => $"\n--- FILE {path} SHA256={hash} ---\n{content}\n--- END FILE ---\n"
    };

    private static LlmOperationContext ExpectedOperation(string role, Scenario scenario) => role switch
    {
        "Planner" => LlmOperationContext.PlannerCreatePlan,
        "Reviewer" => LlmOperationContextFactory.Reviewer("step",
            LlmOperationContextFactory.ReviewerPatchIdentity("step", scenario.Patch), "CorrectnessArchitect"),
        _ => LlmOperationContextFactory.DeveloperPatch("step", null, false, false)
    };

    private sealed class Scenario
    {
        public required string Role { get; init; }
        public required TaskStep Step { get; init; }
        public required TaskPlan Plan { get; init; }
        public required ProjectIndex Index { get; init; }
        public CodePatch Patch { get; } = new() { WorkItemId = "step", Summary = "unchanged" };
        public AgentOptions Options { get; } = new()
        { MaxAgentPromptCharacters = 4096, MaxDeveloperContextCharacters = 1024, ReviewerFanOut = 1 };
        public Client Client { get; } = new();
        public Gate Gate { get; } = new();
        public Exception? Invoke()
        {
            Task task = Role switch
            {
                "Planner" => new PlannerAgent(Client, Options, Gate)
                    .CreatePlanAsync(new PlannerContext("requirement", Index, []), CancellationToken.None),
                "Reviewer" => new ReviewerAgent(Client, Options, Gate)
                    .ReviewAsync(new ReviewerContext("requirement", Plan, Step, Patch, Index), CancellationToken.None),
                _ => new DeveloperAgent(Client, Options, null, null, Gate)
                    .CreatePatchAsync(new DeveloperContext(Step, Plan, Index, null, null), CancellationToken.None)
            };
            Assert.True(task.IsCompleted, "Allocation probe must stay on the measured thread; no pending collaborator is allowed.");
            return Record.Exception(task.GetAwaiter().GetResult);
        }
        public void ResetEvidence()
        { Client.Prompts.Clear(); Client.Operations.Clear(); Gate.Acquires = Gate.Disposals = 0; }
        public static Scenario Create(string role, string content, string? hash = "hash", bool required = true, bool followup = false)
        {
            var step = new TaskStep { Id = "step", Title = "work", Description = "implement", AllowedPaths = ["src/**"], TargetFiles = [Path] };
            var files = new List<ProjectFileEntry>
            { new() { RelativePath = Path, Extension = ".md", Content = content, ContentHash = hash!, Size = content.Length } };
            if (followup)
            {
                files.Add(new ProjectFileEntry { RelativePath = NextPath, Extension = ".md", Content = "selected-next", ContentHash = "hash" });
                if (role == "Reviewer") step.TargetFiles.Add(NextPath);
            }
            if (role == "Developer" && !required)
            {
                step.TargetFiles = ["src/required.cs"];
                files.Add(new ProjectFileEntry { RelativePath = "src/required.cs", Extension = ".cs", Content = "required", ContentHash = "hash" });
            }
            return new Scenario
            { Role = role, Step = step, Plan = new TaskPlan { Goal = "goal", Steps = [step] }, Index = new ProjectIndex { Files = files } };
        }
    }

    private sealed class Client : IAgentJsonClient
    {
        public List<string> Prompts { get; } = [];
        public List<LlmOperationContext> Operations { get; } = [];
        public Exception? Failure { get; set; }
        public Task<T> CompleteAsync<T>(string system, string user, CancellationToken token) => throw new NotSupportedException();
        public Task<T> CompleteAsync<T>(LlmOperationContext operation, AgentModelPurpose purpose, string system, string user, CancellationToken token)
        {
            Prompts.Add(user); Operations.Add(operation);
            if (Failure is not null) return Task.FromException<T>(Failure);
            object result = typeof(T) == typeof(TaskPlan) ? new TaskPlan() : typeof(T) == typeof(CodePatch)
                ? new CodePatch() : new ReviewResult { Approved = true, Summary = "accepted" };
            return Task.FromResult((T)result);
        }
    }

    private sealed class Gate : IAgentPromptMemoryGate
    {
        public int Acquires, Disposals, LastWeight;
        public ValueTask<IDisposable> AcquireAsync(int maximumPromptCharacters, CancellationToken token)
        { Acquires++; LastWeight = maximumPromptCharacters; return ValueTask.FromResult<IDisposable>(new Lease(this)); }
        private sealed class Lease(Gate owner) : IDisposable { public void Dispose() => owner.Disposals++; }
    }
}
