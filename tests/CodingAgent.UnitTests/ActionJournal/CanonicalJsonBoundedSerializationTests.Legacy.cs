using System.Buffers;
using System.Globalization;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace CodingAgent.UnitTests.ActionJournal;

/// <summary>
/// Versioned canonical JSON used by action-journal identities and hashes.
/// Changing any emitted byte requires a new canonical version.
/// </summary>
internal static class Round454CanonicalJsonOracle
{
    public const int Version = 1;
    public const string VersionName = "canonical-json/v1";

    private static readonly JavaScriptEncoder Encoder = JavaScriptEncoder.Create(UnicodeRanges.All);
    private static readonly JsonSerializerOptions SerializerOptions = CreateSerializerOptions();

    public static byte[] SerializeToUtf8Bytes<T>(T value)
    {
        var element = JsonSerializer.SerializeToElement(value, SerializerOptions);
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Encoder = Encoder,
            Indented = false,
            SkipValidation = false
        });

        WriteCanonicalValue(writer, element);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    public static string Serialize<T>(T value) =>
        Encoding.UTF8.GetString(SerializeToUtf8Bytes(value));

    /// <summary>
    /// Produces a repository/workspace-relative path with platform-independent separators.
    /// The caller must explicitly choose whether path identity is case-sensitive.
    /// </summary>
    public static string NormalizeRelativePath(string path, Round454CanonicalPathComparison comparison)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!Enum.IsDefined(comparison))
            throw new ArgumentOutOfRangeException(nameof(comparison));

        var normalized = NormalizeString(path).Replace('\\', '/');
        if (normalized.Length == 0)
            throw new ArgumentException("Path cannot be empty.", nameof(path));
        if (normalized.Contains('\n'))
            throw new ArgumentException("Path cannot contain line breaks.", nameof(path));
        if (normalized.StartsWith("/", StringComparison.Ordinal) ||
            (normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':'))
        {
            throw new ArgumentException("Path must be workspace or repository relative.", nameof(path));
        }

        var segments = new List<string>();
        foreach (var segment in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (segment == "..")
                throw new ArgumentException("Parent path segments are not allowed.", nameof(path));
            if (segment.Contains('\0'))
                throw new ArgumentException("Path cannot contain NUL characters.", nameof(path));

            segments.Add(comparison == Round454CanonicalPathComparison.OrdinalIgnoreCase
                ? segment.ToLowerInvariant()
                : segment);
        }

        return segments.Count == 0 ? "." : string.Join('/', segments);
    }

    internal static string NormalizeString(string value) =>
        value.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Normalize(NormalizationForm.FormC);

    private static JsonSerializerOptions CreateSerializerOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            DictionaryKeyPolicy = null,
            Encoder = Encoder,
            NumberHandling = JsonNumberHandling.Strict,
            PropertyNameCaseInsensitive = false,
            WriteIndented = false
        };

        options.Converters.Add(new CanonicalGuidConverter());
        options.Converters.Add(new CanonicalDateTimeOffsetConverter());
        options.Converters.Add(new RejectDateTimeConverter());
        options.Converters.Add(new CanonicalEnumConverterFactory());
        return options;
    }

    private static void WriteCanonicalValue(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                WriteCanonicalObject(writer, element);
                return;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteCanonicalValue(writer, item);
                writer.WriteEndArray();
                return;
            case JsonValueKind.String:
                writer.WriteStringValue(NormalizeString(element.GetString()!));
                return;
            case JsonValueKind.Number:
                writer.WriteRawValue(CanonicalizeNumber(element.GetRawText()), skipInputValidation: false);
                return;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                return;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                return;
            case JsonValueKind.Null:
                writer.WriteNullValue();
                return;
            default:
                throw new JsonException($"Unsupported JSON token kind {element.ValueKind}.");
        }
    }

    private static void WriteCanonicalObject(Utf8JsonWriter writer, JsonElement element)
    {
        var properties = element.EnumerateObject()
            .Select(property => new CanonicalProperty(NormalizeString(property.Name), property.Value))
            .OrderBy(property => property.Name, StringComparer.Ordinal)
            .ToArray();

        for (var index = 1; index < properties.Length; index++)
        {
            if (string.Equals(properties[index - 1].Name, properties[index].Name, StringComparison.Ordinal))
            {
                throw new JsonException(
                    $"Object contains duplicate property name '{properties[index].Name}' after canonical normalization.");
            }
        }

        writer.WriteStartObject();
        foreach (var property in properties)
        {
            writer.WritePropertyName(property.Name);
            WriteCanonicalValue(writer, property.Value);
        }
        writer.WriteEndObject();
    }

    private static string CanonicalizeNumber(string raw)
    {
        // Only validated JsonElement number tokens reach this method. JSON integer tokens
        // have no leading plus/zeros, and v1 deliberately keeps them in plain notation.
        if (!raw.ContainsAny('.', 'e', 'E')) return raw == "-0" ? "0" : raw;

        var negative = raw[0] == '-';
        var unsigned = negative ? raw.AsSpan(1) : raw.AsSpan();
        var exponentIndex = unsigned.IndexOfAny('e', 'E');
        var significand = exponentIndex < 0 ? unsigned : unsigned[..exponentIndex];
        var decimalPoint = significand.IndexOf('.');
        var fractionLength = decimalPoint < 0 ? 0 : significand.Length - decimalPoint - 1;
        var digits = decimalPoint < 0
            ? significand.ToString()
            : string.Concat(significand[..decimalPoint], significand[(decimalPoint + 1)..]);
        digits = digits.TrimStart('0');
        // A zero significand is zero even with an arbitrarily long, valid exponent.
        if (digits.Length == 0) return "0";

        var trailingZeroCount = digits.Length - digits.TrimEnd('0').Length;
        if (trailingZeroCount > 0) digits = digits[..^trailingZeroCount];

        var exponentStart = exponentIndex < 0 ? raw.Length : exponentIndex + (negative ? 2 : 1);
        var negativeExponent = exponentStart < raw.Length && raw[exponentStart] == '-';
        if (exponentStart < raw.Length && raw[exponentStart] is '+' or '-') exponentStart++;
        while (exponentStart < raw.Length && raw[exponentStart] == '0') exponentStart++;
        var exponentMagnitude = raw.AsSpan(exponentStart);

        if (exponentMagnitude.Length > 18)
        {
            // Magnitude >= 10^18; corrections are bounded by the int-sized token length.
            // The sign cannot change and v1 must use scientific notation. Adjust decimal
            // text directly rather than converting an untrusted exponent to/from binary.
            var adjustment = -(long)fractionLength + trailingZeroCount + digits.Length - 1;
            if (negativeExponent) adjustment = -adjustment;
            return FormatLargeExponent(raw, exponentStart, digits, negative, negativeExponent, adjustment);
        }

        // Up to 18 magnitude digits plus token-length corrections fit safely in Int64.
        var explicitExponent = exponentMagnitude.IsEmpty
            ? 0L
            : long.Parse(exponentMagnitude, NumberStyles.None, CultureInfo.InvariantCulture);
        if (negativeExponent) explicitExponent = -explicitExponent;
        var exponent = explicitExponent - fractionLength + trailingZeroCount;
        var decimalPosition = exponent + digits.Length;
        var sign = negative ? "-" : string.Empty;

        if (exponent >= 0 && decimalPosition <= 21)
        {
            return string.Concat(sign, digits, new string('0', checked((int)exponent)));
        }

        if (exponent < 0 && decimalPosition > 0)
        {
            var split = checked((int)decimalPosition);
            return string.Concat(sign, digits.AsSpan(0, split), ".", digits.AsSpan(split));
        }

        if (decimalPosition <= 0 && decimalPosition >= -5)
        {
            return string.Concat(sign, "0.", new string('0', checked((int)-decimalPosition)), digits);
        }

        var scientificExponent = decimalPosition - 1;
        var mantissa = digits.Length == 1
            ? digits
            : string.Concat(digits.AsSpan(0, 1), ".", digits.AsSpan(1));
        return string.Concat(
            sign,
            mantissa,
            "e",
            scientificExponent.ToString(CultureInfo.InvariantCulture));
    }

    private static string FormatLargeExponent(
        string raw, int exponentStart, string digits, bool negative, bool negativeExponent, long adjustment)
    {
        var exponentLength = AdjustedExponentLength(raw.AsSpan(exponentStart), adjustment);
        var length = checked((negative ? 1 : 0) + digits.Length + (digits.Length > 1 ? 1 : 0)
            + 1 + (negativeExponent ? 1 : 0) + exponentLength);
        // Allocate the final token once; the exponent itself has no proportional scratch.
        return string.Create(length,
            (Raw: raw, ExponentStart: exponentStart, Digits: digits, Negative: negative,
                NegativeExponent: negativeExponent, Adjustment: adjustment),
            static (destination, state) =>
            {
                var offset = 0;
                if (state.Negative) destination[offset++] = '-';
                destination[offset++] = state.Digits[0];
                if (state.Digits.Length > 1)
                {
                    destination[offset++] = '.';
                    state.Digits.AsSpan(1).CopyTo(destination[offset..]);
                    offset += state.Digits.Length - 1;
                }
                destination[offset++] = 'e';
                if (state.NegativeExponent) destination[offset++] = '-';
                WriteAdjustedExponent(state.Raw.AsSpan(state.ExponentStart), state.Adjustment, destination[offset..]);
            });
    }

    private static int AdjustedExponentLength(ReadOnlySpan<char> magnitude, long adjustment)
    {
        var length = 0;
        var carry = adjustment;
        for (var index = magnitude.Length - 1; index >= 0; index--)
        {
            if (AddDecimalDigit(magnitude[index], ref carry) != '0') length = magnitude.Length - index;
        }
        if (carry == 1) return checked(magnitude.Length + 1);
        if (carry != 0 || length == 0)
            throw new InvalidOperationException("Canonical exponent magnitude invariant violated.");
        return length;
    }

    private static void WriteAdjustedExponent(ReadOnlySpan<char> magnitude, long adjustment, Span<char> destination)
    {
        var carry = adjustment;
        var target = destination.Length - 1;
        for (var index = magnitude.Length - 1; index >= 0; index--)
        {
            var digit = AddDecimalDigit(magnitude[index], ref carry);
            if (target >= 0) destination[target--] = digit;
            else if (digit != '0')
                throw new InvalidOperationException("Canonical exponent cannot be truncated.");
        }
        if (carry == 1 && target == 0)
        {
            destination[target--] = '1';
            carry = 0;
        }
        if (carry != 0 || target != -1)
            throw new InvalidOperationException("Canonical exponent output length invariant violated.");
    }

    private static char AddDecimalDigit(char digit, ref long carry)
    {
        carry = Math.DivRem(digit - '0' + carry, 10, out var remainder);
        // C# division truncates toward zero; borrow needs floor division instead.
        if (remainder < 0)
        {
            remainder += 10;
            carry--;
        }
        return (char)('0' + remainder);
    }

    private readonly record struct CanonicalProperty(string Name, JsonElement Value);

    private sealed class CanonicalGuidConverter : JsonConverter<Guid>
    {
        public override Guid Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            Guid.ParseExact(reader.GetString()!, "D");

        public override void Write(Utf8JsonWriter writer, Guid value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString("D").ToLowerInvariant());

        public override Guid ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            Guid.ParseExact(reader.GetString()!, "D");

        public override void WriteAsPropertyName(Utf8JsonWriter writer, Guid value, JsonSerializerOptions options) =>
            writer.WritePropertyName(value.ToString("D").ToLowerInvariant());
    }

    private sealed class CanonicalDateTimeOffsetConverter : JsonConverter<DateTimeOffset>
    {
        private const string UtcFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            DateTimeOffset.Parse(reader.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.UtcDateTime.ToString(UtcFormat, CultureInfo.InvariantCulture));

        public override DateTimeOffset ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            DateTimeOffset.Parse(reader.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

        public override void WriteAsPropertyName(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
            writer.WritePropertyName(value.UtcDateTime.ToString(UtcFormat, CultureInfo.InvariantCulture));
    }

    private sealed class RejectDateTimeConverter : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException("Use DateTimeOffset for canonical journal inputs.");

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
            throw new NotSupportedException("Use DateTimeOffset for canonical journal inputs.");
    }

    private sealed class CanonicalEnumConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
        {
            var converterType = typeof(CanonicalEnumConverter<>).MakeGenericType(typeToConvert);
            return (JsonConverter)Activator.CreateInstance(converterType)!;
        }
    }

    private sealed class CanonicalEnumConverter<TEnum> : JsonConverter<TEnum>
        where TEnum : struct, Enum
    {
        private static readonly IReadOnlyDictionary<TEnum, string> NamesByValue = BuildNamesByValue();
        private static readonly IReadOnlyDictionary<string, TEnum> ValuesByName =
            NamesByValue.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);

        public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var protocolValue = reader.GetString()!;
            return ValuesByName.TryGetValue(protocolValue, out var value)
                ? value
                : throw new JsonException($"Unknown {typeof(TEnum).Name} protocol value '{protocolValue}'.");
        }

        public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) =>
            writer.WriteStringValue(GetProtocolValue(value));

        public override TEnum ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            Read(ref reader, typeToConvert, options);

        public override void WriteAsPropertyName(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) =>
            writer.WritePropertyName(GetProtocolValue(value));

        private static string GetProtocolValue(TEnum value) =>
            NamesByValue.TryGetValue(value, out var protocolValue)
                ? protocolValue
                : throw new JsonException(
                    $"Enum value '{value}' is not a declared fixed protocol value for {typeof(TEnum).Name}.");

        private static IReadOnlyDictionary<TEnum, string> BuildNamesByValue()
        {
            var namesByValue = new Dictionary<TEnum, string>();
            var valuesByName = new HashSet<string>(StringComparer.Ordinal);

            foreach (var field in typeof(TEnum).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                var value = (TEnum)field.GetValue(null)!;
                var protocolValue = field.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()?.Name
                    ?? field.GetCustomAttribute<EnumMemberAttribute>()?.Value
                    ?? field.Name;
                protocolValue = NormalizeString(protocolValue);

                if (!namesByValue.TryAdd(value, protocolValue))
                    throw new InvalidOperationException($"Enum {typeof(TEnum).Name} has duplicate numeric values.");
                if (!valuesByName.Add(protocolValue))
                    throw new InvalidOperationException(
                        $"Enum {typeof(TEnum).Name} has duplicate protocol value '{protocolValue}'.");
            }

            return namesByValue;
        }
    }
}

internal enum Round454CanonicalPathComparison
{
    Ordinal = 0,
    OrdinalIgnoreCase = 1
}




