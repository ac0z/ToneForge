using ToneForge.Audio;

int passed = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new Exception(description);
    passed++;
}

void MustReject(Action action, string description)
{
    try { action(); }
    catch (ArgumentException) { passed++; return; }
    catch (InvalidOperationException) { passed++; return; }
    throw new Exception(description);
}

static LiveOutputRoute VirtualRoute() =>
    new("capture-explicit", "virtual-memory-sink", LiveOutputTargetKind.VirtualMemory,
        44100, 2, 441);
static VirtualRouteVerification Verified() => new(true, true, true, true);
static VirtualBenchmarkEvidence Benchmark() =>
    new(TimeSpan.FromMinutes(5), 30000, 0, 0, 0, true);

var safety = new LiveOutputSafetyController();
Check(safety.State == LiveOutputSafetyState.Disabled, "startup state must be disabled");
Check(safety.MuteRequested, "startup must be muted");
Check(!safety.MayEmitVirtualAudio && !safety.MayEmitPhysicalAudio,
    "startup cannot emit audio");
MustReject(() => safety.ArmVirtualSession(true), "cannot arm before benchmark");
MustReject(() => safety.Discover(new("", "virtual", LiveOutputTargetKind.VirtualMemory,
    44100, 2, 441)), "missing capture identity must fail");
MustReject(() => safety.Discover(new("capture", "virtual", LiveOutputTargetKind.VirtualMemory,
    44100, 2, 50000)), "invalid block size must fail");

safety.Discover(VirtualRoute());
Check(safety.State == LiveOutputSafetyState.DeviceDiscovered, "discovered state");
Check(!safety.MayEmitVirtualAudio, "discovery must stay silent");
safety.MarkRoutingUnverified("channel route unknown");
Check(safety.State == LiveOutputSafetyState.RoutingUnverified, "unverified state");
safety.VerifyVirtualRoute(new(true, false, true, true));
Check(safety.State == LiveOutputSafetyState.RoutingUnverified,
    "incomplete route must stay unverified");
MustReject(() => safety.RecordVirtualBenchmark(Benchmark()),
    "unverified route cannot pass benchmark");
safety.VerifyVirtualRoute(Verified());
Check(safety.State == LiveOutputSafetyState.RoutingVerified, "verified virtual route");
MustReject(() => safety.RecordVirtualBenchmark(Benchmark() with { SimulatedDuration = TimeSpan.FromSeconds(299) }),
    "short benchmark must fail");
MustReject(() => safety.RecordVirtualBenchmark(Benchmark() with { BlocksProcessed = 1 }),
    "claimed five-minute duration without enough audio blocks must fail");
MustReject(() => safety.RecordVirtualBenchmark(Benchmark() with { QueueOverruns = 1 }),
    "queue overrun must fail benchmark gate");
MustReject(() => safety.RecordVirtualBenchmark(Benchmark() with { DeadlineMisses = 1 }),
    "deadline miss must fail benchmark gate");
MustReject(() => safety.RecordVirtualBenchmark(Benchmark() with { NonFiniteOutputs = 1 }),
    "nonfinite sample must fail benchmark gate");
MustReject(() => safety.RecordVirtualBenchmark(Benchmark() with { MuteVerified = false }),
    "unverified mute must fail benchmark gate");
safety.RecordVirtualBenchmark(Benchmark());
Check(safety.State == LiveOutputSafetyState.BenchmarkReady, "benchmark ready");
MustReject(() => safety.ArmVirtualSession(false), "explicit action required");
safety.ArmVirtualSession(true);
Check(safety.State == LiveOutputSafetyState.UserArmed && !safety.MayEmitVirtualAudio,
    "armed remains muted");
safety.ActivateVirtualSession();
Check(safety.State == LiveOutputSafetyState.LiveActive && safety.MayEmitVirtualAudio,
    "only virtual memory sink can activate");
Check(!safety.MayEmitPhysicalAudio, "physical audio stays impossible");
safety.RequestEmergencyMute();
Check(safety.MuteRequested && !safety.MayEmitVirtualAudio,
    "callback mute latch immediately blocks output");
safety.ReconcileEmergencyMute("user emergency stop");
Check(safety.State == LiveOutputSafetyState.SafeMuted,
    "control thread logs safe-muted state");
MustReject(safety.ActivateVirtualSession, "mute cannot auto-restart");
Check(safety.Transitions.Count == 7 &&
    safety.Transitions[^1].From == LiveOutputSafetyState.LiveActive &&
    safety.Transitions[^1].To == LiveOutputSafetyState.SafeMuted &&
    safety.Transitions.All(t => !string.IsNullOrWhiteSpace(t.Reason) && t.AtUtc != default),
    "all transitions logged with reasons");

safety.ResetToDisabled("new session required");
Check(safety.State == LiveOutputSafetyState.Disabled && safety.Route is null &&
    !safety.MayEmitVirtualAudio, "reset discards old route and approval");
var physical = new LiveOutputRoute("capture", "render", LiveOutputTargetKind.PhysicalEndpoint,
    44100, 2, 441);
safety.Discover(physical);
Check(safety.State == LiveOutputSafetyState.DeviceDiscovered && !safety.MayEmitPhysicalAudio,
    "physical endpoint discovery is read only");
MustReject(() => safety.VerifyVirtualRoute(Verified()),
    "physical endpoint cannot pass virtual verification");
Check(safety.State == LiveOutputSafetyState.DeviceDiscovered,
    "physical route remains unverified");
safety.ReportDeviceLoss("unplugged");
Check(safety.State == LiveOutputSafetyState.SafeMuted && safety.MuteRequested,
    "device loss safely mutes");
safety.ReportFault("unexpected stream error");
Check(safety.State == LiveOutputSafetyState.Faulted && !safety.MayEmitPhysicalAudio,
    "fault stays silent");
MustReject(() => safety.Discover(VirtualRoute()), "fault requires explicit reset");
safety.ResetToDisabled("manual recovery");
Check(safety.State == LiveOutputSafetyState.Disabled && safety.MuteRequested,
    "fault recovery is disabled and muted");

// A mute request arriving just before activation must not be cleared by activation.
var raced = new LiveOutputSafetyController();
raced.Discover(VirtualRoute());
raced.VerifyVirtualRoute(Verified());
raced.RecordVirtualBenchmark(Benchmark());
raced.ArmVirtualSession(true);
raced.RequestEmergencyMute();
MustReject(raced.ActivateVirtualSession, "emergency latch must survive activation");
Check(!raced.MayEmitVirtualAudio && raced.MuteRequested,
    "emergency mute wins over a pending start");
raced.ReconcileEmergencyMute("pre-start emergency mute");
Check(raced.State == LiveOutputSafetyState.SafeMuted,
    "pre-start mute is recorded");

// Phase 6E: the last sample gate runs in the render path; all unarmed routes are silent.
float[] loud = Enumerable.Repeat(4f, 882).ToArray();
float[] output = Enumerable.Repeat(9f, 882).ToArray();
Check(!DenyAllAudioOutputGate.Instance.Filter(loud, output) && output.All(x => x == 0),
    "default output gate must zero every sample");
Check(!DenyAllAudioOutputGate.Instance.MayTargetPhysicalEndpoint,
    "default gate cannot target physical output");
MustReject(() => new VirtualOutputSafetyGate(safety, physical),
    "physical route cannot bind to virtual safety gate");

static (LiveOutputSafetyController Controller, VirtualOutputSafetyGate Gate) ReadyGate()
{
    var controller = new LiveOutputSafetyController();
    var route = VirtualRoute();
    controller.Discover(route);
    var gate = new VirtualOutputSafetyGate(controller, route);
    controller.VerifyVirtualRoute(Verified());
    controller.RecordVirtualBenchmark(Benchmark());
    controller.ArmVirtualSession(true);
    controller.ActivateVirtualSession();
    return (controller, gate);
}

var notReady = new LiveOutputSafetyController();
var notReadyRoute = VirtualRoute();
notReady.Discover(notReadyRoute);
var notReadyGate = new VirtualOutputSafetyGate(notReady, notReadyRoute);
Array.Fill(output, 9f);
Check(!notReadyGate.Filter(loud, output) && output.All(x => x == 0),
    "discovered but unverified route must stay silent");

var (rampController, rampGate) = ReadyGate();
var one = Enumerable.Repeat(1f, 882).ToArray();
Array.Fill(output, 9f);
Check(rampGate.Filter(one, output) && output[0] > 0 &&
    output[0] < output[^1] && output[^1] <= VirtualOutputSafetyGate.MaximumGain,
    "verified virtual session must ramp from zero and remain gain-limited");
Check(!rampGate.MayTargetPhysicalEndpoint && rampGate.CurrentGain <= VirtualOutputSafetyGate.MaximumGain,
    "an active virtual gate cannot grant physical output");
Check(rampGate.Filter(loud, output) && output.Max() == VirtualOutputSafetyGate.OutputCeiling &&
    output.Min() >= -VirtualOutputSafetyGate.OutputCeiling,
    "finite over-range values must be hard limited");
rampGate.EmergencyMute();
Array.Fill(output, 9f);
Check(!rampGate.Filter(one, output) && output.All(x => x == 0),
    "emergency mute must zero the entire next block");
rampGate.ReconcileOnControlThread();
Check(rampController.State == LiveOutputSafetyState.SafeMuted,
    "emergency mute must be reconciled after worker stops");

var (disconnectController, disconnectGate) = ReadyGate();
disconnectGate.NotifyDeviceDisconnected();
Check(!disconnectGate.Filter(one, output) && output.All(x => x == 0),
    "device loss must immediately silence the block");
disconnectGate.ReconcileOnControlThread();
Check(disconnectController.State == LiveOutputSafetyState.SafeMuted,
    "device loss must be recorded on control thread");

var (faultController, faultGate) = ReadyGate();
var malformed = one.ToArray();
malformed[11] = float.NaN;
Array.Fill(output, 9f);
Check(!faultGate.Filter(malformed, output) && output.All(x => x == 0),
    "a non-finite sample must fail closed and clear partial output");
faultGate.ReconcileOnControlThread();
Check(faultController.State == LiveOutputSafetyState.Faulted,
    "non-finite output must fault the route");

var (startupController, startupGate) = ReadyGate();
startupGate.NotifyFault("renderer startup failed");
Array.Fill(output, 9f);
Check(!startupGate.Filter(one, output) && output.All(x => x == 0),
    "renderer startup failure must silence output");
startupGate.ReconcileOnControlThread();
Check(startupController.State == LiveOutputSafetyState.Faulted,
    "renderer startup failure must be recorded");

var (oldController, oldGate) = ReadyGate();
oldController.ResetToDisabled("change route");
oldController.Discover(VirtualRoute());
oldController.VerifyVirtualRoute(Verified());
oldController.RecordVirtualBenchmark(Benchmark());
oldController.ArmVirtualSession(true);
oldController.ActivateVirtualSession();
Array.Fill(output, 9f);
Check(!oldGate.Filter(one, output) && output.All(x => x == 0),
    "old session gate cannot reopen even when endpoint identities repeat");
Check(new VirtualOutputSafetyGate(oldController, VirtualRoute()).Filter(one, output),
    "new explicit session can create a fresh virtual-only gate");

var (levelController, levelGate) = ReadyGate();
int highBlocks = 0;
while (levelGate.Filter(one, output)) highBlocks++;
Check(highBlocks >= 1 && output.All(x => x == 0),
    "sustained near-full-scale input must trip conservative level guard");
levelGate.ReconcileOnControlThread();
Check(levelController.State == LiveOutputSafetyState.Faulted,
    "level guard must require explicit fault recovery");

var (formatController, formatGate) = ReadyGate();
Array.Fill(output, 9f);
Check(!formatGate.Filter(one.AsSpan(0, 2), output.AsSpan()) && output.All(x => x == 0),
    "a format length mismatch must be silent");
formatGate.ReconcileOnControlThread();
Check(formatController.State == LiveOutputSafetyState.Faulted,
    "a malformed block must fault the route");
var (overlapController, overlapGate) = ReadyGate();
var alias = one.ToArray();
Check(!overlapGate.Filter(alias, alias) && alias.All(x => x == 0),
    "an aliased block must be silent");
overlapGate.ReconcileOnControlThread();
Check(overlapController.State == LiveOutputSafetyState.Faulted,
    "an aliased block must fault the route");

// Prove the gate is on the full-duplex engine's only renderer path.
var blockedRenderer = new SimulatedAudioBlockRenderer(44100, 2, 441);
var blockedEngine = new FullDuplexAudioEngine(44100, 2, 441, 4,
    new PassThroughProcessor(), blockedRenderer);
blockedEngine.StartVirtual();
Check(blockedEngine.SubmitCapture(one, 0) && blockedEngine.ProcessNext(0),
    "default-disabled engine can process a virtual block internally");
Check(!blockedEngine.RenderNext(0) && blockedRenderer.BlocksRendered == 0 &&
    blockedEngine.State == FullDuplexEngineState.SafeMuted,
    "default safety gate must prevent the block reaching the renderer");
blockedEngine.StopQuiescent();

var (integratedController, integratedGate) = ReadyGate();
var allowedRenderer = new SimulatedAudioBlockRenderer(44100, 2, 441);
var allowedEngine = new FullDuplexAudioEngine(44100, 2, 441, 4,
    new PassThroughProcessor(), allowedRenderer, integratedGate);
allowedEngine.StartVirtual();
Check(allowedEngine.SubmitCapture(one, 0) && allowedEngine.ProcessNext(0) &&
    allowedEngine.RenderNext(0) && allowedRenderer.BlocksRendered == 1 &&
    allowedRenderer.Peak <= VirtualOutputSafetyGate.OutputCeiling,
    "active virtual route must pass only ramped and limited samples");
allowedEngine.EmergencyMute();
Check(allowedEngine.State == FullDuplexEngineState.SafeMuted &&
    !allowedEngine.RenderNext(441) && allowedRenderer.BlocksRendered == 1,
    "engine emergency mute must stop future renderer calls");
integratedGate.ReconcileOnControlThread();
Check(integratedController.State == LiveOutputSafetyState.SafeMuted,
    "engine mute must reach the bound controller");
allowedEngine.StopQuiescent();

var physicalSpy = new PhysicalSpyRenderer();
var physicalEngine = new FullDuplexAudioEngine(44100, 2, 441, 4,
    new PassThroughProcessor(), physicalSpy);
MustReject(physicalEngine.StartVirtual,
    "physical renderer must be rejected before any startup call");
Check(!physicalSpy.StartCalled && !physicalSpy.RenderCalled,
    "physical startup and render methods must never be invoked");

var (preReleaseController, preReleaseGate) = ReadyGate();
var preReleaseDriver = new FenceProbeDriver();
var preReleasePump = new WasapiRenderPump(preReleaseDriver, VirtualRoute().OutputId,
    44100, 2, 441, preReleaseGate);
preReleasePump.Start();
var preReleaseFence = preReleasePump.SubmissionFence;
preReleaseController.BindRenderPump(preReleasePump, VirtualRoute(),
    preReleaseController.SessionGeneration);
long staleEpoch = preReleaseFence.Epoch;
Check(preReleaseController.RequestEmergencyMuteAndDrainRender("pre-release stop") &&
    preReleaseFence.IsRevoked && preReleasePump.State == RenderPumpState.SafeMuted &&
    preReleaseController.State == LiveOutputSafetyState.SafeMuted,
    "controller stop revokes the bound pump and its virtual handoff before release");
var silentDriver = new FenceProbeDriver();
Check(!preReleaseFence.Release(silentDriver, preReleaseGate, 441, true, staleEpoch) &&
    silentDriver.LastReleaseFrames == 0,
    "an invalidated session can only discard its acquired buffer");
preReleasePump.StopOnOwnerThread();

var (wrongEndpointController, wrongEndpointGate) = ReadyGate();
var wrongEndpointDriver = new FenceProbeDriver { EndpointId = "wrong-virtual-output" };
var wrongEndpointPump = new WasapiRenderPump(wrongEndpointDriver,
    wrongEndpointDriver.EndpointId, 44100, 2, 441, wrongEndpointGate);
wrongEndpointPump.Start();
MustReject(() => wrongEndpointController.BindRenderPump(wrongEndpointPump,
    VirtualRoute(), wrongEndpointController.SessionGeneration),
    "a running pump for a different output ID must not bind to the selected route");
Check(wrongEndpointController.State == LiveOutputSafetyState.LiveActive &&
    !wrongEndpointPump.SubmissionFence.IsRevoked,
    "a rejected endpoint binding must not silently arm or revoke the wrong pump");
wrongEndpointPump.StopOnOwnerThread();

var (resetController, resetGate) = ReadyGate();
var resetDriver = new FenceProbeDriver();
var resetPump = new WasapiRenderPump(resetDriver, VirtualRoute().OutputId,
    44100, 2, 441, resetGate);
resetPump.Start();
resetController.BindRenderPump(resetPump, VirtualRoute(), resetController.SessionGeneration);
resetController.ResetToDisabled("explicit reset of attached pump");
Check(resetController.State == LiveOutputSafetyState.Disabled &&
    resetPump.State == RenderPumpState.SafeMuted && resetPump.SubmissionFence.IsRevoked,
    "reset must revoke and safe-mute the attached old pump");
Check(!resetPump.TryRender(new float[441 * 2], 0) && resetDriver.StopCalls == 0,
    "reset must prevent new samples without calling COM Stop on the control thread");
resetPump.StopOnOwnerThread();
Check(resetDriver.StopCalls == 1,
    "the render owner must perform the eventual driver Stop");

var (inFlightController, inFlightGate) = ReadyGate();
var inFlightDriverOwner = new FenceProbeDriver();
var inFlightPump = new WasapiRenderPump(inFlightDriverOwner,
    VirtualRoute().OutputId, 44100, 2, 441, inFlightGate);
inFlightPump.Start();
var inFlightFence = inFlightPump.SubmissionFence;
inFlightController.BindRenderPump(inFlightPump, VirtualRoute(),
    inFlightController.SessionGeneration);
var inFlightDriver = new FenceProbeDriver { WaitDuringRelease = true };
long inFlightEpoch = inFlightFence.Epoch;
Task<bool> oldRelease = Task.Run(() =>
    inFlightFence.Release(inFlightDriver, inFlightGate, 441, true, inFlightEpoch));
Check(inFlightDriver.Entered.Wait(TimeSpan.FromSeconds(3)),
    "fake release entered before the concurrent mute request");
Task<bool> drain = Task.Run(() =>
    inFlightController.RequestEmergencyMuteAndDrainRender("concurrent stop"));
Check(SpinWait.SpinUntil(() => inFlightController.MuteRequested, TimeSpan.FromSeconds(3)) &&
    !drain.IsCompleted,
    "control stop latches mute immediately but waits for a prior delivery to finish");
inFlightDriver.Continue.Set();
Check(Task.WaitAll([oldRelease, drain], TimeSpan.FromSeconds(3)) &&
    oldRelease.Result && drain.Result && inFlightFence.IsRevoked &&
    inFlightPump.State == RenderPumpState.SafeMuted,
    "a release committed before mute is ordered before the completed stop barrier");
Check(!inFlightFence.Release(inFlightDriver, inFlightGate, 441, true, inFlightEpoch) &&
    inFlightDriver.LastReleaseFrames == 0 &&
    inFlightController.State == LiveOutputSafetyState.SafeMuted,
    "no new nonzero buffer is delivered after the control stop returns");
inFlightPump.StopOnOwnerThread();
inFlightController.ResetToDisabled("explicit new session");
inFlightController.Discover(VirtualRoute());
inFlightController.VerifyVirtualRoute(Verified());
inFlightController.RecordVirtualBenchmark(Benchmark());
inFlightController.ArmVirtualSession(true);
inFlightController.ActivateVirtualSession();
MustReject(() => inFlightController.BindRenderPump(inFlightPump,
    VirtualRoute(), inFlightController.SessionGeneration),
    "a revoked old pump cannot attach to a reset session");

Console.WriteLine($"Live safety validation passed: {passed} checks; no physical audio stream opened.");

internal sealed class PassThroughProcessor : IAudioMemoryProcessor
{
    public void Process(Span<float> interleavedSamples, int frames) { }
}

internal sealed class PhysicalSpyRenderer : IAudioBlockRenderer
{
    public int SampleRate => 44100;
    public int Channels => 2;
    public int BlockFrames => 441;
    public bool IsPhysical => true;
    public bool StartCalled { get; private set; }
    public bool RenderCalled { get; private set; }
    public void Start() => StartCalled = true;
    public void Render(ReadOnlySpan<float> interleavedSamples, long renderFramePosition) =>
        RenderCalled = true;
    public void Stop() { }
}

internal sealed class FenceProbeDriver : ISharedRenderDriver
{
    public bool IsHardware => false;
    public string EndpointId { get; init; } = "virtual-memory-sink";
    public int SampleRate => 44100;
    public int Channels => 2;
    public int BufferFrames => 882;
    public bool WaitDuringRelease { get; init; }
    public ManualResetEventSlim Entered { get; } = new(false);
    public ManualResetEventSlim Continue { get; } = new(false);
    public int LastReleaseFrames { get; private set; } = -1;
    public int StopCalls { get; private set; }
    public void Start() { }
    public int GetCurrentPadding() => 0;
    public IntPtr GetBuffer(int frames) => throw new NotSupportedException();
    public void ReleaseBuffer(int framesWritten, uint flags)
    {
        Entered.Set();
        if (WaitDuringRelease && !Continue.Wait(TimeSpan.FromSeconds(3)))
            throw new TimeoutException("Fake release barrier timed out.");
        LastReleaseFrames = framesWritten;
    }
    public void Stop() => StopCalls++;
}
