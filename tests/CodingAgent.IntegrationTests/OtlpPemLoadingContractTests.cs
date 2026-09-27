using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using CodingAgent.Api.Configuration;

namespace CodingAgent.IntegrationTests;

// These are compiled call-path/invalid-input contracts, not a valid-key or mTLS probe.
// No certificates, private keys, PFX files, certificate stores or sockets are created.
public sealed class OtlpPemLoadingContractTests
{
    [Fact]
    public void PemLoader_OnlyCallsPemImport_WithoutPkcs12OrPlatformPersistenceFallback()
    {
        var method = PemLoader();
        var body = method.GetMethodBody();
        Assert.NotNull(body);
        var calls = ReadMethodReferences(method).ToArray();
        var spanConversion = typeof(MemoryExtensions).GetMethod(
            nameof(MemoryExtensions.AsSpan), [typeof(string)]);
        var pemImport = typeof(X509Certificate2).GetMethod(
            nameof(X509Certificate2.CreateFromPem),
            [typeof(ReadOnlySpan<char>), typeof(ReadOnlySpan<char>)]);
        Assert.NotNull(spanConversion);
        Assert.NotNull(pemImport);

        // An exact allowlist also rejects moving the PFX/store work into another helper.
        Assert.Collection(
            calls,
            call => Assert.Equal(spanConversion, call),
            call => Assert.Equal(pemImport, call));
        Assert.Empty(body.ExceptionHandlingClauses);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("not a PEM certificate")]
    [InlineData("-----BEGIN CERTIFICATE-----\n!\n-----END CERTIFICATE-----")]
    public void PemLoader_InvalidCertificateFailsClosedBeforeAnyKeyImport(string certificatePem)
    {
        var load = PemLoader().CreateDelegate<PemLoaderDelegate>();
        Assert.Throws<CryptographicException>(() =>
        {
            using var unexpected = load(certificatePem, ReadOnlySpan<char>.Empty);
        });
    }

    private delegate X509Certificate2 PemLoaderDelegate(string certificatePem, ReadOnlySpan<char> keyPem);

    private static MethodInfo PemLoader()
    {
        var method = typeof(AgentOtlpSecureHttpClientFactory).GetMethod(
            "LoadSslClientCertificate", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return method;
    }

    private static IEnumerable<MethodBase> ReadMethodReferences(MethodInfo method)
    {
        var opcodes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.FieldType == typeof(OpCode))
            .Select(field => (OpCode)field.GetValue(null)!)
            .GroupBy(opcode => unchecked((ushort)opcode.Value))
            .ToDictionary(group => group.Key, group => group.First());
        var il = method.GetMethodBody()?.GetILAsByteArray();
        Assert.NotNull(il);
        var offset = 0;
        while (offset < il.Length)
        {
            ushort value = il[offset++];
            if (value == 0xfe)
            {
                Assert.True(offset < il.Length, "Truncated two-byte opcode.");
                value = (ushort)(0xfe00 | il[offset++]);
            }
            Assert.True(opcodes.TryGetValue(value, out var opcode), "Unknown IL opcode.");
            Assert.NotEqual(OpCodes.Calli, opcode);
            var length = opcode.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineBrTarget or OperandType.InlineField or OperandType.InlineI or
                    OperandType.InlineMethod or OperandType.InlineSig or OperandType.InlineString or
                    OperandType.InlineTok or OperandType.InlineType or OperandType.ShortInlineR => 4,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => SwitchOperandLength(il, offset),
                _ => throw new InvalidOperationException($"Unsupported IL operand: {opcode.OperandType}.")
            };
            Assert.InRange(length, 0, il.Length - offset);
            if (opcode.OperandType == OperandType.InlineMethod)
            {
                var called = method.Module.ResolveMethod(BitConverter.ToInt32(il, offset));
                Assert.NotNull(called);
                yield return called;
            }
            offset += length;
        }
    }

    private static int SwitchOperandLength(byte[] il, int offset)
    {
        Assert.True(offset <= il.Length - sizeof(int), "Truncated switch operand.");
        var count = BitConverter.ToInt32(il, offset);
        Assert.InRange(count, 0, (il.Length - offset - sizeof(int)) / sizeof(int));
        return checked(sizeof(int) * (count + 1));
    }
}
