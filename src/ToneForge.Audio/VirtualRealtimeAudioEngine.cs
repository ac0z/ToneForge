using System.Diagnostics;

namespace ToneForge.Audio;

/// <summary>
/// Software-only, fixed-format block engine. No WASAPI render, MIDI, file, UI, or network access.
/// One producer owns SubmitCapture, one DSP worker owns ProcessNext, and one consumer owns
/// RenderVirtual. Control operations that clear queues require those workers to be quiescent.
/// This is a simulation building block, not permission to open a physical output.
/// </summary>
public sealed class VirtualRealtimeAudioEngine
{
    public const long MaximumPreallocatedAudioBytes = 16L * 1024 * 1024;
    private readonly FixedAudioBlockQueue _captureQueue;
    private readonly FixedAudioBlockQueue _outputQueue;
    private readonly float[] _dry;
    private readonly float[] _wet;
    private readonly AudioTimingDistributionAccumulator _dspTiming = new();
    private readonly AudioTimingDistributionAccumulator _captureQueueDelay = new();
    private readonly AudioTimingDistributionAccumulator _outputQueueDelay = new();
    private readonly AudioTimingDistributionAccumulator? _captureQueueResidence;
    private readonly AudioTimingDistributionAccumulator? _outputQueueResidence;
    private IAudioMemoryProcessor _processor;
    private float _targetWet = 1f;
    private float _targetGain = 1f;
    private float _currentWet = 1f;
    private float _currentGain = 1f;
    private int _bypass;
    private int _state;
    private int _consecutiveUnderruns;
    private long _submitted;
    private long _processed;
    private long _rendered;
    private long _captureOverruns;
    private long _outputOverruns;
    private long _outputUnderruns;
    private long _dspDeadlineMisses;
    private long _guardedSamples;
    private long _disconnects;
    private long _faults;

    public VirtualRealtimeAudioEngine(int sampleRate, int channels, int blockFrames,
        int queueBlocks, IAudioMemoryProcessor processor, bool measureQueueResidence = false)
    {
        if (sampleRate is < 8000 or > 192000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels is < 1 or > 8) throw new ArgumentOutOfRangeException(nameof(channels));
        if (blockFrames is < 1 or > 8192) throw new ArgumentOutOfRangeException(nameof(blockFrames));
        if (queueBlocks is < 2 or > 256) throw new ArgumentOutOfRangeException(nameof(queueBlocks));
        // Two queues, two worker scratch blocks, and queue timestamp arrays are counted together.
        long blockSamples = checked((long)blockFrames * channels);
        long preallocatedBytes = checked((2L * queueBlocks + 2) * blockSamples * sizeof(float) +
            (measureQueueResidence ? 4L : 2L) * queueBlocks * sizeof(long));
        if (preallocatedBytes > MaximumPreallocatedAudioBytes)
            throw new ArgumentOutOfRangeException(nameof(queueBlocks), "Virtual audio memory budget exceeded.");
        _processor = processor ?? throw new ArgumentNullException(nameof(processor));
        SampleRate = sampleRate;
        Channels = channels;
        BlockFrames = blockFrames;
        QueueBlocks = queueBlocks;
        int samples = checked(blockFrames * channels);
        _captureQueue = new FixedAudioBlockQueue(samples, queueBlocks, measureQueueResidence);
        _outputQueue = new FixedAudioBlockQueue(samples, queueBlocks, measureQueueResidence);
        if (measureQueueResidence)
        {
            _captureQueueResidence = new AudioTimingDistributionAccumulator();
            _outputQueueResidence = new AudioTimingDistributionAccumulator();
        }
        _dry = new float[samples];
        _wet = new float[samples];
        _state = (int)VirtualAudioEngineState.Disabled;
    }

    public int SampleRate { get; }
    public int Channels { get; }
    public int BlockFrames { get; }
    public int QueueBlocks { get; }
    public int BlockSamples => BlockFrames * Channels;
    public double BlockDurationMilliseconds => 1000.0 * BlockFrames / SampleRate;
    public VirtualAudioEngineState State => (VirtualAudioEngineState)Volatile.Read(ref _state);

    /// <summary>Atomic ring occupancy only; safe for a live scheduling diagnostic.</summary>
    internal (int Capture, int Output) SnapshotQueueCounts() =>
        (_captureQueue.Count, _outputQueue.Count);

    /// <summary>Activates only the memory sink. A physical output cannot be opened by this type.</summary>
    public void StartVirtualSession()
    {
        if (Interlocked.CompareExchange(ref _state, (int)VirtualAudioEngineState.VirtualActive,
                (int)VirtualAudioEngineState.Disabled) != (int)VirtualAudioEngineState.Disabled)
            throw new InvalidOperationException("A muted/faulted session requires an explicit reset before restart.");
    }

    /// <summary>Atomically reserves this engine for one capture bridge before any COM client opens.</summary>
    internal bool TryReserveCaptureBridge() =>
        Interlocked.CompareExchange(ref _state, (int)VirtualAudioEngineState.Preparing,
            (int)VirtualAudioEngineState.Disabled) == (int)VirtualAudioEngineState.Disabled;

    /// <summary>Called only by the reserved bridge after format and buffers have been checked.</summary>
    internal void StartReservedVirtualSession()
    {
        if (Interlocked.CompareExchange(ref _state, (int)VirtualAudioEngineState.VirtualActive,
                (int)VirtualAudioEngineState.Preparing) != (int)VirtualAudioEngineState.Preparing)
            throw new InvalidOperationException("Capture bridge reservation was lost or muted.");
    }

    /// <summary>Failed/cancelled setup remains muted; a separate explicit reset is needed to retry.</summary>
    internal void AbandonCaptureBridgeReservation() =>
        Interlocked.CompareExchange(ref _state, (int)VirtualAudioEngineState.SafeMuted,
            (int)VirtualAudioEngineState.Preparing);

    public void SetWet(float wet)
    {
        ValidateUnit(wet, nameof(wet));
        Volatile.Write(ref _targetWet, wet);
    }

    public void SetOutputGain(float gain)
    {
        ValidateUnit(gain, nameof(gain));
        Volatile.Write(ref _targetGain, gain);
    }

    public void SetBypass(bool bypass) => Volatile.Write(ref _bypass, bypass ? 1 : 0);

    /// <summary>Writes one prepared float32 block; a full queue fails closed rather than growing latency.</summary>
    public bool SubmitCapture(ReadOnlySpan<float> samples, long captureFrameTime)
    {
        if (samples.Length != BlockSamples) throw new ArgumentException("Capture block format mismatch.", nameof(samples));
        if (captureFrameTime < 0) throw new ArgumentOutOfRangeException(nameof(captureFrameTime));
        if (State != VirtualAudioEngineState.VirtualActive) return false;
        if (!_captureQueue.TryEnqueue(samples, captureFrameTime))
        {
            Interlocked.Increment(ref _captureOverruns);
            FailClosed(VirtualAudioEngineState.SafeMuted);
            return false;
        }
        Interlocked.Increment(ref _submitted);
        return true;
    }

    /// <summary>Processes at most one queued block; the only DSP-worker operation.</summary>
    public bool ProcessNext(long processingFrameTime)
    {
        if (processingFrameTime < 0) throw new ArgumentOutOfRangeException(nameof(processingFrameTime));
        if (State != VirtualAudioEngineState.VirtualActive) return false;
        if (_outputQueue.Count >= QueueBlocks)
        {
            Interlocked.Increment(ref _outputOverruns);
            FailClosed(VirtualAudioEngineState.SafeMuted);
            return false;
        }
        if (!_captureQueue.TryDequeue(_dry, out long capturedAt, out long captureResidenceTicks)) return false;
        if (captureResidenceTicks >= 0)
            _captureQueueResidence!.Observe(1000.0 * captureResidenceTicks / Stopwatch.Frequency);
        if (processingFrameTime < capturedAt)
        {
            FailClosed(VirtualAudioEngineState.Faulted);
            return false;
        }
        _captureQueueDelay.Observe(1000.0 * (processingFrameTime - capturedAt) / SampleRate);
        _dry.CopyTo(_wet, 0);
        long start = Stopwatch.GetTimestamp();
        try
        {
            _processor.Process(_wet, BlockFrames);
        }
        catch (Exception)
        {
            FailClosed(VirtualAudioEngineState.Faulted);
            return false;
        }
        double elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        _dspTiming.Observe(elapsedMs);
        if (elapsedMs > BlockDurationMilliseconds)
            Interlocked.Increment(ref _dspDeadlineMisses);
        float targetWet = Volatile.Read(ref _bypass) != 0 ? 0f : Volatile.Read(ref _targetWet);
        float targetGain = Volatile.Read(ref _targetGain);
        // Five milliseconds of parameter slew suppresses discontinuities at block boundaries.
        float maxStep = 1f / Math.Max(1, SampleRate / 200);
        for (int frame = 0; frame < BlockFrames; frame++)
        {
            _currentWet = Slew(_currentWet, targetWet, maxStep);
            _currentGain = Slew(_currentGain, targetGain, maxStep);
            int offset = frame * Channels;
            for (int channel = 0; channel < Channels; channel++)
            {
                int index = offset + channel;
                float dry = _dry[index], wet = _wet[index];
                if (!float.IsFinite(dry) || !float.IsFinite(wet))
                {
                    FailClosed(VirtualAudioEngineState.Faulted);
                    return false;
                }
                float mixed = ((1f - _currentWet) * dry + _currentWet * wet) * _currentGain;
                if (!float.IsFinite(mixed))
                {
                    FailClosed(VirtualAudioEngineState.Faulted);
                    return false;
                }
                if (mixed > 0.9f) { mixed = 0.9f; Interlocked.Increment(ref _guardedSamples); }
                else if (mixed < -0.9f) { mixed = -0.9f; Interlocked.Increment(ref _guardedSamples); }
                _wet[index] = mixed;
            }
        }
        if (State != VirtualAudioEngineState.VirtualActive) return false;
        if (!_outputQueue.TryEnqueue(_wet, processingFrameTime))
        {
            Interlocked.Increment(ref _outputOverruns);
            FailClosed(VirtualAudioEngineState.SafeMuted);
            return false;
        }
        Interlocked.Increment(ref _processed);
        return true;
    }

    /// <summary>Copies one processed block into caller-owned memory. Never touches a render endpoint.</summary>
    public bool RenderVirtual(Span<float> destination, long renderFrameTime)
    {
        if (destination.Length != BlockSamples) throw new ArgumentException("Render block format mismatch.", nameof(destination));
        if (renderFrameTime < 0) throw new ArgumentOutOfRangeException(nameof(renderFrameTime));
        destination.Clear();
        if (State != VirtualAudioEngineState.VirtualActive) return false;
        if (!_outputQueue.TryDequeue(destination, out long processedAt, out long outputResidenceTicks))
        {
            Interlocked.Increment(ref _outputUnderruns);
            if (Interlocked.Increment(ref _consecutiveUnderruns) >= 3)
                FailClosed(VirtualAudioEngineState.SafeMuted);
            return false;
        }
        if (renderFrameTime < processedAt)
        {
            destination.Clear();
            FailClosed(VirtualAudioEngineState.Faulted);
            return false;
        }
        if (State != VirtualAudioEngineState.VirtualActive)
        {
            destination.Clear();
            return false;
        }
        if (outputResidenceTicks >= 0)
            _outputQueueResidence!.Observe(1000.0 * outputResidenceTicks / Stopwatch.Frequency);
        _outputQueueDelay.Observe(1000.0 * (renderFrameTime - processedAt) / SampleRate);
        Volatile.Write(ref _consecutiveUnderruns, 0);
        Interlocked.Increment(ref _rendered);
        return true;
    }

    /// <summary>Immediate latch; any later virtual render request returns only zeros.</summary>
    public void EmergencyMute() => FailClosed(VirtualAudioEngineState.SafeMuted);

    public void DeviceDisconnected()
    {
        Interlocked.Increment(ref _disconnects);
        FailClosed(VirtualAudioEngineState.Faulted);
    }

    /// <summary>Control thread only, after all three workers have stopped. Does not start output.</summary>
    public void ResetForNewVirtualSession(IAudioMemoryProcessor replacementProcessor)
    {
        ArgumentNullException.ThrowIfNull(replacementProcessor);
        if (State is VirtualAudioEngineState.VirtualActive or VirtualAudioEngineState.Preparing)
            throw new InvalidOperationException("Stop workers before resetting a live virtual session.");
        _processor = replacementProcessor;
        _captureQueue.ResetQuiescent();
        _outputQueue.ResetQuiescent();
        _currentWet = Volatile.Read(ref _targetWet);
        _currentGain = Volatile.Read(ref _targetGain);
        Volatile.Write(ref _consecutiveUnderruns, 0);
        Volatile.Write(ref _state, (int)VirtualAudioEngineState.Disabled);
    }

    /// <summary>Take detailed histograms only when workers are quiescent; counters are atomic.</summary>
    public VirtualAudioEngineSnapshot Snapshot() => new()
    {
        State = State,
        SampleRate = SampleRate,
        Channels = Channels,
        BlockFrames = BlockFrames,
        QueueCapacityBlocks = QueueBlocks,
        CaptureQueueBlocks = _captureQueue.Count,
        OutputQueueBlocks = _outputQueue.Count,
        SubmittedBlocks = Interlocked.Read(ref _submitted),
        ProcessedBlocks = Interlocked.Read(ref _processed),
        RenderedBlocks = Interlocked.Read(ref _rendered),
        CaptureQueueOverruns = Interlocked.Read(ref _captureOverruns),
        OutputQueueOverruns = Interlocked.Read(ref _outputOverruns),
        OutputUnderruns = Interlocked.Read(ref _outputUnderruns),
        DspDeadlineMisses = Interlocked.Read(ref _dspDeadlineMisses),
        GuardedSamples = Interlocked.Read(ref _guardedSamples),
        Disconnects = Interlocked.Read(ref _disconnects),
        Faults = Interlocked.Read(ref _faults),
        DspMilliseconds = _dspTiming.Snapshot(),
        CaptureQueueDelayMilliseconds = _captureQueueDelay.Snapshot(),
        OutputQueueDelayMilliseconds = _outputQueueDelay.Snapshot(),
        CaptureQueueResidenceMilliseconds = _captureQueueResidence?.Snapshot() ?? new(),
        OutputQueueResidenceMilliseconds = _outputQueueResidence?.Snapshot() ?? new(),
        ApiReportedLatencyMilliseconds = null,
        PhysicalRoundTripLatencyMilliseconds = null
    };

    private void FailClosed(VirtualAudioEngineState state)
    {
        if (state == VirtualAudioEngineState.Faulted) Interlocked.Increment(ref _faults);
        while (true)
        {
            int current = Volatile.Read(ref _state);
            if (current == (int)VirtualAudioEngineState.Faulted) return;
            if (current == (int)VirtualAudioEngineState.SafeMuted &&
                state == VirtualAudioEngineState.SafeMuted) return;
            if (Interlocked.CompareExchange(ref _state, (int)state, current) == current) return;
        }
    }

    private static float Slew(float current, float target, float step) =>
        current < target ? Math.Min(target, current + step) : Math.Max(target, current - step);

    private static void ValidateUnit(float value, string name)
    {
        if (!float.IsFinite(value) || value < 0 || value > 1)
            throw new ArgumentOutOfRangeException(name, "Expected a finite value from 0 to 1.");
    }
}

public enum VirtualAudioEngineState { Disabled, Preparing, VirtualActive, SafeMuted, Faulted }

public sealed record VirtualAudioEngineSnapshot
{
    public VirtualAudioEngineState State { get; init; }
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public int BlockFrames { get; init; }
    public int QueueCapacityBlocks { get; init; }
    public int CaptureQueueBlocks { get; init; }
    public int OutputQueueBlocks { get; init; }
    public long SubmittedBlocks { get; init; }
    public long ProcessedBlocks { get; init; }
    public long RenderedBlocks { get; init; }
    public long CaptureQueueOverruns { get; init; }
    public long OutputQueueOverruns { get; init; }
    public long OutputUnderruns { get; init; }
    public long DspDeadlineMisses { get; init; }
    public long GuardedSamples { get; init; }
    public long Disconnects { get; init; }
    public long Faults { get; init; }
    public AudioTimingDistribution DspMilliseconds { get; init; } = new();
    public AudioTimingDistribution CaptureQueueDelayMilliseconds { get; init; } = new();
    public AudioTimingDistribution OutputQueueDelayMilliseconds { get; init; } = new();
    /// <summary>Stopwatch enqueue-to-dequeue residence; populated only when explicitly enabled.</summary>
    public AudioTimingDistribution CaptureQueueResidenceMilliseconds { get; init; } = new();
    /// <summary>Stopwatch enqueue-to-dequeue residence; populated only when explicitly enabled.</summary>
    public AudioTimingDistribution OutputQueueResidenceMilliseconds { get; init; } = new();
    public double? ApiReportedLatencyMilliseconds { get; init; }
    public double? PhysicalRoundTripLatencyMilliseconds { get; init; }
}

/// <summary>Single producer/single consumer fixed-block ring. Neither operation allocates or waits.</summary>
internal sealed class FixedAudioBlockQueue
{
    private readonly float[] _samples;
    private readonly long[] _time;
    private readonly long[]? _enqueuedTicks;
    private readonly int _samplesPerBlock;
    private readonly int _capacity;
    private long _write;
    private long _read;

    internal FixedAudioBlockQueue(int samplesPerBlock, int capacity, bool measureResidence = false)
    {
        _samplesPerBlock = samplesPerBlock;
        _capacity = capacity;
        _samples = new float[checked(samplesPerBlock * capacity)];
        _time = new long[capacity];
        if (measureResidence) _enqueuedTicks = new long[capacity];
    }

    internal int Count => (int)Math.Clamp(Volatile.Read(ref _write) - Volatile.Read(ref _read), 0, _capacity);

    internal bool TryEnqueue(ReadOnlySpan<float> block, long frameTime)
    {
        long write = _write;
        if (write - Volatile.Read(ref _read) >= _capacity) return false;
        int slot = (int)(write % _capacity);
        block.CopyTo(_samples.AsSpan(slot * _samplesPerBlock, _samplesPerBlock));
        _time[slot] = frameTime;
        if (_enqueuedTicks is not null) _enqueuedTicks[slot] = Stopwatch.GetTimestamp();
        Volatile.Write(ref _write, write + 1);
        return true;
    }

    internal bool TryDequeue(Span<float> block, out long frameTime)
        => TryDequeue(block, out frameTime, out _);

    internal bool TryDequeue(Span<float> block, out long frameTime, out long residenceTicks)
    {
        long read = _read;
        if (read >= Volatile.Read(ref _write))
        {
            frameTime = 0;
            residenceTicks = -1;
            return false;
        }
        int slot = (int)(read % _capacity);
        residenceTicks = _enqueuedTicks is null ? -1 :
            Math.Max(0, Stopwatch.GetTimestamp() - _enqueuedTicks[slot]);
        _samples.AsSpan(slot * _samplesPerBlock, _samplesPerBlock).CopyTo(block);
        frameTime = _time[slot];
        Volatile.Write(ref _read, read + 1);
        return true;
    }

    internal void ResetQuiescent()
    {
        Volatile.Write(ref _read, 0);
        Volatile.Write(ref _write, 0);
        Array.Clear(_samples);
        Array.Clear(_time);
        if (_enqueuedTicks is not null) Array.Clear(_enqueuedTicks);
    }
}

/// <summary>Memory-only sink. It measures samples and owns one preallocated render block.</summary>
public sealed class VirtualAudioSink
{
    private readonly float[] _block;
    private long _samples;
    private double _sumSquares;
    private float _peak;

    public VirtualAudioSink(VirtualRealtimeAudioEngine engine)
    {
        Engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _block = new float[engine.BlockSamples];
    }

    public VirtualRealtimeAudioEngine Engine { get; }
    public ReadOnlySpan<float> LastBlock => _block;
    public long SamplesConsumed => _samples;
    public float Peak => _peak;
    public double Rms => _samples == 0 ? 0 : Math.Sqrt(_sumSquares / _samples);

    public bool Consume(long renderFrameTime)
    {
        bool filled = Engine.RenderVirtual(_block, renderFrameTime);
        for (int i = 0; i < _block.Length; i++)
        {
            float value = _block[i];
            _peak = Math.Max(_peak, Math.Abs(value));
            _sumSquares += (double)value * value;
        }
        _samples += _block.Length;
        return filled;
    }
}
