using CodingAgent.Api.Jobs;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerDefinitionNormalizerTests
{
    [Fact]
    public void Normalize_PreservesGroupingAndStringLiteralCase()
    {
        var normalized = SqlServerDefinitionNormalizer.Normalize(
            " ([Digest] NOT LIKE '%[^0-9a-f]%' OR ([Version] = (1) AND [State] IS NULL)) ");

        Assert.Equal("(DIGESTNOTLIKE'%[^0-9a-f]%'OR(VERSION=(1)ANDSTATEISNULL))", normalized);
        Assert.NotEqual(
            normalized,
            SqlServerDefinitionNormalizer.Normalize(
                " ([Digest] NOT LIKE '%[^0-9A-F]%' OR ([Version] = (1) AND [State] IS NULL)) "));
    }

    [Fact]
    public void Normalize_HandlesEscapedQuotesAndEscapedIdentifierDelimiters()
    {
        var normalized = SqlServerDefinitionNormalizer.Normalize(
            "[Owner]]Name] = N'O''Brien [prod]' AND [Enabled] = (1)");

        Assert.Equal("OWNER]NAME=N'O''Brien [prod]'ANDENABLED=(1)", normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Normalize_EmptyDefinitionReturnsEmpty(string? definition)
    {
        Assert.Empty(SqlServerDefinitionNormalizer.Normalize(definition));
    }
}
