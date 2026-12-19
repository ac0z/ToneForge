using System.Collections.ObjectModel;
using System.IO;
using ToneForge.AppCore;

namespace ToneForge.Desktop.ViewModels;

public sealed record PedalboardSlotRow(int Position, PedalboardSlotKind Kind,
    EffectExecutionEnvironment Environment, string Name, string EffectName,
    string Status)
{
    public string LaneLabel => Environment == EffectExecutionEnvironment.HardwareKatanaDsp
        ? "KATANA DSP · DONANIM TASLAĞI" : "TONEFORGE DSP · ÇEVRİMDIŞI";
}

public sealed record PedalboardEffectChoice(string Id, string Name, string Status)
{
    public string Label => Name + " · " + Status;
}

public sealed record HardwareEffectParameterRow(string Name, string AddressDetail,
    string EvidenceDetail, string RangeDetail, string ReadbackDetail);

// A visual draft only: every operation below mutates local objects, never IAmplifierSession.
public sealed partial class MainViewModel
{
    private EffectCapabilityRegistry? effectRegistry;
    private PedalboardDraft? pedalboard;
    private PedalboardSlotRow? selectedPedalboardSlot;
    private PedalboardSlotRow? selectedHardwarePedal;
    private PedalboardSlotRow? selectedSoftwarePedal;
    private PedalboardEffectChoice? selectedPedalboardEffect;
    private string pedalboardStatus = "Efekt yetenekleri yükleniyor.";
    private string hardwareEffectSummary = "Donanım adayı seçilmedi; amfiye efekt uygulanmaz.";

    public ObservableCollection<PedalboardSlotRow> HardwarePedals { get; } = new();
    public ObservableCollection<PedalboardSlotRow> SoftwarePedals { get; } = new();
    public ObservableCollection<PedalboardSlotRow> PedalboardSlots { get; } = new();
    public ObservableCollection<PedalboardEffectChoice> PedalboardEffects { get; } = new();
    public ObservableCollection<HardwareEffectParameterRow> HardwareEffectParameters { get; } = new();
    public AsyncCommand AssignPedalboardCommand { get; private set; } = null!;
    public AsyncCommand ClearPedalboardCommand { get; private set; } = null!;
    public AsyncCommand MovePedalLeftCommand { get; private set; } = null!;
    public AsyncCommand MovePedalRightCommand { get; private set; } = null!;
    public AsyncCommand ResetPedalboardCommand { get; private set; } = null!;

    public PedalboardSlotRow? SelectedPedalboardSlot
    {
        get => selectedPedalboardSlot;
        set
        {
            if (ReferenceEquals(selectedPedalboardSlot, value)) return;
            selectedPedalboardSlot = value;
            Raise();
            PedalboardSlotRow? hardware = value?.Environment == EffectExecutionEnvironment.HardwareKatanaDsp
                ? value : null;
            PedalboardSlotRow? software = value?.Environment == EffectExecutionEnvironment.SoftwareToneForgeDsp
                ? value : null;
            if (!ReferenceEquals(selectedHardwarePedal, hardware))
            {
                selectedHardwarePedal = hardware;
                Raise(nameof(SelectedHardwarePedal));
            }
            if (!ReferenceEquals(selectedSoftwarePedal, software))
            {
                selectedSoftwarePedal = software;
                Raise(nameof(SelectedSoftwarePedal));
            }
            FilterPedalboardEffects();
            RefreshSoftwareEditor();
            UpdatePedalboardCommands();
        }
    }

    public PedalboardSlotRow? SelectedHardwarePedal
    {
        get => selectedHardwarePedal;
        set
        {
            if (ReferenceEquals(selectedHardwarePedal, value)) return;
            selectedHardwarePedal = value;
            Raise();
            if (value is not null) SelectedPedalboardSlot = value;
        }
    }

    public PedalboardSlotRow? SelectedSoftwarePedal
    {
        get => selectedSoftwarePedal;
        set
        {
            if (ReferenceEquals(selectedSoftwarePedal, value)) return;
            selectedSoftwarePedal = value;
            Raise();
            if (value is not null) SelectedPedalboardSlot = value;
        }
    }

    public PedalboardEffectChoice? SelectedPedalboardEffect
    {
        get => selectedPedalboardEffect;
        set
        {
            if (selectedPedalboardEffect == value) return;
            selectedPedalboardEffect = value;
            Raise();
            RefreshHardwareEffectPreview();
            UpdatePedalboardCommands();
        }
    }

    public string HardwareEffectSummary
    {
        get => hardwareEffectSummary;
        private set { if (hardwareEffectSummary != value) { hardwareEffectSummary = value; Raise(); } }
    }

    public string PedalboardStatus
    {
        get => pedalboardStatus;
        private set { pedalboardStatus = value; Raise(); }
    }

    public string PedalboardWarnings => pedalboard is null
        ? "Yetenek kataloğu yüklenemedi; taslak düzenleme kapalı."
        : pedalboard.SignalChainNote + " " + string.Join(" ", pedalboard.Warnings);

    public string PedalboardSelectionDetail => SelectedPedalboardSlot is null
        ? "Düzenlemek için bir pedala tıklayın."
        : $"{SelectedPedalboardSlot.Name} · {SelectedPedalboardSlot.Status}. " +
          (SelectedPedalboardSlot.Environment == EffectExecutionEnvironment.SoftwareToneForgeDsp
              ? "Sıra ve ayarlar çevrimdışı WAV işlemesinde kullanılır; canlı çıkış ve amfi yazımı yok."
              : "Atama yalnız yerel taslaktır; fiziksel amfiye uygulanmaz.");

    private void InitializePedalboard()
    {
        AssignPedalboardCommand = new AsyncCommand(() =>
        {
            if (pedalboard is null || SelectedPedalboardSlot is null || SelectedPedalboardEffect is null)
                return Task.CompletedTask;
            pedalboard.Assign(SelectedPedalboardSlot.Environment,
                SelectedPedalboardSlot.Kind, SelectedPedalboardEffect.Id);
            if (SelectedPedalboardSlot.Environment == EffectExecutionEnvironment.SoftwareToneForgeDsp)
                OnSoftwareAssignment(SelectedPedalboardSlot.Kind, SelectedPedalboardEffect.Id);
            RefreshPedalboard(SelectedPedalboardSlot.Environment, SelectedPedalboardSlot.Kind);
            PedalboardStatus = SelectedPedalboardSlot.Environment == EffectExecutionEnvironment.SoftwareToneForgeDsp
                ? "Yazılım efekti çevrimdışı WAV zincirine atandı; canlı çıkış kapalı."
                : "Donanım adayı yerel taslağa atandı; amfiye yazılmadı.";
            return Task.CompletedTask;
        }, () => !busy && pedalboard is not null && SelectedPedalboardSlot is not null &&
                SelectedPedalboardEffect is not null, HandleUnexpectedError);
        ClearPedalboardCommand = new AsyncCommand(() =>
        {
            if (pedalboard is null || SelectedPedalboardSlot is null) return Task.CompletedTask;
            pedalboard.Clear(SelectedPedalboardSlot.Environment, SelectedPedalboardSlot.Kind);
            if (SelectedPedalboardSlot.Environment == EffectExecutionEnvironment.SoftwareToneForgeDsp)
                OnSoftwareAssignment(SelectedPedalboardSlot.Kind, null);
            RefreshPedalboard(SelectedPedalboardSlot.Environment, SelectedPedalboardSlot.Kind);
            PedalboardStatus = "Pedal ataması yalnız yerel taslaktan çıkarıldı.";
            return Task.CompletedTask;
        }, () => !busy && pedalboard is not null && SelectedPedalboardSlot is not null,
            HandleUnexpectedError);
        MovePedalLeftCommand = new AsyncCommand(() => MovePedalAsync(-1),
            () => !busy && pedalboard is not null && SelectedPedalboardSlot?.Position > 0,
            HandleUnexpectedError);
        MovePedalRightCommand = new AsyncCommand(() => MovePedalAsync(1),
            () => !busy && pedalboard is not null && SelectedPedalboardSlot?.Position < 6,
            HandleUnexpectedError);
        ResetPedalboardCommand = new AsyncCommand(() =>
        {
            if (effectRegistry is not null) pedalboard = new PedalboardDraft(effectRegistry);
            softwareSettings.Clear();
            RefreshPedalboard();
            Raise(nameof(SoftwareChainSummary));
            PedalboardStatus = "Yerel pedalboard taslağı sıfırlandı; amfiye mesaj gönderilmedi.";
            return Task.CompletedTask;
        }, () => !busy && effectRegistry is not null, HandleUnexpectedError);

        try
        {
            using Stream stream = typeof(EffectCatalogReader).Assembly
                .GetManifestResourceStream(EffectCatalogReader.ResourceName)
                ?? throw new InvalidDataException("Gömülü efekt kataloğu bulunamadı.");
            effectRegistry = EffectCapabilityRegistry.Read(stream)
                .WithOfflineSoftwareEffect("toneforge-noise-gate", "Yazılım Noise Gate", "dynamics-filter",
                    "Phase 6B yerel Noise Gate DSP; donanım eşlemesi yok")
                .WithOfflineSoftwareEffect("toneforge-compressor", "Yazılım Compressor", "dynamics-filter",
                    "Phase 6B yerel Compressor DSP; donanım eşlemesi yok")
                .WithOfflineSoftwareEffect("toneforge-overdrive", "Yazılım Overdrive", "booster",
                    "Phase 6B yerel Overdrive DSP; donanım eşlemesi yok")
                .WithOfflineSoftwareEffect("toneforge-delay-plan", "Yazılım Delay", "delay",
                    "Phase 6B yerel Delay DSP; donanım eşlemesi yok")
                .WithOfflineSoftwareEffect("toneforge-eq-plan", "Yazılım Parametric EQ", "eq",
                    "Phase 6B yerel Parametric EQ DSP; donanım eşlemesi yok")
                .WithOfflineSoftwareEffect("toneforge-reverb", "Yazılım Reverb", "reverb",
                    "Phase 6B yerel Reverb DSP; donanım eşlemesi yok");
            pedalboard = new PedalboardDraft(effectRegistry);
            PedalboardStatus = "74 donanım adayı · 6 yerel yazılım DSP efekti · canlı çıkış kapalı";
            InitializeSoftwareDsp();
            RefreshPedalboard();
        }
        catch (Exception ex)
        {
            PedalboardStatus = "Efekt kataloğu açılamadı: " + ex.Message;
        }
    }

    private Task MovePedalAsync(int delta)
    {
        if (pedalboard is null || SelectedPedalboardSlot is null) return Task.CompletedTask;
        PedalboardSlotRow selected = SelectedPedalboardSlot;
        pedalboard.Move(selected.Environment, selected.Kind, selected.Position + delta);
        RefreshPedalboard(selected.Environment, selected.Kind);
        PedalboardStatus = selected.Environment == EffectExecutionEnvironment.SoftwareToneForgeDsp
            ? "Yeni sıra çevrimdışı WAV zincirinde kullanılacak; canlı çıkış kapalı."
            : "Sıra yalnız yerel taslakta değişti; donanım zinciri değişmedi.";
        return Task.CompletedTask;
    }

    private void RefreshPedalboard(EffectExecutionEnvironment? selectedEnvironment = null,
        PedalboardSlotKind? selectedKind = null)
    {
        if (pedalboard is null) return;
        selectedEnvironment ??= SelectedPedalboardSlot?.Environment;
        selectedKind ??= SelectedPedalboardSlot?.Kind;
        HardwarePedals.Clear();
        SoftwarePedals.Clear();
        PedalboardSlots.Clear();
        foreach (PedalboardSlotView slot in pedalboard.HardwareEntries)
        {
            PedalboardSlotRow row = ToRow(slot);
            HardwarePedals.Add(row);
            PedalboardSlots.Add(row);
        }
        foreach (PedalboardSlotView slot in pedalboard.SoftwareEntries)
        {
            PedalboardSlotRow row = ToRow(slot);
            SoftwarePedals.Add(row);
            PedalboardSlots.Add(row);
        }
        SelectedPedalboardSlot = HardwarePedals.Concat(SoftwarePedals).FirstOrDefault(row =>
            row.Environment == selectedEnvironment && row.Kind == selectedKind)
            ?? HardwarePedals.FirstOrDefault();
        Raise(nameof(PedalboardWarnings));
        Raise(nameof(PedalboardSelectionDetail));
        Raise(nameof(SoftwareChainSummary));
        RefreshSoftwareEditor();
        ProcessSelectedWavCommand?.RaiseCanExecuteChanged();
        UpdatePedalboardCommands();
    }

    private static PedalboardSlotRow ToRow(PedalboardSlotView slot) => new(
        slot.Position, slot.Kind, slot.Environment, SlotName(slot.Kind),
        slot.EffectName ?? (slot.Kind == PedalboardSlotKind.Amp
            ? (slot.Environment == EffectExecutionEnvironment.HardwareKatanaDsp
                ? "Amfi bloğu" : "Zincir başlangıcı") : "Boş"),
        slot.EffectId is null ? "YEREL TASLAK · ATANMADI" :
            slot.SupportStatus == EffectSupportStatus.SoftwareDspOfflineVerified
                ? "YAZILIM DSP · ÇEVRİMDIŞI"
                : slot.SupportStatus == EffectSupportStatus.SoftwareDspPlanned
                    ? "YAZILIM DSP PLANI · SES YOK"
                : "DONANIM ADAYI · ETKİN DEĞİL");

    private static string SlotName(PedalboardSlotKind kind) => kind switch
    {
        PedalboardSlotKind.NoiseSuppressor => "Noise Suppressor",
        PedalboardSlotKind.Eq => "EQ",
        _ => kind.ToString()
    };

    private void FilterPedalboardEffects()
    {
        PedalboardEffects.Clear();
        if (effectRegistry is not null && pedalboard is not null && SelectedPedalboardSlot is not null)
        {
            foreach (EffectCapability effect in effectRegistry.Entries.Where(effect =>
                         pedalboard.CanAssign(SelectedPedalboardSlot.Environment,
                             SelectedPedalboardSlot.Kind, effect.Id)))
                PedalboardEffects.Add(new PedalboardEffectChoice(effect.Id, effect.Name,
                    effect.Status == EffectSupportStatus.SoftwareDspOfflineVerified
                        ? "Çevrimdışı DSP"
                        : effect.Status == EffectSupportStatus.SoftwareDspPlanned
                            ? "Yazılım planı" : "Donanım adayı"));
        }
        string? assignedId = SelectedPedalboardSlot?.Environment switch
        {
            EffectExecutionEnvironment.HardwareKatanaDsp => pedalboard?.HardwareEntries
                .FirstOrDefault(slot => slot.Kind == SelectedPedalboardSlot.Kind)?.EffectId,
            EffectExecutionEnvironment.SoftwareToneForgeDsp => pedalboard?.SoftwareEntries
                .FirstOrDefault(slot => slot.Kind == SelectedPedalboardSlot.Kind)?.EffectId,
            _ => null
        };
        SelectedPedalboardEffect = PedalboardEffects.FirstOrDefault(choice => choice.Id == assignedId)
            ?? PedalboardEffects.FirstOrDefault();
        RefreshHardwareEffectPreview();
        Raise(nameof(PedalboardSelectionDetail));
    }

    private void RefreshHardwareEffectPreview()
    {
        HardwareEffectParameters.Clear();
        if (SelectedPedalboardSlot?.Environment != EffectExecutionEnvironment.HardwareKatanaDsp ||
            SelectedPedalboardEffect is null || effectRegistry?.Find(SelectedPedalboardEffect.Id)
                is not EffectCapability effect ||
            effect.ExecutionEnvironment != EffectExecutionEnvironment.HardwareKatanaDsp)
        {
            HardwareEffectSummary = "Donanım adayı seçilmedi; amfiye efekt uygulanmaz.";
            return;
        }

        HardwareEffectSummary = $"{effect.Name} · {effect.SourceSlot} · " +
            $"seçici {effect.SelectorAddressHex ?? "bilinmiyor"} · tür kodu/firmware desteği bilinmiyor · " +
            "yalnız yerel taslak, donanım yazması kapalı";
        foreach (EffectParameterCandidate parameter in effect.Parameters)
            HardwareEffectParameters.Add(new HardwareEffectParameterRow(parameter.Name,
                $"{parameter.AddressHex} · {parameter.DataLength} bayt · " +
                $"{parameter.PassiveSampleCount} pasif örnek",
                EffectAddressEvidence.Describe(parameter.AddressHex, parameter.DataLength),
                $"Aralık: {parameter.RangeNote} · yazma kapalı",
                ResearchReadDetailFor(parameter.AddressHex, parameter.DataLength)));
    }

    private void UpdatePedalboardCommands()
    {
        AssignPedalboardCommand?.RaiseCanExecuteChanged();
        ClearPedalboardCommand?.RaiseCanExecuteChanged();
        MovePedalLeftCommand?.RaiseCanExecuteChanged();
        MovePedalRightCommand?.RaiseCanExecuteChanged();
        ResetPedalboardCommand?.RaiseCanExecuteChanged();
    }

    private List<string> CaptureDraftChain()
    {
        if (pedalboard is null) return new();
        PedalboardSnapshot current = pedalboard.Snapshot();
        return current.HardwareSlots.Select(slot => EncodeDraftSlot("H", slot))
            .Concat(current.SoftwareSlots.Select(slot => EncodeDraftSlot("S", slot))).ToList();
    }

    private List<ToneForgePresetEffect> CaptureDraftEffects()
    {
        if (pedalboard is null || effectRegistry is null) return new();
        return pedalboard.HardwareEntries.Concat(pedalboard.SoftwareEntries)
            .Where(slot => slot.EffectId is not null)
            .Select(slot => new ToneForgePresetEffect
            {
                EffectId = slot.EffectId!,
                Category = effectRegistry.Find(slot.EffectId!)?.Category ?? "unknown",
                Source = slot.Environment == EffectExecutionEnvironment.HardwareKatanaDsp
                    ? "Hardware" : "SoftwareDraft",
                Slot = slot.Kind.ToString(),
                Enabled = slot.Environment == EffectExecutionEnvironment.SoftwareToneForgeDsp &&
                          softwareSettings.TryGetValue(slot.Kind, out SoftwarePedalSettings? state)
                    ? !state.Bypassed : null,
                RawParameters = slot.Environment == EffectExecutionEnvironment.SoftwareToneForgeDsp &&
                                softwareSettings.TryGetValue(slot.Kind, out SoftwarePedalSettings? settings)
                    ? EncodeSoftwareParameters(settings) : new()
            }).ToList();
    }

    private bool RestoreDraftChain(IReadOnlyList<string> encoded)
    {
        if (effectRegistry is null) return false;
        var replacement = new PedalboardDraft(effectRegistry);
        try
        {
            if (encoded.Count == 0)
            {
                pedalboard = replacement;
                softwareSettings.Clear();
                RefreshPedalboard();
                return true;
            }
            var hardware = new List<PedalboardSlotState>();
            var software = new List<PedalboardSlotState>();
            foreach (string token in encoded)
            {
                string[] parts = token.Split('|');
                if (parts.Length != 3 || !Enum.TryParse(parts[1], out PedalboardSlotKind kind))
                    throw new InvalidDataException("Zincir taslağı biçimi bilinmiyor.");
                string? effectId = parts[2].Length == 0 ? null : Uri.UnescapeDataString(parts[2]);
                var state = new PedalboardSlotState(kind, effectId);
                if (parts[0] == "H") hardware.Add(state);
                else if (parts[0] == "S") software.Add(state);
                else throw new InvalidDataException("Zincir kaynak katmanı bilinmiyor.");
            }
            replacement.Restore(new PedalboardSnapshot(hardware, software));
            pedalboard = replacement;
            RefreshPedalboard();
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or
            InvalidOperationException or UriFormatException)
        {
            pedalboard = replacement;
            softwareSettings.Clear();
            RefreshPedalboard();
            return false;
        }
    }

    private static string EncodeDraftSlot(string lane, PedalboardSlotState slot) =>
        lane + "|" + slot.Kind + "|" + Uri.EscapeDataString(slot.EffectId ?? "");
}
