namespace ToneForge.Dsp;

public abstract class DspEffectBase : IDspEffect
{
    private int bypassed;
    private readonly SmoothedParameter wet = new(1f, 5f);
    private readonly SmoothedParameter bypassMix = new(1f, 5f);
    private float[] scratch = [];
    private int preparedChannels;
    private int maxBlockFrames;

    public abstract string TypeId { get; }
    public bool Bypassed
    {
        get => Volatile.Read(ref bypassed) != 0;
        set
        {
            Volatile.Write(ref bypassed, value ? 1 : 0);
            bypassMix.Set(value ? 0 : 1);
        }
    }

    public float Wet
    {
        get => wet.Target;
        set
        {
            DspMath.ValidateRange(nameof(Wet), value, 0, 1);
            wet.Set(value);
        }
    }

    public void Prepare(int sampleRate, int channels, int maxBlockFrames)
    {
        if (sampleRate is < 8000 or > 192000 || channels is < 1 or > 8 ||
            maxBlockFrames is < 1 or > 65536)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "Geçersiz DSP biçimi.");
        this.maxBlockFrames = maxBlockFrames;
        preparedChannels = channels;
        scratch = new float[checked(channels * maxBlockFrames)];
        wet.Prepare(sampleRate);
        wet.Reset();
        bypassMix.Prepare(sampleRate);
        bypassMix.Reset();
        OnPrepare(sampleRate, channels, maxBlockFrames);
    }

    public void Process(Span<float> interleaved, int frames, int channels)
    {
        if (channels != preparedChannels || frames < 0 || frames > maxBlockFrames ||
            interleaved.Length < checked(frames * channels) || scratch.Length == 0)
            throw new ArgumentException("DSP bloğu hazırlanmış biçim veya boyutla uyuşmuyor.");
        if (frames == 0 || (Bypassed && bypassMix.Current == 0)) return;
        Span<float> block = interleaved[..(frames * channels)];
        block.CopyTo(scratch);
        ProcessWet(block, frames, channels);
        for (int frame = 0; frame < frames; frame++)
        {
            float amount = wet.Next() * bypassMix.Next();
            int offset = frame * channels;
            for (int channel = 0; channel < channels; channel++)
            {
                int index = offset + channel;
                block[index] = DspMath.FiniteSample(
                    scratch[index] + amount * (block[index] - scratch[index]));
            }
        }
    }

    public virtual void SetParameter(string key, float value)
    {
        if (key == "wet") { Wet = value; return; }
        throw new ArgumentException("Bilinmeyen DSP parametresi: " + key, nameof(key));
    }

    public virtual float GetParameter(string key) => key == "wet"
        ? Wet : throw new ArgumentException("Bilinmeyen DSP parametresi: " + key, nameof(key));

    protected abstract void OnPrepare(int sampleRate, int channels, int maxBlockFrames);
    protected abstract void ProcessWet(Span<float> block, int frames, int channels);
}
