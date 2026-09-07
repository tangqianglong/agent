using System.Globalization;
using CodingAgent.Application.Utilities;

namespace CodingAgent.Api.Jobs;

/// <summary>
/// Bounded metadata for already-normalized CHECK definitions, never raw SQL or literals.
/// Diagnostic only: UTF8 fallback hashes are not an ordinal equality/admission authority.
/// </summary>
internal static class SqlServerCheckDefinitionDiagnostic
{
    public static string Describe(string reviewedNormalizedDefinition, string actualNormalizedDefinition)
    {
        ArgumentNullException.ThrowIfNull(reviewedNormalizedDefinition);
        ArgumentNullException.ThrowIfNull(actualNormalizedDefinition);

        var commonLength = Math.Min(reviewedNormalizedDefinition.Length, actualNormalizedDefinition.Length);
        var index = 0;
        while (index < commonLength && reviewedNormalizedDefinition[index] == actualNormalizedDefinition[index])
            index++;
        var firstDifference = index == commonLength && reviewedNormalizedDefinition.Length == actualNormalizedDefinition.Length
            ? 0 : index + 1;
        var reviewedHash = Utf8ContentHash.ComputeSha256(reviewedNormalizedDefinition);
        var actualHash = Utf8ContentHash.ComputeSha256(actualNormalizedDefinition);

        // Fixed labels, hexadecimal hashes and invariant integers: single-line ASCII under 320 characters.
        // The scan/hash is linear in input length, with bounded auxiliary hashing space.
        return string.Create(CultureInfo.InvariantCulture,
            $"; diagnostic[v1 reviewed_sha256={reviewedHash}; actual_sha256={actualHash}; reviewed_utf16={reviewedNormalizedDefinition.Length}; actual_utf16={actualNormalizedDefinition.Length}; first_difference_utf16={firstDifference}]");
    }
}
