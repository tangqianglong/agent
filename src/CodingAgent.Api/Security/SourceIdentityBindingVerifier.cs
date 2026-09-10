using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;

namespace CodingAgent.Api.Security;

/// <summary>
/// Verifies a control-plane HMAC over the stable source identity and the exact requested project path.
/// The signature is authorization evidence for the binding, not a replacement for API authentication.
/// </summary>
public sealed class SourceIdentityBindingVerifier : IDisposable
{
    private const string RetiredError = "The source identity binding verifier is no longer available.";
    private const string SignaturePrefix = "v1=";
    private const string PayloadDomain = "coding-agent-source-binding/v1\n";
    // Keys are already constructor-bound; keep their required/header policy at the same lifetime.
    private readonly bool _requireSignedBindings;
    private readonly string _bindingSignatureHeaderName;
    private readonly byte[][] _signingKeys;
    // Serialize authorization comparison with erasure; never hold this across request access.
    private readonly object _keyLifetimeGate = new();
    private bool _disposed;

    public SourceIdentityBindingVerifier(SourceMutationLockOptions options)
    {
        _requireSignedBindings = options.RequireSignedBindings;
        _bindingSignatureHeaderName = options.BindingSignatureHeaderName;
        _signingKeys = options.GetConfiguredBindingSigningKeys()
            .Select(EncodeSigningKey)
            .ToArray();
    }

    public bool TryValidate(
        HttpRequest request,
        string projectPath,
        string? sourceIdentity,
        out string? error)
    {
        error = null;
        lock (_keyLifetimeGate)
        {
            if (_disposed)
            {
                error = RetiredError;
                return false;
            }
            if (!_requireSignedBindings)
                return true;
        }

        if (request.Headers.TryGetValue(_bindingSignatureHeaderName, out var values) is false ||
            values.Count != 1)
        {
            error = $"Exactly one {_bindingSignatureHeaderName} header is required.";
            return false;
        }

        byte[] suppliedSignature;
        try
        {
            suppliedSignature = ParseSignature(values[0] ?? string.Empty);
        }
        catch (ArgumentException exception)
        {
            error = exception.Message;
            return false;
        }

        byte[] payload;
        try
        {
            payload = CreatePayload(projectPath, sourceIdentity ?? throw new ArgumentException(
                "sourceIdentity is required for a signed source binding."));
        }
        catch (ArgumentException exception)
        {
            error = exception.Message;
            return false;
        }

        lock (_keyLifetimeGate)
        {
            // Retirement may occur while external request access or payload parsing is in progress.
            if (_disposed)
            {
                error = RetiredError;
                return false;
            }

            var accepted = false;
            foreach (var signingKey in _signingKeys)
            {
                var expected = HMACSHA256.HashData(signingKey, payload);
                accepted |= CryptographicOperations.FixedTimeEquals(expected, suppliedSignature);
            }

            if (accepted)
                return true;

            error = "The source identity binding signature is invalid for this projectPath/sourceIdentity pair.";
            return false;
        }
    }

    /// <summary>
    /// Retires this instance and clears its owned encoded keys. Previously accepted bindings are
    /// not revoked, and immutable configuration strings remain outside this instance's custody.
    /// </summary>
    public void Dispose()
    {
        lock (_keyLifetimeGate)
        {
            if (_disposed)
                return;

            _disposed = true;
            foreach (var signingKey in _signingKeys)
                CryptographicOperations.ZeroMemory(signingKey);
        }
    }

    internal static string CreateSignature(string signingKey, string projectPath, string sourceIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(signingKey);
        var signature = HMACSHA256.HashData(
            EncodeSigningKey(signingKey),
            CreatePayload(projectPath, sourceIdentity));
        return SignaturePrefix + Convert.ToHexStringLower(signature);
    }

    private static byte[] EncodeSigningKey(string signingKey)
    {
        if (!IdentityTextEncoding.TryGetUtf8ByteCount(signingKey, out _))
        {
            throw new ArgumentException(
                "Source binding signing keys must contain well-formed Unicode text.",
                nameof(signingKey));
        }

        return Encoding.UTF8.GetBytes(signingKey);
    }

    private static byte[] CreatePayload(string projectPath, string sourceIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        var normalizedPath = projectPath.Normalize(NormalizationForm.FormC);
        var normalizedIdentity = SourceMutationIdentity.Normalize(sourceIdentity);
        var pathBytes = Encoding.UTF8.GetBytes(normalizedPath);
        var identityBytes = Encoding.UTF8.GetBytes(normalizedIdentity);

        using var stream = new MemoryStream();
        WriteUtf8(stream, PayloadDomain);
        WriteUtf8(stream, pathBytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        stream.WriteByte((byte)'\n');
        stream.Write(pathBytes);
        stream.WriteByte((byte)'\n');
        WriteUtf8(stream, identityBytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        stream.WriteByte((byte)'\n');
        stream.Write(identityBytes);
        return stream.ToArray();
    }

    private static byte[] ParseSignature(string value)
    {
        if (!value.StartsWith(SignaturePrefix, StringComparison.Ordinal) ||
            value.Length != SignaturePrefix.Length + 64)
        {
            throw new ArgumentException(
                "The source identity binding signature must use v1=<64 hexadecimal SHA-256 characters>.");
        }

        try
        {
            return Convert.FromHexString(value[SignaturePrefix.Length..]);
        }
        catch (FormatException exception)
        {
            throw new ArgumentException(
                "The source identity binding signature contains invalid hexadecimal characters.",
                exception);
        }
    }

    private static void WriteUtf8(Stream stream, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        stream.Write(bytes);
    }
}
