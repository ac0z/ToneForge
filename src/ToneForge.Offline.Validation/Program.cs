using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using ToneForge.Audio;
using ToneForge.Dsp;
using ToneForge.Offline;

if (args.Length == 0 || args[0] == "test")
{
    RunTests();
    return;
}
if (args[0] == "render-demo")
{
    string input = Option("--in") ?? throw new ArgumentException("--in required");
    string output = Option("--out") ?? throw new ArgumentException("--out required");
    string reportPath = Option("--report") ?? throw new ArgumentException("--report required");
    if (File.Exists(reportPath)) throw new IOException("Report already exists.");
    FloatWaveData wav = FloatWaveReader.Read(input);
    var chain = CreateDemoChain(wav.SampleRate, wav.Channels, 441);
    OfflineRenderReport report = OfflineDspRenderer.Render(input, output, chain,
        tailSeconds: 1.5);
    string json = JsonSerializer.Serialize(new
    {
        SchemaVersion = 1,
        CreatedAtUtc = DateTimeOffset.UtcNow,
        Chain = chain.ToJson(),
        Report = report,
        MeasurementLimits = new[]
        {
            "Frequency values are changes in averaged spectral bands on aligned portions, not a transfer function.",
            "Process CPU time covers the process during the DSP loop; it is not callback-thread utilization.",
            "Real guitar THD is not derived from an uncontrolled polyphonic performance.",
            "No audio endpoint or MIDI device is opened and no playback occurs."
        },
        InputSha256 = Hash(input),
        OutputSha256 = Hash(output)
    }, new JsonSerializerOptions { WriteIndented = true });
    File.WriteAllText(reportPath, json);
    Console.WriteLine(json);
    return;
}
if (args[0] == "bench")
{
    RunBenchmark();
    return;
}
throw new ArgumentException("Usage: test | render-demo --in input.wav --out new.wav --report new.json | bench");

string? Option(string name)
{
    for (int i = 1; i < args.Length - 1; i++)
        if (string.Equals(name, args[i], StringComparison.OrdinalIgnoreCase)) return args[i + 1];
    return null;
}

static DspChain CreateDemoChain(int sampleRate, int channels, int blockFrames)
{
    var chain = new DspChain(sampleRate, channels, blockFrames);
    chain.Add(DspEffectFactory.Create("noise_gate"));
    chain.Add(DspEffectFactory.Create("overdrive"));
    var eq = DspEffectFactory.Create("parametric_eq");
    eq.SetParameter("band2_gain_db", 2);
    eq.SetParameter("band3_gain_db", -2);
    chain.Add(eq);
    chain.Add(DspEffectFactory.Create("delay"));
    return chain;
}

static string Hash(string path)
{
    using var stream = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(stream));
}

static void RunTests()
{
    int passed = 0;
    string dir = Path.Combine(Path.GetTempPath(), "toneforge-offline-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        string input = Path.Combine(dir, "input.wav");
        string bypass = Path.Combine(dir, "bypass.wav");
        string effected = Path.Combine(dir, "effected.wav");
        const int sampleRate = 44100;
        var samples = new float[sampleRate * 2];
        for (int frame = 0; frame < sampleRate; frame++)
        {
            float value = (float)(0.08 * Math.Sin(2 * Math.PI * 220 * frame / sampleRate));
            samples[2 * frame] = value;
            samples[2 * frame + 1] = -value;
        }
        using (var writer = new FloatWaveWriter(input, sampleRate, 2)) writer.Write(samples);
        string originalHash = Hash(input);
        var empty = new DspChain(sampleRate, 2, 441);
        var report = OfflineDspRenderer.Render(input, bypass, empty);
        var read = FloatWaveReader.Read(bypass);
        Check(report.InputFrames == sampleRate && report.OutputFrames == sampleRate, "frame count");
        Check(read.InterleavedSamples.AsSpan().SequenceEqual(samples), "empty chain bit identity");
        Check(Hash(input) == originalHash, "source preserved");
        Check(report.OutputOutOfRangeSamples == 0, "no out-of-range samples");
        Check(report.AlignedSpectralChange.Count == 4, "spectral bands");
        Expect<IOException>(() => OfflineDspRenderer.Render(input, bypass, empty), "existing output rejected");
        string collision = Path.Combine(dir, "collision.wav");
        byte[] sentinel = [0x54, 0x4F, 0x4E, 0x45, 0x46, 0x4F, 0x52, 0x47, 0x45];
        File.WriteAllBytes(collision, sentinel);
        Expect<IOException>(() => OfflineDspRenderer.Render(input, collision, empty),
            "output collision rejects render");
        Check(File.ReadAllBytes(collision).AsSpan().SequenceEqual(sentinel),
            "output collision preserves sentinel");
        Expect<DirectoryNotFoundException>(() => OfflineDspRenderer.Render(input,
            Path.Combine(dir, "absent", "writer-failure.wav"), empty),
            "writer path failure rejects render");
        Check(!Directory.EnumerateFiles(dir, "*.partial-*").Any(),
            "output collision and writer failure leave no staging WAV");
        Expect<ArgumentException>(() => OfflineDspRenderer.Render(input, input, empty), "same source/output rejected");
        Expect<ArgumentException>(() => OfflineDspRenderer.Render(input, effected,
            new DspChain(48000, 2, 441)), "format mismatch rejected");
        var demo = CreateDemoChain(sampleRate, 2, 441);
        var effectReport = OfflineDspRenderer.Render(input, effected, demo, tailSeconds: 0.2);
        Check(effectReport.OutputFrames == sampleRate + sampleRate / 5, "tail frames");
        Check(File.Exists(effected) && new FileInfo(effected).Length > new FileInfo(input).Length,
            "effect WAV written");
        Check(effectReport.OutputOutOfRangeSamples == 0, "effect output bounded");
        Expect<ArgumentOutOfRangeException>(() => OfflineDspRenderer.Render(input,
            Path.Combine(dir, "too-long.wav"), demo, tailSeconds: 6), "tail bound");
        Console.WriteLine($"Offline integration tests passed: {passed}");
    }
    finally
    {
        string resolved = Path.GetFullPath(dir);
        string temporaryRoot = Path.GetFullPath(Path.GetTempPath())
            .TrimEnd(Path.DirectorySeparatorChar);
        if (!string.Equals(Path.GetDirectoryName(resolved), temporaryRoot,
                StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(resolved).StartsWith("toneforge-offline-", StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected temporary test directory; cleanup refused.");
        Directory.Delete(resolved, recursive: true);
    }
    return;

    void Check(bool condition, string title)
    {
        if (!condition) throw new Exception("Test failed: " + title);
        passed++;
    }
    void Expect<T>(Action action, string title) where T : Exception
    {
        try { action(); }
        catch (T) { passed++; return; }
        throw new Exception("Expected " + typeof(T).Name + ": " + title);
    }
}

static void RunBenchmark()
{
    const int rate = 44100, channels = 2, block = 441, seconds = 10;
    var data = new float[rate * channels * seconds];
    for (int frame = 0; frame < rate * seconds; frame++)
    {
        float x = (float)(0.06 * Math.Sin(2 * Math.PI * 220 * frame / rate));
        data[frame * channels] = x;
        data[frame * channels + 1] = x;
    }
    var chain = CreateDemoChain(rate, channels, block);
    // JIT and initialization are excluded from the timed processing pass.
    var warm = new float[block * channels];
    chain.Process(warm, block);
    TimeSpan cpuStart = Process.GetCurrentProcess().TotalProcessorTime;
    var sw = Stopwatch.StartNew();
    for (int frame = 0; frame < rate * seconds; frame += block)
        chain.Process(data.AsSpan(frame * channels, block * channels), block);
    sw.Stop();
    TimeSpan cpu = Process.GetCurrentProcess().TotalProcessorTime - cpuStart;
    double peak = data.Max(v => Math.Abs(v));
    double rms = Math.Sqrt(data.Average(v => (double)v * v));
    const int probeHz = 220;
    var sine = new float[rate];
    for (int frame = 0; frame < sine.Length; frame++)
        sine[frame] = (float)(0.1 * Math.Sin(2 * Math.PI * probeHz * frame / rate));
    var driven = (float[])sine.Clone();
    var overdrive = new DspChain(rate, 1, block);
    overdrive.Add(DspEffectFactory.Create("overdrive"));
    for (int frame = 0; frame < driven.Length; frame += block)
        overdrive.Process(driven.AsSpan(frame, block), block);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        SchemaVersion = 1,
        Method = "Offline 10 s stereo 44.1 kHz, 441-frame blocks, four software effects, no audio endpoint",
        DurationSeconds = seconds,
        Frames = rate * seconds,
        ProcessingMilliseconds = sw.Elapsed.TotalMilliseconds,
        ProcessCpuMilliseconds = cpu.TotalMilliseconds,
        WallBudgetPercent = sw.Elapsed.TotalMilliseconds / (seconds * 1000.0) * 100,
        ProcessCpuBudgetPercent = cpu.TotalMilliseconds / (seconds * 1000.0) * 100,
        Peak = peak,
        Rms = rms,
        Synthetic220HzInputThdPercent = MeasureThd(sine, rate, probeHz) * 100,
        Synthetic220HzOverdriveThdPercent = MeasureThd(driven, rate, probeHz) * 100,
        Caveat = "Offline throughput does not prove realtime callback reliability or round-trip latency."
    }, new JsonSerializerOptions { WriteIndented = true }));
}

static double MeasureThd(ReadOnlySpan<float> samples, int sampleRate, int fundamentalHz)
{
    // Ignore 100 ms startup smoothing. 0.9 s at 220 Hz contains an integer
    // 198 cycles, making a simple synchronous harmonic probe reproducible.
    int start = sampleRate / 10;
    int count = samples.Length - start;
    double fundamental = 0, harmonicPower = 0;
    for (int harmonic = 1; harmonic <= 10; harmonic++)
    {
        double cosine = 0, sine = 0;
        double frequency = fundamentalHz * harmonic;
        for (int i = 0; i < count; i++)
        {
            double angle = 2 * Math.PI * frequency * i / sampleRate;
            double value = samples[start + i];
            cosine += value * Math.Cos(angle);
            sine += value * Math.Sin(angle);
        }
        double amplitude = 2 * Math.Sqrt(cosine * cosine + sine * sine) / count;
        if (harmonic == 1) fundamental = amplitude;
        else harmonicPower += amplitude * amplitude;
    }
    return fundamental <= 0 ? double.NaN : Math.Sqrt(harmonicPower) / fundamental;
}
