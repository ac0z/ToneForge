using System.Numerics;

namespace ToneForge.ToneDoctor;

/// <summary>
/// Pure, offline signal analysis. No audio endpoint, MIDI device, or amplifier is accessed.
/// Spectral measurements use averaged Hann-windowed power spectra. The noise floor is a
/// spectral-bin percentile estimate, not an acoustic noise measurement. Dynamic range is
/// the observed difference between short-time RMS deciles, not an equipment specification.
/// </summary>
public static class ToneDoctorAnalyzer
{
    private const int MaximumFftSize = 4096;
    private const int MinimumFftSize = 256;
    private const int MaximumWindows = 16;

    public static ToneDoctorResult Analyze(
        ReadOnlySpan<float> interleavedSamples, int sampleRate, int channels)
    {
        if (sampleRate is < 8000 or > 384000)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels is < 1 or > 32)
            throw new ArgumentOutOfRangeException(nameof(channels));
        if (interleavedSamples.Length == 0 || interleavedSamples.Length % channels != 0)
            throw new ArgumentException("PCM must contain at least one complete frame.",
                nameof(interleavedSamples));

        int frames = interleavedSamples.Length / channels;
        var channelSquares = new double[channels];
        var channelPeaks = new double[channels];
        var blockRms = new List<double>();
        double squares = 0;
        double peak = 0;
        double blockSquares = 0;
        int blockSamples = 0;
        var plateauCount = new int[channels];
        bool clipping = false;

        for (int frame = 0; frame < frames; frame++)
        {
            for (int channel = 0; channel < channels; channel++)
            {
                int index = frame * channels + channel;
                float value = interleavedSamples[index];
                if (!float.IsFinite(value))
                    throw new ArgumentException("PCM contains a non-finite sample.",
                        nameof(interleavedSamples));
                double magnitude = Math.Abs((double)value);
                double square = (double)value * value;
                channelSquares[channel] += square;
                channelPeaks[channel] = Math.Max(channelPeaks[channel], magnitude);
                squares += square;
                blockSquares += square;
                blockSamples++;
                peak = Math.Max(peak, magnitude);
                if (magnitude > 1.00001) clipping = true;

                // A unit-amplitude sine may touch full scale once. Require a flat plateau
                // on the same channel before calling it clipped.
                if (magnitude >= 0.9999 && frame > 0 &&
                    Math.Abs(value - interleavedSamples[index - channels]) < 0.00001f)
                {
                    plateauCount[channel]++;
                    if (plateauCount[channel] >= 2) clipping = true;
                }
                else plateauCount[channel] = 0;
            }
            if ((frame + 1) % 256 == 0 || frame + 1 == frames)
            {
                blockRms.Add(Math.Sqrt(blockSquares / blockSamples));
                blockSquares = 0;
                blockSamples = 0;
            }
        }

        double rms = Math.Sqrt(squares / interleavedSamples.Length);
        var channelLevels = new ToneDoctorChannelLevel[channels];
        for (int channel = 0; channel < channels; channel++)
        {
            double channelRms = Math.Sqrt(channelSquares[channel] / frames);
            channelLevels[channel] = new ToneDoctorChannelLevel(channel,
                channelRms, channelPeaks[channel], ToDbfs(channelRms),
                ToDbfs(channelPeaks[channel]));
        }

        double[] power = ComputeAverageSpectrum(interleavedSamples, sampleRate, channels,
            frames, out int fftSize);
        var spectrum = new SpectrumBin[power.Length];
        double weightedFrequency = 0;
        double totalPower = 0;
        double? centroid = null;
        double? rolloff = null;
        double? estimatedFloor = null;
        double spectralFlatness = 0;
        if (power.Length > 0)
        {
            for (int bin = 0; bin < power.Length; bin++)
            {
                double frequency = (double)bin * sampleRate / fftSize;
                spectrum[bin] = new SpectrumBin(frequency, ToDbfs(Math.Sqrt(power[bin])));
                if (bin == 0) continue;
                weightedFrequency += frequency * power[bin];
                totalPower += power[bin];
            }
            if (totalPower > 1e-20)
            {
                centroid = weightedFrequency / totalPower;
                double accumulated = 0;
                for (int bin = 1; bin < power.Length; bin++)
                {
                    accumulated += power[bin];
                    if (accumulated >= totalPower * 0.85)
                    {
                        rolloff = (double)bin * sampleRate / fftSize;
                        break;
                    }
                }
                var floorBins = spectrum.Where(b => b.FrequencyHz >= 80 &&
                    b.FrequencyHz <= Math.Min(15000, sampleRate / 2.0) &&
                    double.IsFinite(b.LevelDbfs))
                    .Select(b => b.LevelDbfs).Order().ToArray();
                if (floorBins.Length > 0)
                    estimatedFloor = Percentile(floorBins, 0.20);
                spectralFlatness = ComputeSpectralFlatness(power, sampleRate, fftSize);
            }
        }

        double? dynamicRange = null;
        if (blockRms.Count >= 2 && peak > 0)
        {
            // A silent block is capped at the display floor for this *observed*
            // short-time span; it is not a measured hardware noise floor.
            var ordered = blockRms.Select(value => Math.Max(-120, ToDbfs(value)))
                .Order().ToArray();
            dynamicRange = Math.Max(0, Percentile(ordered, 0.90) -
                Percentile(ordered, 0.10));
        }

        var suggestions = BuildSuggestions(rms, peak, clipping, power, fftSize,
            sampleRate, spectralFlatness);
        return new ToneDoctorResult(sampleRate, channels, frames, rms, peak,
            ToDbfs(rms), ToDbfs(peak), rms > 0 ? 20 * Math.Log10(peak / rms) : null,
            centroid, rolloff, estimatedFloor, dynamicRange, clipping,
            channelLevels, spectrum, suggestions);
    }

    private static double[] ComputeAverageSpectrum(ReadOnlySpan<float> samples,
        int sampleRate, int channels, int frames, out int fftSize)
    {
        fftSize = 1;
        while (fftSize * 2 <= Math.Min(frames, MaximumFftSize)) fftSize *= 2;
        if (fftSize < MinimumFftSize) return [];
        int windows = Math.Min(MaximumWindows, Math.Max(1, frames / fftSize));
        var power = new double[fftSize / 2 + 1];
        var window = new double[fftSize];
        double windowSum = 0;
        for (int i = 0; i < fftSize; i++)
        {
            window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (fftSize - 1));
            windowSum += window[i];
        }
        for (int segment = 0; segment < windows; segment++)
        {
            int start = windows == 1 ? Math.Max(0, frames - fftSize) :
                (int)((long)segment * (frames - fftSize) / (windows - 1));
            for (int channel = 0; channel < channels; channel++)
            {
                double mean = 0;
                for (int i = 0; i < fftSize; i++)
                    mean += samples[(start + i) * channels + channel];
                mean /= fftSize;
                var complex = new Complex[fftSize];
                for (int i = 0; i < fftSize; i++)
                    complex[i] = new Complex(
                        (samples[(start + i) * channels + channel] - mean) * window[i], 0);
                Fft(complex);
                for (int bin = 0; bin < power.Length; bin++)
                {
                    double scale = bin == 0 || bin == fftSize / 2 ? 1 : 2;
                    double magnitude = scale * complex[bin].Magnitude / windowSum;
                    power[bin] += magnitude * magnitude / (windows * channels);
                }
            }
        }
        return power;
    }

    private static void Fft(Complex[] values)
    {
        int length = values.Length;
        for (int i = 1, j = 0; i < length; i++)
        {
            int bit = length >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (values[i], values[j]) = (values[j], values[i]);
        }
        for (int span = 2; span <= length; span <<= 1)
        {
            double angle = -2 * Math.PI / span;
            Complex step = new(Math.Cos(angle), Math.Sin(angle));
            for (int offset = 0; offset < length; offset += span)
            {
                Complex phase = Complex.One;
                for (int i = 0; i < span / 2; i++)
                {
                    Complex even = values[offset + i];
                    Complex odd = values[offset + i + span / 2] * phase;
                    values[offset + i] = even + odd;
                    values[offset + i + span / 2] = even - odd;
                    phase *= step;
                }
            }
        }
    }

    private static double ComputeSpectralFlatness(double[] power,
        int sampleRate, int fftSize)
    {
        double logSum = 0;
        double sum = 0;
        int count = 0;
        for (int bin = 1; bin < power.Length; bin++)
        {
            double frequency = (double)bin * sampleRate / fftSize;
            if (frequency < 80 || frequency > Math.Min(15000, sampleRate / 2.0))
                continue;
            double value = Math.Max(power[bin], 1e-20);
            logSum += Math.Log(value);
            sum += value;
            count++;
        }
        if (count == 0 || sum <= 0) return 0;
        return Math.Exp(logSum / count) / (sum / count);
    }

    private static IReadOnlyList<ToneDoctorSuggestion> BuildSuggestions(
        double rms, double peak, bool clipping, double[] power, int fftSize,
        int sampleRate, double spectralFlatness)
    {
        var suggestions = new List<ToneDoctorSuggestion>();
        if (clipping)
            suggestions.Add(new("possible_clipping",
                "Tam ölçeğe yapışan örnekler algılandı; giriş ve kayıt seviyelerini kontrol edin.",
                "Yüksek"));
        if (rms == 0)
        {
            suggestions.Add(new("low_signal",
                "Bu kesitte sinyal algılanmadı; bağlantıyı ve giriş seçimini kontrol edin.",
                "Yüksek"));
            return suggestions;
        }
        if (ToDbfs(rms) < -45)
            suggestions.Add(new("low_signal",
                "Bu kesitte sinyal çok düşük görünüyor; çalım ve giriş seçimini kontrol edin.",
                "Olası"));
        if (ToDbfs(peak) > -1.5 && ToDbfs(rms) > -25 && !clipping)
            suggestions.Add(new("high_input",
                "Tepe seviyesi tam ölçeğe yakın; giriş payını izleyin.",
                "Olası"));

        if (power.Length >= MinimumFftSize / 2 + 1 && rms > 0.0001)
        {
            double low = BandPowerDensity(power, sampleRate, fftSize, 30, 180);
            double mid = BandPowerDensity(power, sampleRate, fftSize, 180, 3000);
            double high = BandPowerDensity(power, sampleRate, fftSize, 5000, 15000);
            if (low > mid * 4 && low > high * 4)
                suggestions.Add(new("low_frequency_energy",
                    "Alt frekans enerjisi baskın görünüyor; kaynak ve ton bağlamında değerlendirin.",
                    "Sezgisel"));
            if (high > mid * 4 && high > low * 4)
                suggestions.Add(new("high_frequency_energy",
                    "Üst frekans enerjisi baskın görünüyor; kaynak ve ton bağlamında değerlendirin.",
                    "Sezgisel"));
            if (spectralFlatness > 0.52 && ToDbfs(rms) > -50)
                suggestions.Add(new("possible_broadband_noise",
                    "Geniş bantlı enerji yüksek görünüyor; sessiz çalım aralığında gürültüyü ayrıca dinleyin.",
                    "Sezgisel"));
        }
        return suggestions;
    }

    private static double BandPowerDensity(double[] power, int sampleRate,
        int fftSize, double low, double high)
    {
        double sum = 0;
        int count = 0;
        for (int bin = 1; bin < power.Length; bin++)
        {
            double frequency = (double)bin * sampleRate / fftSize;
            if (frequency < low || frequency >= high) continue;
            sum += power[bin];
            count++;
        }
        return count == 0 ? 0 : sum / count;
    }

    private static double Percentile(double[] ordered, double percentile)
    {
        double index = percentile * (ordered.Length - 1);
        int lower = (int)Math.Floor(index);
        int upper = (int)Math.Ceiling(index);
        return ordered[lower] + (ordered[upper] - ordered[lower]) * (index - lower);
    }

    private static double ToDbfs(double amplitude) => amplitude <= 0
        ? double.NegativeInfinity : 20 * Math.Log10(amplitude);
}
