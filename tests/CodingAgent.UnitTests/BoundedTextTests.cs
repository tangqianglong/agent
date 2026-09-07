using CodingAgent.Application.Utilities;

namespace CodingAgent.UnitTests;

public sealed class BoundedTextTests
{
    [Fact]
    public void TruncateMiddle_PreservesHeadAndTailWithinHardLimit()
    {
        var input = string.Concat(Enumerable.Range(0, 100).Select(index => (char)('A' + index % 26)));

        var result = BoundedText.TruncateMiddle(input, 40);

        Assert.True(result.Length <= 40);
        Assert.StartsWith(input[..11], result, StringComparison.Ordinal);
        Assert.EndsWith(input[^10..], result, StringComparison.Ordinal);
        Assert.Contains("truncated", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Buffer_DrainsIncrementalContentWithoutLosingTheLatestDiagnostics()
    {
        var buffer = new BoundedTextBuffer(48);
        buffer.Append("HEADER-IMPORTANT-");
        for (var index = 0; index < 100; index++) buffer.Append($"line-{index:D3};");
        buffer.Append("-FINAL-ERROR");

        var result = buffer.ToString();

        Assert.True(buffer.IsTruncated);
        Assert.True(result.Length <= 48);
        Assert.StartsWith("HEADER-IMPORT", result, StringComparison.Ordinal);
        Assert.EndsWith("-FINAL-ERROR", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Buffer_ReturnsCompleteTextWhenItFits()
    {
        var buffer = new BoundedTextBuffer(100);
        buffer.Append("complete output");

        Assert.False(buffer.IsTruncated);
        Assert.Equal("complete output", buffer.ToString());
    }
}
