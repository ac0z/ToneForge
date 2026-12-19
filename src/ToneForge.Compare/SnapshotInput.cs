using System.Text.Json;
using ToneForge.AppCore;

namespace ToneForge.Compare;

internal sealed record SnapshotInput(string Name, IReadOnlyList<SnapshotSample> Samples)
{
    private static readonly string[] Sentinels = ["AmpType", "PanelGain", "SignalChainPattern"];

    public static SnapshotInput Read(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > 1024 * 1024)
            throw new InvalidDataException("Input exceeds 1 MiB.");
        using var document = JsonDocument.Parse(file, new JsonDocumentOptions
        {
            AllowDuplicateProperties = false,
            MaxDepth = 32
        });

        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Expected a preset or a successful probe sweep.");
        if (root.TryGetProperty("schemaVersion", out _))
        {
            var preset = ToneForgePresetStore.ParseDocument(root);
            return new SnapshotInput(preset.Name, SnapshotComparison.FromPreset(preset));
        }

        string? mode = Text(root, "Mode");
        if (mode is not ("simulation-sweep" or "physical-rq1-sweep") ||
            !root.TryGetProperty("Succeeded", out var success) || success.ValueKind != JsonValueKind.True ||
            !root.TryGetProperty("Entries", out var entries) || entries.ValueKind != JsonValueKind.Array ||
            entries.GetArrayLength() is 0 or > 256)
            throw new InvalidDataException("Expected a successful sweep with 1–256 entries or a v1 preset.");

        var samples = entries.EnumerateArray().Select(ReadEntry).ToList();
        // Missing ordinary keys are comparable. Removing both consistency reads
        // must never turn an unverified sweep into an apparently stable one.
        foreach (string key in Sentinels)
            if (!samples.Any(s => key.Equals(s.Key, StringComparison.OrdinalIgnoreCase)))
                samples.Add(new(key, null, 0, Error: "Missing both sentinel readings."));
        return new SnapshotInput(mode == "simulation-sweep" ? "Simulated sweep" : "Physical sweep", samples);
    }

    private static string? Text(JsonElement item, string field) =>
        item.TryGetProperty(field, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() : null;

    private static int? Number(JsonElement item, string field) =>
        item.TryGetProperty(field, out var property) && property.ValueKind == JsonValueKind.Number &&
        property.TryGetInt32(out int value) ? value : null;

    private static SnapshotSample ReadEntry(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object || Text(entry, "Key")?.Trim() is not { Length: > 0 and <= 128 } key)
            throw new InvalidDataException("Sweep entry requires a nonempty key of at most 128 characters.");
        int length = Number(entry, "DataLength") ?? 0;
        string stage = Text(entry, "Stage") ?? "";
        var sample = new SnapshotSample(key, Number(entry, "Value"), length, stage);
        var parameter = UniversalParameterRegistry.Katana50.All.FirstOrDefault(p =>
            string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
        if (parameter is null || parameter.ReadAccess == ParameterReadAccess.None)
            return sample with { Error = "Unknown or unreadable key." };
        if (Sentinels.Contains(parameter.Key) != (stage is "sentinel-before" or "sentinel-after"))
            return sample with { Error = "Unexpected sentinel stage." };
        if (Text(entry, "AddressHex") != parameter.AddressHex || length != parameter.DataLength)
            return sample with { Error = "Address or data width differs from the registry." };

        // Comparison accepts changing amp values, so verify the frames independently
        // of the replay command's fixed fixture and entry order.
        try
        {
            byte[] request = Frame(entry, "RequestHex");
            byte[] response = Frame(entry, "ResponseHex");
            if (ParameterSysExCodec.DecodeReadResponse(parameter, request, response) != sample.RawValue)
                return sample with { Error = "Reported value differs from decoded response." };
            return sample;
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException)
        {
            return sample with { Error = "Invalid SysEx request or response." };
        }
    }

    private static byte[] Frame(JsonElement entry, string name)
    {
        if (Text(entry, name) is not { Length: > 0 and <= 64 } value)
            throw new InvalidDataException("Missing or oversized SysEx frame.");
        return Convert.FromHexString(value.Replace(" ", ""));
    }
}
