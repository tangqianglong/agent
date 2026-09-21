using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class CommandArgumentUnicodeBoundaryTests
{
    // Use integer theory identities: malformed UTF16 must not be rewritten by test-data serialization.
    public static TheoryData<int> UnsafeCases => new() { 0, 1, 2, 3, 4, 5, 6, 7 };

    public static TheoryData<int> MalformedCases => new() { 0, 1, 2, 3 };

    internal static string UnsafeArgument(int caseId) => "--property:Name=private-" + (caseId switch
    {
        0 => "\uD800",
        1 => "\uDC00",
        2 => "\uD800x",
        3 => "\uDC00\uD800",
        4 => "cafe\u0301",
        5 => "\u1100\u1161",
        6 => "\u212B",
        7 => "q\u0307\u0323",
        _ => throw new ArgumentOutOfRangeException(nameof(caseId))
    });

    internal static string CanonicalAlias(string value) =>
        JsonSerializer.SerializeToElement(value).GetString()!.Normalize(NormalizationForm.FormC);

    [Theory]
    [MemberData(nameof(UnsafeCases))]
    public void CanonicalIdentityControl_DistinctArgumentTextCollapsesUnderExistingSerializer(int caseId)
    {
        var argument = UnsafeArgument(caseId);
        var alias = CanonicalAlias(argument);

        Assert.NotEqual(argument, alias);
        Assert.True(alias.IsNormalized(NormalizationForm.FormC));
        Assert.Equal(
            CanonicalJsonV1.Serialize(new { Arguments = new[] { "build", argument } }),
            CanonicalJsonV1.Serialize(new { Arguments = new[] { "build", alias } }));
        Assert.True(CommandArgumentPolicy.TryValidate(["build", alias], out var error), error);
    }

    [Theory]
    [MemberData(nameof(UnsafeCases))]
    public void VectorAdmission_RejectsUnsafeUnicodeWithoutEchoOrMutation(int caseId)
    {
        var argument = UnsafeArgument(caseId);
        var arguments = new[] { "build", argument };

        Assert.False(CommandArgumentPolicy.TryValidate(arguments, out var error));
        Assert.Equal("Command argument at index 1 must be well-formed Unicode in NFC.", error);
        var exception = Assert.Throws<ArgumentException>(() =>
            CommandArgumentPolicy.EnsureValid(arguments, "arguments"));
        Assert.Equal("arguments", exception.ParamName);
        Assert.DoesNotContain("private-", exception.Message, StringComparison.Ordinal);
        Assert.Same(argument, arguments[1]);
    }

    [Theory]
    [MemberData(nameof(UnsafeCases))]
    public void FormattedAdmission_RejectsUnsafeUnicodeWithoutEcho(int caseId)
    {
        var formatted = "build " + UnsafeArgument(caseId);

        Assert.False(CommandArgumentPolicy.TryValidateFormatted(formatted, out var error));
        Assert.Equal("Formatted command arguments must be well-formed Unicode in NFC.", error);
        var exception = Assert.Throws<ArgumentException>(() =>
            CommandArgumentPolicy.EnsureFormattedValid(formatted, "arguments"));
        Assert.DoesNotContain("private-", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(UnsafeCases))]
    public void Display_RejectsBeforeFormattingInsteadOfSilentlyNormalizing(int caseId)
    {
        Assert.Throws<ArgumentException>(() =>
            CommandDisplay.FormatArguments(["build", UnsafeArgument(caseId)]));
    }

    [Theory]
    [MemberData(nameof(MalformedCases))]
    public async Task Runner_RejectsLogicalUnicodeBeforeProcessStart(int caseId)
    {
        var command = new ShellCommand("dotnet", ["build", UnsafeArgument(caseId)], Directory.GetCurrentDirectory());
        var invocation = new ProcessInvocation("unicode-boundary-no-such-executable", ["build"], command.WorkingDirectory);

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            new ProcessRunner(new AgentOptions()).RunAsync(invocation, command, null, CancellationToken.None));

        Assert.Equal("logicalCommand.Arguments", error.ParamName);
    }

    [Theory]
    [MemberData(nameof(MalformedCases))]
    public async Task Runner_RejectsInvocationUnicodeBeforeProcessStart(int caseId)
    {
        var command = new ShellCommand("dotnet", ["build"], Directory.GetCurrentDirectory());
        var invocation = new ProcessInvocation("unicode-boundary-no-such-executable",
            ["build", UnsafeArgument(caseId)], command.WorkingDirectory);

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            new ProcessRunner(new AgentOptions()).RunAsync(invocation, command, null, CancellationToken.None));

        Assert.Equal("invocation.Arguments", error.ParamName);
    }

    [Theory]
    [InlineData("cafe\u0301")]
    [InlineData("\u1100\u1161")]
    [InlineData("\u212B")]
    [InlineData("q\u0307\u0323")]
    [InlineData("\u2000")]
    [InlineData("\u2001")]
    public async Task Runner_RawTransportPreservesWellFormedNonNfcTextWithoutCreatingAnIdentity(string argument)
    {
        Assert.False(argument.IsNormalized(NormalizationForm.FormC));
        var command = new ShellCommand("dotnet", ["build", argument], Directory.GetCurrentDirectory());
        var invocation = new ProcessInvocation("unicode-boundary-no-such-executable", command.Arguments, command.WorkingDirectory);

        var result = await new ProcessRunner(new AgentOptions()).RunAsync(invocation, command, null, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Failed, result.Status);
        Assert.Equal("build " + (argument.Any(char.IsWhiteSpace) ? $"\"{argument}\"" : argument), result.Arguments);
        Assert.Same(argument, command.Arguments[1]);
        Assert.Same(argument, invocation.Arguments[1]);
        Assert.Equal(CommandHardPolicyDisposition.Deny,
            CreateRealHardPolicy().Evaluate(command).Disposition);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ASCII")]
    [InlineData("caf\u00E9")]
    [InlineData("\uAC00")]
    [InlineData("\u00C5")]
    [InlineData("q\u0323\u0307")]
    [InlineData("\uD83D\uDE80")]
    [InlineData("\uFFFD")]
    [InlineData("中文 参数")]
    [InlineData("\uFB01")]
    public void ValidUnicode_PreservesExactTextIncludingCompatibilityCharacters(string argument)
    {
        var arguments = new[] { "build", argument };

        Assert.True(CommandArgumentPolicy.TryValidate(arguments, out var error), error);
        var formatted = CommandDisplay.FormatArguments(arguments);
        Assert.True(CommandArgumentPolicy.TryValidateFormatted(formatted, out error), error);
        Assert.Same(argument, arguments[1]);
        Assert.Equal("build " + (argument.Length == 0 ? "\"\"" : argument.Any(char.IsWhiteSpace) ? $"\"{argument}\"" : argument), formatted);
        var evaluation = CreateRealHardPolicy().Evaluate(new ShellCommand("dotnet", arguments, Directory.GetCurrentDirectory()));
        Assert.Equal(CommandHardPolicyDisposition.Pass, evaluation.Disposition);
        Assert.Equal(argument, evaluation.NormalizedCommand!.Arguments[1]);
    }

    [Fact]
    public void EffectivePolicyMarker_ChangesIdentityWithoutChangingCanonicalOrReplayContracts()
    {
        var security = Security();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Directory.GetCurrentDirectory()))
            .Replace('\\', '/').Normalize(NormalizationForm.FormC);
        if (OperatingSystem.IsWindows()) root = root.ToLowerInvariant();
        var oldDescriptor = new
        {
            ContractId = "command-hard-policy/effective/v1",
            SchemaVersion = CommandHardPolicyContract.CurrentSchemaVersion,
            AllowedExecutables = new[] { "dotnet" },
            Capabilities = security.CommandCapabilities.Select(pair => new
            {
                Executable = pair.Key.ToLowerInvariant(),
                AllowedVerbs = AgentCommandCapabilityPolicyContract.ParseTokens(pair.Value.AllowedVerbs)
                    .Select(value => value.ToLowerInvariant()).OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                pair.Value.RequireIsolation,
                pair.Value.RequireWorkspaceContainment,
                pair.Value.EnvironmentPolicy,
                DeniedArgumentPrefixes = AgentCommandCapabilityPolicyContract.ParseTokens(pair.Value.DeniedArgumentPrefixes)
                    .Select(value => value.ToLowerInvariant()).OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                BackendIsolated = true
            }).OrderBy(value => value.Executable, StringComparer.Ordinal).ToArray(),
            AllowedWorkspaceRootSha256 = new[] { Hash(Encoding.UTF8.GetBytes(root)) },
            Backend = "unicode-boundary-test",
            ArgumentPolicyContractId = "command-argument-policy/v1",
            PathPolicyContractId = "safe-workspace-path-policy/v1"
        };
        var oldHash = Hash(CanonicalJsonV1.SerializeToUtf8Bytes(oldDescriptor));
        var evaluation = CreateRealHardPolicy().Evaluate(new ShellCommand("dotnet", ["build"], Directory.GetCurrentDirectory()));

        Assert.Equal(CommandHardPolicyDisposition.Pass, evaluation.Disposition);
        Assert.NotEqual(oldHash, evaluation.PolicySha256);
        Assert.Equal(evaluation.PolicySha256,
            CreateRealHardPolicy().Evaluate(new ShellCommand("dotnet", ["build"], Directory.GetCurrentDirectory())).PolicySha256);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static AgentSecurityOptions Security() => new()
    {
        AllowedWorkspaceRoots = [Directory.GetCurrentDirectory()],
        AllowedExecutables = ["dotnet"]
    };

    internal static CommandHardPolicyEvaluator CreateRealHardPolicy()
    {
        var security = Security();
        return new CommandHardPolicyEvaluator(security, new NoDispatchBackend(), new ProjectPathValidator(security));
    }

    private sealed class NoDispatchBackend : ICommandExecutionBackend
    {
        public string Name => "unicode-boundary-test";
        public bool IsIsolated(string executable) => true;
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Admission tests must not dispatch commands.");
    }
}
