using System.Globalization;
using ToneForge.Audio;

namespace ToneForge.Desktop.ViewModels;

/// <summary>Presentation-only formatting. Called on the UI thread after a capture result arrives.</summary>
public static class AudioLabDiagnosticsPresentation
{
    public static string TimingSummary(AudioCaptureDiagnostics value)
    {
        ArgumentNullException.ThrowIfNull(value);
        AudioTimingDistribution packet = value.PacketProcessingTimingMilliseconds;
        AudioTimingDistribution interval = value.PacketInterarrivalTimingMilliseconds;
        if (packet.Count == 0 && interval.Count == 0)
            return "Paket süre dağılımı bulunmuyor; simülasyon veya eski tanı kaydı olabilir.";
        return "POLLING PAKET İŞLEME · " + Quantiles(packet) + "  |  " +
               "PAKETLER ARASI VARIŞ · " + Quantiles(interval) + ". " +
               "IAudioClient.Start çağrısı " + Ms(value.StreamStartCallDurationMilliseconds) +
               "; Start→ilk paket " + Ms(value.FirstPacketAfterStartMilliseconds) +
               ". Bunlar callback veya fiziksel round-trip gecikmesi değildir.";
    }

    public static IReadOnlyList<AudioHistogramRow> Histogram(AudioTimingDistribution value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Count == 0 || value.HistogramCounts.Count != 6 ||
            value.HistogramUpperBoundsMilliseconds.Count != 5 ||
            value.HistogramCounts.Any(count => count < 0) ||
            value.HistogramCounts.Sum() != value.Count)
            return [];
        string[] labels = ["<1 ms", "1–5 ms", "5–10 ms", "10–20 ms", "20–50 ms", "≥50 ms"];
        return labels.Select((label, index) =>
        {
            long count = value.HistogramCounts[index];
            double fraction = count * 100.0 / value.Count;
            return new AudioHistogramRow($"{label} · {count} paket · %{fraction:0.0}", count, fraction);
        }).ToArray();
    }

    public static string Buffer(AudioCaptureDiagnostics value) =>
        value.EndpointBufferFrames is uint frames
            ? $"Capture buffer API kapasitesi {frames} kare / " +
              $"{Ms(value.EndpointBufferMilliseconds)}. En büyük sıradaki paket " +
              $"{value.MaxNextPacketFrames} kare, buffer'a oranı " +
              Percent(value.MaxNextPacketPercentOfBuffer) +
              "; bu toplam buffer doluluğu değildir. Doğrulanmış overrun " +
              Count(value.VerifiedCaptureOverruns) + ", düşen kare " +
              Count(value.VerifiedDroppedFrames) + "."
            : "Capture buffer API kapasitesi bilinmiyor; toplam doluluk ve xrun doğrulanamadı.";

    public static IReadOnlyList<AudioStageTimingRow> Stages(AudioCaptureDiagnostics value) =>
    [
        new("GetBuffer–ReleaseBuffer tutma", Quantiles(value.BufferHoldTimingMilliseconds)),
        new("Decode", Quantiles(value.DecodeTimingMilliseconds)),
        new("WAV yazma", Quantiles(value.WaveWriteTimingMilliseconds)),
        new("Ölçer / UI bildirimi", Quantiles(value.MeterAndProgressTimingMilliseconds)),
        new("Polling uyku aşımı", Quantiles(value.PollingSleepOvershootTimingMilliseconds))
    ];

    public static string Discontinuities(AudioCaptureDiagnostics value) =>
        $"İlk pakette {value.FirstPacketDiscontinuityCount}, sonraki paketlerde " +
        $"{value.LaterDiscontinuityCount} DATA_DISCONTINUITY; cihaz konum boşluğu " +
        $"{value.PositionGapFrames} kare, gerileme {value.PositionRegressionPackets}, " +
        $"zaman damgası hatası {value.TimestampErrorPackets}. Bayrak tek başına kayıp kare sayısı değildir.";

    public static string Gc(AudioCaptureDiagnostics value) =>
        $"Capture iş parçacığı yönetilen ayırma {Count(value.CaptureThreadAllocatedBytes)} bayt; " +
        $"Gen0/1/2 {Int(value.Gen0Collections)}/{Int(value.Gen1Collections)}/" +
        $"{Int(value.Gen2Collections)}; GC duraklaması {Ms(value.ProcessGcPauseMilliseconds)}; " +
        $"süreç CPU kapasite payı {Percent(value.ProcessCpuPercentOfMachineCapacity)}. " +
        "GC/CPU ölçümü tüm süreci içerir.";

    public static string DspLoad(AudioCaptureDiagnostics value)
    {
        if (!value.CaptureVariant.MemoryOnlyDsp ||
            value.MemoryOnlyDspTimingMilliseconds.Count == 0)
            return "Capture oturumunda bellek içi DSP ölçülmedi; çevrimdışı DSP süresi ayrı gösterilir. " +
                   "Fiziksel ses çıkışı kapalı.";
        return "Yalnız bellek içi DSP (" +
               (value.CaptureVariant.MemoryOnlyDspName ?? "adı bilinmiyor") + "): " +
               Quantiles(value.MemoryOnlyDspTimingMilliseconds) +
               $"; paket süresi bütçesini aşan {value.MemoryOnlyDspOverPacketDurationCount}. " +
               "WAV ham kalır, render yok; bu uçtan uca gecikme değildir.";
    }

    public static string Variant(AudioCaptureDiagnostics value) =>
        "Deney koşulu: ölçer yöntemi " + value.CaptureVariant.MeterMode +
        ", meter ısınması " + Yes(value.CaptureVariant.PrewarmMeter) +
        ", seviye ölçer " + Yes(value.CaptureVariant.EnableMetering) +
        ", UI/progress bildirimi " + Yes(value.CaptureVariant.EnableProgressReporting) +
        $" (her {value.CaptureVariant.ProgressEveryNthPacket}. pakette), " +
        $"istenen buffer {value.CaptureVariant.RequestedEndpointBufferMilliseconds:0.###} ms.";

    private static string Quantiles(AudioTimingDistribution value) => value.Count == 0
        ? "örnek yok"
        : $"n={value.Count}, min {Ms(value.Min)}, ort {Ms(value.Mean)}, " +
          $"p50 {Ms(value.P50)}, p95 {Ms(value.P95)}, p99 {Ms(value.P99)}, " +
          $"max {Ms(value.Max)} (yüzdelikler yaklaşık)";

    private static string Ms(double? value) => value is double number && double.IsFinite(number)
        ? number.ToString("0.###", CultureInfo.CurrentCulture) + " ms" : "bilinmiyor";
    private static string Percent(double? value) => value is double number && double.IsFinite(number)
        ? "%" + number.ToString("0.0", CultureInfo.CurrentCulture) : "bilinmiyor";
    private static string Count(long? value) => value?.ToString(CultureInfo.CurrentCulture) ?? "bilinmiyor";
    private static string Int(int? value) => value?.ToString(CultureInfo.CurrentCulture) ?? "bilinmiyor";
    private static string Yes(bool value) => value ? "açık" : "kapalı";
}
