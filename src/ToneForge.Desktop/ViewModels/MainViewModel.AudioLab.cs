using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using ToneForge.Audio;
using ToneForge.Dsp;
using ToneForge.Offline;
using ToneForge.ToneDoctor;

namespace ToneForge.Desktop.ViewModels;

public sealed record AudioEndpointChoice(AudioEndpointInfo Endpoint)
{
    public string ListLabel => $"{Endpoint.Name} · {SourceLabel}";
    public string SourceLabel => Endpoint.Id == SimulatedAudioCaptureService.EndpointId
        ? "Sentetik sinyal" : Endpoint.Name.Contains("KATANA", StringComparison.OrdinalIgnoreCase)
        ? "KATANA USB Audio" : "Windows ses girişi";
}

public sealed record AudioDurationChoice(int Seconds)
{
    public string Label => $"{Seconds} saniye";
}

public sealed record AudioRecordingRow(string Name, string Detail, string FullPath);
public sealed record AudioHistogramRow(string Interval, long Count, double WidthPercent);
public sealed record AudioStageTimingRow(string Name, string Summary);

public sealed partial class MainViewModel
{
    private const int AudioHistoryLimit = 25;
    private readonly IAudioCaptureService audioCapture;
    private CancellationTokenSource? audioCaptureCancellation;
    private Task<AudioCaptureResult>? audioCaptureTask;
    private readonly object audioSampleSync = new();
    private readonly List<float> audioRecentSamples = new();
    private DateTimeOffset lastAudioUiUpdateUtc = DateTimeOffset.MinValue;
    private int audioAnalysisInFlight;
    private int audioCaptureGeneration;
    private AudioEndpointChoice? selectedAudioEndpoint;
    private AudioDurationChoice? selectedAudioDuration;
    private bool audioIsRecording;
    private bool audioIsRefreshing;
    private string audioDeviceStatus = "Ses girişleri taranmadı.";
    private string audioStatus = "Kayıt kapalı. Bir ses girişini seçin.";
    private string audioWaveformPath = "M 0,45 L 320,45";
    private string audioSpectrumPath = "M 0,88 L 320,88";
    private double audioLeftLevel;
    private double audioRightLevel;
    private string audioRmsText = "—";
    private string audioPeakText = "—";
    private string audioCrestText = "—";
    private string audioCentroidText = "—";
    private string audioRolloffText = "—";
    private string audioNoiseFloorText = "—";
    private string audioDynamicRangeText = "—";
    private string audioClipText = "—";
    private string audioAnalysisSource = "Analiz bekleniyor";
    private AudioRecordingRow? selectedAudioRecording;
    private bool audioOfflineProcessing;
    private string audioOfflineStatus = "İşlemek için yerel bir float32 WAV seçin; canlı çıkış kapalı.";
    private string audioBeforeAfter = "Giriş/çıkış karşılaştırması henüz yok.";
    private string audioSpectralText = "Frekans bandı karşılaştırması henüz yok.";
    private string audioDspCpuText = "Çevrimdışı DSP ölçümü yok; canlı CPU ölçülmedi.";
    private string audioBufferStatus = "Capture buffer ölçümü için kayıt gerekli.";
    private string audioStreamDiagnostics = "Capture akışı ölçümü henüz yok.";
    private string audioDspLatencyText = "Fiziksel round-trip gecikmesi ölçülmedi; canlı çıkış kapalı.";
    private string audioLiveBufferObservation = "Canlı paket/buffer gözlemi için kayıt gerekli; toplam doluluk ölçülmüyor.";
    private string audioTimingSummary = "Paket süre dağılımı henüz ölçülmedi.";
    private string audioDiscontinuityText = "Süreksizlik sayacı için kayıt gerekli.";
    private string audioGcActivityText = "GC ve ayırma tanıları için kayıt gerekli.";
    private string audioProcessingLoadText = "Canlı DSP işlem yükü ölçülmedi; fiziksel çıkış kapalı.";
    private string audioDiagnosticsExportStatus = "Kayıt sonrasında tanı JSON'u WAV yanında oluşur.";
    private string audioComparisonStatus = "PRIMARY ve SECONDARY kayıtları seçildiğinde çevrimdışı karşılaştırılır.";
    private AudioCaptureComparisonChoice? selectedPrimaryComparison;
    private AudioCaptureComparisonChoice? selectedSecondaryComparison;
    private bool audioComparisonProcessing;
    private double audioOfflineInputMeter;
    private double audioOfflineOutputMeter;

    public ObservableCollection<AudioEndpointChoice> AudioCaptureEndpoints { get; } = new();
    public ObservableCollection<AudioDurationChoice> AudioDurations { get; } = new();
    public ObservableCollection<AudioRecordingRow> AudioRecordings { get; } = new();
    public ObservableCollection<AudioCaptureComparisonChoice> AudioPrimaryComparisons { get; } = new();
    public ObservableCollection<AudioCaptureComparisonChoice> AudioSecondaryComparisons { get; } = new();
    public ObservableCollection<AudioHistogramRow> AudioTimingHistogram { get; } = new();
    public ObservableCollection<AudioStageTimingRow> AudioStageTimings { get; } = new();
    public ObservableCollection<string> AudioSuggestions { get; } = new();
    public AsyncCommand RefreshAudioEndpointsCommand { get; private set; } = null!;
    public AsyncCommand StartAudioRecordingCommand { get; private set; } = null!;
    public AsyncCommand StopAudioRecordingCommand { get; private set; } = null!;
    public AsyncCommand AnalyzeSampleAudioCommand { get; private set; } = null!;
    public AsyncCommand ProcessSelectedWavCommand { get; private set; } = null!;
    public AsyncCommand CompareAudioCapturesCommand { get; private set; } = null!;

    public AudioCaptureComparisonChoice? SelectedPrimaryComparison
    {
        get => selectedPrimaryComparison;
        set
        {
            if (ReferenceEquals(selectedPrimaryComparison, value)) return;
            selectedPrimaryComparison = value;
            Raise();
            CompareAudioCapturesCommand?.RaiseCanExecuteChanged();
        }
    }

    public AudioCaptureComparisonChoice? SelectedSecondaryComparison
    {
        get => selectedSecondaryComparison;
        set
        {
            if (ReferenceEquals(selectedSecondaryComparison, value)) return;
            selectedSecondaryComparison = value;
            Raise();
            CompareAudioCapturesCommand?.RaiseCanExecuteChanged();
        }
    }

    public string AudioOutputDirectory { get; }

    public AudioRecordingRow? SelectedAudioRecording
    {
        get => selectedAudioRecording;
        set
        {
            if (ReferenceEquals(selectedAudioRecording, value)) return;
            selectedAudioRecording = value;
            Raise();
            ProcessSelectedWavCommand?.RaiseCanExecuteChanged();
        }
    }

    public bool AudioOfflineProcessing
    {
        get => audioOfflineProcessing;
        private set
        {
            if (audioOfflineProcessing == value) return;
            audioOfflineProcessing = value;
            Raise();
            Raise(nameof(AudioCanSelectEndpoint));
            StartAudioRecordingCommand.RaiseCanExecuteChanged();
            RefreshAudioEndpointsCommand.RaiseCanExecuteChanged();
            ProcessSelectedWavCommand.RaiseCanExecuteChanged();
            CompareAudioCapturesCommand.RaiseCanExecuteChanged();
        }
    }

    public string AudioOfflineStatus { get => audioOfflineStatus; private set { audioOfflineStatus = value; Raise(); } }
    public string AudioBeforeAfter { get => audioBeforeAfter; private set { audioBeforeAfter = value; Raise(); } }
    public string AudioSpectralText { get => audioSpectralText; private set { audioSpectralText = value; Raise(); } }
    public string AudioDspCpuText { get => audioDspCpuText; private set { audioDspCpuText = value; Raise(); } }
    public string AudioBufferStatus { get => audioBufferStatus; private set { audioBufferStatus = value; Raise(); } }
    public string AudioStreamDiagnostics { get => audioStreamDiagnostics; private set { audioStreamDiagnostics = value; Raise(); } }
    public string AudioDspLatencyText { get => audioDspLatencyText; private set { audioDspLatencyText = value; Raise(); } }
    public string AudioLiveBufferObservation { get => audioLiveBufferObservation; private set { audioLiveBufferObservation = value; Raise(); } }
    public string AudioTimingSummary { get => audioTimingSummary; private set { audioTimingSummary = value; Raise(); } }
    public string AudioDiscontinuityText { get => audioDiscontinuityText; private set { audioDiscontinuityText = value; Raise(); } }
    public string AudioGcActivityText { get => audioGcActivityText; private set { audioGcActivityText = value; Raise(); } }
    public string AudioProcessingLoadText { get => audioProcessingLoadText; private set { audioProcessingLoadText = value; Raise(); } }
    public string AudioDiagnosticsExportStatus { get => audioDiagnosticsExportStatus; private set { audioDiagnosticsExportStatus = value; Raise(); } }
    public string AudioComparisonStatus { get => audioComparisonStatus; private set { audioComparisonStatus = value; Raise(); } }
    public double AudioOfflineInputMeter { get => audioOfflineInputMeter; private set { audioOfflineInputMeter = value; Raise(); } }
    public double AudioOfflineOutputMeter { get => audioOfflineOutputMeter; private set { audioOfflineOutputMeter = value; Raise(); } }

    public AudioEndpointChoice? SelectedAudioEndpoint
    {
        get => selectedAudioEndpoint;
        set
        {
            if (ReferenceEquals(selectedAudioEndpoint, value)) return;
            selectedAudioEndpoint = value;
            Raise();
            Raise(nameof(AudioSelectedEndpointDetail));
            StartAudioRecordingCommand?.RaiseCanExecuteChanged();
            RefreshAudioRoutingPresentation();
        }
    }

    public AudioDurationChoice? SelectedAudioDuration
    {
        get => selectedAudioDuration;
        set
        {
            if (ReferenceEquals(selectedAudioDuration, value)) return;
            selectedAudioDuration = value;
            Raise();
            Raise(nameof(AudioSelectedEndpointDetail));
            StartAudioRecordingCommand?.RaiseCanExecuteChanged();
        }
    }

    public string AudioSelectedEndpointDetail
    {
        get
        {
            if (SelectedAudioEndpoint is null)
                return session.IsSimulation
                    ? "Deneme kaydı için 440 Hz sentetik sinyali seçin. Fiziksel giriş ve çıkışlar kapalıdır."
                    : "Kaynak seçilmedi. Kayıt için yalnız bir Windows capture girişi seçilebilir; hoparlöre ses gönderilmez.";
            AudioEndpointInfo endpoint = SelectedAudioEndpoint.Endpoint;
            string duration = SelectedAudioDuration?.Label ?? "süre seçilmedi";
            string period = endpoint.DevicePeriodMilliseconds is double milliseconds
                ? $" · cihaz dönemi {milliseconds:0.0} ms (Windows bildirimi)" : "";
            string support = IsUsableCaptureEndpoint(endpoint) ? "" :
                " · Biçim keşfi eksik; bu girişte kayıt devre dışı.";
            return $"SEÇİLİ KAYIT GİRİŞİ: {endpoint.Name} [{SelectedAudioEndpoint.SourceLabel}] · " +
                   $"{endpoint.Channels} kanal · {endpoint.SampleRate} Hz · {endpoint.FormatDescription} · " +
                   $"{duration} üst sınır{period} · ID: {endpoint.Id} · Çalma/yönlendirme yok.{support}";
        }
    }

    public bool AudioIsRecording
    {
        get => audioIsRecording;
        private set
        {
            if (audioIsRecording == value) return;
            audioIsRecording = value;
            Raise();
            Raise(nameof(AudioCanSelectEndpoint));
            RefreshAudioRoutingPresentation();
            RefreshAudioEndpointsCommand.RaiseCanExecuteChanged();
            StartAudioRecordingCommand.RaiseCanExecuteChanged();
            StopAudioRecordingCommand.RaiseCanExecuteChanged();
            AnalyzeSampleAudioCommand.RaiseCanExecuteChanged();
            ProcessSelectedWavCommand.RaiseCanExecuteChanged();
            CompareAudioCapturesCommand.RaiseCanExecuteChanged();
        }
    }

    public bool AudioCanSelectEndpoint => !audioIsRecording && !audioIsRefreshing &&
                                          !audioOfflineProcessing && !audioComparisonProcessing;

    public string AudioDeviceStatus
    {
        get => audioDeviceStatus;
        private set { audioDeviceStatus = value; Raise(); }
    }

    public string AudioStatus
    {
        get => audioStatus;
        private set { audioStatus = value; Raise(); }
    }

    public string AudioWaveformPath
    {
        get => audioWaveformPath;
        private set { audioWaveformPath = value; Raise(); }
    }

    public string AudioSpectrumPath
    {
        get => audioSpectrumPath;
        private set { audioSpectrumPath = value; Raise(); }
    }

    public double AudioLeftLevel
    {
        get => audioLeftLevel;
        private set { audioLeftLevel = value; Raise(); }
    }

    public double AudioRightLevel
    {
        get => audioRightLevel;
        private set { audioRightLevel = value; Raise(); }
    }

    public string AudioRmsText { get => audioRmsText; private set { audioRmsText = value; Raise(); } }
    public string AudioPeakText { get => audioPeakText; private set { audioPeakText = value; Raise(); } }
    public string AudioCrestText { get => audioCrestText; private set { audioCrestText = value; Raise(); } }
    public string AudioCentroidText { get => audioCentroidText; private set { audioCentroidText = value; Raise(); } }
    public string AudioRolloffText { get => audioRolloffText; private set { audioRolloffText = value; Raise(); } }
    public string AudioNoiseFloorText { get => audioNoiseFloorText; private set { audioNoiseFloorText = value; Raise(); } }
    public string AudioDynamicRangeText { get => audioDynamicRangeText; private set { audioDynamicRangeText = value; Raise(); } }
    public string AudioClipText { get => audioClipText; private set { audioClipText = value; Raise(); } }
    public string AudioAnalysisSource { get => audioAnalysisSource; private set { audioAnalysisSource = value; Raise(); } }

    private void InitializeAudioLab()
    {
        foreach (int seconds in new[] { 5, 10, 30, 60 })
            AudioDurations.Add(new AudioDurationChoice(seconds));
        SelectedAudioDuration = AudioDurations[1];
        RefreshAudioEndpointsCommand = new AsyncCommand(RefreshAudioEndpointsAsync,
            () => !audioIsRecording && !audioIsRefreshing && !audioOfflineProcessing &&
                  !audioComparisonProcessing && !shuttingDown,
            HandleAudioError);
        StartAudioRecordingCommand = new AsyncCommand(StartAudioRecordingAsync,
            () => !audioIsRecording && !audioIsRefreshing && !audioOfflineProcessing &&
                  !audioComparisonProcessing && !shuttingDown &&
                  SelectedAudioEndpoint is { Endpoint: var endpoint } &&
                  IsUsableCaptureEndpoint(endpoint) && SelectedAudioDuration is not null,
            HandleAudioError);
        StopAudioRecordingCommand = new AsyncCommand(StopAudioRecordingAsync,
            () => audioIsRecording, HandleAudioError);
        AnalyzeSampleAudioCommand = new AsyncCommand(AnalyzeSampleAudioAsync,
            () => !audioIsRecording && !audioComparisonProcessing && !shuttingDown,
            HandleAudioError);
        ProcessSelectedWavCommand = new AsyncCommand(ProcessSelectedWavAsync,
            () => !audioIsRecording && !audioOfflineProcessing &&
                  !audioComparisonProcessing && !shuttingDown &&
                  SelectedAudioRecording is { FullPath: var path } && File.Exists(path) &&
                  softwareSettings.Count > 0,
            HandleAudioError);
        CompareAudioCapturesCommand = new AsyncCommand(CompareAudioCapturesAsync,
            () => !audioIsRecording && !audioOfflineProcessing &&
                  !audioComparisonProcessing && !shuttingDown &&
                  SelectedPrimaryComparison is not null && SelectedSecondaryComparison is not null,
            HandleAudioError);
        InitializeAudioRouting();
        RefreshAudioRecordings();
    }

    private async Task RefreshAudioEndpointsAsync()
    {
        if (audioIsRecording || audioIsRefreshing || audioOfflineProcessing ||
            audioComparisonProcessing || shuttingDown) return;
        audioIsRefreshing = true;
        Raise(nameof(AudioCanSelectEndpoint));
        RefreshAudioEndpointsCommand.RaiseCanExecuteChanged();
        StartAudioRecordingCommand.RaiseCanExecuteChanged();
        try
        {
            if (session.IsSimulation)
            {
                bool keepSelection = selectedAudioEndpoint?.Endpoint.Id == SimulatedAudioCaptureService.EndpointId;
                var synthetic = new AudioEndpointChoice(SimulatedAudioCaptureService.Endpoint);
                AudioCaptureEndpoints.Clear();
                AudioCaptureEndpoints.Add(synthetic);
                SelectedAudioEndpoint = keepSelection ? synthetic : null;
                AudioRenderEndpoints.Clear();
                SelectedAudioRenderEndpoint = null;
                AudioDeviceStatus = "Sanal oturumda yalnızca 440 Hz sentetik sinyal kullanılabilir.";
                AudioOutputDiscoveryStatus = "Sanal oturumda Windows ses aygıtları taranmaz.";
                return;
            }
            // Enumeration opens no audio stream. Capture begins only after the user
            // selects a visible endpoint and clicks the Start button.
            IReadOnlyList<AudioEndpointInfo> endpoints = await Task.Run(
                WasapiEndpointCatalog.GetCaptureEndpoints);
            string? previousId = selectedAudioEndpoint?.Endpoint.Id;
            AudioCaptureEndpoints.Clear();
            foreach (AudioEndpointInfo endpoint in endpoints
                         .OrderByDescending(item => item.Name.Contains("KATANA",
                             StringComparison.OrdinalIgnoreCase))
                         .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
                AudioCaptureEndpoints.Add(new AudioEndpointChoice(endpoint));
            SelectedAudioEndpoint = previousId is null ? null :
                AudioCaptureEndpoints.FirstOrDefault(item => item.Endpoint.Id == previousId);
            int katanaCount = endpoints.Count(item => item.Name.Contains("KATANA",
                StringComparison.OrdinalIgnoreCase));
            AudioDeviceStatus = endpoints.Count == 0
                ? "Etkin Windows capture girişi bulunamadı. USB bağlantısını denetleyip yeniden tarayın."
                : $"{endpoints.Count} capture girişi bulundu ({katanaCount} KATANA USB). Kayıt için birini açıkça seçin.";
            await RefreshAudioRenderEndpointsAsync();
        }
        catch (Exception ex)
        {
            SelectedAudioEndpoint = null;
            AudioCaptureEndpoints.Clear();
            AudioDeviceStatus = $"Ses girişleri taranamadı (0x{ex.HResult:X8}); SysEx Diagnostics günlüğündeki Audio Lab hatasını inceleyin.";
            AppendSystem("Audio Lab giriş keşfi: " + ex, "ERROR");
        }
        finally
        {
            audioIsRefreshing = false;
            Raise(nameof(AudioCanSelectEndpoint));
            RefreshAudioEndpointsCommand.RaiseCanExecuteChanged();
            StartAudioRecordingCommand.RaiseCanExecuteChanged();
        }
    }

    private async Task StartAudioRecordingAsync()
    {
        if (audioIsRecording || audioOfflineProcessing || audioComparisonProcessing ||
            selectedAudioEndpoint is null ||
            selectedAudioDuration is null || shuttingDown)
            return;
        AudioEndpointInfo endpoint = selectedAudioEndpoint.Endpoint;
        int seconds = selectedAudioDuration.Seconds;
        // Explicit endpoint identity is passed through to a capture-only service.
        // A fresh service-side endpoint check rejects stale or render IDs.
        Directory.CreateDirectory(AudioOutputDirectory);
        string wavPath = Path.Combine(AudioOutputDirectory,
            $"toneforge-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.wav");
        lock (audioSampleSync)
        {
            audioRecentSamples.Clear();
            lastAudioUiUpdateUtc = DateTimeOffset.MinValue;
        }
        int generation = Interlocked.Increment(ref audioCaptureGeneration);
        audioCaptureCancellation = new CancellationTokenSource();
        IProgress<AudioFrameSnapshot> progress = new DirectAudioProgress(frame =>
            OnAudioFrame(frame, endpoint.Name, generation));
        AudioIsRecording = true;
        AudioAnalysisSource = CaptureSource(endpoint.Name);
        AudioStatus = $"KAYIT: {endpoint.Name} → {wavPath} · en fazla {seconds} saniye. Ses çıkışına yönlendirme yok.";
        AudioLiveBufferObservation = "Capture sürüyor; paket/buffer oranı gelince gösterilir. Toplam doluluk ölçülmez.";
        AudioTimingSummary = "Paket süreleri toplanıyor; dağılım kayıt sonunda gösterilir.";
        AudioTimingHistogram.Clear();
        AudioStageTimings.Clear();
        AudioDiagnosticsExportStatus = "Capture sürüyor; JSON kayıttan sonra üretilecek.";
        CompareAudioCapturesCommand.RaiseCanExecuteChanged();
        try
        {
            audioCaptureTask = Task.Run(() => audioCapture.CaptureAsync(endpoint.Id, wavPath,
                TimeSpan.FromSeconds(seconds), progress, audioCaptureCancellation.Token));
            AudioCaptureResult result = await audioCaptureTask;
            AudioStatus = result.FramesCaptured == 0
                ? "Kayıt tamamlandı ancak ses karesi alınmadı; dosya ve bağlantı incelenmeli."
                : $"WAV kaydedildi: {result.WavPath} · {result.Duration.TotalSeconds:0.0} sn · " +
                  $"{result.FramesCaptured} kare" +
                  (result.StoppedByTimeLimit ? " · süre sınırında durdu." : " · kullanıcı durdurdu.") +
                  (result.DeviceStreamLatencyMilliseconds is double latency
                      ? $" · WASAPI bildirdiği akış gecikmesi {latency:0.0} ms (uçtan uca ölçüm değil)."
                      : "") +
                  (result.DiscontinuityPackets > 0
                      ? $" · {result.DiscontinuityPackets} süreksiz paket görüldü." : "");
            RefreshAudioRecordings();
            SelectedAudioRecording = AudioRecordings.FirstOrDefault(row =>
                string.Equals(row.FullPath, result.WavPath, StringComparison.OrdinalIgnoreCase));
            ApplyCaptureDiagnostics(result.Diagnostics);
            try
            {
                string evidencePath = await Task.Run(() => AudioLabEvidence.Export(result));
                AudioDiagnosticsExportStatus = "Capture tanıları dışa aktarıldı: " + evidencePath;
                RefreshAudioRecordings();
            }
            catch (Exception exportError)
            {
                AudioDiagnosticsExportStatus = "Capture tamamlandı; tanı JSON'u kaydedilemedi: " +
                                               exportError.Message;
                AppendSystem("Audio Lab capture kanıtı: " + exportError, "ERROR");
            }
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref audioCaptureGeneration);
            string partial = ex is AudioCaptureException { PartialWavPath: { Length: > 0 } path }
                ? $" · kısmi dosya: {path}" : "";
            AudioStatus = "Kayıt başarısız / bağlantı kesilmiş olabilir: " + ex.Message + partial;
            if (ex is AudioCaptureException { Diagnostics: { } diagnostics })
                ApplyCaptureDiagnostics(diagnostics);
            if (ex is AudioCaptureException { PartialWavPath: { Length: > 0 } partialPath } captureError)
            {
                try
                {
                    string failurePath = await Task.Run(() => AudioLabEvidence.ExportFailure(
                        partialPath, endpoint.Id, captureError.Message, captureError.Diagnostics));
                    AudioDiagnosticsExportStatus = "Başarısız/kısmi capture tanısı: " + failurePath;
                }
                catch (Exception exportError)
                {
                    AudioDiagnosticsExportStatus = "Kısmi capture tanısı kaydedilemedi: " + exportError.Message;
                    AppendSystem("Audio Lab başarısız capture kanıtı: " + exportError, "ERROR");
                }
            }
            AudioAnalysisSource = "Canlı capture geçersiz · yeniden tarayın";
            SelectedAudioEndpoint = null;
            AudioIsRecording = false;
            await RefreshAudioEndpointsAfterFailureAsync();
            RefreshAudioRecordings();
        }
        finally
        {
            AudioIsRecording = false;
            audioCaptureTask = null;
            audioCaptureCancellation?.Dispose();
            audioCaptureCancellation = null;
            CompareAudioCapturesCommand.RaiseCanExecuteChanged();
        }
    }

    private async Task RefreshAudioEndpointsAfterFailureAsync()
    {
        // Keep the original capture error visible; discovery may still refresh the list.
        string failure = AudioStatus;
        await RefreshAudioEndpointsAsync();
        AudioStatus = failure;
    }

    private Task StopAudioRecordingAsync()
    {
        audioCaptureCancellation?.Cancel();
        AudioStatus = "Kayıt durduruluyor; WAV başlığı tamamlanıyor…";
        return Task.CompletedTask;
    }

    private void OnAudioFrame(AudioFrameSnapshot snapshot, string endpointName, int generation)
    {
        if (snapshot.Channels < 1 || snapshot.SampleRate < 1 ||
            Volatile.Read(ref audioCaptureGeneration) != generation)
            return;
        float[] analysisSamples;
        lock (audioSampleSync)
        {
            int maximumSamples = 4096 * snapshot.Channels;
            audioRecentSamples.AddRange(snapshot.InterleavedSamples);
            if (audioRecentSamples.Count > maximumSamples)
                audioRecentSamples.RemoveRange(0, audioRecentSamples.Count - maximumSamples);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if ((now - lastAudioUiUpdateUtc).TotalMilliseconds < 100 ||
                Interlocked.CompareExchange(ref audioAnalysisInFlight, 1, 0) != 0)
                return;
            lastAudioUiUpdateUtc = now;
            analysisSamples = audioRecentSamples.ToArray();
        }
        // The capture callback only copies a bounded recent window. FFT and
        // chart construction run off the UI and capture threads. At most one
        // analysis result is pending; newer frames replace older ones.
        _ = Task.Run(() =>
        {
            AudioUiFrame? frame = null;
            string? error = null;
            try
            {
                frame = CalculateAudioFrame(analysisSamples, snapshot.SampleRate,
                    snapshot.Channels, CaptureSource(endpointName));
            }
            catch (Exception ex) { error = ex.Message; }
            try
            {
                dispatcher.BeginInvoke(() =>
                {
                    try
                    {
                        if (!shuttingDown && generation == Volatile.Read(ref audioCaptureGeneration))
                        {
                            if (frame is not null)
                            {
                                ApplyAudioFrame(frame);
                                if (AudioIsRecording && snapshot.PacketIndex is long packetIndex)
                                {
                                    string proportion = snapshot.ObservedNextPacketPercentOfBuffer is
                                        double fraction && double.IsFinite(fraction)
                                        ? $"%{fraction:0.0}" : "bilinmiyor";
                                    AudioLiveBufferObservation = $"Canlı polling paketi #{packetIndex}: " +
                                        $"sıradaki paket/buffer oranı {proportion}; bu toplam doluluk " +
                                        "veya gerçek zamanlı callback ölçüsü değildir.";
                                }
                            }
                            else AudioStatus = "Ses analizi geçersiz veri aldı: " + error;
                        }
                    }
                    finally { Interlocked.Exchange(ref audioAnalysisInFlight, 0); }
                });
            }
            catch { Interlocked.Exchange(ref audioAnalysisInFlight, 0); }
        });
    }

    private async Task AnalyzeSampleAudioAsync()
    {
        const int sampleRate = 44100;
        float[] samples = new float[4096 * 2];
        for (int frame = 0; frame < samples.Length / 2; frame++)
        {
            float value = (float)(0.2 * Math.Sin(2 * Math.PI * 440 * frame / sampleRate));
            samples[frame * 2] = value;
            samples[frame * 2 + 1] = value;
        }
        int generation = Interlocked.Increment(ref audioCaptureGeneration);
        AudioUiFrame analyzed = await Task.Run(() => CalculateAudioFrame(samples, sampleRate, 2,
            "SENTETİK 440 Hz · donanım kanıtı değildir"));
        if (shuttingDown || generation != Volatile.Read(ref audioCaptureGeneration)) return;
        ApplyAudioFrame(analyzed);
        AudioStatus = "Sentetik örnek analiz edildi. Gerçek KATANA sesi veya kayıt üretilmedi.";
    }

    private static AudioUiFrame CalculateAudioFrame(float[] samples, int sampleRate, int channels,
        string source)
    {
        ToneDoctorResult analysis = ToneDoctorAnalyzer.Analyze(samples, sampleRate, channels);
        (double left, double right) = MeasureChannelMeters(samples, channels);
        string[] suggestions = analysis.Suggestions.Take(5)
            .Select(suggestion => $"Ön değerlendirme · {suggestion.Message}")
            .ToArray();
        return new AudioUiFrame(source, FormatDb(analysis.RmsDbfs),
            FormatDb(analysis.PeakDbfs), FormatDb(analysis.CrestFactorDb),
            FormatHz(analysis.SpectralCentroidHz), FormatHz(analysis.SpectralRolloffHz),
            FormatDb(analysis.EstimatedNoiseFloorDbfs),
            FormatDb(analysis.ObservedDynamicRangeDb),
            analysis.ClippingDetected ? "OLASI CLIP" : "Clip görülmedi",
            BuildWaveformPath(samples, channels), BuildSpectrumPath(analysis.Spectrum),
            left, right, suggestions.Length == 0
                ? ["Bu kısa pencerede belirgin bir öneri oluşmadı."] : suggestions);
    }

    private void ApplyAudioFrame(AudioUiFrame frame)
    {
        AudioAnalysisSource = frame.Source;
        AudioRmsText = frame.Rms;
        AudioPeakText = frame.Peak;
        AudioCrestText = frame.Crest;
        AudioCentroidText = frame.Centroid;
        AudioRolloffText = frame.Rolloff;
        AudioNoiseFloorText = frame.NoiseFloor;
        AudioDynamicRangeText = frame.DynamicRange;
        AudioClipText = frame.Clip;
        AudioWaveformPath = frame.WaveformPath;
        AudioSpectrumPath = frame.SpectrumPath;
        AudioLeftLevel = frame.LeftMeter;
        AudioRightLevel = frame.RightMeter;
        AudioSuggestions.Clear();
        foreach (string suggestion in frame.Suggestions) AudioSuggestions.Add(suggestion);
    }

    private sealed record AudioUiFrame(string Source, string Rms, string Peak,
        string Crest, string Centroid, string Rolloff, string NoiseFloor,
        string DynamicRange, string Clip, string WaveformPath, string SpectrumPath,
        double LeftMeter, double RightMeter, IReadOnlyList<string> Suggestions);

    private sealed class DirectAudioProgress(Action<AudioFrameSnapshot> callback)
        : IProgress<AudioFrameSnapshot>
    {
        public void Report(AudioFrameSnapshot value) => callback(value);
    }

    private static (double Left, double Right) MeasureChannelMeters(float[] samples, int channels)
    {
        double leftPower = 0, rightPower = 0;
        int frames = samples.Length / channels;
        for (int frame = 0; frame < frames; frame++)
        {
            double left = samples[frame * channels];
            double right = samples[frame * channels + (channels > 1 ? 1 : 0)];
            leftPower += left * left;
            rightPower += right * right;
        }
        return (ToMeter(Math.Sqrt(leftPower / frames)), ToMeter(Math.Sqrt(rightPower / frames)));
    }

    private static double ToMeter(double rms)
    {
        if (rms <= 0) return 0;
        double db = 20 * Math.Log10(rms);
        return Math.Clamp((db + 60) / 60 * 100, 0, 100);
    }

    private static string BuildWaveformPath(float[] samples, int channels)
    {
        int frames = samples.Length / channels;
        if (frames < 2) return "M 0,45 L 320,45";
        var points = new System.Text.StringBuilder("M ");
        for (int i = 0; i < 160; i++)
        {
            int frame = Math.Min(frames - 1, i * (frames - 1) / 159);
            double y = Math.Clamp(45 - samples[frame * channels] * 43, 2, 88);
            if (i > 0) points.Append(" L ");
            points.Append((i * 320d / 159).ToString("0.0", CultureInfo.InvariantCulture));
            points.Append(',');
            points.Append(y.ToString("0.0", CultureInfo.InvariantCulture));
        }
        return points.ToString();
    }

    private static string BuildSpectrumPath(IReadOnlyList<SpectrumBin> bins)
    {
        if (bins.Count == 0) return "M 0,88 L 320,88";
        var points = new System.Text.StringBuilder("M ");
        int written = 0;
        foreach (SpectrumBin bin in bins)
        {
            if (bin.FrequencyHz < 20 || bin.FrequencyHz > 20000) continue;
            double x = Math.Log10(bin.FrequencyHz / 20) / 3 * 320;
            double y = Math.Clamp((0 - bin.LevelDbfs) / 90 * 88, 0, 88);
            if (written++ > 0) points.Append(" L ");
            points.Append(x.ToString("0.0", CultureInfo.InvariantCulture));
            points.Append(',');
            points.Append(y.ToString("0.0", CultureInfo.InvariantCulture));
        }
        return written == 0 ? "M 0,88 L 320,88" : points.ToString();
    }

    private static string FormatDb(double? value) => value is null || !double.IsFinite(value.Value)
        ? "—" : $"{value.Value:0.0} dBFS";
    private static string FormatHz(double? value) => value is null || !double.IsFinite(value.Value)
        ? "—" : $"{value.Value:0} Hz";

    private string CaptureSource(string name) =>
        session.IsSimulation ? $"SENTETİK · {name}" : $"Canlı capture · {name}";

    private bool IsUsableCaptureEndpoint(AudioEndpointInfo endpoint) =>
        (!session.IsSimulation || endpoint.Id == SimulatedAudioCaptureService.EndpointId) &&
        endpoint.Direction == "Capture" && endpoint.State == 1 &&
        endpoint.Channels > 0 && endpoint.SampleRate > 0 &&
        !string.Equals(endpoint.FormatDescription, "Unknown", StringComparison.OrdinalIgnoreCase) &&
        endpoint.Error is null;

    private void RefreshAudioRecordings()
    {
        string? previousPath = SelectedAudioRecording?.FullPath;
        string? previousPrimary = SelectedPrimaryComparison?.WavPath;
        string? previousSecondary = SelectedSecondaryComparison?.WavPath;
        AudioRecordings.Clear();
        AudioPrimaryComparisons.Clear();
        AudioSecondaryComparisons.Clear();
        if (!Directory.Exists(AudioOutputDirectory))
        {
            SelectedAudioRecording = null;
            SelectedPrimaryComparison = null;
            SelectedSecondaryComparison = null;
            return;
        }
        foreach (string path in Directory.EnumerateFiles(AudioOutputDirectory, "*.wav")
                     .OrderByDescending(File.GetLastWriteTimeUtc).Take(AudioHistoryLimit))
        {
            var info = new FileInfo(path);
            string origin = Path.GetFileNameWithoutExtension(path).Contains("-dsp-",
                StringComparison.OrdinalIgnoreCase) ? "işlenmiş yazılım DSP" : "yerel WAV";
            AudioRecordings.Add(new AudioRecordingRow(info.Name,
                $"{info.LastWriteTime:dd.MM.yyyy HH:mm:ss} · {info.Length / 1024d:0} KiB · {origin}",
                info.FullName));
            AudioCaptureResult? result = AudioLabEvidence.ReadResultForWav(info.FullName);
            if (result is null) continue;
            var choice = new AudioCaptureComparisonChoice(
                $"{result.EndpointName} · {info.Name} · {result.SampleRate} Hz", result);
            if (AudioCaptureComparison.IsPrimary(result.EndpointName)) AudioPrimaryComparisons.Add(choice);
            if (AudioCaptureComparison.IsSecondary(result.EndpointName)) AudioSecondaryComparisons.Add(choice);
        }
        SelectedAudioRecording = AudioRecordings.FirstOrDefault(row =>
            string.Equals(row.FullPath, previousPath, StringComparison.OrdinalIgnoreCase));
        SelectedPrimaryComparison = AudioPrimaryComparisons.FirstOrDefault(choice =>
            string.Equals(choice.WavPath, previousPrimary, StringComparison.OrdinalIgnoreCase));
        SelectedSecondaryComparison = AudioSecondaryComparisons.FirstOrDefault(choice =>
            string.Equals(choice.WavPath, previousSecondary, StringComparison.OrdinalIgnoreCase));
    }

    private async Task CompareAudioCapturesAsync()
    {
        if (AudioIsRecording || audioOfflineProcessing || audioComparisonProcessing || shuttingDown ||
            SelectedPrimaryComparison is null || SelectedSecondaryComparison is null) return;
        AudioCaptureResult primary = SelectedPrimaryComparison.Result;
        AudioCaptureResult secondary = SelectedSecondaryComparison.Result;
        SetAudioComparisonProcessing(true);
        AudioComparisonStatus = "İki yerel WAV çevrimdışı çözümleniyor; ses çıkışı ve MIDI açılmıyor.";
        try
        {
            (AudioCaptureComparisonReport report, string path) = await Task.Run(() =>
            {
                AudioCaptureComparisonReport result = AudioCaptureComparison.Compare(primary, secondary);
                return (result, AudioCaptureComparison.Export(result, AudioOutputDirectory));
            });
            string level = report.PrimaryMinusSecondaryRmsDb is double difference
                ? $"PRIMARY−SECONDARY RMS {difference:+0.0;-0.0;0.0} dB"
                : "RMS farkı sessizlik nedeniyle bilinmiyor";
            string correlation = report.BestEnvelopeCorrelation is double coefficient
                ? $"10 ms zarf korelasyonu {coefficient:0.###}, en iyi lag " +
                  $"{report.BestEnvelopeLagMilliseconds} ms (fiziksel gecikme değil)"
                : "eşzamanlı çalım doğrulanmadı; zarf korelasyonu hesaplanmadı";
            AudioComparisonStatus = $"{level}; PRIMARY/SECONDARY spektral ağırlık merkezleri " +
                $"{FormatHz(report.PrimarySpectralCentroidHz)} / " +
                $"{FormatHz(report.SecondarySpectralCentroidHz)}; " + correlation +
                $". Yalnız ölçülen dosyalar karşılaştırıldı. JSON: {path}";
        }
        catch (Exception ex)
        {
            AudioComparisonStatus = "Karşılaştırma başarısız: " + ex.Message;
            AppendSystem("Audio Lab PRIMARY/SECONDARY karşılaştırması: " + ex, "ERROR");
        }
        finally
        {
            SetAudioComparisonProcessing(false);
        }
    }

    private void SetAudioComparisonProcessing(bool value)
    {
        audioComparisonProcessing = value;
        Raise(nameof(AudioCanSelectEndpoint));
        RefreshAudioEndpointsCommand.RaiseCanExecuteChanged();
        StartAudioRecordingCommand.RaiseCanExecuteChanged();
        AnalyzeSampleAudioCommand.RaiseCanExecuteChanged();
        ProcessSelectedWavCommand.RaiseCanExecuteChanged();
        CompareAudioCapturesCommand.RaiseCanExecuteChanged();
    }

    private async Task ProcessSelectedWavAsync()
    {
        if (SelectedAudioRecording is null || AudioIsRecording || AudioOfflineProcessing ||
            audioComparisonProcessing ||
            shuttingDown || softwareSettings.Count == 0) return;
        string input = SelectedAudioRecording.FullPath;
        if (!File.Exists(input))
        {
            AudioOfflineStatus = "Seçilen WAV bulunamadı; kayıt listesini yenileyin.";
            return;
        }
        string output = Path.Combine(AudioOutputDirectory,
            Path.GetFileNameWithoutExtension(input) + "-dsp-" +
            Guid.NewGuid().ToString("N")[..8] + ".wav");
        AudioOfflineProcessing = true;
        AudioOfflineStatus = $"Çevrimdışı işleniyor: {Path.GetFileName(input)} · " +
                             $"{softwareSettings.Count} yazılım efekti · hiçbir ses çıkışına gönderilmiyor.";
        try
        {
            FloatWaveData source = await Task.Run(() => FloatWaveReader.Read(input));
            const int blockFrames = 441;
            DspChain chain = BuildOfflineDspChain(source.SampleRate, source.Channels, blockFrames);
            if (chain.Effects.Count == 0)
                throw new InvalidOperationException("İşlenebilir yazılım efekti atanmadı.");
            double tailSeconds = chain.Effects.Any(effect => !effect.Bypassed &&
                (effect.TypeId is "delay" or "reverb")) ? 1.5 : 0;
            OfflineRenderReport report = await Task.Run(() => OfflineDspRenderer.Render(
                input, output, chain, blockFrames, tailSeconds));
            AudioOfflineInputMeter = ToMeter(report.InputRms);
            AudioOfflineOutputMeter = ToMeter(report.OutputRms);
            AudioBeforeAfter = $"ÖNCE · RMS {FormatLinearDb(report.InputRms)}, " +
                               $"peak {FormatLinearDb(report.InputPeak)}, " +
                               $"olası clip {(report.InputClippingDetected ? "evet" : "hayır")}  |  " +
                               $"SONRA · RMS {FormatLinearDb(report.OutputRms)}, " +
                               $"peak {FormatLinearDb(report.OutputPeak)}, " +
                               $"olası clip {(report.OutputClippingDetected ? "evet" : "hayır")}.";
            AudioSpectralText = "Aynı zaman penceresinde bant değişimi: " +
                                string.Join(" · ", report.AlignedSpectralChange.Select(band =>
                                    band.ChangeDb is double change
                                        ? $"{band.Band} {change:+0.0;-0.0;0.0} dB"
                                        : $"{band.Band} bilinmiyor")) +
                                ". Harmonik distorsiyon: " + report.HarmonicDistortionStatus;
            AudioDspCpuText = $"Çevrimdışı DSP {report.DspWallMilliseconds:0.0} ms · " +
                              $"ses süresine oran %{report.DspWallBudgetPercent:0.0}; " +
                              $"işlem CPU zamanı {report.ProcessCpuMilliseconds:0.0} ms " +
                              "(tüm süreç; canlı akış garantisi değil).";
            string? sidecarWarning = null;
            try
            {
                await Task.Run(() => WriteOfflineEvidence(report, chain));
            }
            catch (Exception ex)
            {
                sidecarWarning = ex.Message;
                AppendSystem("Audio Lab DSP kanıt yan dosyası: " + ex, "ERROR");
            }
            AudioOfflineStatus = sidecarWarning is null
                ? $"İşlenmiş WAV dışa aktarıldı: {report.OutputPath} · kanıt: {report.OutputPath}.json · " +
                  $"{report.OutputFrames} kare (efekt kuyruğu {report.TailFrames} kare) · " +
                  "kaynak korunuyor; fiziksel çıkış yok."
                : $"WAV oluştu: {report.OutputPath}, ancak zincir/özet kanıtı kaydedilemedi: " +
                  sidecarWarning + ". Fiziksel çıkış yok.";
            AudioAnalysisSource = "Çevrimdışı DSP sonucu · ses çıkışına gönderilmedi";
            RefreshAudioRecordings();
            SelectedAudioRecording = AudioRecordings.FirstOrDefault(row =>
                string.Equals(row.FullPath, input, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            AudioOfflineStatus = "Çevrimdışı işleme başarısız: " + ex.Message;
            AppendSystem("Audio Lab çevrimdışı DSP: " + ex, "ERROR");
        }
        finally { AudioOfflineProcessing = false; }
    }

    private static string FormatLinearDb(double value) =>
        value <= 0 ? "−∞ dBFS" : $"{20 * Math.Log10(value):0.0} dBFS";

    private static void WriteOfflineEvidence(OfflineRenderReport report, DspChain chain)
    {
        string sidecar = report.OutputPath + ".json";
        using JsonDocument chainDocument = JsonDocument.Parse(chain.ToJson());
        var evidence = new
        {
            schemaVersion = 1,
            mode = "offline-wav-only",
            generatedAtUtc = DateTimeOffset.UtcNow,
            inputSha256 = Sha256File(report.InputPath),
            outputSha256 = Sha256File(report.OutputPath),
            chain = chainDocument.RootElement.Clone(),
            report,
            safety = "Ses çıkışı veya MIDI açılmadı; fiziksel round-trip gecikmesi ölçülmedi."
        };
        bool created = false;
        try
        {
            using var stream = new FileStream(sidecar, FileMode.CreateNew,
                FileAccess.Write, FileShare.None);
            created = true;
            JsonSerializer.Serialize(stream, evidence, new JsonSerializerOptions { WriteIndented = true });
            stream.Flush(flushToDisk: true);
        }
        catch
        {
            if (created && File.Exists(sidecar)) File.Delete(sidecar);
            throw;
        }
    }

    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private void ApplyCaptureDiagnostics(AudioCaptureDiagnostics diagnostics)
    {
        AudioBufferStatus = AudioLabDiagnosticsPresentation.Buffer(diagnostics);
        AudioTimingSummary = AudioLabDiagnosticsPresentation.TimingSummary(diagnostics);
        AudioDiscontinuityText = AudioLabDiagnosticsPresentation.Discontinuities(diagnostics);
        AudioGcActivityText = AudioLabDiagnosticsPresentation.Gc(diagnostics);
        AudioProcessingLoadText = AudioLabDiagnosticsPresentation.DspLoad(diagnostics);
        AudioTimingHistogram.Clear();
        foreach (AudioHistogramRow row in AudioLabDiagnosticsPresentation.Histogram(
                     diagnostics.PacketProcessingTimingMilliseconds))
            AudioTimingHistogram.Add(row);
        AudioStageTimings.Clear();
        foreach (AudioStageTimingRow row in AudioLabDiagnosticsPresentation.Stages(diagnostics))
            AudioStageTimings.Add(row);
        AudioLiveBufferObservation = "Oturum sonu: " + AudioLabDiagnosticsPresentation.Variant(diagnostics) +
            " Canlı gösterimde yalnız sıradaki tek paketin buffer'a oranı izlenir.";
        AudioStreamDiagnostics = $"{diagnostics.ProcessingModel} · {diagnostics.PacketCount} paket, " +
            $"ilk paket süreksizliği {diagnostics.FirstPacketDiscontinuityCount}, " +
            $"sonraki {diagnostics.LaterDiscontinuityCount}; " +
            $"konum boşluğu {diagnostics.PositionGapFrames} kare (kayıp kanıtı değil); " +
            $"en uzun paket işleme {diagnostics.MaxPacketProcessingMilliseconds:0.###} ms; " +
            $"en uzun buffer tutma {diagnostics.MaxBufferHoldMilliseconds:0.###} ms; " +
            $"decode/WAV/ölçer tepe süreleri " +
            $"{diagnostics.MaxDecodeMilliseconds:0.###}/" +
            $"{diagnostics.MaxWaveWriteMilliseconds:0.###}/" +
            $"{diagnostics.MaxMeterAndProgressMilliseconds:0.###} ms; " +
            $"zaman aykırısı {diagnostics.TimingOutliers.Count}; " +
            $"cihaz dönemini aşan paket işlemesi {diagnostics.PacketProcessingOverDevicePeriodCount}; " +
            $"yeniden başlama {diagnostics.StreamRestartCount}, geçersiz cihaz " +
            $"{diagnostics.DeviceInvalidationCount}, yeniden bağlanma " +
            $"{diagnostics.DeviceReconnectCount}, akış hatası {diagnostics.StreamFailureCount}; " +
            "doğrulanmış kayıp kare " + FormatOptionalCount(diagnostics.VerifiedDroppedFrames) +
            ". Süreç CPU (makine kapasitesi) " +
            FormatOptionalPercent(diagnostics.ProcessCpuPercentOfMachineCapacity) +
            ", GC duraklaması " + FormatOptionalMilliseconds(diagnostics.ProcessGcPauseMilliseconds) +
            ", capture iş parçacığı ayırdığı bayt " +
            FormatOptionalCount(diagnostics.CaptureThreadAllocatedBytes) +
            ", Gen0/1/2: " + FormatOptionalGc(diagnostics.Gen0Collections) + "/" +
            FormatOptionalGc(diagnostics.Gen1Collections) + "/" +
            FormatOptionalGc(diagnostics.Gen2Collections) + ".";
        AudioDspLatencyText = "Capture aygıt periyodu/API akış gecikmesi fiziksel round-trip değildir. " +
                              "DSP algoritma ve canlı yönlendirme gecikmesi ölçülmedi; çıkış kapalı.";
    }

    private static string FormatOptionalCount(long? count) =>
        count?.ToString(CultureInfo.CurrentCulture) ?? "bilinmiyor";
    private static string FormatOptionalGc(int? count) =>
        count?.ToString(CultureInfo.CurrentCulture) ?? "bilinmiyor";
    private static string FormatOptionalPercent(double? value) =>
        value is double number && double.IsFinite(number)
            ? $"%{number:0.0}" : "bilinmiyor";
    private static string FormatOptionalMilliseconds(double? value) =>
        value is double number && double.IsFinite(number)
            ? $"{number:0.###} ms" : "bilinmiyor";

    private void HandleAudioError(Exception ex)
    {
        AudioStatus = "Audio Lab hatası: " + ex.Message;
    }

    private async Task ShutdownAudioLabAsync()
    {
        Interlocked.Increment(ref audioCaptureGeneration);
        audioCaptureCancellation?.Cancel();
        if (audioCaptureTask is not null)
        {
            try { await audioCaptureTask; }
            catch { /* The capture command displays the error before shutdown. */ }
        }
    }
}
