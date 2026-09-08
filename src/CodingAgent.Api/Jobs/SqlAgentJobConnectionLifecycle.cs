using System.Data.Common;

namespace CodingAgent.Api.Jobs;

// Only failed-open cleanup is owned here; successful connections remain caller-owned.
internal static class SqlAgentJobConnectionLifecycle
{
    internal static async Task OpenAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        try
        {
            await connection.OpenAsync(cancellationToken);
        }
        catch
        {
            try
            {
                await connection.DisposeAsync();
            }
            catch (Exception)
            {
                // Preserve the primary open/cancellation failure, not a secondary cleanup fault.
                // Cleanup is still awaited exactly once; no early release or retry is introduced.
            }
            throw;
        }
    }
}
