using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using ToneForge.Audio;
using ToneForge.Dsp;

int passed = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    passed++;
}
void Reject<T>(Action action, string message) where T : Exception
{
    try { action(); }
    catch (T) { passed++; return; }
    throw new Exception(message);
}
static FullDuplexAudioEngine NewEngine(IAudioBlockRenderer renderer,
    IAudioOutputSafetyGate? gate = null, IAudioMemoryProcessor? processor = null,
    int queueBlocks = 4, ReportedAudioLatencies? latencies = null) =>
    new(44100, 2, 441, queueBlocks, processor ?? new PassthroughProcessor(),
        renderer, gate, latencies);

static VirtualOutputSafetyGate ReadyGate() => CreateReadyGate(out _);

static VirtualOutputSafetyGate CreateReadyGate(out LiveOutputSafetyController controller,
    int blockFrames = 441)
{
    // This is a software-only test fixture. The benchmark evidence is synthetic and cannot
    // authorize a physical endpoint; that path remains structurally disabled.
    controller = new LiveOutputSafetyController();
    var route = new LiveOutputRoute("simulated-capture", "virtual-memory-renderer",
        LiveOutputTargetKind.VirtualMemory, 44100, 2, blockFrames);
    controller.Discover(route);
    var gate = new VirtualOutputSafetyGate(controller, route);
    controller.VerifyVirtualRoute(new VirtualRouteVerification(true, true, true, true));
    controller.RecordVirtualBenchmark(new VirtualBenchmarkEvidence(
        TimeSpan.FromMinutes(5), (long)Math.Ceiling(300 * 44100.0 / blockFrames),
        0, 0, 0, true));
    controller.ArmVirtualSession(true);
    controller.ActivateVirtualSession();
    return gate;
}

if (args.Length > 0)
{
    if (args[0] != "benchmark") throw new ArgumentException("Expected benchmark command.");
    DateTimeOffset startedAtUtc = DateTimeOffset.UtcNow;
    static object AssemblyFingerprint(System.Reflection.Assembly assembly)
    {
        string path = assembly.Location;
        return new
        {
            Path = path,
            FileLastWriteUtc = File.GetLastWriteTimeUtc(path),
            Sha256AtBenchmarkStart = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))),
            FileBytes = new FileInfo(path).Length
        };
    }
    object audioAssembly = AssemblyFingerprint(typeof(FullDuplexAudioEngine).Assembly);
    object dspAssembly = AssemblyFingerprint(typeof(DspChain).Assembly);
    object validationAssembly = AssemblyFingerprint(System.Reflection.Assembly.GetExecutingAssembly());
    var options = new Dictionary<string, string>(StringComparer.Ordinal);
    if ((args.Length - 1) % 2 != 0)
        throw new ArgumentException("Benchmark options must have a value.");
    for (int i = 1; i < args.Length; i += 2)
    {
        if (args[i] is not ("--blocks" or "--paced-seconds" or "--out" or
            "--cushion" or "--queue-blocks" or "--block-frames" or "--processor") ||
            !options.TryAdd(args[i], args[i + 1]))
            throw new ArgumentException("Unknown or duplicate benchmark option: " + args[i]);
    }
    if (!options.TryGetValue("--out", out string? outputPath) ||
        string.IsNullOrWhiteSpace(outputPath) ||
        options.ContainsKey("--blocks") == options.ContainsKey("--paced-seconds"))
        throw new ArgumentException("Usage: benchmark (--blocks N | --paced-seconds N) --out evidence.json [--cushion 0..2] [--queue-blocks 2..16] [--block-frames 220|441|882] [--processor simple|six-effects|six-effects-stall]");
    int ParseInt(string name, int fallback, int minimum, int maximum)
    {
        if (!options.TryGetValue(name, out string? text)) return fallback;
        if (!int.TryParse(text, out int value) || value < minimum || value > maximum)
            throw new ArgumentOutOfRangeException(name, $"Expected {minimum}..{maximum}.");
        return value;
    }
    int blockFrames = ParseInt("--block-frames", 441, 220, 882);
    if (blockFrames is not (220 or 441 or 882))
        throw new ArgumentOutOfRangeException("--block-frames", "Use 220, 441 or 882 frames.");
    int queueBlocks = ParseInt("--queue-blocks", 8, 2, 16);
    int cushion = ParseInt("--cushion", 2, 0, 2);
    bool paced = options.ContainsKey("--paced-seconds");
    int benchmarkBlocks = paced
        ? checked((int)Math.Ceiling(ParseInt("--paced-seconds", 0, 1, 900) *
            44100.0 / blockFrames))
        : ParseInt("--blocks", 0, 1, 300_000);
    string processorName = options.GetValueOrDefault("--processor", "simple");
    if (processorName is not ("simple" or "six-effects" or "six-effects-stall"))
        throw new ArgumentException("--processor must be simple, six-effects or six-effects-stall.");
    if (File.Exists(outputPath)) throw new IOException("Benchmark evidence path already exists.");
    var benchmarkRenderer = new SimulatedAudioBlockRenderer(44100, 2, blockFrames);
    IAudioMemoryProcessor benchmarkProcessor = processorName switch
    {
        "simple" => new MultiplyProcessor(0.8f),
        "six-effects" => new SixEffectProcessor(blockFrames),
        _ => new PeriodicDspStallProcessor(new SixEffectProcessor(blockFrames))
    };
    var benchmarkEngine = new FullDuplexAudioEngine(44100, 2, blockFrames, queueBlocks,
        benchmarkProcessor, benchmarkRenderer, CreateReadyGate(out _, blockFrames));
    var benchmark = new FullDuplexVirtualSessionCoordinator(benchmarkEngine,
        new ConstantBlockSource(0.25f));
    using var probe = new BenchmarkRuntimeProbe();
    using var probeStop = new CancellationTokenSource();
    var stopwatch = Stopwatch.StartNew();
    Task sampling = probe.SampleAsync(probeStop.Token, stopwatch,
        paced ? 30 : 0);
    FullDuplexVirtualRunResult result;
    try
    {
        result = await benchmark.RunAsync(benchmarkBlocks, paced: paced,
            initialRenderCushionBlocks: cushion);
    }
    finally
    {
        stopwatch.Stop();
        probeStop.Cancel();
        await sampling;
    }
    var runtime = probe.Finish(stopwatch.Elapsed);
    var evidence = new
    {
        Kind = paced ? "Phase6G software-only paced three-worker full-duplex benchmark" :
            "Phase6G software-only accelerated three-worker full-duplex benchmark",
        StartedAtUtc = startedAtUtc,
        CapturedAtUtc = DateTimeOffset.UtcNow,
        CommandArguments = args,
        LoadedAssemblyFilesAtStart = new { ToneForgeAudio = audioAssembly, ToneForgeDsp = dspAssembly,
            FullDuplexValidation = validationAssembly },
        Input = "synthetic constant float32 stereo",
        Renderer = "memory-only simulated block renderer",
        PhysicalOutputOpened = false,
        MidiOpened = false,
        HardwareRoundTripMeasured = false,
        BlockFrames = blockFrames,
        SampleRate = 44100,
        QueueCapacityBlocks = queueBlocks,
        InitialRenderCushionBlocks = paced ? cushion : 0,
        AudioSeconds = (double)benchmarkBlocks * blockFrames / 44100,
        WallClockSeconds = stopwatch.Elapsed.TotalSeconds,
        Processor = processorName switch
        {
            "simple" => "multiply by 0.8, sample touching",
            "six-effects" => "six software DSP effects",
            _ => "six software DSP effects plus deterministic 15 ms DSP stall every 100 blocks"
        },
        Scheduling = "Task.Delay software clock, not a hardware capture/render callback; processed semaphore eliminates cold-start underrun",
        RendererPeak = benchmarkRenderer.Peak,
        Runtime = runtime,
        Result = result
    };
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
    using (FileStream stream = new(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        await JsonSerializer.SerializeAsync(stream, evidence, new JsonSerializerOptions { WriteIndented = true });
    if (!result.Succeeded) throw new InvalidOperationException(result.FailureReason);
    Console.WriteLine($"Full-duplex benchmark passed: {benchmarkBlocks} blocks ({(double)benchmarkBlocks * blockFrames / 44100:0.##} audio seconds), mode={result.Pacing.Mode}; virtual memory only.");
    return;
}

float[] block = Enumerable.Repeat(0.5f, 882).ToArray();

var defaultRenderer = new SimulatedAudioBlockRenderer(44100, 2, 441);
var defaultEngine = NewEngine(defaultRenderer);
Check(defaultEngine.State == FullDuplexEngineState.Disabled &&
      !defaultEngine.PhysicalOutputEnabled && !defaultRenderer.IsStarted,
    "defaults are silent and do not start any renderer");
defaultEngine.StartVirtual();
Check(defaultEngine.SubmitCapture(block, 0) && defaultEngine.ProcessNext(0),
    "fixed capture and DSP blocks use the two bounded queues");
Check(!defaultEngine.RenderNext(441) && defaultRenderer.BlocksRendered == 0 &&
      defaultEngine.State == FullDuplexEngineState.SafeMuted,
    "default deny gate blocks the renderer, including memory-only output");
defaultEngine.StopQuiescent();
Reject<InvalidOperationException>(defaultEngine.StartVirtual,
    "a muted session never restarts implicitly");

var renderer = new SimulatedAudioBlockRenderer(44100, 2, 441);
var engine = NewEngine(renderer, ReadyGate(), latencies: new ReportedAudioLatencies
{
    CaptureBufferMilliseconds = 10, RenderBufferMilliseconds = 10,
    ApiReportedCaptureMilliseconds = 11, ApiReportedRenderMilliseconds = 12
});
engine.StartVirtual();
Check(renderer.IsStarted && engine.State == FullDuplexEngineState.VirtualActive,
    "virtual renderer start activates exactly one session");
Check(engine.SubmitCapture(block, 0), "capture worker submits one block");
Check(engine.ProcessNext(0), "DSP worker processes one block");
Check(engine.RenderNext(441) && renderer.BlocksRendered == 1 &&
      renderer.LastBlock[0] > 0 && renderer.LastBlock[^1] > renderer.LastBlock[0] &&
      renderer.Peak <= VirtualOutputSafetyGate.OutputCeiling,
    "render worker receives safely ramped and bounded samples");
engine.ObserveClockPair(0, 0, 1);
engine.ObserveClockPair(44104, 44100, 1 + Stopwatch.Frequency);
FullDuplexAudioSnapshot snap = engine.Snapshot();
Check(snap.MaxCaptureQueueBlocks == 1 && snap.MaxOutputQueueBlocks == 1 &&
      snap.Engine.CaptureQueueBlocks == 0 && snap.Engine.OutputQueueBlocks == 0 &&
      snap.Engine.RenderedBlocks == 1 && snap.RendererBlocks == 1,
    "real queue occupancy, high-water marks and renderer count are reported separately");
Check(snap.Clock.RelativeFrameSlip == 4 &&
      snap.Clock.RelativeDriftPpm is > 90 and < 91 &&
      snap.Clock.CaptureRateHz == 44104 && snap.Clock.RenderRateHz == 44100 &&
      !snap.Clock.ResamplingImplemented,
    "two paired independent device clocks reveal relative drift without claiming correction");
Check(snap.Latency.DspMilliseconds.Count == 1 &&
      snap.Latency.CaptureQueueMilliseconds.Count == 1 &&
      snap.Latency.OutputQueueMilliseconds.Count == 1 &&
      snap.Latency.CaptureBufferMilliseconds == 10 &&
      snap.Latency.RenderBufferMilliseconds == 10 &&
      snap.Latency.ApiReportedCaptureMilliseconds == 11 &&
      snap.Latency.ApiReportedRenderMilliseconds == 12 &&
      snap.Latency.EstimatedEndToEndMilliseconds is >= 20 &&
      snap.Latency.PhysicallyMeasuredRoundTripMilliseconds is null,
    "DSP, queue, planned buffers, API latency, estimate, and unknown physical round-trip stay distinct");
Check(snap.Latency.CaptureQueueMilliseconds is { Count: 1, Mean: > 0 } &&
      snap.Latency.OutputQueueMilliseconds is { Count: 1, Mean: > 0 } &&
      snap.Latency.CaptureFrameTimelineDelayMilliseconds.Mean == 0 &&
      snap.Latency.OutputFrameTimelineDelayMilliseconds.Mean == 10,
    "Stopwatch queue residence is measured separately from synthetic frame-timeline delay");
engine.EmergencyMute();
Check(!engine.RenderNext(882) && engine.State == FullDuplexEngineState.SafeMuted &&
      renderer.BlocksRendered == 1,
    "emergency mute blocks all later render writes");
engine.StopQuiescent();
Check(!renderer.IsStarted, "quiescent stop releases the virtual renderer");

var reconcileGate = CreateReadyGate(out LiveOutputSafetyController reconcileController);
var reconcileEngine = NewEngine(new SimulatedAudioBlockRenderer(44100, 2, 441), reconcileGate);
reconcileEngine.StartVirtual();
reconcileEngine.StopQuiescent();
Check(reconcileController.State == LiveOutputSafetyState.SafeMuted &&
      reconcileController.MuteRequested,
    "quiescent control-thread stop reconciles the controller's pending mute event");

var unknownLatency = NewEngine(new SimulatedAudioBlockRenderer(44100, 2, 441), ReadyGate());
Check(unknownLatency.Snapshot().Latency.EstimatedEndToEndMilliseconds is null &&
      unknownLatency.Snapshot().Latency.ApiReportedRenderMilliseconds is null &&
      unknownLatency.Snapshot().Latency.PhysicallyMeasuredRoundTripMilliseconds is null,
    "unknown latency fields remain null instead of invented zeroes");

Reject<NotSupportedException>(() => NewEngine(new SimulatedAudioBlockRenderer(48000, 2, 441)),
    "sample-rate mismatch rejected before renderer startup");
Reject<NotSupportedException>(() => NewEngine(new SimulatedAudioBlockRenderer(44100, 1, 441)),
    "channel mismatch rejected before renderer startup");
Reject<NotSupportedException>(() => NewEngine(new SimulatedAudioBlockRenderer(44100, 2, 480)),
    "block-size mismatch rejected before renderer startup");
Reject<ArgumentOutOfRangeException>(() => NewEngine(new SimulatedAudioBlockRenderer(44100, 2, 441),
    latencies: new ReportedAudioLatencies { ApiReportedRenderMilliseconds = double.NaN }),
    "nonfinite reported latency rejected");

var physicalRenderer = new ProbeRenderer { IsPhysical = true };
var physicalEngine = NewEngine(physicalRenderer, ReadyGate());
Reject<InvalidOperationException>(physicalEngine.StartVirtual,
    "physical renderer is rejected before its Start method can execute");
Check(physicalRenderer.StartCalls == 0 && physicalRenderer.RenderCalls == 0 &&
      physicalEngine.State == FullDuplexEngineState.Disabled,
    "blocked physical path never starts or renders");
var gateClaimingPhysical = new PassVirtualGate { MayTargetPhysicalEndpoint = true };
var unsafeGateRenderer = new SimulatedAudioBlockRenderer(44100, 2, 441);
Reject<ArgumentException>(() => NewEngine(unsafeGateRenderer, gateClaimingPhysical),
    "a caller-defined gate cannot bypass the controller-bound virtual safety gate");
Check(!unsafeGateRenderer.IsStarted, "gate physical claim cannot start a renderer");

var underRenderer = new SimulatedAudioBlockRenderer(44100, 2, 441);
var underrun = NewEngine(underRenderer, ReadyGate());
underrun.StartVirtual();
Check(!underrun.RenderNext(0) && underrun.State == FullDuplexEngineState.SafeMuted &&
      underrun.Snapshot().Engine.OutputUnderruns == 1 && underRenderer.BlocksRendered == 0,
    "first output underrun mutes full-duplex session before renderer call");
underrun.StopQuiescent();

var captureOverflow = NewEngine(new SimulatedAudioBlockRenderer(44100, 2, 441),
    ReadyGate(), queueBlocks: 2);
captureOverflow.StartVirtual();
Check(captureOverflow.SubmitCapture(block, 0) && captureOverflow.SubmitCapture(block, 441) &&
      !captureOverflow.SubmitCapture(block, 882) &&
      captureOverflow.State == FullDuplexEngineState.SafeMuted &&
      captureOverflow.Snapshot().Engine.CaptureQueueOverruns == 1,
    "bounded capture queue overrun fails closed without buffer growth");
captureOverflow.StopQuiescent();

var outputOverflow = NewEngine(new SimulatedAudioBlockRenderer(44100, 2, 441),
    ReadyGate(), queueBlocks: 2);
outputOverflow.StartVirtual();
Check(outputOverflow.SubmitCapture(block, 0) && outputOverflow.ProcessNext(0) &&
      outputOverflow.SubmitCapture(block, 441) && outputOverflow.ProcessNext(441) &&
      outputOverflow.SubmitCapture(block, 882) && !outputOverflow.ProcessNext(882) &&
      outputOverflow.State == FullDuplexEngineState.SafeMuted &&
      outputOverflow.Snapshot().Engine.OutputQueueOverruns == 1,
    "bounded output queue overflow fails closed without extra write");
outputOverflow.StopQuiescent();

var startupRenderer = new ProbeRenderer { FailStart = true };
var startupEngine = NewEngine(startupRenderer, ReadyGate());
Reject<InvalidOperationException>(startupEngine.StartVirtual,
    "renderer startup failure propagates to controller");
Check(startupEngine.State == FullDuplexEngineState.Faulted &&
      startupRenderer.StartCalls == 1 && startupRenderer.StopCalls == 1 &&
      startupEngine.Snapshot().RendererBlocks == 0,
    "startup failure latches fault and attempts cleanup");

var renderFailure = new ProbeRenderer { FailRender = true };
var renderFailureEngine = NewEngine(renderFailure, ReadyGate());
renderFailureEngine.StartVirtual();
Check(renderFailureEngine.SubmitCapture(block, 0) && renderFailureEngine.ProcessNext(0) &&
      !renderFailureEngine.RenderNext(441) &&
      renderFailureEngine.State == FullDuplexEngineState.Faulted &&
      renderFailureEngine.Snapshot().RendererFailures == 1,
    "renderer write failure latches fault and blocks recovery in the same session");
renderFailureEngine.StopQuiescent();

var dspFailure = NewEngine(new SimulatedAudioBlockRenderer(44100, 2, 441),
    ReadyGate(), new ThrowProcessor());
dspFailure.StartVirtual();
Check(dspFailure.SubmitCapture(block, 0) && !dspFailure.ProcessNext(0) &&
      dspFailure.State == FullDuplexEngineState.Faulted &&
      dspFailure.Snapshot().Engine.Faults > 0,
    "DSP exception faults the full-duplex path before output");
dspFailure.StopQuiescent();

var disconnectedRenderer = new SimulatedAudioBlockRenderer(44100, 2, 441);
var disconnected = NewEngine(disconnectedRenderer, ReadyGate());
disconnected.StartVirtual();
disconnected.DeviceDisconnected();
Check(disconnected.State == FullDuplexEngineState.Faulted &&
      disconnected.Snapshot().Engine.Disconnects == 1 &&
      !disconnected.SubmitCapture(block, 0) && !disconnected.RenderNext(0) &&
      disconnectedRenderer.BlocksRendered == 0,
    "device loss faults the path and prevents further capture/render writes");
disconnected.StopQuiescent();

var invalidGateRenderer = new SimulatedAudioBlockRenderer(44100, 2, 441);
Reject<ArgumentException>(() => NewEngine(invalidGateRenderer, new InvalidSampleGate()),
    "a caller-defined gate cannot inject nonfinite samples into the render path");
var invalidGateEngine = NewEngine(invalidGateRenderer, ReadyGate(), new NonFiniteProcessor());
invalidGateEngine.StartVirtual();
Check(invalidGateEngine.SubmitCapture(block, 0) && !invalidGateEngine.ProcessNext(0) &&
      !invalidGateEngine.RenderNext(441) && invalidGateEngine.State == FullDuplexEngineState.Faulted &&
      invalidGateRenderer.BlocksRendered == 0,
    "nonfinite DSP output is rejected before the renderer");
invalidGateEngine.StopQuiescent();

var backwardClockEngine = NewEngine(new SimulatedAudioBlockRenderer(44100, 2, 441),
    ReadyGate());
backwardClockEngine.StartVirtual();
backwardClockEngine.ObserveClockPair(100, 100, 100);
Reject<InvalidDataException>(() => backwardClockEngine.ObserveClockPair(99, 110, 200),
    "backward device clock is rejected");
Check(backwardClockEngine.State == FullDuplexEngineState.Faulted,
    "invalid clock observation faults the audio session");
backwardClockEngine.StopQuiescent();

// Three distinct workers use only their owned SPSC stages. Semaphores bound how far capture
// may run ahead of render, while output readiness prevents an artificial cold-start underrun.
var concurrentRenderer = new SimulatedAudioBlockRenderer(44100, 2, 441);
var concurrent = NewEngine(concurrentRenderer, ReadyGate(), queueBlocks: 8);
concurrent.StartVirtual();
const int concurrentBlocks = 1000;
using var slots = new SemaphoreSlim(8, 8);
using var captured = new SemaphoreSlim(0);
using var processed = new SemaphoreSlim(0);
Task producer = Task.Run(() =>
{
    float[] local = Enumerable.Repeat(0.25f, 882).ToArray();
    for (int i = 0; i < concurrentBlocks; i++)
    {
        slots.Wait();
        if (!concurrent.SubmitCapture(local, i * 441L)) throw new Exception("Capture worker failed");
        captured.Release();
    }
});
Task dsp = Task.Run(() =>
{
    for (int i = 0; i < concurrentBlocks; i++)
    {
        captured.Wait();
        if (!concurrent.ProcessNext(i * 441L)) throw new Exception("DSP worker failed");
        processed.Release();
    }
});
Task render = Task.Run(() =>
{
    for (int i = 0; i < concurrentBlocks; i++)
    {
        processed.Wait();
        if (!concurrent.RenderNext(i * 441L)) throw new Exception("Render worker failed");
        slots.Release();
    }
});
Check(Task.WaitAll([producer, dsp, render], TimeSpan.FromSeconds(30)),
    "three independent logical workers finish without deadlock");
concurrent.StopQuiescent();
Check(concurrentRenderer.BlocksRendered == concurrentBlocks &&
      concurrent.Snapshot().Engine.CaptureQueueOverruns == 0 &&
      concurrent.Snapshot().Engine.OutputQueueOverruns == 0 &&
      concurrent.Snapshot().Engine.OutputUnderruns == 0,
    "bounded full-duplex software workers deliver every block without virtual xrun");

// A separate control task changes all live parameter targets while the virtual audio path
// processes blocks. The sample invariant is checked, not merely absence of an exception.
var parameterEngine = new VirtualRealtimeAudioEngine(44100, 2, 441, 8,
    new MultiplyProcessor(0.8f));
parameterEngine.StartVirtualSession();
var parameterSink = new VirtualAudioSink(parameterEngine);
using var parameterStop = new CancellationTokenSource();
using var parameterStarted = new ManualResetEventSlim();
long parameterUpdates = 0;
Task parameterControl = Task.Run(() =>
{
    parameterStarted.Set();
    while (!parameterStop.IsCancellationRequested)
    {
        bool high = (Interlocked.Increment(ref parameterUpdates) & 1) == 0;
        parameterEngine.SetWet(high ? 1f : 0f);
        parameterEngine.SetOutputGain(high ? 1f : 0f);
        parameterEngine.SetBypass(high);
        Thread.Yield();
    }
});
parameterStarted.Wait();
bool parameterSamplesSafe = true;
float[] parameterBlock = Enumerable.Repeat(0.75f, 882).ToArray();
const int parameterBlocks = 2000;
for (int i = 0; i < parameterBlocks; i++)
{
    long frame = i * 441L;
    if (!parameterEngine.SubmitCapture(parameterBlock, frame) ||
        !parameterEngine.ProcessNext(frame) || !parameterSink.Consume(frame))
    {
        parameterSamplesSafe = false;
        break;
    }
    foreach (float sample in parameterSink.LastBlock)
        if (!float.IsFinite(sample) || Math.Abs(sample) > 0.9f)
            parameterSamplesSafe = false;
}
parameterStop.Cancel();
await parameterControl;
parameterEngine.EmergencyMute();
Check(parameterUpdates > 100 && parameterSamplesSafe &&
      parameterEngine.Snapshot().RenderedBlocks == parameterBlocks &&
      float.IsFinite(parameterSink.Peak) && parameterSink.Peak <= 0.9f,
    "concurrent wet, gain and bypass updates keep every virtual output sample finite and bounded");

var coordinatedRenderer = new SimulatedAudioBlockRenderer(44100, 2, 441);
var coordinated = new FullDuplexVirtualSessionCoordinator(
    NewEngine(coordinatedRenderer, ReadyGate(), queueBlocks: 8),
    new ConstantBlockSource(0.125f));
FullDuplexVirtualRunResult coordinatedResult = await coordinated.RunAsync(256);
Check(coordinatedResult.Succeeded && coordinatedResult.RenderedBlocks == 256 &&
      !coordinatedResult.PhysicalOutputOpened && !coordinatedRenderer.IsStarted,
    "coordinator joins three virtual workers and stops renderer on success");
Check(coordinatedResult.Snapshot.Engine.OutputUnderruns == 0 &&
      coordinatedResult.Snapshot.Engine.CaptureQueueOverruns == 0 &&
      coordinatedResult.Snapshot.Engine.OutputQueueOverruns == 0 &&
      coordinatedResult.Pacing.ProcessedReadyAfterScheduledRenderDeadlineCount is null,
    "bounded accelerated scheduler has no simulated xrun");

var sixEffectRenderer = new SimulatedAudioBlockRenderer(44100, 2, 441);
FullDuplexVirtualRunResult sixEffectResult = await new FullDuplexVirtualSessionCoordinator(
    NewEngine(sixEffectRenderer, ReadyGate(), new SixEffectProcessor(), queueBlocks: 8),
    new ConstantBlockSource(0.25f)).RunAsync(256);
Check(sixEffectResult.Succeeded && sixEffectResult.RenderedBlocks == 256 &&
      sixEffectResult.Snapshot.Latency.DspMilliseconds.Count == 256 &&
      sixEffectRenderer.Peak <= VirtualOutputSafetyGate.OutputCeiling &&
      sixEffectResult.Snapshot.Engine.OutputUnderruns == 0,
    "existing six-effect DSP chain runs through all three virtual workers and gated renderer");

var pacedRenderer = new SimulatedAudioBlockRenderer(44100, 2, 441);
var pacedTimer = Stopwatch.StartNew();
FullDuplexVirtualRunResult pacedResult = await new FullDuplexVirtualSessionCoordinator(
    NewEngine(pacedRenderer, ReadyGate(), queueBlocks: 8),
    new ConstantBlockSource(0.125f)).RunAsync(20, paced: true);
pacedTimer.Stop();
Check(pacedResult.Succeeded && pacedResult.Pacing.Mode == "software-wall-clock" &&
      pacedResult.Pacing.InitialRenderCushionBlocks == 2 &&
      pacedResult.Pacing.MaxCaptureLatenessMilliseconds.HasValue &&
      pacedResult.Pacing.MaxRenderLatenessMilliseconds.HasValue &&
      pacedResult.Pacing.ProcessedReadyAfterScheduledRenderDeadlineCount is >= 0 and <= 20 &&
      pacedResult.Pacing.MaxProcessedReadyLatenessMilliseconds is >= 0 &&
      pacedTimer.Elapsed >= TimeSpan.FromMilliseconds(180),
    "paced virtual scheduler reports timing and independent DSP readiness against scheduled render deadlines");
Check(pacedResult.Snapshot.Latency.OutputQueueMilliseconds is { Count: 20, Mean: > 5 } &&
      pacedResult.Snapshot.Latency.OutputFrameTimelineDelayMilliseconds.Mean == 0,
    "paced output queue reports real residence while frame timeline remains synthetic zero");
foreach (int cushion in new[] { 0, 1, 2 })
{
    var compareRenderer = new SimulatedAudioBlockRenderer(44100, 2, 220);
    var compareEngine = new FullDuplexAudioEngine(44100, 2, 220, 2,
        new MultiplyProcessor(0.8f), compareRenderer, CreateReadyGate(out _, 220));
    FullDuplexVirtualRunResult compared = await new FullDuplexVirtualSessionCoordinator(
        compareEngine, new ConstantBlockSource(0.125f)).RunAsync(20,
        paced: true, initialRenderCushionBlocks: cushion);
    Check(compared.Succeeded && compared.RenderedBlocks == 20 &&
          compared.Pacing.InitialRenderCushionBlocks == cushion &&
          compared.Pacing.ProcessedReadyAfterScheduledRenderDeadlineCount is >= 0 and <= 20 &&
          compared.Snapshot.Engine.OutputUnderruns == 0 &&
          compared.Snapshot.Engine.CaptureQueueOverruns == 0 &&
          compared.Snapshot.Engine.OutputQueueOverruns == 0 &&
          compared.Snapshot.State == FullDuplexEngineState.SafeMuted,
        $"{cushion}-block software cushion with 220-frame blocks and two-slot queues remains bounded and safe");
    if (cushion == 0)
        Check(compared.Pacing.ProcessedReadyAfterScheduledRenderDeadlineCount > 0 &&
              compared.Pacing.MaxProcessedReadyLatenessMilliseconds > 0,
            "zero-cushion synthetic clock exposes DSP readiness after the first planned render deadline");
}
Reject<ArgumentOutOfRangeException>(() => new FullDuplexVirtualSessionCoordinator(
        NewEngine(new SimulatedAudioBlockRenderer(44100, 2, 441), ReadyGate()),
        new ConstantBlockSource(0)).RunAsync(1, initialRenderCushionBlocks: 3).GetAwaiter().GetResult(),
    "unbounded startup cushion is rejected");
Reject<InvalidOperationException>(() => coordinated.RunAsync(1).GetAwaiter().GetResult(),
    "coordinator cannot silently restart a stopped session");

var failedCoordinatorRenderer = new ProbeRenderer { FailRender = true };
var failedCoordinator = new FullDuplexVirtualSessionCoordinator(
    NewEngine(failedCoordinatorRenderer, ReadyGate()),
    new ConstantBlockSource(0.125f));
FullDuplexVirtualRunResult failedCoordinatorResult = await failedCoordinator.RunAsync(256);
Check(!failedCoordinatorResult.Succeeded && failedCoordinatorResult.FailureReason is not null &&
      failedCoordinatorResult.Snapshot.State == FullDuplexEngineState.Faulted &&
      failedCoordinatorResult.WorkerFaults >= 1 &&
      failedCoordinatorResult.FirstWorkerFault == "render" &&
      failedCoordinatorRenderer.StopCalls == 1 && failedCoordinatorRenderer.RenderCalls == 1,
    "renderer failure mutes, joins workers and calls Stop on the control continuation");

var startupCoordinatorRenderer = new ProbeRenderer { FailStart = true };
FullDuplexVirtualRunResult startupCoordinatorResult = await new FullDuplexVirtualSessionCoordinator(
    NewEngine(startupCoordinatorRenderer, ReadyGate()),
    new ConstantBlockSource(0)).RunAsync(2);
Check(!startupCoordinatorResult.Succeeded && startupCoordinatorRenderer.StopCalls == 1 &&
      startupCoordinatorResult.Snapshot.State == FullDuplexEngineState.Faulted,
    "coordinator reports startup failure with a closed renderer");

Console.WriteLine($"Full-duplex validation passed: {passed} checks");

internal sealed class PassthroughProcessor : IAudioMemoryProcessor
{
    public void Process(Span<float> interleavedSamples, int frames) { }
}

internal sealed class MultiplyProcessor(float factor) : IAudioMemoryProcessor
{
    public void Process(Span<float> interleavedSamples, int frames)
    {
        for (int i = 0; i < interleavedSamples.Length; i++) interleavedSamples[i] *= factor;
    }
}

internal sealed class SixEffectProcessor : IAudioMemoryProcessor
{
    private readonly DspChain _chain;
    public SixEffectProcessor(int blockFrames = 441)
    {
        _chain = new DspChain(44100, 2, blockFrames);
        foreach (string typeId in DspEffectFactory.SupportedTypeIds)
            _chain.Add(DspEffectFactory.Create(typeId));
    }
    public void Process(Span<float> interleavedSamples, int frames) =>
        _chain.Process(interleavedSamples, frames);
}

/// <summary>Software-only deadline stress. This deliberately simulates occasional scheduler/DSP stalls.</summary>
internal sealed class PeriodicDspStallProcessor(IAudioMemoryProcessor inner) : IAudioMemoryProcessor
{
    private int _blockNumber;
    public void Process(Span<float> interleavedSamples, int frames)
    {
        inner.Process(interleavedSamples, frames);
        if (++_blockNumber % 100 == 0) Thread.Sleep(15);
    }
}

internal sealed class ThrowProcessor : IAudioMemoryProcessor
{
    public void Process(Span<float> interleavedSamples, int frames) =>
        throw new InvalidOperationException("Simulated DSP failure");
}

internal sealed class NonFiniteProcessor : IAudioMemoryProcessor
{
    public void Process(Span<float> interleavedSamples, int frames) =>
        interleavedSamples[0] = float.NaN;
}

internal sealed class ConstantBlockSource(float sample) : IFullDuplexBlockSource
{
    public void FillBlock(int blockIndex, Span<float> destination) => destination.Fill(sample);
}

internal sealed class PassVirtualGate : IAudioOutputSafetyGate
{
    public bool MayTargetPhysicalEndpoint { get; init; }
    public bool IsOutputPermitted => true;
    public bool Filter(ReadOnlySpan<float> source, Span<float> destination)
    {
        source.CopyTo(destination);
        return true;
    }
    public void EmergencyMute() { }
    public void NotifyDeviceDisconnected() { }
    public void NotifyFault(string reason) { }
}

internal sealed class InvalidSampleGate : IAudioOutputSafetyGate
{
    public bool MayTargetPhysicalEndpoint => false;
    public bool IsOutputPermitted => true;
    public bool Filter(ReadOnlySpan<float> source, Span<float> destination)
    {
        destination.Fill(float.NaN);
        return true;
    }
    public void EmergencyMute() { }
    public void NotifyDeviceDisconnected() { }
    public void NotifyFault(string reason) { }
}

internal sealed class ProbeRenderer : IAudioBlockRenderer
{
    public int SampleRate => 44100;
    public int Channels => 2;
    public int BlockFrames => 441;
    public bool IsPhysical { get; init; }
    public bool FailStart { get; init; }
    public bool FailRender { get; init; }
    public int StartCalls { get; private set; }
    public int RenderCalls { get; private set; }
    public int StopCalls { get; private set; }
    public void Start()
    {
        StartCalls++;
        if (FailStart) throw new InvalidOperationException("Simulated renderer startup failed");
    }
    public void Render(ReadOnlySpan<float> interleavedSamples, long renderFramePosition)
    {
        RenderCalls++;
        if (FailRender) throw new IOException("Simulated renderer write failed");
    }
    public void Stop() => StopCalls++;
}

/// <summary>
/// Process-wide runtime telemetry is sampled off the audio workers. GC pause time is the
/// CLR-reported aggregate and cannot identify a particular audio callback pause.
/// </summary>
internal sealed class BenchmarkRuntimeProbe : IDisposable
{
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly List<object> _samples = [];
    private readonly int[] _initialCollections = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
    private readonly long _initialAllocated = GC.GetTotalAllocatedBytes(false);
    private readonly TimeSpan _initialPause = GC.GetTotalPauseDuration();
    private TimeSpan _lastPause;
    private double _maxPauseDeltaPerSampleMs;
    private readonly TimeSpan _initialCpu;
    private long _peakWorkingSet;
    private long _peakPrivateBytes;
    private long _peakManagedHeap;
    private int _peakThreads;

    public BenchmarkRuntimeProbe()
    {
        _process.Refresh();
        _initialCpu = _process.TotalProcessorTime;
        _lastPause = _initialPause;
        Capture(TimeSpan.Zero);
    }

    public async Task SampleAsync(CancellationToken cancellationToken,
        Stopwatch stopwatch, int progressIntervalSeconds)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                Capture(stopwatch.Elapsed);
                if (progressIntervalSeconds > 0 &&
                    (int)stopwatch.Elapsed.TotalSeconds % progressIntervalSeconds == 0)
                    Console.WriteLine($"Sanal koşu: {stopwatch.Elapsed.TotalSeconds:0} saniye geçti; fiziksel çıkış ve MIDI kapalı.");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    public object Finish(TimeSpan elapsed)
    {
        Capture(elapsed);
        _process.Refresh();
        return new
        {
            Scope = "This benchmark process only; samples once per second; no per-callback GC-pause attribution",
            GcCollectionsGen0 = GC.CollectionCount(0) - _initialCollections[0],
            GcCollectionsGen1 = GC.CollectionCount(1) - _initialCollections[1],
            GcCollectionsGen2 = GC.CollectionCount(2) - _initialCollections[2],
            ManagedAllocatedBytesDelta = GC.GetTotalAllocatedBytes(false) - _initialAllocated,
            GcTotalPauseMillisecondsDelta = (GC.GetTotalPauseDuration() - _initialPause).TotalMilliseconds,
            MaxGcPauseIncreaseBetweenOneSecondSamplesMilliseconds = _maxPauseDeltaPerSampleMs,
            ProcessCpuSecondsDelta = (_process.TotalProcessorTime - _initialCpu).TotalSeconds,
            PeakWorkingSetBytes = _peakWorkingSet,
            PeakPrivateBytes = _peakPrivateBytes,
            PeakManagedHeapBytes = _peakManagedHeap,
            PeakThreadCount = _peakThreads,
            MemorySamples = _samples
        };
    }

    private void Capture(TimeSpan elapsed)
    {
        _process.Refresh();
        long workingSet = _process.WorkingSet64;
        long privateBytes = _process.PrivateMemorySize64;
        long managedHeap = GC.GetTotalMemory(false);
        TimeSpan pause = GC.GetTotalPauseDuration();
        double pauseDelta = Math.Max(0, (pause - _lastPause).TotalMilliseconds);
        _lastPause = pause;
        _maxPauseDeltaPerSampleMs = Math.Max(_maxPauseDeltaPerSampleMs, pauseDelta);
        int threadCount = _process.Threads.Count;
        _peakWorkingSet = Math.Max(_peakWorkingSet, workingSet);
        _peakPrivateBytes = Math.Max(_peakPrivateBytes, privateBytes);
        _peakManagedHeap = Math.Max(_peakManagedHeap, managedHeap);
        _peakThreads = Math.Max(_peakThreads, threadCount);
        _samples.Add(new
        {
            ElapsedSeconds = elapsed.TotalSeconds,
            WorkingSetBytes = workingSet,
            PrivateBytes = privateBytes,
            ManagedHeapBytes = managedHeap,
            ThreadCount = threadCount,
            GcCollectionsGen0 = GC.CollectionCount(0) - _initialCollections[0],
            GcCollectionsGen1 = GC.CollectionCount(1) - _initialCollections[1],
            GcCollectionsGen2 = GC.CollectionCount(2) - _initialCollections[2],
            GcPauseIncreaseSincePriorSampleMilliseconds = pauseDelta
        });
    }

    public void Dispose() => _process.Dispose();
}
