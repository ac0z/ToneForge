namespace ToneForge.Dsp;

internal static class DspMath
{
    public static float DbToLinear(float db) => MathF.Pow(10f, db / 20f);
    public static float LinearToDb(float linear) => 20f * MathF.Log10(MathF.Max(linear, 1e-12f));
    public static float SmoothingCoefficient(float milliseconds, int sampleRate) =>
        MathF.Exp(-1000f / MathF.Max(milliseconds * sampleRate, 1f));

    public static float FiniteSample(float sample) =>
        !float.IsFinite(sample) || MathF.Abs(sample) < 1e-20f ? 0f : sample;

    public static float GuardedPeak(float sample)
    {
        if (!float.IsFinite(sample)) return 0;
        float magnitude = MathF.Abs(sample);
        if (magnitude <= 0.9f) return sample;
        // Smooth knee stays below full scale even for large input spikes.
        float limited = 0.9f + 0.09f * MathF.Tanh((magnitude - 0.9f) / 0.09f);
        return MathF.CopySign(limited, sample);
    }

    public static void ValidateRange(string key, float value, float min, float max)
    {
        if (!float.IsFinite(value) || value < min || value > max)
            throw new ArgumentOutOfRangeException(nameof(value),
                $"{key}: {min}..{max} aralığında sonlu değer gerekli.");
    }
}

/// <summary>Only the audio thread mutates Current; the UI publishes Target atomically.</summary>
internal sealed class SmoothedParameter(float initial, float smoothingMs = 10f)
{
    private float target = initial;
    private float current = initial;
    private float coefficient;

    public float Target => Volatile.Read(ref target);
    public float Current => current;
    public void Set(float value) => Volatile.Write(ref target, value);
    public void Prepare(int rate) => coefficient = DspMath.SmoothingCoefficient(smoothingMs, rate);
    public void Reset() => current = Target;

    public float Next()
    {
        float desired = Target;
        current = DspMath.FiniteSample(desired + coefficient * (current - desired));
        if (MathF.Abs(current - desired) < 1e-6f) current = desired;
        return current;
    }
}
