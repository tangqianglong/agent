using CodingAgent.Domain.Models;

namespace CodingAgent.Api.Contracts;

public sealed class ApproveAgentJobRequest
{
    public ApprovalIntegrationMode? IntegrationMode { get; set; }
}
