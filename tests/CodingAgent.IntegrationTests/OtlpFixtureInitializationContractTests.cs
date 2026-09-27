using System.Reflection;
using System.Reflection.Emit;
using CodingAgent.Api.Configuration;

namespace CodingAgent.IntegrationTests;

// Compiled constructor contracts only: never instantiate these certificate fixtures.
// No certificates, private keys, PFX, stores, processes, sockets or files are created.
public sealed class OtlpFixtureInitializationContractTests
{
    [Theory]
    [InlineData(typeof(OtlpCertificateSignatureTests), "SignatureFixture", "CreateCertificate")]
    [InlineData(typeof(OtlpCertificateStrengthTests), "TlsFixture", "CreateCertificate")]
    [InlineData(typeof(OtlpClientChainPolicyTests), "ClientChainFixture", "Create")]
    [InlineData(typeof(OtlpPresentationTrustSeparationTests), "PresentationFixture", "Create")]
    [InlineData(typeof(OtlpTransportExpirationTests), "MaterialFixture", "CaRequest")]
    public void ConfigurationFailure_RemovesOnlyEmptyScratchBeforeCertificateCreation(
        Type owner, string fixtureName, string certificateFactoryName)
    {
        var fixture = owner.GetNestedType(fixtureName, BindingFlags.NonPublic);
        Assert.NotNull(fixture);
        var constructor = Assert.Single(fixture.GetConstructors(BindingFlags.Instance | BindingFlags.Public));
        var body = constructor.GetMethodBody();
        Assert.NotNull(body);
        var instructions = Instructions(constructor).ToArray();
        var configure = typeof(WindowsOtlpTestTransport).GetMethod(nameof(WindowsOtlpTestTransport.Configure),
            BindingFlags.NonPublic | BindingFlags.Static, [typeof(AgentOtlpExporterOptions), typeof(string)]);
        Assert.NotNull(configure);
        var configured = Assert.Single(instructions, instruction => instruction.Method == configure);
        var factories = instructions.Where(instruction => instruction.Method?.DeclaringType == fixture &&
            instruction.Method.Name == certificateFactoryName).ToArray();
        Assert.NotEmpty(factories);
        Assert.All(factories, call => Assert.True(configured.Offset < call.Offset,
            "Validate the transport bundle before generating certificate material."));
        Assert.DoesNotContain(instructions.Where(instruction => instruction.Offset < configured.Offset),
            instruction => instruction.Method?.DeclaringType?.Namespace?.StartsWith(
                "System.Security.Cryptography", StringComparison.Ordinal) == true);

        var cleanup = Assert.Single(body.ExceptionHandlingClauses, clause =>
            clause.Flags == ExceptionHandlingClauseOptions.Clause &&
            configured.Offset >= clause.TryOffset && configured.Offset < clause.TryOffset + clause.TryLength);
        Assert.True(cleanup.CatchType == typeof(object) || cleanup.CatchType == typeof(Exception));
        Assert.All(factories, call => Assert.False(call.Offset >= cleanup.TryOffset &&
            call.Offset < cleanup.TryOffset + cleanup.TryLength,
            "The empty-directory cleanup must not handle partially created certificate material."));
        var handler = instructions.Where(instruction => instruction.Offset >= cleanup.HandlerOffset &&
            instruction.Offset < cleanup.HandlerOffset + cleanup.HandlerLength).ToArray();
        var deleteEmptyDirectory = typeof(Directory).GetMethod(nameof(Directory.Delete), [typeof(string)]);
        Assert.NotNull(deleteEmptyDirectory);
        Assert.Single(handler, instruction => instruction.Method == deleteEmptyDirectory);
        var directoryGetter = fixture.GetProperty("DirectoryPath")?.GetMethod;
        Assert.All(handler.Where(instruction => instruction.Method is not null), instruction =>
            Assert.True(instruction.Method == deleteEmptyDirectory || instruction.Method == directoryGetter,
                "Helper rejection may only remove its empty scratch directory; never open certificate stores."));
        Assert.Contains(handler, instruction => instruction.OpCode == OpCodes.Rethrow);
    }

    private sealed record Instruction(int Offset, OpCode OpCode, MethodBase? Method);

    private static IEnumerable<Instruction> Instructions(ConstructorInfo constructor)
    {
        var opcodes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.FieldType == typeof(OpCode))
            .Select(field => (OpCode)field.GetValue(null)!)
            .GroupBy(opcode => unchecked((ushort)opcode.Value))
            .ToDictionary(group => group.Key, group => group.First());
        var il = constructor.GetMethodBody()?.GetILAsByteArray();
        Assert.NotNull(il);
        var offset = 0;
        while (offset < il.Length)
        {
            var instructionOffset = offset;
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
            MethodBase? method = null;
            if (opcode.OperandType == OperandType.InlineMethod)
            {
                method = constructor.Module.ResolveMethod(BitConverter.ToInt32(il, offset));
                Assert.NotNull(method);
            }
            yield return new Instruction(instructionOffset, opcode, method);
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
