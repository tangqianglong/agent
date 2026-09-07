using CodingAgent.LlmTokenReservationRecovery;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

return await LlmTokenReservationRecoveryCommand.RunAsync(
    args,
    Console.Out,
    Console.Error,
    cancellation.Token);
