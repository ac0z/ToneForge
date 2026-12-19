using System.Globalization;
using System.Text.Json;
using ToneForge.Audio;
using ToneForge.Dsp;

if (args.Length > 0)
{
    if (args[0] == "preflight-render-6e")
    {
        await ReadOnlyRenderPreflightCli.RunAsync(args);
        return;
    }
    await CaptureVirtualCli.RunAsync(args);
    return;
}

int passed = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAILED: " + name);
    passed++;
    Console.WriteLine("PASS " + name);
}

static VirtualRealtimeAudioEngine Engine(IAudioMemoryProcessor? processor = null) =>
    new(44100, 2, 4, 2, processor ?? new IdentityProcessor());

float[] a = [0.1f, -0.1f, 0.2f, -0.2f, 0.3f, -0.3f, 0.4f, -0.4f];
var engine = Engine();
var pump = new VirtualCapturePump(engine);
Check(!pump.Feed(a) && engine.State == VirtualAudioEngineState.Disabled &&
    pump.Sink.SamplesConsumed == 0, "disabled virtual session does not consume samples");
engine.StartVirtualSession();
Check(pump.Feed(a.AsSpan(0, 4)) && pump.PendingFrames == 2 && pump.CompleteBlocks == 0 &&
    pump.Sink.SamplesConsumed == 0, "fragmented packet remains in bounded assembler");
Check(pump.Feed(a.AsSpan(4)) && pump.PendingFrames == 0 && pump.CompleteBlocks == 1 &&
    pump.Sink.LastBlock.SequenceEqual(a) && pump.Sink.SamplesConsumed == 8,
    "fragmented float32 frames form one exact virtual DSP block");
Check(pump.RawInputSamples == 8 && Math.Abs(pump.RawInputPeak - 0.4f) < 0.00001f &&
    Math.Abs(pump.RawInputRms - Math.Sqrt(a.Sum(x => (double)x * x) / a.Length)) < 0.0000001,
    "raw input sample count, peak and RMS are measured before DSP");

float[] twoBlocks = [
    0.5f, -0.5f, 0.6f, -0.6f, 0.7f, -0.7f, 0.8f, -0.8f,
    0.11f, -0.11f, 0.12f, -0.12f
];
Check(pump.Feed(twoBlocks) && pump.CompleteBlocks == 2 && pump.PendingFrames == 2 &&
    pump.Sink.LastBlock[0] == 0.5f, "oversized packet splits at fixed block boundary");
Check(pump.Feed([0.13f, -0.13f, 0.14f, -0.14f]) && pump.CompleteBlocks == 3 &&
    pump.PendingFrames == 0 && pump.Sink.LastBlock[0] == 0.11f &&
    pump.Sink.LastBlock[6] == 0.14f, "partial tail joins next packet without reorder");
Check(engine.Snapshot().SubmittedBlocks == 3 && engine.Snapshot().RenderedBlocks == 3 &&
    engine.Snapshot().CaptureQueueOverruns == 0 && engine.Snapshot().OutputUnderruns == 0,
    "virtual path drains each produced block into memory sink");

var tailEngine = Engine();
tailEngine.StartVirtualSession();
var tail = new VirtualCapturePump(tailEngine);
Check(tail.Feed([0.2f, -0.2f]) && tail.PendingFrames == 1 && tail.CompleteBlocks == 0 &&
    tail.Sink.SamplesConsumed == 0 && tail.RawInputSamples == 2,
    "incomplete final frame is reported, counted as raw input and never padded into output");

var malformed = Engine();
malformed.StartVirtualSession();
var malformedPump = new VirtualCapturePump(malformed);
try { malformedPump.Feed([0.1f]); throw new Exception("Odd interleaved sample count accepted"); }
catch (ArgumentException) { Check(malformedPump.CompleteBlocks == 0, "odd channel layout is rejected"); }
try { malformedPump.Feed([0.1f, float.NaN]); throw new Exception("NaN capture accepted"); }
catch (InvalidDataException)
{
    Check(malformed.State == VirtualAudioEngineState.SafeMuted &&
        malformedPump.Sink.SamplesConsumed == 0, "non-finite capture sample latches virtual mute");
}
Check(!malformedPump.Feed(a), "muted pump cannot resume automatically");

var disconnected = Engine();
disconnected.StartVirtualSession();
var disconnectedPump = new VirtualCapturePump(disconnected);
disconnected.DeviceDisconnected();
Check(!disconnectedPump.Feed(a) && disconnected.State == VirtualAudioEngineState.Faulted &&
    disconnectedPump.Sink.SamplesConsumed == 0, "disconnect stops capture feed before virtual sink");

var dspFault = Engine(new ThrowProcessor());
dspFault.StartVirtualSession();
var faultPump = new VirtualCapturePump(dspFault);
Check(!faultPump.Feed(a) && dspFault.State == VirtualAudioEngineState.Faulted &&
    faultPump.Sink.SamplesConsumed == 0, "DSP fault fails closed without virtual output");

var limited = Engine(new AmplifyProcessor(20));
limited.StartVirtualSession();
var limitedPump = new VirtualCapturePump(limited);
Check(limitedPump.Feed(a) && limitedPump.Sink.Peak <= 0.9f &&
    limited.Snapshot().GuardedSamples > 0, "virtual sink receives peak-limited DSP output");

var preflight = new WasapiVirtualCaptureBridge();
try { _ = preflight.RunAsync("", TimeSpan.FromSeconds(5), Engine()); throw new Exception("Blank ID accepted"); }
catch (ArgumentException) { Check(true, "explicit endpoint ID is required before any COM call"); }
try { _ = preflight.RunAsync("no-device", TimeSpan.Zero, Engine()); throw new Exception("Zero duration accepted"); }
catch (ArgumentOutOfRangeException) { Check(true, "finite positive duration is required"); }
try { _ = preflight.RunAsync("no-device", TimeSpan.FromMinutes(6), Engine()); throw new Exception("Duration cap bypassed"); }
catch (ArgumentOutOfRangeException) { Check(true, "five-minute duration cap is enforced"); }
try { _ = preflight.RunAsync("no-device", TimeSpan.FromSeconds(5), engine); throw new Exception("Live engine accepted"); }
catch (InvalidOperationException) { Check(true, "an already active virtual session is rejected"); }
var preCancelled = Engine();
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    try { await preflight.RunAsync("no-device", TimeSpan.FromSeconds(5), preCancelled, cancelled.Token); throw new Exception("Pre-cancelled run accepted"); }
    catch (OperationCanceledException)
    {
        Check(preCancelled.State == VirtualAudioEngineState.SafeMuted,
            "pre-cancelled reservation fails closed before COM discovery or virtual activation");
    }
}
try
{
    await CaptureVirtualCli.RunAsync(["capture-virtual-6d", "--id", "capture-a",
        "--confirm-id", "capture-b", "--seconds", "5", "--out", "unused.json"]);
    throw new Exception("Mismatched confirmation ID accepted");
}
catch (ArgumentException) { Check(true, "CLI requires matching explicit and confirmed endpoint IDs before COM discovery"); }
try
{
    await ReadOnlyRenderPreflightCli.RunAsync(["preflight-render-6e", "--capture-id", "capture-a",
        "--render-id", "render-a", "--confirm-render-id", "render-b", "--out", "unused.json"]);
    throw new Exception("Mismatched render confirmation ID accepted");
}
catch (ArgumentException) { Check(true, "render preflight requires matching explicit and confirmed endpoint IDs before COM discovery"); }

var warmed = Engine();
warmed.StartVirtualSession();
var hotPump = new VirtualCapturePump(warmed);
for (int i = 0; i < 32; i++) hotPump.Feed(a);
long before = GC.GetAllocatedBytesForCurrentThread();
for (int i = 0; i < 1000; i++)
    if (!hotPump.Feed(a)) throw new Exception("Hot pump unexpectedly stopped");
long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
Check(allocated == 0, "1,000 warmed virtual packet transfers allocate zero managed bytes");

var packetProbe = new VirtualCapturePacketProbe(2);
packetProbe.Observe(2, 2, 0x2, 100, [0f, 0f, 0f, 0f]);
packetProbe.Observe(2, 1, 0, 102, [0.25f, -0.25f]);
var firstPackets = packetProbe.InitialPackets();
Check(packetProbe.Packets == 2 && packetProbe.SilentFlagPackets == 1 &&
    packetProbe.NonSilentPackets == 1 && firstPackets.Length == 2 &&
    firstPackets[0].SilentFlag && firstPackets[0].RawPeak == 0 &&
    !firstPackets[1].SilentFlag && firstPackets[1].Frames == 2 &&
    firstPackets[1].AcceptedFrames == 1 && firstPackets[1].RawPeak == 0.25f,
    "silent-flag and non-silent packet counts distinguish flagged silence from digital zeros");
for (int i = 2; i < 20; i++) packetProbe.Observe(1, 1, 0, (ulong)(100 + i), [0f, 0f]);
Check(packetProbe.Packets == 20 && packetProbe.InitialPackets().Length == 16 &&
    packetProbe.InitialPackets()[15].PacketIndex == 15,
    "initial packet diagnostics remain capped at 16 value records");
try { packetProbe.Observe(2, 2, 0, 0, [0f, 0f]); throw new Exception("Malformed packet accepted"); }
catch (ArgumentException) { Check(packetProbe.Packets == 20, "malformed packet does not change probe counters"); }
float[] reusableZeroFrame = [0f, 0f];
long probeBefore = GC.GetAllocatedBytesForCurrentThread();
for (int i = 0; i < 1000; i++) packetProbe.Observe(1, 1, 0, (ulong)i, reusableZeroFrame);
Check(GC.GetAllocatedBytesForCurrentThread() - probeBefore == 0,
    "1,000 warmed packet-flag observations allocate zero managed bytes");

var captureMetadata = new AudioEndpointInfo
{
    Id = "capture-explicit", Name = "Test capture", Direction = "Capture", State = 1,
    SampleRate = 44100, Channels = 2, BitsPerSample = 32, FormatDescription = "IEEE float 32-bit"
};
var renderMetadata = captureMetadata with
{
    Id = "render-explicit", Name = "Test render", Direction = "Render"
};
var renderCandidate = WasapiSharedRenderAdapter.PrepareFromMetadata(captureMetadata, renderMetadata, 441);
Check(renderCandidate.IsPhysical && !renderCandidate.IsStreamInitialized &&
    !renderCandidate.PhysicalRouteVerified && renderCandidate.ActualEndpointBufferFrames is null &&
    renderCandidate.ApiReportedRenderLatencyMilliseconds is null &&
    renderCandidate.CaptureEndpointId == "capture-explicit" &&
    renderCandidate.RenderEndpointId == "render-explicit",
    "read-only WASAPI render preparation never claims a physical stream, route, or latency");
try { renderCandidate.Start(); throw new Exception("Physical renderer start was accepted"); }
catch (InvalidOperationException) { Check(true, "Phase 6E physical renderer Start is fail-closed"); }
try { renderCandidate.Render(new float[882], 0); throw new Exception("Physical renderer accepted audio"); }
catch (InvalidOperationException) { Check(true, "Phase 6E physical renderer Render is fail-closed"); }
try
{
    WasapiSharedRenderAdapter.PrepareFromMetadata(captureMetadata,
        renderMetadata with { SampleRate = 48000 }, 441);
    throw new Exception("Mismatched device rate accepted");
}
catch (NotSupportedException) { Check(true, "render candidate rejects sample-rate mismatch without resampling"); }
try
{
    WasapiSharedRenderAdapter.PrepareFromMetadata(captureMetadata,
        renderMetadata with { Direction = "Capture" }, 441);
    throw new Exception("Wrong output direction accepted");
}
catch (ArgumentException) { Check(true, "render candidate rejects a non-render endpoint"); }
try
{
    WasapiSharedRenderAdapter.PrepareFromMetadata(captureMetadata,
        renderMetadata with { State = 0 }, 441);
    throw new Exception("Inactive output accepted");
}
catch (ArgumentException) { Check(true, "render candidate rejects an inactive endpoint"); }

Console.WriteLine($"BridgeValidation: {passed}/{passed} passed; no physical capture/render/MIDI opened.");

file sealed class IdentityProcessor : IAudioMemoryProcessor
{
    public void Process(Span<float> interleavedSamples, int frames) { }
}

file sealed class ThrowProcessor : IAudioMemoryProcessor
{
    public void Process(Span<float> interleavedSamples, int frames) => throw new IOException("Synthetic DSP failure");
}

file sealed class AmplifyProcessor(float gain) : IAudioMemoryProcessor
{
    public void Process(Span<float> interleavedSamples, int frames)
    {
        for (int i = 0; i < interleavedSamples.Length; i++) interleavedSamples[i] *= gain;
    }
}

file static class ReadOnlyRenderPreflightCli
{
    internal static async Task RunAsync(string[] arguments)
    {
        if (arguments.Length != 9 || arguments[0] != "preflight-render-6e" ||
            arguments[1] != "--capture-id" || arguments[3] != "--render-id" ||
            arguments[5] != "--confirm-render-id" || arguments[7] != "--out")
            throw new ArgumentException("Use: preflight-render-6e --capture-id <exact ID> --render-id <exact ID> --confirm-render-id <same render ID> --out <new.json>");
        string captureId = arguments[2], renderId = arguments[4], confirmId = arguments[6];
        if (string.IsNullOrWhiteSpace(captureId) || string.IsNullOrWhiteSpace(renderId) ||
            !string.Equals(renderId, confirmId, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Explicit capture ID and exactly confirmed render ID are required.");
        string output = Path.GetFullPath(arguments[8]);
        if (!string.Equals(Path.GetExtension(output), ".json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A new .json evidence target is required.");
        if (File.Exists(output)) throw new IOException("Evidence target already exists; nothing will be overwritten.");
        WasapiSharedRenderAdapter candidate = WasapiSharedRenderAdapter.DiscoverCandidate(
            captureId, renderId, blockFrames: 441);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        await using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(file, new
        {
            Schema = "ToneForge.Phase6E.ReadOnlyRenderPreflight.v1",
            RecordedAtUtc = DateTimeOffset.UtcNow,
            Method = "IMMDevice and IAudioClient.GetMixFormat metadata only; no Initialize or Start",
            candidate.CaptureEndpointId,
            candidate.RenderEndpointId,
            candidate.RenderEndpointName,
            candidate.SampleRate,
            candidate.Channels,
            candidate.BlockFrames,
            candidate.MixFormatDescription,
            candidate.RequestedBufferFrames,
            candidate.ActualEndpointBufferFrames,
            candidate.ApiReportedRenderLatencyMilliseconds,
            candidate.IsStreamInitialized,
            candidate.PhysicalRouteVerified,
            PhysicalRenderOpened = false,
            MidiOpened = false,
            Limits = new[]
            {
                "Format/ID metadata match does not verify the audible physical output or feedback topology.",
                "Requested buffer frames are a plan, not an initialized or measured WASAPI buffer.",
                "No render stream, physical latency, user session approval, or full-duplex output was opened."
            }
        }, new JsonSerializerOptions { WriteIndented = true });
        await file.FlushAsync();
        Console.WriteLine($"Read-only render preflight: {output}");
    }
}

file static class CaptureVirtualCli
{
internal static async Task RunAsync(string[] arguments)
{
    if (arguments.Length != 9 || arguments[0] != "capture-virtual-6d" ||
        arguments[1] != "--id" || arguments[3] != "--confirm-id" ||
        arguments[5] != "--seconds" || arguments[7] != "--out")
        throw new ArgumentException("Use: capture-virtual-6d --id <PRIMARY capture ID> --confirm-id <same ID> --seconds <0..5> --out <new.json>");
    string id = arguments[2], confirmId = arguments[4], output = arguments[8];
    if (string.IsNullOrWhiteSpace(id) || !string.Equals(id, confirmId, StringComparison.OrdinalIgnoreCase))
        throw new ArgumentException("The selected and confirmed capture endpoint IDs must match exactly.");
    if (!double.TryParse(arguments[6], NumberStyles.Float, CultureInfo.InvariantCulture,
            out double seconds) || !double.IsFinite(seconds) || seconds <= 0 || seconds > 5)
        throw new ArgumentOutOfRangeException(nameof(arguments), "The physical capture is limited to five seconds.");
    if (!string.Equals(Path.GetExtension(output), ".json", StringComparison.OrdinalIgnoreCase))
        throw new ArgumentException("The evidence target must be a new .json file.");
    string fullOutput = Path.GetFullPath(output);
    if (File.Exists(fullOutput)) throw new IOException("Evidence target already exists; nothing will be overwritten.");
    AudioEndpointInfo endpoint = WasapiEndpointCatalog.GetCaptureEndpoints()
        .FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException("The selected ID is not an active capture endpoint.");
    if (!endpoint.Name.StartsWith("PRIMARY", StringComparison.OrdinalIgnoreCase) ||
        !endpoint.Name.Contains("KATANA", StringComparison.OrdinalIgnoreCase) ||
        endpoint.SampleRate != 44100 || endpoint.Channels != 2 || endpoint.BitsPerSample != 32 ||
        !endpoint.FormatDescription.Contains("float", StringComparison.OrdinalIgnoreCase))
        throw new NotSupportedException("This experiment requires the confirmed KATANA PRIMARY 44.1 kHz stereo float32 capture endpoint.");

    // Warm a disposable six-effect chain before capture, then use a fresh chain in the engine.
    // Both run entirely in memory; no sound reaches a render endpoint.
    var warmProcessor = new SixEffectBridgeProcessor(44100, 2, 441);
    float[] warm = new float[882];
    for (int pass = 0; pass < 512; pass++)
    {
        for (int frame = 0; frame < 441; frame++)
        {
            float sample = frame == 0 && pass % 16 == 0 ? 0.6f :
                0.12f * MathF.Sin(2 * MathF.PI * (frame + pass * 441) * 440 / 44100);
            warm[frame * 2] = sample;
            warm[frame * 2 + 1] = sample;
        }
        warmProcessor.Process(warm, 441);
    }
    var engine = new VirtualRealtimeAudioEngine(44100, 2, 441, 8,
        new SixEffectBridgeProcessor(44100, 2, 441));
    // Reserve the new evidence path before opening a capture stream. This caller thread owns
    // the file; the capture worker never performs WAV or JSON I/O.
    Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);
    await using var file = new FileStream(fullOutput, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    DateTimeOffset started = DateTimeOffset.UtcNow;
    object report;
    try
    {
        VirtualCaptureBridgeResult result = await new WasapiVirtualCaptureBridge()
            .RunAsync(id, TimeSpan.FromSeconds(seconds), engine);
        report = new
        {
            Schema = "ToneForge.Phase6D.CaptureVirtual.v1",
            Method = "Explicit KATANA PRIMARY shared WASAPI capture, six software DSP effects, virtual memory sink only",
            StartedAtUtc = started,
            EndedAtUtc = DateTimeOffset.UtcNow,
            RequestedSeconds = seconds,
            ConfirmedEndpointId = confirmId,
            PhysicalRenderOpened = false,
            MidiOpened = false,
            WavWritten = false,
            SafetyControllerIntegration = "not integrated; no LiveActive claim",
            Result = result,
            Limits = new[]
            {
                "The capture worker polls WASAPI; this is not an event-driven callback.",
                "DSP and virtual sink run on the capture worker; queue/frame times are synthetic, not physical round-trip latency.",
                "The device input is not sample-synchronous with any separate endpoint.",
                "No physical render, speakers, MIDI, WAV file, or firmware/preset writes were opened."
            }
        };
    }
    catch (Exception ex)
    {
        report = new
        {
            Schema = "ToneForge.Phase6D.CaptureVirtual.v1",
            StartedAtUtc = started,
            EndedAtUtc = DateTimeOffset.UtcNow,
            RequestedSeconds = seconds,
            ConfirmedEndpointId = confirmId,
            PhysicalRenderOpened = false,
            MidiOpened = false,
            WavWritten = false,
            SafetyControllerIntegration = "not integrated; no LiveActive claim",
            Error = new { Type = ex.GetType().FullName, ex.Message, HResult = $"0x{ex.HResult:X8}" },
            PartialCapture = new
            {
                FramesReceived = ex.Data["FramesReceived"],
                PacketsReceived = ex.Data["PacketsReceived"],
                RawInputSamples = ex.Data["RawInputSamples"],
                RawInputPeak = ex.Data["RawInputPeak"],
                RawInputRms = ex.Data["RawInputRms"],
                FirstPacketDiscontinuities = ex.Data["FirstPacketDiscontinuities"],
                LaterPacketDiscontinuities = ex.Data["LaterPacketDiscontinuities"],
                DevicePositionGapPackets = ex.Data["DevicePositionGapPackets"],
                SilentFlagPackets = ex.Data["SilentFlagPackets"],
                NonSilentPackets = ex.Data["NonSilentPackets"],
                InitialPackets = ex.Data["InitialPackets"]
            },
            VirtualEngine = engine.Snapshot()
        };
        Environment.ExitCode = 1;
    }
    await JsonSerializer.SerializeAsync(file, report, new JsonSerializerOptions { WriteIndented = true });
    await file.FlushAsync();
    Console.WriteLine($"Capture-only virtual evidence: {fullOutput}");
}
}

file sealed class SixEffectBridgeProcessor : IAudioMemoryProcessor
{
    private readonly DspChain _chain;

    public SixEffectBridgeProcessor(int sampleRate, int channels, int blockFrames)
    {
        _chain = new DspChain(sampleRate, channels, blockFrames);
        foreach (string type in DspEffectFactory.SupportedTypeIds)
            _chain.Add(DspEffectFactory.Create(type));
    }

    public void Process(Span<float> interleavedSamples, int frames) =>
        _chain.Process(interleavedSamples, frames);
}
