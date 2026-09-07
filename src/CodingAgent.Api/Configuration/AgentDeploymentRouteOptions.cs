using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Execution;

namespace CodingAgent.Api.Configuration;

public sealed class AgentDeploymentRouteOptions
{
    public const string SectionName = "AgentDeploymentRoute";

    public string EvidencePath { get; set; } = string.Empty;
    public string EvidenceSha256 { get; set; } = string.Empty;
    public string SignaturePath { get; set; } = string.Empty;
    public string TrustBundlePath { get; set; } = string.Empty;
    public string TrustBundleSha256 { get; set; } = string.Empty;
    public string TargetImageDigest { get; set; } = string.Empty;
    public long MinimumAttestationSequence { get; set; }
    public long MinimumTrustBundleSequence { get; set; }
    public string ReplayManifestPath { get; set; } = string.Empty;
    public string ReplayManifestSha256 { get; set; } = string.Empty;

    /// <summary>
    /// Explicit identity used only by the non-durable File/Combined development topology. It is
    /// never accepted when SQL routing or Production requires a signed target attestation.
    /// </summary>
    public string DevelopmentRouteSha256 { get; set; } = string.Empty;

    internal bool HasAnySignedAttestationSetting() =>
        !string.IsNullOrWhiteSpace(EvidencePath) ||
        !string.IsNullOrWhiteSpace(EvidenceSha256) ||
        !string.IsNullOrWhiteSpace(SignaturePath) ||
        !string.IsNullOrWhiteSpace(TrustBundlePath) ||
        !string.IsNullOrWhiteSpace(TrustBundleSha256) ||
        !string.IsNullOrWhiteSpace(TargetImageDigest) ||
        MinimumAttestationSequence != 0 ||
        MinimumTrustBundleSequence != 0 ||
        !string.IsNullOrWhiteSpace(ReplayManifestPath) ||
        !string.IsNullOrWhiteSpace(ReplayManifestSha256);

    internal bool HasCompleteSignedAttestationSettings() =>
        !string.IsNullOrWhiteSpace(EvidencePath) &&
        CommandCaptureContract.IsLowerSha256(EvidenceSha256) &&
        !string.IsNullOrWhiteSpace(SignaturePath) &&
        !string.IsNullOrWhiteSpace(TrustBundlePath) &&
        CommandCaptureContract.IsLowerSha256(TrustBundleSha256) &&
        CommandTargetEnvironmentAttestationSignatureProtocol.IsCanonicalTargetImageDigest(
            TargetImageDigest) &&
        MinimumAttestationSequence > 0 &&
        MinimumTrustBundleSequence > 0 &&
        !string.IsNullOrWhiteSpace(ReplayManifestPath) &&
        CommandCaptureContract.IsLowerSha256(ReplayManifestSha256);
}
