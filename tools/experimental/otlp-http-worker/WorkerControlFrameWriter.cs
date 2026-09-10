using System.Security.Cryptography;

// Experimental bridge component; not linked into the production Agent assembly.
internal static class WorkerControlFrameWriter
{
    internal static async Task WriteAsync(
        Func<byte[]> serialize,
        Func<Stream> openStream,
        SemaphoreSlim gate,
        CancellationToken lifetime,
        Action breakWorker,
        int maximumFrameBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serialize);
        ArgumentNullException.ThrowIfNull(openStream);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(breakWorker);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumFrameBytes);

        using var linkedWrite = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime);
        // Queued/canceled senders must not create additional serialized secrets.
        // The finally starts only after acquiring a permit, and owns that permit.
        await gate.WaitAsync(linkedWrite.Token).ConfigureAwait(false);
        byte[]? bytes = null;
        var ioStarted = false;
        try
        {
            linkedWrite.Token.ThrowIfCancellationRequested();
            bytes = serialize() ?? throw new InvalidOperationException("No IPC frame buffer.");
            if (bytes.Length > maximumFrameBytes)
            {
                throw new HttpRequestException("IPC frame limit.");
            }

            linkedWrite.Token.ThrowIfCancellationRequested();
            var stream = openStream() ?? throw new InvalidOperationException("No IPC stream.");
            linkedWrite.Token.ThrowIfCancellationRequested();
            ioStarted = true;
            await stream.WriteAsync(bytes, linkedWrite.Token).ConfigureAwait(false);
            await stream.WriteAsync(new byte[] { 10 }, linkedWrite.Token).ConfigureAwait(false);
            await stream.FlushAsync(linkedWrite.Token).ConfigureAwait(false);
        }
        catch (Exception) when (ioStarted)
        {
            // Any I/O failure may leave an accepted partial frame. Never reuse it.
            // Failure before I/O, including canceled admission, leaves it untouched.
            breakWorker();
            throw;
        }
        finally
        {
            // This covers every returned buffer, including oversize frames and a
            // cancellation requested during serialization. It does not claim to
            // erase source strings or temporary buffers inside JsonSerializer.
            if (bytes is not null)
            {
                CryptographicOperations.ZeroMemory(bytes);
            }

            gate.Release();
        }
    }
}
