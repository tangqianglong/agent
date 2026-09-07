using System.Security.Cryptography;
using System.Text;

namespace CodingAgent.Infrastructure.Agents;

/// <summary>
/// Resolves the single trusted base URI used by OpenAI-compatible clients and produces
/// a versioned, deterministic identity for durable LLM operations.
/// </summary>
public static class OpenAIEndpointPolicy
{
    public const string FingerprintVersion = "openai-endpoint/v2";
    public const string DefaultEndpoint = "https://api.openai.com/v1";

    public static OpenAIEndpointDescriptor Resolve(string? configuredEndpoint)
    {
        var hasConfiguredEndpoint = !string.IsNullOrWhiteSpace(configuredEndpoint);
        var value = hasConfiguredEndpoint
            ? configuredEndpoint!.Trim()
            : DefaultEndpoint;

        if (!Uri.TryCreate(value, UriKind.Absolute, out var endpoint) ||
            (endpoint.Scheme != Uri.UriSchemeHttps && endpoint.Scheme != Uri.UriSchemeHttp) ||
            string.IsNullOrWhiteSpace(endpoint.Host))
        {
            throw InvalidEndpoint(
                "must be an absolute HTTPS URL or a loopback HTTP URL");
        }

        if (endpoint.Scheme == Uri.UriSchemeHttp && !endpoint.IsLoopback)
        {
            throw InvalidEndpoint(
                "must use HTTPS unless the host is loopback");
        }

        if (!string.IsNullOrEmpty(endpoint.UserInfo) ||
            endpoint.GetLeftPart(UriPartial.Authority).Contains('@', StringComparison.Ordinal))
        {
            throw InvalidEndpoint("must not contain user information");
        }

        if (!string.IsNullOrEmpty(endpoint.Query))
            throw InvalidEndpoint("must not contain a query string");
        if (!string.IsNullOrEmpty(endpoint.Fragment))
            throw InvalidEndpoint("must not contain a fragment");

        var canonicalEndpoint = BuildCanonicalEndpoint(endpoint);
        var clientEndpoint = new Uri(canonicalEndpoint, UriKind.Absolute);
        var directoryEndpoint = new Uri(canonicalEndpoint.TrimEnd('/') + "/", UriKind.Absolute);
        var modelsEndpoint = new Uri(directoryEndpoint, "models");
        var fingerprintMaterial = $"{FingerprintVersion}\n{canonicalEndpoint}";
        var endpointFingerprint = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(fingerprintMaterial)))
            .ToLowerInvariant();
        return new OpenAIEndpointDescriptor(
            canonicalEndpoint,
            clientEndpoint,
            modelsEndpoint,
            fingerprintMaterial,
            endpointFingerprint,
            hasConfiguredEndpoint);
    }

    public static bool TryResolve(
        string? configuredEndpoint,
        out OpenAIEndpointDescriptor? descriptor,
        out string? error)
    {
        try
        {
            descriptor = Resolve(configuredEndpoint);
            error = null;
            return true;
        }
        catch (InvalidOperationException exception)
        {
            descriptor = null;
            error = exception.Message;
            return false;
        }
    }

    private static string BuildCanonicalEndpoint(Uri endpoint)
    {
        var host = endpoint.HostNameType == UriHostNameType.IPv6
            ? $"[{endpoint.IdnHost.ToLowerInvariant()}]"
            : endpoint.IdnHost.ToLowerInvariant();
        var port = endpoint.IsDefaultPort ? string.Empty : $":{endpoint.Port}";
        var escapedPath = NormalizePercentEscapeHexCase(endpoint
            .GetComponents(UriComponents.Path, UriFormat.UriEscaped))
            .TrimEnd('/');
        var path = escapedPath.Length == 0 ? string.Empty : $"/{escapedPath}";
        return $"{endpoint.Scheme.ToLowerInvariant()}://{host}{port}{path}";
    }

    private static string NormalizePercentEscapeHexCase(string value)
    {
        var firstEscape = value.IndexOf('%', StringComparison.Ordinal);
        if (firstEscape < 0)
            return value;

        var characters = value.ToCharArray();
        for (var index = firstEscape; index + 2 < characters.Length; index++)
        {
            if (characters[index] != '%' ||
                !Uri.IsHexDigit(characters[index + 1]) ||
                !Uri.IsHexDigit(characters[index + 2]))
            {
                continue;
            }

            characters[index + 1] = char.ToUpperInvariant(characters[index + 1]);
            characters[index + 2] = char.ToUpperInvariant(characters[index + 2]);
            index += 2;
        }

        return new string(characters);
    }

    private static InvalidOperationException InvalidEndpoint(string requirement) =>
        new($"OpenAI:Endpoint {requirement} and must not contain credentials, query parameters, or fragments.");
}

/// <summary>
/// Immutable startup evidence for the effective OpenAI-compatible endpoint. All endpoint consumers
/// in one process share this instance so durable identity, discovery, health and physical dispatch
/// cannot drift when the mutable options object is changed after startup.
/// </summary>
public sealed class OpenAIEndpointDescriptor
{
    internal OpenAIEndpointDescriptor(
        string canonicalEndpoint,
        Uri clientEndpoint,
        Uri modelsEndpoint,
        string fingerprintMaterial,
        string endpointFingerprint,
        bool useCompatibilityHandler)
    {
        CanonicalEndpoint = canonicalEndpoint;
        ClientEndpoint = clientEndpoint;
        ModelsEndpoint = modelsEndpoint;
        FingerprintMaterial = fingerprintMaterial;
        EndpointFingerprint = endpointFingerprint;
        UseCompatibilityHandler = useCompatibilityHandler;
    }

    public string CanonicalEndpoint { get; }
    public Uri ClientEndpoint { get; }
    public Uri ModelsEndpoint { get; }
    public string FingerprintMaterial { get; }
    public string EndpointFingerprint { get; }
    public bool UseCompatibilityHandler { get; }
}
