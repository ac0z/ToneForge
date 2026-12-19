using System.Threading;

namespace ToneForge.Audio;

/// <summary>
/// Mandatory final sample gate immediately before a block reaches any renderer. Implementations
/// must leave the whole destination silent when returning false. No implementation in Phase 6E
/// grants access to a physical endpoint.
/// </summary>
public interface IAudioOutputSafetyGate
{
    bool MayTargetPhysicalEndpoint { get; }
    /// <summary>Atomic final permission check immediately before a render buffer is released.</summary>
    bool IsOutputPermitted { get; }
    bool Filter(ReadOnlySpan<float> source, Span<float> destination);
    void EmergencyMute();
    void NotifyDeviceDisconnected();
    void NotifyFault(string reason);
}

/// <summary>Default for every new full-duplex session: no sample can reach a renderer.</summary>
public sealed class DenyAllAudioOutputGate : IAudioOutputSafetyGate
{
    public static DenyAllAudioOutputGate Instance { get; } = new();
    private DenyAllAudioOutputGate() { }
    public bool MayTargetPhysicalEndpoint => false;
    public bool IsOutputPermitted => false;
    public bool Filter(ReadOnlySpan<float> source, Span<float> destination)
    {
        destination.Clear();
        return false;
    }
    public void EmergencyMute() { }
    public void NotifyDeviceDisconnected() { }
    public void NotifyFault(string reason) { }
}

/// <summary>
/// Route- and session-bound output filter for the memory sink only. The constructor accepts a
/// controller whose route was already discovered; samples flow only after its normal virtual
/// verification, benchmark and activation transitions. This gate performs no endpoint I/O.
/// The diagnostic sustained-clipping guard is a conservative level detector, not proof of feedback.
/// </summary>
public sealed class VirtualOutputSafetyGate : IAudioOutputSafetyGate
{
    public const float MaximumGain = 0.25f;
    public const float OutputCeiling = 0.25f;
    public const int RampMilliseconds = 20;

    private readonly LiveOutputSafetyController _controller;
    private readonly LiveOutputRoute _route;
    private readonly long _sessionGeneration;
    private readonly float _rampPerSample;
    private readonly int _sustainedHighSampleLimit;
    private float _gain;
    private int _sustainedHighSamples;
    // 0 none, 1 emergency, 2 device loss, 3 fault. Reconcile only off the audio thread.
    private int _pendingEvent;
    private string? _pendingFaultReason;

    public VirtualOutputSafetyGate(LiveOutputSafetyController controller, LiveOutputRoute route)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _route = route ?? throw new ArgumentNullException(nameof(route));
        if (route.TargetKind != LiveOutputTargetKind.VirtualMemory)
            throw new InvalidOperationException("Physical render is disabled in Phase 6E.");
        long before = controller.SessionGeneration;
        if (before == 0 || controller.Route != route ||
            controller.State is LiveOutputSafetyState.Disabled or LiveOutputSafetyState.Faulted ||
            before != controller.SessionGeneration)
            throw new InvalidOperationException("The output gate must bind an active discovered route and session.");
        _sessionGeneration = before;
        _rampPerSample = MaximumGain /
            (route.SampleRate * route.Channels * (RampMilliseconds / 1000f));
        _sustainedHighSampleLimit = Math.Max(1, route.SampleRate * route.Channels / 20);
    }

    public bool MayTargetPhysicalEndpoint => false;
    public bool IsOutputPermitted => MayEmit();
    public LiveOutputRoute Route => _route;
    public long SessionGeneration => _sessionGeneration;
    public float CurrentGain => _gain;

    public bool Filter(ReadOnlySpan<float> source, Span<float> destination)
    {
        bool overlaps = source.Overlaps(destination);
        destination.Clear();
        if (overlaps || source.Length != destination.Length ||
            source.Length != checked(_route.BlockFrames * _route.Channels))
        {
            Fault("Output block does not match the discovered route or overlaps its destination.");
            return false;
        }
        if (!MayEmit())
        {
            _gain = 0;
            return false;
        }
        for (int i = 0; i < source.Length; i++)
        {
            if (!MayEmit())
            {
                _gain = 0;
                destination.Clear();
                return false;
            }
            float sample = source[i];
            if (!float.IsFinite(sample))
            {
                Fault("Non-finite output sample.");
                destination.Clear();
                return false;
            }
            // The upstream virtual engine limits at 0.9; a sustained sequence at that
            // ceiling signals persistent clipping, but alone cannot identify feedback.
            if (Math.Abs(sample) >= 0.9f)
            {
                if (++_sustainedHighSamples >= _sustainedHighSampleLimit)
                {
                    Fault("Sustained clipped output level; feedback cannot be excluded.");
                    destination.Clear();
                    return false;
                }
            }
            else _sustainedHighSamples = 0;

            _gain = Math.Min(MaximumGain, _gain + _rampPerSample);
            destination[i] = Math.Clamp(sample * _gain, -OutputCeiling, OutputCeiling);
        }
        if (!MayEmit())
        {
            _gain = 0;
            destination.Clear();
            return false;
        }
        return true;
    }

    /// <summary>Audio-worker safe: only atomic writes, no logging, locking or output API.</summary>
    public void EmergencyMute()
    {
        _controller.RequestEmergencyMute();
        Interlocked.CompareExchange(ref _pendingEvent, 1, 0);
    }

    /// <summary>Audio-worker safe. A new session and gate are needed after loss.</summary>
    public void NotifyDeviceDisconnected()
    {
        _controller.RequestEmergencyMute();
        int pending;
        do
        {
            pending = Volatile.Read(ref _pendingEvent);
            if (pending == 3) return;
        }
        while (Interlocked.CompareExchange(ref _pendingEvent, 2, pending) != pending);
    }

    /// <summary>Audio-worker safe if the caller supplies an existing reason string.</summary>
    public void NotifyFault(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) reason = "Unspecified audio fault.";
        Volatile.Write(ref _pendingFaultReason, reason);
        Fault(reason);
    }

    /// <summary>Call on the control thread after stopping the render worker.</summary>
    public void ReconcileOnControlThread()
    {
        int pending = Interlocked.Exchange(ref _pendingEvent, 0);
        if (pending == 1) _controller.ReconcileEmergencyMute("Emergency output mute.");
        else if (pending == 2) _controller.ReportDeviceLoss("Audio device disconnected.");
        else if (pending == 3)
            _controller.ReportFault(Volatile.Read(ref _pendingFaultReason) ?? "Audio output fault.");
    }

    private bool MayEmit() =>
        _sessionGeneration == _controller.SessionGeneration &&
        _controller.State == LiveOutputSafetyState.LiveActive &&
        !_controller.MuteRequested && _controller.MayEmitVirtualAudio &&
        !_controller.MayEmitPhysicalAudio;

    private void Fault(string reason)
    {
        Volatile.Write(ref _pendingFaultReason, reason);
        _controller.RequestEmergencyMute();
        Interlocked.Exchange(ref _pendingEvent, 3);
    }
}
