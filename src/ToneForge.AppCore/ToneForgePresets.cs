#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ToneForge.AppCore;

// A ToneForge preset is a local design document. None of these values confer
// permission to send SysEx or write an amplifier preset.
public sealed class ToneForgePreset
{
    public int SchemaVersion { get; set; } = 1;
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string AmplifierModel { get; set; } = "";
    public int? AmpTypeRaw { get; set; }
    public Dictionary<string, int> EqRawValues { get; set; } = new(StringComparer.Ordinal);
    public List<ToneForgePresetEffect> Effects { get; set; } = new();
    public Dictionary<string, int> ParameterRawValues { get; set; } = new(StringComparer.Ordinal);
    public List<string> SignalChainDraft { get; set; } = new();
    public string Notes { get; set; } = "";
    public List<string> Tags { get; set; } = new();
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public sealed class ToneForgePresetEffect
{
    public string EffectId { get; set; } = "";
    public string Category { get; set; } = "";
    // Hardware, SoftwareDraft, or Unknown. A stored label is not capability proof.
    public string Source { get; set; } = "Unknown";
    public string Slot { get; set; } = "";
    public bool? Enabled { get; set; }
    public Dictionary<string, int> RawParameters { get; set; } = new(StringComparer.Ordinal);
}

public sealed record ToneForgePresetSummary(Guid Id, string Name, string AmplifierModel,
    int? AmpTypeRaw, DateTimeOffset UpdatedAtUtc);

// The UI can keep usable presets visible while explicitly reporting corrupt
// files. The strict List/Load APIs still fail closed for callers that need it.
public sealed record ToneForgePresetLibraryView(
    IReadOnlyList<ToneForgePresetSummary> Presets,
    IReadOnlyList<string> UnreadableFileNames);

/// <summary>
/// Local-only JSON library. One file per GUID, same-directory atomic replacement,
/// strict schema validation, and no dependency on any MIDI transport.
/// </summary>
public sealed class ToneForgePresetStore
{
    private const long MaxFileBytes = 1024 * 1024;
    private static readonly object StoreSync = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static readonly HashSet<string> RequiredFields = new(StringComparer.Ordinal)
    {
        "schemaVersion", "id", "name", "amplifierModel", "ampTypeRaw", "eqRawValues",
        "effects", "parameterRawValues", "signalChainDraft", "notes", "tags",
        "createdAtUtc", "updatedAtUtc"
    };
    private readonly string directory;

    public ToneForgePresetStore(string? directory = null)
    {
        this.directory = Path.GetFullPath(directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ToneForge", "Presets"));
    }

    public string DirectoryPath => directory;

    public IReadOnlyList<ToneForgePresetSummary> List()
    {
        lock (StoreSync)
        {
            if (!Directory.Exists(directory)) return Array.Empty<ToneForgePresetSummary>();
            var items = new List<ToneForgePresetSummary>();
            foreach (string path in Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly))
            {
                if (!TryGetFileId(path, out Guid id)) continue; // Ignore temporary files.
                ToneForgePreset preset = LoadFile(path, id);
                items.Add(new ToneForgePresetSummary(preset.Id, preset.Name,
                    preset.AmplifierModel, preset.AmpTypeRaw, preset.UpdatedAtUtc));
            }
            return items.OrderByDescending(item => item.UpdatedAtUtc)
                .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
    }

    public ToneForgePresetLibraryView ListAvailable()
    {
        lock (StoreSync)
        {
            if (!Directory.Exists(directory))
                return new ToneForgePresetLibraryView(Array.Empty<ToneForgePresetSummary>(),
                    Array.Empty<string>());
            var items = new List<ToneForgePresetSummary>();
            var unreadable = new List<string>();
            foreach (string path in Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly))
            {
                if (!TryGetFileId(path, out Guid id)) continue;
                try
                {
                    ToneForgePreset preset = LoadFile(path, id);
                    items.Add(new ToneForgePresetSummary(preset.Id, preset.Name,
                        preset.AmplifierModel, preset.AmpTypeRaw, preset.UpdatedAtUtc));
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    unreadable.Add(Path.GetFileName(path));
                }
            }
            return new ToneForgePresetLibraryView(
                items.OrderByDescending(item => item.UpdatedAtUtc)
                    .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray(),
                unreadable.OrderBy(name => name, StringComparer.Ordinal).ToArray());
        }
    }

    public ToneForgePreset Load(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("Preset kimliği boş olamaz.", nameof(id));
        lock (StoreSync) return LoadFile(FilePath(id), id);
    }

    public ToneForgePreset Save(ToneForgePreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        lock (StoreSync)
        {
            // Clone before assigning metadata so a failed save never changes the caller's object.
            var saved = Clone(preset);
            saved.Id = saved.Id == Guid.Empty ? Guid.NewGuid() : saved.Id;
            string destination = FilePath(saved.Id);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (File.Exists(destination))
            {
                ToneForgePreset old = LoadFile(destination, saved.Id);
                saved.CreatedAtUtc = old.CreatedAtUtc;
                if (now <= old.UpdatedAtUtc)
                {
                    if (old.UpdatedAtUtc == DateTimeOffset.MaxValue)
                        throw new InvalidDataException("Preset zaman damgası geçersiz.");
                    now = old.UpdatedAtUtc.AddTicks(1);
                }
            }
            else saved.CreatedAtUtc = now;
            saved.UpdatedAtUtc = now;
            Validate(saved);
            Directory.CreateDirectory(directory);
            string temporary = Path.Combine(directory, "." + saved.Id.ToString("N") +
                "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(saved, JsonOptions);
                if (json.Length > MaxFileBytes)
                    throw new InvalidDataException("Preset dosyası 1 MiB sınırını aşıyor.");
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    stream.Write(json);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, destination, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            return Clone(saved);
        }
    }

    public bool Delete(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("Preset kimliği boş olamaz.", nameof(id));
        lock (StoreSync)
        {
            string path = FilePath(id);
            if (!File.Exists(path)) return false;
            // Refuse to silently remove a file whose contents claim a different preset.
            LoadFile(path, id);
            File.Delete(path);
            return true;
        }
    }

    private string FilePath(Guid id) => Path.Combine(directory, id.ToString("N") + ".json");

    private static bool TryGetFileId(string path, out Guid id)
    {
        id = Guid.Empty;
        string name = Path.GetFileNameWithoutExtension(path);
        return name.Length == 32 && Guid.TryParseExact(name, "N", out id) && id != Guid.Empty;
    }

    private static ToneForgePreset LoadFile(string path, Guid expectedId)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete,
            4096, FileOptions.SequentialScan);
        if (stream.Length > MaxFileBytes)
            throw new InvalidDataException("Preset dosyası 1 MiB sınırını aşıyor: " + path);
        byte[] json = new byte[stream.Length];
        stream.ReadExactly(json);
        try
        {
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 32
            });
            ToneForgePreset preset = ParseDocument(document.RootElement);
            if (preset.Id != expectedId)
                throw new InvalidDataException("Preset dosya adı ve içerik kimliği uyuşmuyor: " + path);
            return preset;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Geçersiz preset JSON: " + path, ex);
        }
    }

    // Standalone comparisons share the library schema without importing a file.
    // Library access additionally checks the file name against the stored ID.
    public static ToneForgePreset ParseDocument(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Preset JSON nesne olmalı.");
        RejectDuplicateProperties(root);
        if (!RequiredFields.SetEquals(root.EnumerateObject().Select(p => p.Name)))
            throw new InvalidDataException("Preset şeması eksik veya beklenmeyen alan içeriyor.");
        ToneForgePreset preset = root.Deserialize<ToneForgePreset>(JsonOptions)
            ?? throw new InvalidDataException("Boş preset JSON.");
        Validate(preset);
        return preset;
    }

    private static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                    throw new InvalidDataException("Yinelenen preset JSON alanı: " + property.Name);
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray()) RejectDuplicateProperties(item);
        }
    }

    private static ToneForgePreset Clone(ToneForgePreset preset)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(preset, JsonOptions);
        return JsonSerializer.Deserialize<ToneForgePreset>(json, JsonOptions)
            ?? throw new InvalidDataException("Preset kopyalanamadı.");
    }

    private static void Validate(ToneForgePreset preset)
    {
        if (preset.SchemaVersion != 1)
            throw new InvalidDataException("Desteklenmeyen preset şema sürümü: " + preset.SchemaVersion);
        if (preset.Id == Guid.Empty) throw new InvalidDataException("Preset kimliği boş.");
        Text(preset.Name, "ad", 120, required: true);
        Text(preset.AmplifierModel, "amfi modeli", 80, required: true);
        if (preset.AmpTypeRaw is < 0 or > 127)
            throw new InvalidDataException("Amp Type ham değeri MIDI 7-bit aralığında olmalı.");
        RawMap(preset.EqRawValues, "EQ", 128);
        RawMap(preset.ParameterRawValues, "parametre", 512);
        if (preset.Effects == null || preset.Effects.Count > 64)
            throw new InvalidDataException("Efekt listesi geçersiz.");
        foreach (ToneForgePresetEffect effect in preset.Effects)
        {
            if (effect == null) throw new InvalidDataException("Boş efekt nesnesi.");
            Text(effect.EffectId, "efekt kimliği", 128, required: true);
            Text(effect.Category, "efekt kategorisi", 80);
            Text(effect.Slot, "efekt yuvası", 80);
            if (effect.Source is not ("Hardware" or "SoftwareDraft" or "Unknown"))
                throw new InvalidDataException("Bilinmeyen efekt kaynağı: " + effect.Source);
            RawMap(effect.RawParameters, "efekt parametresi", 128);
        }
        TextList(preset.SignalChainDraft, "zincir taslağı", 64, 128);
        Text(preset.Notes, "notlar", 8192);
        TextList(preset.Tags, "etiket", 32, 40);
        if (preset.CreatedAtUtc == default || preset.UpdatedAtUtc == default ||
            preset.CreatedAtUtc.Offset != TimeSpan.Zero ||
            preset.UpdatedAtUtc.Offset != TimeSpan.Zero ||
            preset.UpdatedAtUtc < preset.CreatedAtUtc)
            throw new InvalidDataException("Preset UTC zaman damgaları geçersiz.");
    }

    private static void RawMap(Dictionary<string, int>? values, string label, int maxCount)
    {
        if (values == null || values.Count > maxCount)
            throw new InvalidDataException(label + " ham değer haritası geçersiz.");
        foreach ((string key, int value) in values)
        {
            Text(key, label + " anahtarı", 128, required: true);
            if (value < 0) throw new InvalidDataException(label + " ham değeri negatif olamaz: " + key);
        }
    }

    private static void TextList(List<string>? values, string label, int maxCount, int maxLength)
    {
        if (values == null || values.Count > maxCount)
            throw new InvalidDataException(label + " listesi geçersiz.");
        foreach (string value in values) Text(value, label, maxLength, required: true);
    }

    private static void Text(string? value, string label, int maxLength, bool required = false)
    {
        if (value == null || value.Length > maxLength ||
            (required && string.IsNullOrWhiteSpace(value)) ||
            value.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t')))
            throw new InvalidDataException("Preset " + label + " alanı geçersiz.");
    }
}
