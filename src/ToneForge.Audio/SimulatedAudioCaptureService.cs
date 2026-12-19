namespace ToneForge.Audio;

/// <summary>Hardware-free capture simulation for UI and WAV tests. It never opens a Windows audio endpoint.</summary>
public sealed class SimulatedAudioCaptureService : IAudioCaptureService
{
    public const string EndpointId = "TONEFORGE_SIMULATED_CAPTURE";
    public const int SampleRate = 44100;
    public const int Channels = 2;
    public long? DisconnectAfterFrames { get; init; }

    public static AudioEndpointInfo Endpoint { get; } = new()
    {
        Id = EndpointId, Name = "TONEFORGE simulated 440 Hz input", Direction = "Capture",
        State = CoreAudioNative.DeviceStateActive, SampleRate = SampleRate, Channels = Channels,
        BitsPerSample = 32, FormatDescription = "IEEE float 32-bit (synthetic)"
    };

    public Task<AudioCaptureResult> CaptureAsync(
        string endpointId, string wavPath, TimeSpan maximumDuration,
        IProgress<AudioFrameSnapshot>? progress, CancellationToken cancellationToken)
    {
        if (endpointId != EndpointId) throw new ArgumentException("Unknown simulation endpoint.", nameof(endpointId));
        if (maximumDuration <= TimeSpan.Zero || maximumDuration > WasapiCaptureService.MaximumAllowedDuration)
            throw new ArgumentOutOfRangeException(nameof(maximumDuration));
        if (!string.Equals(Path.GetExtension(wavPath), ".wav", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Simulation output must be a WAV file.", nameof(wavPath));
        if (File.Exists(wavPath)) throw new IOException("WAV output already exists.");
        return RunAsync(Path.GetFullPath(wavPath), maximumDuration, progress, cancellationToken);
    }

    private async Task<AudioCaptureResult> RunAsync(string wavPath, TimeSpan duration,
        IProgress<AudioFrameSnapshot>? progress, CancellationToken cancellationToken)
    {
        const int packetFrames = 441; // 10 ms
        long maximumFrames = checked((long)Math.Ceiling(duration.TotalSeconds * SampleRate));
        long frames = 0;
        DateTimeOffset start = DateTimeOffset.UtcNow;
        double sumSquares = 0;
        float peak = 0;
        using var writer = new FloatWaveWriter(wavPath, SampleRate, Channels);
        while (frames < maximumFrames && !cancellationToken.IsCancellationRequested)
        {
            int take = checked((int)Math.Min(packetFrames, maximumFrames - frames));
            float[] samples = new float[take * Channels];
            for (int i = 0; i < take; i++)
            {
                float value = 0.2f * (float)Math.Sin(2 * Math.PI * 440 * (frames + i) / SampleRate);
                samples[2 * i] = value;
                samples[2 * i + 1] = value;
                sumSquares += value * value;
                peak = Math.Max(peak, Math.Abs(value));
            }
            writer.Write(samples);
            frames += take;
            if (DisconnectAfterFrames is long disconnect && frames >= disconnect)
                throw new AudioCaptureException("Simulated audio device disconnected; partial WAV finalized.", wavPath)
                {
                    Diagnostics = SimulationDiagnostics(frames, streamFailure: true)
                };
            var (rms, blockPeak) = AudioSampleDecoder.Measure(samples);
            progress?.Report(new AudioFrameSnapshot(samples, Channels, SampleRate, rms, blockPeak, DateTimeOffset.UtcNow));
            if (frames < maximumFrames)
                await Task.Delay(10, CancellationToken.None).ConfigureAwait(false);
        }
        var stats = new ChannelCaptureStatistics(1, frames == 0 ? 0 : (float)Math.Sqrt(sumSquares / frames), peak, 0, frames);
        return new AudioCaptureResult(EndpointId, wavPath, frames, TimeSpan.FromSeconds(frames / (double)SampleRate),
            !cancellationToken.IsCancellationRequested && frames == maximumFrames, null, 0)
        {
            EndpointName = Endpoint.Name,
            SourceMixFormat = Endpoint.FormatDescription,
            SampleRate = SampleRate,
            Channels = Channels,
            StartedAtUtc = start,
            EndedAtUtc = DateTimeOffset.UtcNow,
            ChannelStatistics = [stats, stats with { Channel = 2 }],
            Diagnostics = SimulationDiagnostics(frames, streamFailure: false),
            SignalStatus = "Synthetic test signal; no physical audio endpoint opened"
        };
    }

    private static AudioCaptureDiagnostics SimulationDiagnostics(long frames, bool streamFailure) => new()
    {
        ProcessingModel = "Synthetic 10 ms packets; no WASAPI endpoint or audio callback",
        PacketCount = (frames + 440) / 441,
        MaxNextPacketFrames = (uint)Math.Min(441, frames),
        StreamStartCount = 1,
        StreamFailureCount = streamFailure ? 1 : 0,
        DeviceInvalidationCount = 0,
        DeviceReconnectCount = 0,
        StreamRestartCount = 0
    };
}
