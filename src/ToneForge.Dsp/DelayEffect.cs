namespace ToneForge.Dsp;

public sealed class DelayEffect : DspEffectBase
{
    private readonly SmoothedParameter timeMs = new(300, 20);
    private readonly SmoothedParameter feedback = new(0.3f);
    private float[][] buffer = [];
    private int sampleRate;
    private int writeIndex;
    private int capacity;

    public DelayEffect() => Wet = 0.25f;
    public override string TypeId => "delay";

    protected override void OnPrepare(int rate, int channels, int maxBlockFrames)
    {
        sampleRate = rate;
        capacity = checked(rate * 2 + 2);
        buffer = new float[channels][];
        for (int channel = 0; channel < channels; channel++) buffer[channel] = new float[capacity];
        writeIndex = 0;
        timeMs.Prepare(rate);
        feedback.Prepare(rate);
        timeMs.Reset();
        feedback.Reset();
    }

    protected override void ProcessWet(Span<float> block, int frames, int channels)
    {
        for (int frame = 0; frame < frames; frame++)
        {
            float samples = sampleRate * timeMs.Next() / 1000f;
            float gain = feedback.Next();
            float read = writeIndex - samples;
            if (read < 0) read += capacity;
            int earlier = (int)read;
            int later = earlier + 1 == capacity ? 0 : earlier + 1;
            float fraction = read - earlier;
            int offset = frame * channels;
            for (int channel = 0; channel < channels; channel++)
            {
                float[] ring = buffer[channel];
                float echo = ring[earlier] + fraction * (ring[later] - ring[earlier]);
                ring[writeIndex] = DspMath.FiniteSample(block[offset + channel] + echo * gain);
                block[offset + channel] = echo;
            }
            if (++writeIndex == capacity) writeIndex = 0;
        }
    }

    public override void SetParameter(string key, float value)
    {
        switch (key)
        {
            case "time_ms": DspMath.ValidateRange(key, value, 1, 2000); timeMs.Set(value); break;
            case "feedback": DspMath.ValidateRange(key, value, 0, 0.95f); feedback.Set(value); break;
            default: base.SetParameter(key, value); break;
        }
    }

    public override float GetParameter(string key) => key switch
    {
        "time_ms" => timeMs.Target,
        "feedback" => feedback.Target,
        _ => base.GetParameter(key)
    };
}
