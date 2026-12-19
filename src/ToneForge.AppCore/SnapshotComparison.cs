#nullable enable
namespace ToneForge.AppCore;

public sealed record SnapshotSample(string Key, int? RawValue, int DataLength,
    string Stage = "parameter", string? Error = null);

public enum SnapshotChange { Added, Removed, Changed, Unchanged, Invalid }

public sealed record SnapshotDifference(string Key, int? Left, int? Right,
    SnapshotChange Change, string? Error);

/// <summary>
/// Compares saved raw readings without opening a session. Omit unavailable keys.
/// A supplied sample with no value is a failed observation.
/// </summary>
public static class SnapshotComparison
{
    private static readonly Dictionary<string, UniversalParameterDescriptor> Parameters =
        UniversalParameterRegistry.Katana50.All.ToDictionary(p => p.Key, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<SnapshotSample> FromDeviceSnapshot(DeviceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var samples = new List<SnapshotSample>();
        foreach (var parameter in ParameterCatalog.Readable)
            if (snapshot.GetRawValue(parameter.Key) is int value)
                samples.Add(LocalSample(parameter.Key, value));
        return samples;
    }

    public static IReadOnlyList<SnapshotSample> FromPreset(ToneForgePreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        var samples = preset.ParameterRawValues.Select(p => LocalSample(p.Key, p.Value)).ToList();

        // Desktop presets mirror EQ and amp type in separate fields. Consume each
        // exact mirror once so conflicting or duplicate readings remain visible.
        var mirrors = samples.ToHashSet();
        foreach (var pair in preset.EqRawValues)
        {
            var eq = LocalSample(pair.Key, pair.Value);
            if (!mirrors.Remove(eq)) samples.Add(eq);
        }
        if (preset.AmpTypeRaw is int ampType)
        {
            var amp = LocalSample("AmpType", ampType);
            if (!samples.Contains(amp)) samples.Add(amp);
        }
        return samples;
    }

    public static IReadOnlyList<SnapshotDifference> Compare(
        IEnumerable<SnapshotSample> left, IEnumerable<SnapshotSample> right)
    {
        var a = Index(left);
        var b = Index(right);
        var rows = new List<SnapshotDifference>();
        foreach (var key in a.Keys.Union(b.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var first = a.GetValueOrDefault(key);
            var second = b.GetValueOrDefault(key);
            string? error = (first.Error, second.Error) switch
            {
                (null, null) => null,
                (null, var r) => $"Right: {r}",
                (var l, null) => $"Left: {l}",
                (var l, var r) => $"Left: {l}. Right: {r}"
            };
            var change = (first.Value, second.Value) switch
            {
                _ when error != null => SnapshotChange.Invalid,
                (null, _) => SnapshotChange.Added,
                (_, null) => SnapshotChange.Removed,
                (var x, var y) => x == y ? SnapshotChange.Unchanged : SnapshotChange.Changed
            };
            rows.Add(new(key, first.Value, second.Value, change, error));
        }
        return rows;
    }

    private static string Normalize(string key)
    {
        string trimmed = key?.Trim() ?? "";
        return Parameters.GetValueOrDefault(trimmed)?.Key ?? trimmed;
    }

    private static SnapshotSample LocalSample(string key, int value)
    {
        string canonical = Normalize(key);
        return new(canonical, value, Parameters.GetValueOrDefault(canonical)?.DataLength ?? 0);
    }

    private readonly record struct Reading(int? Value, string? Error = null);

    private static Dictionary<string, Reading> Index(IEnumerable<SnapshotSample> samples) =>
        samples.GroupBy(s => Normalize(s.Key), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => Read(g.Key, g.ToArray()), StringComparer.Ordinal);

    private static Reading Read(string key, SnapshotSample[] samples)
    {
        if (!Parameters.TryGetValue(key, out var descriptor)) return new(null, "Unknown parameter");
        if (descriptor.DataLength is not int width) return new(null, "Unknown parameter width");

        if (samples is not [{ Stage: "parameter" }])
        {
            if (samples.All(s => s.Stage == "parameter"))
                return new(null, "Duplicate parameter");
            if (samples.Any(s => s.Stage is not ("parameter" or "sentinel-before" or "sentinel-after")))
                return new(null, "Unknown sample stage");
            if (key is not ("AmpType" or "PanelGain" or "SignalChainPattern") ||
                samples is not [{ Stage: "sentinel-before" }, { Stage: "sentinel-after" }])
                return new(null, "Expected a single matching sentinel-before/sentinel-after pair");
        }

        // Each MIDI data byte contributes seven bits. A demonstrated write
        // window (such as 95–96 on TemporaryGain) does not limit a saved read.
        int maximum = (1 << (7 * width)) - 1;
        foreach (var sample in samples)
        {
            string? error = sample switch
            {
                { Error: not null } => sample.Error,
                _ when sample.DataLength != width => $"Expected width {width}, got {sample.DataLength}",
                { RawValue: null } => "Missing raw value",
                _ when sample.RawValue < 0 || sample.RawValue > maximum => $"Raw value outside 0..{maximum}",
                _ => null
            };
            if (error != null)
                return new(null, sample.Stage == "parameter" ? error : $"{sample.Stage}: {error}");
        }
        if (samples.Length == 2 && samples[0].RawValue != samples[1].RawValue)
            return new(null, $"Unstable sentinel ({samples[0].RawValue} to {samples[1].RawValue})");
        return new(samples[0].RawValue);
    }
}
