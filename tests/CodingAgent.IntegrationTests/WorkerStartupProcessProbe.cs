using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

namespace CodingAgent.IntegrationTests;

// Explicit local qualification command; not an automatic test-runtime dependency.
internal static class WorkerStartupProcessProbe
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 5 || args[0] != "--worker-startup-process-probe" ||
            args[4] is not ("stall-write" or "stall-ready" or "ready" or "retained-write")) return 64;
        var node = Path.GetFullPath(args[1]);
        var script = Path.GetFullPath(args[2]);
        var root = Path.GetFullPath(args[3]);
        if (!File.Exists(node) || !File.Exists(script) || !Directory.Exists(root)) return 64;
        var scenario = args[4];
        var scratch = Path.Combine(root, $"startup-{scenario}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(scratch);
        var clock = Stopwatch.StartNew();
        var startedUtc = DateTime.UtcNow;
        NodeHttpHandler? handler = null;
        Process? child = null;
        Task<NodeHttpHandler>? creation = null;
        TaskCompletionSource? retained = null;
        var completedWithinBudget = false;
        var disposalRetainedCustody = false;
        var exceptionType = "none";
        var observationFailure = "none";
        try
        {
            // Large enough to fill an unconsumed OS pipe, below the unchanged2MiB limit.
            // These strings are synthetic, never certificates or actual credentials.
            creation = NodeHttpHandler.CreateAsync(node, script, scratch, new Uri("https://localhost/"),
                "TLSv1.2", new string('x', 1024 * 1024), "synthetic-cert", "synthetic-key");
            var markerPath = Path.Combine(scratch, "child.json");
            JsonDocument? marker = null;
            for (var attempt = 0; attempt < 200 && marker is null; attempt++)
            {
                try { if (File.Exists(markerPath)) marker = JsonDocument.Parse(await File.ReadAllTextAsync(markerPath)); }
                catch (JsonException) { }
                if (marker is null) await Task.Delay(10);
            }
            using (marker)
            {
                if (marker is null || marker.RootElement.GetProperty("ppid").GetInt32() != Environment.ProcessId)
                    throw new InvalidOperationException("Owned child marker missing.");
                var observed = Process.GetProcessById(marker.RootElement.GetProperty("pid").GetInt32());
                try
                {
                    if (observed.StartTime.ToUniversalTime() < startedUtc.AddSeconds(-1) ||
                        !string.Equals(observed.MainModule!.FileName, node, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                        throw new InvalidOperationException("Owned child identity mismatch.");
                    // Only a verified owned process may reach the cleanup Kill path.
                    child = observed;
                }
                catch { observed.Dispose(); throw; }
            }
            var remaining = TimeSpan.FromMilliseconds(7500) - clock.Elapsed;
            if (remaining <= TimeSpan.Zero) remaining = TimeSpan.FromMilliseconds(1);
            completedWithinBudget = await Task.WhenAny(creation, Task.Delay(remaining)) == creation;
            if (!completedWithinBudget && !child.HasExited) child.Kill();
            try { handler = await creation.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception error) { exceptionType = error.GetType().Name; }
            if (scenario == "retained-write" && handler is not null)
            {
                retained = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var field = typeof(NodeHttpHandler).GetField("_startupWrite", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("Startup custody field missing.");
                field.SetValue(handler, retained.Task);
                var disposal = Task.Run(() => handler.Dispose());
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
                await Task.Delay(150);
                disposalRetainedCustody = !disposal.IsCompleted && !handler.ResourcesDisposed && NodeHttpHandler.LiveResources == 1;
                retained.TrySetResult();
                await disposal.WaitAsync(TimeSpan.FromSeconds(2));
            }
        }
        catch (Exception error) { observationFailure = error.GetType().Name; }
        finally
        {
            retained?.TrySetResult();
            if (child is not null && !child.HasExited) child.Kill();
            if (creation is not null && !creation.IsCompleted)
            {
                try { handler = await creation.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (Exception error) { exceptionType = error.GetType().Name; }
            }
            if (handler is not null)
            {
                try { handler.Dispose(); }
                catch (Exception error) { observationFailure = error.GetType().Name; }
            }
        }
        var exited = child?.HasExited == true;
        var resources = NodeHttpHandler.LiveResources;
        var success = observationFailure == "none" && completedWithinBudget && exited && resources == 0 &&
            (scenario is "ready" or "retained-write" ? handler is not null && exceptionType == "none" : handler is null && exceptionType == nameof(TimeoutException)) &&
            (scenario != "retained-write" || disposalRetainedCustody);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            scenario,
            success,
            completedWithinBudget,
            exceptionType,
            observationFailure,
            elapsedMilliseconds = clock.ElapsedMilliseconds,
            childExited = exited,
            liveResources = resources,
            disposalRetainedCustody,
            resourcesDisposed = handler?.ResourcesDisposed,
            workerPid = child?.Id,
        }));
        child?.Dispose();
        return success ? 0 : 1;
    }
}
