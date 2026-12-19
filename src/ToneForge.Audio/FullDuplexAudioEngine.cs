using System.Diagnostics;

namespace ToneForge.Audio;

/// <summary>
/// A fixed-format destination for complete interleaved float32 blocks. A renderer must not
/// initialize a physical stream merely because it has been constructed or inspected.
/// FullDuplexAudioEngine only starts nonphysical renderers in Phase 6E.
/// </summary>
public interface IAudioBlockRenderer
{
    int SampleRate { get; }
    int Channels { get; }
    int BlockFrames { get; }
    bool IsPhysical { get; }
    void Start();
    void Render(ReadOnlySpan<float> interleavedSamples, long renderFramePosition);
    void Stop();
}

/// <summary>
/// Three-worker contract: a capture producer calls SubmitCapture, a DSP worker calls
/// ProcessNext, and a render worker calls RenderNext. The queues have fixed capacity.
/// All three frame-position arguments are positions on one session timeline; independent
/// device positions are observed separately with ObserveClockPair. No WASAPI client or MIDI
/// access is present. A physical renderer cannot be started by this version.
/// </summary>
public sealed class FullDuplexAudioEngine
{
    private readonly VirtualRealtimeAudioEngine _blocks;
    private readonly IAudioBlockRenderer _renderer;
    private readonly IAudioOutputSafetyGate _safetyGate;
    private readonly float[] _dequeued;
    private readonly float[] _gated;
    private readonly FullDuplexClockTracker _clocks;
    private readonly ReportedAudioLatencies _reportedLatencies;
    private int _state;
    private long _rendererBlocks;
    private long _rendererFailures;
    private int _maxCaptureQueueBlocks;
    private int _maxOutputQueueBlocks;
    private string? _lastFault;

    public FullDuplexAudioEngine(int sampleRate, int channels, int blockFrames, int queueBlocks,
        IAudioMemoryProcessor processor, IAudioBlockRenderer renderer,
        IAudioOutputSafetyGate? safetyGate = null, ReportedAudioLatencies? reportedLatencies = null)
    {
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        if (renderer.SampleRate != sampleRate || renderer.Channels != channels ||
            renderer.BlockFrames != blockFrames)
            throw new NotSupportedException("Capture and renderer must have identical float32 sample rate, channel count, and block size; resampling is not implemented.");
        long blockSamples = checked((long)blockFrames * channels);
        long plannedBytes = checked((2L * queueBlocks + 4) * blockSamples * sizeof(float) +
            4L * queueBlocks * sizeof(long));
        if (plannedBytes > VirtualRealtimeAudioEngine.MaximumPreallocatedAudioBytes)
            throw new ArgumentOutOfRangeException(nameof(queueBlocks), "Full-duplex preallocation exceeds the 16 MiB block budget.");
        _blocks = new VirtualRealtimeAudioEngine(sampleRate, channels, blockFrames, queueBlocks,
            processor ?? throw new ArgumentNullException(nameof(processor)),
            measureQueueResidence: true);
        _safetyGate = safetyGate ?? DenyAllAudioOutputGate.Instance;
        if (_safetyGate is not DenyAllAudioOutputGate and not VirtualOutputSafetyGate)
            throw new ArgumentException("Only the built-in deny gate or a controller-bound virtual gate is accepted.", nameof(safetyGate));
        if (_safetyGate is VirtualOutputSafetyGate virtualGate &&
            (virtualGate.Route.SampleRate != sampleRate || virtualGate.Route.Channels != channels ||
             virtualGate.Route.BlockFrames != blockFrames))
            throw new NotSupportedException("The safety gate route must match the exact engine format.");
        _dequeued = new float[_blocks.BlockSamples];
        _gated = new float[_blocks.BlockSamples];
        _clocks = new FullDuplexClockTracker(sampleRate);
        _reportedLatencies = reportedLatencies ?? new ReportedAudioLatencies();
        _reportedLatencies.Validate();
    }

    public int SampleRate => _blocks.SampleRate;
    public int Channels => _blocks.Channels;
    public int BlockFrames => _blocks.BlockFrames;
    public int QueueBlocks => _blocks.QueueBlocks;
    public int BlockSamples => _blocks.BlockSamples;
    public FullDuplexEngineState State => (FullDuplexEngineState)Volatile.Read(ref _state);
    public bool PhysicalOutputEnabled => false;

    /// <summary>Only a memory renderer may start. Startup failure leaves the session faulted.</summary>
    public void StartVirtual()
    {
        if (_renderer.IsPhysical || _safetyGate.MayTargetPhysicalEndpoint)
            throw new InvalidOperationException("Physical audio output is disabled in Phase 6E.");
        if (Interlocked.CompareExchange(ref _state, (int)FullDuplexEngineState.Preparing,
                (int)FullDuplexEngineState.Disabled) != (int)FullDuplexEngineState.Disabled)
            throw new InvalidOperationException("A stopped or faulted session needs a new engine instance.");
        try
        {
            _renderer.Start();
            if (State != FullDuplexEngineState.Preparing)
                throw new InvalidOperationException("Startup was muted before activation.");
            _blocks.StartVirtualSession();
            if (Interlocked.CompareExchange(ref _state, (int)FullDuplexEngineState.VirtualActive,
                    (int)FullDuplexEngineState.Preparing) != (int)FullDuplexEngineState.Preparing)
            {
                _blocks.EmergencyMute();
                throw new InvalidOperationException("Startup was muted before activation.");
            }
        }
        catch (Exception ex)
        {
            try { _renderer.Stop(); } catch { /* Keep the startup failure. */ }
            FailClosed(FullDuplexEngineState.Faulted, "Renderer startup failed: " + ex.Message);
            throw;
        }
    }

    public bool SubmitCapture(ReadOnlySpan<float> samples, long sessionFramePosition)
    {
        if (State != FullDuplexEngineState.VirtualActive) return false;
        bool accepted = _blocks.SubmitCapture(samples, sessionFramePosition);
        TrackQueuePeaks();
        if (!accepted) FailClosed(FullDuplexEngineState.SafeMuted, "Capture queue overflow or inactive capture worker.");
        return accepted;
    }

    public bool ProcessNext(long sessionFramePosition)
    {
        if (State != FullDuplexEngineState.VirtualActive) return false;
        bool processed = _blocks.ProcessNext(sessionFramePosition);
        TrackQueuePeaks();
        if (!processed && _blocks.State != VirtualAudioEngineState.VirtualActive)
            FailClosed(_blocks.State == VirtualAudioEngineState.Faulted ?
                FullDuplexEngineState.Faulted : FullDuplexEngineState.SafeMuted,
                "DSP worker fault or bounded output queue overflow.");
        return processed;
    }

    /// <summary>
    /// The safety filter is on the only path from the output queue to the renderer. One render
    /// underrun ends this virtual session. No renderer receives raw, ungated DSP samples.
    /// </summary>
    public bool RenderNext(long sessionFramePosition)
    {
        if (State != FullDuplexEngineState.VirtualActive) return false;
        if (_renderer.IsPhysical || _safetyGate.MayTargetPhysicalEndpoint)
        {
            FailClosed(FullDuplexEngineState.Faulted, "Physical renderer unexpectedly entered the virtual path.");
            return false;
        }
        if (!_blocks.RenderVirtual(_dequeued, sessionFramePosition))
        {
            FailClosed(_blocks.State == VirtualAudioEngineState.Faulted ?
                FullDuplexEngineState.Faulted : FullDuplexEngineState.SafeMuted,
                "Render queue underrun or invalid timeline.");
            return false;
        }
        TrackQueuePeaks();
        try
        {
            _gated.AsSpan().Clear();
            if (!_safetyGate.Filter(_dequeued, _gated))
            {
                FailClosed(FullDuplexEngineState.SafeMuted, "Output safety gate denied the block.");
                return false;
            }
            foreach (float sample in _gated)
                if (!float.IsFinite(sample) || Math.Abs(sample) > 1f)
                {
                    FailClosed(FullDuplexEngineState.Faulted, "Output safety gate produced an invalid sample.");
                    return false;
                }
            if (State != FullDuplexEngineState.VirtualActive || !_safetyGate.IsOutputPermitted)
            {
                FailClosed(FullDuplexEngineState.SafeMuted, "Output permission was revoked before render.");
                return false;
            }
            _renderer.Render(_gated, sessionFramePosition);
            Interlocked.Increment(ref _rendererBlocks);
            return true;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _rendererFailures);
            FailClosed(FullDuplexEngineState.Faulted, "Renderer or safety filter failed: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Device frame positions must be sampled together at a common monotonic host timestamp.
    /// This is clock-rate evidence only, not a physical loopback latency measurement.
    /// Call from one diagnostics/control worker.
    /// </summary>
    public void ObserveClockPair(long captureDeviceFrames, long renderDeviceFrames, long hostTimestampTicks)
    {
        try { _clocks.Observe(captureDeviceFrames, renderDeviceFrames, hostTimestampTicks); }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
        {
            FailClosed(FullDuplexEngineState.Faulted, "Device clock observation failed: " + ex.Message);
            throw;
        }
    }

    public void EmergencyMute() => FailClosed(FullDuplexEngineState.SafeMuted, "Emergency mute.");

    public void DeviceDisconnected()
    {
        _safetyGate.NotifyDeviceDisconnected();
        _blocks.DeviceDisconnected();
        FailClosed(FullDuplexEngineState.Faulted, "Audio device disconnected.", notifyGate: false);
    }

    /// <summary>Call only after capture, DSP and render workers have joined.</summary>
    public void StopQuiescent()
    {
        EmergencyMute();
        try { _renderer.Stop(); }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _rendererFailures);
            FailClosed(FullDuplexEngineState.Faulted, "Renderer stop failed: " + ex.Message);
        }
        finally
        {
            if (_safetyGate is VirtualOutputSafetyGate virtualGate)
                virtualGate.ReconcileOnControlThread();
        }
    }

    /// <summary>Detailed timing histograms require all workers to be stopped.</summary>
    public FullDuplexAudioSnapshot Snapshot()
    {
        VirtualAudioEngineSnapshot blocks = _blocks.Snapshot();
        FullDuplexClockSnapshot clocks = _clocks.Snapshot();
        double? estimated = _reportedLatencies.CaptureBufferMilliseconds is double captureBuffer &&
                            _reportedLatencies.RenderBufferMilliseconds is double renderBuffer &&
                            blocks.CaptureQueueResidenceMilliseconds.Mean is double captureQueue &&
                            blocks.OutputQueueResidenceMilliseconds.Mean is double outputQueue &&
                            blocks.DspMilliseconds.Mean is double dsp
            ? captureBuffer + captureQueue + dsp + outputQueue + renderBuffer : null;
        return new FullDuplexAudioSnapshot
        {
            State = State,
            SampleRate = SampleRate,
            Channels = Channels,
            BlockFrames = BlockFrames,
            QueueCapacityBlocks = QueueBlocks,
            MaxCaptureQueueBlocks = Volatile.Read(ref _maxCaptureQueueBlocks),
            MaxOutputQueueBlocks = Volatile.Read(ref _maxOutputQueueBlocks),
            RendererBlocks = Interlocked.Read(ref _rendererBlocks),
            RendererFailures = Interlocked.Read(ref _rendererFailures),
            LastFault = _lastFault,
            Engine = blocks,
            Clock = clocks,
            Latency = new FullDuplexLatencyBreakdown
            {
                DspMilliseconds = blocks.DspMilliseconds,
                CaptureQueueMilliseconds = blocks.CaptureQueueResidenceMilliseconds,
                OutputQueueMilliseconds = blocks.OutputQueueResidenceMilliseconds,
                CaptureFrameTimelineDelayMilliseconds = blocks.CaptureQueueDelayMilliseconds,
                OutputFrameTimelineDelayMilliseconds = blocks.OutputQueueDelayMilliseconds,
                CaptureBufferMilliseconds = _reportedLatencies.CaptureBufferMilliseconds,
                RenderBufferMilliseconds = _reportedLatencies.RenderBufferMilliseconds,
                ApiReportedCaptureMilliseconds = _reportedLatencies.ApiReportedCaptureMilliseconds,
                ApiReportedRenderMilliseconds = _reportedLatencies.ApiReportedRenderMilliseconds,
                EstimatedEndToEndMilliseconds = estimated,
                PhysicallyMeasuredRoundTripMilliseconds = null
            }
        };
    }

    private void TrackQueuePeaks()
    {
        // Each SPSC count is atomic; peaks are diagnostics only and may undercount during races.
        UpdatePeak(ref _maxCaptureQueueBlocks, _blocks.SnapshotQueueCounts().Capture);
        UpdatePeak(ref _maxOutputQueueBlocks, _blocks.SnapshotQueueCounts().Output);
    }

    private static void UpdatePeak(ref int target, int value)
    {
        int prior;
        while (value > (prior = Volatile.Read(ref target)) &&
               Interlocked.CompareExchange(ref target, value, prior) != prior) { }
    }

    private void FailClosed(FullDuplexEngineState state, string reason, bool notifyGate = true)
    {
        if (state == FullDuplexEngineState.Faulted) Volatile.Write(ref _lastFault, reason);
        while (true)
        {
            int current = Volatile.Read(ref _state);
            if (current == (int)FullDuplexEngineState.Faulted) break;
            if (current == (int)FullDuplexEngineState.SafeMuted &&
                state == FullDuplexEngineState.SafeMuted) break;
            if (Interlocked.CompareExchange(ref _state, (int)state, current) == current) break;
        }
        if (notifyGate)
        {
            if (state == FullDuplexEngineState.Faulted) _safetyGate.NotifyFault(reason);
            else _safetyGate.EmergencyMute();
        }
        _blocks.EmergencyMute();
    }
}

public enum FullDuplexEngineState { Disabled, Preparing, VirtualActive, SafeMuted, Faulted }

public sealed record ReportedAudioLatencies
{
    public double? CaptureBufferMilliseconds { get; init; }
    public double? RenderBufferMilliseconds { get; init; }
    public double? ApiReportedCaptureMilliseconds { get; init; }
    public double? ApiReportedRenderMilliseconds { get; init; }

    internal void Validate()
    {
        foreach (double? latency in new[] { CaptureBufferMilliseconds, RenderBufferMilliseconds,
                     ApiReportedCaptureMilliseconds, ApiReportedRenderMilliseconds })
            if (latency is double value && (!double.IsFinite(value) || value < 0 || value > 10000))
                throw new ArgumentOutOfRangeException(nameof(ReportedAudioLatencies));
    }
}

public sealed record FullDuplexLatencyBreakdown
{
    public AudioTimingDistribution DspMilliseconds { get; init; } = new();
    /// <summary>Measured Stopwatch time from capture queue enqueue until DSP dequeue.</summary>
    public AudioTimingDistribution CaptureQueueMilliseconds { get; init; } = new();
    /// <summary>Measured Stopwatch time from output queue enqueue until render dequeue.</summary>
    public AudioTimingDistribution OutputQueueMilliseconds { get; init; } = new();
    /// <summary>Legacy frame-position difference, not observed queue residence.</summary>
    public AudioTimingDistribution CaptureFrameTimelineDelayMilliseconds { get; init; } = new();
    /// <summary>Legacy frame-position difference, not observed queue residence.</summary>
    public AudioTimingDistribution OutputFrameTimelineDelayMilliseconds { get; init; } = new();
    public double? CaptureBufferMilliseconds { get; init; }
    public double? RenderBufferMilliseconds { get; init; }
    public double? ApiReportedCaptureMilliseconds { get; init; }
    public double? ApiReportedRenderMilliseconds { get; init; }
    public double? EstimatedEndToEndMilliseconds { get; init; }
    public double? PhysicallyMeasuredRoundTripMilliseconds { get; init; }
}

public sealed record FullDuplexAudioSnapshot
{
    public FullDuplexEngineState State { get; init; }
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public int BlockFrames { get; init; }
    public int QueueCapacityBlocks { get; init; }
    public int MaxCaptureQueueBlocks { get; init; }
    public int MaxOutputQueueBlocks { get; init; }
    public long RendererBlocks { get; init; }
    public long RendererFailures { get; init; }
    public string? LastFault { get; init; }
    public VirtualAudioEngineSnapshot Engine { get; init; } = new();
    public FullDuplexClockSnapshot Clock { get; init; } = new();
    public FullDuplexLatencyBreakdown Latency { get; init; } = new();
}

/// <summary>Paired device clock observations. No resampling or clock correction is performed.</summary>
public sealed class FullDuplexClockTracker
{
    private readonly int _nominalSampleRate;
    private long _initialCapture;
    private long _initialRender;
    private long _initialHost;
    private long _lastCapture;
    private long _lastRender;
    private long _lastHost;
    private long _pairs;

    public FullDuplexClockTracker(int nominalSampleRate)
    {
        if (nominalSampleRate is < 8000 or > 192000)
            throw new ArgumentOutOfRangeException(nameof(nominalSampleRate));
        _nominalSampleRate = nominalSampleRate;
    }

    public void Observe(long captureDeviceFrames, long renderDeviceFrames, long hostTimestampTicks)
    {
        if (captureDeviceFrames < 0 || renderDeviceFrames < 0 || hostTimestampTicks < 0)
            throw new ArgumentOutOfRangeException(nameof(captureDeviceFrames));
        if (_pairs > 0 && (captureDeviceFrames < _lastCapture ||
                           renderDeviceFrames < _lastRender || hostTimestampTicks <= _lastHost))
            throw new InvalidDataException("Paired device clock observations must be monotonic.");
        if (_pairs == 0)
        {
            _initialCapture = captureDeviceFrames;
            _initialRender = renderDeviceFrames;
            _initialHost = hostTimestampTicks;
        }
        _lastCapture = captureDeviceFrames;
        _lastRender = renderDeviceFrames;
        _lastHost = hostTimestampTicks;
        _pairs++;
    }

    public FullDuplexClockSnapshot Snapshot()
    {
        long captureDelta = _lastCapture - _initialCapture;
        long renderDelta = _lastRender - _initialRender;
        double hostSeconds = _pairs > 1 ? (double)(_lastHost - _initialHost) / Stopwatch.Frequency : 0;
        return new FullDuplexClockSnapshot
        {
            PairedObservations = _pairs,
            ObservationSeconds = hostSeconds > 0 ? hostSeconds : null,
            CaptureFramesElapsed = _pairs > 1 ? captureDelta : null,
            RenderFramesElapsed = _pairs > 1 ? renderDelta : null,
            RelativeFrameSlip = _pairs > 1 ? captureDelta - renderDelta : null,
            CaptureRateHz = hostSeconds > 0 ? captureDelta / hostSeconds : null,
            RenderRateHz = hostSeconds > 0 ? renderDelta / hostSeconds : null,
            RelativeDriftPpm = renderDelta > 0 ? 1_000_000.0 * (captureDelta - renderDelta) / renderDelta : null,
            NominalSampleRate = _nominalSampleRate,
            ResamplingImplemented = false
        };
    }
}

public sealed record FullDuplexClockSnapshot
{
    public int NominalSampleRate { get; init; }
    public long PairedObservations { get; init; }
    public double? ObservationSeconds { get; init; }
    public long? CaptureFramesElapsed { get; init; }
    public long? RenderFramesElapsed { get; init; }
    public long? RelativeFrameSlip { get; init; }
    public double? CaptureRateHz { get; init; }
    public double? RenderRateHz { get; init; }
    public double? RelativeDriftPpm { get; init; }
    public bool ResamplingImplemented { get; init; }
}

/// <summary>Software-only render destination for tests and explicit virtual sessions.</summary>
public sealed class SimulatedAudioBlockRenderer : IAudioBlockRenderer
{
    private readonly float[] _lastBlock;
    private bool _started;
    private long _blocks;
    private float _peak;
    private double _sumSquares;

    public SimulatedAudioBlockRenderer(int sampleRate, int channels, int blockFrames)
    {
        if (sampleRate is < 8000 or > 192000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels is < 1 or > 8) throw new ArgumentOutOfRangeException(nameof(channels));
        if (blockFrames is < 1 or > 8192) throw new ArgumentOutOfRangeException(nameof(blockFrames));
        SampleRate = sampleRate;
        Channels = channels;
        BlockFrames = blockFrames;
        _lastBlock = new float[checked(channels * blockFrames)];
    }

    public int SampleRate { get; }
    public int Channels { get; }
    public int BlockFrames { get; }
    public bool IsPhysical => false;
    public bool IsStarted => _started;
    public long BlocksRendered => _blocks;
    public float Peak => _peak;
    public double Rms => _blocks == 0 ? 0 : Math.Sqrt(_sumSquares / (_blocks * _lastBlock.Length));
    public ReadOnlySpan<float> LastBlock => _lastBlock;

    public void Start()
    {
        if (_started) throw new InvalidOperationException("Renderer is already started.");
        _started = true;
    }

    public void Render(ReadOnlySpan<float> interleavedSamples, long renderFramePosition)
    {
        if (!_started) throw new InvalidOperationException("Renderer was not started.");
        if (interleavedSamples.Length != _lastBlock.Length || renderFramePosition < 0)
            throw new ArgumentException("Renderer block format or timeline mismatch.");
        interleavedSamples.CopyTo(_lastBlock);
        foreach (float sample in interleavedSamples)
        {
            if (!float.IsFinite(sample)) throw new InvalidDataException("Non-finite renderer sample.");
            _peak = Math.Max(_peak, Math.Abs(sample));
            _sumSquares += (double)sample * sample;
        }
        _blocks++;
    }

    public void Stop() => _started = false;
}
