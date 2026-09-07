using Microsoft.Extensions.Options;

namespace CodingAgent.Api.Configuration;

/// <summary>
/// Keeps the submission-admission startup contract in one validator so the same failures can be
/// enforced before the production service provider is built and by the options pipeline afterward.
/// </summary>
internal sealed class AgentSubmissionAdmissionOptionsValidator(
    IConfiguration configuration,
    bool runsApi,
    bool isProduction) : IValidateOptions<AgentSubmissionAdmissionOptions>
{
    public ValidateOptionsResult Validate(string? name, AgentSubmissionAdmissionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (name is not null && name != Options.DefaultName)
            return ValidateOptionsResult.Skip;

        var failures = new List<string>();
        if (!Enum.IsDefined(options.Provider))
            failures.Add("AgentSubmissionAdmission:Provider must be Configuration or SqlServer.");
        if (!Enum.IsDefined(options.Mode))
            failures.Add("AgentSubmissionAdmission:Mode must be Open or Frozen.");
        if (options.CacheTtlMilliseconds is < 100 or > 60_000)
            failures.Add("AgentSubmissionAdmission:CacheTtlMilliseconds must be between 100 and 60000.");
        if (runsApi && isProduction && options.CacheTtlMilliseconds > 5_000)
            failures.Add("Production API requires AgentSubmissionAdmission:CacheTtlMilliseconds no greater than 5000.");
        if (!double.IsFinite(options.RefreshJitterRatio) ||
            options.RefreshJitterRatio is < 0 or > 0.5)
            failures.Add("AgentSubmissionAdmission:RefreshJitterRatio must be between 0 and 0.5.");
        if (options.QueryTimeoutSeconds is < 1 or > 30)
            failures.Add("AgentSubmissionAdmission:QueryTimeoutSeconds must be between 1 and 30.");
        if (options.RefreshTimeoutSeconds is < 1 or > 60)
            failures.Add("AgentSubmissionAdmission:RefreshTimeoutSeconds must be between 1 and 60.");
        if (options.UsesSqlServer && options.RefreshTimeoutSeconds < options.QueryTimeoutSeconds)
            failures.Add("AgentSubmissionAdmission:RefreshTimeoutSeconds must be at least QueryTimeoutSeconds for SqlServer.");
        if (options.RetryAfterSeconds is < 1 or > 3_600)
            failures.Add("AgentSubmissionAdmission:RetryAfterSeconds must be between 1 and 3600.");
        if (options.MaxFutureClockSkewSeconds is < 0 or > 300)
            failures.Add("AgentSubmissionAdmission:MaxFutureClockSkewSeconds must be between 0 and 300.");
        if (options.UsesSqlServer && options.Mode != AgentSubmissionAdmissionMode.Frozen)
            failures.Add("AgentSubmissionAdmission:Provider=SqlServer requires Mode=Frozen as the fail-closed configuration contract.");
        if (options.UsesSqlServer &&
            string.IsNullOrWhiteSpace(configuration.GetConnectionString("CodingAgent")))
            failures.Add("AgentSubmissionAdmission:Provider=SqlServer requires ConnectionStrings:CodingAgent.");
        if (runsApi && isProduction && !options.UsesSqlServer)
            failures.Add("Production API requires AgentSubmissionAdmission:Provider=SqlServer.");

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }

    public void ValidateConfiguration()
    {
        var options = new AgentSubmissionAdmissionOptions();
        configuration.GetSection(AgentSubmissionAdmissionOptions.SectionName).Bind(options);
        var result = Validate(Options.DefaultName, options);
        if (result.Failed)
        {
            throw new OptionsValidationException(
                Options.DefaultName,
                typeof(AgentSubmissionAdmissionOptions),
                result.Failures);
        }
    }
}
