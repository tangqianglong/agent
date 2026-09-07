using CodingAgent.ReplayContractPreflight;

return await ReplayContractPreflightCommand.RunAsync(
    args,
    Console.Out,
    Console.Error,
    CancellationToken.None);
