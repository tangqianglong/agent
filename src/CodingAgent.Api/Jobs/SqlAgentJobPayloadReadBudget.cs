using System.Text;
using System.Text.Json;

namespace CodingAgent.Api.Jobs;

// Owned by one sequential load, never shared between concurrent operations.
// Wire bytes only: not an object-graph, provider-buffer, CPU or total-RSS bound.
internal sealed class SqlAgentJobPayloadReadBudget
{
    private bool _failed;
    internal int RemainingUtf8Bytes { get; private set; }

    internal SqlAgentJobPayloadReadBudget(int maximumBytes)
    {
        if (maximumBytes <= 0 || maximumBytes > AgentJobOptions.MaximumConfiguredReadPayloadUtf8Bytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        RemainingUtf8Bytes = maximumBytes;
    }

    internal async ValueTask<string> ReadAsync(
        TextReader reader, int perValueMaximumBytes, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureAvailable();
            var payload = await SqlAgentJobPayloadCodec.ReadAsync(
                reader, Math.Min(perValueMaximumBytes, RemainingUtf8Bytes), cancellationToken);
            Admit(payload);
            return payload;
        }
        catch
        {
            // Never reuse a partially consumed/failed operation's admission state.
            _failed = true;
            throw;
        }
    }

    internal void Admit(string payload)
    {
        try
        {
            EnsureAvailable();
            // Validate strict UTF-16 before counting; replacement fallback is not admission.
            SqlAgentJobPayloadCodec.Validate(payload,
                Math.Min(RemainingUtf8Bytes, AgentJobOptions.MaximumConfiguredJobPayloadUtf8Bytes));
            RemainingUtf8Bytes -= Encoding.UTF8.GetByteCount(payload);
        }
        catch
        {
            _failed = true;
            throw;
        }
    }

    private void EnsureAvailable()
    {
        if (_failed || RemainingUtf8Bytes <= 0)
            throw new JsonException("SQL read payload budget is exhausted or failed.");
    }
}
