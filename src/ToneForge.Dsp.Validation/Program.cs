using ToneForge.Dsp;

if (args.Length > 0 && args[0] == "bench6c")
{
    Phase6CLoadBench.Run(args);
    return;
}

int checks = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAIL: " + name);
    checks++;
    Console.WriteLine("PASS: " + name);
}

void Throws<T>(Action action, string name) where T : Exception
{
    try { action(); }
    catch (T) { Check(true, name); return; }
    Check(false, name);
}

static float[] Sine(int frames, int rate, float hz, float amplitude, int channels = 1)
{
    float[] values = new float[frames * channels];
    for (int frame = 0; frame < frames; frame++)
        for (int channel = 0; channel < channels; channel++)
            values[frame * channels + channel] = amplitude *
                MathF.Sin(2 * MathF.PI * hz * frame / rate);
    return values;
}

static float Rms(ReadOnlySpan<float> values)
{
    double sum = 0;
    foreach (float value in values) sum += value * value;
    return (float)Math.Sqrt(sum / values.Length);
}

static void ProcessAll(DspChain chain, float[] values)
{
    for (int offset = 0; offset < values.Length / chain.Channels; offset += chain.MaxBlockFrames)
    {
        int frames = Math.Min(chain.MaxBlockFrames, values.Length / chain.Channels - offset);
        chain.Process(values.AsSpan(offset * chain.Channels, frames * chain.Channels), frames);
    }
}

const int rate = 48000;
foreach (string id in DspEffectFactory.SupportedTypeIds)
{
    IDspEffect effect = DspEffectFactory.Create(id);
    Check(effect.TypeId == id && DspEffectFactory.Describe(id).Count >= 3, "factory " + id);
    foreach (DspParameterDescriptor parameter in DspEffectFactory.Describe(id))
    {
        Check(MathF.Abs(effect.GetParameter(parameter.Key) - parameter.Default) < 1e-5f,
            "default " + id + "/" + parameter.Key);
        Throws<ArgumentOutOfRangeException>(() =>
            effect.SetParameter(parameter.Key, parameter.Maximum + 1),
            "upper bound " + id + "/" + parameter.Key);
    }
}

Throws<ArgumentException>(() => DspEffectFactory.Create("hardware_katana"),
    "hardware DSP identifier rejected");
Throws<ArgumentOutOfRangeException>(() => new DspChain(0, 2, 256), "invalid sample rate");
Throws<ArgumentOutOfRangeException>(() => new DspChain(rate, 0, 256), "invalid channels");
Throws<ArgumentOutOfRangeException>(() => new DspChain(rate, 2, 0), "invalid block size");

{
    DspChain chain = new(rate, 1, 256);
    IDspEffect overdrive = DspEffectFactory.Create("overdrive");
    overdrive.Bypassed = true;
    chain.Add(overdrive);
    float[] source = Sine(1024, rate, 440, 0.2f);
    float[] processed = (float[])source.Clone();
    ProcessAll(chain, processed);
    Check(source.SequenceEqual(processed), "effect bypass bit-identical below guard threshold");
    overdrive.Bypassed = false;
    overdrive.Wet = 0;
    chain = new(rate, 1, 256);
    chain.Add(overdrive);
    processed = (float[])source.Clone();
    ProcessAll(chain, processed);
    Check(source.SequenceEqual(processed), "effect zero-wet bit-identical");
    Throws<ArgumentException>(() => chain.Process(new float[1], 2), "short block rejected");
    Throws<ArgumentException>(() => chain.Process(new float[300], 300), "oversized block rejected");
}

{
    DspChain chain = new(rate, 1, 256);
    IDspEffect drive = DspEffectFactory.Create("overdrive");
    chain.Add(drive);
    float[] warm = Enumerable.Repeat(0.2f, rate / 10).ToArray();
    ProcessAll(chain, warm);
    drive.Bypassed = true;
    float[] transition = Enumerable.Repeat(0.2f, rate / 10).ToArray();
    ProcessAll(chain, transition);
    Check(MathF.Abs(transition[0] - 0.2f) > 0.01f &&
        MathF.Abs(transition[^1] - 0.2f) < 1e-5f,
        "runtime bypass crossfades to exact dry signal");
}

{
    IDspEffect delay = DspEffectFactory.Create("delay");
    delay.SetParameter("time_ms", 100);
    delay.SetParameter("feedback", 0);
    delay.Wet = 1;
    DspChain chain = new(rate, 1, 256);
    chain.Add(delay);
    float[] impulse = new float[rate / 2];
    impulse[0] = 0.5f;
    ProcessAll(chain, impulse);
    Check(MathF.Abs(impulse[4800] - 0.5f) < 0.0001f &&
        impulse.Take(4800).All(value => value == 0), "delay 100 ms exact impulse timing");
    Check(impulse.Skip(4801).All(value => value == 0), "zero feedback has one echo");
}

{
    IDspEffect gate = DspEffectFactory.Create("noise_gate");
    gate.SetParameter("threshold_db", -30);
    gate.SetParameter("attack_ms", 1);
    gate.SetParameter("release_ms", 20);
    DspChain chain = new(rate, 1, 256);
    chain.Add(gate);
    float[] low = Sine(rate, rate, 1000, 0.005f);
    ProcessAll(chain, low);
    Check(Rms(low.AsSpan(rate / 2)) < 0.0001f, "gate suppresses below-threshold sine");
    float[] high = Sine(rate, rate, 1000, 0.2f);
    ProcessAll(chain, high);
    Check(Rms(high.AsSpan(rate / 2)) > 0.1f, "gate opens for above-threshold sine");
}

{
    IDspEffect compressor = DspEffectFactory.Create("compressor");
    compressor.SetParameter("threshold_db", -30);
    compressor.SetParameter("ratio", 4);
    compressor.SetParameter("attack_ms", 1);
    DspChain chain = new(rate, 1, 256);
    chain.Add(compressor);
    float[] loud = Sine(rate, rate, 1000, 0.8f);
    ProcessAll(chain, loud);
    Check(Rms(loud.AsSpan(rate / 2)) < 0.3f, "compressor attenuates loud sine");
    Check(loud.All(float.IsFinite), "compressor output finite");
}

{
    IDspEffect overdrive = DspEffectFactory.Create("overdrive");
    overdrive.SetParameter("drive", 1);
    overdrive.SetParameter("level_db", -12);
    DspChain chain = new(rate, 1, 256);
    chain.Add(overdrive);
    float[] sine = Sine(rate / 2, rate, 1000, 0.5f);
    ProcessAll(chain, sine);
    Check(sine.All(float.IsFinite) && sine.Max(MathF.Abs) < 1,
        "overdrive bounded on sine");
    Check(MathF.Abs(sine[rate / 8 + 12] - 0.5f) > 0.05f,
        "overdrive changes a guitar-range sine");
}

{
    IDspEffect eq = DspEffectFactory.Create("parametric_eq");
    eq.SetParameter("band2_hz", 1000);
    eq.SetParameter("band2_gain_db", 12);
    eq.SetParameter("band2_q", 2);
    DspChain chain = new(rate, 1, 256);
    chain.Add(eq);
    float[] centered = Sine(rate / 2, rate, 1000, 0.05f);
    ProcessAll(chain, centered);
    float centerGain = Rms(centered.AsSpan(rate / 4)) / (0.05f / MathF.Sqrt(2));
    eq.Prepare(rate, 1, 256);
    float[] distant = Sine(rate / 2, rate, 6000, 0.05f);
    ProcessAll(chain, distant);
    float distantGain = Rms(distant.AsSpan(rate / 4)) / (0.05f / MathF.Sqrt(2));
    Check(centerGain > 3 && distantGain < 1.3f,
        "EQ peaking band targets 1 kHz more than 6 kHz");
}

{
    IDspEffect reverb = DspEffectFactory.Create("reverb");
    reverb.Wet = 1;
    DspChain chain = new(rate, 1, 256);
    chain.Add(reverb);
    float[] impulse = new float[rate * 2];
    impulse[0] = 0.5f;
    ProcessAll(chain, impulse);
    Check(impulse.Skip(rate / 20).Take(rate / 2).Any(value => MathF.Abs(value) > 1e-5f),
        "reverb generates a tail after impulse");
    Check(impulse.All(float.IsFinite) && impulse.Max(MathF.Abs) < 1,
        "reverb tail stable and bounded for two seconds");
}

{
    DspChain chain = new(rate, 1, 256);
    chain.OutputGainDb = 0;
    float[] before = Enumerable.Repeat(0.05f, 256).ToArray();
    chain.Process(before, 256);
    chain.OutputGainDb = 12;
    float[] after = Enumerable.Repeat(0.05f, 4096).ToArray();
    ProcessAll(chain, after);
    Check(after[0] < 0.051f && after[^1] > 0.19f && after[100] > after[0],
        "output gain hot-update ramps without an instant step");
}

{
    DspChain chain = new(rate, 2, 256);
    chain.Add(DspEffectFactory.Create("delay"));
    float[] stereo = new float[rate * 2];
    stereo[0] = 0.5f;
    ProcessAll(chain, stereo);
    Check(stereo.Where((_, index) => index % 2 == 1).All(value => value == 0),
        "stereo delay does not leak left into right");
    Check(stereo.Where((_, index) => index % 2 == 0).Any(value => value > 0),
        "stereo left impulse retained");
}

{
    DspChain chain = new(rate, 2, 256);
    IDspEffect gate = DspEffectFactory.Create("noise_gate");
    gate.SetParameter("threshold_db", -42);
    gate.Bypassed = true;
    chain.Add(gate);
    IDspEffect delay = DspEffectFactory.Create("delay");
    delay.SetParameter("time_ms", 275);
    chain.Add(delay);
    chain.Move(1, 0);
    string json = chain.ToJson();
    DspChain restored = DspChain.FromJson(json);
    Check(restored.Effects.Select(effect => effect.TypeId).SequenceEqual(["delay", "noise_gate"]) &&
        restored.Effects[0].GetParameter("time_ms") == 275 &&
        restored.Effects[1].Bypassed && restored.Effects[1].GetParameter("threshold_db") == -42,
        "chain order, bypass, and parameter state serialize");
    chain.RemoveAt(0);
    Check(chain.Effects.Count == 1 && restored.Effects.Count == 2,
        "chain state is a separate object");
    DspChain converted = restored.RecreateForFormat(44100, 1, 128);
    Check(converted.SampleRate == 44100 && converted.Channels == 1 &&
        converted.MaxBlockFrames == 128 &&
        converted.Effects[0].GetParameter("time_ms") == 275,
        "sample-rate transition rebuilds graph and preserves control values");
    Throws<InvalidDataException>(() => DspChain.FromJson("{}"), "malformed state rejected");
    Throws<ArgumentException>(() => restored.Effects[0].SetParameter("time_ms", float.NaN),
        "non-finite parameter rejected");
}

foreach (int sampleRate in new[] { 44100, 48000, 96000 })
{
    DspChain chain = new(sampleRate, 2, 512);
    foreach (string id in DspEffectFactory.SupportedTypeIds)
        chain.Add(DspEffectFactory.Create(id));
    float[] signal = Sine(4096, sampleRate, 440, 0.05f, 2);
    ProcessAll(chain, signal);
    Check(signal.All(float.IsFinite) && signal.Any(value => value != 0),
        $"six-effect stereo chain at {sampleRate} Hz");
    bool stable = true;
    for (int i = 0; i < 100; i++)
    {
        float[] silence = new float[512 * 2];
        chain.Process(silence, 512);
        stable &= silence.All(value => float.IsFinite(value) &&
            (value == 0 || MathF.Abs(value) >= 1e-20f));
    }
    Check(stable, $"repeated finite denormal-free blocks at {sampleRate} Hz");
}

{
    DspChain chain = new(rate, 1, 256);
    chain.ClipProtectionEnabled = true;
    float[] clipped = Enumerable.Repeat(2f, 256).ToArray();
    chain.Process(clipped, 256);
    Check(clipped.All(value => value < 1 && value > 0.9f) && chain.GuardedSamples == 256,
        "guard prevents out-of-range output and counts protected samples");
    float[] invalid = [float.NaN, float.PositiveInfinity, float.NegativeInfinity];
    chain.Process(invalid, 3);
    Check(invalid.All(value => value == 0), "non-finite input muted");
}

{
    DspChain chain = new(rate, 2, 256);
    foreach (string id in DspEffectFactory.SupportedTypeIds)
        chain.Add(DspEffectFactory.Create(id));
    float[] noise = new float[256 * 2];
    Random random = new(183);
    for (int i = 0; i < noise.Length; i++) noise[i] = (float)(random.NextDouble() - 0.5) * 0.2f;
    for (int i = 0; i < 10; i++) chain.Process(noise, 256); // JIT and lazy runtime warm-up.
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 100; i++) chain.Process(noise, 256);
    long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
    Check(allocated == 0, "prepared six-effect callback path allocates zero managed bytes");
    Check(noise.All(float.IsFinite) && noise.Max(MathF.Abs) < 1,
        "white-noise repeated processing stays finite and guarded");
}

{
    DspChain chain = new(rate, 1, 256);
    IDspEffect effect = DspEffectFactory.Create("overdrive");
    chain.Add(effect);
    Task writer = Task.Run(() =>
    {
        for (int i = 0; i < 10000; i++) effect.SetParameter("drive", (i % 101) / 100f);
    });
    bool finite = true;
    float[] step = Enumerable.Repeat(0.1f, 256).ToArray();
    for (int i = 0; i < 1000; i++)
    {
        chain.Process(step, 256);
        finite &= step.All(float.IsFinite);
    }
    writer.GetAwaiter().GetResult();
    Check(finite, "concurrent atomic parameter publishing remains finite");
}

{
    DspChain chain = new(48000, 2, 128);
    foreach (string id in DspEffectFactory.SupportedTypeIds)
        chain.Add(DspEffectFactory.Create(id));
    IDspEffect eq = chain.Effects.First(effect => effect.TypeId == "parametric_eq");
    IDspEffect delay = chain.Effects.First(effect => effect.TypeId == "delay");
    IDspEffect reverb = chain.Effects.First(effect => effect.TypeId == "reverb");
    float[] signal = Sine(128, 48000, 220, 0.07f, 2);
    // Graph edits remain control-thread only; only published scalar targets change here.
    Task updater = Task.Run(() =>
    {
        for (int i = 0; i < 20000; i++)
        {
            eq.SetParameter("band2_gain_db", (i & 1) == 0 ? -3 : 3);
            delay.SetParameter("feedback", (i & 1) == 0 ? 0.2f : 0.4f);
            reverb.SetParameter("room_size", (i & 1) == 0 ? 0.4f : 0.7f);
            reverb.Bypassed = (i & 31) == 0;
        }
    });
    bool valid = true;
    for (int i = 0; i < 3000; i++)
    {
        chain.Process(signal, 128);
        valid &= signal.All(v => float.IsFinite(v) && MathF.Abs(v) < 1f);
    }
    updater.GetAwaiter().GetResult();
    Check(valid, "six-effect concurrent parameter and bypass updates remain finite and guarded");
}

Check(!Phase6CLoadBench.IsDeadlineMiss(2.5, 2.5) &&
    Phase6CLoadBench.IsDeadlineMiss(2.5001, 2.5),
    "deadline miss uses strict block budget boundary");

{
    IDspEffect eq = DspEffectFactory.Create("parametric_eq");
    eq.SetParameter("band2_gain_db", 1); // Warm method dispatch before measuring.
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 1000; i++)
        eq.SetParameter("band2_gain_db", (i & 1) == 0 ? -3 : 3);
    long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
    Check(bytes == 0, "EQ hot parameter decoding allocates zero managed bytes");
}

Console.WriteLine($"DSP doğrulama: {checks} test geçti.");
