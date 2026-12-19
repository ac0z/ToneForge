namespace ToneForge.Audio;

public sealed record AudioFormatSupport
{
    public required string Descriptor { get; init; }
    public required int SampleRate { get; init; }
    public required int Channels { get; init; }
    public required int BitsPerSample { get; init; }
    public required string Encoding { get; init; }
    public required string SharedHResult { get; init; }
    public required string ExclusiveHResult { get; init; }
    public bool SharedExact { get; init; }
    public bool ExclusiveExact { get; init; }
}

public sealed record AudioEndpointInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Direction { get; init; }
    public required uint State { get; init; }
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public int BitsPerSample { get; init; }
    public string FormatDescription { get; init; } = "Unknown";
    public double? DevicePeriodMilliseconds { get; init; }
    public double? MinimumDevicePeriodMilliseconds { get; init; }
    public uint? DefaultSharedPeriodFrames { get; init; }
    public uint? FundamentalSharedPeriodFrames { get; init; }
    public uint? MinimumSharedPeriodFrames { get; init; }
    public uint? MaximumSharedPeriodFrames { get; init; }
    public string? SharedPeriodError { get; init; }
    public IReadOnlyList<AudioFormatSupport> FormatCandidates { get; init; } = [];
    public string? Error { get; init; }
}

public sealed record AudioFrameSnapshot(
    float[] InterleavedSamples,
    int Channels,
    int SampleRate,
    float Rms,
    float Peak,
    DateTimeOffset TimestampUtc)
{
    public long? PacketIndex { get; init; }
    /// <summary>The single packet reported by GetNextPacketSize divided by endpoint buffer size; not total occupancy.</summary>
    public double? ObservedNextPacketPercentOfBuffer { get; init; }
}

/// <summary>
/// Fixed-memory timing summary in milliseconds. Min/Mean/Max are exact. P50/P95/P99 come from
/// 128 logarithmic buckets per octave (~0.55% bucket width). Empty streams have null statistics.
/// The six display bins are &lt;1, [1,5), [5,10), [10,20), [20,50), and &gt;=50 ms.
/// </summary>
public sealed record AudioTimingDistribution
{
    public long Count { get; init; }
    public double? Min { get; init; }
    public double? Mean { get; init; }
    public double? P50 { get; init; }
    public double? P95 { get; init; }
    public double? P99 { get; init; }
    public double? Max { get; init; }
    public IReadOnlyList<double> HistogramUpperBoundsMilliseconds { get; init; } = [1, 5, 10, 20, 50];
    public IReadOnlyList<long> HistogramCounts { get; init; } = [0, 0, 0, 0, 0, 0];
}

/// <summary>Experimental capture behavior is explicit in every diagnostics result.</summary>
public sealed record AudioCaptureVariant
{
    public string MeterMode { get; init; } = "optimized";
    public bool PrewarmMeter { get; init; } = true;
    public bool EnableMetering { get; init; } = true;
    public bool EnableProgressReporting { get; init; } = true;
    public int ProgressEveryNthPacket { get; init; } = 1;
    public bool MemoryOnlyDsp { get; init; }
    public bool PrewarmMemoryOnlyDsp { get; init; }
    public string? MemoryOnlyDspName { get; init; }
    public double RequestedEndpointBufferMilliseconds { get; init; } = 100;
}

public interface IAudioMemoryProcessor
{
    void Process(Span<float> interleavedSamples, int frames);
}

public enum CaptureMeterMode
{
    Optimized,
    LegacyTwoPass
}

/// <summary>
/// An in-memory processor sees a copy of the captured block; WAV data remains raw. The factory is
/// invoked after endpoint format discovery and before Start. No render endpoint is opened here.
/// </summary>
public sealed record CaptureExperimentOptions
{
    public CaptureMeterMode MeterMode { get; init; } = CaptureMeterMode.Optimized;
    public bool PrewarmMeter { get; init; } = true;
    public bool EnableMetering { get; init; } = true;
    public bool EnableProgressReporting { get; init; } = true;
    public int ProgressEveryNthPacket { get; init; } = 1;
    public double RequestedEndpointBufferMilliseconds { get; init; } = 100;
    public string? MemoryOnlyDspName { get; init; }
    public Func<int, int, int, IAudioMemoryProcessor>? MemoryOnlyDspFactory { get; init; }
    public bool PrewarmMemoryOnlyDsp { get; init; }

    internal void Validate()
    {
        if (ProgressEveryNthPacket is < 1 or > 10000)
            throw new ArgumentOutOfRangeException(nameof(ProgressEveryNthPacket));
        if (!Enum.IsDefined(MeterMode)) throw new ArgumentOutOfRangeException(nameof(MeterMode));
        if (MeterMode == CaptureMeterMode.LegacyTwoPass && PrewarmMeter)
            throw new ArgumentException("The reconstructed two-pass meter must run without explicit prewarm.");
        if (!double.IsFinite(RequestedEndpointBufferMilliseconds) ||
            RequestedEndpointBufferMilliseconds is < 10 or > 200)
            throw new ArgumentOutOfRangeException(nameof(RequestedEndpointBufferMilliseconds));
        if (!EnableMetering && EnableProgressReporting)
            throw new ArgumentException("Progress reporting requires metering; disable both for a no-meter baseline.");
        if ((MemoryOnlyDspFactory is null) != (MemoryOnlyDspName is null))
            throw new ArgumentException("Memory-only DSP factory and name must both be provided or both omitted.");
        if (PrewarmMemoryOnlyDsp && MemoryOnlyDspFactory is null)
            throw new ArgumentException("DSP prewarm requires a memory-only DSP processor.");
    }

    internal AudioCaptureVariant Describe() => new()
    {
        MeterMode = MeterMode == CaptureMeterMode.Optimized ? "optimized" : "legacy-two-pass-reconstruction",
        PrewarmMeter = PrewarmMeter,
        EnableMetering = EnableMetering,
        EnableProgressReporting = EnableProgressReporting,
        ProgressEveryNthPacket = ProgressEveryNthPacket,
        RequestedEndpointBufferMilliseconds = RequestedEndpointBufferMilliseconds,
        MemoryOnlyDsp = MemoryOnlyDspFactory is not null,
        PrewarmMemoryOnlyDsp = PrewarmMemoryOnlyDsp,
        MemoryOnlyDspName = MemoryOnlyDspName
    };
}

public sealed record AudioCaptureResult(
    string EndpointId,
    string WavPath,
    long FramesCaptured,
    TimeSpan Duration,
    bool StoppedByTimeLimit,
    double? DeviceStreamLatencyMilliseconds,
    long DiscontinuityPackets)
{
    public string? EndpointName { get; init; }
    public string Direction { get; init; } = "Capture";
    public string? SourceMixFormat { get; init; }
    public string WavFormat { get; init; } = "IEEE float 32-bit";
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public DateTimeOffset StartedAtUtc { get; init; }
    public DateTimeOffset EndedAtUtc { get; init; }
    public IReadOnlyList<ChannelCaptureStatistics> ChannelStatistics { get; init; } = [];
    public string SignalStatus { get; init; } = "Unknown; audio source not independently verified";
    public AudioCaptureDiagnostics Diagnostics { get; init; } = new();
}

public sealed record ChannelCaptureStatistics(int Channel, float Rms, float Peak, long ClippedSamples, long Samples);

/// <summary>
/// Capture-only observations. A null count means WASAPI does not expose a trustworthy count for this stream.
/// The service polls for packets; these are packet handling durations, not audio callback durations.
/// Process CPU and GC values include other threads in the process.
/// </summary>
public sealed record AudioCaptureDiagnostics
{
    public string ProcessingModel { get; init; } = "WASAPI shared capture polling; no audio callback";
    public uint? EndpointBufferFrames { get; init; }
    public double? EndpointBufferMilliseconds { get; init; }
    public long PacketCount { get; init; }
    public AudioCaptureVariant CaptureVariant { get; init; } = new();
    public AudioTimingDistribution PacketProcessingTimingMilliseconds { get; init; } = new();
    public AudioTimingDistribution PacketInterarrivalTimingMilliseconds { get; init; } = new();
    public AudioTimingDistribution BufferHoldTimingMilliseconds { get; init; } = new();
    public AudioTimingDistribution DecodeTimingMilliseconds { get; init; } = new();
    public AudioTimingDistribution WaveWriteTimingMilliseconds { get; init; } = new();
    public AudioTimingDistribution MeterAndProgressTimingMilliseconds { get; init; } = new();
    public AudioTimingDistribution MemoryOnlyDspTimingMilliseconds { get; init; } = new();
    public long MemoryOnlyDspOverPacketDurationCount { get; init; }
    public AudioTimingDistribution PollingSleepOvershootTimingMilliseconds { get; init; } = new();
    public double? StreamStartCallDurationMilliseconds { get; init; }
    public double? FirstPacketAfterStartMilliseconds { get; init; }
    public long EmptyPollCount { get; init; }
    public int MaxPacketsPerDrain { get; init; }
    public uint MaxNextPacketFrames { get; init; }
    public double? MaxNextPacketPercentOfBuffer { get; init; }
    public long FirstPacketDiscontinuityCount { get; init; }
    public long LaterDiscontinuityCount { get; init; }
    public long PositionGapFrames { get; init; }
    public long PositionRegressionPackets { get; init; }
    public long TimestampErrorPackets { get; init; }
    public long SilentPackets { get; init; }
    public ulong? FirstPacketDevicePositionFrames { get; init; }
    public ulong? FirstPacketQpcPosition100Nanoseconds { get; init; }
    public ulong? LastPacketDevicePositionFrames { get; init; }
    public ulong? LastPacketQpcPosition100Nanoseconds { get; init; }
    public double AveragePacketProcessingMilliseconds { get; init; }
    public double MaxPacketProcessingMilliseconds { get; init; }
    public double MaxBufferHoldMilliseconds { get; init; }
    public double MaxDecodeMilliseconds { get; init; }
    public double MaxWaveWriteMilliseconds { get; init; }
    public double MaxMeterAndProgressMilliseconds { get; init; }
    public long? CaptureThreadAllocatedBytes { get; init; }
    public double? CaptureThreadCpuMilliseconds { get; init; }
    public long PacketProcessingOverDevicePeriodCount { get; init; }
    public double? SharedDevicePeriodMilliseconds { get; init; }
    public double? ProcessCpuPercentOfMachineCapacity { get; init; }
    public double? ProcessGcPauseMilliseconds { get; init; }
    public int? Gen0Collections { get; init; }
    public int? Gen1Collections { get; init; }
    public int? Gen2Collections { get; init; }
    public int StreamStartCount { get; init; }
    public int StreamRestartCount { get; init; }
    public int DeviceInvalidationCount { get; init; }
    public int DeviceReconnectCount { get; init; }
    public int StreamFailureCount { get; init; }
    public int StopFailureCount { get; init; }
    public string? LastStopFailureHResult { get; init; }
    public string? LastStopFailureDescription { get; init; }
    public long? VerifiedDroppedFrames { get; init; }
    public long? VerifiedCaptureOverruns { get; init; }
    public long? VerifiedRenderUnderruns { get; init; }
    public IReadOnlyList<AudioCaptureAnomaly> Anomalies { get; init; } = [];
    public IReadOnlyList<AudioPacketTimingOutlier> TimingOutliers { get; init; } = [];
    public IReadOnlyList<AudioInitialPacketTiming> InitialPacketTimings { get; init; } = [];
}

/// <summary>Bounded first-64 polling packet processing observations; no callback or end-to-end latency.</summary>
public readonly record struct AudioInitialPacketTiming(
    long PacketIndex, long WavFrameOffset, double TotalMilliseconds,
    double MemoryOnlyDspMilliseconds, double MeterAndProgressMilliseconds);

public sealed record AudioCaptureAnomaly(
    long PacketIndex, long WavFrameOffset, ulong DevicePositionFrames,
    ulong QpcPosition100Nanoseconds, uint Flags, long PositionGapFrames);

public sealed record AudioPacketTimingOutlier(
    long PacketIndex, long WavFrameOffset, double TotalMilliseconds,
    double BufferHoldMilliseconds, double DecodeMilliseconds,
    double WaveWriteMilliseconds, double MeterAndProgressMilliseconds,
    double? ThreadCpuMilliseconds);

public sealed class AudioCaptureException : Exception
{
    public AudioCaptureException(string message, string? partialWavPath, Exception? inner = null)
        : base(message, inner) => PartialWavPath = partialWavPath;

    public string? PartialWavPath { get; }
    public AudioCaptureDiagnostics? Diagnostics { get; internal set; }
}

public interface IAudioCaptureService
{
    Task<AudioCaptureResult> CaptureAsync(
        string endpointId,
        string wavPath,
        TimeSpan maximumDuration,
        IProgress<AudioFrameSnapshot>? progress,
        CancellationToken cancellationToken);
}
