using System.Buffers;
using System.Security.Cryptography;

namespace CodingAgent.Infrastructure.Projects;

/// <summary>Bounds physical-state reads using frozen candidate identities, not an unrelated global file limit.</summary>
internal static class BoundedFileObservation
{
    internal static long MaximumBytes(long frozenLength, bool bomAwareText)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frozenLength);
        // A decoded scalar needs at least one source byte and at most four bytes in any
        // supported UTF8/16/32 encoding, plus one optional BOM of at most four bytes.
        return bomAwareText ? checked(frozenLength * 4 + 4) : frozenLength;
    }

    internal static async Task<byte[]?> ReadAsync(string path, long maximumBytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await ReadStreamAsync(source, maximumBytes, cancellationToken);
    }

    // Null means oversized, NOT missing or empty. The caller owns the stream and must retain
    // its existing missing-file, path/fencing and conflict/integrity handling.
    internal static async Task<byte[]?> ReadStreamAsync(Stream source, long maximumBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead) throw new ArgumentException("Stream must be readable.", nameof(source));
        ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
        cancellationToken.ThrowIfCancellationRequested();
        if (source.CanSeek && source.Length > maximumBytes) return null;

        using var destination = new MemoryStream((int)Math.Min(maximumBytes, 64 * 1024));
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            long totalBytes = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = maximumBytes - totalBytes;
                var requested = remaining >= buffer.Length ? buffer.Length : checked((int)remaining + 1);
                var count = await source.ReadAsync(buffer.AsMemory(0, requested), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (count == 0) return destination.ToArray();
                if (count > remaining) return null;
                destination.Write(buffer, 0, count);
                totalBytes += count;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            ArrayPool<byte>.Shared.Return(buffer);
            if (destination.TryGetBuffer(out var segment))
                CryptographicOperations.ZeroMemory(segment.Array!);
        }
    }
}
