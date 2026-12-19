namespace ToneForge.Audio;

public enum AudioEndpointRelationship { Unknown, SamePhysicalDevice, SeparatePhysicalDevices }

public enum LiveOutputBlockReason
{
    OutputOff,
    MissingEndpoint,
    InvalidEndpointDirection,
    IdenticalEndpoint,
    UnknownPhysicalRelationship,
    RouteNotVerified,
    FeedbackNotExcluded,
    DoubleMonitoringNotExcluded,
    SafeLevelNotConfirmed,
    SessionApprovalMissing,
    FormatNotVerified,
    FormatMismatch
}

/// <summary>
/// In-memory preflight evidence only. Never persist SessionApproval or infer it from endpoint names.
/// Approval here is an advisory Boolean, not a route-scoped render capability.
/// There is deliberately no render stream implementation in this assembly.
/// </summary>
public sealed record LiveAudioRouteEvidence
{
    public bool OutputRequested { get; init; }
    public AudioEndpointRelationship EndpointRelationship { get; init; }
    public bool PhysicalRouteVerified { get; init; }
    public bool FeedbackPathExcluded { get; init; }
    public bool DoubleMonitoringExcluded { get; init; }
    public bool SafeOutputLevelConfirmed { get; init; }
    public bool ExplicitSessionApproval { get; init; }
}

public sealed record LiveAudioRouteAssessment(bool SafetyGatesPassed,
    IReadOnlyList<LiveOutputBlockReason> BlockReasons);

/// <summary>Pure policy guard for a future render implementation; evaluating a route never opens it.</summary>
public static class LiveAudioRoutePolicy
{
    public static LiveAudioRouteAssessment Assess(AudioEndpointInfo? captureEndpoint,
        AudioEndpointInfo? renderEndpoint, LiveAudioRouteEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var reasons = new List<LiveOutputBlockReason>();
        if (!evidence.OutputRequested) reasons.Add(LiveOutputBlockReason.OutputOff);
        if (captureEndpoint is null || renderEndpoint is null ||
            string.IsNullOrWhiteSpace(captureEndpoint.Id) || string.IsNullOrWhiteSpace(renderEndpoint.Id))
            reasons.Add(LiveOutputBlockReason.MissingEndpoint);
        else
        {
            if (!string.Equals(captureEndpoint.Direction, "Capture", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(renderEndpoint.Direction, "Render", StringComparison.OrdinalIgnoreCase))
                reasons.Add(LiveOutputBlockReason.InvalidEndpointDirection);
            if (string.Equals(captureEndpoint.Id, renderEndpoint.Id, StringComparison.OrdinalIgnoreCase))
                reasons.Add(LiveOutputBlockReason.IdenticalEndpoint);
            if (captureEndpoint.State != CoreAudioNative.DeviceStateActive ||
                renderEndpoint.State != CoreAudioNative.DeviceStateActive ||
                captureEndpoint.Error is not null || renderEndpoint.Error is not null)
                reasons.Add(LiveOutputBlockReason.MissingEndpoint);
            if (captureEndpoint.SampleRate <= 0 || renderEndpoint.SampleRate <= 0 ||
                captureEndpoint.Channels <= 0 || renderEndpoint.Channels <= 0 ||
                captureEndpoint.BitsPerSample <= 0 || renderEndpoint.BitsPerSample <= 0 ||
                string.IsNullOrWhiteSpace(captureEndpoint.FormatDescription) ||
                string.IsNullOrWhiteSpace(renderEndpoint.FormatDescription) ||
                string.Equals(captureEndpoint.FormatDescription, "Unknown", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(renderEndpoint.FormatDescription, "Unknown", StringComparison.OrdinalIgnoreCase))
                reasons.Add(LiveOutputBlockReason.FormatNotVerified);
            else if (captureEndpoint.SampleRate != renderEndpoint.SampleRate ||
                captureEndpoint.Channels != renderEndpoint.Channels ||
                captureEndpoint.BitsPerSample != renderEndpoint.BitsPerSample ||
                !string.Equals(captureEndpoint.FormatDescription, renderEndpoint.FormatDescription,
                    StringComparison.OrdinalIgnoreCase))
                reasons.Add(LiveOutputBlockReason.FormatMismatch);
        }
        if (evidence.EndpointRelationship == AudioEndpointRelationship.Unknown)
            reasons.Add(LiveOutputBlockReason.UnknownPhysicalRelationship);
        if (!evidence.PhysicalRouteVerified) reasons.Add(LiveOutputBlockReason.RouteNotVerified);
        if (!evidence.FeedbackPathExcluded) reasons.Add(LiveOutputBlockReason.FeedbackNotExcluded);
        if (!evidence.DoubleMonitoringExcluded) reasons.Add(LiveOutputBlockReason.DoubleMonitoringNotExcluded);
        if (!evidence.SafeOutputLevelConfirmed) reasons.Add(LiveOutputBlockReason.SafeLevelNotConfirmed);
        if (!evidence.ExplicitSessionApproval) reasons.Add(LiveOutputBlockReason.SessionApprovalMissing);
        return new LiveAudioRouteAssessment(reasons.Count == 0, reasons);
    }
}
