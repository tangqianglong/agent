using System.Reflection;
using System.Runtime.CompilerServices;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.DependencyInjection;
using CodingAgent.Infrastructure.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CodingAgent.UnitTests;

public sealed class ProjectMemoryLifetimeTests
{
    [Theory]
    [InlineData(typeof(IProjectMemory), ServiceLifetime.Scoped)]
    [InlineData(typeof(IProjectIndexer), ServiceLifetime.Singleton)]
    [InlineData(typeof(IConversationMemory), ServiceLifetime.Singleton)]
    [InlineData(typeof(IAgentOrchestrator), ServiceLifetime.Transient)]
    public void Registration_OwnsProjectMemoryInScopeWithoutChangingOtherLifetimes(
        Type serviceType,
        ServiceLifetime expected)
    {
        var descriptor = Assert.Single(CreateServices(), entry => entry.ServiceType == serviceType);
        Assert.Equal(expected, descriptor.Lifetime);
    }

    [Fact]
    public void SameScope_ResolvesSameProjectMemory()
    {
        using var provider = CreateProvider();
        using var scope = provider.CreateScope();
        Assert.Same(Resolve(scope), Resolve(scope));
    }

    [Fact]
    public void RootResolution_WithScopeValidationRejectsCaptiveProjectMemory()
    {
        using var provider = CreateProvider();
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IProjectMemory>());
    }

    [Fact]
    public void SingletonFactory_WithScopeValidationCannotCaptureProjectMemory()
    {
        var services = CreateServices();
        services.AddSingleton(provider => new CaptiveMemory(provider.GetRequiredService<IProjectMemory>()));
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<CaptiveMemory>());
    }

    [Fact]
    public async Task DifferentScopes_DoNotShareOrOverwriteSameProjectIndex()
    {
        using var provider = CreateProvider();
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        var firstMemory = Resolve(first);
        var secondMemory = Resolve(second);
        var key = Key("shared-source");
        var firstIndex = Index("first-workspace");
        var secondIndex = Index("second-workspace");
        await firstMemory.SetAsync(key, firstIndex, CancellationToken.None);
        Assert.Null(await secondMemory.GetAsync(key, CancellationToken.None));
        await secondMemory.SetAsync(key, secondIndex, CancellationToken.None);
        Assert.Same(firstIndex, await firstMemory.GetAsync(key, CancellationToken.None));
        Assert.Same(secondIndex, await secondMemory.GetAsync(key, CancellationToken.None));
        Assert.NotSame(firstMemory, secondMemory);
    }

    [Fact]
    public async Task LaterScope_DoesNotInheritHistoricalSourceIndex()
    {
        using var provider = CreateProvider();
        var key = Key("historical-source");
        using (var prior = provider.CreateScope())
        {
            await Resolve(prior).SetAsync(key, Index("prior-workspace"), CancellationToken.None);
        }

        using var current = provider.CreateScope();
        Assert.Null(await Resolve(current).GetAsync(key, CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopeDisposal_RevokesRetainedMemoryAndClearsReferences(bool asynchronous)
    {
        using var provider = CreateProvider();
        var scope = provider.CreateAsyncScope();
        var memory = Resolve(scope);
        var key = Key("disposed-scope");
        await memory.SetAsync(key, Index("isolated-workspace"), CancellationToken.None);
        Assert.Equal(1, RetainedIndexCount(memory));
        if (asynchronous)
            await scope.DisposeAsync();
        else
            scope.Dispose();

        Assert.Equal(0, RetainedIndexCount(memory));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => memory.GetAsync(key, CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => memory.SetAsync(key, Index("late"), CancellationToken.None));
        GC.KeepAlive(scope);
    }

    [Fact]
    public async Task DisposingOneScope_DoesNotCloseOtherScope()
    {
        using var provider = CreateProvider();
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        var firstMemory = Resolve(first);
        var secondMemory = Resolve(second);
        var key = Key("independent-source");
        await firstMemory.SetAsync(key, Index("first"), CancellationToken.None);
        var secondIndex = Index("second");
        await secondMemory.SetAsync(key, secondIndex, CancellationToken.None);
        first.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => firstMemory.GetAsync(key, CancellationToken.None));
        Assert.Same(secondIndex, await secondMemory.GetAsync(key, CancellationToken.None));
        await secondMemory.SetAsync(Key("another-source"), Index("third"), CancellationToken.None);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    public void DisposedScopes_ReleaseIndexGraphsWhileProviderScopesAndMemoryRemainReachable(int count)
    {
        using var provider = CreateProvider();
        var retained = Enumerable.Range(0, count).Select(i => SeedAndDisposeScope(provider, i)).ToArray();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        foreach (var entry in retained)
            Assert.False(entry.Index.TryGetTarget(out _), "A disposed scope still retains a project source graph.");
        GC.KeepAlive(retained);
        GC.KeepAlive(provider);
    }

    [Fact]
    public async Task Dispose_IsIdempotentAndDoesNotMutateCallerOwnedIndex()
    {
        var memory = new InMemoryProjectMemory();
        var disposable = Assert.IsAssignableFrom<IDisposable>(memory);
        var index = Index("caller-owned");
        var file = Assert.Single(index.Files);
        await memory.SetAsync(Key("original-source"), index, CancellationToken.None);
        disposable.Dispose();
        disposable.Dispose();
        Assert.Equal(0, RetainedIndexCount(memory));
        Assert.Same(file, Assert.Single(index.Files));
        Assert.Equal("caller-owned source content", file.Content);
        Assert.Equal(Key("caller-owned"), index.ProjectPath);
    }

    [Fact]
    public async Task EmptyDispose_ClosesBothReadAndWriteAdmission()
    {
        var memory = new InMemoryProjectMemory();
        Assert.IsAssignableFrom<IDisposable>(memory).Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => memory.GetAsync(Key("missing"), CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => memory.SetAsync(Key("new"), Index("new"), CancellationToken.None));
        Assert.Equal(0, RetainedIndexCount(memory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposedState_PrecedesCallerCancellation(bool write)
    {
        var memory = new InMemoryProjectMemory();
        Assert.IsAssignableFrom<IDisposable>(memory).Dispose();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        if (write)
            await Assert.ThrowsAsync<ObjectDisposedException>(() => memory.SetAsync(Key("closed"), Index("late"), cancellation.Token));
        else
            await Assert.ThrowsAsync<ObjectDisposedException>(() => memory.GetAsync(Key("closed"), cancellation.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledOperation_DoesNotReplaceOrPoisonHealthyMemory(bool write)
    {
        using var provider = CreateProvider();
        using var scope = provider.CreateScope();
        var memory = Resolve(scope);
        var key = Key("cancelled");
        var original = Index("original");
        await memory.SetAsync(key, original, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var exception = write
            ? await Assert.ThrowsAnyAsync<OperationCanceledException>(() => memory.SetAsync(key, Index("replacement"), cancellation.Token))
            : await Assert.ThrowsAnyAsync<OperationCanceledException>(() => memory.GetAsync(key, cancellation.Token));
        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.Same(original, await memory.GetAsync(key, CancellationToken.None));
        var replacement = Index("replacement-after-cancellation");
        await memory.SetAsync(key, replacement, CancellationToken.None);
        Assert.Same(replacement, await memory.GetAsync(key, CancellationToken.None));
    }

    [Fact]
    public async Task SameScope_RetainsReplacementAndDistinctKeysWithExistingFullPathIdentity()
    {
        using var provider = CreateProvider();
        using var scope = provider.CreateScope();
        var memory = Resolve(scope);
        var key = Key("source");
        var replacement = Index("replacement");
        var other = Index("other");
        await memory.SetAsync(Path.Combine(key, "."), Index("first"), CancellationToken.None);
        await memory.SetAsync(key, replacement, CancellationToken.None);
        await memory.SetAsync(Key("different-source"), other, CancellationToken.None);
        Assert.Same(replacement, await memory.GetAsync(key, CancellationToken.None));
        Assert.Same(other, await memory.GetAsync(Key("different-source"), CancellationToken.None));
        Assert.Null(await memory.GetAsync(Key("absent-source"), CancellationToken.None));
    }

    [Fact]
    public async Task OriginalProjectKey_MayReferToIndexBuiltFromDifferentIsolatedWorkspace()
    {
        using var provider = CreateProvider();
        using var scope = provider.CreateScope();
        var memory = Resolve(scope);
        var key = Key("original-project");
        var index = Index("isolated-run-workspace");
        Assert.NotEqual(key, index.ProjectPath);
        await memory.SetAsync(key, index, CancellationToken.None);
        Assert.Same(index, await memory.GetAsync(key, CancellationToken.None));
        Assert.Null(await memory.GetAsync(index.ProjectPath, CancellationToken.None));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task ConcurrentOperationsAndDisposals_CannotRepopulateClosedMemory(int workerCount)
    {
        var memory = new InMemoryProjectMemory();
        var disposable = Assert.IsAssignableFrom<IDisposable>(memory);
        await memory.SetAsync(Key("seed"), Index("seed"), CancellationToken.None);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = Enumerable.Range(0, workerCount).Select(worker => Task.Run(async () =>
        {
            await start.Task;
            for (var attempt = 0; attempt < 64; attempt++)
            {
                var key = Key($"writer-{worker}-{attempt}");
                try
                {
                    await memory.SetAsync(key, Index("racing"), CancellationToken.None);
                    await memory.GetAsync(key, CancellationToken.None);
                }
                catch (ObjectDisposedException)
                {
                    // A concurrent disposal closes admission, not the caller-owned task.
                }
            }
        })).ToArray();
        var disposers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            disposable.Dispose();
        })).ToArray();
        start.SetResult();
        await Task.WhenAll(workers.Concat(disposers)).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(0, RetainedIndexCount(memory));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => memory.GetAsync(Key("seed"), CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => memory.SetAsync(Key("after"), Index("after"), CancellationToken.None));
        Assert.Equal(0, RetainedIndexCount(memory));
    }

    private static ServiceCollection CreateServices()
    {
        var configuration = new ConfigurationBuilder().AddValidAgentSecurityDefaults().Build();
        var services = new ServiceCollection();
        services.AddCodingAgent(configuration, runsWorker: false);
        return services;
    }

    private static ServiceProvider CreateProvider() =>
        CreateServices().BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

    private static IProjectMemory Resolve(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IProjectMemory>();

    private static string Key(string name) =>
        Path.Combine(Path.GetTempPath(), "project-memory-lifetime-no-io", name);

    private static ProjectIndex Index(string workspace) => new()
    {
        ProjectPath = Key(workspace),
        Files = [new ProjectFileEntry { RelativePath = "sample.cs", Content = workspace + " source content" }]
    };

    // Inspect only after all operations have joined; this asserts reference release without relying on RSS.
    private static int RetainedIndexCount(IProjectMemory memory)
    {
        var field = typeof(InMemoryProjectMemory).GetField("_indexes", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsAssignableFrom<IReadOnlyDictionary<string, ProjectIndex>>(field.GetValue(memory)).Count;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (IServiceScope Scope, IProjectMemory Memory, WeakReference<ProjectIndex> Index) SeedAndDisposeScope(
        ServiceProvider provider,
        int number)
    {
        var scope = provider.CreateScope();
        var memory = Resolve(scope);
        var index = Index($"retained-workspace-{number}");
        memory.SetAsync(Key($"retained-source-{number}"), index, CancellationToken.None).GetAwaiter().GetResult();
        var weak = new WeakReference<ProjectIndex>(index);
        scope.Dispose();
        return (scope, memory, weak);
    }

    private sealed record CaptiveMemory(IProjectMemory Memory);
}
