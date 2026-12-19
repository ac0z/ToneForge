namespace ToneForge.Dsp;

/// <summary>A single-channel-independent, interleaved float32 block processor.</summary>
public interface IDspEffect
{
    string TypeId { get; }
    bool Bypassed { get; set; }
    float Wet { get; set; }
    void Prepare(int sampleRate, int channels, int maxBlockFrames);
    void Process(Span<float> interleaved, int frames, int channels);
    void SetParameter(string key, float value);
    float GetParameter(string key);
}

public sealed record DspParameterDescriptor(string Key, float Minimum, float Maximum,
    float Default, string Unit = "");

public sealed record DspEffectState(string TypeId, bool Bypassed, float Wet,
    Dictionary<string, float> Parameters);

public sealed record DspChainState(int SampleRate, int Channels, int MaxBlockFrames,
    float InputGainDb, float OutputGainDb, bool ClipProtectionEnabled,
    List<DspEffectState> Effects);
