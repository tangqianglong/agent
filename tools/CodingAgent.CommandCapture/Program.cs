using CodingAgent.CommandCapture;

return await CommandCaptureCommand.RunAsync(
    args,
    Console.OpenStandardOutput(),
    Console.Error,
    CancellationToken.None);
