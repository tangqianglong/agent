using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CodingAgent.Api.Configuration;

internal static class AgentTlsPresentationChainPolicy
{
    internal static void Validate(
        X509Certificate2 certificate,
        X509Certificate2Collection intermediates,
        DateTimeOffset now,
        string applicationPolicyOid,
        string purpose)
    {
        // A leaf-only bundle remains supported. Without an independent presentation issuer inventory
        // we cannot distinguish an omitted root from an omitted intermediate.
        if (intermediates.Count == 0)
            return;

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.ExtraStore.AddRange(intermediates);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        chain.ChainPolicy.VerificationTime = now.UtcDateTime;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(applicationPolicyOid));
        var built = chain.Build(certificate);

        // This validates presentation material, NOT peer authentication. The remote peer owns trust
        // of our local identity; peer-authentication CA bundles are unrelated. Only an unknown
        // terminal issuer/trust anchor is allowed here. All signature, usage, time and constraint
        // errors still fail closed, including errors accompanying PartialChain/UntrustedRoot.
        const X509ChainStatusFlags allowedTerminalStatus =
            X509ChainStatusFlags.PartialChain | X509ChainStatusFlags.UntrustedRoot;
        if ((!built && chain.ChainStatus.Length == 0) ||
            chain.ChainElements.Count < intermediates.Count + 1 ||
            !chain.ChainElements[0].Certificate.RawData.AsSpan().SequenceEqual(certificate.RawData) ||
            chain.ChainStatus.Any(status => (status.Status & ~allowedTerminalStatus) != 0))
        {
            throw new InvalidOperationException($"The {purpose} certificate path is invalid.");
        }

        for (var index = 0; index < chain.ChainElements.Count; index++)
        {
            var allowed = index == chain.ChainElements.Count - 1
                ? allowedTerminalStatus : X509ChainStatusFlags.NoError;
            if (chain.ChainElements[index].ChainElementStatus.Any(status => (status.Status & ~allowed) != 0))
                throw new InvalidOperationException($"The {purpose} certificate path is invalid.");
        }

        // Preserve unordered PEM CA inputs: the native builder orders them. Every supplied CA must
        // occur in the contiguous path prefix above the leaf, not merely somewhere in an ambient
        // store-assisted path. Cached issuers may extend the tail, but may not bridge a configured
        // internal hole, replace a same-DN/different-key CA, or hide an unrelated appended CA.
        foreach (var intermediate in intermediates.Cast<X509Certificate2>())
        {
            if (!Enumerable.Range(1, intermediates.Count).Any(index =>
                    chain.ChainElements[index].Certificate.RawData.AsSpan().SequenceEqual(intermediate.RawData)))
            {
                throw new InvalidOperationException($"The {purpose} certificate path is disconnected.");
            }
        }
    }
}
