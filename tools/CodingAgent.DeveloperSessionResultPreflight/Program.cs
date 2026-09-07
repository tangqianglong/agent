using CodingAgent.DeveloperSessionResultPreflight;

return await DeveloperSessionResultPreflightCommand.RunAsync(
    args,
    Console.Out,
    Console.Error,
    CancellationToken.None);
