namespace CodingAgent.Api.Configuration;

/// <summary>
/// Applies process-wide Kestrel parser switches before the host builder can initialize server options.
/// </summary>
internal static class AgentKestrelAppContextPolicy
{
    internal const string DisableHttp1LineFeedTerminatorsSwitchName =
        "Microsoft.AspNetCore.Server.Kestrel.DisableHttp1LineFeedTerminators";

    internal static void Apply()
    {
        AppContext.SetSwitch(DisableHttp1LineFeedTerminatorsSwitchName, isEnabled: true);
        EnsureApplied();
    }

    internal static void EnsureApplied()
    {
        if (!AppContext.TryGetSwitch(DisableHttp1LineFeedTerminatorsSwitchName, out var isEnabled) ||
            !isEnabled)
        {
            throw new InvalidOperationException(
                "The process-wide Kestrel strict HTTP/1 CRLF policy could not be applied.");
        }
    }
}
