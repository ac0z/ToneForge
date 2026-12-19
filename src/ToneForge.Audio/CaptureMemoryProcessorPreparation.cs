namespace ToneForge.Audio;

/// <summary>
/// Runs a disposable processor before capture, then returns a fresh processor with untouched
/// effect state. Repeated calls exercise the normal DSP path, but do not certify tiered JIT/PGO
/// completion or guarantee a glitch-free physical stream.
/// </summary>
internal static class CaptureMemoryProcessorPreparation
{
    internal const int WarmupBlocks = 512;

    internal static IAudioMemoryProcessor? Prepare(
        Func<int, int, int, IAudioMemoryProcessor>? factory,
        int sampleRate, int channels, int maxBlockFrames, bool prewarm)
    {
        if (factory is null)
        {
            if (prewarm) throw new ArgumentException("DSP prewarm requires a processor factory.");
            return null;
        }
        if (sampleRate is < 8000 or > 192000 || channels is < 1 or > 8 || maxBlockFrames < 1)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (prewarm)
        {
            IAudioMemoryProcessor warmProcessor = factory(sampleRate, channels, maxBlockFrames)
                ?? throw new InvalidOperationException("Memory-only DSP factory returned no processor.");
            int frames = Math.Min(maxBlockFrames, 441);
            float[] block = new float[checked(frames * channels)];
            for (int pass = 0; pass < WarmupBlocks; pass++)
            {
                // Excite both transient and steady-state branches without using captured audio.
                for (int frame = 0; frame < frames; frame++)
                {
                    float sample = frame == 0 && pass % 16 == 0 ? 0.6f :
                        0.12f * MathF.Sin(2 * MathF.PI * (frame + pass * frames) * 440 / sampleRate);
                    for (int channel = 0; channel < channels; channel++)
                        block[frame * channels + channel] = sample;
                }
                warmProcessor.Process(block, frames);
            }
            GC.KeepAlive(warmProcessor);
        }
        return factory(sampleRate, channels, maxBlockFrames)
            ?? throw new InvalidOperationException("Memory-only DSP factory returned no processor.");
    }

    internal static void ProcessDetached(IAudioMemoryProcessor processor, ReadOnlySpan<float> capturedSamples,
        Span<float> scratch, int frames)
    {
        if (scratch.Length < capturedSamples.Length) throw new ArgumentException("DSP scratch block is too small.");
        capturedSamples.CopyTo(scratch);
        processor.Process(scratch[..capturedSamples.Length], frames);
    }
}
