using System.Diagnostics;
using ToneForge.Audio;
using System.Security.Cryptography;
using ToneForge.Dsp;

internal static class VirtualRealtimeAudioEngineValidation
{
    internal static void Run(Action<bool, string> check)
    {
        var processor = new AddProcessor(0.25f);
        var engine = NewEngine(processor);
        var nearBudget = new VirtualRealtimeAudioEngine(192000, 8, 8192, 30, processor);
        check(nearBudget.QueueBlocks == 30 &&
            VirtualRealtimeAudioEngine.MaximumPreallocatedAudioBytes == 16L * 1024 * 1024,
            "aggregate audio memory budget accepts its documented near-boundary queue");
        try
        {
            _ = new VirtualRealtimeAudioEngine(192000, 8, 8192, 31, processor);
            throw new Exception("Oversized audio queue accepted");
        }
        catch (ArgumentOutOfRangeException)
        {
            check(true, "queue memory remains bounded before allocating audio blocks");
        }
        float[] input = [0.1f, -0.1f, 0.2f, -0.2f, 0.3f, -0.3f, 0.4f, -0.4f];
        float[] output = new float[input.Length];
        check(engine.State == VirtualAudioEngineState.Disabled &&
            !engine.SubmitCapture(input, 0) && !engine.RenderVirtual(output, 0) &&
            output.All(x => x == 0), "virtual engine starts disabled with zero output");
        var reserved = NewEngine(new AddProcessor(0));
        using var reservationGo = new ManualResetEventSlim(false);
        Task<bool> reservationA = Task.Run(() => { reservationGo.Wait(); return reserved.TryReserveCaptureBridge(); });
        Task<bool> reservationB = Task.Run(() => { reservationGo.Wait(); return reserved.TryReserveCaptureBridge(); });
        reservationGo.Set();
        Task.WaitAll(reservationA, reservationB);
        check(reservationA.Result != reservationB.Result && reserved.State == VirtualAudioEngineState.Preparing,
            "two concurrent capture bridge reservations elect exactly one COM owner");
        try { reserved.StartVirtualSession(); throw new Exception("Public start bypassed bridge reservation"); }
        catch (InvalidOperationException) { check(true, "public virtual start cannot steal reserved bridge session"); }
        try { reserved.ResetForNewVirtualSession(new AddProcessor(0)); throw new Exception("Preparing session reset"); }
        catch (InvalidOperationException) { check(true, "preparing bridge cannot be reset while setup is live"); }
        reserved.AbandonCaptureBridgeReservation();
        check(reserved.State == VirtualAudioEngineState.SafeMuted &&
            !reserved.TryReserveCaptureBridge(), "failed setup latches mute and rejects automatic retry");
        reserved.ResetForNewVirtualSession(new AddProcessor(0));
        check(reserved.TryReserveCaptureBridge(), "explicit reset permits a new single bridge reservation");
        reserved.StartReservedVirtualSession();
        check(reserved.State == VirtualAudioEngineState.VirtualActive &&
            reserved.SubmitCapture(input, 0) && reserved.ProcessNext(0) &&
            reserved.RenderVirtual(output, 1), "only reserved bridge start activates the virtual stream");
        reserved.EmergencyMute();
        engine.StartVirtualSession();
        check(engine.SubmitCapture(input, 0) && engine.ProcessNext(1) &&
            engine.RenderVirtual(output, 2) &&
            output.Zip(input).All(pair => Math.Abs(pair.First - pair.Second - 0.25f) < 0.00001f),
            "float32 capture to DSP to virtual sink preserves block order");
        var stats = engine.Snapshot();
        check(stats.SubmittedBlocks == 1 && stats.ProcessedBlocks == 1 && stats.RenderedBlocks == 1 &&
            stats.CaptureQueueBlocks == 0 && stats.OutputQueueBlocks == 0 &&
            stats.DspMilliseconds.Count == 1 && stats.CaptureQueueDelayMilliseconds.Count == 1 &&
            stats.OutputQueueDelayMilliseconds.Count == 1 &&
            stats.ApiReportedLatencyMilliseconds is null && stats.PhysicalRoundTripLatencyMilliseconds is null,
            "queue occupancy and DSP timing are measured without claiming physical latency");
        var earlyProcess = NewEngine(new AddProcessor(0));
        earlyProcess.StartVirtualSession();
        earlyProcess.SubmitCapture(input, 10);
        check(!earlyProcess.ProcessNext(9) && earlyProcess.State == VirtualAudioEngineState.Faulted,
            "impossible capture/DSP clock order fails closed");
        var earlyRender = NewEngine(new AddProcessor(0));
        earlyRender.StartVirtualSession();
        earlyRender.SubmitCapture(input, 10);
        earlyRender.ProcessNext(11);
        check(!earlyRender.RenderVirtual(output, 10) && earlyRender.State == VirtualAudioEngineState.Faulted &&
            output.All(x => x == 0), "impossible DSP/render clock order fails closed and zeros output");
        engine.SetBypass(true);
        for (int i = 0; i < 100; i++)
        {
            checkBlock(engine, input, output, i + 1);
        }
        check(output.Zip(input).All(pair => Math.Abs(pair.First - pair.Second) < 0.00001f),
            "bypass slews to dry input");
        engine.SetBypass(false);
        engine.SetWet(0.5f);
        engine.SetOutputGain(0.5f);
        for (int i = 0; i < 100; i++) checkBlock(engine, input, output, i + 101);
        check(output.Zip(input).All(pair => Math.Abs(pair.First - (pair.Second + 0.125f) * 0.5f) < 0.00001f),
            "wet/dry and output gain targets converge without abrupt block switch");
        var smoothing = NewEngine(new AddProcessor(0));
        float[] levelBlock = Enumerable.Repeat(0.5f, input.Length).ToArray();
        smoothing.StartVirtualSession();
        smoothing.SetOutputGain(0);
        checkBlock(smoothing, levelBlock, output, 0);
        check(output[0] is > 0 and < 0.5f && output[^1] < output[0],
            "gain change ramps sample by sample instead of jumping at a block boundary");
        for (int i = 1; i < 100; i++) checkBlock(smoothing, levelBlock, output, i);
        check(output.All(x => x == 0), "gain smoothing reaches complete virtual silence");
        foreach (float invalid in new[] { -0.1f, 1.1f, float.NaN, float.PositiveInfinity })
        {
            try { engine.SetWet(invalid); throw new Exception("Invalid wet accepted"); }
            catch (ArgumentOutOfRangeException) { /* expected */ }
            try { engine.SetOutputGain(invalid); throw new Exception("Invalid gain accepted"); }
            catch (ArgumentOutOfRangeException) { /* expected */ }
        }
        check(true, "wet and output gain reject out-of-range and non-finite values");
        try { engine.SubmitCapture(input[..^1], 0); throw new Exception("Wrong block accepted"); }
        catch (ArgumentException) { check(true, "capture rejects mismatched block format"); }

        var limiter = NewEngine(new AddProcessor(2f));
        limiter.StartVirtualSession();
        limiter.SubmitCapture(input, 0);
        limiter.ProcessNext(0);
        limiter.RenderVirtual(output, 1);
        check(output.All(x => Math.Abs(x) <= 0.9f) && limiter.Snapshot().GuardedSamples == input.Length,
            "hard peak protection caps every virtual output sample");

        var captureFull = NewEngine(new AddProcessor(0));
        captureFull.StartVirtualSession();
        check(captureFull.SubmitCapture(input, 0) && captureFull.SubmitCapture(input, 4) &&
            !captureFull.SubmitCapture(input, 8) && captureFull.State == VirtualAudioEngineState.SafeMuted &&
            captureFull.Snapshot().CaptureQueueOverruns == 1 &&
            !captureFull.RenderVirtual(output, 12) && output.All(x => x == 0),
            "bounded capture queue fails closed on overflow");
        // Capture queue has capacity two; process between submissions to isolate output saturation.
        var outputFullIsolated = NewEngine(new AddProcessor(0));
        outputFullIsolated.StartVirtualSession();
        bool first = outputFullIsolated.SubmitCapture(input, 0) && outputFullIsolated.ProcessNext(0);
        bool second = outputFullIsolated.SubmitCapture(input, 4) && outputFullIsolated.ProcessNext(4);
        bool third = outputFullIsolated.SubmitCapture(input, 8) && !outputFullIsolated.ProcessNext(8);
        check(first && second && third && outputFullIsolated.State == VirtualAudioEngineState.SafeMuted &&
            outputFullIsolated.Snapshot().OutputQueueOverruns == 1 &&
            !outputFullIsolated.RenderVirtual(output, 12) && output.All(x => x == 0),
            "bounded processed queue fails closed instead of accumulating delay");
        var underflow = NewEngine(new AddProcessor(0));
        underflow.StartVirtualSession();
        check(!underflow.RenderVirtual(output, 0) && !underflow.RenderVirtual(output, 4) &&
            !underflow.RenderVirtual(output, 8) && underflow.State == VirtualAudioEngineState.SafeMuted &&
            underflow.Snapshot().OutputUnderruns == 3 && output.All(x => x == 0),
            "three consecutive virtual sink underruns latch safe mute");

        var panic = NewEngine(new AddProcessor(0));
        panic.StartVirtualSession();
        panic.SubmitCapture(input, 0);
        panic.ProcessNext(0);
        panic.EmergencyMute();
        check(!panic.RenderVirtual(output, 1) && output.All(x => x == 0) &&
            panic.State == VirtualAudioEngineState.SafeMuted,
            "emergency mute immediately zeros queued virtual output");
        try { panic.StartVirtualSession(); throw new Exception("Muted session restarted"); }
        catch (InvalidOperationException) { check(true, "safe-muted session cannot auto-restart"); }
        panic.ResetForNewVirtualSession(new AddProcessor(0));
        check(panic.State == VirtualAudioEngineState.Disabled && panic.Snapshot().OutputQueueBlocks == 0,
            "explicit quiescent reset clears queued output and stays disabled");
        panic.StartVirtualSession();
        check(panic.SubmitCapture(input, 0) && panic.ProcessNext(0) && panic.RenderVirtual(output, 1),
            "separate virtual session restarts only after explicit reset");

        var disconnected = NewEngine(new AddProcessor(0));
        disconnected.StartVirtualSession();
        disconnected.DeviceDisconnected();
        disconnected.EmergencyMute();
        check(disconnected.State == VirtualAudioEngineState.Faulted &&
            disconnected.Snapshot().Disconnects == 1 && !disconnected.RenderVirtual(output, 0) &&
            output.All(x => x == 0), "device loss remains faulted and muted after panic command");
        var failedDsp = NewEngine(new ThrowProcessor());
        failedDsp.StartVirtualSession();
        failedDsp.SubmitCapture(input, 0);
        check(!failedDsp.ProcessNext(0) && failedDsp.State == VirtualAudioEngineState.Faulted &&
            !failedDsp.RenderVirtual(output, 1) && output.All(x => x == 0),
            "unexpected DSP exception fails closed before virtual render");
        var nanDsp = NewEngine(new AddProcessor(float.NaN));
        nanDsp.StartVirtualSession();
        nanDsp.SubmitCapture(input, 0);
        check(!nanDsp.ProcessNext(0) && nanDsp.State == VirtualAudioEngineState.Faulted,
            "non-finite DSP output fails closed");

        var slow = NewEngine(new SlowProcessor(TimeSpan.FromMilliseconds(5)));
        slow.StartVirtualSession();
        slow.SubmitCapture(input, 0);
        slow.ProcessNext(0);
        check(slow.Snapshot().DspDeadlineMisses == 1 && slow.Snapshot().DspMilliseconds.Max >= 5,
            "DSP time exceeding one block is reported as a deadline miss");

        var allocationEngine = NewEngine(new AddProcessor(0));
        allocationEngine.StartVirtualSession();
        for (int i = 0; i < 32; i++) checkBlock(allocationEngine, input, output, i);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 32; i < 1032; i++)
        {
            long t = i * 4;
            if (!allocationEngine.SubmitCapture(input, t) || !allocationEngine.ProcessNext(t) ||
                !allocationEngine.RenderVirtual(output, t)) throw new Exception("Allocation stream unexpectedly stopped");
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        check(allocated == 0, "1,000 warmed synthetic capture/DSP/render cycles allocate zero managed bytes");

        var concurrentControl = NewEngine(new AddProcessor(0.25f));
        concurrentControl.StartVirtualSession();
        using var controlStart = new ManualResetEventSlim(false);
        Task control = Task.Run(() =>
        {
            controlStart.Wait();
            for (int i = 0; i < 2000; i++)
            {
                concurrentControl.SetWet(i % 2);
                concurrentControl.SetOutputGain(i % 3 == 0 ? 0.25f : 1f);
                concurrentControl.SetBypass(i % 5 == 0);
            }
        });
        controlStart.Set();
        for (int i = 0; i < 2000; i++)
        {
            checkBlock(concurrentControl, input, output, i);
            if (output.Any(x => !float.IsFinite(x) || Math.Abs(x) > 0.9f))
                throw new Exception("Concurrent parameter update created invalid virtual output.");
        }
        control.GetAwaiter().GetResult();
        check(concurrentControl.State == VirtualAudioEngineState.VirtualActive &&
            concurrentControl.Snapshot().RenderedBlocks == 2000,
            "atomic parameter updates during DSP processing keep output finite and bounded");

        var ring = new FixedAudioBlockQueue(8, 8);
        Task producer = Task.Run(() =>
        {
            float[] block = new float[8];
            for (int i = 0; i < 10000; i++)
            {
                block.AsSpan().Fill(i);
                while (!ring.TryEnqueue(block, i)) Thread.Yield();
            }
        });
        Task consumer = Task.Run(() =>
        {
            float[] block = new float[8];
            for (int i = 0; i < 10000; i++)
            {
                long timestamp;
                while (!ring.TryDequeue(block, out timestamp)) Thread.Yield();
                if (timestamp != i || block.Any(x => x != i))
                    throw new Exception("SPSC ring lost ordering or published a partial block.");
            }
        });
        Task.WaitAll(producer, consumer);
        check(ring.Count == 0, "separate producer/consumer tasks preserve 10,000 ordered blocks");
    }

    internal static object BenchmarkFiveMinutes(bool wallClockPaced = false,
        int durationSeconds = 300, string effectMode = "six", Action<int>? progress = null)
    {
#if DEBUG
        const string buildConfiguration = "Debug";
#else
        const string buildConfiguration = "Release";
#endif
        if (durationSeconds is < 1 or > 300) throw new ArgumentOutOfRangeException(nameof(durationSeconds));
        if (effectMode is not ("one" or "six")) throw new ArgumentException("Expected one or six effects.");
        const int sampleRate = 44100, channels = 2, frames = 441;
        int blocks = durationSeconds * 100;
        var warmed = CaptureMemoryProcessorPreparation.Prepare(
            (rate, count, maxFrames) => effectMode == "six" ?
                new SixEffectMemoryProcessor(rate, count, maxFrames) :
                new OneEffectMemoryProcessor(rate, count, maxFrames),
            sampleRate, channels, frames, prewarm: true)!;
        var engine = new VirtualRealtimeAudioEngine(sampleRate, channels, frames, 8, warmed);
        var sink = new VirtualAudioSink(engine);
        float[] source = new float[frames * channels];
        for (int frame = 0; frame < frames; frame++)
        {
            float sample = 0.08f * MathF.Sin(2 * MathF.PI * frame * 220 / sampleRate);
            source[frame * channels] = sample;
            source[frame * channels + 1] = sample;
        }
        engine.StartVirtualSession();
        long start = Stopwatch.GetTimestamp();
        long beforeAllocation = GC.GetAllocatedBytesForCurrentThread();
        long pacingLateBlocks = 0;
        double maxPacingLateMilliseconds = 0;
        for (int i = 0; i < blocks; i++)
        {
            if (wallClockPaced)
            {
                double targetMs = i * 10.0;
                while (true)
                {
                    double untilMs = targetMs - Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (untilMs <= 0) break;
                    if (untilMs > 2) Thread.Sleep(1);
                    else Thread.Yield();
                }
                double lateMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds - targetMs;
                if (lateMs > 10) pacingLateBlocks++;
                maxPacingLateMilliseconds = Math.Max(maxPacingLateMilliseconds, lateMs);
            }
            if (i == blocks / 6) engine.SetWet(0.5f);
            if (i == blocks / 3) engine.SetBypass(true);
            if (i == blocks * 2 / 5) engine.SetBypass(false);
            if (i == blocks * 3 / 5) engine.SetOutputGain(0.5f);
            if (i == blocks * 11 / 15) engine.SetOutputGain(1f);
            long frameTime = (long)i * frames;
            long processingTime = frameTime + i % 11 * 10; // deterministic 0..2.27 ms scheduling jitter
            if (!engine.SubmitCapture(source, frameTime) ||
                !engine.ProcessNext(processingTime) ||
                !sink.Consume(frameTime + 220))
                throw new InvalidOperationException($"Virtual stream stopped at block {i}.");
            if (wallClockPaced && (i + 1) % 3000 == 0) progress?.Invoke((i + 1) / 100);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - beforeAllocation;
        double wall = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        VirtualAudioEngineSnapshot result = engine.Snapshot();
        return new
        {
            SchemaVersion = 1,
            Method = (wallClockPaced ? "Wall-clock paced" : "Accelerated") +
                $" virtual time; float32 44.1 kHz stereo 441-frame blocks through existing {effectMode}-effect DSP; memory sink only",
            BuildConfiguration = buildConfiguration,
            EffectMode = effectMode,
            WallClockPaced = wallClockPaced,
            SimulatedDurationSeconds = (double)blocks * frames / sampleRate,
            BlockCount = blocks,
            ActualWallMilliseconds = wall,
            CurrentThreadManagedAllocatedBytes = allocated,
            PacingLateMoreThanOnePeriodBlocks = wallClockPaced ? pacingLateBlocks : (long?)null,
            MaxPacingLateMilliseconds = wallClockPaced ? maxPacingLateMilliseconds : (double?)null,
            ParameterTransitions = new[] { "wet 1→0.5", "bypass on", "bypass off", "gain 1→0.5", "gain 0.5→1" },
            SinkSamples = sink.SamplesConsumed,
            SinkPeak = sink.Peak,
            SinkRms = sink.Rms,
            Engine = result,
            Limitations = new[]
            {
                "Virtual scheduling and queue delay use deterministic frame-clock timestamps, not an observed Windows audio callback.",
                "The DSP timing uses wall-clock Stopwatch around Process; background load can affect it.",
                "No physical audio capture or render endpoint was opened; no physical round-trip latency was measured.",
                "No actual WASAPI render underrun or capture overrun can be inferred from these virtual queue counters."
            }
        };
    }

    internal static object ReplayWav(string inputPath)
    {
        string fullPath = Path.GetFullPath(inputPath);
        FloatWaveData wav = FloatWaveReader.Read(fullPath);
        const int blockFrames = 441;
        var processor = CaptureMemoryProcessorPreparation.Prepare(
            (rate, count, maxFrames) => new SixEffectMemoryProcessor(rate, count, maxFrames),
            wav.SampleRate, wav.Channels, blockFrames, prewarm: true)!;
        var engine = new VirtualRealtimeAudioEngine(wav.SampleRate, wav.Channels, blockFrames, 8, processor);
        var sink = new VirtualAudioSink(engine);
        var block = new float[blockFrames * wav.Channels];
        engine.StartVirtualSession();
        int blocks = (wav.Frames + blockFrames - 1) / blockFrames;
        for (int i = 0; i < blocks; i++)
        {
            int remainingFrames = Math.Min(blockFrames, wav.Frames - i * blockFrames);
            block.AsSpan().Clear();
            wav.InterleavedSamples.AsSpan(i * block.Length, remainingFrames * wav.Channels).CopyTo(block);
            long t = (long)i * blockFrames;
            if (!engine.SubmitCapture(block, t) || !engine.ProcessNext(t) || !sink.Consume(t))
                throw new InvalidOperationException($"WAV virtual replay failed at block {i}.");
        }
        return new
        {
            SchemaVersion = 1,
            Method = "Read bounded IEEE float WAV; six-effect software DSP; virtual memory sink; no physical audio endpoint",
            InputPath = fullPath,
            InputSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fullPath))),
            InputSampleRate = wav.SampleRate,
            InputChannels = wav.Channels,
            InputFrames = wav.Frames,
            OutputFramesIncludingPadding = blocks * blockFrames,
            FinalBlockZeroPaddingFrames = blocks * blockFrames - wav.Frames,
            SinkPeak = sink.Peak,
            SinkRms = sink.Rms,
            Engine = engine.Snapshot(),
            Caveat = "Offline replay of an earlier guitar capture is not a live physical capture-to-DSP measurement."
        };
    }

    private static VirtualRealtimeAudioEngine NewEngine(IAudioMemoryProcessor processor) =>
        new(44100, 2, 4, 2, processor);

    private static void checkBlock(VirtualRealtimeAudioEngine engine, float[] input, float[] output, int i)
    {
        long t = i * 4L;
        if (!engine.SubmitCapture(input, t) || !engine.ProcessNext(t) || !engine.RenderVirtual(output, t))
            throw new Exception($"Virtual stream stopped at block {i}.");
    }

    private sealed class AddProcessor(float value) : IAudioMemoryProcessor
    {
        public void Process(Span<float> samples, int frames)
        {
            for (int i = 0; i < samples.Length; i++) samples[i] += value;
        }
    }

    private sealed class ThrowProcessor : IAudioMemoryProcessor
    {
        public void Process(Span<float> samples, int frames) => throw new InvalidOperationException("Synthetic DSP fault");
    }

    private sealed class SlowProcessor(TimeSpan duration) : IAudioMemoryProcessor
    {
        public void Process(Span<float> samples, int frames)
        {
            long start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start) < duration) { }
        }
    }

    private sealed class OneEffectMemoryProcessor : IAudioMemoryProcessor
    {
        private readonly DspChain _chain;

        internal OneEffectMemoryProcessor(int sampleRate, int channels, int maxBlockFrames)
        {
            _chain = new DspChain(sampleRate, channels, maxBlockFrames);
            _chain.Add(DspEffectFactory.Create("overdrive"));
        }

        public void Process(Span<float> interleavedSamples, int frames) =>
            _chain.Process(interleavedSamples, frames);
    }
}
