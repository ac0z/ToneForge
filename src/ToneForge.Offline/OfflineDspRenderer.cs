using System.Diagnostics;
using ToneForge.Audio;
using ToneForge.Dsp;
using ToneForge.ToneDoctor;

namespace ToneForge.Offline;

public sealed record OfflineSpectralBand(string Band, double LowerHz, double UpperHz,
    double? InputDbfs, double? OutputDbfs, double? ChangeDb);

public sealed record OfflineRenderReport(
    string InputPath, string OutputPath, int SampleRate, int Channels,
    int InputFrames, int OutputFrames, int TailFrames, int BlockFrames,
    double InputPeak, double InputRms, double OutputPeak, double OutputRms,
    long InputOutOfRangeSamples, long OutputOutOfRangeSamples,
    bool InputClippingDetected, bool OutputClippingDetected,
    double DspWallMilliseconds, double ProcessCpuMilliseconds,
    double DspWallBudgetPercent, double ProcessCpuBudgetPercent,
    IReadOnlyList<OfflineSpectralBand> AlignedSpectralChange,
    string HarmonicDistortionStatus);

/// <summary>
/// Processes a bounded float32 WAV through an already configured software DSP chain.
/// This never opens audio or MIDI endpoints. Analysis compares the common input time
/// window; an optional rendered tail is included in output level measurements.
/// </summary>
public static class OfflineDspRenderer
{
    public static OfflineRenderReport Render(string inputPath, string outputPath,
        DspChain chain, int blockFrames = 441, double tailSeconds = 0)
    {
        ArgumentNullException.ThrowIfNull(chain);
        if (blockFrames < 1 || blockFrames > chain.MaxBlockFrames)
            throw new ArgumentOutOfRangeException(nameof(blockFrames));
        if (!double.IsFinite(tailSeconds) || tailSeconds is < 0 or > 5)
            throw new ArgumentOutOfRangeException(nameof(tailSeconds));
        string input = Path.GetFullPath(inputPath);
        string output = Path.GetFullPath(outputPath);
        if (string.Equals(input, output, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Output WAV must differ from the input WAV.", nameof(outputPath));
        if (File.Exists(output)) throw new IOException("Output WAV already exists.");

        FloatWaveData source = FloatWaveReader.Read(input);
        if (source.SampleRate != chain.SampleRate || source.Channels != chain.Channels)
            throw new ArgumentException("DSP chain format does not match the input WAV.", nameof(chain));
        int tailFrames = checked((int)Math.Round(tailSeconds * source.SampleRate));
        int outputFrames = checked(source.Frames + tailFrames);
        int outputSamples = checked(outputFrames * source.Channels);
        if (outputSamples > FloatWaveReader.MaximumSamples)
            throw new InvalidDataException("Rendered WAV exceeds the offline sample limit.");

        ToneDoctorResult before = ToneDoctorAnalyzer.Analyze(source.InterleavedSamples,
            source.SampleRate, source.Channels);
        var processed = new float[outputSamples];
        source.InterleavedSamples.CopyTo(processed, 0);
        long dspTicks = 0;
        TimeSpan cpuStart = Process.GetCurrentProcess().TotalProcessorTime;
        for (int start = 0; start < outputFrames; start += blockFrames)
        {
            int frames = Math.Min(blockFrames, outputFrames - start);
            Span<float> block = processed.AsSpan(start * source.Channels, frames * source.Channels);
            long tick = Stopwatch.GetTimestamp();
            chain.Process(block, frames);
            dspTicks += Stopwatch.GetTimestamp() - tick;
        }
        double cpuMs = (Process.GetCurrentProcess().TotalProcessorTime - cpuStart).TotalMilliseconds;
        var aligned = ToneDoctorAnalyzer.Analyze(processed.AsSpan(0,
            source.InterleavedSamples.Length), source.SampleRate, source.Channels);
        var after = ToneDoctorAnalyzer.Analyze(processed, source.SampleRate,
            source.Channels);

        // Publish only a completed WAV. A unique sibling staging path belongs to this
        // render, so a concurrent creator of the requested output can never be deleted.
        string staging = output + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var writer = new FloatWaveWriter(staging, source.SampleRate, source.Channels))
                writer.Write(processed);
            File.Move(staging, output);
        }
        catch
        {
            if (File.Exists(staging)) File.Delete(staging);
            throw;
        }

        double audioMs = outputFrames * 1000.0 / source.SampleRate;
        double dspMs = dspTicks * 1000.0 / Stopwatch.Frequency;
        return new OfflineRenderReport(input, output, source.SampleRate,
            source.Channels, source.Frames, outputFrames, tailFrames, blockFrames,
            before.Peak, before.Rms, after.Peak, after.Rms,
            CountOutOfRange(source.InterleavedSamples), CountOutOfRange(processed),
            before.ClippingDetected, after.ClippingDetected,
            dspMs, cpuMs, dspMs / audioMs * 100, cpuMs / audioMs * 100,
            CompareBands(before, aligned),
            "Gerçek gitar kaydından THD güvenilir biçimde ayrıştırılamaz; bilinen tek frekanslı uyarım gerekir.");
    }

    private static long CountOutOfRange(ReadOnlySpan<float> samples)
    {
        long count = 0;
        foreach (float sample in samples)
            if (Math.Abs(sample) > 1f) count++;
        return count;
    }

    private static IReadOnlyList<OfflineSpectralBand> CompareBands(
        ToneDoctorResult before, ToneDoctorResult aligned)
    {
        (string name, double lo, double hi)[] bands = [
            ("Alt", 80, 250), ("Alt-orta", 250, 1000),
            ("Üst-orta", 1000, 4000), ("Tiz", 4000, 12000)];
        return bands.Select(band =>
        {
            double? input = BandLevel(before.Spectrum, band.lo, band.hi);
            double? output = BandLevel(aligned.Spectrum, band.lo, band.hi);
            return new OfflineSpectralBand(band.name, band.lo, band.hi,
                input, output, input is null || output is null ? null : output - input);
        }).ToArray();
    }

    private static double? BandLevel(IReadOnlyList<SpectrumBin> spectrum,
        double lowHz, double highHz)
    {
        double power = 0;
        int count = 0;
        foreach (SpectrumBin bin in spectrum)
        {
            if (bin.FrequencyHz < lowHz || bin.FrequencyHz >= highHz) continue;
            if (!double.IsFinite(bin.LevelDbfs)) continue;
            power += Math.Pow(10, bin.LevelDbfs / 10);
            count++;
        }
        return count == 0 || power <= 0 ? null : 10 * Math.Log10(power / count);
    }
}
