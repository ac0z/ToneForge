namespace ToneForge.Dsp;

public sealed class ParametricEqEffect : DspEffectBase
{
    private readonly EqBand[] bands = [new(160), new(1000), new(5000)];
    private int sampleRate;

    public override string TypeId => "parametric_eq";

    protected override void OnPrepare(int rate, int channels, int maxBlockFrames)
    {
        sampleRate = rate;
        foreach (EqBand band in bands) band.Prepare(rate, channels);
    }

    protected override void ProcessWet(Span<float> block, int frames, int channels)
    {
        for (int frame = 0; frame < frames; frame++)
        {
            foreach (EqBand band in bands) band.Step(sampleRate, frame % 16 == 0);
            int offset = frame * channels;
            for (int channel = 0; channel < channels; channel++)
            {
                float value = block[offset + channel];
                foreach (EqBand band in bands) value = band.Process(channel, value);
                block[offset + channel] = DspMath.FiniteSample(value);
            }
        }
    }

    public override void SetParameter(string key, float value)
    {
        if (TryBand(key, out EqBand band, out BandField field))
        {
            switch (field)
            {
                case BandField.Hz: DspMath.ValidateRange(key, value, 20, 20000); band.Frequency.Set(value); return;
                case BandField.GainDb: DspMath.ValidateRange(key, value, -18, 18); band.GainDb.Set(value); return;
                case BandField.Q: DspMath.ValidateRange(key, value, 0.2f, 10); band.Q.Set(value); return;
            }
        }
        base.SetParameter(key, value);
    }

    public override float GetParameter(string key)
    {
        if (TryBand(key, out EqBand band, out BandField field))
            return field switch
            {
                BandField.Hz => band.Frequency.Target,
                BandField.GainDb => band.GainDb.Target,
                BandField.Q => band.Q.Target,
                _ => base.GetParameter(key)
            };
        return base.GetParameter(key);
    }

    private enum BandField { None, Hz, GainDb, Q }

    private bool TryBand(string key, out EqBand band, out BandField field)
    {
        band = null!;
        field = BandField.None;
        if (key.Length < 7 || !key.StartsWith("band", StringComparison.Ordinal) ||
            key[4] is < '1' or > '3' || key[5] != '_') return false;
        band = bands[key[4] - '1'];
        ReadOnlySpan<char> suffix = key.AsSpan(6);
        if (suffix.SequenceEqual("hz")) field = BandField.Hz;
        else if (suffix.SequenceEqual("gain_db")) field = BandField.GainDb;
        else if (suffix.SequenceEqual("q")) field = BandField.Q;
        return true;
    }

    private sealed class EqBand(float frequency)
    {
        public readonly SmoothedParameter Frequency = new(frequency);
        public readonly SmoothedParameter GainDb = new(0);
        public readonly SmoothedParameter Q = new(1);
        private float[] z1 = [];
        private float[] z2 = [];
        private float b0 = 1, b1, b2, a1, a2;
        private bool unity = true;
        private float steppedFrequency, steppedGain, steppedQ;

        public void Prepare(int rate, int channels)
        {
            z1 = new float[channels];
            z2 = new float[channels];
            foreach (SmoothedParameter parameter in new[] { Frequency, GainDb, Q })
            {
                parameter.Prepare(rate);
                parameter.Reset();
            }
            Step(rate, true);
        }

        public void Step(int rate, bool updateCoefficients)
        {
            steppedFrequency = Frequency.Next();
            steppedGain = GainDb.Next();
            steppedQ = Q.Next();
            if (!updateCoefficients) return;
            unity = MathF.Abs(steppedGain) < 1e-5f;
            if (unity) { b0 = 1; b1 = b2 = a1 = a2 = 0; return; }
            float hz = Math.Clamp(steppedFrequency, 20, rate * 0.45f);
            float omega = 2 * MathF.PI * hz / rate;
            float cos = MathF.Cos(omega);
            float alpha = MathF.Sin(omega) / (2 * steppedQ);
            float a = MathF.Pow(10, steppedGain / 40);
            float denominator = 1 + alpha / a;
            b0 = (1 + alpha * a) / denominator;
            b1 = (-2 * cos) / denominator;
            b2 = (1 - alpha * a) / denominator;
            a1 = (-2 * cos) / denominator;
            a2 = (1 - alpha / a) / denominator;
        }

        public float Process(int channel, float input)
        {
            if (unity) return input;
            float output = b0 * input + z1[channel];
            z1[channel] = DspMath.FiniteSample(b1 * input - a1 * output + z2[channel]);
            z2[channel] = DspMath.FiniteSample(b2 * input - a2 * output);
            return output;
        }
    }
}
