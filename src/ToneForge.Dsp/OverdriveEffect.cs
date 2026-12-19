namespace ToneForge.Dsp;

public sealed class OverdriveEffect : DspEffectBase
{
    private readonly SmoothedParameter gainDb = new(0);
    private readonly SmoothedParameter drive = new(0.25f);
    private readonly SmoothedParameter toneHz = new(6000);
    private readonly SmoothedParameter levelDb = new(-6);
    private float[] lowpass = [];
    private float[] previousInput = [];
    private int sampleRate;

    public override string TypeId => "overdrive";

    protected override void OnPrepare(int rate, int channels, int maxBlockFrames)
    {
        sampleRate = rate;
        lowpass = new float[channels];
        previousInput = new float[channels];
        foreach (SmoothedParameter parameter in new[] { gainDb, drive, toneHz, levelDb })
        {
            parameter.Prepare(rate);
            parameter.Reset();
        }
    }

    protected override void ProcessWet(Span<float> block, int frames, int channels)
    {
        for (int frame = 0; frame < frames; frame++)
        {
            float preGain = DspMath.DbToLinear(gainDb.Next());
            float nonlinearGain = 1 + 24 * drive.Next();
            float tone = MathF.Min(toneHz.Next(), sampleRate * 0.45f);
            float coefficient = 1 - MathF.Exp(-2 * MathF.PI * tone / sampleRate);
            float level = DspMath.DbToLinear(levelDb.Next());
            int offset = frame * channels;
            for (int channel = 0; channel < channels; channel++)
            {
                int index = offset + channel;
                float input = block[index] * preGain;
                // 2x midpoint sampling and low-pass output reduce, but do not eliminate,
                // nonlinear aliasing. This is not a fully band-limited oversampler.
                float half = 0.5f * (previousInput[channel] + input);
                float shaped = 0.5f * (MathF.Tanh(half * nonlinearGain) +
                    MathF.Tanh(input * nonlinearGain));
                previousInput[channel] = input;
                lowpass[channel] = DspMath.FiniteSample(lowpass[channel] +
                    coefficient * (shaped - lowpass[channel]));
                block[index] = DspMath.FiniteSample(lowpass[channel] * level);
            }
        }
    }

    public override void SetParameter(string key, float value)
    {
        switch (key)
        {
            case "gain_db": DspMath.ValidateRange(key, value, -24, 24); gainDb.Set(value); break;
            case "drive": DspMath.ValidateRange(key, value, 0, 1); drive.Set(value); break;
            case "tone_hz": DspMath.ValidateRange(key, value, 500, 12000); toneHz.Set(value); break;
            case "level_db": DspMath.ValidateRange(key, value, -24, 12); levelDb.Set(value); break;
            default: base.SetParameter(key, value); break;
        }
    }

    public override float GetParameter(string key) => key switch
    {
        "gain_db" => gainDb.Target,
        "drive" => drive.Target,
        "tone_hz" => toneHz.Target,
        "level_db" => levelDb.Target,
        _ => base.GetParameter(key)
    };
}
