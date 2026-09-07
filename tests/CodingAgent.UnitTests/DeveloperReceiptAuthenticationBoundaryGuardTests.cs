using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class DeveloperReceiptAuthenticationBoundaryGuardTests
{
    [Fact]
    public void Validate_EnabledBoundedAuthenticator_AcceptsRegistration()
    {
        var options = new DeveloperReceiptAuthenticationOptions { Enabled = true };
        using var authenticator = CreateBoundary();

        DeveloperReceiptAuthenticationBoundaryGuard.Validate(options, authenticator);
    }

    [Fact]
    public void Validate_EnabledUnboundedAuthenticator_RejectsBoundaryBypass()
    {
        var options = new DeveloperReceiptAuthenticationOptions { Enabled = true };

        var exception = Assert.Throws<InvalidOperationException>(() =>
            DeveloperReceiptAuthenticationBoundaryGuard.Validate(options, new StubAuthenticator()));

        Assert.Contains("bounded signing boundary", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_DisabledAuthenticator_AcceptsExactFailClosedRegistration()
    {
        var options = new DeveloperReceiptAuthenticationOptions();

        DeveloperReceiptAuthenticationBoundaryGuard.Validate(
            options,
            DisabledDeveloperReceiptAuthenticator.Instance);
    }

    [Fact]
    public void Validate_DisabledButReplacedAuthenticator_RejectsConfigurationBypass()
    {
        var options = new DeveloperReceiptAuthenticationOptions();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            DeveloperReceiptAuthenticationBoundaryGuard.Validate(options, new StubAuthenticator()));

        Assert.Contains("disabled boundary", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartupValidator_EnabledBoundedAuthenticator_Starts()
    {
        var options = new DeveloperReceiptAuthenticationOptions { Enabled = true };
        using var authenticator = CreateBoundary();
        var validator = new DeveloperReceiptAuthenticationBoundaryStartupValidator(
            options,
            authenticator);

        await validator.StartAsync(CancellationToken.None);
    }

    [Fact]
    public async Task StartupValidator_PostRegistrationAuthenticatorReplacement_FailsClosed()
    {
        var options = new DeveloperReceiptAuthenticationOptions { Enabled = true };
        using var boundary = CreateBoundary();
        var services = new ServiceCollection();
        services.AddSingleton(options);
        services.AddSingleton<IDeveloperReceiptAuthenticator>(boundary);
        services.AddHostedService<DeveloperReceiptAuthenticationBoundaryStartupValidator>();
        services.Replace(ServiceDescriptor.Singleton<IDeveloperReceiptAuthenticator>(new StubAuthenticator()));
        using var provider = services.BuildServiceProvider();
        var validator = Assert.Single(
            provider.GetServices<IHostedService>()
                .OfType<DeveloperReceiptAuthenticationBoundaryStartupValidator>());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => validator.StartAsync(CancellationToken.None));

        Assert.Contains("bounded signing boundary", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartupValidator_DisabledPostRegistrationReplacement_FailsClosed()
    {
        var options = new DeveloperReceiptAuthenticationOptions();
        var services = new ServiceCollection();
        services.AddSingleton(options);
        services.AddSingleton<IDeveloperReceiptAuthenticator>(
            DisabledDeveloperReceiptAuthenticator.Instance);
        services.AddHostedService<DeveloperReceiptAuthenticationBoundaryStartupValidator>();
        services.Replace(ServiceDescriptor.Singleton<IDeveloperReceiptAuthenticator>(new StubAuthenticator()));
        using var provider = services.BuildServiceProvider();
        var validator = Assert.Single(
            provider.GetServices<IHostedService>()
                .OfType<DeveloperReceiptAuthenticationBoundaryStartupValidator>());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => validator.StartAsync(CancellationToken.None));

        Assert.Contains("disabled boundary", exception.Message, StringComparison.Ordinal);
    }

    private static BoundedDeveloperReceiptAuthenticator CreateBoundary() =>
        new(
            new StubAuthenticator(),
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1),
            1,
            TimeSpan.FromSeconds(30),
            NullLogger<BoundedDeveloperReceiptAuthenticator>.Instance);

    private sealed class StubAuthenticator : IDeveloperReceiptAuthenticator
    {
        public bool CanSign => true;

        public DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus() =>
            new(DeveloperReceiptAuthenticationRuntimeCondition.Ready);

        public DeveloperReceiptAuthentication Sign(
            string receiptDomain,
            ReadOnlySpan<byte> receiptSubject) =>
            throw new NotSupportedException();

        public bool Verify(
            string receiptDomain,
            DeveloperReceiptAuthentication authentication,
            ReadOnlySpan<byte> receiptSubject) => true;
    }
}
