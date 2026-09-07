using System.ComponentModel.DataAnnotations;
using CodingAgent.Application.Abstractions;

namespace CodingAgent.Api.Contracts;

[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class ValidSourceMutationIdentityAttribute : ValidationAttribute
{
    protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
    {
        if (value is null) return ValidationResult.Success;
        if (value is not string identity)
            return new ValidationResult("Source identity must be a string.");

        try
        {
            SourceMutationIdentity.Normalize(identity);
            return ValidationResult.Success;
        }
        catch (ArgumentException exception)
        {
            return new ValidationResult(exception.Message);
        }
    }
}
