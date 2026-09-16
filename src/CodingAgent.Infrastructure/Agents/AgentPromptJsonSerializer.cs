using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodingAgent.Infrastructure.Agents;

// Only ordinary prompt DTOs/projections with fixed property names use this serializer.
// Keep the default JSON representation, but never materialize its complete UTF8/string
// temporary before enforcing the captured whole-prompt character budget.
internal static class AgentPromptJsonSerializer
{
    private static readonly JsonSerializerOptions Options = CreateOptions();

    public static StringBuilder AppendRequiredJson<T>(
        this StringBuilder builder, T value, string role, int maxCharacters, bool appendNewLine = true)
    {
        var limit = Math.Max(1, maxCharacters);
        var jsonLimit = limit - (appendNewLine ? Environment.NewLine.Length : 0);
        if (builder.Length > jsonLimit) throw Overflow(role, limit);
        var output = new BoundedPromptWriter(builder, role, limit, jsonLimit);
        using var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Encoder = JavaScriptEncoder.Default });
        JsonSerializer.Serialize(writer, value, Options);
        writer.Flush();
        if (appendNewLine) builder.AppendLine();
        return builder;
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.Default };
        options.Converters.Add(new SegmentedStringConverter());
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    private static InvalidOperationException Overflow(string role, int limit) =>
        new($"{role} 必需 JSON 无法放入剩余 Prompt 预算（硬上限 {limit} 字符）。");

    private sealed class SegmentedStringConverter : JsonConverter<string>
    {
        private const int SegmentCharacters = 256;

        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.GetString();

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        {
            // Bound the writer's escape scratch and overreservation, not just its output.
            // The writer carries a trailing high surrogate to the next segment.
            var remaining = value.AsSpan();
            while (remaining.Length > SegmentCharacters)
            {
                writer.WriteStringValueSegment(remaining[..SegmentCharacters], isFinalSegment: false);
                remaining = remaining[SegmentCharacters..];
            }
            writer.WriteStringValueSegment(remaining, isFinalSegment: true);
        }
    }

    private sealed class BoundedPromptWriter(StringBuilder builder, string role, int limit, int jsonLimit) : IBufferWriter<byte>
    {
        // Satisfy legitimate writer overreservation even at an exact output boundary.
        // Never resize this page in response to an untrusted sizeHint.
        private readonly byte[] _scratch = new byte[8192];

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
            if (sizeHint > _scratch.Length) throw Overflow(role, limit);
            return _scratch;
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public void Advance(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(count, _scratch.Length);
            if ((long)builder.Length + count > jsonLimit) throw Overflow(role, limit);
            // Default JSON escapes non-ASCII text, so bytes equal UTF16 code units.
            // Do not silently change the budget if that encoding contract ever changes.
            foreach (var value in _scratch.AsSpan(0, count))
                if (value > 0x7f) throw Overflow(role, limit);
            Span<char> characters = stackalloc char[256];
            for (var offset = 0; offset < count; offset += characters.Length)
            {
                var bytes = _scratch.AsSpan(offset, Math.Min(characters.Length, count - offset));
                var written = Encoding.ASCII.GetChars(bytes, characters);
                builder.Append(characters[..written]);
            }
            // Earlier pages may already have been appended when a later page fails.
            // The caller throws and never dispatches that incomplete prompt.
        }
    }
}
