using CodingAgent.LlmTokenLedgerAudit;

return await LlmTokenLedgerAuditCommand.RunAsync(
    args,
    Console.Out,
    Console.Error,
    CancellationToken.None);
