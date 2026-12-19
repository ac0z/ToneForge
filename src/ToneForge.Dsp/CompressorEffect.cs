namespace ToneForge.Dsp;

public sealed class CompressorEffect : DspEffectBase
{
    private readonly SmoothedParameter thresholdDb = new(-24);
    private readonly SmoothedParameter ratio = new(3);
    private readonly SmoothedParameter makeupDb = new(0);
    private float attackMs = 10;
    private float releaseMs = 150;
    private int sampleRate;
    private float envelope;
    private float gainDb;

    public override string TypeId => "compressor";

    protected override void OnPrepare(int rate, int channels, int maxBlockFrames)
    {
        sampleRate = rate;
        envelope = gainDb = 0;
        foreach (SmoothedParameter parameter in new[] { thresholdDb, ratio, makeupDb })
        {
            parameter.Prepare(rate);
            parameter.Reset();
        }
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
            float excessDb = MathF.Max(0, DspMath.LinearToDb(envelope) - thresholdDb.Next());
            float targetDb = -excessDb * (1 - 1 / ratio.Next());
            gainDb = DspMath.FiniteSample(targetDb +
                (targetDb < gainDb ? attack : release) * (gainDb - targetDb));
            float amplitude = DspMath.DbToLinear(gainDb + makeupDb.Next());
            for (int channel = 0; channel < channels; channel++)
                block[offset + channel] *= amplitude;
        }
    }

    public override void SetParameter(string key, float value)
    {
        switch (key)
        {
            case "threshold_db": DspMath.ValidateRange(key, value, -60, 0); thresholdDb.Set(value); break;
            case "ratio": DspMath.ValidateRange(key, value, 1, 20); ratio.Set(value); break;
            case "attack_ms": DspMath.ValidateRange(key, value, 0.1f, 200); Volatile.Write(ref attackMs, value); break;
            case "release_ms": DspMath.ValidateRange(key, value, 5, 2000); Volatile.Write(ref releaseMs, value); break;
            case "makeup_db": DspMath.ValidateRange(key, value, -24, 24); makeupDb.Set(value); break;
            default: base.SetParameter(key, value); break;
        }
    }

    public override float GetParameter(string key) => key switch
    {
        "threshold_db" => thresholdDb.Target,
        "ratio" => ratio.Target,
        "attack_ms" => Volatile.Read(ref attackMs),
        "release_ms" => Volatile.Read(ref releaseMs),
        "makeup_db" => makeupDb.Target,
        _ => base.GetParameter(key)
    };
}
