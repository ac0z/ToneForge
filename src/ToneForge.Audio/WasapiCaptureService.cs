using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ToneForge.Audio;

/// <summary>
/// Captures from a selected MMDevice capture endpoint in WASAPI shared mode.
/// It never initializes a render endpoint and never uses loopback or exclusive mode.
/// </summary>
public sealed class WasapiCaptureService : IAudioCaptureService
{
    public static readonly TimeSpan MaximumAllowedDuration = TimeSpan.FromMinutes(5);
    private readonly CaptureExperimentOptions _options;

    public WasapiCaptureService(CaptureExperimentOptions? options = null)
    {
        _options = options ?? new CaptureExperimentOptions();
        _options.Validate();
    }

    public Task<AudioCaptureResult> CaptureAsync(
        string endpointId, string wavPath, TimeSpan maximumDuration,
        IProgress<AudioFrameSnapshot>? progress, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(endpointId)) throw new ArgumentException("A selected capture endpoint ID is required.", nameof(endpointId));
        if (string.IsNullOrWhiteSpace(wavPath)) throw new ArgumentException("A WAV output path is required.", nameof(wavPath));
        if (!string.Equals(Path.GetExtension(wavPath), ".wav", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Output path must end in .wav.", nameof(wavPath));
        if (maximumDuration <= TimeSpan.Zero || maximumDuration > MaximumAllowedDuration)
            throw new ArgumentOutOfRangeException(nameof(maximumDuration), "Duration must be within (0, 5 minutes].");
        string fullPath = Path.GetFullPath(wavPath);
        if (File.Exists(fullPath)) throw new IOException("WAV output already exists; an existing recording will not be overwritten.");

        // The stream is owned by one MTA worker. Do not pass cancellation into Task.Run: a pre-cancelled
        // task would skip WAV finalization. The worker checks cancellation before and during capture.
        return Task.Run(() => CaptureWorker(endpointId, fullPath, maximumDuration, progress, cancellationToken));
    }

    internal static AudioEndpointInfo RequireActiveCaptureEndpoint(
        IReadOnlyList<AudioEndpointInfo> endpoints, string endpointId)
    {
        AudioEndpointInfo? endpoint = endpoints.FirstOrDefault(x =>
            x.Direction == "Capture" && x.State == CoreAudioNative.DeviceStateActive &&
            string.Equals(x.Id, endpointId, StringComparison.OrdinalIgnoreCase));
        if (endpoint is null) throw new ArgumentException("Selected endpoint is not an active capture endpoint.", nameof(endpointId));
        if (endpoint.Error is not null) throw new InvalidOperationException(endpoint.Error);
        return endpoint;
    }

    private AudioCaptureResult CaptureWorker(
        string endpointId, string wavPath, TimeSpan maximumDuration,
        IProgress<AudioFrameSnapshot>? progress, CancellationToken cancellationToken)
    {
        using var apartment = new ComApartment();
        AudioEndpointInfo endpoint = RequireActiveCaptureEndpoint(
            WasapiEndpointCatalog.GetCaptureEndpoints(), endpointId);

        var enumerator = (IMMDeviceEnumeratorNative)new MMDeviceEnumeratorCom();
        IMMDeviceNative? device = null;
        IAudioClientNative? audioClient = null;
        IAudioCaptureClientNative? captureClient = null;
        IntPtr mixFormatPtr = IntPtr.Zero;
        bool started = false;
        bool waveCreated = false;
        AudioCaptureException? captureFailure = null;
        CapturePacketDiagnosticsTracker? diagnostics = null;
        try
        {
            CoreAudioNative.Check(enumerator.GetDevice(endpointId, out device), "IMMDeviceEnumerator.GetDevice");
            Guid clientId = CoreAudioNative.AudioClientId;
            CoreAudioNative.Check(device.Activate(ref clientId, CoreAudioNative.ClsCtxAll, IntPtr.Zero, out IntPtr rawClient), "IMMDevice.Activate(IAudioClient)");
            audioClient = ComObject.FromPointer<IAudioClientNative>(rawClient);
            CoreAudioNative.Check(audioClient.GetMixFormat(out mixFormatPtr), "IAudioClient.GetMixFormat");
            var format = WaveFormatDescriptor.Read(mixFormatPtr);
            if (!format.IsFloat32 && !(format.IsPcm && format.BitsPerSample is 16 or 24 or 32))
                throw new NotSupportedException($"Capture mix format not supported: {format.Description}");
            if (format.SampleRate is < 8000 or > 192000 || format.Channels is < 1 or > 8)
                throw new NotSupportedException("Capture channel count or sample rate outside bounded WAV limits.");
            if (format.BlockAlign != format.Channels * format.BitsPerSample / 8)
                throw new InvalidDataException("Capture mix format has an invalid block alignment.");

            // Exactly one shared-mode capture stream, no loopback/render flags.
            CoreAudioNative.Check(audioClient.Initialize(CoreAudioNative.SharedMode, 0,
                checked((long)Math.Round(_options.RequestedEndpointBufferMilliseconds * 10_000)), 0,
                mixFormatPtr, IntPtr.Zero), "IAudioClient.Initialize(shared capture)");
            CoreAudioNative.Check(audioClient.GetBufferSize(out uint endpointBufferFrames), "IAudioClient.GetBufferSize");
            diagnostics = new CapturePacketDiagnosticsTracker(endpointBufferFrames,
                checked((int)format.SampleRate), endpoint.DevicePeriodMilliseconds);
            diagnostics.SetCaptureVariant(_options.Describe());
            int latencyHr = audioClient.GetStreamLatency(out long latency100ns);
            double? streamLatencyMs = latencyHr >= 0 ? latency100ns / 10000.0 : null;
            // Driver report only; it is not a measured input/output or round-trip latency.
            Guid captureId = CoreAudioNative.AudioCaptureClientId;
            CoreAudioNative.Check(audioClient.GetService(ref captureId, out IntPtr rawCapture), "IAudioClient.GetService(IAudioCaptureClient)");
            captureClient = ComObject.FromPointer<IAudioCaptureClientNative>(rawCapture);

            using var writer = new FloatWaveWriter(wavPath, checked((int)format.SampleRate), format.Channels);
            waveCreated = true;
            var channelSquares = new double[format.Channels];
            var channelPeaks = new float[format.Channels];
            var channelClipped = new long[format.Channels];
            var packetBuffers = new CapturePacketBuffers(format, endpointBufferFrames);
            if (_options.PrewarmMeter && _options.EnableMetering &&
                _options.MeterMode == CaptureMeterMode.Optimized)
                CaptureMeter.WarmUp(format.Channels);
            // Both disposable warmup and fresh chain creation finish before IAudioClient.Start.
            IAudioMemoryProcessor? memoryProcessor = CaptureMemoryProcessorPreparation.Prepare(
                _options.MemoryOnlyDspFactory, checked((int)format.SampleRate), format.Channels,
                checked((int)endpointBufferFrames), _options.PrewarmMemoryOnlyDsp);
            float[]? memoryScratch = memoryProcessor is null ? null :
                new float[checked((int)endpointBufferFrames * format.Channels)];
            DateTimeOffset startedAt = DateTimeOffset.UtcNow;
            using var process = Process.GetCurrentProcess();
            TimeSpan processCpuAtStart = process.TotalProcessorTime;
            TimeSpan gcPauseAtStart = GC.GetTotalPauseDuration();
            int gen0AtStart = GC.CollectionCount(0), gen1AtStart = GC.CollectionCount(1), gen2AtStart = GC.CollectionCount(2);
            long threadAllocatedAtStart = GC.GetAllocatedBytesForCurrentThread();
            long? threadCpuAtStart = WindowsThreadCpuClock.Read100NanosecondUnits();
            long? streamStartedTicks = null;
            if (!cancellationToken.IsCancellationRequested)
            {
                long startCallTicks = Stopwatch.GetTimestamp();
                CoreAudioNative.Check(audioClient.Start(), "IAudioClient.Start(capture)");
                streamStartedTicks = Stopwatch.GetTimestamp();
                started = true;
                diagnostics.ObserveStart(Stopwatch.GetElapsedTime(startCallTicks, streamStartedTicks.Value).TotalMilliseconds);
            }
            long maxFrames = checked((long)Math.Ceiling(maximumDuration.TotalSeconds * format.SampleRate));
            var watch = Stopwatch.StartNew();
            long? previousPacketStartTicks = null;
            while (!cancellationToken.IsCancellationRequested && watch.Elapsed < maximumDuration && writer.FramesWritten < maxFrames)
            {
                CoreAudioNative.Check(captureClient.GetNextPacketSize(out uint packetFrames), "IAudioCaptureClient.GetNextPacketSize");
                diagnostics.ObserveNextPacket(packetFrames);
                if (packetFrames == 0)
                {
                    diagnostics.ObserveEmptyPoll();
                    long sleepStartTicks = Stopwatch.GetTimestamp();
                    Thread.Sleep(5);
                    diagnostics.ObservePollingSleep(Stopwatch.GetElapsedTime(sleepStartTicks).TotalMilliseconds, 5);
                    continue;
                }
                int packetsInDrain = 0;
                while (packetFrames > 0 && writer.FramesWritten < maxFrames &&
                       !cancellationToken.IsCancellationRequested && watch.Elapsed < maximumDuration)
                {
                    long packetStartTicks = Stopwatch.GetTimestamp();
                    // Reject a nonconforming packet before acquiring it. All storage was allocated
                    // before Start, so processing a normal packet cannot grow either buffer.
                    packetBuffers.PreparePacket(packetFrames);
                    if (previousPacketStartTicks is long previous)
                        diagnostics.ObserveInterpacketInterval(
                            Stopwatch.GetElapsedTime(previous, packetStartTicks).TotalMilliseconds);
                    else if (streamStartedTicks is long startedTicks)
                        diagnostics.ObserveFirstPacketAfterStart(
                            Stopwatch.GetElapsedTime(startedTicks, packetStartTicks).TotalMilliseconds);
                    previousPacketStartTicks = packetStartTicks;
                    long? packetThreadCpuAtStart = WindowsThreadCpuClock.Read100NanosecondUnits();
                    CoreAudioNative.Check(captureClient.GetBuffer(out IntPtr data, out uint frames, out uint flags,
                        out ulong devicePosition, out ulong qpcPosition), "IAudioCaptureClient.GetBuffer");
                    uint framesToWrite;
                    bool silent;
                    long bufferReleasedTicks;
                    long frameOffset = writer.FramesWritten;
                    try
                    {
                        if (frames > format.SampleRate || frames > endpointBufferFrames)
                            throw new InvalidDataException("Capture packet exceeds the bounded endpoint buffer.");
                        diagnostics.ObservePacket(frames, flags, devicePosition, qpcPosition, frameOffset);
                        framesToWrite = checked((uint)Math.Min(frames, maxFrames - frameOffset));
                        int byteCount = packetBuffers.PreparePacket(framesToWrite);
                        silent = (flags & CoreAudioNative.BufferFlagsSilent) != 0;
                        if (!silent && byteCount > 0)
                            Marshal.Copy(data, packetBuffers.RawBytes, 0, byteCount);
                    }
                    finally
                    {
                        CoreAudioNative.Check(captureClient.ReleaseBuffer(frames), "IAudioCaptureClient.ReleaseBuffer");
                        bufferReleasedTicks = Stopwatch.GetTimestamp();
                    }
                    // The packet is released before decoding, WAV disk I/O and UI progress reporting.
                    // This is a polling recorder, not the future live DSP callback.
                    long decodeStartTicks = Stopwatch.GetTimestamp();
                    Span<float> samples = packetBuffers.DecodePrepared(silent);
                    double decodeMilliseconds = Stopwatch.GetElapsedTime(decodeStartTicks).TotalMilliseconds;
                    long writeStartTicks = Stopwatch.GetTimestamp();
                    writer.Write(samples);
                    double waveWriteMilliseconds = Stopwatch.GetElapsedTime(writeStartTicks).TotalMilliseconds;
                    double memoryDspMilliseconds = 0;
                    if (memoryProcessor is not null)
                    {
                        if (memoryScratch is null || samples.Length > memoryScratch.Length)
                            throw new InvalidDataException("Capture packet exceeds prepared memory-only DSP block.");
                        long memoryStartTicks = Stopwatch.GetTimestamp();
                        CaptureMemoryProcessorPreparation.ProcessDetached(memoryProcessor, samples,
                            memoryScratch, checked((int)framesToWrite));
                        memoryDspMilliseconds = Stopwatch.GetElapsedTime(memoryStartTicks).TotalMilliseconds;
                    }
                    long meterStartTicks = Stopwatch.GetTimestamp();
                    float rms = 0, peak = 0;
                    if (_options.EnableMetering)
                        (rms, peak) = _options.MeterMode == CaptureMeterMode.Optimized
                            ? CaptureMeter.Accumulate(samples, format.Channels,
                                channelSquares, channelPeaks, channelClipped)
                            : CaptureMeter.LegacyTwoPass(samples, format.Channels,
                                channelSquares, channelPeaks, channelClipped);
                    if (_options.EnableProgressReporting && progress is not null &&
                        (diagnostics.PacketCount - 1) % _options.ProgressEveryNthPacket == 0)
                        progress.Report(CapturePacketBuffers.CreateProgressSnapshot(samples, format.Channels,
                            checked((int)format.SampleRate), rms, peak, DateTimeOffset.UtcNow,
                            diagnostics.PacketCount - 1, endpointBufferFrames == 0 ? null :
                                100.0 * packetFrames / endpointBufferFrames));
                    double meterMilliseconds = Stopwatch.GetElapsedTime(meterStartTicks).TotalMilliseconds;
                    double packetMilliseconds = Stopwatch.GetElapsedTime(packetStartTicks).TotalMilliseconds;
                    double holdMilliseconds = Stopwatch.GetElapsedTime(packetStartTicks, bufferReleasedTicks).TotalMilliseconds;
                    double? packetThreadCpuMilliseconds = WindowsThreadCpuClock.DeltaMilliseconds(
                        packetThreadCpuAtStart, WindowsThreadCpuClock.Read100NanosecondUnits());
                    diagnostics.ObservePacketProcessing(packetMilliseconds, holdMilliseconds,
                        decodeMilliseconds, waveWriteMilliseconds, meterMilliseconds, frameOffset,
                        packetThreadCpuMilliseconds, memoryDspMilliseconds,
                        1000.0 * framesToWrite / format.SampleRate);
                    packetsInDrain++;
                    CoreAudioNative.Check(captureClient.GetNextPacketSize(out packetFrames), "IAudioCaptureClient.GetNextPacketSize");
                    diagnostics.ObserveNextPacket(packetFrames);
                }
                diagnostics.ObserveDrain(packetsInDrain);
            }
            watch.Stop();
            if (started && audioClient is not null)
            {
                // A failed Stop after an otherwise complete WAV must be visible in the result,
                // rather than silently returning success. Never retry a possibly invalidated client.
                started = false;
                CaptureStopFailure? stopFailure = CaptureStopGuard.TryStop(audioClient.Stop);
                if (stopFailure is CaptureStopFailure failure)
                {
                    RecordStopFailure(diagnostics, failure);
                    throw new IOException(failure.Description);
                }
            }
            double elapsedMilliseconds = Math.Max(watch.Elapsed.TotalMilliseconds, double.Epsilon);
            double processCpuPercent = 100.0 * (process.TotalProcessorTime - processCpuAtStart).TotalMilliseconds /
                (elapsedMilliseconds * Environment.ProcessorCount);
            double gcPauseMilliseconds = Math.Max(0, (GC.GetTotalPauseDuration() - gcPauseAtStart).TotalMilliseconds);
            AudioCaptureDiagnostics captureDiagnostics = diagnostics.Snapshot(processCpuPercent, gcPauseMilliseconds,
                GC.CollectionCount(0) - gen0AtStart, GC.CollectionCount(1) - gen1AtStart,
                GC.CollectionCount(2) - gen2AtStart,
                Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - threadAllocatedAtStart),
                WindowsThreadCpuClock.DeltaMilliseconds(threadCpuAtStart,
                    WindowsThreadCpuClock.Read100NanosecondUnits()));
            var channelStats = Enumerable.Range(0, format.Channels)
                .Select(c => new ChannelCaptureStatistics(c + 1,
                    writer.FramesWritten == 0 ? 0 : (float)Math.Sqrt(channelSquares[c] / writer.FramesWritten),
                    channelPeaks[c], channelClipped[c], writer.FramesWritten)).ToArray();
            return new AudioCaptureResult(endpointId, wavPath, writer.FramesWritten,
                TimeSpan.FromSeconds(writer.FramesWritten / (double)format.SampleRate),
                !cancellationToken.IsCancellationRequested && (watch.Elapsed >= maximumDuration || writer.FramesWritten >= maxFrames),
                streamLatencyMs, diagnostics.FirstPacketDiscontinuityCount + diagnostics.LaterDiscontinuityCount)
            {
                EndpointName = endpoint.Name,
                SourceMixFormat = format.Description,
                SampleRate = checked((int)format.SampleRate),
                Channels = format.Channels,
                StartedAtUtc = startedAt,
                EndedAtUtc = DateTimeOffset.UtcNow,
                ChannelStatistics = channelStats,
                Diagnostics = captureDiagnostics,
                SignalStatus = !_options.EnableMetering
                    ? "Metering disabled for experiment; signal level not measured"
                    : channelPeaks.Any(p => p > 0.001f)
                    ? "Audio energy detected; guitar source and routing not independently verified"
                    : "Digital silence or below -60 dBFS; guitar source and routing unverified"
            };
        }
        catch (Exception ex) when (waveCreated && ex is not AudioCaptureException)
        {
            diagnostics?.ObserveFailure(ex);
            captureFailure = new AudioCaptureException("Capture stopped after an audio or device error; inspect the partial WAV before use.", wavPath, ex)
            {
                Diagnostics = diagnostics?.Snapshot()
            };
            throw captureFailure;
        }
        finally
        {
            if (started && audioClient is not null)
            {
                CaptureStopFailure? stopFailure = CaptureStopGuard.TryStop(audioClient.Stop);
                if (stopFailure is CaptureStopFailure failure)
                {
                    RecordStopFailure(diagnostics, failure);
                    // Preserve the original exception while exposing cleanup failure in its diagnostics.
                    if (captureFailure is not null) captureFailure.Diagnostics = diagnostics?.Snapshot();
                }
            }
            ReleaseAfterCapture(captureClient);
            if (mixFormatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixFormatPtr);
            ReleaseAfterCapture(audioClient);
            ReleaseAfterCapture(device);
            ReleaseAfterCapture(enumerator);
        }
    }

    private static void RecordStopFailure(CapturePacketDiagnosticsTracker? diagnostics, CaptureStopFailure failure)
    {
        diagnostics?.ObserveStopFailure(failure);
        try { Trace.TraceWarning(failure.Description); }
        catch { /* Logging must never mask the capture failure. */ }
    }

    private static void ReleaseAfterCapture(object? comObject)
    {
        try { ComObject.Release(comObject); }
        catch (Exception exception)
        {
            try { Trace.TraceWarning("Capture COM release failed: " + exception.Message); }
            catch { /* Cleanup logging must never mask the capture failure. */ }
        }
    }
}
