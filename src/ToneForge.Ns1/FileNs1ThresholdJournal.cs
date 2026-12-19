#nullable enable
// Durable NS1 safety ledger. A pending/ambiguous ledger blocks the next write.
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using ToneForge.Protocol;

namespace ToneForge.Ns1;

public sealed class FileNs1ThresholdJournal : INs1ThresholdJournal
{
    public const string Schema = "ToneForge.Phase4_5.Ns1ThresholdExperiment.v1";
    private readonly string directory;

    public FileNs1ThresholdJournal(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("NS1 güvenlik günlüğü dizini gerekli.", nameof(directory));
        this.directory = Path.GetFullPath(directory);
    }

    public string Begin(Ns1ExperimentResult prepared)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        if (prepared.Status != "Prepared" || prepared.OriginalValue != 47 ||
            prepared.InitialOnOff != 1 || prepared.WriteAttempted)
            throw new InvalidDataException("NS1 günlüğü yalnız doğrulanmış 47/ON=1 ön durumuyla hazırlanır.");
        Directory.CreateDirectory(directory);
        string? unresolved = FindUnresolved(directory);
        if (unresolved != null) throw new InvalidOperationException(unresolved);
        string path = Path.Combine(directory, "ns1-" +
            DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfff") + "-" +
            Guid.NewGuid().ToString("N") + ".json");
        WriteAtomic(path, Serialize(prepared), overwrite: false);
        return path;
    }

    public void Save(string path, Ns1ExperimentResult current)
    {
        ArgumentNullException.ThrowIfNull(current);
        ValidatePath(path);
        if (!File.Exists(path))
            throw new FileNotFoundException("NS1 Prepared günlüğü yok; DT1 engellendi.", path);
        WriteAtomic(path, Serialize(current), overwrite: true);
    }

    // Called only after closing the transaction's MIDI session and opening a
    // separate read-only session. The exact raw RQ1/DT1 pair is retained.
    public void ConfirmSeparateSessionReadback(string path, Ns1TrafficRecord[] separateTraffic)
    {
        ValidatePath(path);
        ArgumentNullException.ThrowIfNull(separateTraffic);
        if (!File.Exists(path)) throw new FileNotFoundException("NS1 günlüğü bulunamadı.", path);
        if (separateTraffic.Any(t => t.Direction == "TX" && t.Operation.StartsWith("DT1",
            StringComparison.Ordinal)))
            throw new InvalidDataException("Ayrı oturum yalnız RQ1 içerebilir.");
        byte[] request = Ns1ThresholdProtocol.ThresholdRequest();
        string requestHex = Hex(request);
        Ns1TrafficRecord[] requests = separateTraffic.Where(t => t.Direction == "TX" &&
            t.Operation == "RQ1 NS1_THRESHOLD" && t.Hex == requestHex).ToArray();
        Ns1TrafficRecord[] replies = separateTraffic.Where(t => t.Direction == "RX" &&
            t.Operation == "DT1 NS1_THRESHOLD" && t.Hex != null).ToArray();
        if (requests.Length != 1 || replies.Length != 1)
            throw new InvalidDataException("Ayrı oturumda tam bir NS1 Threshold RQ1/DT1 çifti gerekli.");
        byte[] response = ParseHex(replies[0].Hex!);
        if (!RolandSysEx.TryMatchReadResponse(request, response, out DataSetFrame? frame) ||
            frame == null || frame.Data.Length != 1 || frame.Data[0] != 47)
            throw new InvalidDataException("Ayrı oturum NS1 Threshold=47 yanıtı doğrulanmadı.");

        JsonNode root = JsonNode.Parse(File.ReadAllText(path)) ??
            throw new InvalidDataException("NS1 günlüğü okunamadı.");
        if (root["Schema"]?.GetValue<string>() != Schema ||
            root["Status"]?.GetValue<string>() != "Restored" ||
            root["OriginalRaw"]?.GetValue<int>() != 47 ||
            root["ChangedReadback"]?.GetValue<int>() != 48 ||
            root["RestoredReadback"]?.GetValue<int>() != 47 ||
            root["FinalOnOff"]?.GetValue<int>() != 1)
            throw new InvalidDataException("NS1 ilk oturumu tam geri yüklenmiş olarak doğrulanmadı.");
        root["SeparateSessionReadback"] = 47;
        root["SeparateSessionAtUtc"] = DateTimeOffset.UtcNow.ToString("o");
        root["SeparateSessionTraffic"] = JsonSerializer.SerializeToNode(separateTraffic);
        WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(root,
            new JsonSerializerOptions { WriteIndented = true }), overwrite: true);
        using JsonDocument confirmed = JsonDocument.Parse(File.ReadAllText(path));
        if (!IsResolved(confirmed.RootElement))
            throw new InvalidDataException("Ayrı oturum sonrası NS1 günlüğü tam çözülmedi.");
    }

    public static string? FindUnresolved(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return "NS1 günlük dizini boş; yazma kapısı kapalı.";
        try
        {
            if (!Directory.Exists(directory)) return null;
            if (Directory.EnumerateFiles(directory, "ns1-*.tmp").Any())
                return "Yarım kalmış NS1 günlük dosyası var; yeni DT1 engellendi.";
            foreach (string path in Directory.EnumerateFiles(directory, "ns1-*.json"))
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
                JsonElement root = document.RootElement;
                if (!IsResolved(root))
                    return "Çözülmemiş NS1 günlüğü: " + Path.GetFileName(path) +
                        "; yeni DT1 için elle inceleme gerekli.";
            }
            return null;
        }
        catch (Exception ex)
        {
            return "NS1 güvenlik günlüğü denetlenemedi; yazma kapısı kapalı: " + ex.Message;
        }
    }

    private static bool IsResolved(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            GetString(root, "Schema") != Schema ||
            GetString(root, "AddressHex") != "60 00 06 64" ||
            GetInt(root, "OriginalRaw") != 47 || GetInt(root, "RequestedRaw") != 48 ||
            GetInt(root, "ChangedReadback") != 48 || GetInt(root, "RestoredReadback") != 47 ||
            GetInt(root, "FinalOnOff") != 1 || GetInt(root, "SeparateSessionReadback") != 47 ||
            GetString(root, "Status") != "Restored" || GetBool(root, "IsRestored") != true ||
            GetBool(root, "WriteAttempted") != true)
            return false;
        if (!root.TryGetProperty("TransactionTraffic", out JsonElement traffic) ||
            traffic.ValueKind != JsonValueKind.Array) return false;
        string[] expected = { Hex(Ns1ThresholdProtocol.ThresholdDataSet(48)),
            Hex(Ns1ThresholdProtocol.ThresholdDataSet(47)) };
        int index = 0;
        foreach (JsonElement entry in traffic.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) return false;
            if (GetString(entry, "Operation") == "DT1 NS1_THRESHOLD" &&
                GetString(entry, "Direction") == "TX")
            {
                if (index >= expected.Length || GetString(entry, "Hex") != expected[index])
                    return false;
                index++;
            }
        }
        if (index != expected.Length) return false;
        if (!root.TryGetProperty("SeparateSessionTraffic", out JsonElement separate) ||
            separate.ValueKind != JsonValueKind.Array) return false;
        string request = Hex(Ns1ThresholdProtocol.ThresholdRequest());
        int tx = 0, rx = 0;
        foreach (JsonElement entry in separate.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) return false;
            string? direction = GetString(entry, "Direction");
            string? operation = GetString(entry, "Operation");
            if (direction == "TX")
            {
                if (operation != "RQ1 NS1_THRESHOLD" || GetString(entry, "Hex") != request)
                    return false;
                tx++;
            }
            if (direction == "RX")
            {
                if (operation != "DT1 NS1_THRESHOLD" ||
                    !TryParseSeparateResponse(GetString(entry, "Hex"))) return false;
                rx++;
            }
        }
        return tx == 1 && rx == 1;
    }

    private static bool TryParseSeparateResponse(string? hex)
    {
        try
        {
            byte[] request = Ns1ThresholdProtocol.ThresholdRequest();
            return RolandSysEx.TryMatchReadResponse(request, ParseHex(hex), out DataSetFrame? frame) &&
                frame != null && frame.Data.Length == 1 && frame.Data[0] == 47;
        }
        catch { return false; }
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

    private static byte[] Serialize(Ns1ExperimentResult result) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        Schema,
        CapturedAtUtc = DateTimeOffset.UtcNow,
        DeviceModel = "KATANA-50 (physical label confirmation required by caller)",
        Firmware = "Unknown",
        AddressHex = "60 00 06 64",
        OriginalRaw = result.OriginalValue,
        RequestedRaw = 48,
        result.Status,
        result.WriteAttempted,
        result.ChangedReadback,
        result.RestoredReadback,
        result.InitialOnOff,
        result.FinalOnOff,
        result.IsRestored,
        result.Error,
        TransactionTraffic = result.Traffic,
        SeparateSessionReadback = (int?)null,
        SeparateSessionTraffic = (Ns1TrafficRecord[]?)null
    }, new JsonSerializerOptions { WriteIndented = true });

    private void ValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("NS1 günlük yolu boş.", nameof(path));
        string full = Path.GetFullPath(path);
        string prefix = directory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(full).StartsWith("ns1-", StringComparison.Ordinal) ||
            !full.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("NS1 güvenlik günlüğü yolu izinli dizinde değil.");
    }

    private static void WriteAtomic(string path, byte[] json, bool overwrite)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 4096, FileOptions.WriteThrough))
        {
            stream.Write(json);
            stream.Flush(true);
        }
        File.Move(temporary, path, overwrite);
    }

    private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace('-', ' ');
    private static byte[] ParseHex(string? hex) =>
        string.IsNullOrWhiteSpace(hex) ? Array.Empty<byte>() :
        hex.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(part => Convert.ToByte(part, 16)).ToArray();
}
