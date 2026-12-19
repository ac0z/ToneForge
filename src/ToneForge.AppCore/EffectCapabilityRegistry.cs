#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ToneForge.AppCore;

// A catalog algorithm is not a demonstrated capability of the connected amp.
// In particular a passive block byte cannot promote HardwareCandidate.
public enum EffectSupportStatus
{
    HardwareVerified,
    HardwareCandidate,
    SoftwareDspPlanned,
    UnsupportedUnknown,
    SoftwareDspOfflineVerified
}

public enum EffectExecutionEnvironment { HardwareKatanaDsp, SoftwareToneForgeDsp, Unknown }

public sealed record EffectParameterCandidate(
    string Name, string SourceName, string AddressHex, int DataLength,
    int PassiveSampleCount, string RangeNote, bool WriteAllowed);

public sealed class EffectCapability
{
    internal EffectCapability(string id, string name, string category, string sourceSlot,
        EffectSupportStatus status, EffectExecutionEnvironment executionEnvironment,
        string? selectorAddressHex, int? selectionCode,
        IReadOnlyList<EffectParameterCandidate> parameters,
        IReadOnlyList<string> evidence, IReadOnlyList<string> dependencies,
        IReadOnlyList<string> modelLimitations)
    {
        Id = id;
        Name = name;
        Category = category;
        SourceSlot = sourceSlot;
        Status = status;
        ExecutionEnvironment = executionEnvironment;
        SelectorAddressHex = selectorAddressHex;
        SelectionCode = selectionCode;
        Parameters = parameters;
        Evidence = evidence;
        Dependencies = dependencies;
        ModelLimitations = modelLimitations;
    }

    public string Id { get; }
    public string Name { get; }
    public string Category { get; }
    public string SourceSlot { get; }
    public EffectSupportStatus Status { get; }
    public EffectExecutionEnvironment ExecutionEnvironment { get; }
    public string? SelectorAddressHex { get; }
    public int? SelectionCode { get; }
    public IReadOnlyList<EffectParameterCandidate> Parameters { get; }
    public IReadOnlyList<string> Evidence { get; }
    public IReadOnlyList<string> Dependencies { get; }
    public IReadOnlyList<string> ModelLimitations { get; }
    public bool IsAvailableOnConnectedHardware => Status == EffectSupportStatus.HardwareVerified;
    public bool WriteAllowed => false; // The registry is descriptive, never a DT1 allowlist.
}

public sealed class EffectCapabilityRegistry
{
    private readonly IReadOnlyList<EffectCapability> entries;
    private readonly IReadOnlyDictionary<string, EffectCapability> byId;

    private EffectCapabilityRegistry(IEnumerable<EffectCapability> values)
    {
        EffectCapability[] array = values.ToArray();
        var lookup = new Dictionary<string, EffectCapability>(StringComparer.Ordinal);
        foreach (EffectCapability item in array)
            if (!lookup.TryAdd(item.Id, item))
                throw new InvalidDataException("Yinelenen efekt kimliği: " + item.Id);
        entries = Array.AsReadOnly(array);
        byId = lookup;
    }

    public IReadOnlyList<EffectCapability> Entries => entries;
    public EffectCapability? Find(string id) =>
        id != null && byId.TryGetValue(id, out EffectCapability? effect) ? effect : null;

    // Unknown IDs have an explicit unsupported state; they are never silently
    // treated as another firmware's effect or as a software DSP implementation.
    public EffectCapability ResolveOrUnknown(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Efekt kimliği gerekli.", nameof(id));
        return Find(id) ?? new EffectCapability(id, id, "unknown", "unknown",
            EffectSupportStatus.UnsupportedUnknown, EffectExecutionEnvironment.Unknown,
            null, null, Array.Empty<EffectParameterCandidate>(),
            Array.Empty<string>(), Array.AsReadOnly(new[] { "Tür/slot desteği bilinmiyor." }),
            Array.AsReadOnly(new[] { "Bu kimlik katalogda yer almıyor." }));
    }

    // A future software effect can be sketched without gaining a hardware
    // address, a DSP implementation, or permission to enable audio processing.
    public EffectCapabilityRegistry WithSoftwarePlan(string id, string name,
        string category, string designEvidence)
        => AddSoftwareEffect(id, name, category, designEvidence,
            EffectSupportStatus.SoftwareDspPlanned);

    /// <summary>Software effect with an offline audio implementation and validation.
    /// This is not a claim of live output routing or KATANA DSP support.</summary>
    public EffectCapabilityRegistry WithOfflineSoftwareEffect(string id, string name,
        string category, string validationEvidence)
        => AddSoftwareEffect(id, name, category, validationEvidence,
            EffectSupportStatus.SoftwareDspOfflineVerified);

    private EffectCapabilityRegistry AddSoftwareEffect(string id, string name,
        string category, string evidence, EffectSupportStatus status)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) ||
            string.IsNullOrWhiteSpace(category) || string.IsNullOrWhiteSpace(evidence))
            throw new ArgumentException("Yazılım taslağı için kimlik, ad, kategori ve kaynak gerekir.");
        if (Find(id) != null) throw new InvalidOperationException("Efekt kimliği zaten var: " + id);
        var planned = new EffectCapability(id, name, category, "TONEFORGE DSP",
            status, EffectExecutionEnvironment.SoftwareToneForgeDsp,
            null, null, Array.Empty<EffectParameterCandidate>(),
            Array.AsReadOnly(new[] { evidence }),
            Array.AsReadOnly(new[] { status == EffectSupportStatus.SoftwareDspOfflineVerified
                ? "Çevrim dışı WAV DSP çalışır; canlı ses çıkışı kapalıdır."
                : "Ses yönlendirmesi ve DSP uygulaması henüz taslak." }),
            Array.AsReadOnly(new[] { "KATANA DSP ve SysEx adresiyle ilişkili değil." }));
        return new EffectCapabilityRegistry(entries.Concat(new[] { planned }));
    }

    public static EffectCapabilityRegistry Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using JsonDocument document = JsonDocument.Parse(stream);
        JsonElement root = document.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32() != 1)
            throw new InvalidDataException("Desteklenmeyen efekt kataloğu sürümü.");
        JsonElement rawEffects = root.GetProperty("effects");
        if (rawEffects.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Efekt listesi dizi olmalı.");
        string[] generalLimitations = ReadStrings(root.GetProperty("limitations"));
        var result = new List<EffectCapability>();
        foreach (JsonElement raw in rawEffects.EnumerateArray())
        {
            string id = Required(raw, "id");
            string name = Required(raw, "name");
            string category = Required(raw, "category");
            string slot = Required(raw, "slot");
            if (Required(raw, "executionEnvironment") != "hardware-candidate" ||
                Required(raw, "verificationStatus") != "statik-aday" ||
                Required(raw, "hardwareSupport") != "bilinmiyor" ||
                Required(raw, "activeState") != "bilinmiyor" ||
                raw.GetProperty("writeAllowed").GetBoolean() ||
                raw.GetProperty("selectionCode").ValueKind != JsonValueKind.Null)
                throw new InvalidDataException("Katalog donanım adayı sözleşmesini ihlal ediyor: " + id);

            string? selector = null;
            if (raw.TryGetProperty("selector", out JsonElement selection) &&
                selection.ValueKind != JsonValueKind.Null)
            {
                if (selection.ValueKind != JsonValueKind.Object ||
                    selection.GetProperty("writeAllowed").GetBoolean() ||
                    selection.GetProperty("valueRange").ValueKind != JsonValueKind.Null)
                    throw new InvalidDataException("Güvensiz seçici: " + id);
                selector = Address(selection, "address", id);
                if (selection.GetProperty("length").GetInt32() is < 1 or > 4)
                    throw new InvalidDataException("Geçersiz seçici boyu: " + id);
            }
            JsonElement rawParameters = raw.GetProperty("parameters");
            if (rawParameters.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Efekt parametreleri dizi olmalı: " + id);
            var parameters = new List<EffectParameterCandidate>();
            foreach (JsonElement p in rawParameters.EnumerateArray())
            {
                if (p.GetProperty("writeAllowed").GetBoolean() ||
                    p.GetProperty("valueRange").ValueKind != JsonValueKind.Null)
                    throw new InvalidDataException("Doğrulanmamış yazma/aralık: " + id);
                int length = p.GetProperty("length").GetInt32();
                if (length is < 1 or > 4)
                    throw new InvalidDataException("Geçersiz parametre boyu: " + id);
                JsonElement samples = p.GetProperty("passiveSamples");
                if (samples.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("Pasif örnekler dizi olmalı: " + id);
                parameters.Add(new EffectParameterCandidate(Required(p, "name"),
                    Required(p, "sourceName"), Address(p, "address", id), length,
                    samples.GetArrayLength(), Required(p, "rangeStatus"), false));
            }
            var dependencies = new List<string>
            {
                "Etkin DSP durumu ve efekt türü seçimi bu statik kayıtla doğrulanmadı.",
                "Eşzamanlı çalışma ve fiziksel sinyal zinciri bu katalogla doğrulanmadı."
            };
            if (selector != null)
                dependencies.Add("Seçici tür kodu ile algoritma adı eşlenmedi.");
            string[] evidence = ReadStrings(raw.GetProperty("evidence"));
            if (evidence.Length == 0) throw new InvalidDataException("Efekt kanıtı boş: " + id);
            var limitations = new List<string>(generalLimitations)
            {
                "Bağlı KATANA-50 firmware sürümü ve bu algoritmanın desteği bilinmiyor."
            };
            result.Add(new EffectCapability(id, name, category, slot,
                EffectSupportStatus.HardwareCandidate, EffectExecutionEnvironment.HardwareKatanaDsp,
                selector, null, parameters.AsReadOnly(), Array.AsReadOnly(evidence),
                dependencies.AsReadOnly(), limitations.AsReadOnly()));
        }
        if (result.Count == 0) throw new InvalidDataException("Efekt kataloğu boş.");
        return new EffectCapabilityRegistry(result);
    }

    private static string Required(JsonElement element, string property)
    {
        string? value = element.GetProperty(property).GetString();
        return string.IsNullOrWhiteSpace(value)
            ? throw new InvalidDataException("Boş katalog alanı: " + property) : value;
    }

    private static string[] ReadStrings(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Kanıt veya sınır listesi dizi olmalı.");
        return element.EnumerateArray().Select(x => x.GetString() is { Length: > 0 } value
            ? value : throw new InvalidDataException("Boş kanıt veya sınır.")).ToArray();
    }

    private static string Address(JsonElement element, string property, string id)
    {
        string address = Required(element, property);
        string[] bytes = address.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (bytes.Length != 4 || bytes.Any(x => x.Length != 2 ||
            !byte.TryParse(x, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out byte parsed) || parsed > 0x7F))
            throw new InvalidDataException("Geçersiz Roland adresi: " + id);
        return address;
    }
}
