using CodingAgent.Application.Configuration;
using Microsoft.Extensions.Options;

namespace CodingAgent.Api.Configuration;

/// <summary>
/// Keeps the source-mutation lock startup contract in one validator so the same failures can be
/// enforced before the production service provider is built and by the options pipeline afterward.
/// </summary>
internal sealed class SourceMutationLockOptionsValidator(
    IConfiguration configuration,
    bool runsApi,
    bool runsWorker,
    bool isProduction) : IValidateOptions<SourceMutationLockOptions>
{
    public ValidateOptionsResult Validate(string? name, SourceMutationLockOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (name is not null && name != Options.DefaultName)
            return ValidateOptionsResult.Skip;

        var failures = new List<string>();
        if (!Enum.IsDefined(options.IdentityMode))
            failures.Add("SourceMutationLock:IdentityMode must be Path or Explicit.");
        if (options.SqlAcquireTimeoutSeconds is
            < SourceMutationLockOptions.MinSqlAcquireTimeoutSeconds or
            > SourceMutationLockOptions.MaxSqlAcquireTimeoutSeconds)
            failures.Add("SourceMutationLock:SqlAcquireTimeoutSeconds must be between 1 and 300.");
        if (options.SqlCleanupTimeoutSeconds is
            < SourceMutationLockOptions.MinSqlCleanupTimeoutSeconds or
            > SourceMutationLockOptions.MaxSqlCleanupTimeoutSeconds)
            failures.Add("SourceMutationLock:SqlCleanupTimeoutSeconds must be between 1 and 120.");
        if (options.GitWorktreeCustodyAcquireTimeoutSeconds is < 1 or > 300)
            failures.Add("SourceMutationLock:GitWorktreeCustodyAcquireTimeoutSeconds must be between 1 and 300.");
        if (isProduction && options.IdentityMode != SourceMutationLockIdentityMode.Explicit)
            failures.Add("Production API and Worker roles require SourceMutationLock:IdentityMode=Explicit.");
        if (options.RequireSignedBindings &&
            options.IdentityMode != SourceMutationLockIdentityMode.Explicit)
            failures.Add("Signed source bindings require SourceMutationLock:IdentityMode=Explicit.");
        if (runsApi && options.RequireSignedBindings &&
            !HttpHeaderNameValidator.IsValid(options.BindingSignatureHeaderName))
            failures.Add("SourceMutationLock:BindingSignatureHeaderName must be a valid HTTP header name when signed bindings are enabled.");
        if (runsApi && options.RequireSignedBindings && !options.HasStrongBindingSigningKeys())
            failures.Add("Signed source bindings require one or more API-only HMAC keys, and every key must be at least 32 UTF-8 bytes.");
        if (runsApi && isProduction && !options.RequireSignedBindings)
            failures.Add("Production API requires SourceMutationLock:RequireSignedBindings=true.");
        if (runsWorker && isProduction && !options.RequireGitWorktreeCustody)
            failures.Add("Production Worker requires SourceMutationLock:RequireGitWorktreeCustody=true.");

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }

    public void ValidateConfiguration()
    {
        var options = new SourceMutationLockOptions();
        configuration.GetSection(SourceMutationLockOptions.SectionName).Bind(options);
        var result = Validate(Options.DefaultName, options);
        if (result.Failed)
        {
            throw new OptionsValidationException(
                Options.DefaultName,
                typeof(SourceMutationLockOptions),
                result.Failures);
        }
    }
}
