using System.Collections.ObjectModel;
using System.IO;
using ToneForge.AppCore;

namespace ToneForge.Desktop.ViewModels;

public sealed record PresetValueRow(string Name, string RawValue);

// Local preset editing is deliberately separate from IAmplifierSession.
// Loading a preset never sends MIDI or applies values to the amplifier.
public sealed partial class MainViewModel
{
    private readonly ToneForgePresetStore presetStore;
    private ToneForgePreset? editingPreset;
    private ToneForgePresetSummary? selectedPreset;
    private string presetName = "";
    private string presetNotes = "";
    private string presetTags = "";
    private string presetStatus = "Yerel preset kütüphanesi hazırlanıyor.";
    private string presetLibraryWarning = "";

    public ObservableCollection<ToneForgePresetSummary> Presets { get; } = new();
    public PresetComparisonViewModel PresetComparison { get; private set; } = null!;
    public ObservableCollection<PresetValueRow> PresetValues { get; } = new();
    public AsyncCommand NewPresetCommand { get; private set; } = null!;
    public AsyncCommand SavePresetCommand { get; private set; } = null!;
    public AsyncCommand LoadPresetCommand { get; private set; } = null!;

    public ToneForgePresetSummary? SelectedPreset
    {
        get => selectedPreset;
        set
        {
            if (ReferenceEquals(selectedPreset, value)) return;
            selectedPreset = value;
            Raise();
            LoadPresetCommand.RaiseCanExecuteChanged();
        }
    }

    public string PresetName
    {
        get => presetName;
        set
        {
            if (presetName == value) return;
            presetName = value;
            Raise();
            SavePresetCommand.RaiseCanExecuteChanged();
        }
    }

    public string PresetNotes
    {
        get => presetNotes;
        set { if (presetNotes != value) { presetNotes = value; Raise(); } }
    }

    public string PresetTags
    {
        get => presetTags;
        set { if (presetTags != value) { presetTags = value; Raise(); } }
    }

    public string PresetStatus
    {
        get => presetStatus;
        private set { presetStatus = value; Raise(); }
    }

    public string PresetLibraryWarning
    {
        get => presetLibraryWarning;
        private set { presetLibraryWarning = value; Raise(); }
    }

    public string PresetPreview => editingPreset is null
        ? "Yeni yerel taslak. Amfiye uygulama veya donanım preset yazımı yok."
        : $"{editingPreset.AmplifierModel} · {editingPreset.ParameterRawValues.Count} ham alan · " +
          $"{editingPreset.Effects.Count} yerel efekt ataması · kayıt {editingPreset.UpdatedAtUtc.ToLocalTime():dd.MM.yyyy HH:mm}";

    public string SafetySummary
    {
        get
        {
            string dir = Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData), "ToneForge", "Evidence");
            string? gain = GainSafetyJournal.FindUnresolved(dir);
            string? ns1 = ToneForge.Ns1.FileNs1ThresholdJournal.FindUnresolved(dir);
            if (gain != null || ns1 != null || snapshot?.GainWriteLocked == true)
                return "YAZMA KİLİTLİ · Çözülmemiş güvenlik günlüğü veya Gain durumu";
            return "SINIRLI DENEY PENCERESİ · Gain 95/96, NS1 47/48";
        }
    }

    public string SafetyDetail =>
        "Bu ekran yeni yazma izni vermez. Gain ve NS1 yalnız kendi doğrulanmış geri alma " +
        "iş akışlarında kullanılabilir. Diğer parametreler, kalıcı preset, sistem ve firmware yazımı kapalıdır.";

    private void InitializePhase5()
    {
        PresetComparison = new PresetComparisonViewModel(presetStore);
        NewPresetCommand = new AsyncCommand(() =>
        {
            editingPreset = CreatePresetDraft();
            PresetName = editingPreset.Name;
            PresetNotes = editingPreset.Notes;
            PresetTags = string.Join(", ", editingPreset.Tags);
            PresetStatus = IsConnected
                ? "Doğrulanmış mevcut okumalar yerel taslağa alındı; amfiye yazılmadı."
                : "Boş yerel taslak oluşturuldu; amfiye yazılmadı.";
            RefreshPresetValues();
            Raise(nameof(PresetPreview));
            return Task.CompletedTask;
        }, () => !busy, HandleUnexpectedError);
        SavePresetCommand = new AsyncCommand(SavePresetAsync,
            () => !busy && !string.IsNullOrWhiteSpace(PresetName), HandleUnexpectedError);
        LoadPresetCommand = new AsyncCommand(LoadPresetAsync,
            () => !busy && SelectedPreset is not null, HandleUnexpectedError);
        RefreshPresetList();
        InitializePedalboard();
    }

    private ToneForgePreset CreatePresetDraft()
    {
        var values = new Dictionary<string, int>(StringComparer.Ordinal);
        if (IsConnected && snapshot is not null)
        {
            foreach (VerifiedParameter parameter in ParameterCatalog.Readable)
                if (snapshot.GetRawValue(parameter.Key) is int raw)
                    values[parameter.Key] = raw;
        }
        var eq = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string key in new[] { "Bass", "Middle", "Treble", "Presence" })
            if (values.TryGetValue(key, out int value)) eq[key] = value;
        return new ToneForgePreset
        {
            Name = "Yeni ton taslağı",
            AmplifierModel = session.IsSimulation ? "Sanal KATANA-50" : "KATANA-50 (yerel taslak)",
            AmpTypeRaw = values.TryGetValue("AmpType", out int ampType) ? ampType : null,
            EqRawValues = eq,
            ParameterRawValues = values,
            Effects = CaptureDraftEffects(),
            SignalChainDraft = CaptureDraftChain(),
            Notes = "",
            Tags = new()
        };
    }

    private Task SavePresetAsync()
    {
        editingPreset ??= CreatePresetDraft();
        editingPreset.Name = PresetName.Trim();
        editingPreset.Notes = PresetNotes.Trim();
        editingPreset.Tags = PresetTags.Split(new[] { ',', ';' }, StringSplitOptions.TrimEntries |
            StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        editingPreset.Effects = CaptureDraftEffects();
        editingPreset.SignalChainDraft = CaptureDraftChain();
        ToneForgePreset saved = presetStore.Save(editingPreset);
        editingPreset = saved;
        RefreshPresetValues();
        RefreshPresetList(saved.Id);
        Raise(nameof(PresetPreview));
        PresetStatus = "Yerel preset kaydedildi. Donanıma hiçbir mesaj gönderilmedi.";
        AppendSystem(PresetStatus);
        return Task.CompletedTask;
    }

    private Task LoadPresetAsync()
    {
        if (SelectedPreset is null) return Task.CompletedTask;
        editingPreset = presetStore.Load(SelectedPreset.Id);
        PresetName = editingPreset.Name;
        PresetNotes = editingPreset.Notes;
        PresetTags = string.Join(", ", editingPreset.Tags);
        bool chainRestored = RestoreDraftChain(editingPreset.SignalChainDraft);
        bool softwareSettingsRestored = chainRestored &&
                                        RestoreSoftwareParameters(editingPreset.Effects);
        RefreshPresetValues();
        Raise(nameof(PresetPreview));
        PresetStatus = chainRestored && softwareSettingsRestored
            ? "Preset, yazılım DSP ayarları ve pedalboard yüklendi; fiziksel amfi durumu değiştirilmedi."
            : "Preset yüklendi; zincir veya DSP ayarı geçersiz olduğundan güvenli varsayılanlara dönüldü. Amfi değişmedi.";
        PedalboardStatus = chainRestored && softwareSettingsRestored
            ? "Yerel preset pedalboard ve çevrimdışı DSP ayarlarını geri yükledi; amfi değişmedi."
            : "Geçersiz pedalboard/DSP alanları güvenli varsayılanlara alındı; amfi değişmedi.";
        AppendSystem(PresetStatus);
        return Task.CompletedTask;
    }

    private void RefreshPresetList(Guid? selectId = null)
    {
        try
        {
            Guid? previous = selectId ?? SelectedPreset?.Id;
            ToneForgePresetLibraryView library = presetStore.ListAvailable();
            PresetComparison.SetLibrary(library);
            Presets.Clear();
            foreach (ToneForgePresetSummary item in library.Presets) Presets.Add(item);
            SelectedPreset = Presets.FirstOrDefault(item => item.Id == previous)
                ?? Presets.FirstOrDefault();
            PresetStatus = $"{Presets.Count} yerel preset · donanım preset belleğinden bağımsız";
            PresetLibraryWarning = library.UnreadableFileNames.Count == 0 ? "" :
                $"{library.UnreadableFileNames.Count} okunamayan preset dosyası atlandı: " +
                string.Join(", ", library.UnreadableFileNames.Take(3));
        }
        catch (Exception ex)
        {
            PresetComparison.ShowError(ex);
            PresetStatus = "Yerel preset kütüphanesi açılamadı: " + ex.Message;
        }
    }

    private void RefreshPresetValues()
    {
        PresetValues.Clear();
        if (editingPreset is null) return;
        var values = new Dictionary<string, int>(editingPreset.ParameterRawValues,
            StringComparer.Ordinal);
        if (editingPreset.AmpTypeRaw is int ampType)
            values.TryAdd("AmpType", ampType);
        foreach (var eq in editingPreset.EqRawValues)
            values.TryAdd(eq.Key, eq.Value);
        foreach (var pair in values.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            string name = UniversalParameterRegistry.Katana50.Find(pair.Key)?.DisplayName ?? pair.Key;
            PresetValues.Add(new PresetValueRow(name, pair.Value.ToString()));
        }
    }
}
