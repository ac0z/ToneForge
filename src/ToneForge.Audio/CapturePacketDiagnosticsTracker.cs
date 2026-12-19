namespace ToneForge.Audio;

/// <summary>
/// Pure packet timeline collector. Position gaps are evidence of an irregular capture timeline,
/// not a certified count of lost audio frames. Bounded anomaly storage keeps long sessions small.
/// </summary>
internal sealed class CapturePacketDiagnosticsTracker(uint bufferFrames, int sampleRate, double? devicePeriodMilliseconds)
{
    private const int MaximumAnomalies = 64;
    private const int InitialPacketLimit = 64;
    private const uint TimestampErrorFlag = 0x4;
    private readonly List<AudioCaptureAnomaly> _anomalies = [];
    private readonly List<AudioPacketTimingOutlier> _timingOutliers = [];
    private readonly AudioInitialPacketTiming[] _initialPacketTimings = new AudioInitialPacketTiming[InitialPacketLimit];
    private int _initialPacketCount;
    private readonly AudioTimingDistributionAccumulator _processingTiming = new();
    private readonly AudioTimingDistributionAccumulator _interarrivalTiming = new();
    private readonly AudioTimingDistributionAccumulator _bufferHoldTiming = new();
    private readonly AudioTimingDistributionAccumulator _decodeTiming = new();
    private readonly AudioTimingDistributionAccumulator _waveWriteTiming = new();
    private readonly AudioTimingDistributionAccumulator _meterTiming = new();
    private readonly AudioTimingDistributionAccumulator _memoryDspTiming = new();
    private readonly AudioTimingDistributionAccumulator _pollingSleepOvershootTiming = new();
    private ulong? _previousDevicePosition;
    private uint _previousPacketFrames;
    private ulong? _firstDevicePosition;
    private ulong? _firstQpcPosition;
    private ulong? _lastQpcPosition;
    private double _processingMilliseconds;
    private double _maximumProcessingMilliseconds;
    private double _maximumBufferHoldMilliseconds;
    private double _maximumDecodeMilliseconds;
    private double _maximumWaveWriteMilliseconds;
    private double _maximumMeterAndProgressMilliseconds;
    private double? _streamStartCallDurationMilliseconds;
    private double? _firstPacketAfterStartMilliseconds;
    private AudioCaptureVariant _captureVariant = new();

    internal long PacketCount { get; private set; }
    internal long EmptyPollCount { get; private set; }
    internal int MaxPacketsPerDrain { get; private set; }
    internal uint MaxNextPacketFrames { get; private set; }
    internal long FirstPacketDiscontinuityCount { get; private set; }
    internal long LaterDiscontinuityCount { get; private set; }
    internal long PositionGapFrames { get; private set; }
    internal long PositionRegressionPackets { get; private set; }
    internal long TimestampErrorPackets { get; private set; }
    internal long SilentPackets { get; private set; }
    internal long PacketProcessingOverDevicePeriodCount { get; private set; }
    internal long MemoryOnlyDspOverPacketDurationCount { get; private set; }
    internal int StreamStartCount { get; private set; }
    internal int StreamFailureCount { get; private set; }
    internal int StopFailureCount { get; private set; }
    internal string? LastStopFailureHResult { get; private set; }
    internal string? LastStopFailureDescription { get; private set; }
    internal int DeviceInvalidationCount { get; private set; }

    internal void ObserveNextPacket(uint frames)
    {
        if (frames > 0) MaxNextPacketFrames = Math.Max(MaxNextPacketFrames, frames);
    }

    internal void ObserveEmptyPoll() => EmptyPollCount++;

    internal void ObserveDrain(int packetCount) => MaxPacketsPerDrain = Math.Max(MaxPacketsPerDrain, packetCount);

    internal void SetCaptureVariant(AudioCaptureVariant variant) => _captureVariant = variant;

    internal void ObserveStart(double? callDurationMilliseconds = null)
    {
        if (callDurationMilliseconds is double value && (!double.IsFinite(value) || value < 0))
            throw new ArgumentOutOfRangeException(nameof(callDurationMilliseconds));
        StreamStartCount++;
        _streamStartCallDurationMilliseconds = callDurationMilliseconds;
    }

    internal void ObserveFirstPacketAfterStart(double elapsedMilliseconds)
    {
        if (!double.IsFinite(elapsedMilliseconds) || elapsedMilliseconds < 0)
            throw new ArgumentOutOfRangeException(nameof(elapsedMilliseconds));
        _firstPacketAfterStartMilliseconds ??= elapsedMilliseconds;
    }

    internal void ObserveInterpacketInterval(double elapsedMilliseconds) => _interarrivalTiming.Observe(elapsedMilliseconds);

    internal void ObservePollingSleep(double actualMilliseconds, double requestedMilliseconds)
    {
        if (!double.IsFinite(requestedMilliseconds) || requestedMilliseconds < 0)
            throw new ArgumentOutOfRangeException(nameof(requestedMilliseconds));
        _pollingSleepOvershootTiming.Observe(Math.Max(0, actualMilliseconds - requestedMilliseconds));
    }

    internal void ObserveFailure(Exception exception)
    {
        StreamFailureCount++;
        // AUDCLNT_E_DEVICE_INVALIDATED. Other HRESULTs are preserved in the exception,
        // but should not be mislabeled as a physical disconnect.
        if (exception.HResult == unchecked((int)0x88890004)) DeviceInvalidationCount++;
    }

    internal void ObserveStopFailure(CaptureStopFailure failure)
    {
        StopFailureCount++;
        LastStopFailureHResult = $"0x{failure.HResult:X8}";
        LastStopFailureDescription = failure.Description;
    }

    internal void ObservePacket(uint frames, uint flags, ulong devicePosition, ulong qpcPosition100ns, long wavFrameOffset)
    {
        if (frames == 0) throw new ArgumentOutOfRangeException(nameof(frames));
        if (wavFrameOffset < 0) throw new ArgumentOutOfRangeException(nameof(wavFrameOffset));
        long gap = 0;
        if (_previousDevicePosition is ulong previous)
        {
            ulong expected = previous + _previousPacketFrames;
            if (expected < previous || devicePosition < expected)
                PositionRegressionPackets++;
            else if (devicePosition > expected)
            {
                ulong unsignedGap = devicePosition - expected;
                gap = (long)Math.Min(unsignedGap, (ulong)long.MaxValue);
                PositionGapFrames = gap > long.MaxValue - PositionGapFrames
                    ? long.MaxValue : PositionGapFrames + gap;
            }
        }
        if ((flags & CoreAudioNative.BufferFlagsDiscontinuity) != 0)
        {
            if (PacketCount == 0) FirstPacketDiscontinuityCount++;
            else LaterDiscontinuityCount++;
        }
        if ((flags & TimestampErrorFlag) != 0) TimestampErrorPackets++;
        if ((flags & CoreAudioNative.BufferFlagsSilent) != 0) SilentPackets++;
        if ((flags != 0 || gap != 0) && _anomalies.Count < MaximumAnomalies)
            _anomalies.Add(new AudioCaptureAnomaly(PacketCount, wavFrameOffset,
                devicePosition, qpcPosition100ns, flags, gap));
        _firstDevicePosition ??= devicePosition;
        _firstQpcPosition ??= qpcPosition100ns;
        _lastQpcPosition = qpcPosition100ns;
        PacketCount++;
        _previousDevicePosition = devicePosition;
        _previousPacketFrames = frames;
    }

    internal void ObservePacketProcessing(double milliseconds, double bufferHoldMilliseconds,
        double decodeMilliseconds = 0, double waveWriteMilliseconds = 0,
        double meterAndProgressMilliseconds = 0, long wavFrameOffset = 0,
        double? threadCpuMilliseconds = null, double memoryOnlyDspMilliseconds = 0,
        double packetAudioDurationMilliseconds = 0)
    {
        if (milliseconds < 0 || bufferHoldMilliseconds < 0 || decodeMilliseconds < 0 ||
            waveWriteMilliseconds < 0 || meterAndProgressMilliseconds < 0 ||
            memoryOnlyDspMilliseconds < 0 || packetAudioDurationMilliseconds < 0 || wavFrameOffset < 0 ||
            !double.IsFinite(milliseconds) || !double.IsFinite(bufferHoldMilliseconds) ||
            !double.IsFinite(decodeMilliseconds) || !double.IsFinite(waveWriteMilliseconds) ||
            !double.IsFinite(meterAndProgressMilliseconds) || !double.IsFinite(memoryOnlyDspMilliseconds) ||
            !double.IsFinite(packetAudioDurationMilliseconds) ||
            (threadCpuMilliseconds.HasValue && (!double.IsFinite(threadCpuMilliseconds.Value) || threadCpuMilliseconds < 0)))
            throw new ArgumentOutOfRangeException(nameof(milliseconds));
        _processingMilliseconds += milliseconds;
        _processingTiming.Observe(milliseconds);
        _bufferHoldTiming.Observe(bufferHoldMilliseconds);
        _decodeTiming.Observe(decodeMilliseconds);
        _waveWriteTiming.Observe(waveWriteMilliseconds);
        _meterTiming.Observe(meterAndProgressMilliseconds);
        if (_captureVariant.MemoryOnlyDsp)
        {
            _memoryDspTiming.Observe(memoryOnlyDspMilliseconds);
            if (packetAudioDurationMilliseconds > 0 && memoryOnlyDspMilliseconds > packetAudioDurationMilliseconds)
                MemoryOnlyDspOverPacketDurationCount++;
        }
        if (PacketCount > 0 && _initialPacketCount < _initialPacketTimings.Length)
            _initialPacketTimings[_initialPacketCount++] = new AudioInitialPacketTiming(
                PacketCount - 1, wavFrameOffset, milliseconds,
                memoryOnlyDspMilliseconds, meterAndProgressMilliseconds);
        _maximumProcessingMilliseconds = Math.Max(_maximumProcessingMilliseconds, milliseconds);
        _maximumBufferHoldMilliseconds = Math.Max(_maximumBufferHoldMilliseconds, bufferHoldMilliseconds);
        _maximumDecodeMilliseconds = Math.Max(_maximumDecodeMilliseconds, decodeMilliseconds);
        _maximumWaveWriteMilliseconds = Math.Max(_maximumWaveWriteMilliseconds, waveWriteMilliseconds);
        _maximumMeterAndProgressMilliseconds = Math.Max(_maximumMeterAndProgressMilliseconds, meterAndProgressMilliseconds);
        if (devicePeriodMilliseconds is > 0 && milliseconds > devicePeriodMilliseconds)
        {
            PacketProcessingOverDevicePeriodCount++;
            if (_timingOutliers.Count < MaximumAnomalies)
                _timingOutliers.Add(new AudioPacketTimingOutlier(PacketCount - 1, wavFrameOffset,
                    milliseconds, bufferHoldMilliseconds, decodeMilliseconds,
                    waveWriteMilliseconds, meterAndProgressMilliseconds, threadCpuMilliseconds));
        }
    }

    internal AudioCaptureDiagnostics Snapshot(
        double? processCpuPercentOfMachineCapacity = null, double? processGcPauseMilliseconds = null,
        int? gen0Collections = null, int? gen1Collections = null, int? gen2Collections = null,
        long? captureThreadAllocatedBytes = null, double? captureThreadCpuMilliseconds = null)
        => new()
        {
            EndpointBufferFrames = bufferFrames,
            EndpointBufferMilliseconds = sampleRate > 0 ? 1000.0 * bufferFrames / sampleRate : null,
            PacketCount = PacketCount,
            CaptureVariant = _captureVariant,
            PacketProcessingTimingMilliseconds = _processingTiming.Snapshot(),
            PacketInterarrivalTimingMilliseconds = _interarrivalTiming.Snapshot(),
            BufferHoldTimingMilliseconds = _bufferHoldTiming.Snapshot(),
            DecodeTimingMilliseconds = _decodeTiming.Snapshot(),
            WaveWriteTimingMilliseconds = _waveWriteTiming.Snapshot(),
            MeterAndProgressTimingMilliseconds = _meterTiming.Snapshot(),
            MemoryOnlyDspTimingMilliseconds = _memoryDspTiming.Snapshot(),
            MemoryOnlyDspOverPacketDurationCount = MemoryOnlyDspOverPacketDurationCount,
            PollingSleepOvershootTimingMilliseconds = _pollingSleepOvershootTiming.Snapshot(),
            StreamStartCallDurationMilliseconds = _streamStartCallDurationMilliseconds,
            FirstPacketAfterStartMilliseconds = _firstPacketAfterStartMilliseconds,
            EmptyPollCount = EmptyPollCount,
            MaxPacketsPerDrain = MaxPacketsPerDrain,
            MaxNextPacketFrames = MaxNextPacketFrames,
            // In shared capture this is the *next packet*, not total endpoint queue occupancy.
            MaxNextPacketPercentOfBuffer = bufferFrames > 0 ? 100.0 * MaxNextPacketFrames / bufferFrames : null,
            FirstPacketDiscontinuityCount = FirstPacketDiscontinuityCount,
            LaterDiscontinuityCount = LaterDiscontinuityCount,
            PositionGapFrames = PositionGapFrames,
            PositionRegressionPackets = PositionRegressionPackets,
            TimestampErrorPackets = TimestampErrorPackets,
            SilentPackets = SilentPackets,
            FirstPacketDevicePositionFrames = _firstDevicePosition,
            FirstPacketQpcPosition100Nanoseconds = _firstQpcPosition,
            LastPacketDevicePositionFrames = _previousDevicePosition,
            LastPacketQpcPosition100Nanoseconds = _lastQpcPosition,
            AveragePacketProcessingMilliseconds = PacketCount > 0 ? _processingMilliseconds / PacketCount : 0,
            MaxPacketProcessingMilliseconds = _maximumProcessingMilliseconds,
            MaxBufferHoldMilliseconds = _maximumBufferHoldMilliseconds,
            MaxDecodeMilliseconds = _maximumDecodeMilliseconds,
            MaxWaveWriteMilliseconds = _maximumWaveWriteMilliseconds,
            MaxMeterAndProgressMilliseconds = _maximumMeterAndProgressMilliseconds,
            CaptureThreadAllocatedBytes = captureThreadAllocatedBytes,
            CaptureThreadCpuMilliseconds = captureThreadCpuMilliseconds,
            PacketProcessingOverDevicePeriodCount = PacketProcessingOverDevicePeriodCount,
            SharedDevicePeriodMilliseconds = devicePeriodMilliseconds,
            ProcessCpuPercentOfMachineCapacity = processCpuPercentOfMachineCapacity,
            ProcessGcPauseMilliseconds = processGcPauseMilliseconds,
            Gen0Collections = gen0Collections,
            Gen1Collections = gen1Collections,
            Gen2Collections = gen2Collections,
            StreamStartCount = StreamStartCount,
            StreamRestartCount = 0,
            DeviceInvalidationCount = DeviceInvalidationCount,
            DeviceReconnectCount = 0,
            StreamFailureCount = StreamFailureCount,
            StopFailureCount = StopFailureCount,
            LastStopFailureHResult = LastStopFailureHResult,
            LastStopFailureDescription = LastStopFailureDescription,
            // WASAPI shared capture offers discontinuity/position hints, not verified loss/xrun counters.
            VerifiedDroppedFrames = null,
            VerifiedCaptureOverruns = null,
            VerifiedRenderUnderruns = null,
            Anomalies = _anomalies.ToArray(),
            TimingOutliers = _timingOutliers.ToArray(),
            InitialPacketTimings = _initialPacketTimings.AsSpan(0, _initialPacketCount).ToArray()
        };
}
