using System.Collections;
using System.Text.Json;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Execution;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class DockerClientOperationAdmissionTests(ITestOutputHelper output)
{
    public static TheoryData<int, bool> InvalidCases => new()
    {
        { 0, false }, { 0, true }, { 1, false }, { 1, true },
        { 2, false }, { 2, true }, { 3, false }, { 3, true },
        { 4, false }, { 4, true }, { 5, false }, { 5, true },
        { 6, false }, { 6, true }, { 7, false }, { 7, true }
    };

    [Theory]
    [MemberData(nameof(InvalidCases))]
    public void InvalidOperation_RejectsBeforeIdentityProviders(int kind, bool explicitTls)
    {
        string[] entries = kind switch
        {
            0 => [null!], 1 => ["private-value\0tail"], 2 => ["\uD800"],
            3 => [new string('x', 4097)], 4 => Enumerable.Repeat("x", 257).ToArray(),
            5 => [new string('x', 4096), new string('x', 4096), new string('x', 4096),
                new string('x', 4096), "x"], _ => ["version"]
        };
        var source = new ObservedList(entries, kind == 6 ? -1 : kind == 7 ? int.MaxValue : null);
        var fixture = new Fixture(explicitTls);
        ProcessInvocation? invocation = null;
        var error = Record.Exception(() => invocation = fixture.Policy.CreateInvocation(source, "."));
        Observe("invalid-operation", fixture, source, error, invocation);
        Rejected(error);
        Assert.Null(invocation);
        Assert.Equal(0, fixture.ExecutableCalls);
        Assert.Equal(0, fixture.TlsCalls);
        Assert.Equal(1, source.CountReads);
        Assert.Equal(0, source.Enumerations);
        if (kind is 4 or 6 or 7) Assert.Equal(0, source.IndexReads);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public void IndexedSnapshot_NeverConsumesDivergentOrPoisonedEnumeration(int behavior, bool explicitTls)
    {
        string[] entries = ["version", "--format", "fixture-only"];
        var source = new ObservedList(entries, enumerationBehavior: behavior + 1);
        var fixture = new Fixture(explicitTls);
        ProcessInvocation? invocation = null;
        var error = Record.Exception(() => invocation = fixture.Policy.CreateInvocation(source, "."));
        var aliased = invocation is not null && ReferenceEquals(invocation.Arguments, source);
        var matches = invocation is not null && !aliased && Operations(invocation, explicitTls).SequenceEqual(entries);
        Observe("indexed-snapshot", fixture, source, error, invocation, aliased, matches);
        Assert.Null(error);
        Assert.False(aliased);
        Assert.True(matches);
        Assert.Equal(1, source.CountReads);
        Assert.Equal(entries.Length, source.IndexReads);
        Assert.Equal(0, source.Enumerations);
        Assert.Equal(0, source.MoveNextCalls);
        Assert.Equal(0, source.CurrentReads);
        Assert.Equal(0, source.DisposeCalls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ProviderMutation_CannotReplaceAlreadyCapturedOperation(bool explicitTls, bool tlsMutation)
    {
        string[] entries = ["version", "original"];
        var fixture = new Fixture(explicitTls);
        Action mutate = () => entries[1] = "changed-by-provider";
        if (tlsMutation) fixture.BeforeTls = mutate; else fixture.BeforeExecutable = mutate;
        var source = new ObservedList(entries);
        var invocation = fixture.Policy.CreateInvocation(source, ".");
        var matches = !ReferenceEquals(invocation.Arguments, source) &&
            Operations(invocation, explicitTls).SequenceEqual(new[] { "version", "original" });
        Observe("provider-mutation", fixture, source, null, invocation,
            ReferenceEquals(invocation.Arguments, source), matches);
        Assert.Equal("changed-by-provider", entries[1]);
        Assert.True(matches);
        Assert.Equal(1, source.CountReads);
        Assert.Equal(2, source.IndexReads);
        Assert.Equal(0, source.Enumerations);
        Assert.Equal(1, fixture.ExecutableCalls);
        Assert.Equal(explicitTls ? 1 : 0, fixture.TlsCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AfterReturn_SourceMutationDoesNotChangeInvocation(bool explicitTls)
    {
        string[] entries = ["version", "original"];
        var fixture = new Fixture(explicitTls);
        var invocation = fixture.Policy.CreateInvocation(entries, ".");
        entries[1] = "changed-after-return";
        var matches = Operations(invocation, explicitTls).SequenceEqual(new[] { "version", "original" });
        Observe("postreturn-mutation", fixture, null, null, invocation,
            ReferenceEquals(invocation.Arguments, entries), matches);
        Assert.True(matches);
        Assert.NotSame(entries, invocation.Arguments);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public void ValidTransport_PreservesExactBoundsRawTextAndProfile(int kind, bool explicitTls)
    {
        var fixture = new Fixture(explicitTls);
        var prefix = explicitTls ? Prefix(fixture.Options) : [];
        string[] entries = kind switch
        {
            0 => Enumerable.Repeat("", 256 - prefix.Length).ToArray(),
            1 => [new string('x', 4096)],
            2 => BudgetEntries(16384 - prefix.Sum(value => value.Length)),
            _ => ["", "e\u0301", "\uD83D\uDE03", "a b", "\"quoted\"", "duplicate", "duplicate"]
        };
        var invocation = fixture.Policy.CreateInvocation(entries, ".");
        var expected = prefix.Concat(entries).ToArray();
        var matches = invocation.Arguments.SequenceEqual(expected);
        Observe("valid-control", fixture, null, null, invocation, matches: matches);
        Assert.True(matches);
        Assert.Equal(fixture.Options.DockerExecutable, invocation.FileName);
        Assert.Equal(".", invocation.WorkingDirectory);
        Assert.Equal(explicitTls, invocation.ClearEnvironment);
        Assert.Null(invocation.EnvironmentVariables);
        Assert.Equal(1, fixture.ExecutableCalls);
        Assert.Equal(explicitTls ? 1 : 0, fixture.TlsCalls);
        if (kind == 0) Assert.Equal(256, invocation.Arguments.Count);
        if (kind == 2) Assert.Equal(16384, invocation.Arguments.Sum(value => value.Length));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MergedPrefixOverflow_RejectsBeforeReturningInvocation(bool aggregate)
    {
        var fixture = new Fixture(true);
        var entries = aggregate ? BudgetEntries(16384) : Enumerable.Repeat("x", 246).ToArray();
        ProcessInvocation? invocation = null;
        var error = Record.Exception(() => invocation = fixture.Policy.CreateInvocation(entries, "."));
        Observe("merged-overflow", fixture, null, error, invocation);
        Rejected(error);
        Assert.Null(invocation);
        Assert.Equal(1, fixture.ExecutableCalls);
        Assert.Equal(1, fixture.TlsCalls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void IdentityFailure_RemainsAuthoritative(bool explicitTls, bool tlsFailure)
    {
        var expected = new InvalidOperationException("fixture-identity-failure");
        var fixture = new Fixture(explicitTls);
        Action fail = () => throw expected;
        if (tlsFailure) fixture.BeforeTls = fail; else fixture.BeforeExecutable = fail;
        ProcessInvocation? invocation = null;
        var error = Record.Exception(() => invocation = fixture.Policy.CreateInvocation(["version"], "."));
        Observe("identity-failure-control", fixture, null, error, invocation);
        Assert.Same(expected, error);
        Assert.Null(invocation);
        Assert.Equal(tlsFailure ? 0 : 1, fixture.ExecutableCalls);
        Assert.Equal(explicitTls ? 1 : 0, fixture.TlsCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InvalidContext_PrecedesUntrustedSource(bool invalidProfile)
    {
        var fixture = new Fixture(false, invalidProfile);
        var source = new ObservedList(["version"]) { CountFailure = new InvalidOperationException("source-failure") };
        ProcessInvocation? invocation = null;
        var error = Record.Exception(() => invocation = fixture.Policy.CreateInvocation(source, invalidProfile ? "." : " "));
        Observe("context-control", fixture, source, error, invocation);
        if (invalidProfile) Assert.IsType<InvalidOperationException>(error); else Assert.IsType<ArgumentException>(error);
        Assert.NotSame(source.CountFailure, error);
        Assert.Null(invocation);
        Assert.Equal(0, source.CountReads);
        Assert.Equal(0, fixture.ExecutableCalls);
        Assert.Equal(0, fixture.TlsCalls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SourceFailure_PropagatesBeforeIdentitySideEffects(bool indexFailure, bool explicitTls)
    {
        var expected = new InvalidOperationException("fixture-source-failure");
        var source = new ObservedList(["version"]);
        if (indexFailure) source.IndexFailure = expected; else source.CountFailure = expected;
        var fixture = new Fixture(explicitTls);
        ProcessInvocation? invocation = null;
        var error = Record.Exception(() => invocation = fixture.Policy.CreateInvocation(source, "."));
        Observe("source-failure", fixture, source, error, invocation);
        Assert.Same(expected, error);
        Assert.Null(invocation);
        Assert.Equal(0, fixture.ExecutableCalls);
        Assert.Equal(0, fixture.TlsCalls);
        Assert.Equal(1, source.CountReads);
        Assert.Equal(indexFailure ? 1 : 0, source.IndexReads);
        Assert.Equal(0, source.Enumerations);
    }

    private void Observe(string boundary, Fixture fixture, ObservedList? source, Exception? error,
        ProcessInvocation? invocation, bool? aliased = null, bool? matches = null) =>
        output.WriteLine(JsonSerializer.Serialize(new
        {
            boundary, exception = error?.GetType().FullName, parameter = (error as ArgumentException)?.ParamName,
            invocationReturned = invocation is not null, aliased, matches,
            fixture.ExecutableCalls, fixture.TlsCalls,
            countReads = source?.CountReads, indexReads = source?.IndexReads,
            enumerations = source?.Enumerations, moveNextCalls = source?.MoveNextCalls,
            currentReads = source?.CurrentReads, disposeCalls = source?.DisposeCalls,
            launchesProcesses = false, contactsDocker = false, writesFiles = false
        }));

    private static void Rejected(Exception? error)
    {
        var rejected = Assert.IsType<ArgumentException>(error);
        Assert.Equal("operationArguments", rejected.ParamName);
        Assert.DoesNotContain("private-value", rejected.Message, StringComparison.Ordinal);
    }

    private static string[] Operations(ProcessInvocation invocation, bool explicitTls) =>
        invocation.Arguments.Skip(explicitTls ? 11 : 0).ToArray();

    private static string[] BudgetEntries(int budget)
    {
        var entries = new List<string>();
        while (budget > 0)
        {
            var length = Math.Min(budget, 4096);
            entries.Add(new string('x', length));
            budget -= length;
        }
        return entries.ToArray();
    }

    private static string[] Prefix(AgentExecutionOptions options) =>
    [
        "--config", options.DockerCliConfigDirectory, "--host", options.DockerHost,
        "--tlsverify", "--tlscacert", options.DockerTlsCaCertificatePath,
        "--tlscert", options.DockerTlsClientCertificatePath, "--tlskey", options.DockerTlsClientKeyPath
    ];

    // Fixed in-memory identities only: no daemon, filesystem or certificate-store attestation.
    private sealed class Fixture
    {
        public AgentExecutionOptions Options { get; }
        public DockerClientInvocationPolicy Policy { get; }
        public int ExecutableCalls { get; private set; }
        public int TlsCalls { get; private set; }
        public Action? BeforeExecutable { get; set; }
        public Action? BeforeTls { get; set; }
        public Fixture(bool explicitTls, bool invalidProfile = false)
        {
            Options = new AgentExecutionOptions
            {
                DockerExecutable = DockerExecutableIdentityTestFixture.CanonicalPath,
                DockerHost = invalidProfile ? "invalid-profile" : explicitTls
                    ? "tcp://docker-sandbox.coding-agent.svc.cluster.local:2376" : string.Empty,
                DockerCliConfigDirectory = explicitTls ? "/opt/coding-agent/docker-cli-empty" : string.Empty,
                DockerTlsCaCertificatePath = explicitTls ? "/var/run/secrets/coding-agent/docker-client/ca.pem" : string.Empty,
                DockerTlsClientCertificatePath = explicitTls ? "/var/run/secrets/coding-agent/docker-client/cert.pem" : string.Empty,
                DockerTlsClientKeyPath = explicitTls ? "/var/run/secrets/coding-agent/docker-client/key.pem" : string.Empty
            };
            var executable = new CallbackDockerExecutableIdentityProvider(_ =>
            {
                ExecutableCalls++;
                BeforeExecutable?.Invoke();
                return DockerExecutableIdentityTestFixture.Create(Options.DockerExecutable);
            });
            Policy = new DockerClientInvocationPolicy(Options, executable, new TlsProvider(this));
        }
        private sealed class TlsProvider(Fixture owner) : IDockerClientTlsMaterialIdentityProvider
        {
            public DockerClientTlsMaterialIdentity ResolveAndVerify() => throw new NotSupportedException();
            public DockerClientTlsMaterialSnapshot ResolveSnapshotAndVerify()
            {
                owner.TlsCalls++;
                owner.BeforeTls?.Invoke();
                return new FixedDockerClientTlsMaterialIdentityProvider(owner.Options).ResolveSnapshotAndVerify();
            }
        }
    }

    private sealed class ObservedList(string[] entries, int? declaredCount = null, int enumerationBehavior = 0)
        : IReadOnlyList<string>
    {
        public Exception? CountFailure { get; set; }
        public Exception? IndexFailure { get; set; }
        public int CountReads { get; private set; }
        public int IndexReads { get; private set; }
        public int Enumerations { get; private set; }
        public int MoveNextCalls { get; private set; }
        public int CurrentReads { get; private set; }
        public int DisposeCalls { get; private set; }
        public int Count
        {
            get { CountReads++; if (CountFailure is not null) throw CountFailure; return declaredCount ?? entries.Length; }
        }
        public string this[int index]
        {
            get { IndexReads++; if (IndexFailure is not null) throw IndexFailure; return entries[index]; }
        }
        public IEnumerator<string> GetEnumerator()
        {
            Enumerations++;
            if (enumerationBehavior == 2) throw new InvalidOperationException("fixture-enumerator-failure");
            var values = enumerationBehavior == 1 ? new[] { "divergent-enumerator" } : entries;
            return new Observer(this, values, enumerationBehavior == 3);
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        private sealed class Observer(ObservedList owner, string[] values, bool poison) : IEnumerator<string>
        {
            private int _index = -1;
            public string Current { get { owner.CurrentReads++; return poison ? "bounded-repeat" : values[_index]; } }
            object IEnumerator.Current => Current;
            public bool MoveNext()
            {
                owner.MoveNextCalls++;
                if (poison && owner.MoveNextCalls == 34) throw new InvalidOperationException("fixture-poison-bound");
                return poison || ++_index < values.Length;
            }
            public void Reset() => throw new NotSupportedException();
            public void Dispose() => owner.DisposeCalls++;
        }
    }
}
