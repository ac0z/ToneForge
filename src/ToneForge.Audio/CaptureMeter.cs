using System.Runtime.CompilerServices;

namespace ToneForge.Audio;

/// <summary>Capture-only finite-sample metering. No allocation or I/O in the hot method.</summary>
internal static class CaptureMeter
{
    /// <summary>
    /// Compile and initialize the exact metering path before IAudioClient.Start. This does not
    /// establish a glitch-free guarantee; it only removes this method's first-use JIT from capture.
    /// </summary>
    internal static void WarmUp(int channels)
    {
        var samples = new float[checked(channels * 441)];
        var squares = new double[channels];
        var peaks = new float[channels];
        var clipped = new long[channels];
        _ = Accumulate(samples, channels, squares, peaks, clipped);
    }

    // The same short loop runs on every packet. The one-time fully optimized compilation occurs
    // during WarmUp before the stream starts, avoiding a possible Tier0/OSR transition in-stream.
    // Microsoft cautions that AggressiveOptimization bypasses dynamic PGO; this scope is deliberate.
    [MethodImpl(MethodImplOptions.AggressiveOptimization | MethodImplOptions.NoInlining)]
    internal static (float Rms, float Peak) Accumulate(ReadOnlySpan<float> samples, int channels,
        Span<double> channelSquares, Span<float> channelPeaks, Span<long> channelClipped)
    {
        if (channels <= 0 || channelSquares.Length < channels || channelPeaks.Length < channels ||
            channelClipped.Length < channels || samples.Length % channels != 0)
            throw new ArgumentException("Invalid capture metering channel layout.");
        double allSquares = 0;
        float blockPeak = 0;
        int channel = 0;
        foreach (float sample in samples)
        {
            if (float.IsFinite(sample))
            {
                float absolute = Math.Abs(sample);
                double square = (double)sample * sample;
                channelSquares[channel] += square;
                channelPeaks[channel] = Math.Max(channelPeaks[channel], absolute);
                if (absolute >= 1f) channelClipped[channel]++;
                allSquares += square;
                blockPeak = Math.Max(blockPeak, absolute);
            }
            if (++channel == channels) channel = 0;
        }
        return samples.Length == 0 ? (0, 0) : ((float)Math.Sqrt(allSquares / samples.Length), blockPeak);
    }

    /// <summary>
    /// Numerical reconstruction of the older two-pass path: a block meter followed by per-channel
    /// statistics. It intentionally has neither explicit prewarming nor AggressiveOptimization.
    /// Its JIT placement is not byte-for-byte identical to the historical inlined worker body.
    /// </summary>
    internal static (float Rms, float Peak) LegacyTwoPass(ReadOnlySpan<float> samples, int channels,
        Span<double> channelSquares, Span<float> channelPeaks, Span<long> channelClipped)
    {
        if (channels <= 0 || channelSquares.Length < channels || channelPeaks.Length < channels ||
            channelClipped.Length < channels || samples.Length % channels != 0)
            throw new ArgumentException("Invalid capture metering channel layout.");
        (float rms, float peak) = AudioSampleDecoder.Measure(samples);
        for (int i = 0; i < samples.Length; i++)
        {
            float value = samples[i];
            if (!float.IsFinite(value)) continue;
            int channel = i % channels;
            channelSquares[channel] += (double)value * value;
            float absolute = Math.Abs(value);
            channelPeaks[channel] = Math.Max(channelPeaks[channel], absolute);
            if (absolute >= 1f) channelClipped[channel]++;
        }
        return (rms, peak);
    }
}
