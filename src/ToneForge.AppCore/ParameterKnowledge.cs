#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;

namespace ToneForge.AppCore;

// Evidence describes this KATANA-50 session, not every firmware or amp model.
// In particular PackageMapped and PassiveTraffic never authorize a new RQ1.
public enum EvidenceLevel
{
    Candidate,
    PackageMapped,
    PassiveTraffic,
    IndependentRead,
    ControlledGainWrite,
    ControlledNs1Write
}

public enum MemoryScope { Unknown, Panel, Temporary, System }

public enum ParameterDependencyKind
{
    AudibleWhenEnabled,
    RequiresEffectType,
    SharesPanelSelector,
    ChannelContext
}

public sealed class ParameterDependency
{
    public string Key { get; }
    public ParameterDependencyKind Kind { get; }
    public string Note { get; }

    internal ParameterDependency(string key, ParameterDependencyKind kind, string note)
    {
        Key = key;
        Kind = kind;
        Note = note;
    }
}

public sealed class ParameterKnowledge
{
    public string Key { get; }
    public string DisplayName { get; }
    public string Category { get; }
    public MemoryScope MemoryScope { get; }
    public string? AddressHex { get; }
    public int? DataLength { get; }
    public EvidenceLevel EvidenceLevel { get; }
    public bool IndependentReadEnabled { get; }
    public bool IndependentWriteEnabled { get; }
    // These are only a safely demonstrated window, never an inferred full range.
    public int? KnownMin { get; }
    public int? KnownMax { get; }
    public IReadOnlyList<string> EvidencePaths { get; }
    public IReadOnlyList<ParameterDependency> Dependencies { get; }
    public string Caution { get; }

    internal ParameterKnowledge(string key, string displayName, string category,
        MemoryScope memoryScope, string? addressHex, int? dataLength,
        EvidenceLevel evidenceLevel, bool independentReadEnabled,
        bool independentWriteEnabled, int? knownMin, int? knownMax,
        string[] evidencePaths, ParameterDependency[] dependencies, string caution)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(displayName) ||
            string.IsNullOrWhiteSpace(category) || evidencePaths.Length == 0)
            throw new ArgumentException("Parametre kimliği, kategori ve kanıt kaynağı gereklidir.");
        if ((addressHex == null) != (dataLength == null) ||
            (dataLength != null && (dataLength < 1 || dataLength > 4)) ||
            (knownMin == null) != (knownMax == null) ||
            (knownMin != null && knownMin > knownMax))
            throw new ArgumentException("Adres, veri boyutu veya güvenli pencere tutarsız.");
        if (addressHex != null)
        {
            string[] bytes = addressHex.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (bytes.Length != 4)
                throw new ArgumentException("Roland adresi dört adet 7-bit bayt olmalıdır.");
            foreach (string value in bytes)
                if (value.Length != 2 || !byte.TryParse(value, NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture, out byte parsed) || parsed > 0x7F)
                    throw new ArgumentException("Roland adresi dört adet 7-bit bayt olmalıdır.");
        }
        if (dataLength == 1 && (knownMin < 0 || knownMax > 0x7F))
            throw new ArgumentException("Tek baytlık doğrulanmış değer 7-bit MIDI sınırını aşamaz.");
        if (independentReadEnabled && evidenceLevel < EvidenceLevel.IndependentRead)
            throw new ArgumentException("Bağımsız okuma için canlı RQ1 kanıtı gerekir.");
        // Catalog metadata does not construct a generic DT1. Each writable
        // entry must match one complete, hardware-proven experiment exactly.
        bool boundedGain = key == "TemporaryGain" &&
            evidenceLevel == EvidenceLevel.ControlledGainWrite &&
            memoryScope == MemoryScope.Temporary && addressHex == "60 00 00 52" &&
            dataLength == 1 && independentReadEnabled &&
            knownMin == 95 && knownMax == 96;
        bool boundedNs1 = key == "NoiseSuppressorThreshold" &&
            evidenceLevel == EvidenceLevel.ControlledNs1Write &&
            memoryScope == MemoryScope.Temporary && addressHex == "60 00 06 64" &&
            dataLength == 1 && !independentReadEnabled &&
            knownMin == 47 && knownMax == 48;
        if (independentWriteEnabled && !boundedGain && !boundedNs1)
            throw new ArgumentException("Yazma yalnız doğrulanmış Gain veya NS1 deney penceresinde açıktır.");
        Key = key;
        DisplayName = displayName;
        Category = category;
        MemoryScope = memoryScope;
        AddressHex = addressHex;
        DataLength = dataLength;
        EvidenceLevel = evidenceLevel;
        IndependentReadEnabled = independentReadEnabled;
        IndependentWriteEnabled = independentWriteEnabled;
        KnownMin = knownMin;
        KnownMax = knownMax;
        EvidencePaths = Array.AsReadOnly((string[])evidencePaths.Clone());
        Dependencies = Array.AsReadOnly((ParameterDependency[])dependencies.Clone());
        Caution = caution;
    }
}

public static partial class ParameterCatalog
{
    private const string InstalledMap =
        "BOSS Tone Studio address map (local reference only)";
    private const string MappedCaution =
        "Kurulu paketin adres haritası KATANA-50 desteğini tek başına kanıtlamaz; bağımsız RQ1 ve DT1 kapalı.";
    private const string PassiveCaution =
        "Tone Studio'nun blok yanıtında görüldü; bu adresin tekil bağımsız RQ1 desteği ve yazma etkisi doğrulanmadı.";
    private static readonly Lazy<IReadOnlyList<ParameterKnowledge>> knowledge =
        new(() => Array.AsReadOnly(BuildKnowledge()));

    public static IReadOnlyList<ParameterKnowledge> Knowledge => knowledge.Value;

    public static ParameterKnowledge? FindKnowledge(string key)
    {
        foreach (ParameterKnowledge entry in Knowledge)
            if (string.Equals(entry.Key, key, StringComparison.Ordinal)) return entry;
        return null;
    }

    private static ParameterKnowledge[] BuildKnowledge()
    {
        var entries = new List<ParameterKnowledge>
        {
            Read("AmpType", "Amfi türü", "Amplifier", MemoryScope.Panel,
                "PANEL kodu; etkin preamp türünün 60 00 00 51 adresi ayrıdır."),
            Read("PanelGain", "Panel Gain", "Amplifier", MemoryScope.Panel,
                "PANEL kodu; geçici preamp Gain'iyle eşit varsayılmaz."),
            Read("TemporaryGain", "Geçici Gain", "Amplifier", MemoryScope.Temporary,
                "Yalnız ilk ham 96 için 96→95→96 geri yüklemeli deney; genel Gain aralığı bilinmiyor.",
                true, 95, 96),
            Read("Volume", "Panel Volume", "Amplifier", MemoryScope.Panel,
                "MASTER ses düzeyi değildir; bağımsız yazma kapalı."),
            Read("Bass", "Panel Bass", "EQ", MemoryScope.Panel,
                "Parametrik/graphic EQ motorundaki frekans bandı değildir."),
            Read("Middle", "Panel Middle", "EQ", MemoryScope.Panel,
                "Parametrik/graphic EQ motorundaki frekans bandı değildir."),
            Read("Treble", "Panel Treble", "EQ", MemoryScope.Panel,
                "Parametrik/graphic EQ motorundaki frekans bandı değildir."),
            Read("Presence", "Panel Presence", "Amplifier", MemoryScope.Panel,
                "KATANA-50'de fiziksel Presence düğmesi yoktur; ses etkisi ölçülmedi."),
            Read("BoosterMod", "Booster/Mod ortak panel kodu", "Booster", MemoryScope.Panel,
                "Birleşik seçici; Booster ve Modulation için bağımsız DSP seviyesi değildir."),
            Read("DelayFx", "Delay/FX ortak panel kodu", "Delay", MemoryScope.Panel,
                "Birleşik seçici; delay time veya ayrı FX seviyesi değildir."),
            Read("Reverb", "Panel Reverb kodu", "Reverb", MemoryScope.Panel,
                "Panel kodunun reverb DSP seviyesine birebir eşitliği doğrulanmadı."),

            Passive("TemporaryAmpType", "Geçici preamp türü", "Amplifier", "60 00 00 51", 1),
            Passive("TemporaryVolume", "Geçici preamp düzeyi", "Amplifier", "60 00 00 58", 1),
            Passive("TemporaryBass", "Geçici preamp Bass", "EQ", "60 00 00 54", 1),
            Passive("TemporaryMiddle", "Geçici preamp Middle", "EQ", "60 00 00 55", 1),
            Passive("TemporaryTreble", "Geçici preamp Treble", "EQ", "60 00 00 56", 1),
            Passive("TemporaryPresence", "Geçici preamp Presence", "Amplifier", "60 00 00 57", 1),

            Passive("BoosterOn", "Booster motoru açık/kapalı", "Booster", "60 00 00 30", 1),
            Mapped("BoosterType", "Booster türü", "Booster", MemoryScope.Temporary,
                "60 00 00 31", 1, Depends("BoosterOn", ParameterDependencyKind.AudibleWhenEnabled)),
            Mapped("BoosterLevel", "Booster efekt düzeyi", "Booster", MemoryScope.Temporary,
                "60 00 00 37", 1, Depends("BoosterOn", ParameterDependencyKind.AudibleWhenEnabled)),
            Passive("Fx1On", "FX1 motoru açık/kapalı", "FX", "60 00 01 40", 1),
            Mapped("Fx1Type", "FX1 türü", "FX", MemoryScope.Temporary,
                "60 00 01 41", 1, Depends("Fx1On", ParameterDependencyKind.AudibleWhenEnabled)),
            Passive("Fx2On", "FX2 motoru açık/kapalı", "FX", "60 00 03 4C", 1),
            Mapped("Fx2Type", "FX2 türü", "FX", MemoryScope.Temporary,
                "60 00 03 4D", 1, Depends("Fx2On", ParameterDependencyKind.AudibleWhenEnabled)),
            Mapped("Fx1AutoWahRate", "FX1 Auto Wah Rate", "FX", MemoryScope.Temporary,
                "60 00 01 57", 1, Depends("Fx1On", ParameterDependencyKind.AudibleWhenEnabled),
                Depends("Fx1Type", ParameterDependencyKind.RequiresEffectType)),
            Mapped("Fx1AutoWahDepth", "FX1 Auto Wah Depth", "FX", MemoryScope.Temporary,
                "60 00 01 58", 1, Depends("Fx1On", ParameterDependencyKind.AudibleWhenEnabled),
                Depends("Fx1Type", ParameterDependencyKind.RequiresEffectType)),
            Concept("ModulationAssignment", "Modulation motor ataması", "Modulation",
                "FX1/FX2/MOD ilişkisinin aktif KATANA-50 bağlamında eşlemesi henüz doğrulanmadı.",
                Depends("BoosterMod", ParameterDependencyKind.SharesPanelSelector)),

            Passive("DelayOn", "Delay motoru açık/kapalı", "Delay", "60 00 05 60", 1),
            Mapped("DelayType", "Delay türü", "Delay", MemoryScope.Temporary,
                "60 00 05 61", 1, Depends("DelayOn", ParameterDependencyKind.AudibleWhenEnabled)),
            Phase4ResearchRead("DelayTime", "Delay Time", "Delay", MemoryScope.Temporary,
                "60 00 05 62", 2, true,
                Depends("DelayOn", ParameterDependencyKind.AudibleWhenEnabled),
                Depends("DelayType", ParameterDependencyKind.RequiresEffectType)),
            Phase4ResearchRead("DelayFeedback", "Delay Feedback", "Delay", MemoryScope.Temporary,
                "60 00 05 64", 1, true,
                Depends("DelayOn", ParameterDependencyKind.AudibleWhenEnabled)),
            Mapped("DelayLevel", "Delay efekt düzeyi", "Delay", MemoryScope.Temporary,
                "60 00 05 66", 1, Depends("DelayOn", ParameterDependencyKind.AudibleWhenEnabled)),

            Passive("ReverbOn", "Reverb motoru açık/kapalı", "Reverb", "60 00 06 10", 1),
            Mapped("ReverbType", "Reverb türü", "Reverb", MemoryScope.Temporary,
                "60 00 06 11", 1, Depends("ReverbOn", ParameterDependencyKind.AudibleWhenEnabled)),
            Mapped("ReverbPreDelay", "Reverb Pre Delay", "Reverb", MemoryScope.Temporary,
                "60 00 06 13", 2, Depends("ReverbOn", ParameterDependencyKind.AudibleWhenEnabled),
                Depends("ReverbType", ParameterDependencyKind.RequiresEffectType)),
            Phase4ResearchRead("ReverbLevel", "Reverb efekt düzeyi", "Reverb",
                MemoryScope.Temporary, "60 00 06 18", 1, true,
                Depends("ReverbOn", ParameterDependencyKind.AudibleWhenEnabled)),

            Phase4ResearchRead("NoiseSuppressorOn", "NS1 açık/kapalı", "Noise Suppressor",
                MemoryScope.Temporary, "60 00 06 63", 1, false),
            ControlledNs1Threshold(),
            Phase4Passive("NoiseSuppressorRelease", "NS1 Release", "Noise Suppressor",
                MemoryScope.Temporary, "60 00 06 65", 1,
                Depends("NoiseSuppressorOn", ParameterDependencyKind.AudibleWhenEnabled)),

            Mapped("EqOn", "Parametrik EQ açık/kapalı", "EQ", MemoryScope.Temporary,
                "60 00 01 30", 1),
            Phase4ResearchRead("EqLowGain", "Parametrik EQ Low Gain", "EQ",
                MemoryScope.Temporary, "60 00 01 32", 1, true,
                Depends("EqOn", ParameterDependencyKind.AudibleWhenEnabled)),
            Mapped("EqLowMidFrequency", "EQ Low Mid Frequency", "EQ", MemoryScope.Temporary,
                "60 00 01 33", 1, Depends("EqOn", ParameterDependencyKind.AudibleWhenEnabled)),
            Phase4ResearchRead("Fx1PhaserRate", "MOD Phaser Rate", "Modulation",
                MemoryScope.Temporary, "60 00 02 76", 1, true,
                Depends("Fx1Type", ParameterDependencyKind.RequiresEffectType),
                Depends("Fx1On", ParameterDependencyKind.AudibleWhenEnabled)),
            Phase4ResearchRead("Fx1PhaserDepth", "MOD Phaser Depth", "Modulation",
                MemoryScope.Temporary, "60 00 02 77", 1, true,
                Depends("Fx1Type", ParameterDependencyKind.RequiresEffectType),
                Depends("Fx1On", ParameterDependencyKind.AudibleWhenEnabled)),
            Mapped("Fx1GraphicEq1k", "FX1 Graphic EQ 1 kHz", "EQ", MemoryScope.Temporary,
                "60 00 01 75", 1, Depends("Fx1Type", ParameterDependencyKind.RequiresEffectType)),
            Mapped("Fx1ParametricLowMidFrequency", "FX1 Parametric EQ Low Mid Frequency",
                "EQ", MemoryScope.Temporary, "60 00 01 7E", 1,
                Depends("Fx1Type", ParameterDependencyKind.RequiresEffectType)),

            Phase4Passive("CabinetResonance", "Kabinet rezonansı", "Cabinet",
                MemoryScope.System, "00 00 04 31", 1),
            Mapped("CabinetSpeakerType", "Geçici preamp speaker türü", "Cabinet",
                MemoryScope.Temporary, "60 00 00 5D", 1),
            Phase4Passive("GlobalEqOn", "Global EQ açık/kapalı", "EQ",
                MemoryScope.System, "00 00 04 32", 1),
            Phase4Passive("GlobalEqType", "Global EQ türü", "EQ",
                MemoryScope.System, "00 00 04 3F", 1,
                Depends("GlobalEqOn", ParameterDependencyKind.AudibleWhenEnabled)),
            Phase4ResearchRead("SignalChainPattern", "Efekt zinciri deseni", "Signal Chain",
                MemoryScope.Temporary, "60 00 12 00", 1, false),
            Mapped("SignalChainPosition1", "Efekt zinciri konum 1", "Signal Chain",
                MemoryScope.Temporary, "60 00 07 20", 1,
                Depends("SignalChainPattern", ParameterDependencyKind.ChannelContext))
        };
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (ParameterKnowledge item in entries)
        {
            if (!keys.Add(item.Key)) throw new InvalidOperationException("Yinelenen parametre: " + item.Key);
        }
        foreach (ParameterKnowledge item in entries)
        {
            foreach (ParameterDependency dependency in item.Dependencies)
                if (dependency.Key == item.Key || !keys.Contains(dependency.Key))
                    throw new InvalidOperationException("Tanımsız parametre bağımlılığı: " + item.Key);
        }
        return entries.ToArray();
    }

    private static ParameterKnowledge Read(string key, string name, string category,
        MemoryScope scope, string caution, bool canWrite = false,
        int? knownMin = null, int? knownMax = null)
    {
        VerifiedParameter? verified = null;
        foreach (VerifiedParameter item in Readable)
            if (item.Key == key) { verified = item; break; }
        if (verified == null) throw new InvalidOperationException("Canlı okuma kanıtı olmayan anahtar: " + key);
        return new ParameterKnowledge(key, name, category, scope, verified.AddressHex, 1,
            canWrite ? EvidenceLevel.ControlledGainWrite : EvidenceLevel.IndependentRead,
            true, canWrite, knownMin, knownMax,
            canWrite ? new[] { verified.EvidencePath, "evidence/phase3-ui-gain-experiment-2026-10-20.json" }
                : new[] { verified.EvidencePath },
            Array.Empty<ParameterDependency>(), caution);
    }

    private static ParameterKnowledge Passive(string key, string name, string category,
        string address, int length) => new(key, name, category, MemoryScope.Temporary,
            address, length, EvidenceLevel.PassiveTraffic, false, false, null, null,
            new[] { InstalledMap, "evidence/tone-studio-winmm-2026-10-20.json" },
            Array.Empty<ParameterDependency>(), PassiveCaution);

    private static ParameterKnowledge Mapped(string key, string name, string category,
        MemoryScope scope, string address, int length, params ParameterDependency[] dependencies) =>
        new(key, name, category, scope, address, length,
            EvidenceLevel.PackageMapped, false, false, null, null,
            new[] { InstalledMap }, dependencies, MappedCaution);

    private static ParameterKnowledge Phase4Passive(string key, string name, string category,
        MemoryScope scope, string address, int length, params ParameterDependency[] dependencies) =>
        new(key, name, category, scope, address, length,
            EvidenceLevel.PassiveTraffic, false, false, null, null,
            new[] { InstalledMap, "evidence/tone-studio-winmm-phase4-2026-10-20.json",
                "evidence/phase4-passive-findings-2026-10-20.json" }, dependencies,
            "Tone Studio blok yanıtı ve aynı oturum UI değeri eşleşti; bağımsız RQ1, tam değer aralığı ve yazma etkisi doğrulanmadı.");

    // The research CLI has two matching, strict real-device RQ1 reads for each
    // address. The desktop snapshot still reads only its original eleven fields.
    private static ParameterKnowledge Phase4ResearchRead(string key, string name, string category,
        MemoryScope scope, string address, int length, bool officialUiMovement,
        params ParameterDependency[] dependencies) =>
        new(key, name, category, scope, address, length,
            EvidenceLevel.IndependentRead, false, false, null, null,
            officialUiMovement
                ? new[] { InstalledMap, "evidence/tone-studio-winmm-phase4-controls-2026-10-20.json",
                    "evidence/phase4-independent-read-summary-2026-10-20.json" }
                : new[] { InstalledMap, "evidence/phase4-passive-findings-2026-10-20.json",
                    "evidence/phase4-independent-read-summary-2026-10-20.json" },
            dependencies,
            "İki bağımsız tekil RQ1 araştırma aracında eşleşti; masaüstü otomatik okumasına ve bağımsız yazmaya açık değil. Tam değer aralığı, firmware ve güç döngüsü kalıcılığı bilinmiyor.");

    private static ParameterKnowledge ControlledNs1Threshold() =>
        new("NoiseSuppressorThreshold", "NS1 Threshold", "Noise Suppressor",
            MemoryScope.Temporary, "60 00 06 64", 1,
            EvidenceLevel.ControlledNs1Write, false, true, 47, 48,
            new[] { InstalledMap, "evidence/tone-studio-winmm-phase4-controls-2026-10-20.json",
                "evidence/phase45-ns1-experiment-2026-10-20.json",
                "evidence/phase45-ns1-postread-2026-10-20.json" },
            new[] { Depends("NoiseSuppressorOn", ParameterDependencyKind.AudibleWhenEnabled) },
            "Yalnız bağımsız NS1 aracıyla 47→48→47 geri yüklemeli deney doğrulandı. " +
            "Masaüstü otomatik okuması ve genel sürgü kapalıdır; tam aralık ve güç döngüsü kalıcılığı bilinmiyor.");

    private static ParameterKnowledge Concept(string key, string name, string category,
        string caution, params ParameterDependency[] dependencies) => new(key, name,
        category, MemoryScope.Unknown,
            null, null, EvidenceLevel.Candidate, false, false, null, null,
        new[] { "docs/PARAMETER_MAP.md" }, dependencies, caution);

    private static ParameterDependency Depends(string key, ParameterDependencyKind kind) =>
        new(key, kind, kind switch
        {
            ParameterDependencyKind.RequiresEffectType =>
                "Etkin efekt türü seçilmeden alanın anlamı bilinmez.",
            ParameterDependencyKind.SharesPanelSelector =>
                "Aynı fiziksel panel seçicisini paylaşır; bağımsız DSP alanı anlamına gelmez.",
            ParameterDependencyKind.ChannelContext =>
                "Yalnız seçili kanal/efekt zinciri bağlamında yorumlanır.",
            ParameterDependencyKind.AudibleWhenEnabled =>
                "Efektin açık/kapalı durumu ses etkisini belirler; düzenleme kapısı olduğu kanıtlanmadı.",
            _ => "Alan yalnız ilgili efekt motoru bağlamında yorumlanır."
        });
}
