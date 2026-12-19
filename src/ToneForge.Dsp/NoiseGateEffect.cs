namespace ToneForge.Dsp;

public sealed class NoiseGateEffect : DspEffectBase
{
    private readonly SmoothedParameter thresholdDb = new(-50);
    private float attackMs = 5;
    private float releaseMs = 150;
    private int sampleRate;
    private float envelope;
    private float gateGain;

    public override string TypeId => "noise_gate";

    protected override void OnPrepare(int rate, int channels, int maxBlockFrames)
    {
        sampleRate = rate;
        envelope = 0;
        gateGain = 0;
        thresholdDb.Prepare(rate);
        thresholdDb.Reset();
    }

    protected override void ProcessWet(Span<float> block, int frames, int channels)
    {
        float attack = DspMath.SmoothingCoefficient(Volatile.Read(ref attackMs), sampleRate);
        float release = DspMath.SmoothingCoefficient(Volatile.Read(ref releaseMs), sampleRate);
        for (int frame = 0; frame < frames; frame++)
        {
            int offset = frame * channels;
            float detector = 0;
            for (int channel = 0; channel < channels; channel++)
                detector = MathF.Max(detector, MathF.Abs(block[offset + channel]));
            envelope = DspMath.FiniteSample(detector +
                (detector > envelope ? attack : release) * (envelope - detector));
            float desired = envelope >= DspMath.DbToLinear(thresholdDb.Next()) ? 1 : 0;
            gateGain = DspMath.FiniteSample(desired +
                (desired > gateGain ? attack : release) * (gateGain - desired));
            for (int channel = 0; channel < channels; channel++)
                block[offset + channel] *= gateGain;
        }
    }

    public override void SetParameter(string key, float value)
    {
        switch (key)
        {
            case "threshold_db": DspMath.ValidateRange(key, value, -80, 0); thresholdDb.Set(value); break;
            case "attack_ms": DspMath.ValidateRange(key, value, 0.1f, 100); Volatile.Write(ref attackMs, value); break;
            case "release_ms": DspMath.ValidateRange(key, value, 5, 2000); Volatile.Write(ref releaseMs, value); break;
            default: base.SetParameter(key, value); break;
        }
    }

    public override float GetParameter(string key) => key switch
    {
        "threshold_db" => thresholdDb.Target,
        "attack_ms" => Volatile.Read(ref attackMs),
        "release_ms" => Volatile.Read(ref releaseMs),
        _ => base.GetParameter(key)
    };
}
