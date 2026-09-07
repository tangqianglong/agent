using CodingAgent.CommitRetentionRecovery;

return await CommitRetentionRecoveryCommand.RunAsync(
    args,
    Console.Out,
    Console.Error,
    CancellationToken.None);
