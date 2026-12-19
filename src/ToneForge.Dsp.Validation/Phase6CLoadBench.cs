using System.Diagnostics;
using System.Text.Json;
using ToneForge.Dsp;

// Deterministic, endpoint-free DSP load generator. Timing samples contain Process() only;
// input preparation, control updates and output inspection happen outside each timed block.
internal static class Phase6CLoadBench
{
    private static readonly string[] OneEffect = ["parametric_eq"];
    private static readonly string[] ThreeEffects = ["noise_gate", "overdrive", "parametric_eq"];
    private static readonly string[] SixEffects = ["noise_gate", "compressor", "overdrive",
        "parametric_eq", "delay", "reverb"];

    internal static bool IsDeadlineMiss(double elapsedMilliseconds, double budgetMilliseconds) =>
        elapsedMilliseconds > budgetMilliseconds;

    public static void Run(string[] args)
    {
        string? destination = Option(args, "--out");
        if (string.IsNullOrWhiteSpace(destination))
            throw new ArgumentException("bench6c --out <new-report.json> [--long-seconds 120]");
        int longSeconds = int.TryParse(Option(args, "--long-seconds"), out int parsed)
            ? parsed : 120;
        if (longSeconds is < 30 or > 600)
            throw new ArgumentOutOfRangeException(nameof(longSeconds), "30..600 saniye gerekli.");

        Scenario[] scenarios =
        [
            new("one_eq_44100_441", 44100, 441, 20, OneEffect),
            new("three_44100_441", 44100, 441, 20, ThreeEffects),
            new("six_44100_441", 44100, 441, 20, SixEffects),
            new("six_bypassed_44100_441", 44100, 441, 20, SixEffects, Bypassed: true),
            new("six_block_updates_44100_441", 44100, 441, 20, SixEffects,
                BlockBoundaryUpdates: true),
            new("six_48000_128", 48000, 128, 20, SixEffects),
            new("six_96000_256", 96000, 256, 20, SixEffects),
            new("six_long_48000_128", 48000, 128, longSeconds, SixEffects),
            new("six_concurrent_updates_48000_128", 48000, 128, 20, SixEffects,
                ConcurrentUpdates: true)
        ];
        List<ScenarioResult> results = new(scenarios.Length);
        foreach (Scenario scenario in scenarios)
        {
            ScenarioResult result = Measure(scenario);
            results.Add(result);
            Console.WriteLine($"{scenario.Name}: p99={result.P99Milliseconds:F4} ms, " +
                $"max={result.MaxMilliseconds:F4} ms, misses={result.DeadlineMissCount}, " +
                $"allocation={result.AudioThreadAllocatedBytes} B");
        }
        var report = new
        {
            SchemaVersion = 1,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            Command = "dotnet run --project src/ToneForge.Dsp.Validation -c Release -- bench6c --out <new-report.json> --long-seconds 120",
            Runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            OS = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            ProcessorCount = Environment.ProcessorCount,
            ChannelCount = 2,
            WarmupBlocksPerScenario = 2048,
            Input = "Fixed 64-block pool, 220 Hz + 660 Hz stereo synthesis; precomputed and copied outside timed Process() span.",
            Timer = "Stopwatch.GetTimestamp around DspChain.Process only; linear-interpolated sorted percentiles.",
            CpuCaveat = "Process.TotalProcessorTime counts entire benchmark process, including concurrent writer, harness and GC, at host timer granularity. Not isolated audio-thread CPU.",
            TimingCaveat = "Offline Process timing and synthetic block deadlines do not prove WASAPI callback reliability, end-to-end latency, or device routing. Host load and scheduler may affect tails.",
            Scenarios = results
        };
        string path = Path.GetFullPath(destination);
        using (FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            JsonSerializer.Serialize(stream, report, new JsonSerializerOptions { WriteIndented = true });
        Console.WriteLine($"Report: {path}");
        if (results.Any(result => result.NonFiniteSamples != 0 || result.FullScaleSamples != 0))
            throw new InvalidOperationException("DSP çıktı kararlılığı başarısız; rapor kaydedildi.");
    }

    private static ScenarioResult Measure(Scenario scenario)
    {
        const int channels = 2;
        DspChain chain = new(scenario.SampleRate, channels, scenario.BlockFrames);
        foreach (string id in scenario.Effects)
        {
            IDspEffect effect = DspEffectFactory.Create(id);
            if (id == "parametric_eq")
            {
                effect.SetParameter("band2_gain_db", 3);
                effect.SetParameter("band3_gain_db", -2);
            }
            if (scenario.Bypassed) effect.Bypassed = true;
            chain.Add(effect);
        }
        float[][] sourcePool = MakeSourcePool(scenario.SampleRate, scenario.BlockFrames);
        float[] working = new float[scenario.BlockFrames * channels];
        for (int i = 0; i < 2048; i++)
        {
            sourcePool[i % sourcePool.Length].CopyTo(working, 0);
            chain.Process(working, scenario.BlockFrames);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        int blocks = checked(scenario.Seconds * scenario.SampleRate / scenario.BlockFrames);
        double[] durations = new double[blocks];
        double budgetMs = scenario.BlockFrames * 1000.0 / scenario.SampleRate;
        using CancellationTokenSource cancellation = new();
        using ManualResetEventSlim writerReady = new();
        Task<long>? writer = null;
        if (scenario.ConcurrentUpdates)
        {
            writer = Task.Run(() =>
            {
                long count = 0;
                writerReady.Set();
                while (!cancellation.IsCancellationRequested)
                {
                    PublishUpdate(chain, (count & 1) == 0);
                    count++;
                    if ((count & 255) == 0) Thread.Yield();
                }
                return count;
            });
            if (!writerReady.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Concurrent control writer did not start.");
        }

        int[] gcBefore = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
        TimeSpan pauseBefore = GC.GetTotalPauseDuration();
        using Process process = Process.GetCurrentProcess();
        TimeSpan cpuBefore = process.TotalProcessorTime;
        long bytesBefore = GC.GetAllocatedBytesForCurrentThread();

        int deadlineMisses = 0, longestMissRun = 0, currentMissRun = 0;
        long invalid = 0, fullScale = 0, controlUpdates = 0;
        double peak = 0;
        long harnessStart = Stopwatch.GetTimestamp();
        for (int block = 0; block < blocks; block++)
        {
            if (scenario.BlockBoundaryUpdates && (block % 64) == 0)
            {
                PublishUpdate(chain, ((block / 64) & 1) == 0);
                controlUpdates++;
            }
            sourcePool[block % sourcePool.Length].CopyTo(working, 0);
            long start = Stopwatch.GetTimestamp();
            chain.Process(working, scenario.BlockFrames);
            double elapsedMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            durations[block] = elapsedMs;
            if (IsDeadlineMiss(elapsedMs, budgetMs))
            {
                deadlineMisses++;
                longestMissRun = Math.Max(longestMissRun, ++currentMissRun);
            }
            else currentMissRun = 0;
            foreach (float sample in working)
            {
                if (!float.IsFinite(sample)) invalid++;
                else
                {
                    double abs = Math.Abs(sample);
                    if (abs >= 1) fullScale++;
                    peak = Math.Max(peak, abs);
                }
            }
        }
        long harnessEnd = Stopwatch.GetTimestamp();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - bytesBefore;
        TimeSpan cpu = process.TotalProcessorTime - cpuBefore;
        TimeSpan gcPause = GC.GetTotalPauseDuration() - pauseBefore;
        int[] gcCollections = [GC.CollectionCount(0) - gcBefore[0],
            GC.CollectionCount(1) - gcBefore[1], GC.CollectionCount(2) - gcBefore[2]];
        cancellation.Cancel();
        if (writer is not null) controlUpdates = writer.GetAwaiter().GetResult();
        Array.Sort(durations);
        double processTotal = durations.Sum();
        return new ScenarioResult(
            scenario.Name, scenario.Effects, scenario.SampleRate, scenario.BlockFrames,
            scenario.Seconds, blocks, scenario.Bypassed, scenario.BlockBoundaryUpdates,
            scenario.ConcurrentUpdates, budgetMs, durations[0], processTotal / blocks,
            Percentile(durations, 0.50), Percentile(durations, 0.95),
            Percentile(durations, 0.99), durations[^1], processTotal,
            (harnessEnd - harnessStart) * 1000.0 / Stopwatch.Frequency,
            cpu.TotalMilliseconds, bytes, gcCollections, gcPause.TotalMilliseconds,
            deadlineMisses, longestMissRun, controlUpdates, invalid, fullScale, peak,
            chain.GuardedSamples);
    }

    private static void PublishUpdate(DspChain chain, bool even)
    {
        // IReadOnlyList<T> foreach would box its enumerator on this control path.
        for (int index = 0; index < chain.Effects.Count; index++)
        {
            IDspEffect effect = chain.Effects[index];
            switch (effect.TypeId)
            {
                case "noise_gate": effect.SetParameter("threshold_db", even ? -50 : -45); break;
                case "compressor": effect.SetParameter("ratio", even ? 3 : 4); break;
                case "overdrive": effect.SetParameter("drive", even ? 0.2f : 0.4f); break;
                case "parametric_eq": effect.SetParameter("band2_gain_db", even ? 3 : -3); break;
                case "delay": effect.SetParameter("feedback", even ? 0.2f : 0.35f); break;
                case "reverb": effect.SetParameter("room_size", even ? 0.4f : 0.7f); break;
            }
        }
    }

    private static float[][] MakeSourcePool(int rate, int frames)
    {
        float[][] pool = new float[64][];
        for (int block = 0; block < pool.Length; block++)
        {
            float[] samples = new float[frames * 2];
            for (int frame = 0; frame < frames; frame++)
            {
                long frameNumber = (long)block * frames + frame;
                double angle = 2 * Math.PI * frameNumber / rate;
                samples[frame * 2] = (float)(0.075 * Math.Sin(220 * angle) +
                    0.025 * Math.Sin(660 * angle));
                samples[frame * 2 + 1] = (float)(0.065 * Math.Sin(220 * angle + 0.07) +
                    0.020 * Math.Sin(660 * angle + 0.13));
            }
            pool[block] = samples;
        }
        return pool;
    }

    private static double Percentile(double[] sorted, double fraction)
    {
        double index = fraction * (sorted.Length - 1);
        int lower = (int)index;
        int upper = Math.Min(lower + 1, sorted.Length - 1);
        return sorted[lower] + (sorted[upper] - sorted[lower]) * (index - lower);
    }

    private static string? Option(string[] args, string name)
    {
        for (int i = 1; i + 1 < args.Length; i++)
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return null;
    }

    private sealed record Scenario(string Name, int SampleRate, int BlockFrames,
        int Seconds, string[] Effects, bool Bypassed = false,
        bool BlockBoundaryUpdates = false, bool ConcurrentUpdates = false);

    private sealed record ScenarioResult(string Name, string[] Effects, int SampleRate,
        int BlockFrames, int SimulatedAudioSeconds, int BlockCount, bool Bypassed,
        bool BlockBoundaryUpdates, bool ConcurrentUpdates, double BlockBudgetMilliseconds,
        double MinMilliseconds, double MeanMilliseconds, double P50Milliseconds,
        double P95Milliseconds, double P99Milliseconds, double MaxMilliseconds,
        double TotalProcessMilliseconds, double HarnessWallMilliseconds,
        double ProcessCpuMilliseconds, long AudioThreadAllocatedBytes, int[] GcCollections,
        double ProcessGcPauseMilliseconds, int DeadlineMissCount,
        int MaxConsecutiveDeadlineMisses, long ControlUpdateCount,
        long NonFiniteSamples, long FullScaleSamples, double Peak,
        long GuardedSamples);
}
