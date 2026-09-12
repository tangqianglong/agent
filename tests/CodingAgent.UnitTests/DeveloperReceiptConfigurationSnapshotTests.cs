using System.Reflection;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.DependencyInjection;
using CodingAgent.Infrastructure.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class DeveloperReceiptConfigurationSnapshotTests
{
    public static TheoryData<string> OptionProperties => new(
        typeof(DeveloperReceiptAuthenticationOptions).GetProperties()
            .Where(p => p.CanWrite).Select(p => p.Name));

    [Theory]
    [MemberData(nameof(OptionProperties))]
    public void EverySetting_IsCapturedAndReturnedWithoutMutableAliases(string propertyName)
    {
        var member = typeof(DeveloperReceiptAuthenticationOptions).GetProperty(propertyName)!;
        var options = new DeveloperReceiptAuthenticationOptions();
        object original = member.PropertyType == typeof(string) ? "original-value" :
            member.PropertyType == typeof(bool) ? true : member.PropertyType == typeof(long) ? 17L : (object)17;
        object changed = member.PropertyType == typeof(string) ? "changed-value" :
            member.PropertyType == typeof(bool) ? false : member.PropertyType == typeof(long) ? 29L : (object)29;
        member.SetValue(options, original);
        var snapshot = new DeveloperReceiptAuthenticationConfigurationSnapshot(options);
        var first = snapshot.CreateOptions();
        Assert.NotSame(options, first);
        Assert.Equal(original, member.GetValue(first));
        member.SetValue(options, changed);
        var second = snapshot.CreateOptions();
        Assert.NotSame(first, second);
        Assert.Equal(original, member.GetValue(second));
        member.SetValue(first, changed);
        member.SetValue(second, changed);
        Assert.Equal(original, member.GetValue(snapshot.CreateOptions()));
    }

    [Fact]
    public void SnapshotCopyInvariant_RejectsFutureMutableReferenceState()
    {
        var fields = typeof(DeveloperReceiptAuthenticationOptions).GetFields(
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotEmpty(fields);
        Assert.All(fields, field => Assert.True(field.FieldType.IsPrimitive || field.FieldType == typeof(string),
            $"{field.Name} requires an explicit deep-copy policy before snapshot adoption."));
        Assert.All(typeof(DeveloperReceiptAuthenticationConfigurationSnapshot).GetProperties(),
            property => Assert.False(property.CanWrite));
    }

    [Fact]
    public void SnapshotMetadata_UsesTheOwnedSettings()
    {
        var options = new DeveloperReceiptAuthenticationOptions
        {
            Enabled = true,
            Provider = DeveloperReceiptAuthenticationOptions.AzureKeyVaultProvider,
            ExpirationWarningSeconds = 600,
            ProviderProbeIntervalSeconds = 50
        };
        var snapshot = new DeveloperReceiptAuthenticationConfigurationSnapshot(options);
        options.Enabled = false;
        options.Provider = DeveloperReceiptAuthenticationOptions.LocalPemProvider;
        options.ExpirationWarningSeconds = 300;
        options.ProviderProbeIntervalSeconds = 5;
        Assert.True(snapshot.Enabled);
        Assert.Equal(DeveloperReceiptAuthenticationOptions.AzureKeyVaultProvider, snapshot.Provider);
        Assert.Equal(600, snapshot.ExpirationWarningSeconds);
        Assert.Equal(50, snapshot.ProviderProbeIntervalSeconds);
    }

    [Fact]
    public void Snapshot_NullSourceFailsImmediately() =>
        Assert.Throws<ArgumentNullException>(() => new DeveloperReceiptAuthenticationConfigurationSnapshot(null!));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegisteredRecovery_UsesAdmittedProviderRatherThanRawOptions(bool mutateAfterServiceCreation)
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("registered-recovery");
        var options = fixture.CreateOptions(key, 1, 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var configuration = new ConfigurationBuilder().AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DeveloperReceiptAuthentication:Enabled"] = "true",
                ["DeveloperReceiptAuthentication:SigningKeyPath"] = options.SigningKeyPath,
                ["DeveloperReceiptAuthentication:TrustBundlePath"] = options.TrustBundlePath,
                ["DeveloperReceiptAuthentication:TrustBundleSha256"] = options.TrustBundleSha256
            }).Build();
        var services = new ServiceCollection();
        var clock = new TimerObservingClock();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddCodingAgent(configuration);
        using var provider = services.BuildServiceProvider();
        var raw = provider.GetRequiredService<DeveloperReceiptAuthenticationOptions>();
        if (!mutateAfterServiceCreation) raw.Provider = DeveloperReceiptAuthenticationOptions.AzureKeyVaultProvider;
        var recovery = provider.GetServices<IHostedService>().OfType<DeveloperReceiptAuthenticationProviderRecoveryService>().Single();
        if (mutateAfterServiceCreation) raw.Provider = DeveloperReceiptAuthenticationOptions.AzureKeyVaultProvider;
        await recovery.StartAsync(CancellationToken.None);
        try
        {
            await Task.WhenAny(recovery.ExecuteTask!, clock.TimerCreated.Task).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(clock.TimerCreated.Task.IsCompleted, "Local provider must not acquire a remote recovery timer.");
            await recovery.ExecuteTask!;
        }
        finally { await recovery.StopAsync(CancellationToken.None); }
    }

    private sealed class TimerObservingClock : TimeProvider
    {
        public TaskCompletionSource TimerCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override DateTimeOffset GetUtcNow() => DeveloperReceiptAuthenticationTestFixture.NowUtc;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            TimerCreated.TrySetResult();
            return new InertTimer();
        }
    }

    private sealed class InertTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
