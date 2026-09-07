using System.Security.Cryptography;
using System.Text;
using CodingAgent.Api.Security;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.Primitives;

namespace CodingAgent.Api.Idempotency;

internal static class PrincipalScopedIdempotency
{
    public const int MaximumKeyUtf8Bytes = 256;

    public static string? ReadOptionalOrRequiredHeader(
        HttpRequest request,
        bool required)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Headers.TryGetValue("Idempotency-Key", out var values))
        {
            if (required)
                throw new AgentApiInvalidIdempotencyKeyException(
                    "Exactly one canonical Idempotency-Key header value is required.");
            return null;
        }

        return ReadSingleValue(values);
    }

    public static string ReadSingleValue(StringValues values)
    {
        if (values.Count != 1 || values[0] is not { } value)
            throw new AgentApiInvalidIdempotencyKeyException(
                "Exactly one canonical Idempotency-Key header value is required.");
        if (!TryValidate(value, out var error))
            throw new AgentApiInvalidIdempotencyKeyException(error);
        return value;
    }

    public static bool TryValidate(string? value, out string error)
    {
        if (string.IsNullOrEmpty(value))
        {
            error = "Idempotency-Key cannot be empty.";
            return false;
        }
        if (!value.Equals(value.Trim(), StringComparison.Ordinal))
        {
            error = "Idempotency-Key must not contain leading or trailing whitespace.";
            return false;
        }
        if (value.Contains(','))
        {
            error = "Idempotency-Key must contain exactly one value and cannot contain a comma.";
            return false;
        }
        if (value.Any(char.IsControl))
        {
            error = "Idempotency-Key cannot contain control characters.";
            return false;
        }
        if (!IdentityTextEncoding.TryGetUtf8ByteCount(value, out var byteCount))
        {
            error = "Idempotency-Key must contain well-formed Unicode text.";
            return false;
        }
        if (byteCount > MaximumKeyUtf8Bytes)
        {
            error = $"Idempotency-Key cannot exceed {MaximumKeyUtf8Bytes} UTF-8 bytes.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public static string CreateKeyHash(
        string key,
        AgentResourceOwner owner,
        string namespaceVersion)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (string.IsNullOrWhiteSpace(namespaceVersion) ||
            !namespaceVersion.Equals(namespaceVersion.Trim(), StringComparison.Ordinal) ||
            namespaceVersion.Any(character => char.IsControl(character) || character > 0x7f))
        {
            throw new ArgumentException("Idempotency namespace must be one canonical value.", nameof(namespaceVersion));
        }
        if (!TryValidate(key, out var error))
            throw new AgentApiInvalidIdempotencyKeyException(error);

        var keyBytes = Encoding.UTF8.GetBytes(key);
        var ownerPrefix = Encoding.ASCII.GetBytes(
            namespaceVersion + "\n" +
            owner.TenantIdSha256 + "\n" +
            owner.PrincipalIdSha256 + "\n");
        try
        {
            var namespaced = new byte[ownerPrefix.Length + keyBytes.Length];
            ownerPrefix.CopyTo(namespaced, 0);
            keyBytes.CopyTo(namespaced, ownerPrefix.Length);
            try
            {
                return Sha256Hex(namespaced);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(namespaced);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ownerPrefix);
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }

    public static string Sha256Hex(ReadOnlySpan<byte> value) =>
        Convert.ToHexStringLower(SHA256.HashData(value));
}

internal sealed class AgentApiInvalidIdempotencyKeyException(string message)
    : ArgumentException(message);
