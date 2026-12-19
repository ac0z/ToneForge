namespace ToneForge.Dsp;

/// <summary>Bounded Schroeder-style parallel comb and serial all-pass reverberator.</summary>
public sealed class ReverbEffect : DspEffectBase
{
    private static readonly float[] CombLengthsMs = [29.7f, 37.1f, 41.1f, 43.7f];
    private static readonly float[] AllpassLengthsMs = [5f, 1.7f];
    private readonly SmoothedParameter roomSize = new(0.55f);
    private readonly SmoothedParameter damping = new(0.4f);
    private readonly SmoothedParameter decay = new(0.5f);
    private float[][][] combBuffers = [];
    private float[][][] allpassBuffers = [];
    private float[][] combFilter = [];
    private int[][] combIndices = [];
    private int[][] allpassIndices = [];

    public ReverbEffect() => Wet = 0.2f;
    public override string TypeId => "reverb";

    protected override void OnPrepare(int sampleRate, int channels, int maxBlockFrames)
    {
        combBuffers = new float[CombLengthsMs.Length][][];
        combFilter = new float[CombLengthsMs.Length][];
        combIndices = new int[CombLengthsMs.Length][];
        for (int line = 0; line < CombLengthsMs.Length; line++)
        {
            combBuffers[line] = new float[channels][];
            combFilter[line] = new float[channels];
            combIndices[line] = new int[channels];
            for (int channel = 0; channel < channels; channel++)
                combBuffers[line][channel] = new float[Math.Max(2,
                    (int)MathF.Round((CombLengthsMs[line] + channel * 0.23f) * sampleRate / 1000f))];
        }
        allpassBuffers = new float[AllpassLengthsMs.Length][][];
        allpassIndices = new int[AllpassLengthsMs.Length][];
        for (int line = 0; line < AllpassLengthsMs.Length; line++)
        {
            allpassBuffers[line] = new float[channels][];
            allpassIndices[line] = new int[channels];
            for (int channel = 0; channel < channels; channel++)
                allpassBuffers[line][channel] = new float[Math.Max(2,
                    (int)MathF.Round((AllpassLengthsMs[line] + channel * 0.11f) * sampleRate / 1000f))];
        }
        foreach (SmoothedParameter parameter in new[] { roomSize, damping, decay })
        {
            parameter.Prepare(sampleRate);
            parameter.Reset();
        }
    }

    protected override void ProcessWet(Span<float> block, int frames, int channels)
    {
        for (int frame = 0; frame < frames; frame++)
        {
            float room = roomSize.Next();
            float damp = damping.Next();
            float tail = MathF.Min(0.88f, decay.Next() * (0.45f + 0.4f * room));
            int offset = frame * channels;
            for (int channel = 0; channel < channels; channel++)
            {
                float input = block[offset + channel];
                float sum = 0;
                for (int line = 0; line < combBuffers.Length; line++)
                {
                    float[] ring = combBuffers[line][channel];
                    int index = combIndices[line][channel];
                    float delayed = ring[index];
                    float filtered = DspMath.FiniteSample(
                        delayed * (1 - damp) + combFilter[line][channel] * damp);
                    combFilter[line][channel] = filtered;
                    ring[index] = DspMath.FiniteSample(input + filtered * tail);
                    combIndices[line][channel] = index + 1 == ring.Length ? 0 : index + 1;
                    sum += delayed;
                }
                float output = sum * (1f / CombLengthsMs.Length);
                for (int line = 0; line < allpassBuffers.Length; line++)
                {
                    float[] ring = allpassBuffers[line][channel];
                    int index = allpassIndices[line][channel];
                    const float feedback = 0.5f;
                    float delayed = ring[index];
                    ring[index] = DspMath.FiniteSample(output + feedback * delayed);
                    output = DspMath.FiniteSample(delayed - feedback * ring[index]);
                    allpassIndices[line][channel] = index + 1 == ring.Length ? 0 : index + 1;
                }
                block[offset + channel] = DspMath.FiniteSample(output);
            }
        }
    }

    public override void SetParameter(string key, float value)
    {
        switch (key)
        {
            case "room_size": DspMath.ValidateRange(key, value, 0.1f, 1); roomSize.Set(value); break;
            case "damping": DspMath.ValidateRange(key, value, 0, 1); damping.Set(value); break;
            case "decay": DspMath.ValidateRange(key, value, 0.1f, 0.9f); decay.Set(value); break;
            default: base.SetParameter(key, value); break;
        }
    }

    public override float GetParameter(string key) => key switch
    {
        "room_size" => roomSize.Target,
        "damping" => damping.Target,
        "decay" => decay.Target,
        _ => base.GetParameter(key)
    };
}
