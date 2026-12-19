using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using ToneForge.AppCore;
using ToneForge.Audio;

namespace ToneForge.Desktop.ViewModels;

public interface IGainExperimentConfirmation
{
    bool Confirm(bool isSimulation);
}

public sealed record ParameterRow(string Name, string Value, string Detail, string Badge, Brush BadgeBrush);

public sealed record DiagnosticRow(string Time, string Source, string Direction, string Summary, string Hex, Brush DirectionBrush);

public sealed record KnowledgeCategoryRow(string Key, string Name, string CountText);

public sealed record KnowledgeRow(string Name, string CurrentValue, string AddressDetail,
    string RangeDetail, string DependencyDetail, string EvidenceDetail, string Caution,
    string VerificationLabel, Brush VerificationBrush);

public sealed record ChainStageRow(string Name, string Source, string Status);

public sealed partial class MainViewModel : INotifyPropertyChanged
{
    private static readonly Brush ReadOnlyBrush = Freeze("#274052");
    private static readonly Brush ExperimentalBrush = Freeze("#675223");
    private static readonly Brush LiveEvidenceBrush = Freeze("#176B59");
    private static readonly Brush PassiveEvidenceBrush = Freeze("#27516A");
    private static readonly Brush CandidateEvidenceBrush = Freeze("#61502B");
    private static readonly Brush TxBrush = Freeze("#E6C36A");
    private static readonly Brush RxBrush = Freeze("#55D6AF");
    private static readonly Brush ErrorBrush = Freeze("#FF8A83");
    private static readonly Brush OtherBrush = Freeze("#9CB4CC");

    private readonly IGainExperimentConfirmation confirmation;
    private readonly Dispatcher dispatcher;
    private readonly DispatcherTimer pollTimer;
    private readonly SemaphoreSlim operationGate = new(1, 1);
    private readonly object shutdownSync = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly IReadOnlyList<EffectAlgorithmRow> allAlgorithms;
    private readonly SimulatedParameterReadSessionFactory? researchReadFactoryOverride;
    private readonly IAmplifierSession session;
    private DeviceSnapshot? snapshot;
    private bool busy;
    private bool manuallyDisconnected;
    private bool masterLowConfirmed;
    private bool physicalKatana50Confirmed;
    private long lastTrafficSequence = -1;
    private string statusMessage = "KATANA aranıyor…";
    private bool shuttingDown;
    private Task? shutdownTask;
    private KnowledgeCategoryRow? selectedEffectCategory;
    private AlgorithmCategoryRow? selectedAlgorithmCategory;
    private EffectAlgorithmRow? selectedAlgorithm;

    public MainViewModel(IAmplifierSession session, IGainExperimentConfirmation confirmation,
        string? presetDirectory = null, SimulatedAudioCaptureService? audioCaptureService = null,
        string? audioOutputDirectory = null,
        SimulatedParameterReadSessionFactory? researchReadFactory = null)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        this.confirmation = confirmation ?? throw new ArgumentNullException(nameof(confirmation));
        if (researchReadFactory is not null && !session.IsSimulation)
            throw new ArgumentException(
                "Araştırma okuma test taşıyıcısı yalnız sanal amfi oturumunda kullanılabilir.",
                nameof(researchReadFactory));
        researchReadFactoryOverride = session.IsSimulation
            ? researchReadFactory ?? SimulatedParameterReadSessionFactory.CreateDemo()
            : null;
        if (audioCaptureService is not null && !session.IsSimulation)
            throw new ArgumentException("Sanal ses kaynağı yalnız sanal amfi oturumunda kullanılabilir.",
                nameof(audioCaptureService));
        // Only every tenth packet carries a bounded UI preview. CLI timing baselines use
        // their separately recorded variant; this desktop choice reduces progress work.
        audioCapture = session.IsSimulation
            ? audioCaptureService ?? new SimulatedAudioCaptureService()
            : new WasapiCaptureService(new CaptureExperimentOptions { ProgressEveryNthPacket = 10 });
        AudioOutputDirectory = audioOutputDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ToneForge", "AudioLab");
        presetStore = new ToneForgePresetStore(presetDirectory);
        dispatcher = Application.Current.Dispatcher;
        this.session.StateChanged += OnSessionStateChanged;
        EffectCatalogLoadResult catalog = EffectCatalogReader.LoadBundled();
        allAlgorithms = catalog.Effects;
        AlgorithmCatalogStatus = catalog.Status;

        ConnectCommand = new AsyncCommand(() => ConnectOrRefreshAsync(),
            () => !busy && !IsConnected, HandleUnexpectedError);
        DisconnectCommand = new AsyncCommand(DisconnectAsync,
            () => !busy && IsConnected, HandleUnexpectedError);
        RefreshCommand = new AsyncCommand(ConnectOrRefreshAsync,
            () => !busy, HandleUnexpectedError);
        GainExperimentCommand = new AsyncCommand(RunGainExperimentAsync,
            () => CanRunGainExperiment, HandleUnexpectedError);
        ClearLogCommand = new AsyncCommand(() =>
        {
            DiagnosticEntries.Clear();
            return Task.CompletedTask;
        }, () => DiagnosticEntries.Count > 0, HandleUnexpectedError);
        SimulateTimeoutCommand = new AsyncCommand(() => SimulateReadFaultAsync(SimulatedReadFault.Timeout),
            () => !busy && session.IsSimulation && IsConnected, HandleUnexpectedError);
        SimulateChecksumCommand = new AsyncCommand(() => SimulateReadFaultAsync(SimulatedReadFault.CorruptChecksum),
            () => !busy && session.IsSimulation && IsConnected, HandleUnexpectedError);
        SimulateDisconnectCommand = new AsyncCommand(SimulateDisconnectAsync,
            () => !busy && session.IsSimulation && IsConnected, HandleUnexpectedError);
        SimulateReconnectCommand = new AsyncCommand(SimulateReconnectAsync,
            () => !busy && session.IsSimulation && !IsConnected, HandleUnexpectedError);

        pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        pollTimer.Tick += async (_, _) => await PollAsync();
        pollTimer.Start();
        BuildKnowledgeCategories();
        BuildAlgorithmCategories();
        BuildChainStages();
        InitializePhase5();
        InitializeResearchReads();
        InitializeAudioLab();
        SetSnapshot(this.session.CurrentSnapshot);
        AppendSystem("Uygulama başladı; yalnız doğrulanmış adresler okunacak.");
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public AsyncCommand ConnectCommand { get; }
    public AsyncCommand DisconnectCommand { get; }
    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand GainExperimentCommand { get; }
    public AsyncCommand ClearLogCommand { get; }
    public AsyncCommand SimulateTimeoutCommand { get; }
    public AsyncCommand SimulateChecksumCommand { get; }
    public AsyncCommand SimulateDisconnectCommand { get; }
    public AsyncCommand SimulateReconnectCommand { get; }

    public ObservableCollection<DiagnosticRow> DiagnosticEntries { get; } = new();
    public ObservableCollection<ParameterRow> AmplifierParameters { get; } = new();
    public ObservableCollection<ParameterRow> EffectParameters { get; } = new();
    public ObservableCollection<KnowledgeCategoryRow> EffectCategories { get; } = new();
    public ObservableCollection<KnowledgeRow> SelectedEffectParameters { get; } = new();
    public ObservableCollection<KnowledgeRow> AdvancedAmplifierParameters { get; } = new();
    public ObservableCollection<ChainStageRow> ChainStages { get; } = new();
    public string KnowledgeSummary
    {
        get
        {
            int researchReads = UniversalParameterRegistry.Katana50.All.Count(parameter =>
                parameter.ReadAccess == ParameterReadAccess.ResearchOnly &&
                parameter.SourceEvidenceLevel == EvidenceLevel.IndependentRead);
            int boundedNs1 = UniversalParameterRegistry.Katana50.All.Count(parameter =>
                parameter.SourceEvidenceLevel == EvidenceLevel.ControlledNs1Write);
            return $"{UniversalParameterRegistry.Katana50.All.Count} katalog alanı · " +
                $"{ParameterCatalog.Readable.Count} otomatik RQ1 + " +
                $"{researchReads} araştırma aracı RQ1 + " +
                $"{boundedNs1} sınırlı NS1 CLI · diğerleri araştırma düzeyinde";
        }
    }
    public ObservableCollection<AlgorithmCategoryRow> AlgorithmCategories { get; } = new();
    public ObservableCollection<EffectAlgorithmRow> FilteredAlgorithms { get; } = new();
    public string AlgorithmCatalogStatus { get; }

    public AlgorithmCategoryRow? SelectedAlgorithmCategory
    {
        get => selectedAlgorithmCategory;
        set
        {
            if (ReferenceEquals(selectedAlgorithmCategory, value)) return;
            selectedAlgorithmCategory = value;
            Raise();
            FilterAlgorithms();
        }
    }

    public EffectAlgorithmRow? SelectedAlgorithm
    {
        get => selectedAlgorithm;
        set
        {
            if (ReferenceEquals(selectedAlgorithm, value)) return;
            selectedAlgorithm = value;
            Raise();
        }
    }

    public KnowledgeCategoryRow? SelectedEffectCategory
    {
        get => selectedEffectCategory;
        set
        {
            if (ReferenceEquals(selectedEffectCategory, value)) return;
            selectedEffectCategory = value;
            Raise();
            BuildKnowledgeRows();
        }
    }

    public bool MasterLowConfirmed
    {
        get => masterLowConfirmed;
        set
        {
            if (masterLowConfirmed == value) return;
            masterLowConfirmed = value;
            Raise();
            Raise(nameof(GainGateReason));
            GainExperimentCommand.RaiseCanExecuteChanged();
        }
    }

    public bool PhysicalKatana50Confirmed
    {
        get => physicalKatana50Confirmed;
        set
        {
            if (physicalKatana50Confirmed == value) return;
            physicalKatana50Confirmed = value;
            Raise();
            Raise(nameof(GainGateReason));
            GainExperimentCommand.RaiseCanExecuteChanged();
            ResearchReadCommand?.RaiseCanExecuteChanged();
            Raise(nameof(ResearchReadGateReason));
        }
    }

    public string MasterConfirmationLabel => session.IsSimulation
        ? "Sanal Gain deneyini çalıştırmak istiyorum"
        : "Fiziksel MASTER ses düğmesi düşük ve güvenli düzeyde";
    public Visibility SimulationToolsVisibility => session.IsSimulation ? Visibility.Visible : Visibility.Collapsed;
    public Visibility HardwareConfirmationVisibility => session.IsSimulation ? Visibility.Collapsed : Visibility.Visible;
    public string DeviceLabel => Safe(snapshot?.DeviceLabel, session.IsSimulation ? "Sanal KATANA-50" : "KATANA-50 aranıyor");
    public string InputPortName => Safe(snapshot?.InputPortName, "—");
    public string OutputPortName => Safe(snapshot?.OutputPortName, "—");
    public string FirmwareLabel => Safe(snapshot?.FirmwareLabel, "Bilinmiyor");
    public string SnapshotTimeText => IsConnected
        ? $"Son bağımsız okuma: {snapshot!.SampledAtUtc.ToLocalTime():dd.MM.yyyy HH:mm:ss}"
        : "Güncel doğrulanmış parametre snapshot'ı yok.";
    public string TemporaryGainText => Format(snapshot?.TemporaryGain);
    public string ValidationStatus
    {
        get
        {
            if (!IsConnected) return "Parametre doğrulaması bekleniyor.";
            int count = 0;
            if (snapshot?.AmpTypeRaw is not null) count++;
            if (snapshot?.PanelGain is not null) count++;
            if (snapshot?.TemporaryGain is not null) count++;
            if (snapshot?.Volume is not null) count++;
            if (snapshot?.Bass is not null) count++;
            if (snapshot?.Middle is not null) count++;
            if (snapshot?.Treble is not null) count++;
            if (snapshot?.Presence is not null) count++;
            if (snapshot?.BoosterMod is not null) count++;
            if (snapshot?.DelayFx is not null) count++;
            if (snapshot?.Reverb is not null) count++;
            string suffix = session.IsSimulation ? " · SANAL" : " · GERÇEK CİHAZ";
            return $"Doğrulanan tekil RQ1 yanıtı: {count}/11{suffix}";
        }
    }
    public string StatusMessage
    {
        get => statusMessage;
        private set { statusMessage = value; Raise(); }
    }

    private ConnectionState State => snapshot?.State ?? ConnectionState.Disconnected;
    private bool IsConnected => State is ConnectionState.Connected or ConnectionState.Simulation;
    private bool CanRunGainExperiment => !busy && IsConnected && MasterLowConfirmed &&
        (session.IsSimulation || PhysicalKatana50Confirmed) &&
        snapshot?.TemporaryGain == 96 && snapshot?.GainWriteLocked != true;

    public string ConnectionLabel => State switch
    {
        ConnectionState.Connected => "BAĞLI · KATANA",
        ConnectionState.Simulation => "SANAL MOD",
        ConnectionState.Available => "CİHAZ HAZIR",
        ConnectionState.Busy => "PORT MEŞGUL",
        ConnectionState.Error => "BAĞLANTI HATASI",
        _ => "BAĞLI DEĞİL"
    };

    public Brush StatusBrush => State switch
    {
        ConnectionState.Connected or ConnectionState.Simulation => Freeze("#176B59"),
        ConnectionState.Busy => Freeze("#7A5B25"),
        ConnectionState.Error => Freeze("#853D44"),
        ConnectionState.Available => Freeze("#2C5E78"),
        _ => Freeze("#354256")
    };

    public string GainGateReason
    {
        get
        {
            if (!IsConnected) return "Önce amfi veya sanal adaptöre bağlanın.";
            if (snapshot?.GainWriteLocked == true)
                return "Yazma kilitli: " + Safe(snapshot.GainWriteLockReason,
                    "önceki Gain işlemi veya kurtarma günlüğü incelenmeli.");
            if (snapshot?.TemporaryGain != 96)
                return "Deney kilitli: başlangıç ham Gain 96 değil. Başka değere yazma desteği yok.";
            if (!MasterLowConfirmed)
                return session.IsSimulation
                    ? "Sanal deneyi etkinleştirmek için kutuyu işaretleyin."
                    : "Deney için MASTER ses düzeyini düşürüp kutuyu işaretleyin.";
            if (!session.IsSimulation && !PhysicalKatana50Confirmed)
                return "Deney için fiziksel model etiketinin KATANA-50 olduğunu doğrulayın.";
            return "Hazır: onay penceresinden sonra 96 → 95 → 96 uygulanır ve iki okuma ile doğrulanır.";
        }
    }

    public async Task InitializeAsync()
    {
        await Task.WhenAll(ConnectOrRefreshAsync(), RefreshAudioEndpointsAsync());
    }

    public Task ShutdownAsync()
    {
        lock (shutdownSync)
            return shutdownTask ??= ShutdownCoreAsync();
    }

    private async Task ShutdownCoreAsync()
    {
        shuttingDown = true;
        pollTimer.Stop();
        lifetime.Cancel();
        await ShutdownAudioLabAsync();
        await operationGate.WaitAsync();
        try
        {
            session.StateChanged -= OnSessionStateChanged;
            try { await session.DisconnectAsync(); }
            finally { session.Dispose(); }
        }
        finally
        {
            operationGate.Release();
            lifetime.Dispose();
        }
    }

    private async Task PollAsync()
    {
        if (shuttingDown || busy || manuallyDisconnected || session.IsSimulation) return;
        await ConnectOrRefreshAsync(true);
    }

    private Task ConnectOrRefreshAsync() => ConnectOrRefreshAsync(false);

    private Task ConnectOrRefreshAsync(bool automatic)
    {
        if (!automatic) manuallyDisconnected = false;
        return RunSerializedAsync(async token =>
        {
            if (!IsConnected)
            {
                await session.ConnectAsync(token);
                SetSnapshot(session.CurrentSnapshot);
            }
            if (IsConnected)
                SetSnapshot(await session.RefreshAsync(token));
            StatusMessage = snapshot?.Error ?? (IsConnected
                ? "Parametreler bağımsız RQ1 okumalarıyla güncellendi."
                : "Cihaz henüz kullanılamıyor; bağlantı otomatik izleniyor.");
            if (!automatic || IsConnected) AppendSystem(StatusMessage);
        }, automatic ? "Otomatik algılama" : "Bağlan / yenile");
    }

    private Task DisconnectAsync() => RunSerializedAsync(async _ =>
    {
        manuallyDisconnected = true;
        await session.DisconnectAsync();
        SetSnapshot(session.CurrentSnapshot);
        StatusMessage = "Bağlantı kullanıcı tarafından kapatıldı.";
        AppendSystem(StatusMessage);
    }, "Bağlantıyı kes");

    private Task RunGainExperimentAsync()
    {
        if (!CanRunGainExperiment) return Task.CompletedTask;
        if (!confirmation.Confirm(session.IsSimulation))
        {
            AppendSystem("Gain deneyi kullanıcı tarafından iptal edildi.");
            return Task.CompletedTask;
        }
        return RunSerializedAsync(async token =>
        {
            // The service performs a durable pre-read, exact-value gate, DT1,
            // RQ1 verification, restore, and independent restore verification.
            GainExperimentResult result = await session.RunGainExperimentAsync(
                masterLowConfirmed: MasterLowConfirmed,
                physicalKatana50Confirmed: !session.IsSimulation && PhysicalKatana50Confirmed,
                cancellationToken: token);
            bool complete = result.Status == "Restored" && result.IsRestored;
            DeviceSnapshot postExperiment = session.CurrentSnapshot;
            string incompleteDetail = postExperiment.GainWriteLocked
                ? "Yeni DT1 kilitlendi: " + Safe(postExperiment.GainWriteLockReason,
                    "işlem veya günlüğün sonucu incelenmeli.")
                : "Yeni denemeden önce cihaz durumunu yeniden doğrulayın.";
            StatusMessage = complete
                ? $"Gain geri yüklendi: {result.Original} → {result.Changed} → {result.Restored}."
                : $"Gain deneyi tamamlanmadı: {result.Status}. {result.Error} {incompleteDetail}";
            AppendSystem(StatusMessage, complete ? "RESULT" : "ERROR");
            MasterLowConfirmed = false;
            PhysicalKatana50Confirmed = false;
            if (complete)
                SetSnapshot(await session.RefreshAsync(token));
            else
                SetSnapshot(postExperiment);
        }, "Gain deneyi");
    }

    private Task SimulateReadFaultAsync(SimulatedReadFault fault) => RunSerializedAsync(async token =>
    {
        if (session is not SimulatedAmplifierSession simulated) return;
        simulated.EnqueueReadFault(fault);
        SetSnapshot(await session.RefreshAsync(token));
        StatusMessage = snapshot?.Error ?? $"Sanal {fault} senaryosu tamamlandı.";
        AppendSystem(StatusMessage, snapshot?.State == ConnectionState.Error ? "ERROR" : "INFO");
    }, $"Sanal {fault} testi");

    private Task SimulateDisconnectAsync() => RunSerializedAsync(async token =>
    {
        if (session is not SimulatedAmplifierSession simulated) return;
        simulated.DisconnectDevice();
        SetSnapshot(await session.RefreshAsync(token));
        StatusMessage = "Sanal MIDI bağlantısı kesildi; parametreler doğrulanmış değer olarak gösterilmez.";
        AppendSystem(StatusMessage, "ERROR");
    }, "Sanal kopma testi");

    private Task SimulateReconnectAsync() => RunSerializedAsync(async token =>
    {
        if (session is not SimulatedAmplifierSession simulated) return;
        simulated.ReconnectDevice();
        await session.ConnectAsync(token);
        SetSnapshot(session.CurrentSnapshot);
        SetSnapshot(await session.RefreshAsync(token));
        StatusMessage = "Sanal cihaz yeniden bağlandı; tekil okumalar yenilendi.";
        AppendSystem(StatusMessage);
    }, "Sanal yeniden bağlanma");

    private async Task RunSerializedAsync(Func<CancellationToken, Task> action, string operation)
    {
        if (shuttingDown || !await operationGate.WaitAsync(0)) return;
        SetBusy(true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(50));
        try
        {
            await action(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = $"{operation}: zaman aşımı veya iptal. Cihaz durumu yeniden doğrulanmalı.";
            AppendSystem(StatusMessage, "ERROR");
            SetSnapshot(session.CurrentSnapshot);
        }
        catch (Exception ex)
        {
            StatusMessage = $"{operation}: {ex.Message}";
            AppendSystem(StatusMessage, "ERROR");
            SetSnapshot(session.CurrentSnapshot);
        }
        finally
        {
            AppendNewTraffic();
            SetBusy(false);
            operationGate.Release();
        }
    }

    private void OnSessionStateChanged(object? sender, EventArgs e)
    {
        if (shuttingDown) return;
        _ = dispatcher.BeginInvoke(() =>
        {
            if (shuttingDown) return;
            SetSnapshot(session.CurrentSnapshot);
        });
    }

    private void SetSnapshot(DeviceSnapshot value)
    {
        bool previouslyConnected = IsConnected;
        bool wasGainLocked = snapshot?.GainWriteLocked == true;
        bool newSample = snapshot is not null && value.SampledAtUtc != snapshot.SampledAtUtc;
        snapshot = value;
        bool nowConnected = IsConnected;
        // A physical MASTER confirmation applies to one uninterrupted device
        // session. A reconnect, failed read, or lost link requires a fresh check.
        if (!nowConnected || !previouslyConnected || !string.IsNullOrWhiteSpace(value.Error))
        {
            MasterLowConfirmed = false;
            PhysicalKatana50Confirmed = false;
            ClearResearchReadEvidence();
        }
        else if (newSample)
        {
            // A channel/effect may have changed between snapshots. The previous
            // research address sample must not masquerade as this snapshot's value.
            ClearResearchReadEvidence();
        }
        if (value.GainWriteLocked && !wasGainLocked)
            AppendSystem("Gain yazma kilidi: " + Safe(value.GainWriteLockReason,
                "önceki işlemin sonucu belirsiz."), "ERROR");
        Raise(nameof(ConnectionLabel));
        Raise(nameof(StatusBrush));
        Raise(nameof(DeviceLabel));
        Raise(nameof(InputPortName));
        Raise(nameof(OutputPortName));
        Raise(nameof(FirmwareLabel));
        Raise(nameof(SnapshotTimeText));
        Raise(nameof(TemporaryGainText));
        Raise(nameof(ValidationStatus));
        Raise(nameof(GainGateReason));
        Raise(nameof(SafetySummary));
        Raise(nameof(ResearchReadGateReason));
        BuildParameterRows();
        BuildKnowledgeRows();
        UpdateCommands();
    }

    private void BuildParameterRows()
    {
        AmplifierParameters.Clear();
        AmplifierParameters.Add(new("Amp Type", Safe(snapshot?.AmpTypeLabel, "—"),
            "PANEL · 00 00 04 20", "READ-ONLY", ReadOnlyBrush));
        AmplifierParameters.Add(new("Gain", Format(snapshot?.PanelGain),
            "PANEL düğme konumu · 00 00 04 21", "READ-ONLY", ReadOnlyBrush));
        AmplifierParameters.Add(new("Volume", Format(snapshot?.Volume),
            "PANEL · 00 00 04 22", "READ-ONLY", ReadOnlyBrush));
        AmplifierParameters.Add(new("Bass", Format(snapshot?.Bass),
            "PANEL · 00 00 04 23", "READ-ONLY", ReadOnlyBrush));
        AmplifierParameters.Add(new("Middle", Format(snapshot?.Middle),
            "PANEL · 00 00 04 24", "READ-ONLY", ReadOnlyBrush));
        AmplifierParameters.Add(new("Treble", Format(snapshot?.Treble),
            "PANEL · 00 00 04 25", "READ-ONLY", ReadOnlyBrush));
        AmplifierParameters.Add(new("Presence", Format(snapshot?.Presence),
            "Yazılımsal PANEL alanı · 00 00 04 26", "READ-ONLY", ReadOnlyBrush));

        EffectParameters.Clear();
        EffectParameters.Add(new("Booster / Modulation", Format(snapshot?.BoosterMod),
            "Birleşik PANEL kodu · 00 00 04 27", "READ-ONLY", ReadOnlyBrush));
        EffectParameters.Add(new("Delay / FX", Format(snapshot?.DelayFx),
            "Birleşik PANEL kodu · 00 00 04 28", "READ-ONLY", ReadOnlyBrush));
        EffectParameters.Add(new("Reverb", Format(snapshot?.Reverb),
            "PANEL kodu · 00 00 04 29", "READ-ONLY", ReadOnlyBrush));
    }

    private void BuildKnowledgeCategories()
    {
        EffectCategories.Clear();
        var groups = UniversalParameterRegistry.Katana50.All
            .Where(parameter => parameter.Category != "Amplifier")
            .GroupBy(parameter => parameter.Category)
            .OrderBy(group => CategoryOrder(group.Key))
            .ThenBy(group => group.Key, StringComparer.Ordinal);
        foreach (var group in groups)
            EffectCategories.Add(new KnowledgeCategoryRow(group.Key, CategoryName(group.Key),
                $"{group.Count()} kayıt · KATANA DSP"));
        SelectedEffectCategory = EffectCategories.FirstOrDefault();
    }

    private void BuildKnowledgeRows()
    {
        AdvancedAmplifierParameters.Clear();
        foreach (var parameter in UniversalParameterRegistry.Katana50.All.Where(parameter =>
                     parameter.Category == "Amplifier" && parameter.ReadAccess != ParameterReadAccess.Operational))
            AdvancedAmplifierParameters.Add(CreateKnowledgeRow(parameter));

        SelectedEffectParameters.Clear();
        if (SelectedEffectCategory is null) return;
        foreach (var parameter in UniversalParameterRegistry.Katana50.All.Where(parameter =>
                     parameter.Category == SelectedEffectCategory.Key))
            SelectedEffectParameters.Add(CreateKnowledgeRow(parameter));
    }

    private KnowledgeRow CreateKnowledgeRow(UniversalParameterDescriptor parameter)
    {
        // Candidate addresses remain documentation only. A live value is shown
        // solely for the existing eleven independently validated RQ1 fields.
        int? value = IsConnected && parameter.ReadAccess == ParameterReadAccess.Operational
            ? snapshot?.GetRawValue(parameter.Key)
            : null;
        bool hasLiveValue = value.HasValue;
        string verification = hasLiveValue
            ? session.IsSimulation ? "SANAL RQ1" : "CANLI RQ1"
            : parameter.ReadAccess == ParameterReadAccess.Operational ? "OKUMA BEKLENİYOR"
            : parameter.SourceEvidenceLevel switch
            {
                EvidenceLevel.PassiveTraffic => "PASİF İZ",
                EvidenceLevel.PackageMapped => "PAKET HARİTASI",
                EvidenceLevel.Candidate => "ADAY",
                EvidenceLevel.IndependentRead => "BAĞIMSIZ RQ1 · ARAŞTIRMA ARACI",
                EvidenceLevel.ControlledGainWrite => "GAIN DENEYİ",
                EvidenceLevel.ControlledNs1Write => "NS1 47↔48 · CLI DENEYİ",
                _ => "DOĞRULANMADI"
            };
        Brush badge = hasLiveValue ? LiveEvidenceBrush
            : parameter.ReadAccess == ParameterReadAccess.Operational ? ReadOnlyBrush
            : parameter.SourceEvidenceLevel == EvidenceLevel.ControlledNs1Write ? ExperimentalBrush
            : parameter.SourceEvidenceLevel is EvidenceLevel.PassiveTraffic or EvidenceLevel.IndependentRead
                ? PassiveEvidenceBrush : CandidateEvidenceBrush;
        string scope = parameter.MemoryScope switch
        {
            MemoryScope.Panel => "PANEL",
            MemoryScope.Temporary => "GEÇİCİ BELLEK",
            MemoryScope.System => "SİSTEM",
            _ => "BELLEK TÜRÜ BELİRSİZ"
        };
        string address = string.IsNullOrWhiteSpace(parameter.AddressHex)
            ? "Adres doğrulanmadı"
            : $"{parameter.AddressHex} · {parameter.DataLength} bayt";
        string range = parameter.MinimumValue is int min && parameter.MaximumValue is int max
            ? $"Doğrulanmış deney penceresi: {min}–{max}"
            : "Tam değer aralığı doğrulanmadı";
        string dependencies = parameter.Dependencies.Count > 0
            ? "Etki bağlamı: " + string.Join("; ", parameter.Dependencies.Select(dependency =>
                $"{dependency.Key}: {dependency.Note}"))
            : "";
        string evidence = parameter.EvidencePaths.Count > 0
            ? "Kanıt: " + string.Join(", ", parameter.EvidencePaths.Take(2)
                .Select(ShortEvidenceLabel))
            : "Kanıt: araştırma bekliyor";
        return new KnowledgeRow(parameter.DisplayName,
            hasLiveValue ? value!.Value.ToString() : "—", $"{scope} · {address}",
            range, dependencies, evidence, parameter.Caution,
            verification, badge);
    }

    private void BuildChainStages()
    {
        ChainStages.Clear();
        foreach (string name in new[]
                 { "Giriş", "Booster", "Preamp", "Mod / FX", "Delay", "Reverb", "Kabin", "Çıkış" })
            ChainStages.Add(new ChainStageRow(name, "KATANA DSP", "Sıra araştırılıyor"));
    }

    private void BuildAlgorithmCategories()
    {
        AlgorithmCategories.Clear();
        AlgorithmCategories.Add(new AlgorithmCategoryRow("all", "Tüm aileler",
            $"{allAlgorithms.Count} statik kayıt"));
        foreach (var group in allAlgorithms.GroupBy(effect => effect.Category)
                     .OrderBy(group => AlgorithmCategoryOrder(group.Key))
                     .ThenBy(group => group.Key, StringComparer.Ordinal))
            AlgorithmCategories.Add(new AlgorithmCategoryRow(group.Key,
                AlgorithmCategoryName(group.Key), $"{group.Count()} statik kayıt"));
        SelectedAlgorithmCategory = AlgorithmCategories[0];
    }

    private void FilterAlgorithms()
    {
        string? previousId = SelectedAlgorithm?.Id;
        FilteredAlgorithms.Clear();
        foreach (EffectAlgorithmRow effect in allAlgorithms.Where(effect =>
                     SelectedAlgorithmCategory is null || SelectedAlgorithmCategory.Key == "all" ||
                     effect.Category == SelectedAlgorithmCategory.Key))
            FilteredAlgorithms.Add(effect);
        SelectedAlgorithm = FilteredAlgorithms.FirstOrDefault(effect => effect.Id == previousId)
            ?? FilteredAlgorithms.FirstOrDefault();
    }

    private static int AlgorithmCategoryOrder(string key) => key switch
    {
        "booster" => 0, "modulation" => 1, "dynamics-filter" => 2,
        "pitch" => 3, "eq" => 4, "delay" => 5, "reverb" => 6, _ => 99
    };

    private static string AlgorithmCategoryName(string key) => key switch
    {
        "booster" => "Booster / sürüş",
        "modulation" => "Modülasyon",
        "dynamics-filter" => "Dinamik / filtre / simülasyon",
        "pitch" => "Perde",
        "eq" => "EQ",
        "delay" => "Delay",
        "reverb" => "Reverb",
        _ => key
    };

    private static int CategoryOrder(string name) => name switch
    {
        "Booster" => 0, "Modulation" => 1, "FX" => 2, "Delay" => 3,
        "Reverb" => 4, "Noise Suppressor" => 5, "EQ" => 6,
        "Cabinet" => 7, "Signal Chain" => 8, _ => 99
    };

    private static string CategoryName(string name) => name switch
    {
        "Booster" => "Booster",
        "Modulation" => "Modulation",
        "FX" => "FX",
        "Delay" => "Delay",
        "Reverb" => "Reverb",
        "Noise Suppressor" => "Noise Suppressor",
        "EQ" => "EQ · Parametrik / Grafik",
        "Cabinet" => "Cabinet",
        "Signal Chain" => "Signal Chain",
        _ => name
    };

    private static string ShortEvidenceLabel(string path) =>
        path.Contains("addressmap_gt.json", StringComparison.OrdinalIgnoreCase)
            ? "kurulu addressmap_gt.json"
            : path.Replace('\\', '/');

    private void AppendNewTraffic()
    {
        IReadOnlyList<TrafficEntry> traffic = session.Traffic;
        foreach (TrafficEntry entry in traffic)
        {
            if (entry.Sequence <= lastTrafficSequence) continue;
            AppendDiagnostic(new DiagnosticRow(
                entry.TimeUtc.ToLocalTime().ToString("HH:mm:ss"),
                entry.IsSimulation ? "SANAL" : "GERÇEK",
                entry.Direction,
                $"{entry.Operation} · {entry.Outcome}",
                entry.Hex,
                DirectionColor(entry.Direction)));
            lastTrafficSequence = entry.Sequence;
        }
    }

    private void AppendSystem(string message, string direction = "INFO") =>
        AppendDiagnostic(new DiagnosticRow(DateTimeOffset.Now.ToString("HH:mm:ss"),
            session.IsSimulation ? "SANAL" : "GERÇEK", direction,
            message, "", DirectionColor(direction)));

    private void AppendDiagnostic(DiagnosticRow entry)
    {
        DiagnosticEntries.Add(entry);
        while (DiagnosticEntries.Count > 120) DiagnosticEntries.RemoveAt(0);
        ClearLogCommand.RaiseCanExecuteChanged();
    }

    private void SetBusy(bool value)
    {
        busy = value;
        UpdateCommands();
    }

    private void UpdateCommands()
    {
        ConnectCommand.RaiseCanExecuteChanged();
        DisconnectCommand.RaiseCanExecuteChanged();
        RefreshCommand.RaiseCanExecuteChanged();
        GainExperimentCommand.RaiseCanExecuteChanged();
        SimulateTimeoutCommand.RaiseCanExecuteChanged();
        SimulateChecksumCommand.RaiseCanExecuteChanged();
        SimulateDisconnectCommand.RaiseCanExecuteChanged();
        SimulateReconnectCommand.RaiseCanExecuteChanged();
        NewPresetCommand?.RaiseCanExecuteChanged();
        SavePresetCommand?.RaiseCanExecuteChanged();
        LoadPresetCommand?.RaiseCanExecuteChanged();
        UpdatePedalboardCommands();
        ResearchReadCommand?.RaiseCanExecuteChanged();
    }

    private void HandleUnexpectedError(Exception ex)
    {
        StatusMessage = ex.Message;
        AppendSystem($"Beklenmeyen UI hatası: {ex.Message}", "ERROR");
    }

    private static Brush DirectionColor(string direction) => direction.ToUpperInvariant() switch
    {
        "TX" => TxBrush,
        "RX" => RxBrush,
        "ERROR" => ErrorBrush,
        _ => OtherBrush
    };

    private static string Safe(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value;

    private static string Format(int? value) => value.HasValue ? value.Value.ToString() : "—";

    private static Brush Freeze(string color)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(color)!;
        brush.Freeze();
        return brush;
    }

    private void Raise([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
