using System.Formats.Asn1;
using System.Security.Cryptography.X509Certificates;

namespace CodingAgent.Api.Configuration;

// OTLP configuration/selected-peer signature profile, independent of native weak-hash defaults.
// This inspects the algorithm envelope only: it never establishes trust or verifies a signature.
internal static class AgentOtlpCertificateSignaturePolicy
{
    private const string RsaPss = "1.2.840.113549.1.1.10";
    private const string Mgf1 = "1.2.840.113549.1.1.8";

    internal static bool IsSupported(X509Certificate2 certificate) => IsSupported(certificate.RawDataMemory);

    internal static bool IsSupported(ReadOnlyMemory<byte> certificateDer)
    {
        try
        {
            var reader = new AsnReader(certificateDer, AsnEncodingRules.DER);
            var certificate = reader.ReadSequence();
            var tbs = certificate.ReadSequence();
            if (tbs.HasData && tbs.PeekTag().HasSameClassAndValue(Context(0)))
            {
                var version = tbs.ReadSequence(Context(0));
                var value = version.ReadInteger();
                if (value < 0 || value > 2) return false;
                version.ThrowIfNotEmpty();
            }
            _ = tbs.ReadIntegerBytes();
            var inner = ReadAlgorithm(tbs.ReadSequence());
            // The X509 loader and native chain validator own full TBSCertificate validation.
            while (tbs.HasData) _ = tbs.ReadEncodedValue();
            var outer = ReadAlgorithm(certificate.ReadSequence());
            var signature = certificate.ReadBitString(out var unusedBits);
            certificate.ThrowIfNotEmpty();
            reader.ThrowIfNotEmpty();
            return inner is not null && inner == outer && unusedBits == 0 && signature.Length > 0;
        }
        catch (AsnContentException)
        {
            return false;
        }
    }

    private static Algorithm? ReadAlgorithm(AsnReader algorithm)
    {
        var oid = algorithm.ReadObjectIdentifier();
        switch (oid)
        {
            // RFC 4055: accept both absent and NULL RSA parameters, never arbitrary parameters.
            case "1.2.840.113549.1.1.11": // sha256WithRSAEncryption
            case "1.2.840.113549.1.1.12": // sha384WithRSAEncryption
            case "1.2.840.113549.1.1.13": // sha512WithRSAEncryption
                ReadOptionalNull(algorithm);
                return new Algorithm(oid);
            // RFC 5758: ECDSA parameters must be absent.
            case "1.2.840.10045.4.3.2":
            case "1.2.840.10045.4.3.3":
            case "1.2.840.10045.4.3.4":
                algorithm.ThrowIfNotEmpty();
                return new Algorithm(oid);
            case RsaPss:
                return ReadPss(algorithm);
            default:
                return null; // Includes SHA-1, MD5, unknown and unsupported profiles.
        }
    }

    private static Algorithm? ReadPss(AsnReader algorithm)
    {
        // Absent/default hash or MGF parameters mean SHA-1, not a strong unspecified default.
        var parameters = algorithm.ReadSequence();
        algorithm.ThrowIfNotEmpty();
        var hashField = parameters.ReadSequence(Context(0));
        var hash = ReadHash(hashField.ReadSequence());
        hashField.ThrowIfNotEmpty();
        var mgfField = parameters.ReadSequence(Context(1));
        var mgf = mgfField.ReadSequence();
        if (mgf.ReadObjectIdentifier() != Mgf1) return null;
        var mgfHash = ReadHash(mgf.ReadSequence());
        mgf.ThrowIfNotEmpty();
        mgfField.ThrowIfNotEmpty();
        var salt = 20; // RFC 4055 ASN.1 default; salt length is not a hash strength test.
        if (parameters.HasData && parameters.PeekTag().HasSameClassAndValue(Context(2)))
        {
            var field = parameters.ReadSequence(Context(2));
            if (!field.TryReadInt32(out salt) || salt < 0) return null;
            field.ThrowIfNotEmpty();
        }
        var trailer = 1;
        if (parameters.HasData && parameters.PeekTag().HasSameClassAndValue(Context(3)))
        {
            var field = parameters.ReadSequence(Context(3));
            if (!field.TryReadInt32(out trailer) || trailer != 1) return null;
            field.ThrowIfNotEmpty();
        }
        parameters.ThrowIfNotEmpty(); // Reject duplicates, reordered fields, unknown tags and trailing values.
        if (hash is null || mgfHash is null) return null;
        // Native signature verification still enforces key-specific PSS and path constraints.
        return new Algorithm(RsaPss, hash, mgfHash, salt, trailer);
    }

    private static string? ReadHash(AsnReader algorithm)
    {
        var oid = algorithm.ReadObjectIdentifier();
        ReadOptionalNull(algorithm);
        return oid is "2.16.840.1.101.3.4.2.1" or "2.16.840.1.101.3.4.2.2" or "2.16.840.1.101.3.4.2.3"
            ? oid : null;
    }

    private static void ReadOptionalNull(AsnReader algorithm)
    {
        if (algorithm.HasData) algorithm.ReadNull();
        algorithm.ThrowIfNotEmpty();
    }

    private static Asn1Tag Context(int value) => new(TagClass.ContextSpecific, value, isConstructed: true);

    // Compare semantic identifiers (RSA NULL/absent and PSS ASN.1 defaults are equivalent).
    private sealed record Algorithm(string Oid, string? Hash = null, string? MgfHash = null, int Salt = 0, int Trailer = 0);
}
