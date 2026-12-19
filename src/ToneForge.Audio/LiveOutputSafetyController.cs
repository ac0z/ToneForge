using System.Threading;

namespace ToneForge.Audio;

public enum LiveOutputSafetyState
{
    Disabled,
    DeviceDiscovered,
    RoutingUnverified,
    RoutingVerified,
    BenchmarkReady,
    UserArmed,
    LiveActive,
    SafeMuted,
    Faulted
}

public enum LiveOutputTargetKind { VirtualMemory, PhysicalEndpoint }

public sealed record LiveOutputRoute(string CaptureEndpointId, string OutputId,
    LiveOutputTargetKind TargetKind, int SampleRate, int Channels, int BlockFrames);

public sealed record VirtualRouteVerification(bool CaptureFormatVerified,
    bool ChannelMapVerified, bool FeedbackExcluded, bool DoubleMonitoringExcluded);

public sealed record VirtualBenchmarkEvidence(TimeSpan SimulatedDuration, long BlocksProcessed,
    long DeadlineMisses, long QueueOverruns, long NonFiniteOutputs, bool MuteVerified);

public sealed record LiveOutputSafetyTransition(DateTimeOffset AtUtc,
    LiveOutputSafetyState From, LiveOutputSafetyState To, string Reason);

/// <summary>
/// Control-plane state machine for a virtual output session. It does not open an audio endpoint.
/// A callback may only set the atomic mute latch; transitions and logging run off the audio thread.
/// Physical endpoints can be discovered for display, but cannot be verified, armed, or activated here.
/// </summary>
public sealed class LiveOutputSafetyController
{
    private readonly object _gate = new();
    private readonly List<LiveOutputSafetyTransition> _transitions = [];
    private int _state = (int)LiveOutputSafetyState.Disabled;
    // 0 = active, 1 = initially muted, 2 = emergency-muted until an explicit reset.
    private int _muteLatch = 1;
    // Invalidates an old output gate after any reset/discovery, even when endpoint IDs repeat.
    private long _sessionGeneration;
    private LiveOutputRoute? _route;
    // A Phase 6F simulated render owner may bind exactly one checked pump.
    // Physical routing remains prohibited. The fast callback mute below stays nonblocking.
    private WasapiRenderPump? _renderPump;
    private long _renderPumpGeneration;

    public LiveOutputSafetyState State => (LiveOutputSafetyState)Volatile.Read(ref _state);
    public bool MuteRequested => Volatile.Read(ref _muteLatch) != 0;
    public bool MayEmitVirtualAudio => State == LiveOutputSafetyState.LiveActive &&
        !MuteRequested && _route?.TargetKind == LiveOutputTargetKind.VirtualMemory;
    public bool MayEmitPhysicalAudio => false;
    public long SessionGeneration => Volatile.Read(ref _sessionGeneration);
    public LiveOutputRoute? Route { get { lock (_gate) return _route; } }
    public IReadOnlyList<LiveOutputSafetyTransition> Transitions
    {
        get { lock (_gate) return _transitions.ToArray(); }
    }

    public void Discover(LiveOutputRoute route)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (string.IsNullOrWhiteSpace(route.CaptureEndpointId) ||
            string.IsNullOrWhiteSpace(route.OutputId) ||
            route.SampleRate is < 8000 or > 192000 || route.Channels is < 1 or > 8 ||
            route.BlockFrames is < 1 or > 19200 ||
            route.BlockFrames > route.SampleRate)
            throw new ArgumentException("Invalid route or audio format.", nameof(route));
        lock (_gate)
        {
            Require(LiveOutputSafetyState.Disabled);
            _route = route;
            Interlocked.Increment(ref _sessionGeneration);
            Volatile.Write(ref _muteLatch, 1);
            Move(LiveOutputSafetyState.DeviceDiscovered, "Endpoint identity and format discovered; output remains muted.");
        }
    }

    public void MarkRoutingUnverified(string reason)
    {
        lock (_gate)
        {
            Require(LiveOutputSafetyState.DeviceDiscovered);
            Move(LiveOutputSafetyState.RoutingUnverified, Nonempty(reason));
        }
    }

    public void VerifyVirtualRoute(VirtualRouteVerification checks)
    {
        ArgumentNullException.ThrowIfNull(checks);
        lock (_gate)
        {
            Require(LiveOutputSafetyState.DeviceDiscovered, LiveOutputSafetyState.RoutingUnverified);
            if (_route?.TargetKind != LiveOutputTargetKind.VirtualMemory)
                throw new InvalidOperationException("Physical render routing is not implemented or authorized.");
            if (!checks.CaptureFormatVerified || !checks.ChannelMapVerified ||
                !checks.FeedbackExcluded || !checks.DoubleMonitoringExcluded)
            {
                if (State == LiveOutputSafetyState.DeviceDiscovered)
                    Move(LiveOutputSafetyState.RoutingUnverified, "Virtual route check incomplete.");
                return;
            }
            Move(LiveOutputSafetyState.RoutingVerified, "Memory-only sink and route checks verified.");
        }
    }

    public void RecordVirtualBenchmark(VirtualBenchmarkEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        lock (_gate)
        {
            Require(LiveOutputSafetyState.RoutingVerified);
            long minimumBlocks = checked((long)Math.Ceiling(
                TimeSpan.FromMinutes(5).TotalSeconds * _route!.SampleRate / _route.BlockFrames));
            if (evidence.SimulatedDuration < TimeSpan.FromMinutes(5) ||
                evidence.BlocksProcessed < minimumBlocks || evidence.DeadlineMisses != 0 ||
                evidence.QueueOverruns != 0 || evidence.NonFiniteOutputs != 0 ||
                !evidence.MuteVerified)
                throw new InvalidOperationException("Virtual benchmark safety gate did not pass.");
            Move(LiveOutputSafetyState.BenchmarkReady, "Five-minute virtual benchmark gate passed.");
        }
    }

    public void ArmVirtualSession(bool explicitSessionAction)
    {
        lock (_gate)
        {
            Require(LiveOutputSafetyState.BenchmarkReady);
            if (!explicitSessionAction || _route?.TargetKind != LiveOutputTargetKind.VirtualMemory)
                throw new InvalidOperationException("An explicit virtual session action is required.");
            Move(LiveOutputSafetyState.UserArmed, "Explicit memory-only session action; physical output is prohibited.");
        }
    }

    public void ActivateVirtualSession()
    {
        lock (_gate)
        {
            Require(LiveOutputSafetyState.UserArmed);
            if (_route?.TargetKind != LiveOutputTargetKind.VirtualMemory)
                throw new InvalidOperationException("Physical output is prohibited.");
            if (Interlocked.CompareExchange(ref _muteLatch, 0, 1) != 1)
                throw new InvalidOperationException("Emergency mute is latched; reset is required.");
            Move(LiveOutputSafetyState.LiveActive, "Virtual memory sink active; no render endpoint opened.");
        }
    }

    /// <summary>Safe for an audio worker: an atomic latch only, with no allocation or lock.</summary>
    public void RequestEmergencyMute() => Interlocked.Exchange(ref _muteLatch, 2);

    /// <summary>
    /// Simulated render integration only. The exact selected virtual output ID and
    /// format must match a running pump. Binding never arms a physical endpoint.
    /// </summary>
    internal void BindRenderPump(WasapiRenderPump pump,
        LiveOutputRoute route, long expectedGeneration)
    {
        ArgumentNullException.ThrowIfNull(pump);
        ArgumentNullException.ThrowIfNull(route);
        lock (_gate)
        {
            Require(LiveOutputSafetyState.LiveActive);
            if (_route != route || route.TargetKind != LiveOutputTargetKind.VirtualMemory ||
                expectedGeneration == 0 || expectedGeneration != SessionGeneration ||
                MuteRequested || pump.State != RenderPumpState.Running ||
                pump.SubmissionFence.IsRevoked || _renderPump is not null ||
                !string.Equals(pump.EndpointId, route.OutputId, StringComparison.OrdinalIgnoreCase) ||
                pump.SampleRate != route.SampleRate || pump.Channels != route.Channels ||
                pump.BlockFrames != route.BlockFrames)
                throw new InvalidOperationException("A running pump for the exact current virtual route and session is required.");
            _renderPump = pump;
            _renderPumpGeneration = expectedGeneration;
        }
    }

    /// <summary>
    /// Control-thread stop barrier for an attached virtual render pump. The atomic
    /// latch is set first; pump mute waits for any in-flight buffer handoff, without
    /// holding the controller lock. A true return means that the attached fence is
    /// quiescent when this method returns, not that Windows/device audio is silent.
    /// The older RequestEmergencyMute remains a nonblocking callback signal and
    /// does not itself make the handoff guarantee.
    /// </summary>
    public bool RequestEmergencyMuteAndDrainRender(string reason)
    {
        string checkedReason = Nonempty(reason);
        RequestEmergencyMute();
        WasapiRenderPump? pump;
        lock (_gate)
            pump = _renderPumpGeneration == SessionGeneration ? _renderPump : null;
        pump?.EmergencyMute();
        ReconcileEmergencyMute(checkedReason);
        return pump is not null;
    }

    /// <summary>Called by the control thread after a mute request; records the transition.</summary>
    public void ReconcileEmergencyMute(string reason)
    {
        lock (_gate)
        {
            Interlocked.Exchange(ref _muteLatch, 2);
            if (State is not LiveOutputSafetyState.Disabled and not LiveOutputSafetyState.SafeMuted
                and not LiveOutputSafetyState.Faulted)
                Move(LiveOutputSafetyState.SafeMuted, Nonempty(reason));
        }
    }

    public void ReportDeviceLoss(string reason) =>
        RequestEmergencyMuteAndDrainRender($"Device lost: {Nonempty(reason)}");

    public void ReportFault(string reason)
    {
        RequestEmergencyMuteAndDrainRender(reason);
        lock (_gate)
        {
            if (State != LiveOutputSafetyState.Faulted)
                Move(LiveOutputSafetyState.Faulted, Nonempty(reason));
        }
    }

    public void ResetToDisabled(string reason)
    {
        WasapiRenderPump? oldPump;
        lock (_gate)
        {
            Volatile.Write(ref _muteLatch, 2);
            oldPump = _renderPump;
            _renderPump = null;
            _renderPumpGeneration = 0;
            Interlocked.Increment(ref _sessionGeneration);
            _route = null;
            if (State != LiveOutputSafetyState.Disabled)
                Move(LiveOutputSafetyState.Disabled, Nonempty(reason));
            Volatile.Write(ref _muteLatch, 1);
        }
        // The old gate is invalidated by epoch before we wait for a prior handoff.
        // EmergencyMute changes pump state and does not call WASAPI COM on this thread.
        oldPump?.EmergencyMute();
    }

    private void Require(params LiveOutputSafetyState[] expected)
    {
        if (!expected.Contains(State))
            throw new InvalidOperationException($"Invalid safety transition from {State}.");
    }

    private void Move(LiveOutputSafetyState next, string reason)
    {
        var previous = State;
        _transitions.Add(new LiveOutputSafetyTransition(DateTimeOffset.UtcNow, previous, next, reason));
        Volatile.Write(ref _state, (int)next);
    }

    private static string Nonempty(string reason) =>
        !string.IsNullOrWhiteSpace(reason) ? reason : throw new ArgumentException("A safety reason is required.", nameof(reason));
}
