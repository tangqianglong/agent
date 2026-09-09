using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace CodingAgent.Application.ActionJournal;

/// <summary>
/// Versioned canonical JSON used by action-journal identities and hashes.
/// Changing any emitted byte requires a new canonical version.
/// </summary>
public static class CanonicalJsonV1
{
    public const int Version = 1;
    public const string VersionName = "canonical-json/v1";

    private static readonly JavaScriptEncoder Encoder = JavaScriptEncoder.Create(UnicodeRanges.All);
    private static readonly JsonSerializerOptions SerializerOptions = CreateSerializerOptions();

    public static byte[] SerializeToUtf8Bytes<T>(T value)
    {
        using var document = JsonSerializer.SerializeToDocument(value, SerializerOptions);
        return SerializeElementToUtf8Bytes(document.RootElement);
    }

    private static byte[] SerializeElementToUtf8Bytes(JsonElement element)
    {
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
    /// Counts exact canonical UTF16 characters before allocating the final canonical output.
    /// The typed value is serialized at most once; the general intermediate JsonElement is not memory-bounded.
    /// Oversized values still undergo full canonical validation, preserving rejection errors.
    /// </summary>
    public static bool TrySerializeWithinCharacterLimit<T>(
        T value,
        int maximumCharacters,
        [NotNullWhen(true)] out string? canonical,
        out long characterCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumCharacters);
        // Only these static types use the built-in scalar string converter. A string
        // passed as IEnumerable<char>, for example, must retain its array semantics.
        // Malformed UTF16 must pass through the serializer's replacement behavior first.
        if ((typeof(T) == typeof(string) || typeof(T) == typeof(object)) &&
            value is string text && text.Length > maximumCharacters && IsWellFormedUtf16(text))
        {
            var scalarCounter = new CanonicalCharacterCounter();
            scalarCounter.AddString(NormalizeString(text));
            if (scalarCounter.Count > maximumCharacters)
            {
                // Reject without renting UTF8 serialization/unescaping buffers or decoding
                // a second copy of the immutable input. Normalization still allocates as needed.
                characterCount = scalarCounter.Count;
                canonical = null;
                return false;
            }
        }

        using var document = JsonSerializer.SerializeToDocument(value, SerializerOptions);
        var element = document.RootElement;
        var counter = new CanonicalCharacterCounter();
        WriteCanonicalValue(null, element, counter);
        characterCount = counter.Count;
        canonical = null;
        if (characterCount > maximumCharacters) return false;

        // Reuse the frozen intermediate, never invoke DTO getters a second time.
        var output = Encoding.UTF8.GetString(SerializeElementToUtf8Bytes(element));
        if (output.Length != characterCount)
            throw new JsonException("Canonical character count does not match canonical output.");
        canonical = output;
        return true;
    }

    private static bool IsWellFormedUtf16(ReadOnlySpan<char> value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (!char.IsSurrogate(value[index])) continue;
            if (!char.IsHighSurrogate(value[index]) || index + 1 >= value.Length ||
                !char.IsLowSurrogate(value[index + 1])) return false;
            index++;
        }
        return true;
    }

    /// <summary>
    /// Produces a repository/workspace-relative path with platform-independent separators.
    /// The caller must explicitly choose whether path identity is case-sensitive.
    /// </summary>
    public static string NormalizeRelativePath(string path, CanonicalPathComparison comparison)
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

            segments.Add(comparison == CanonicalPathComparison.OrdinalIgnoreCase
                ? segment.ToLowerInvariant()
                : segment);
        }

        return segments.Count == 0 ? "." : string.Join('/', segments);
    }

    internal static string NormalizeString(string value) =>
        NormalizeLineEndings(value).Normalize(NormalizationForm.FormC);

    private static string NormalizeLineEndings(string value)
    {
        var firstCarriageReturn = value.IndexOf('\r');
        if (firstCarriageReturn < 0) return value;

        var length = value.Length;
        for (var index = firstCarriageReturn; index + 1 < value.Length; index++)
        {
            if (value[index] != '\r' || value[index + 1] != '\n') continue;
            length--;
            index++;
        }

        // Allocate only the replacement text, not a growing pooled index array for
        // every CRLF match. Preserve v1's CRLF/CR-only rules, not Unicode line breaks.
        return string.Create(length, value, static (destination, source) =>
        {
            var written = 0;
            for (var index = 0; index < source.Length; index++)
            {
                var character = source[index];
                if (character == '\r')
                {
                    character = '\n';
                    if (index + 1 < source.Length && source[index + 1] == '\n') index++;
                }
                destination[written++] = character;
            }
        });
    }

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

    private static void WriteCanonicalValue(
        Utf8JsonWriter? writer, JsonElement element, CanonicalCharacterCounter? counter = null)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                WriteCanonicalObject(writer, element, counter);
                return;
            case JsonValueKind.Array:
                writer?.WriteStartArray();
                counter?.Add(2);
                var first = true;
                foreach (var item in element.EnumerateArray())
                {
                    if (!first) counter?.Add(1);
                    first = false;
                    WriteCanonicalValue(writer, item, counter);
                }
                writer?.WriteEndArray();
                return;
            case JsonValueKind.String:
                var text = NormalizeString(element.GetString()!);
                writer?.WriteStringValue(text);
                counter?.AddString(text);
                return;
            case JsonValueKind.Number:
                var rawNumber = element.GetRawText();
                if (writer is null)
                {
                    // Admission needs the exact length, not a second potentially large numeric token.
                    _ = CanonicalizeNumberCore(rawNumber, materialize: false, out var numberLength);
                    counter?.Add(numberLength);
                }
                else
                {
                    var number = CanonicalizeNumber(rawNumber);
                    writer.WriteRawValue(number, skipInputValidation: false);
                    counter?.Add(number.Length);
                }
                return;
            case JsonValueKind.True:
                writer?.WriteBooleanValue(true);
                counter?.Add(4);
                return;
            case JsonValueKind.False:
                writer?.WriteBooleanValue(false);
                counter?.Add(5);
                return;
            case JsonValueKind.Null:
                writer?.WriteNullValue();
                counter?.Add(4);
                return;
            default:
                throw new JsonException($"Unsupported JSON token kind {element.ValueKind}.");
        }
    }

    private static void WriteCanonicalObject(
        Utf8JsonWriter? writer, JsonElement element, CanonicalCharacterCounter? counter)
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

        writer?.WriteStartObject();
        counter?.Add(2);
        var first = true;
        foreach (var property in properties)
        {
            if (!first) counter?.Add(1);
            first = false;
            writer?.WritePropertyName(property.Name);
            counter?.AddString(property.Name);
            counter?.Add(1);
            WriteCanonicalValue(writer, property.Value, counter);
        }
        writer?.WriteEndObject();
    }

    private sealed class CanonicalCharacterCounter
    {
        public long Count { get; private set; }

        public void Add(int characters) => Count = checked(Count + characters);

        public void AddString(string value)
        {
            Add(2); // JSON quotes; count escaped UTF16 characters, not UTF8 bytes.
            Span<char> scratch = stackalloc char[1024];
            var remaining = value.AsSpan();
            try
            {
                while (!remaining.IsEmpty)
                {
                    // Match Utf8JsonWriter's supplied-encoder char escaping path.
                    var status = Encoder.Encode(remaining, scratch, out var consumed, out var written,
                        isFinalBlock: true);
                    Add(written);
                    remaining = remaining[consumed..];
                    if (status == OperationStatus.Done && remaining.IsEmpty) break;
                    if (status != OperationStatus.DestinationTooSmall || consumed == 0)
                        throw new JsonException("Canonical string encoding did not make progress.");
                }
            }
            finally
            {
                scratch.Clear();
            }
        }
    }

    private static string CanonicalizeNumber(string raw) =>
        CanonicalizeNumberCore(raw, materialize: true, out _)!;

    private static string? CanonicalizeNumberCore(string raw, bool materialize, out int characterCount)
    {
        // Share all normalization decisions between counting and emission; only final text is optional.
        // Only validated JsonElement number tokens reach this method. JSON integer tokens
        // have no leading plus/zeros, and v1 deliberately keeps them in plain notation.
        if (!raw.ContainsAny('.', 'e', 'E'))
        {
            var integer = raw == "-0" ? "0" : raw;
            characterCount = integer.Length;
            return materialize ? integer : null;
        }

        var negative = raw[0] == '-';
        var unsigned = negative ? raw.AsSpan(1) : raw.AsSpan();
        var exponentIndex = unsigned.IndexOfAny('e', 'E');
        var significand = exponentIndex < 0 ? unsigned : unsigned[..exponentIndex];
        var decimalPoint = significand.IndexOf('.');
        var fractionLength = decimalPoint < 0 ? 0 : significand.Length - decimalPoint - 1;
        var integerDigits = decimalPoint < 0 ? significand : significand[..decimalPoint];
        var fractionalDigits = decimalPoint < 0 ? ReadOnlySpan<char>.Empty : significand[(decimalPoint + 1)..];
        // Trim across the decimal point without allocating significand-sized strings for counting.
        integerDigits = integerDigits.TrimStart('0');
        if (integerDigits.IsEmpty) fractionalDigits = fractionalDigits.TrimStart('0');
        var untrimmedDigitCount = integerDigits.Length + fractionalDigits.Length;
        // A zero significand is zero even with an arbitrarily long, valid exponent.
        if (untrimmedDigitCount == 0)
        {
            characterCount = 1;
            return materialize ? "0" : null;
        }

        fractionalDigits = fractionalDigits.TrimEnd('0');
        if (fractionalDigits.IsEmpty) integerDigits = integerDigits.TrimEnd('0');
        var digitCount = integerDigits.Length + fractionalDigits.Length;
        var trailingZeroCount = untrimmedDigitCount - digitCount;
        var digits = materialize ? string.Concat(integerDigits, fractionalDigits) : null;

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
            var adjustment = -(long)fractionLength + trailingZeroCount + digitCount - 1;
            if (negativeExponent) adjustment = -adjustment;
            var exponentLength = AdjustedExponentLength(raw.AsSpan(exponentStart), adjustment);
            characterCount = checked((negative ? 1 : 0) + digitCount + (digitCount > 1 ? 1 : 0)
                + 1 + (negativeExponent ? 1 : 0) + exponentLength);
            return materialize
                ? FormatLargeExponent(raw, exponentStart, digits!, negative, negativeExponent, adjustment, characterCount)
                : null;
        }

        // Up to 18 magnitude digits plus token-length corrections fit safely in Int64.
        var explicitExponent = exponentMagnitude.IsEmpty
            ? 0L
            : long.Parse(exponentMagnitude, NumberStyles.None, CultureInfo.InvariantCulture);
        if (negativeExponent) explicitExponent = -explicitExponent;
        var exponent = explicitExponent - fractionLength + trailingZeroCount;
        var decimalPosition = exponent + digitCount;
        var sign = negative ? "-" : string.Empty;

        if (exponent >= 0 && decimalPosition <= 21)
        {
            characterCount = checked(sign.Length + digitCount + (int)exponent);
            return materialize ? string.Concat(sign, digits, new string('0', checked((int)exponent))) : null;
        }

        if (exponent < 0 && decimalPosition > 0)
        {
            characterCount = checked(sign.Length + digitCount + 1);
            if (!materialize) return null;
            var split = checked((int)decimalPosition);
            return string.Concat(sign, digits.AsSpan(0, split), ".", digits.AsSpan(split));
        }

        if (decimalPosition <= 0 && decimalPosition >= -5)
        {
            characterCount = checked(sign.Length + 2 + (int)-decimalPosition + digitCount);
            return materialize ? string.Concat(sign, "0.", new string('0', checked((int)-decimalPosition)), digits) : null;
        }

        var scientificExponent = decimalPosition - 1;
        var exponentText = scientificExponent.ToString(CultureInfo.InvariantCulture);
        characterCount = checked(sign.Length + digitCount + (digitCount > 1 ? 1 : 0) + 1 + exponentText.Length);
        if (!materialize) return null;
        var mantissa = digitCount == 1
            ? digits
            : string.Concat(digits.AsSpan(0, 1), ".", digits.AsSpan(1));
        return string.Concat(
            sign,
            mantissa,
            "e",
            exponentText);
    }

    private static string FormatLargeExponent(
        string raw, int exponentStart, string digits, bool negative, bool negativeExponent, long adjustment, int length)
    {
        // Allocate the final token once; the shared count determines its exact length.
        // The exponent itself has no proportional scratch.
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

public enum CanonicalPathComparison
{
    Ordinal = 0,
    OrdinalIgnoreCase = 1
}




