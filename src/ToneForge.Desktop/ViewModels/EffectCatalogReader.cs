using System.IO;
using System.Text.Json;
using ToneForge.AppCore;

namespace ToneForge.Desktop.ViewModels;

// This inventory is descriptive source evidence only. It never exposes a MIDI
// command or claims that a listed algorithm is selectable on this firmware.
public sealed record EffectAlgorithmParameterRow(string Name, string AddressDetail,
    string EvidenceDetail);

public sealed record EffectAlgorithmRow(string Id, string Name, string Category,
    string Slot, string SupportDetail, string EvidenceDetail,
    IReadOnlyList<EffectAlgorithmParameterRow> Parameters)
{
    public string ListLabel => $"{Name} · {Slot}";
    public string ParameterCountText => $"{Parameters.Count} adres adayı";
}

public sealed record AlgorithmCategoryRow(string Key, string Name, string CountText);

public sealed record EffectCatalogLoadResult(IReadOnlyList<EffectAlgorithmRow> Effects,
    string Status);

// The catalog is static, but a few exact addresses have stronger evidence in
// ParameterCatalog. Address evidence does not verify an algorithm or its FX TYPE.
public static class EffectAddressEvidence
{
    public static string Describe(string addressHex, int dataLength)
    {
        ParameterKnowledge? known = ParameterCatalog.Knowledge.FirstOrDefault(item =>
            item.AddressHex == addressHex && item.DataLength == dataLength);
        return known?.EvidenceLevel switch
        {
            EvidenceLevel.ControlledNs1Write =>
                "NS1 47/48 önceki kontrollü deney; bu aşamada yeni yazma kapalı",
            EvidenceLevel.IndependentRead =>
                "Bu adres ayrı araştırma aracında iki kez bağımsız RQ1 ile okundu; algoritma desteği bilinmiyor",
            EvidenceLevel.PassiveTraffic =>
                "Tone Studio pasif blok yanıtı; tekil RQ1 kanıtı yok",
            EvidenceLevel.PackageMapped =>
                "Paket adres adayı; tekil RQ1 kanıtı yok",
            _ => "Bu katalogda tekil RQ1 kanıtı yok"
        };
    }
}

public static class EffectCatalogReader
{
    public const string ResourceName = "ToneForge.Desktop.Data.Phase4EffectCatalog.json";

    public static EffectCatalogLoadResult LoadBundled()
    {
        try
        {
            using Stream stream = typeof(EffectCatalogReader).Assembly
                .GetManifestResourceStream(ResourceName)
                ?? throw new InvalidDataException("Gömülü efekt kataloğu bulunamadı.");
            IReadOnlyList<EffectAlgorithmRow> effects = Read(stream);
            return new EffectCatalogLoadResult(effects,
                $"{effects.Count} statik algoritma kaydı · destek ve tür kodu doğrulanmadı");
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException
            or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return new EffectCatalogLoadResult(Array.Empty<EffectAlgorithmRow>(),
                "Efekt kataloğu açılamadı: " + ex.Message);
        }
    }

    public static IReadOnlyList<EffectAlgorithmRow> Read(Stream stream)
    {
        using JsonDocument document = JsonDocument.Parse(stream);
        JsonElement root = document.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32() != 1)
            throw new InvalidDataException("Desteklenmeyen efekt kataloğu sürümü.");
        JsonElement effects = root.GetProperty("effects");
        if (effects.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Efekt listesi dizi değil.");

        var result = new List<EffectAlgorithmRow>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement effect in effects.EnumerateArray())
        {
            string id = RequiredString(effect, "id");
            string name = RequiredString(effect, "name");
            string category = RequiredString(effect, "category");
            string slot = RequiredString(effect, "slot");
            if (!ids.Add(id)) throw new InvalidDataException("Yinelenen efekt kimliği: " + id);
            if (effect.GetProperty("writeAllowed").GetBoolean() ||
                effect.GetProperty("verificationStatus").GetString() != "statik-aday" ||
                effect.GetProperty("executionEnvironment").GetString() != "hardware-candidate" ||
                effect.GetProperty("hardwareSupport").GetString() != "bilinmiyor" ||
                effect.GetProperty("activeState").GetString() != "bilinmiyor" ||
                effect.GetProperty("selectionCode").ValueKind != JsonValueKind.Null)
                throw new InvalidDataException("Efekt kataloğu güvenli aday sözleşmesine uymuyor: " + id);
            JsonElement selector = effect.TryGetProperty("selector", out JsonElement selected)
                ? selected : default;
            if (selector.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) &&
                (selector.ValueKind != JsonValueKind.Object ||
                 selector.GetProperty("writeAllowed").GetBoolean()))
                throw new InvalidDataException("Efekt seçicisi yazmaya açık: " + id);

            JsonElement rawParameters = effect.GetProperty("parameters");
            if (rawParameters.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Efekt parametre listesi dizi değil: " + id);
            var parameters = new List<EffectAlgorithmParameterRow>();
            foreach (JsonElement parameter in rawParameters.EnumerateArray())
            {
                if (parameter.GetProperty("writeAllowed").GetBoolean())
                    throw new InvalidDataException("Katalog yazma adayı içeriyor: " + id);
                string parameterName = RequiredString(parameter, "name");
                string address = RequiredString(parameter, "address");
                int length = parameter.GetProperty("length").GetInt32();
                if (length < 1) throw new InvalidDataException("Geçersiz veri boyu: " + id);
                JsonElement samples = parameter.GetProperty("passiveSamples");
                if (samples.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("Pasif örnek alanı dizi değil: " + id);
                parameters.Add(new EffectAlgorithmParameterRow(parameterName,
                    $"{address} · {length} bayt · aralık bilinmiyor",
                    $"{samples.GetArrayLength()} pasif blok örneği · " +
                    EffectAddressEvidence.Describe(address, length)));
            }
            bool? swfLabel = effect.TryGetProperty("swfLabelPresent", out JsonElement label)
                ? label.GetBoolean() : null;
            result.Add(new EffectAlgorithmRow(id, name, category, slot,
                "KATANA DSP adayı · bağlı firmware desteği bilinmiyor · seçici kodu eşlenmedi",
                swfLabel switch
                {
                    true => "Kurulu SWF'de ad etiketi var; donanım desteği kanıtı değildir.",
                    false => "İsim yalnız paket haritasında; SWF etiketi doğrulanmadı.",
                    null => "Bu aile için SWF etiketi ayrıca sınıflanmadı."
                },
                parameters.AsReadOnly()));
        }
        if (result.Count == 0) throw new InvalidDataException("Efekt kataloğu boş.");
        return result.AsReadOnly();
    }

    private static string RequiredString(JsonElement parent, string key)
    {
        string? value = parent.GetProperty(key).GetString();
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidDataException("Boş katalog alanı: " + key);
        return value;
    }
}
