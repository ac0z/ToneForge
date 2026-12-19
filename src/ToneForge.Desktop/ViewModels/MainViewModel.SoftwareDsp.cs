using System.Collections.ObjectModel;
using System.Globalization;
using ToneForge.AppCore;
using ToneForge.Dsp;

namespace ToneForge.Desktop.ViewModels;

public sealed record SoftwareParameterRow(string Key, string Label, float Value,
    float Minimum, float Maximum, string Unit)
{
    public string Detail => $"{Value.ToString("0.###", CultureInfo.CurrentCulture)} {Unit} · " +
        $"{Minimum.ToString("0.###", CultureInfo.CurrentCulture)}–" +
        $"{Maximum.ToString("0.###", CultureInfo.CurrentCulture)} {Unit}";
}

internal sealed class SoftwarePedalSettings
{
    public required string TypeId { get; init; }
    public bool Bypassed { get; set; }
    public float Wet { get; set; } = 1;
    public Dictionary<string, float> Parameters { get; } = new(StringComparer.Ordinal);

    public static SoftwarePedalSettings Create(string typeId)
    {
        var settings = new SoftwarePedalSettings { TypeId = typeId };
        foreach (DspParameterDescriptor descriptor in DspEffectFactory.Describe(typeId))
        {
            if (descriptor.Key == "wet") settings.Wet = descriptor.Default;
            else settings.Parameters.Add(descriptor.Key, descriptor.Default);
        }
        return settings;
    }
}

public sealed partial class MainViewModel
{
    // These are local DSP implementations. The IDs cannot be resolved to a KATANA
    // SysEx address and are never passed to IAmplifierSession.
    private static readonly IReadOnlyDictionary<string, string> SoftwareTypeByCatalogId =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["toneforge-noise-gate"] = "noise_gate",
            ["toneforge-compressor"] = "compressor",
            ["toneforge-overdrive"] = "overdrive",
            ["toneforge-eq-plan"] = "parametric_eq",
            ["toneforge-delay-plan"] = "delay",
            ["toneforge-reverb"] = "reverb"
        };
    private const string SavedWetKey = "tf_dsp_wet_x1000";
    private const string SavedParameterPrefix = "tf_dsp_v1_";
    private readonly Dictionary<PedalboardSlotKind, SoftwarePedalSettings> softwareSettings = new();
    private SoftwareParameterRow? selectedSoftwareParameter;
    private string softwareParameterInput = "";
    private string softwareDspStatus = "Yazılım DSP yalnız yerel WAV üzerinde çalışır. Canlı çıkış kapalı.";

    public ObservableCollection<SoftwareParameterRow> SoftwareParameters { get; } = new();
    public AsyncCommand ApplySoftwareParameterCommand { get; private set; } = null!;

    public SoftwareParameterRow? SelectedSoftwareParameter
    {
        get => selectedSoftwareParameter;
        set
        {
            if (ReferenceEquals(selectedSoftwareParameter, value)) return;
            selectedSoftwareParameter = value;
            Raise();
            SoftwareParameterInput = value?.Value.ToString("0.###", CultureInfo.CurrentCulture) ?? "";
            ApplySoftwareParameterCommand?.RaiseCanExecuteChanged();
        }
    }

    public string SoftwareParameterInput
    {
        get => softwareParameterInput;
        set { if (softwareParameterInput != value) { softwareParameterInput = value; Raise(); } }
    }

    public bool SoftwareEditorEnabled => SelectedPedalboardSlot is
        { Environment: EffectExecutionEnvironment.SoftwareToneForgeDsp, Kind: var kind } &&
        softwareSettings.ContainsKey(kind);

    public bool SoftwareSelectedBypassed
    {
        get => SelectedSoftwareSettings()?.Bypassed ?? false;
        set
        {
            SoftwarePedalSettings? settings = SelectedSoftwareSettings();
            if (settings is null || settings.Bypassed == value) return;
            settings.Bypassed = value;
            Raise();
            RefreshPedalboard(EffectExecutionEnvironment.SoftwareToneForgeDsp,
                SelectedPedalboardSlot!.Kind);
            SoftwareDspStatus = value ? "Yazılım efekti çevrimdışı zincirde bypass edildi."
                : "Yazılım efekti çevrimdışı zincirde etkin. Canlı çıkış kapalı.";
        }
    }

    public double SoftwareSelectedWet
    {
        get => SelectedSoftwareSettings()?.Wet ?? 1;
        set
        {
            SoftwarePedalSettings? settings = SelectedSoftwareSettings();
            if (settings is null || !double.IsFinite(value)) return;
            float bounded = (float)Math.Clamp(value, 0, 1);
            if (Math.Abs(settings.Wet - bounded) < 0.0001f) return;
            settings.Wet = bounded;
            Raise();
            SoftwareDspStatus = $"Seçili yazılım efektinin wet oranı %{bounded * 100:0}. " +
                                "Değişiklik sonraki çevrimdışı WAV işlemesinde uygulanır.";
        }
    }

    public string SoftwareDspStatus
    {
        get => softwareDspStatus;
        private set { softwareDspStatus = value; Raise(); }
    }

    public string SoftwareChainSummary =>
        $"TONEFORGE DSP · {softwareSettings.Count} atanmış efekt · " +
        $"{softwareSettings.Count(item => !item.Value.Bypassed)} etkin · " +
        "yalnız çevrimdışı WAV; canlı render kapalı";

    private void InitializeSoftwareDsp()
    {
        ApplySoftwareParameterCommand = new AsyncCommand(() =>
        {
            SoftwarePedalSettings? settings = SelectedSoftwareSettings();
            SoftwareParameterRow? selected = SelectedSoftwareParameter;
            if (settings is null || selected is null) return Task.CompletedTask;
            if (!TryReadSoftwareFloat(SoftwareParameterInput, out float parsed) ||
                parsed < selected.Minimum || parsed > selected.Maximum)
            {
                SoftwareDspStatus = $"{selected.Label}: {selected.Minimum:0.###}–" +
                                    $"{selected.Maximum:0.###} {selected.Unit} aralığında sayı gerekli.";
                return Task.CompletedTask;
            }
            settings.Parameters[selected.Key] = parsed;
            RefreshSoftwareEditor();
            SoftwareDspStatus = $"{selected.Label} = {parsed:0.###} {selected.Unit}; " +
                                "yalnız sonraki çevrimdışı işlemeye uygulanır.";
            return Task.CompletedTask;
        }, () => !busy && SoftwareEditorEnabled && SelectedSoftwareParameter is not null,
            HandleUnexpectedError);
    }

    private static bool TryReadSoftwareFloat(string text, out float value) =>
        (float.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value) ||
         float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) &&
        float.IsFinite(value);

    private SoftwarePedalSettings? SelectedSoftwareSettings() =>
        SelectedPedalboardSlot is
            { Environment: EffectExecutionEnvironment.SoftwareToneForgeDsp, Kind: var kind } &&
        softwareSettings.TryGetValue(kind, out SoftwarePedalSettings? settings) ? settings : null;

    private void OnSoftwareAssignment(PedalboardSlotKind kind, string? effectId)
    {
        if (effectId is not null && SoftwareTypeByCatalogId.TryGetValue(effectId, out string? typeId))
            softwareSettings[kind] = SoftwarePedalSettings.Create(typeId);
        else
            softwareSettings.Remove(kind);
        Raise(nameof(SoftwareChainSummary));
        RefreshSoftwareEditor();
    }

    private void RefreshSoftwareEditor()
    {
        string? previousKey = SelectedSoftwareParameter?.Key;
        SoftwareParameters.Clear();
        SoftwarePedalSettings? settings = SelectedSoftwareSettings();
        if (settings is not null)
        {
            foreach (DspParameterDescriptor descriptor in DspEffectFactory.Describe(settings.TypeId))
            {
                // The dedicated slider exposes the common effect wet control.
                // Delay/reverb list that same control in their descriptors.
                if (descriptor.Key == "wet") continue;
                SoftwareParameters.Add(new SoftwareParameterRow(descriptor.Key,
                    descriptor.Key.Replace('_', ' '), settings.Parameters[descriptor.Key],
                    descriptor.Minimum, descriptor.Maximum, descriptor.Unit));
            }
        }
        SelectedSoftwareParameter = SoftwareParameters.FirstOrDefault(row => row.Key == previousKey)
                                    ?? SoftwareParameters.FirstOrDefault();
        Raise(nameof(SoftwareEditorEnabled));
        Raise(nameof(SoftwareSelectedBypassed));
        Raise(nameof(SoftwareSelectedWet));
        ApplySoftwareParameterCommand?.RaiseCanExecuteChanged();
    }

    internal DspChain BuildOfflineDspChain(int sampleRate, int channels, int maxBlockFrames)
    {
        var chain = new DspChain(sampleRate, channels, maxBlockFrames);
        if (pedalboard is null) return chain;
        foreach (PedalboardSlotView slot in pedalboard.SoftwareEntries)
        {
            if (slot.EffectId is null ||
                !SoftwareTypeByCatalogId.TryGetValue(slot.EffectId, out string? typeId) ||
                !softwareSettings.TryGetValue(slot.Kind, out SoftwarePedalSettings? settings) ||
                settings.TypeId != typeId)
                continue;
            IDspEffect effect = DspEffectFactory.Create(typeId);
            foreach ((string key, float value) in settings.Parameters)
                effect.SetParameter(key, value);
            effect.Bypassed = settings.Bypassed;
            effect.Wet = settings.Wet;
            chain.Add(effect);
        }
        return chain;
    }

    private Dictionary<string, int> EncodeSoftwareParameters(SoftwarePedalSettings settings)
    {
        var raw = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [SavedWetKey] = (int)Math.Round(settings.Wet * 1000)
        };
        foreach (DspParameterDescriptor descriptor in DspEffectFactory.Describe(settings.TypeId))
        {
            if (descriptor.Key == "wet") continue;
            raw[SavedParameterPrefix + descriptor.Key] = (int)Math.Round(
                (settings.Parameters[descriptor.Key] - descriptor.Minimum) * 1000);
        }
        return raw;
    }

    private bool RestoreSoftwareParameters(IReadOnlyList<ToneForgePresetEffect> effects)
    {
        softwareSettings.Clear();
        if (pedalboard is null) return false;
        bool fullyValid = true;
        foreach (PedalboardSlotView slot in pedalboard.SoftwareEntries)
        {
            if (slot.EffectId is null ||
                !SoftwareTypeByCatalogId.TryGetValue(slot.EffectId, out string? typeId)) continue;
            SoftwarePedalSettings settings = SoftwarePedalSettings.Create(typeId);
            ToneForgePresetEffect? saved = effects.FirstOrDefault(item =>
                item.Source == "SoftwareDraft" && item.Slot == slot.Kind.ToString() &&
                item.EffectId == slot.EffectId);
            if (saved is not null)
            {
                settings.Bypassed = saved.Enabled == false;
                if (saved.RawParameters.TryGetValue(SavedWetKey, out int wet))
                {
                    if (wet is < 0 or > 1000) fullyValid = false;
                    else settings.Wet = wet / 1000f;
                }
                foreach (DspParameterDescriptor descriptor in DspEffectFactory.Describe(typeId))
                {
                    if (descriptor.Key == "wet") continue;
                    if (!saved.RawParameters.TryGetValue(SavedParameterPrefix + descriptor.Key,
                            out int encoded)) continue;
                    float value = descriptor.Minimum + encoded / 1000f;
                    if (value < descriptor.Minimum - 0.001f ||
                        value > descriptor.Maximum + 0.001f) fullyValid = false;
                    else settings.Parameters[descriptor.Key] = Math.Clamp(value,
                        descriptor.Minimum, descriptor.Maximum);
                }
            }
            softwareSettings[slot.Kind] = settings;
        }
        Raise(nameof(SoftwareChainSummary));
        RefreshSoftwareEditor();
        return fullyValid;
    }
}
