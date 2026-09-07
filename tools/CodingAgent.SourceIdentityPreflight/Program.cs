using CodingAgent.SourceIdentityPreflight;

return await SourceIdentityPreflightCommand.RunAsync(
    args,
    Console.Out,
    Console.Error,
    CancellationToken.None);
