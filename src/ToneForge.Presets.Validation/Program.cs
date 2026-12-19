using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using ToneForge.AppCore;

int count = 0;
void Check(bool condition, string label)
{
    if (!condition) throw new InvalidDataException("FAIL: " + label);
    count++;
    Console.WriteLine("PASS: " + label);
}
void Reject(Action operation, string label)
{
    bool rejected = false;
    try { operation(); }
    catch (InvalidDataException) { rejected = true; }
    Check(rejected, label);
}

string directory = Path.Combine(Path.GetTempPath(), "ToneForge-PresetValidation-" + Guid.NewGuid().ToString("N"));
string tempRoot = Path.GetFullPath(Path.GetTempPath());
if (!Path.GetFullPath(directory).StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Test klasörü geçici kökün dışında.");
try
{
    var store = new ToneForgePresetStore(directory);
    Check(store.List().Count == 0 && !Directory.Exists(directory), "empty list has no filesystem side effect");
    var draft = new ToneForgePreset
    {
        Name = "Temiz ritim — test",
        AmplifierModel = "KATANA-50",
        AmpTypeRaw = 4,
        EqRawValues = new Dictionary<string, int> { ["Bass"] = 54, ["Middle"] = 51 },
        ParameterRawValues = new Dictionary<string, int> { ["Gain"] = 96, ["NS1_THRESHOLD"] = 47 },
        Effects = new List<ToneForgePresetEffect>
        {
            new() { EffectId = "BOSS_REVERB", Category = "Reverb", Source = "Hardware",
                Slot = "REVERB", Enabled = true, RawParameters = new() { ["Level"] = 24 } },
            new() { EffectId = "FutureChorus", Category = "Modulation",
                Source = "SoftwareDraft", Slot = "draft-1", Enabled = null }
        },
        SignalChainDraft = new() { "Amp", "REVERB", "draft-1" },
        Notes = "Yalnız yerel taslak; donanıma uygulanmadı.\nİkinci satır.",
        Tags = new() { "clean", "test" }
    };
    ToneForgePreset saved = store.Save(draft);
    Check(draft.Id == Guid.Empty && draft.CreatedAtUtc == default &&
        saved.Id != Guid.Empty && saved.CreatedAtUtc == saved.UpdatedAtUtc,
        "save assigns metadata without mutating caller");
    string path = Path.Combine(directory, saved.Id.ToString("N") + ".json");
    Check(File.Exists(path) && Directory.GetFiles(directory, "*.tmp").Length == 0,
        "GUID file exists without leftover staging file");
    ToneForgePreset loaded = store.Load(saved.Id);
    Check(loaded.Name == draft.Name && loaded.AmplifierModel == "KATANA-50" &&
        loaded.AmpTypeRaw == 4 && loaded.EqRawValues["Bass"] == 54 &&
        loaded.ParameterRawValues["NS1_THRESHOLD"] == 47 &&
        loaded.Effects[0].Source == "Hardware" &&
        loaded.Effects[1].Source == "SoftwareDraft" &&
        loaded.Effects[0].RawParameters["Level"] == 24 &&
        loaded.SignalChainDraft.SequenceEqual(draft.SignalChainDraft) &&
        loaded.Notes == draft.Notes && loaded.Tags.SequenceEqual(draft.Tags),
        "complete local preset round trip");
    loaded.Name = "Düzenlenmiş";
    loaded.EqRawValues["Bass"] = 33;
    ToneForgePreset updated = store.Save(loaded);
    Check(updated.Id == saved.Id && updated.CreatedAtUtc == saved.CreatedAtUtc &&
        updated.UpdatedAtUtc > saved.UpdatedAtUtc && store.Load(saved.Id).EqRawValues["Bass"] == 33,
        "update preserves identity and creation time");
    Check(store.List() is { Count: 1 } && store.List()[0].Name == "Düzenlenmiş" &&
        store.List()[0].AmpTypeRaw == 4, "list returns persisted summary");

    string before = File.ReadAllText(path);
    updated.EqRawValues["Bass"] = -1;
    Reject(() => store.Save(updated), "negative raw value rejected");
    Check(File.ReadAllText(path) == before, "invalid save preserves prior file");
    updated.EqRawValues["Bass"] = 33;
    updated.AmpTypeRaw = 128;
    Reject(() => store.Save(updated), "Amp Type rejects values above MIDI 7-bit byte");
    updated.AmpTypeRaw = 4;
    updated.Effects[0].Source = "HardwareVerified";
    Reject(() => store.Save(updated), "unsupported effect source rejected");
    updated.Effects[0].Source = "Hardware";
    updated.SignalChainDraft = new List<string> { "Amp", "\u0001" };
    Reject(() => store.Save(updated), "control character rejected");
    Check(File.ReadAllText(path) == before, "all invalid saves leave original bytes intact");

    string valid = File.ReadAllText(path);
    ToneForgePreset second = store.Save(new ToneForgePreset
    {
        Name = "Sağlam kayıt", AmplifierModel = "KATANA-50"
    });
    using (JsonDocument doc = JsonDocument.Parse(valid))
    {
        File.WriteAllText(path, valid.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2"));
        Reject(() => store.Load(saved.Id), "future schema rejected");
        File.WriteAllText(path, valid.Replace("\"schemaVersion\": 1,",
            "\"schemaVersion\": 1, \"unexpected\": true,"));
        Reject(() => store.Load(saved.Id), "unknown JSON field rejected");
        File.WriteAllText(path, valid.Replace("\"schemaVersion\": 1,",
            "\"schemaVersion\": 1, \"schemaVersion\": 1,"));
        Reject(() => store.Load(saved.Id), "duplicate top-level JSON property rejected");
        File.WriteAllText(path, valid.Replace("\"Bass\": 33",
            "\"Bass\": 33, \"Bass\": 34"));
        Reject(() => store.Load(saved.Id), "duplicate nested raw value rejected");
        File.WriteAllText(path, valid.Replace(saved.Id.ToString(), Guid.NewGuid().ToString()));
        Reject(() => store.Load(saved.Id), "file name and payload identity mismatch rejected");
        File.WriteAllText(path, valid.Replace("\"notes\":", "\"removedNotes\":"));
        Reject(() => store.Load(saved.Id), "missing mandatory schema field rejected");
        File.WriteAllText(path, "{broken");
        Reject(() => store.Load(saved.Id), "malformed JSON rejected");
        Reject(() => store.List(), "list does not conceal corrupt preset");
        ToneForgePresetLibraryView available = store.ListAvailable();
        Check(available.Presets.Count == 1 && available.Presets[0].Id == second.Id &&
            available.UnreadableFileNames.SequenceEqual(new[] { Path.GetFileName(path) }),
            "resilient UI listing retains healthy presets and reports corrupt file");
        File.WriteAllText(path, valid);
    }
    Check(store.Delete(second.Id), "healthy secondary preset can be removed independently");
    Check(store.Load(saved.Id).Name == "Düzenlenmiş", "valid file reloads after tamper checks");
    Check(store.Delete(saved.Id) && !store.Delete(saved.Id) && store.List().Count == 0,
        "delete only removes chosen local GUID preset");
    bool missing = false;
    try { store.Load(saved.Id); }
    catch (FileNotFoundException) { missing = true; }
    Check(missing, "missing preset reports FileNotFoundException");
    Console.WriteLine($"Preset validation passed: {count} checks.");
}
finally
{
    if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
}
