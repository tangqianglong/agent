using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodingAgent.Api.Journal;
using CodingAgent.Application.ActionJournal;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

// Test-only child of the existing integration executable; all fixture create/drop code stays in the parent.
internal static class SqlServerDurableOperationProcessProbe
{
    internal const string Switch = "--sql-operation-process-probe";
    internal const string ConnectionVariable = "CODING_AGENT_SQL_OPERATION_PROBE_CONNECTION";
    internal const string DispatchIdentity = "process:build:process-recovery";
    internal const string Receipt = "{\"exitCode\":0,\"stdout\":\"recorded-test-receipt\"}";
    internal static string ReceiptHash => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Receipt)));

    internal sealed record Request(AgentJournalExecutionLease Lease, DurableOperationDefinition Definition);
    internal sealed record Checkpoint(
        string Marker, int ProcessId, Guid InstanceId, DurableOperationSnapshot Snapshot,
        bool DispatchGranted, bool DispatchOwnedByCurrentLease);

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 3 || args[0] != Switch || args[1] is not ("commit" or "recover") ||
            args[2] is not ("Dispatched" or "Observed" or "Verified"))
            return 64;

        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var token = deadline.Token;
            var builder = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable(ConnectionVariable));
            if (!Regex.IsMatch(builder.InitialCatalog, @"\ACodingAgentStoreTest_[0-9a-f]{32}\z",
                    RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                return 64;
            var line = await Console.In.ReadLineAsync(token);
            if (line is null || line.Length > 16_384) return 64;
            var request = JsonSerializer.Deserialize<Request>(line);
            if (request is null) return 64;
            var expected = Enum.Parse<DurableOperationStatus>(args[2]);
            var store = new SqlServerDurableOperationStore(builder.ConnectionString, TestWriterArtifactIdentity.Identity);
            var snapshot = await store.GetOrPrepareAsync(request.Lease, request.Definition, token);
            var authorization = await store.AuthorizeDispatchAsync(
                request.Lease, request.Definition.OperationId, DispatchIdentity, token);
            if (args[1] == "commit")
            {
                if (snapshot.Status != DurableOperationStatus.Prepared || !authorization.DispatchGranted)
                    return 65;
                snapshot = authorization.Snapshot;
                if (expected is DurableOperationStatus.Observed or DurableOperationStatus.Verified)
                    snapshot = await store.ObserveAsync(
                        request.Lease, request.Definition.OperationId, "command.result", Receipt, ReceiptHash, 1, token);
                if (expected == DurableOperationStatus.Verified)
                    snapshot = await store.VerifyAsync(request.Lease, request.Definition.OperationId, ReceiptHash, token);
            }
            else if (authorization.DispatchGranted || authorization.Snapshot != snapshot)
                return 65;
            if (snapshot.Status != expected) return 65;
            // This is a persisted test receipt, NOT a command invocation or successful real build.
            Console.WriteLine(JsonSerializer.Serialize(new Checkpoint(
                args[1] == "commit" ? "committed" : "recovered", Environment.ProcessId, Guid.NewGuid(),
                snapshot, authorization.DispatchGranted, authorization.DispatchOwnedByCurrentLease)));
            await Console.Out.FlushAsync(token);
            if (args[1] == "commit")
                await Task.Delay(Timeout.InfiniteTimeSpan, token); // Parent kills this process; no graceful handoff.
            return 0;
        }
        catch (Exception error)
        {
            // Never emit the connection string, request, SQL exception text or inherited environment.
            Console.Error.WriteLine("sql-operation-probe-failed:" + error.GetType().Name);
            return 65;
        }
    }
}
