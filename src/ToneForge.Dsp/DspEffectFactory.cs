namespace ToneForge.Dsp;

public static class DspEffectFactory
{
    private static readonly IReadOnlyDictionary<string, DspParameterDescriptor[]> descriptions =
        new Dictionary<string, DspParameterDescriptor[]>(StringComparer.Ordinal)
        {
            ["noise_gate"] = [
                new("threshold_db", -80, 0, -50, "dBFS"),
                new("attack_ms", 0.1f, 100, 5, "ms"),
                new("release_ms", 5, 2000, 150, "ms"),
                new("wet", 0, 1, 1)],
            ["compressor"] = [
                new("threshold_db", -60, 0, -24, "dBFS"),
                new("ratio", 1, 20, 3, ":1"),
                new("attack_ms", 0.1f, 200, 10, "ms"),
                new("release_ms", 5, 2000, 150, "ms"),
                new("makeup_db", -24, 24, 0, "dB"),
                new("wet", 0, 1, 1)],
            ["overdrive"] = [
                new("gain_db", -24, 24, 0, "dB"),
                new("drive", 0, 1, 0.25f),
                new("tone_hz", 500, 12000, 6000, "Hz"),
                new("level_db", -24, 12, -6, "dB"),
                new("wet", 0, 1, 1)],
            ["parametric_eq"] = [
                new("band1_hz", 20, 20000, 160, "Hz"), new("band1_gain_db", -18, 18, 0, "dB"),
                new("band1_q", 0.2f, 10, 1),
                new("band2_hz", 20, 20000, 1000, "Hz"), new("band2_gain_db", -18, 18, 0, "dB"),
                new("band2_q", 0.2f, 10, 1),
                new("band3_hz", 20, 20000, 5000, "Hz"), new("band3_gain_db", -18, 18, 0, "dB"),
                new("band3_q", 0.2f, 10, 1),
                new("wet", 0, 1, 1)],
            ["delay"] = [
                new("time_ms", 1, 2000, 300, "ms"),
                new("feedback", 0, 0.95f, 0.3f),
                new("wet", 0, 1, 0.25f)],
            ["reverb"] = [
                new("room_size", 0.1f, 1, 0.55f),
                new("damping", 0, 1, 0.4f),
                new("decay", 0.1f, 0.9f, 0.5f),
                new("wet", 0, 1, 0.2f)]
        };

    public static IReadOnlyList<string> SupportedTypeIds { get; } =
        Array.AsReadOnly(descriptions.Keys.ToArray());

    public static IReadOnlyList<DspParameterDescriptor> Describe(string typeId) =>
        descriptions.TryGetValue(typeId, out DspParameterDescriptor[]? result)
            ? Array.AsReadOnly(result)
            : throw new ArgumentException("Bilinmeyen yazılım efekti: " + typeId, nameof(typeId));

    public static IDspEffect Create(string typeId) => typeId switch
    {
        "noise_gate" => new NoiseGateEffect(),
        "compressor" => new CompressorEffect(),
        "overdrive" => new OverdriveEffect(),
        "parametric_eq" => new ParametricEqEffect(),
        "delay" => new DelayEffect(),
        "reverb" => new ReverbEffect(),
        _ => throw new ArgumentException("Bilinmeyen yazılım efekti: " + typeId, nameof(typeId))
    };
}
