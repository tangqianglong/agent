using CodingAgent.DeveloperSessionCleanupPreflight;

return await DeveloperSessionCleanupRollbackPreflightCommand.RunAsync(
    args,
    Console.Out,
    Console.Error,
    CancellationToken.None);
