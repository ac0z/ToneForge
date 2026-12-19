using System.Collections.ObjectModel;
using ToneForge.Audio;

namespace ToneForge.Desktop.ViewModels;

public sealed record AudioRenderEndpointChoice(AudioEndpointInfo Endpoint)
{
    public string ListLabel => $"{Endpoint.Name} · yalnız çıkış keşfi";
}

public sealed record AudioRoutingRow(string Source, string Destination, string Status, string Detail);
public sealed record AudioLatencyBreakdownRow(string Stage, string Value, string Evidence);
public sealed record AudioOutputGateRow(string Gate, string Status, string Detail);
public sealed record AudioSafetyDiagnosticRow(string Name, string Value, string Basis);

public sealed partial class MainViewModel
{
    private readonly LiveOutputSafetyController audioLiveSafetyController = new();
    private AudioRenderEndpointChoice? selectedAudioRenderEndpoint;
    private string audioOutputDiscoveryStatus = "Ses çıkışları taranmadı; fiziksel çıkış kapalı.";

    public ObservableCollection<AudioRenderEndpointChoice> AudioRenderEndpoints { get; } = new();
    public ObservableCollection<AudioRoutingRow> AudioRoutingRows { get; } = new();
    public ObservableCollection<AudioLatencyBreakdownRow> AudioLatencyBreakdownRows { get; } = new();
    public ObservableCollection<AudioOutputGateRow> AudioOutputGateRows { get; } = new();
    public ObservableCollection<AudioSafetyDiagnosticRow> AudioSafetyDiagnosticRows { get; } = new();
    public AsyncCommand AudioEmergencyMuteCommand { get; private set; } = null!;
    public AsyncCommand AudioPhysicalOutputStartCommand { get; private set; } = null!;

    public AudioRenderEndpointChoice? SelectedAudioRenderEndpoint
    {
        get => selectedAudioRenderEndpoint;
        set
        {
            if (ReferenceEquals(selectedAudioRenderEndpoint, value)) return;
            selectedAudioRenderEndpoint = value;
            Raise();
            Raise(nameof(AudioSelectedRenderEndpointDetail));
            RefreshAudioRoutingPresentation();
        }
    }

    public string AudioOutputDiscoveryStatus
    {
        get => audioOutputDiscoveryStatus;
        private set { audioOutputDiscoveryStatus = value; Raise(); }
    }

    public string AudioSelectedRenderEndpointDetail => SelectedAudioRenderEndpoint is null
        ? "Çıkış referansı seçilmedi. Seçilse bile render akışı açılmaz."
        : SelectedAudioRenderEndpoint.Endpoint.Direction != "Render"
            ? "Geçersiz yön: seçilen uç bir render çıkışı değil."
            : $"REFERANS ÇIKIŞ: {SelectedAudioRenderEndpoint.Endpoint.Name} · " +
              $"{SelectedAudioRenderEndpoint.Endpoint.Channels} kanal · " +
              $"{SelectedAudioRenderEndpoint.Endpoint.SampleRate} Hz · " +
              $"{SelectedAudioRenderEndpoint.Endpoint.FormatDescription} · " +
              $"ID: {SelectedAudioRenderEndpoint.Endpoint.Id} · kullanılmıyor; fiziksel yönlendirme doğrulanmadı.";

    public string AudioLiveOutputSafetyStatus =>
        $"{audioLiveSafetyController.State.ToString().ToUpperInvariant()} · canlı akış yok; fiziksel render kapalı. " +
        "Routing doğrulanmadı; acil mute canlı oturum bağlanana kadar devre dışı.";

    public string AudioRoutingSampleRateStatus => SelectedAudioEndpoint is null
        ? "Giriş seçilmedi; örnekleme hızı bilinmiyor. Çıkışla eşleşme doğrulanmadı."
        : SelectedAudioEndpoint.Endpoint.Direction != "Capture"
            ? "Geçersiz giriş yönü; seçili uç capture değil."
        : $"Seçili capture mix formatı: {SelectedAudioEndpoint.Endpoint.SampleRate} Hz, " +
          $"{SelectedAudioEndpoint.Endpoint.Channels} kanal. Çıkış formatıyla canlı eşleşme doğrulanmadı.";

    public string AudioRoutingBufferStatus =>
        "Capture isteği: 100 ms varsayılan WASAPI endpoint buffer. Gerçek boyut ve " +
        "paket oranı yalnız kayıt tanılarında; sanal kuyruk/çıkış bufferı bu panelde ölçülmedi.";

    public string AudioRoutingStreamHealthStatus => AudioIsRecording
        ? "Capture çalışıyor. Paket ve süreksizlik tanıları aşağıda; output underrun/overrun ölçülmüyor."
        : "Canlı çıkış akışı yok. Son capture tanıları aşağıda; output underrun/overrun ölçülmedi.";

    public string AudioCaptureStreamStatus => AudioIsRecording
        ? "AÇIK · yalnız seçili capture girişinden WAV kaydı; DSP→fiziksel çıkış rotası yok."
        : "KAPALI · capture akışı yalnız WAV kaydı açıkça başlatılınca açılır.";

    public string AudioRenderStreamStatus =>
        "KAPALI · seçili çıkış yalnız referanstır; render client başlatılmadı, örnek gönderilmedi.";

    public string AudioFullDuplexStatus =>
        "ETKİN DEĞİL · capture ve render birlikte çalışmıyor; underrun/overflow sonucu yok.";

    public string AudioClockDriftStatus =>
        "ÖLÇÜLMEDİ · iki aktif akışın cihaz saatleri/QPC konumları karşılaştırılmadı. " +
        "Aynı USB aygıtında bile ortak saat varsayılmıyor.";

    public string AudioRoutingValidationStatus
    {
        get
        {
            if (SelectedAudioEndpoint is null || SelectedAudioRenderEndpoint is null)
                return "DOĞRULANMADI · giriş ve çıkış referansları birlikte seçilmedi.";
            AudioEndpointInfo input = SelectedAudioEndpoint.Endpoint;
            AudioEndpointInfo output = SelectedAudioRenderEndpoint.Endpoint;
            if (input.Direction != "Capture" || output.Direction != "Render")
                return "GEÇERSİZ · seçilen uçların capture/render yönü uygun değil.";
            if (input.SampleRate <= 0 || output.SampleRate <= 0 ||
                input.Channels <= 0 || output.Channels <= 0 ||
                input.BitsPerSample <= 0 || output.BitsPerSample <= 0 ||
                string.IsNullOrWhiteSpace(input.FormatDescription) ||
                string.IsNullOrWhiteSpace(output.FormatDescription) ||
                input.FormatDescription.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ||
                output.FormatDescription.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
                return "DOĞRULANMADI · Windows mix biçimi eksik; rota kapalı.";
            bool sameMixFormat = input.SampleRate == output.SampleRate &&
                                 input.Channels == output.Channels &&
                                 input.BitsPerSample == output.BitsPerSample &&
                                 string.Equals(input.FormatDescription,
                                     output.FormatDescription, StringComparison.OrdinalIgnoreCase);
            return sameMixFormat
                ? "YALNIZ FORMAT EŞLEŞİYOR · Windows mix biçimleri aynı; gerçek akış, saat, fiziksel hedef ve geri besleme doğrulanmadı."
                : "FORMAT UYUŞMAZLIĞI · Windows mix biçimleri farklı; dönüştürme/yeniden örnekleme doğrulanmadı, rota kapalı.";
        }
    }

    private void InitializeAudioRouting()
    {
        // A visible control is reserved for a later session coordinator. Until
        // one owns BOTH the safety controller and virtual engine, a UI-only
        // latch would falsely imply that an actual stream was muted.
        AudioEmergencyMuteCommand = new AsyncCommand(() => Task.CompletedTask,
            () => false, HandleAudioError);
        AudioPhysicalOutputStartCommand = new AsyncCommand(() => Task.CompletedTask,
            () => false, HandleAudioError);
        RefreshAudioRoutingPresentation();
    }

    private void RefreshAudioRoutingPresentation()
    {
        Raise(nameof(AudioRoutingSampleRateStatus));
        Raise(nameof(AudioRoutingStreamHealthStatus));
        Raise(nameof(AudioCaptureStreamStatus));
        Raise(nameof(AudioRenderStreamStatus));
        Raise(nameof(AudioFullDuplexStatus));
        Raise(nameof(AudioClockDriftStatus));
        Raise(nameof(AudioRoutingValidationStatus));
        AudioRoutingRows.Clear();
        string captureSource = SelectedAudioEndpoint?.Endpoint.Name ?? "Capture girişi seçilmedi";
        AudioRoutingRows.Add(new AudioRoutingRow(captureSource, "Yerel ham WAV",
            AudioIsRecording ? "CAPTURE AÇIK" : "SEÇİM BEKLİYOR",
            "Yalnız açıkça başlatılan kayıt. PRIMARY/SECONDARY'nin kuru/işlenmiş rolü doğrulanmadı."));
        AudioRoutingRows.Add(new AudioRoutingRow("Yerel WAV", "TONEFORGE DSP → yeni WAV",
            "ÇEVRİMDIŞI", "Altı yazılım efekti dosya üzerinde çalışır; çıkış cihazına bağlanmaz."));
        AudioRoutingRows.Add(new AudioRoutingRow("Capture → DSP", "Sanal sink",
            "ARAYÜZDEN BAŞLATILMAZ", "Canlı sanal akış tanısı ayrı deneydir; bu panelde aktif rota yok."));
        AudioRoutingRows.Add(new AudioRoutingRow("TONEFORGE DSP",
            SelectedAudioRenderEndpoint?.Endpoint.Name ?? "Fiziksel çıkış seçilmedi",
            "ENGELLİ", "Çıkış seçimi yalnız cihaz bilgisini gösterir; render akışı açılmaz, " +
                       "routing ve feedback güvenliği doğrulanmadı."));

        AudioLatencyBreakdownRows.Clear();
        string capturePeriod = SelectedAudioEndpoint?.Endpoint.DevicePeriodMilliseconds is double period &&
                               double.IsFinite(period) && period > 0
            ? $"{period:0.###} ms bildirilen dönem"
            : "ölçülmedi";
        AudioLatencyBreakdownRows.Add(new AudioLatencyBreakdownRow("Capture buffer",
            "ölçülmedi", "Açık full-duplex akışın gerçek doluluğu yok; WAV kayıt tanısı ayrı gösterilir."));
        AudioLatencyBreakdownRows.Add(new AudioLatencyBreakdownRow("Capture aygıt dönemi",
            capturePeriod, "Windows endpoint bildirimi; buffer ve fiziksel gecikme değildir."));
        AudioLatencyBreakdownRows.Add(new AudioLatencyBreakdownRow("DSP işlem süresi",
            "canlı UI'de ölçülmedi", "Phase 6D CLI sanal benchmarkı bu ekranda canlı oturum değildir."));
        AudioLatencyBreakdownRows.Add(new AudioLatencyBreakdownRow("Output queue",
            "ölçülmedi", "Bu arayüze bağlı canlı output queue yok."));
        AudioLatencyBreakdownRows.Add(new AudioLatencyBreakdownRow("Render buffer",
            "ölçülmedi", "Render akışı açılmadı; GetCurrentPadding sonucu yok."));
        AudioLatencyBreakdownRows.Add(new AudioLatencyBreakdownRow("API stream latency",
            "ölçülmedi", "Seçili çift için iki aktif akıştan API gecikmesi alınmadı."));
        AudioLatencyBreakdownRows.Add(new AudioLatencyBreakdownRow("Tahmini uçtan uca",
            "hesaplanmadı", "Eksik buffer/saat/rota verilerinden toplam üretilmez."));
        AudioLatencyBreakdownRows.Add(new AudioLatencyBreakdownRow("Fiziksel round-trip",
            "ölçülmedi", "Harici, doğrulanmış loopback ve fiziksel render deneyi yapılmadı."));

        AudioOutputGateRows.Clear();
        AudioOutputGateRows.Add(new AudioOutputGateRow("Çıkış hedefi",
            SelectedAudioRenderEndpoint is null ? "SEÇİLMEDİ" : "REFERANS",
            "Seçim yalnız envanterdir; fiziksel hedef ve duyulur seviye doğrulanmadı."));
        AudioOutputGateRows.Add(new AudioOutputGateRow("Routing/format",
            "KAPALI", AudioRoutingValidationStatus));
        AudioOutputGateRows.Add(new AudioOutputGateRow("Canlı safety koordinatörü",
            "BAĞLI DEĞİL", "UI, render işçisi ve safety latch aynı oturumu yönetmiyor."));
        AudioOutputGateRows.Add(new AudioOutputGateRow("Fiziksel çıkış izni",
            "YOK", "USB ses dönüşü ürün yolundan çıkarıldı; çıkış komutu kapalı."));

        // There is no desktop-owned physical render worker. Keep all values explicitly
        // tied to the inactive controller or last endpoint scan, never to the virtual CLI.
        AudioSafetyDiagnosticRows.Clear();
        AudioSafetyDiagnosticRows.Add(new AudioSafetyDiagnosticRow("Safety Controller State",
            audioLiveSafetyController.State.ToString().ToUpperInvariant(),
            "Audio Lab denetleyicisi; canlı çıkış oturumu bağlı değil."));
        AudioSafetyDiagnosticRows.Add(new AudioSafetyDiagnosticRow("Emergency Mute",
            audioLiveSafetyController.MuteRequested ? "SESSİZ MANDALI ETKİN" : "MANDAL KAPALI",
            "Canlı render işçisi yok; bu ekran fiziksel akış bağlamaz ve düğme pasiftir."));
        AudioSafetyDiagnosticRows.Add(new AudioSafetyDiagnosticRow("Output Armed / Disarmed",
            "DISARMED", "Fiziksel arm yolu kapalı; USB ses dönüşü ürün yolunda değil."));
        AudioSafetyDiagnosticRows.Add(new AudioSafetyDiagnosticRow("Routing Confidence",
            AudioRoutingValidationStatus.Contains("YALNIZ FORMAT EŞLEŞİYOR", StringComparison.Ordinal)
                ? "YALNIZ METADATA" : "DOĞRULANMADI",
            "Duyulan hedef, direct monitoring ve feedback yolu doğrulanmadı."));
        AudioSafetyDiagnosticRows.Add(new AudioSafetyDiagnosticRow("Last Fault",
            audioLiveSafetyController.Transitions.LastOrDefault(transition =>
                transition.To == LiveOutputSafetyState.Faulted)?.Reason ?? "kayıt yok",
            "Bu ekranın oturum geçmişi; bağlı render işçisi bulunmuyor."));
        AudioSafetyDiagnosticRows.Add(new AudioSafetyDiagnosticRow("Render Queue Health",
            "ÖLÇÜLMEDİ", "Canlı output queue veya WASAPI padding bu ekrana bağlı değil."));
        AudioSafetyDiagnosticRows.Add(new AudioSafetyDiagnosticRow("Output Latency Estimate",
            "HESAPLANMADI", "Capture ve render buffer ölçümleri yok; fiziksel RTT bilinmiyor."));
        AudioSafetyDiagnosticRows.Add(new AudioSafetyDiagnosticRow("Pending Audio Frames",
            "ÖLÇÜLMEDİ", "Render stream kapalı; sıfır frame ölçümü olarak yorumlanmamalı."));
        AudioSafetyDiagnosticRows.Add(new AudioSafetyDiagnosticRow("Device Connection State",
            SelectedAudioRenderEndpoint is null ? "ÇIKIŞ SEÇİLMEDİ" :
                SelectedAudioRenderEndpoint.Endpoint.State == 1 ? "SON TARAMADA ETKİN" : "SON TARAMADA ETKİN DEĞİL",
            "Salt okunur son Windows envanteri; canlı disconnect izlemesi değil."));
    }

    private async Task RefreshAudioRenderEndpointsAsync()
    {
        // MMDevice format discovery only. Enumerate never initializes a render stream.
        // A render-discovery failure must not break the existing capture selector.
        try
        {
            IReadOnlyList<AudioEndpointInfo> endpoints = await Task.Run(() =>
                WasapiEndpointCatalog.Enumerate().Where(item =>
                    string.Equals(item.Direction, "Render", StringComparison.OrdinalIgnoreCase)).ToArray());
            string? previousId = selectedAudioRenderEndpoint?.Endpoint.Id;
            AudioRenderEndpoints.Clear();
            foreach (AudioEndpointInfo endpoint in endpoints.OrderBy(item => item.Name,
                         StringComparer.OrdinalIgnoreCase))
                AudioRenderEndpoints.Add(new AudioRenderEndpointChoice(endpoint));
            SelectedAudioRenderEndpoint = previousId is null ? null :
                AudioRenderEndpoints.FirstOrDefault(item => item.Endpoint.Id == previousId);
            AudioOutputDiscoveryStatus = endpoints.Count == 0
                ? "Etkin render çıkışı bulunamadı. Fiziksel çıkış kapalı."
                : $"{endpoints.Count} render çıkışı keşfedildi; yalnız format bilgisi okunur, ses gönderilmez.";
        }
        catch (Exception ex)
        {
            SelectedAudioRenderEndpoint = null;
            AudioRenderEndpoints.Clear();
            AudioOutputDiscoveryStatus = $"Çıkış keşfi başarısız (0x{ex.HResult:X8}); fiziksel çıkış kapalı.";
            AppendSystem("Audio Lab çıkış keşfi: " + ex, "ERROR");
        }
    }
}
