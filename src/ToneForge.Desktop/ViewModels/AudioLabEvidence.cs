using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using ToneForge.Audio;
using ToneForge.ToneDoctor;

namespace ToneForge.Desktop.ViewModels;

/// <summary>Capture-only evidence. All file analysis happens after capture, off the audio worker.</summary>
public static class AudioLabEvidence
{
    public static string Export(AudioCaptureResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        string path = Path.GetFullPath(result.WavPath) + ".json";
        WriteNew(path, new
        {
            SchemaVersion = 3,
            Method = result.EndpointId == SimulatedAudioCaptureService.EndpointId
                ? "Synthetic 440 Hz stereo signal, generated entirely in memory"
                : "WASAPI shared capture polling; no render or MIDI",
            ExportedAtUtc = DateTimeOffset.UtcNow,
            WavSha256 = Sha256(result.WavPath),
            Result = result,
            MeasurementLimits = new[]
            {
                "Paket süreleri ses callback süreleri veya fiziksel round-trip latency değildir.",
                "Sıradaki paket/buffer oranı toplam buffer doluluğu değildir.",
                "Null kayıp/overrun sayaçları sıfır değil, bilinmiyor anlamına gelir.",
                "Süreç CPU ve GC başka iş parçacıklarını da içerir. USB ses çıkışı açılmadı."
            }
        });
        return path;
    }

    public static string ExportFailure(string? partialWavPath, string endpointId,
        string error, AudioCaptureDiagnostics? diagnostics)
    {
        if (string.IsNullOrWhiteSpace(partialWavPath))
            throw new ArgumentException("Kısmi WAV yolu yok.", nameof(partialWavPath));
        string path = Path.GetFullPath(partialWavPath) + ".json";
        WriteNew(path, new
        {
            SchemaVersion = 3,
            Status = "Failed; partial WAV may exist",
            ExportedAtUtc = DateTimeOffset.UtcNow,
            EndpointId = endpointId,
            PartialWavPath = Path.GetFullPath(partialWavPath),
            Error = error,
            Diagnostics = diagnostics,
            MeasurementLimits = "Kısmi akışın tanıları başarı veya kayıpsız kayıt kanıtı değildir."
        });
        return path;
    }

    public static AudioCaptureResult? ReadResultForWav(string wavPath)
    {
        string sidecar = Path.GetFullPath(wavPath) + ".json";
        if (!File.Exists(sidecar) || new FileInfo(sidecar).Length > 4_000_000) return null;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(sidecar));
            JsonElement root = document.RootElement;
            if (!root.TryGetProperty("Result", out JsonElement result)) return null;
            AudioCaptureResult? parsed = result.Deserialize<AudioCaptureResult>();
            return parsed is not null &&
                parsed.Direction == "Capture" && parsed.SampleRate > 0 &&
                parsed.Channels > 0 && parsed.FramesCaptured > 0 &&
                !string.IsNullOrWhiteSpace(parsed.EndpointId) &&
                string.Equals(Path.GetFullPath(parsed.WavPath), Path.GetFullPath(wavPath),
                    StringComparison.OrdinalIgnoreCase) ? parsed : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                    JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void WriteNew(string path, object document)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            JsonSerializer.Serialize(stream, document, new JsonSerializerOptions { WriteIndented = true });
            stream.Flush(flushToDisk: true);
        }
        catch
        {
            stream.Dispose();
            File.Delete(path);
            throw;
        }
    }
}

public sealed record AudioCaptureComparisonChoice(string Label, AudioCaptureResult Result)
{
    public string WavPath => Result.WavPath;
}

public sealed record AudioCaptureComparisonReport(
    int SchemaVersion, DateTimeOffset ComparedAtUtc,
    string PrimaryWavPath, string SecondaryWavPath,
    string PrimarySha256, string SecondarySha256,
    int SampleRate, int Channels, int PrimaryFrames, int SecondaryFrames,
    double? PrimaryRmsDbfs, double? SecondaryRmsDbfs, double? PrimaryMinusSecondaryRmsDb,
    double? PrimaryPeakDbfs, double? SecondaryPeakDbfs,
    double? PrimarySpectralCentroidHz, double? SecondarySpectralCentroidHz,
    double? PrimaryObservedDynamicRangeDb, double? SecondaryObservedDynamicRangeDb,
    bool NearConcurrentStarts, double? ZeroLagEnvelopeCorrelation,
    double? BestEnvelopeCorrelation, int? BestEnvelopeLagMilliseconds,
    string Caveat);

/// <summary>Bounded offline observations; does not infer the amp's wet/dry tap or physical latency.</summary>
public static class AudioCaptureComparison
{
    public static AudioCaptureComparisonReport Compare(AudioCaptureResult primary,
        AudioCaptureResult secondary)
    {
        ArgumentNullException.ThrowIfNull(primary);
        ArgumentNullException.ThrowIfNull(secondary);
        if (string.Equals(primary.EndpointId, secondary.EndpointId,
                StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("PRIMARY ve SECONDARY ayrı capture uçları olmalı.");
        if (primary.Direction != "Capture" || secondary.Direction != "Capture")
            throw new ArgumentException("Karşılaştırma yalnız capture kayıtlarını kabul eder.");
        if (!IsPrimary(primary.EndpointName) || !IsSecondary(secondary.EndpointName))
            throw new ArgumentException("Kaynak uç adları PRIMARY ve SECONDARY olarak doğrulanmadı.");
        FloatWaveData p = FloatWaveReader.Read(primary.WavPath);
        FloatWaveData s = FloatWaveReader.Read(secondary.WavPath);
        if (p.SampleRate != s.SampleRate || p.Channels != s.Channels ||
            p.SampleRate != primary.SampleRate || s.SampleRate != secondary.SampleRate ||
            p.Channels != primary.Channels || s.Channels != secondary.Channels ||
            p.Frames != primary.FramesCaptured || s.Frames != secondary.FramesCaptured)
            throw new InvalidDataException("WAV ve kayıt meta verisi eşleşmiyor.");
        ToneDoctorResult pm = ToneDoctorAnalyzer.Analyze(p.InterleavedSamples, p.SampleRate, p.Channels);
        ToneDoctorResult sm = ToneDoctorAnalyzer.Analyze(s.InterleavedSamples, s.SampleRate, s.Channels);
        string primaryHash = HashAndCheckEvidence(primary.WavPath);
        string secondaryHash = HashAndCheckEvidence(secondary.WavPath);
        bool nearConcurrent = primary.StartedAtUtc != default && secondary.StartedAtUtc != default &&
            Math.Abs((primary.StartedAtUtc - secondary.StartedAtUtc).TotalMilliseconds) <= 250 &&
            primary.EndedAtUtc > secondary.StartedAtUtc &&
            secondary.EndedAtUtc > primary.StartedAtUtc;
        double? zero = null, best = null;
        int? bestLag = null;
        if (nearConcurrent)
        {
            double[] a = Envelope(p);
            double[] b = Envelope(s);
            for (int lag = -30; lag <= 30; lag++)
            {
                double? r = Correlation(a, b, lag);
                if (lag == 0) zero = r;
                if (r is double value && (best is null || value > best))
                {
                    best = value;
                    bestLag = lag * 10;
                }
            }
        }
        return new AudioCaptureComparisonReport(1, DateTimeOffset.UtcNow,
            Path.GetFullPath(primary.WavPath), Path.GetFullPath(secondary.WavPath),
            primaryHash, secondaryHash, p.SampleRate, p.Channels,
            p.Frames, s.Frames, FiniteOrNull(pm.RmsDbfs), FiniteOrNull(sm.RmsDbfs),
            pm.Rms > 0 && sm.Rms > 0 ? pm.RmsDbfs - sm.RmsDbfs : null,
            FiniteOrNull(pm.PeakDbfs), FiniteOrNull(sm.PeakDbfs),
            pm.SpectralCentroidHz, sm.SpectralCentroidHz,
            pm.ObservedDynamicRangeDb, sm.ObservedDynamicRangeDb,
            nearConcurrent, zero, best, bestLag,
            "Yakın başlangıçlar bile örnek düzeyinde eşzamanlılık sağlamaz. Seviye, spektrum ve " +
            "10 ms RMS zarfı ilişkisi kuru/işlenmiş yolun veya fiziksel gecikmenin kanıtı değildir; " +
            "farklı çalımlar doğrudan ton tepkisi karşılaştırması sayılmaz. Render/MIDI açılmadı.");
    }

    public static string Export(AudioCaptureComparisonReport report, string directory)
    {
        string path = Path.Combine(Path.GetFullPath(directory),
            "toneforge-primary-secondary-comparison-" + Guid.NewGuid().ToString("N") + ".json");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(stream, report, new JsonSerializerOptions { WriteIndented = true });
        stream.Flush(flushToDisk: true);
        return path;
    }

    public static bool IsPrimary(string? name) =>
        name?.StartsWith("PRIMARY", StringComparison.OrdinalIgnoreCase) == true;
    public static bool IsSecondary(string? name) =>
        name?.StartsWith("SECONDARY", StringComparison.OrdinalIgnoreCase) == true;

    private static double? FiniteOrNull(double value) => double.IsFinite(value) ? value : null;

    private static string HashAndCheckEvidence(string path)
    {
        using var stream = File.OpenRead(path);
        string hash = Convert.ToHexString(SHA256.HashData(stream));
        string sidecar = Path.GetFullPath(path) + ".json";
        if (!File.Exists(sidecar)) return hash;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(sidecar));
            if (document.RootElement.TryGetProperty("WavSha256", out JsonElement expected) &&
                !string.Equals(expected.GetString(), hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Capture WAV hash'i tanı kanıtıyla eşleşmiyor: " + path);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Capture tanı JSON'u çözümlenemedi: " + sidecar, ex);
        }
        return hash;
    }

    private static double[] Envelope(FloatWaveData wave)
    {
        int blockFrames = Math.Max(1, wave.SampleRate / 100);
        int blocks = wave.Frames / blockFrames;
        var levels = new double[blocks];
        for (int block = 0; block < blocks; block++)
        {
            double squares = 0;
            for (int frame = 0; frame < blockFrames; frame++)
            {
                double sample = wave.InterleavedSamples[(block * blockFrames + frame) * wave.Channels];
                squares += sample * sample;
            }
            levels[block] = Math.Sqrt(squares / blockFrames);
        }
        return levels;
    }

    private static double? Correlation(double[] first, double[] second, int lag)
    {
        int aStart = Math.Max(0, lag), bStart = Math.Max(0, -lag);
        int count = Math.Min(first.Length - aStart, second.Length - bStart);
        if (count < 3) return null;
        double aMean = 0, bMean = 0;
        for (int i = 0; i < count; i++)
        {
            aMean += first[aStart + i];
            bMean += second[bStart + i];
        }
        aMean /= count;
        bMean /= count;
        double cross = 0, aSquares = 0, bSquares = 0;
        for (int i = 0; i < count; i++)
        {
            double x = first[aStart + i] - aMean;
            double y = second[bStart + i] - bMean;
            cross += x * y;
            aSquares += x * x;
            bSquares += y * y;
        }
        double divisor = Math.Sqrt(aSquares * bSquares);
        return divisor > 0 ? Math.Clamp(cross / divisor, -1, 1) : null;
    }
}
