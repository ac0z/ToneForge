using System.Text.Json;

namespace ToneForge.Dsp;

/// <summary>
/// Mutable graph construction is control-thread only. Publish a complete chain to an audio
/// thread and change only its atomic parameters while processing; swap graphs at block boundaries.
/// </summary>
public sealed class DspChain
{
    private readonly List<IDspEffect> effects = [];
    private readonly SmoothedParameter inputGainDb = new(0f, 10f);
    private readonly SmoothedParameter outputGainDb = new(0f, 10f);
    private int clipProtection = 1;
    private long guardedSamples;

    public DspChain(int sampleRate, int channels, int maxBlockFrames)
    {
        if (sampleRate is < 8000 or > 192000 || channels is < 1 or > 8 ||
            maxBlockFrames is < 1 or > 65536)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "Geçersiz DSP biçimi.");
        SampleRate = sampleRate;
        Channels = channels;
        MaxBlockFrames = maxBlockFrames;
        inputGainDb.Prepare(sampleRate);
        outputGainDb.Prepare(sampleRate);
    }

    public int SampleRate { get; }
    public int Channels { get; }
    public int MaxBlockFrames { get; }
    public IReadOnlyList<IDspEffect> Effects => effects;
    public long GuardedSamples => Interlocked.Read(ref guardedSamples);

    public float InputGainDb
    {
        get => inputGainDb.Target;
        set
        {
            DspMath.ValidateRange(nameof(InputGainDb), value, -48, 24);
            inputGainDb.Set(value);
        }
    }

    public float OutputGainDb
    {
        get => outputGainDb.Target;
        set
        {
            DspMath.ValidateRange(nameof(OutputGainDb), value, -48, 12);
            outputGainDb.Set(value);
        }
    }

    public bool ClipProtectionEnabled
    {
        get => Volatile.Read(ref clipProtection) != 0;
        set => Volatile.Write(ref clipProtection, value ? 1 : 0);
    }

    public void Add(IDspEffect effect)
    {
        ArgumentNullException.ThrowIfNull(effect);
        if (effects.Count >= 32) throw new InvalidOperationException("En çok 32 DSP düğümü desteklenir.");
        if (effects.Contains(effect)) throw new InvalidOperationException("Aynı düğüm iki kez eklenemez.");
        effect.Prepare(SampleRate, Channels, MaxBlockFrames);
        effects.Add(effect);
    }

    public void RemoveAt(int index) => effects.RemoveAt(index);

    public void Move(int from, int to)
    {
        if ((uint)from >= (uint)effects.Count || (uint)to >= (uint)effects.Count)
            throw new ArgumentOutOfRangeException(nameof(from));
        IDspEffect effect = effects[from];
        effects.RemoveAt(from);
        effects.Insert(to, effect);
    }

    public void Process(Span<float> interleaved, int frames)
    {
        if (frames < 0 || frames > MaxBlockFrames ||
            interleaved.Length < checked(frames * Channels))
            throw new ArgumentException("DSP bloğu hazırlanmış boyutu aşıyor.");
        if (frames == 0) return;
        Span<float> block = interleaved[..(frames * Channels)];
        for (int frame = 0; frame < frames; frame++)
        {
            float gain = DspMath.DbToLinear(inputGainDb.Next());
            int offset = frame * Channels;
            for (int channel = 0; channel < Channels; channel++)
                block[offset + channel] = DspMath.FiniteSample(block[offset + channel] * gain);
        }
        foreach (IDspEffect effect in effects)
            effect.Process(block, frames, Channels);
        bool guard = ClipProtectionEnabled;
        long protectedInBlock = 0;
        for (int frame = 0; frame < frames; frame++)
        {
            float gain = DspMath.DbToLinear(outputGainDb.Next());
            int offset = frame * Channels;
            for (int channel = 0; channel < Channels; channel++)
            {
                int index = offset + channel;
                float sample = DspMath.FiniteSample(block[index] * gain);
                if (guard && MathF.Abs(sample) > 0.9f)
                {
                    sample = DspMath.GuardedPeak(sample);
                    protectedInBlock++;
                }
                block[index] = sample;
            }
        }
        if (protectedInBlock != 0) Interlocked.Add(ref guardedSamples, protectedInBlock);
    }

    public DspChainState Snapshot() => new(SampleRate, Channels, MaxBlockFrames,
        InputGainDb, OutputGainDb, ClipProtectionEnabled,
        effects.Select(effect => new DspEffectState(effect.TypeId, effect.Bypassed,
            effect.Wet, DspEffectFactory.Describe(effect.TypeId)
                .Where(parameter => parameter.Key != "wet")
                .ToDictionary(parameter => parameter.Key, parameter =>
                    effect.GetParameter(parameter.Key), StringComparer.Ordinal))).ToList());

    public string ToJson() => JsonSerializer.Serialize(Snapshot(),
        new JsonSerializerOptions { WriteIndented = true });

    /// <summary>
    /// Control-thread format transition: build a new graph, then publish it at a block boundary.
    /// Delay/reverb histories intentionally reset; the old graph must stop before disposal.
    /// </summary>
    public DspChain RecreateForFormat(int sampleRate, int channels, int maxBlockFrames)
    {
        DspChain recreated = new(sampleRate, channels, maxBlockFrames)
        {
            InputGainDb = InputGainDb,
            OutputGainDb = OutputGainDb,
            ClipProtectionEnabled = ClipProtectionEnabled
        };
        foreach (IDspEffect source in effects)
        {
            IDspEffect target = DspEffectFactory.Create(source.TypeId);
            foreach (DspParameterDescriptor parameter in DspEffectFactory.Describe(source.TypeId))
                target.SetParameter(parameter.Key, source.GetParameter(parameter.Key));
            target.Bypassed = source.Bypassed;
            recreated.Add(target);
        }
        return recreated;
    }

    public static DspChain FromJson(string json)
    {
        ArgumentException.ThrowIfNullOrEmpty(json);
        if (json.Length > 65536) throw new InvalidDataException("DSP durum dosyası çok büyük.");
        DspChainState state = JsonSerializer.Deserialize<DspChainState>(json)
            ?? throw new InvalidDataException("DSP durumu boş.");
        if (state.Effects is null || state.Effects.Count > 32)
            throw new InvalidDataException("DSP düğüm sayısı geçersiz.");
        DspChain chain = new(state.SampleRate, state.Channels, state.MaxBlockFrames)
        {
            InputGainDb = state.InputGainDb,
            OutputGainDb = state.OutputGainDb,
            ClipProtectionEnabled = state.ClipProtectionEnabled
        };
        foreach (DspEffectState item in state.Effects)
        {
            IDspEffect effect = DspEffectFactory.Create(item.TypeId);
            if (item.Parameters is null) throw new InvalidDataException("Efekt parametreleri eksik.");
            foreach ((string key, float value) in item.Parameters)
                effect.SetParameter(key, value);
            effect.Wet = item.Wet;
            effect.Bypassed = item.Bypassed;
            chain.Add(effect);
        }
        return chain;
    }
}
