using CodingAgent.Api.Journal;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.IntegrationTests;

public sealed class DurableLlmControlTextContractTests
{
    public static IEnumerable<object[]> MalformedPersistedCases()
    {
        foreach (var identity in new[] { false, true })
        foreach (var field in new[] { "NodeKey", "HandlerVersion", "dispatch 1 ErrorCode" })
        foreach (var codeUnit in new[] { 0xd800, 0xdc00 })
            yield return [identity, field, codeUnit];
    }

    public static IEnumerable<object[]> ValidUnicodeCases()
    {
        foreach (var identity in new[] { false, true })
        foreach (var value in new[] { "replacement-\uFFFD", "astral-\U0001F642" })
            yield return [identity, value];
    }

    [Theory]
    [MemberData(nameof(MalformedPersistedCases))]
    public void PersistedText_RejectsMalformedUtf16AsIntegrityFailure(
        bool identity,
        string field,
        int malformedCodeUnit)
    {
        var operationId = Guid.NewGuid();
        var malformed = "prefix-" + new string((char)malformedCodeUnit, 1);

        var error = Assert.Throws<DurableOperationIntegrityException>(() =>
        {
            if (identity)
            {
                DurableLlmControlTextContract.ValidatePersistedIdentity(
                    operationId, malformed, 256, field);
            }
            else
            {
                DurableLlmControlTextContract.ValidatePersistedRequired(
                    operationId, malformed, 256, field);
            }
        });

        Assert.Contains(operationId.ToString(), error.Message, StringComparison.Ordinal);
        Assert.Contains(field, error.Message, StringComparison.Ordinal);
        var cause = Assert.IsAssignableFrom<ArgumentException>(error.InnerException);
        Assert.Equal(field, cause.ParamName);
        Assert.Contains("malformed UTF-16", cause.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(ValidUnicodeCases))]
    public void PersistedText_AllowsReplacementCharacterAndAstralPair(bool identity, string value)
    {
        var operationId = Guid.NewGuid();

        if (identity)
        {
            DurableLlmControlTextContract.ValidatePersistedIdentity(
                operationId, value, 256, "NodeKey");
        }
        else
        {
            DurableLlmControlTextContract.ValidatePersistedRequired(
                operationId, value, 256, "dispatch 1 ErrorCode");
        }
    }

    [Fact]
    public void PersistedOptionalText_AllowsNullButRejectsMalformedNonNullValue()
    {
        var operationId = Guid.NewGuid();
        DurableLlmControlTextContract.ValidatePersistedOptional(
            operationId, null, 256, "ManualRecoveryReasonCode");

        var error = Assert.Throws<DurableOperationIntegrityException>(() =>
            DurableLlmControlTextContract.ValidatePersistedOptional(
                operationId, new string((char)0xd800, 1), 256, "ManualRecoveryReasonCode"));

        Assert.Contains("ManualRecoveryReasonCode", error.Message, StringComparison.Ordinal);
        Assert.Contains("malformed UTF-16", error.InnerException!.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("line\nbreak", "cannot contain line breaks")]
    [InlineData("Cafe\u0301", "must already be NFC normalized")]
    public void PersistedIdentity_RejectsNonCanonicalIdentityWithoutRepair(
        string value,
        string expectedCause)
    {
        var operationId = Guid.NewGuid();

        var error = Assert.Throws<DurableOperationIntegrityException>(() =>
            DurableLlmControlTextContract.ValidatePersistedIdentity(
                operationId, value, 256, "NodeKey"));

        Assert.Contains("NodeKey", error.Message, StringComparison.Ordinal);
        var cause = Assert.IsAssignableFrom<ArgumentException>(error.InnerException);
        Assert.Equal("NodeKey", cause.ParamName);
        Assert.Contains(expectedCause, cause.Message, StringComparison.Ordinal);
    }
}