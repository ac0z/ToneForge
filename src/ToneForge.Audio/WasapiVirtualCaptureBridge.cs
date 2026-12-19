using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace ToneForge.Audio;

/// <summary>
/// Explicit, capture-only WASAPI shared stream into the memory-only virtual DSP/sink.
/// There is no render endpoint, WAV writer, loopback flag, or MIDI access in this path.
/// This polling prototype processes DSP on the capture worker; it is not a physical
/// real-time output implementation or an audio callback.
/// </summary>
public sealed class WasapiVirtualCaptureBridge
{
    public static readonly TimeSpan MaximumAllowedDuration = TimeSpan.FromMinutes(5);
    private const int DeviceInvalidated = unchecked((int)0x88890004);

    public Task<VirtualCaptureBridgeResult> RunAsync(string endpointId, TimeSpan maximumDuration,
        VirtualRealtimeAudioEngine engine, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
            throw new ArgumentException("An explicit capture endpoint ID is required.", nameof(endpointId));
        if (maximumDuration <= TimeSpan.Zero || maximumDuration > MaximumAllowedDuration)
            throw new ArgumentOutOfRangeException(nameof(maximumDuration), "Duration must be within (0, 5 minutes].");
        ArgumentNullException.ThrowIfNull(engine);
        if (!engine.TryReserveCaptureBridge())
            throw new InvalidOperationException("The virtual engine is already reserved, active, muted, or faulted.");

        // Never pass cancellation to Task.Run: the worker owns Stop and COM cleanup once it starts.
        try { return Task.Run(() => RunReservedWorker(endpointId, maximumDuration, engine, cancellationToken)); }
        catch
        {
            engine.AbandonCaptureBridgeReservation();
            throw;
        }
    }

    private static VirtualCaptureBridgeResult RunReservedWorker(string endpointId,
        TimeSpan maximumDuration, VirtualRealtimeAudioEngine engine, CancellationToken cancellationToken)
    {
        try { return RunWorker(endpointId, maximumDuration, engine, cancellationToken); }
        finally { engine.AbandonCaptureBridgeReservation(); }
    }

    private static VirtualCaptureBridgeResult RunWorker(string endpointId, TimeSpan maximumDuration,
        VirtualRealtimeAudioEngine engine, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var apartment = new ComApartment();
        AudioEndpointInfo? endpoint = WasapiEndpointCatalog.GetCaptureEndpoints()
            .FirstOrDefault(x => string.Equals(x.Id, endpointId, StringComparison.OrdinalIgnoreCase));
        if (endpoint is null || endpoint.State != CoreAudioNative.DeviceStateActive || endpoint.Error is not null)
            throw new ArgumentException("Selected endpoint is not an active, usable capture endpoint.", nameof(endpointId));

        IMMDeviceEnumeratorNative? enumerator = null;
        IMMDeviceNative? device = null;
        IAudioClientNative? audioClient = null;
        IAudioCaptureClientNative? captureClient = null;
        IntPtr formatPointer = IntPtr.Zero;
        bool streamStarted = false, virtualStarted = false;
        Exception? failure = null;
        VirtualCapturePump? pump = null;
        VirtualCapturePacketProbe? packetProbe = null;
        Stopwatch? watch = null;
        long framesReceived = 0, packetsReceived = 0, firstDiscontinuities = 0;
        long laterDiscontinuities = 0, positionGapPackets = 0;
        long maxFrames = 0;
        double? reportedLatencyMs = null;
        string? sourceMixFormat = null;
        VirtualCaptureStopReason reason = VirtualCaptureStopReason.DurationLimit;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            enumerator = (IMMDeviceEnumeratorNative)new MMDeviceEnumeratorCom();
            CoreAudioNative.Check(enumerator.GetDevice(endpointId, out device), "IMMDeviceEnumerator.GetDevice");
            CoreAudioNative.Check(device.GetState(out uint deviceState), "IMMDevice.GetState");
            if (deviceState != CoreAudioNative.DeviceStateActive)
                throw new IOException("The selected capture endpoint became inactive.");
            Guid clientId = CoreAudioNative.AudioClientId;
            CoreAudioNative.Check(device.Activate(ref clientId, CoreAudioNative.ClsCtxAll,
                IntPtr.Zero, out IntPtr rawClient), "IMMDevice.Activate(IAudioClient)");
            audioClient = ComObject.FromPointer<IAudioClientNative>(rawClient);
            CoreAudioNative.Check(audioClient.GetMixFormat(out formatPointer), "IAudioClient.GetMixFormat");
            WaveFormatDescriptor format = WaveFormatDescriptor.Read(formatPointer);
            sourceMixFormat = format.Description;
            if (!format.IsFloat32 || format.Channels != engine.Channels || format.SampleRate != engine.SampleRate ||
                format.BlockAlign != checked(format.Channels * 4))
                throw new NotSupportedException("The selected capture endpoint must match the virtual engine's interleaved float32 sample rate and channel count.");

            // One capture stream only. A fixed 100 ms endpoint buffer is requested; the actual
            // capacity is checked and preallocated before either stream is started.
            CoreAudioNative.Check(audioClient.Initialize(CoreAudioNative.SharedMode, 0,
                1_000_000, 0, formatPointer, IntPtr.Zero), "IAudioClient.Initialize(shared capture)");
            CoreAudioNative.Check(audioClient.GetBufferSize(out uint endpointBufferFrames), "IAudioClient.GetBufferSize");
            var packetBuffers = new CapturePacketBuffers(format, endpointBufferFrames);
            pump = new VirtualCapturePump(engine);
            packetProbe = new VirtualCapturePacketProbe(engine.Channels);
            int latencyResult = audioClient.GetStreamLatency(out long latency100ns);
            if (latencyResult >= 0) reportedLatencyMs = latency100ns / 10_000.0;
            Guid captureId = CoreAudioNative.AudioCaptureClientId;
            CoreAudioNative.Check(audioClient.GetService(ref captureId, out IntPtr rawCapture),
                "IAudioClient.GetService(IAudioCaptureClient)");
            captureClient = ComObject.FromPointer<IAudioCaptureClientNative>(rawCapture);

            cancellationToken.ThrowIfCancellationRequested();
            engine.StartReservedVirtualSession();
            virtualStarted = true;
            CoreAudioNative.Check(audioClient.Start(), "IAudioClient.Start(capture)");
            streamStarted = true;
            maxFrames = checked((long)Math.Ceiling(maximumDuration.TotalSeconds * engine.SampleRate));
            watch = Stopwatch.StartNew();
            bool havePreviousPosition = false;
            ulong expectedPosition = 0;
            while (!cancellationToken.IsCancellationRequested && watch.Elapsed < maximumDuration &&
                   framesReceived < maxFrames && engine.State == VirtualAudioEngineState.VirtualActive)
            {
                CoreAudioNative.Check(captureClient.GetNextPacketSize(out uint nextFrames),
                    "IAudioCaptureClient.GetNextPacketSize");
                if (nextFrames == 0)
                {
                    Thread.Sleep(5);
                    continue;
                }
                while (nextFrames > 0 && !cancellationToken.IsCancellationRequested &&
                       watch.Elapsed < maximumDuration && framesReceived < maxFrames &&
                       engine.State == VirtualAudioEngineState.VirtualActive)
                {
                    // Reject an oversized packet before acquiring it. No hot-path buffer growth.
                    packetBuffers.PreparePacket(nextFrames);
                    CoreAudioNative.Check(captureClient.GetBuffer(out IntPtr data, out uint frames,
                        out uint flags, out ulong devicePosition, out _), "IAudioCaptureClient.GetBuffer");
                    uint acceptedFrames;
                    bool silent;
                    try
                    {
                        if (frames == 0 || frames > endpointBufferFrames)
                            throw new InvalidDataException("Capture packet has an invalid frame count.");
                        if (packetsReceived > 0 && (flags & CoreAudioNative.BufferFlagsDiscontinuity) != 0)
                            laterDiscontinuities++;
                        if (havePreviousPosition && devicePosition != expectedPosition)
                            positionGapPackets++;
                        if (laterDiscontinuities > 0 || positionGapPackets > 0)
                            throw new InvalidDataException("Capture discontinuity or device-position gap; virtual session stopped.");
                        if (packetsReceived == 0 && (flags & CoreAudioNative.BufferFlagsDiscontinuity) != 0)
                            firstDiscontinuities++;
                        expectedPosition = checked(devicePosition + frames);
                        havePreviousPosition = true;
                        acceptedFrames = checked((uint)Math.Min(frames, maxFrames - framesReceived));
                        int bytes = packetBuffers.PreparePacket(acceptedFrames);
                        silent = (flags & CoreAudioNative.BufferFlagsSilent) != 0;
                        if (!silent && bytes > 0) Marshal.Copy(data, packetBuffers.RawBytes, 0, bytes);
                    }
                    finally
                    {
                        CoreAudioNative.Check(captureClient.ReleaseBuffer(frames), "IAudioCaptureClient.ReleaseBuffer");
                    }
                    // Decode and virtual DSP only after the driver packet has been released.
                    Span<float> samples = packetBuffers.DecodePrepared(silent);
                    packetProbe.Observe(frames, acceptedFrames, flags, devicePosition, samples);
                    framesReceived += acceptedFrames;
                    packetsReceived++;
                    if (!pump.Feed(samples)) break;
                    CoreAudioNative.Check(captureClient.GetNextPacketSize(out nextFrames),
                        "IAudioCaptureClient.GetNextPacketSize");
                }
            }
            watch.Stop();
            reason = cancellationToken.IsCancellationRequested ? VirtualCaptureStopReason.Cancelled :
                engine.State != VirtualAudioEngineState.VirtualActive ? VirtualCaptureStopReason.SafetyMuted :
                VirtualCaptureStopReason.DurationLimit;
        }
        catch (Exception exception)
        {
            failure = exception;
            exception.Data["FramesReceived"] = framesReceived;
            exception.Data["PacketsReceived"] = packetsReceived;
            exception.Data["RawInputSamples"] = pump?.RawInputSamples ?? 0;
            exception.Data["RawInputPeak"] = pump?.RawInputPeak ?? 0;
            exception.Data["RawInputRms"] = pump?.RawInputRms ?? 0;
            exception.Data["FirstPacketDiscontinuities"] = firstDiscontinuities;
            exception.Data["LaterPacketDiscontinuities"] = laterDiscontinuities;
            exception.Data["DevicePositionGapPackets"] = positionGapPackets;
            exception.Data["SilentFlagPackets"] = packetProbe?.SilentFlagPackets ?? 0;
            exception.Data["NonSilentPackets"] = packetProbe?.NonSilentPackets ?? 0;
            exception.Data["InitialPackets"] = packetProbe?.InitialPackets() ?? [];
            if (virtualStarted)
            {
                if (exception is COMException { HResult: DeviceInvalidated }) engine.DeviceDisconnected();
                else engine.EmergencyMute();
            }
        }
        finally
        {
            watch?.Stop();
            if (streamStarted && audioClient is not null)
            {
                CaptureStopFailure? stopFailure = CaptureStopGuard.TryStop(audioClient.Stop);
                if (stopFailure is CaptureStopFailure stopError)
                {
                    engine.EmergencyMute();
                    if (failure is null) failure = new IOException(stopError.Description);
                    else
                        failure.Data["StopFailure"] = stopError.Description;
                }
            }
            if (virtualStarted) engine.EmergencyMute();
            Release(captureClient);
            if (formatPointer != IntPtr.Zero) Marshal.FreeCoTaskMem(formatPointer);
            Release(audioClient);
            Release(device);
            Release(enumerator);
        }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        if (pump is null || watch is null) throw new InvalidOperationException("Capture bridge did not initialize.");
        return new VirtualCaptureBridgeResult
        {
            EndpointId = endpointId,
            EndpointName = endpoint.Name,
            SampleRate = engine.SampleRate,
            Channels = engine.Channels,
            SourceMixFormat = sourceMixFormat ?? "Unknown",
            FramesReceived = framesReceived,
            PacketsReceived = packetsReceived,
            CompleteBlocks = pump.CompleteBlocks,
            TailFramesDiscarded = pump.PendingFrames,
            FirstPacketDiscontinuities = firstDiscontinuities,
            LaterPacketDiscontinuities = laterDiscontinuities,
            DevicePositionGapPackets = positionGapPackets,
            Elapsed = watch.Elapsed,
            StopReason = reason,
            ApiReportedCaptureLatencyMilliseconds = reportedLatencyMs,
            VirtualSinkSamples = pump.Sink.SamplesConsumed,
            VirtualSinkPeak = pump.Sink.Peak,
            VirtualSinkRms = pump.Sink.Rms,
            RawInputSamples = pump.RawInputSamples,
            RawInputPeak = pump.RawInputPeak,
            RawInputRms = pump.RawInputRms,
            SilentFlagPackets = packetProbe?.SilentFlagPackets ?? 0,
            NonSilentPackets = packetProbe?.NonSilentPackets ?? 0,
            InitialPackets = packetProbe?.InitialPackets() ?? [],
            VirtualEngine = engine.Snapshot()
        };
    }

    private static void Release(object? value)
    {
        try { ComObject.Release(value); }
        catch (Exception ex)
        {
            try { Trace.TraceWarning("Capture bridge COM release failed: " + ex.Message); }
            catch { /* Cleanup diagnostics cannot replace the first failure. */ }
        }
    }
}

public enum VirtualCaptureStopReason { DurationLimit, Cancelled, SafetyMuted }

/// <summary>Capture and virtual-sink observations only; no physical output or round-trip latency.</summary>
public sealed record VirtualCaptureBridgeResult
{
    public required string EndpointId { get; init; }
    public required string EndpointName { get; init; }
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public string SourceMixFormat { get; init; } = "Unknown";
    public long FramesReceived { get; init; }
    public long PacketsReceived { get; init; }
    public long CompleteBlocks { get; init; }
    public int TailFramesDiscarded { get; init; }
    public long FirstPacketDiscontinuities { get; init; }
    public long LaterPacketDiscontinuities { get; init; }
    public long DevicePositionGapPackets { get; init; }
    public TimeSpan Elapsed { get; init; }
    public VirtualCaptureStopReason StopReason { get; init; }
    public double? ApiReportedCaptureLatencyMilliseconds { get; init; }
    public long VirtualSinkSamples { get; init; }
    public float VirtualSinkPeak { get; init; }
    public double VirtualSinkRms { get; init; }
    public long RawInputSamples { get; init; }
    public float RawInputPeak { get; init; }
    public double RawInputRms { get; init; }
    public long SilentFlagPackets { get; init; }
    public long NonSilentPackets { get; init; }
    public IReadOnlyList<VirtualCaptureInitialPacket> InitialPackets { get; init; } = [];
    public VirtualAudioEngineSnapshot VirtualEngine { get; init; } = new();
}

public readonly record struct VirtualCaptureInitialPacket(long PacketIndex, uint Frames,
    uint AcceptedFrames, uint Flags, bool SilentFlag, ulong DevicePositionFrames,
    float RawPeak, double RawRms);

/// <summary>
/// Fixed-capacity packet-flag and input-level probe. Observe allocates nothing; only the
/// post-session InitialPackets snapshot copies at most 16 value records.
/// </summary>
public sealed class VirtualCapturePacketProbe
{
    public const int InitialCapacity = 16;
    private const uint SilentFlag = 0x2;
    private readonly int _channels;
    private readonly VirtualCaptureInitialPacket[] _initial = new VirtualCaptureInitialPacket[InitialCapacity];
    private long _packets;
    private long _silentFlagPackets;

    public VirtualCapturePacketProbe(int channels)
    {
        if (channels is < 1 or > 8) throw new ArgumentOutOfRangeException(nameof(channels));
        _channels = channels;
    }

    public long Packets => _packets;
    public long SilentFlagPackets => _silentFlagPackets;
    public long NonSilentPackets => _packets - _silentFlagPackets;

    public void Observe(uint frames, uint acceptedFrames, uint flags, ulong devicePosition,
        ReadOnlySpan<float> samples)
    {
        if (frames == 0 || acceptedFrames == 0 || acceptedFrames > frames ||
            samples.Length != checked((int)(acceptedFrames * _channels)))
            throw new ArgumentException("Packet frames and interleaved samples do not match.", nameof(samples));
        double sumSquares = 0;
        float peak = 0;
        foreach (float sample in samples)
        {
            if (!float.IsFinite(sample)) throw new InvalidDataException("Non-finite capture sample in packet probe.");
            sumSquares += (double)sample * sample;
            peak = Math.Max(peak, Math.Abs(sample));
        }
        long packetIndex = _packets;
        bool silent = (flags & SilentFlag) != 0;
        if (silent) _silentFlagPackets++;
        _packets++;
        if (packetIndex < InitialCapacity)
            _initial[checked((int)packetIndex)] = new VirtualCaptureInitialPacket(packetIndex,
                frames, acceptedFrames, flags, silent, devicePosition, peak,
                Math.Sqrt(sumSquares / samples.Length));
    }

    public VirtualCaptureInitialPacket[] InitialPackets() =>
        _initial.AsSpan(0, checked((int)Math.Min(_packets, InitialCapacity))).ToArray();
}

/// <summary>
/// Allocation-free bounded frame assembler for arbitrary float32 packet sizes. This prototype
/// processes DSP and consumes its virtual output on the producer thread, so frame-time values
/// are synthetic sequence positions, not observed physical latency or independent DSP scheduling.
/// </summary>
public sealed class VirtualCapturePump
{
    private readonly VirtualRealtimeAudioEngine _engine;
    private readonly float[] _block;
    private int _pendingFrames;
    private long _completeBlocks;
    private long _rawInputSamples;
    private double _rawInputSumSquares;
    private float _rawInputPeak;

    public VirtualCapturePump(VirtualRealtimeAudioEngine engine)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _block = new float[engine.BlockSamples];
        Sink = new VirtualAudioSink(engine);
    }

    public VirtualAudioSink Sink { get; }
    public int PendingFrames => _pendingFrames;
    public long CompleteBlocks => _completeBlocks;
    public long RawInputSamples => _rawInputSamples;
    public float RawInputPeak => _rawInputPeak;
    public double RawInputRms => _rawInputSamples == 0 ? 0 : Math.Sqrt(_rawInputSumSquares / _rawInputSamples);

    public bool Feed(ReadOnlySpan<float> interleavedSamples)
    {
        if (interleavedSamples.Length % _engine.Channels != 0)
            throw new ArgumentException("Capture samples must contain complete interleaved frames.", nameof(interleavedSamples));
        if (_engine.State != VirtualAudioEngineState.VirtualActive) return false;
        foreach (float sample in interleavedSamples)
        {
            if (!float.IsFinite(sample))
            {
                _engine.EmergencyMute();
                throw new InvalidDataException("Capture packet contains a non-finite float sample.");
            }
            _rawInputSumSquares += (double)sample * sample;
            _rawInputPeak = Math.Max(_rawInputPeak, Math.Abs(sample));
            _rawInputSamples++;
        }
        int readFrames = 0;
        int inputFrames = interleavedSamples.Length / _engine.Channels;
        while (readFrames < inputFrames)
        {
            int takeFrames = Math.Min(inputFrames - readFrames, _engine.BlockFrames - _pendingFrames);
            interleavedSamples.Slice(readFrames * _engine.Channels, takeFrames * _engine.Channels)
                .CopyTo(_block.AsSpan(_pendingFrames * _engine.Channels));
            readFrames += takeFrames;
            _pendingFrames += takeFrames;
            if (_pendingFrames != _engine.BlockFrames) continue;
            long frameTime = checked(_completeBlocks * _engine.BlockFrames);
            if (!_engine.SubmitCapture(_block, frameTime) ||
                !_engine.ProcessNext(frameTime) || !Sink.Consume(frameTime))
                return false;
            _completeBlocks++;
            _pendingFrames = 0;
        }
        return true;
    }
}
