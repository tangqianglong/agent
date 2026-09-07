using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;

namespace CodingAgent.Infrastructure.Agents;

/// <summary>
/// Preserves the default DeveloperAction wire representation while enforcing its existing
/// character limit before materializing the complete JSON string. This is a serializer-local
/// allocation boundary, not an admission limit for provider parsing or concurrent sessions.
/// </summary>
internal static class DeveloperActionPayloadSerializer
{
    private static readonly JsonSerializerOptions Options = CreateOptions();

    public static string Serialize(DeveloperAction? action)
    {
        var output = new BoundedPayloadWriter();
        using var writer = new Utf8JsonWriter(output, new JsonWriterOptions
        {
            Encoder = JavaScriptEncoder.Default
        });
        JsonSerializer.Serialize(writer, action, Options);
        writer.Flush();
        return Encoding.UTF8.GetString(output.WrittenSpan);
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.Default };
        options.Converters.Add(new SegmentedStringConverter());
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    private static DeveloperSessionStepIntegrityException InvalidPayload() => new(
        "Developer execution fingerprint action payload is invalid.");

    private sealed class SegmentedStringConverter : JsonConverter<string>
    {
        // .NET's writer may reserve 6 escaped chars * 3 UTF8 bytes per input char.
        // Small segments bound both this reservation and the temporary escape buffer.
        private const int SegmentCharacters = 256;

        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.GetString();

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        {
            var remaining = value.AsSpan();
            while (remaining.Length > SegmentCharacters)
            {
                writer.WriteStringValueSegment(remaining[..SegmentCharacters], isFinalSegment: false);
                remaining = remaining[SegmentCharacters..];
            }
            // The writer retains a trailing high surrogate between segments, matching the
            // ordinary default encoder for valid pairs and malformed UTF16 alike.
            writer.WriteStringValueSegment(remaining, isFinalSegment: true);
        }
    }

    private sealed class BoundedPayloadWriter : IBufferWriter<byte>
    {
        // A separate fixed scratch page satisfies legitimate writer overreservation even
        // when the final output is exactly at its limit. Never grow to an untrusted sizeHint.
        private readonly byte[] _scratch = new byte[8192];
        private byte[] _payload = new byte[4096];
        private int _length;
        public ReadOnlySpan<byte> WrittenSpan => _payload.AsSpan(0, _length);

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
            if (sizeHint > _scratch.Length) throw InvalidPayload();
            return _scratch;
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public void Advance(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(count, _scratch.Length);
            const int maximum = DeveloperSessionStepPayloadLimits.MaximumActionCharacters;
            if (count > maximum - _length) throw InvalidPayload();
            // Default System.Text.Json escapes non-ASCII string content. Keep the byte cap
            // equivalent to the existing UTF16-character cap; fail closed if that assumption
            // changes rather than silently changing persisted canonical identities.
            foreach (var value in _scratch.AsSpan(0, count))
                if (value > 0x7f) throw InvalidPayload();

            var required = _length + count;
            if (required > _payload.Length)
            {
                var replacement = new byte[Math.Min(maximum, Math.Max(required, _payload.Length * 2))];
                _payload.AsSpan(0, _length).CopyTo(replacement);
                _payload = replacement;
            }
            _scratch.AsSpan(0, count).CopyTo(_payload.AsSpan(_length));
            _length = required;
        }
    }
}
