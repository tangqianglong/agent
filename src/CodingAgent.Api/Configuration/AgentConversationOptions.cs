using CodingAgent.Api.Conversations;

namespace CodingAgent.Api.Configuration;

public sealed class AgentConversationOptions
{
    public const string SectionName = "AgentConversations";
    public const int MaximumConfiguredContentUtf8Bytes = 8_000_000;
    public const int MaximumConfiguredPayloadUtf8Bytes = 32_000_000;
    public const int MaximumConfiguredReadBatchPayloadUtf8Bytes = 64_000_000;
    public const long MaximumConfiguredInFlightPayloadMemoryBytes = 512_000_000;
    public const int PayloadMemoryReservationMultiplier = 6;
    public const int DefaultMaxPayloadQueueWaitMilliseconds = 30_000;
    public const int MaximumConfiguredPayloadQueueWaitMilliseconds = 120_000;
    public const int DefaultMaxQueuedPayloadOperations = 64;
    public const int MaximumConfiguredQueuedPayloadOperations = 1_024;

    public string Provider { get; set; } = "File";
    public string? StoragePath { get; set; }
    public int MaxContentUtf8Bytes { get; set; } = 2_000_000;
    public int MaxPayloadUtf8Bytes { get; set; } = 8_000_000;
    public int MaxReadBatchPayloadUtf8Bytes { get; set; } = 32_000_000;
    public long MaxInFlightPayloadMemoryBytes { get; set; } = 256_000_000;
    public int MaxQueuedPayloadOperations { get; set; } = DefaultMaxQueuedPayloadOperations;
    public int MaxPayloadQueueWaitMilliseconds { get; set; } = DefaultMaxPayloadQueueWaitMilliseconds;

    public long WritePayloadMemoryReservationBytes => checked(
        (long)MaxPayloadUtf8Bytes * PayloadMemoryReservationMultiplier);

    public long ReadPayloadMemoryReservationBytes => checked(
        (long)MaxReadBatchPayloadUtf8Bytes * PayloadMemoryReservationMultiplier);

    public void ValidatePayloadLimits()
    {
        if (MaxPayloadQueueWaitMilliseconds is < 1 or > MaximumConfiguredPayloadQueueWaitMilliseconds)
            throw new InvalidOperationException(
                $"{SectionName}:{nameof(MaxPayloadQueueWaitMilliseconds)} must be between 1 and " +
                $"{MaximumConfiguredPayloadQueueWaitMilliseconds} milliseconds.");
        if (MaxQueuedPayloadOperations is < 0 or > MaximumConfiguredQueuedPayloadOperations)
            throw new InvalidOperationException(
                $"{SectionName}:{nameof(MaxQueuedPayloadOperations)} must be between 0 and " +
                $"{MaximumConfiguredQueuedPayloadOperations} operations.");
        ValidateRange(
            MaxContentUtf8Bytes,
            1,
            MaximumConfiguredContentUtf8Bytes,
            nameof(MaxContentUtf8Bytes));
        ValidateRange(
            MaxPayloadUtf8Bytes,
            SqlConversationPayloadCodec.MinimumRequiredPayloadUtf8Bytes,
            MaximumConfiguredPayloadUtf8Bytes,
            nameof(MaxPayloadUtf8Bytes));
        ValidateRange(
            MaxReadBatchPayloadUtf8Bytes,
            SqlConversationPayloadCodec.MinimumRequiredPayloadUtf8Bytes,
            MaximumConfiguredReadBatchPayloadUtf8Bytes,
            nameof(MaxReadBatchPayloadUtf8Bytes));
        ValidateRange(
            MaxInFlightPayloadMemoryBytes,
            SqlConversationPayloadCodec.MinimumRequiredPayloadUtf8Bytes *
                (long)PayloadMemoryReservationMultiplier,
            MaximumConfiguredInFlightPayloadMemoryBytes,
            nameof(MaxInFlightPayloadMemoryBytes));

        if (MaxContentUtf8Bytes > MaxPayloadUtf8Bytes)
            throw new InvalidOperationException(
                $"{SectionName}:{nameof(MaxContentUtf8Bytes)} must not exceed " +
                $"{SectionName}:{nameof(MaxPayloadUtf8Bytes)}.");
        if (MaxPayloadUtf8Bytes > MaxReadBatchPayloadUtf8Bytes)
            throw new InvalidOperationException(
                $"{SectionName}:{nameof(MaxPayloadUtf8Bytes)} must not exceed " +
                $"{SectionName}:{nameof(MaxReadBatchPayloadUtf8Bytes)}.");
        if (WritePayloadMemoryReservationBytes > MaxInFlightPayloadMemoryBytes)
            throw new InvalidOperationException(
                $"{SectionName}:{nameof(MaxInFlightPayloadMemoryBytes)} must be at least " +
                $"{WritePayloadMemoryReservationBytes} bytes for the configured write payload envelope.");
        if (ReadPayloadMemoryReservationBytes > MaxInFlightPayloadMemoryBytes)
            throw new InvalidOperationException(
                $"{SectionName}:{nameof(MaxInFlightPayloadMemoryBytes)} must be at least " +
                $"{ReadPayloadMemoryReservationBytes} bytes for the configured read-batch payload envelope.");
    }

    public static bool HasValidPayloadLimits(AgentConversationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        try
        {
            options.ValidatePayloadLimits();
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static void ValidateRange(int value, int minimum, int maximum, string propertyName)
    {
        if (value < minimum || value > maximum)
            throw new InvalidOperationException(
                $"{SectionName}:{propertyName} must be between {minimum} and {maximum} bytes.");
    }

    private static void ValidateRange(long value, long minimum, long maximum, string propertyName)
    {
        if (value < minimum || value > maximum)
            throw new InvalidOperationException(
                $"{SectionName}:{propertyName} must be between {minimum} and {maximum} bytes.");
    }
}
