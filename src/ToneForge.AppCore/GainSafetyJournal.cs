#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ToneForge.AppCore;

public static class GainSafetyJournal
{
    // An unresolved write must survive app restarts and simulation/hardware mode changes.
    // The application deliberately offers no automatic clear operation.
    public static string? FindUnresolved(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return "Gain güvenlik günlüğü konumu boş; yazma kapısı kapalı.";
        try
        {
            if (!Directory.Exists(directory)) return null;
            if (Directory.EnumerateFiles(directory, "gain-*.tmp").Any())
                return "Yarım kalmış Gain güvenlik günlüğü var; yazma için elle inceleme gerekli.";
            foreach (string path in Directory.EnumerateFiles(directory, "gain-*.json"))
            {
                using JsonDocument json = JsonDocument.Parse(File.ReadAllText(path));
                JsonElement root = json.RootElement;
                bool commonValid = root.ValueKind == JsonValueKind.Object &&
                    GetString(root, "Schema") == "ToneForge.Phase3.GainExperiment.v1" &&
                    GetString(root, "AddressHex") == "60 00 00 52" &&
                    GetInt(root, "OriginalRaw") == 96 &&
                    GetInt(root, "RequestedRaw") == 95;
                bool restored = commonValid && GetString(root, "Status") == "Restored" &&
                    GetBool(root, "WriteAttempted") == true &&
                    GetInt(root, "ChangedReadback") == 95 &&
                    GetInt(root, "RestoredReadback") == 96 &&
                    GetBool(root, "IsRestored") == true &&
                    HasExpectedGainWrites(root);
                bool abortedNoWrite = commonValid &&
                    GetString(root, "Status") == "AbortedNoWrite" &&
                    GetBool(root, "WriteAttempted") == false &&
                    (GetString(root, "ControllerStatus") is "PreReadFailed" or "PreReadChanged" or "Rejected") &&
                    NoDataSetAttempt(root);
                if (!restored && !abortedNoWrite)
                    return "Çözülmemiş Gain günlüğü: " + Path.GetFileName(path) +
                        "; yeni DT1 için elle inceleme gerekli.";
            }
            return null;
        }
        catch (Exception ex)
        {
            return "Gain güvenlik günlüğü denetlenemedi; yazma kapısı kapalı: " + ex.Message;
        }
    }

    private static string? GetString(JsonElement root, string key) =>
        root.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static int? GetInt(JsonElement root, string key) =>
        root.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int parsed) ? parsed : null;

    private static bool? GetBool(JsonElement root, string key) =>
        root.TryGetProperty(key, out JsonElement value) &&
        (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False)
            ? value.GetBoolean() : null;

    private static bool NoDataSetAttempt(JsonElement root)
    {
        if (!root.TryGetProperty("TransactionTraffic", out JsonElement traffic) ||
            traffic.ValueKind != JsonValueKind.Array) return false;
        foreach (JsonElement item in traffic.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) return false;
            if (GetString(item, "Operation") == "DT1" &&
                GetString(item, "Direction") == "TX") return false;
        }
        return true;
    }

    private static bool HasExpectedGainWrites(JsonElement root)
    {
        if (!root.TryGetProperty("TransactionTraffic", out JsonElement traffic) ||
            traffic.ValueKind != JsonValueKind.Array) return false;
        string[] expected =
        {
            "F0 41 00 00 00 00 33 12 60 00 00 52 5F 6F F7",
            "F0 41 00 00 00 00 33 12 60 00 00 52 60 6E F7"
        };
        int index = 0;
        foreach (JsonElement item in traffic.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) return false;
            if (GetString(item, "Operation") == "DT1" &&
                GetString(item, "Direction") == "TX")
            {
                if (index >= expected.Length || GetString(item, "Hex") != expected[index])
                    return false;
                index++;
            }
        }
        return index == expected.Length;
    }
}
