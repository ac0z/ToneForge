using System.Diagnostics;
using System.Runtime.InteropServices;
using ToneForge.Audio;

const string Endpoint = "{render-test-exact}";
const int Rate = 44100;
const int Channels = 2;
const int Frames = 4;
int checks = 0;

void Check(string name, Action test)
{
    test();
    checks++;
    Console.WriteLine($"PASS {name}");
}

void Require(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

void Throws<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}.");
}

WasapiRenderPump NewPump(FakeDriver driver, FakeGate? gate = null,
    Action? beforeDeliveryFence = null) =>
    new(driver, Endpoint, Rate, Channels, Frames, gate ?? new FakeGate(), beforeDeliveryFence);

float[] Input(float sample = 0.5f) => Enumerable.Repeat(sample, Frames * Channels).ToArray();

Check("explicit endpoint required", () =>
{
    using var driver = new FakeDriver();
    Throws<ArgumentException>(() => new WasapiRenderPump(driver, "", Rate, Channels, Frames, new FakeGate()));
    Throws<ArgumentException>(() => new WasapiRenderPump(driver, "different", Rate, Channels, Frames, new FakeGate()));
});
Check("exact format and bounded buffer required", () =>
{
    using var driver = new FakeDriver { BufferFrames = 2 };
    Throws<NotSupportedException>(() => NewPump(driver));
    driver.BufferFrames = 16;
    Throws<NotSupportedException>(() => new WasapiRenderPump(driver, Endpoint, 48000, Channels, Frames, new FakeGate()));
});
Check("physical driver rejected before Start", () =>
{
    using var driver = new FakeDriver { IsHardware = true };
    Throws<InvalidOperationException>(() => NewPump(driver));
    Require(driver.StartCalls == 0, "Physical Start was called.");
});
Check("native stream opener requires an unavailable physical authorization capability", () =>
{
    Require(typeof(PhysicalRenderAuthorization).GetConstructors().Length == 0,
        "Physical render capability unexpectedly has a public constructor.");
    Throws<ArgumentNullException>(() => WasapiNativeRenderDriver.OpenExplicitOnRenderThread(
        Endpoint, Rate, Channels, null!));
});
Check("physical safety gate rejected", () =>
{
    using var driver = new FakeDriver();
    Throws<InvalidOperationException>(() => NewPump(driver, new FakeGate { MayTargetPhysicalEndpoint = true }));
});
Check("single gated float32 block writes and pairs buffer calls", () =>
{
    using var driver = new FakeDriver();
    var pump = NewPump(driver);
    pump.Start();
    Require(pump.TryRender(Input(), 0), "Render failed.");
    Require(driver.GetBufferCalls == 1 && driver.ReleaseCalls == 1 && driver.LastReleaseFrames == Frames, "Unpaired buffer calls.");
    Require(driver.LastWritten.All(x => Math.Abs(x - 0.05f) < 0.00001), "Ungated sample escaped.");
    Require(pump.BlocksWritten == 1, "Block count mismatch.");
    pump.StopOnOwnerThread();
    Require(driver.StopCalls == 1 && pump.State == RenderPumpState.Stopped, "Stop failed.");
});
Check("sequential frame positions remain monotonic", () =>
{
    using var driver = new FakeDriver();
    var pump = NewPump(driver);
    pump.Start();
    Require(pump.TryRender(Input(), 0), "First render failed.");
    driver.Padding = 4;
    Require(pump.TryRender(Input(), Frames), "Second render failed.");
    Require(pump.BlocksWritten == 2 && driver.ReleaseCalls == 2, "Second render absent.");
    pump.StopOnOwnerThread();
});
Check("full buffer causes bounded backpressure and no GetBuffer", () =>
{
    using var driver = new FakeDriver { Padding = 14 };
    var pump = NewPump(driver);
    pump.Start();
    Require(!pump.TryRender(Input(), 0), "Full buffer accepted.");
    Require(driver.GetBufferCalls == 0 && pump.BufferFullBlocks == 1 && pump.State == RenderPumpState.Running,
        "Backpressure handling failed.");
    driver.Padding = 4;
    Require(pump.TryRender(Input(), 0), "Pending block could not be retried.");
    pump.StopOnOwnerThread();
});
Check("drained queue after prior output faults conservatively", () =>
{
    using var driver = new FakeDriver();
    var pump = NewPump(driver);
    pump.Start();
    Require(pump.TryRender(Input(), 0), "First render failed.");
    driver.Padding = 0;
    Require(!pump.TryRender(Input(), Frames) && pump.State == RenderPumpState.Faulted,
        "Possible underrun was not trapped.");
    Require(driver.GetBufferCalls == 1, "New buffer obtained after underrun.");
    pump.StopOnOwnerThread();
});
Check("invalid padding faults before GetBuffer", () =>
{
    using var driver = new FakeDriver { Padding = 17 };
    var pump = NewPump(driver);
    pump.Start();
    Require(!pump.TryRender(Input(), 0) && pump.State == RenderPumpState.Faulted, "Invalid padding accepted.");
    Require(driver.GetBufferCalls == 0, "Buffer obtained after invalid padding.");
    pump.StopOnOwnerThread();
});
Check("gate denial stops before buffer acquisition", () =>
{
    using var driver = new FakeDriver();
    var gate = new FakeGate { Permit = false };
    var pump = NewPump(driver, gate);
    pump.Start();
    Require(!pump.TryRender(Input(), 0) && pump.State == RenderPumpState.SafeMuted,
        "Gate denial failed.");
    Require(driver.GetBufferCalls == 0 && gate.MuteCalls > 0, "Denied block reached buffer.");
    pump.StopOnOwnerThread();
});
Check("gate refusal after Filter stops before buffer", () =>
{
    using var driver = new FakeDriver();
    var gate = new FakeGate { PermitThroughCheck = 0 };
    var pump = NewPump(driver, gate);
    pump.Start();
    Require(!pump.TryRender(Input(), 0), "Permission loss accepted.");
    Require(driver.GetBufferCalls == 0, "Buffer acquired without permission.");
    pump.StopOnOwnerThread();
});
Check("nonfinite output faults before buffer", () =>
{
    using var driver = new FakeDriver();
    var pump = NewPump(driver, new FakeGate { BadOutput = float.NaN });
    pump.Start();
    Require(!pump.TryRender(Input(), 0) && pump.State == RenderPumpState.Faulted,
        "Nonfinite output accepted.");
    Require(driver.GetBufferCalls == 0, "Invalid sample reached buffer.");
    pump.StopOnOwnerThread();
});
Check("output above 0.25 ceiling faults before buffer", () =>
{
    using var driver = new FakeDriver();
    var pump = NewPump(driver, new FakeGate { BadOutput = 0.26f });
    pump.Start();
    Require(!pump.TryRender(Input(), 0) && pump.State == RenderPumpState.Faulted,
        "Excessive sample accepted.");
    Require(driver.GetBufferCalls == 0, "Excessive sample reached buffer.");
    pump.StopOnOwnerThread();
});
Check("incorrect frame position faults", () =>
{
    using var driver = new FakeDriver();
    var pump = NewPump(driver);
    pump.Start();
    Require(!pump.TryRender(Input(), 1) && pump.State == RenderPumpState.Faulted,
        "Unexpected frame position accepted.");
    pump.StopOnOwnerThread();
});
Check("short block faults", () =>
{
    using var driver = new FakeDriver();
    var pump = NewPump(driver);
    pump.Start();
    Require(!pump.TryRender(new float[Frames * Channels - 1], 0) && pump.State == RenderPumpState.Faulted,
        "Short block accepted.");
    pump.StopOnOwnerThread();
});
Check("GetBuffer error never triggers unmatched ReleaseBuffer", () =>
{
    using var driver = new FakeDriver { ThrowOnGetBuffer = true };
    var pump = NewPump(driver);
    pump.Start();
    Require(!pump.TryRender(Input(), 0) && pump.State == RenderPumpState.Faulted, "GetBuffer error ignored.");
    Require(driver.ReleaseCalls == 0, "ReleaseBuffer called without acquisition.");
    pump.StopOnOwnerThread();
});
Check("null acquired buffer is released with zero frames", () =>
{
    using var driver = new FakeDriver { NullBuffer = true };
    var pump = NewPump(driver);
    pump.Start();
    Require(!pump.TryRender(Input(), 0) && pump.State == RenderPumpState.Faulted, "Null buffer accepted.");
    Require(driver.ReleaseCalls == 1 && driver.LastReleaseFrames == 0, "Acquired buffer not discarded.");
    pump.StopOnOwnerThread();
});
Check("ReleaseBuffer failure faults and prevents new writes", () =>
{
    using var driver = new FakeDriver { ThrowOnRelease = true };
    var pump = NewPump(driver);
    pump.Start();
    Require(!pump.TryRender(Input(), 0) && pump.State == RenderPumpState.Faulted,
        "ReleaseBuffer error ignored.");
    Require(!pump.TryRender(Input(), 0) && driver.GetBufferCalls == 1, "Write continued after release error.");
    pump.StopOnOwnerThread();
});
Check("emergency mute during GetBuffer discards the packet", () =>
{
    using var driver = new FakeDriver();
    var pump = NewPump(driver);
    driver.OnGetBuffer = pump.EmergencyMute;
    pump.Start();
    Require(!pump.TryRender(Input(), 0), "Muted block reported success.");
    Require(driver.ReleaseCalls == 1 && driver.LastReleaseFrames == 0 && pump.BlocksWritten == 0,
        "Muted acquired block was released as audio.");
    pump.StopOnOwnerThread();
});
Check("permission loss after copy discards the acquired packet", () =>
{
    using var driver = new FakeDriver();
    var gate = new FakeGate { PermitThroughCheck = 3 };
    var pump = NewPump(driver, gate);
    pump.Start();
    Require(!pump.TryRender(Input(), 0), "Permission loss reported success.");
    Require(driver.ReleaseCalls == 1 && driver.LastReleaseFrames == 0 && pump.BlocksWritten == 0,
        "Packet escaped after the final gate check.");
    pump.StopOnOwnerThread();
});
Check("cross-thread Render and Stop never enter driver", () =>
{
    using var driver = new FakeDriver();
    var pump = NewPump(driver);
    pump.Start();
    Exception? renderError = null, stopError = null;
    var worker = new Thread(() =>
    {
        try { pump.TryRender(Input(), 0); } catch (Exception ex) { renderError = ex; }
        try { pump.StopOnOwnerThread(); } catch (Exception ex) { stopError = ex; }
    });
    worker.Start(); worker.Join();
    Require(renderError is InvalidOperationException && stopError is InvalidOperationException,
        "Thread affinity was not enforced.");
    Require(driver.GetBufferCalls == 0 && driver.StopCalls == 0, "Wrong thread entered render driver.");
    pump.StopOnOwnerThread();
});
Check("device disconnection latches a fault without COM on caller", () =>
{
    using var driver = new FakeDriver();
    var pump = NewPump(driver);
    pump.Start();
    var worker = new Thread(pump.DeviceDisconnected);
    worker.Start(); worker.Join();
    Require(pump.State == RenderPumpState.Faulted && !pump.TryRender(Input(), 0),
        "Device loss did not stop output.");
    Require(driver.GetBufferCalls == 0 && driver.StopCalls == 0, "Device loss made COM calls on caller thread.");
    pump.StopOnOwnerThread();
});
Check("new pump required after stop", () =>
{
    using var driver = new FakeDriver();
    var pump = NewPump(driver);
    pump.Start(); pump.StopOnOwnerThread();
    Throws<InvalidOperationException>(pump.Start);
});

Check("mute before startup prevents even virtual driver Start", () =>
{
    using var driver = new FakeDriver();
    var pump = NewPump(driver);
    pump.EmergencyMute();
    Throws<InvalidOperationException>(pump.Start);
    Require(driver.StartCalls == 0 && pump.SubmissionFence.IsRevoked,
        "Revoked startup reached the render driver.");
});
Check("driver Start failure closes the partially opened virtual stream on its owner", () =>
{
    using var driver = new FakeDriver { ThrowOnStartAfterSideEffect = true };
    var pump = NewPump(driver);
    Throws<IOException>(pump.Start);
    Require(driver.StartCalls == 1 && driver.StopCalls == 1 &&
        pump.State == RenderPumpState.Faulted && pump.SubmissionFence.IsRevoked,
        "Failed Start did not stop and revoke its stream.");
    Require(!pump.TryRender(Input(), 0) && driver.GetBufferCalls == 0,
        "Render entered a failed-start stream.");
    pump.StopOnOwnerThread();
    Require(driver.StopCalls == 1, "Cleanup called Stop twice.");
});
Check("mute racing a successful driver Start closes that virtual stream", () =>
{
    using var driver = new FakeDriver();
    var pump = NewPump(driver);
    driver.OnStart = pump.EmergencyMute;
    Throws<InvalidOperationException>(pump.Start);
    Require(driver.StartCalls == 1 && driver.StopCalls == 1 &&
        pump.State == RenderPumpState.Faulted && pump.SubmissionFence.IsRevoked &&
        driver.NonzeroReleaseCalls == 0,
        "Muted Start left the render stream open.");
});
Check("mute before buffer acquisition submits no frames", () =>
{
    using var driver = new FakeDriver();
    var pump = NewPump(driver);
    pump.Start();
    pump.EmergencyMute();
    Require(!pump.TryRender(Input(), 0), "Revoked block was accepted.");
    Require(driver.GetBufferCalls == 0 && driver.NonzeroReleaseCalls == 0,
        "Mute before GetBuffer still delivered audio.");
    pump.StopOnOwnerThread();
});
Check("mute during filter work stops before GetBuffer", () =>
{
    using var driver = new FakeDriver();
    using var entered = new ManualResetEventSlim();
    using var resume = new ManualResetEventSlim();
    var gate = new FakeGate { OnFilterStart = () =>
    {
        entered.Set();
        Require(resume.Wait(TimeSpan.FromSeconds(5)), "Filter probe timed out.");
    } };
    var pump = NewPump(driver, gate);
    bool rendered = true;
    Exception? workerError = null;
    var worker = new Thread(() =>
    {
        try { pump.Start(); rendered = pump.TryRender(Input(), 0); pump.StopOnOwnerThread(); }
        catch (Exception ex) { workerError = ex; }
    });
    worker.Start();
    try
    {
        Require(entered.Wait(TimeSpan.FromSeconds(5)), "Filter stage was not reached.");
        pump.EmergencyMute();
    }
    finally { resume.Set(); }
    Require(worker.Join(TimeSpan.FromSeconds(5)) && workerError is null, "Render worker did not finish cleanly.");
    Require(!rendered && driver.GetBufferCalls == 0 && driver.NonzeroReleaseCalls == 0,
        "Muted filter block reached WASAPI.");
});
Check("mute after filling, immediately before delivery discards acquired packet", () =>
{
    using var driver = new FakeDriver();
    WasapiRenderPump? pump = null;
    pump = NewPump(driver, beforeDeliveryFence: () => pump!.EmergencyMute());
    pump.Start();
    long oldEpoch = pump.SubmissionFence.Epoch;
    Require(!pump.TryRender(Input(), 0), "Revoked filled packet reported delivery.");
    Require(driver.GetBufferCalls == 1 && driver.ReleaseCalls == 1 &&
        driver.LastReleaseFrames == 0 && driver.NonzeroReleaseCalls == 0 &&
        pump.SubmissionFence.Epoch > oldEpoch,
        "Filled packet escaped the final fence.");
    pump.StopOnOwnerThread();
});
Check("concurrent mute before final fence invalidates a filled block", () =>
{
    using var driver = new FakeDriver();
    using var filled = new ManualResetEventSlim();
    using var resume = new ManualResetEventSlim();
    var pump = NewPump(driver, beforeDeliveryFence: () =>
    {
        filled.Set();
        Require(resume.Wait(TimeSpan.FromSeconds(5)), "Filled-block probe timed out.");
    });
    bool rendered = true;
    Exception? workerError = null;
    var worker = new Thread(() =>
    {
        try { pump.Start(); rendered = pump.TryRender(Input(), 0); pump.StopOnOwnerThread(); }
        catch (Exception ex) { workerError = ex; }
    });
    worker.Start();
    try
    {
        Require(filled.Wait(TimeSpan.FromSeconds(5)), "Filled-block stage was not reached.");
        pump.EmergencyMute();
    }
    finally { resume.Set(); }
    Require(worker.Join(TimeSpan.FromSeconds(5)) && workerError is null, "Render worker did not finish cleanly.");
    Require(!rendered && driver.LastReleaseFrames == 0 && driver.NonzeroReleaseCalls == 0,
        "A filled stale block was submitted after mute returned.");
});
Check("mute concurrent with in-flight release waits for the delivery barrier", () =>
{
    using var driver = new FakeDriver();
    using var entering = new ManualResetEventSlim();
    using var resume = new ManualResetEventSlim();
    using var secondAttemptAllowed = new ManualResetEventSlim();
    driver.OnBeforeReleaseCommit = () =>
    {
        entering.Set();
        Require(resume.Wait(TimeSpan.FromSeconds(5)), "In-flight release probe timed out.");
    };
    var pump = NewPump(driver);
    bool rendered = false;
    bool secondRendered = true;
    Exception? workerError = null;
    var worker = new Thread(() =>
    {
        try
        {
            pump.Start();
            rendered = pump.TryRender(Input(), 0);
            Require(secondAttemptAllowed.Wait(TimeSpan.FromSeconds(5)), "Second attempt was not released.");
            secondRendered = pump.TryRender(Input(), Frames);
            pump.StopOnOwnerThread();
        }
        catch (Exception ex) { workerError = ex; }
    });
    worker.Start();
    Require(entering.Wait(TimeSpan.FromSeconds(5)), "Release call was not reached.");
    var mute = Task.Run(pump.EmergencyMute);
    try
    {
        Require(SpinWait.SpinUntil(() => pump.SubmissionFence.IsRevoked, TimeSpan.FromSeconds(5)),
            "Mute did not latch promptly.");
        Require(!mute.IsCompleted, "Mute falsely reported quiescence during ReleaseBuffer.");
    }
    finally { resume.Set(); }
    Require(mute.Wait(TimeSpan.FromSeconds(5)), "Concurrent mute did not quiesce.");
    int deliveredAtMuteReturn = driver.NonzeroReleaseCalls;
    Require(rendered && deliveredAtMuteReturn == 1,
        "A packet already inside ReleaseBuffer was not accounted for as in-flight.");
    secondAttemptAllowed.Set();
    Require(worker.Join(TimeSpan.FromSeconds(5)) && workerError is null && !secondRendered &&
        driver.NonzeroReleaseCalls == deliveredAtMuteReturn,
        "A new packet was delivered after mute returned.");
});
Check("atomic gate-only mute cannot cancel a release already in flight", () =>
{
    using var driver = new FakeDriver();
    using var entered = new ManualResetEventSlim();
    using var resume = new ManualResetEventSlim();
    var gate = new FakeGate();
    driver.OnBeforeReleaseCommit = () =>
    {
        entered.Set();
        Require(resume.Wait(TimeSpan.FromSeconds(5)), "Gate-only race probe timed out.");
    };
    var pump = NewPump(driver, gate);
    Exception? workerError = null;
    var worker = new Thread(() =>
    {
        try { pump.Start(); pump.TryRender(Input(), 0); pump.StopOnOwnerThread(); }
        catch (Exception ex) { workerError = ex; }
    });
    worker.Start();
    Require(entered.Wait(TimeSpan.FromSeconds(5)), "Gate-only release was not reached.");
    gate.EmergencyMute(); // Deliberately bypasses pump.SubmissionFence.Revoke().
    resume.Set();
    Require(worker.Join(TimeSpan.FromSeconds(5)) && workerError is null,
        "Gate-only race worker failed.");
    Require(driver.NonzeroReleaseCalls == 1 && driver.LastReleaseFrames == Frames,
        "Test did not expose the in-flight limitation of an unbound atomic mute.");
});
Check("mute after a completed release cannot erase already queued frames", () =>
{
    using var driver = new FakeDriver();
    var pump = NewPump(driver);
    pump.Start();
    Require(pump.TryRender(Input(), 0), "First block failed.");
    Require(driver.NonzeroReleaseCalls == 1, "First block not submitted.");
    pump.EmergencyMute();
    Require(!pump.TryRender(Input(), Frames) && driver.NonzeroReleaseCalls == 1,
        "Mute allowed a later block or claimed to undo a prior release.");
    pump.StopOnOwnerThread();
});
Check("a stale epoch cannot submit an acquired packet", () =>
{
    using var driver = new FakeDriver();
    var fence = new RenderSubmissionFence();
    long oldEpoch = fence.Epoch;
    fence.Revoke();
    driver.GetBuffer(Frames);
    Require(!fence.Release(driver, new FakeGate(), Frames, true, oldEpoch),
        "Stale session epoch was accepted.");
    Require(driver.LastReleaseFrames == 0 && driver.NonzeroReleaseCalls == 0,
        "Stale packet was delivered.");
});
Check("reentrant revocation during final permission check is rejected", () =>
{
    using var driver = new FakeDriver();
    var gate = new FakeGate();
    var pump = NewPump(driver, gate);
    gate.OnPermissionCheck = check =>
    {
        if (check == 4) pump.SubmissionFence.Revoke();
    };
    pump.Start();
    Require(!pump.TryRender(Input(), 0), "Reentrantly revoked packet was accepted.");
    Require(driver.ReleaseCalls == 1 && driver.LastReleaseFrames == 0 &&
        driver.NonzeroReleaseCalls == 0, "Final gate reentrancy delivered audio.");
    pump.StopOnOwnerThread();
});
Check("permission exception after GetBuffer still pairs zero-frame release", () =>
{
    using var driver = new FakeDriver();
    var gate = new FakeGate { ThrowOnPermissionCheck = 4 };
    var pump = NewPump(driver, gate);
    pump.Start();
    Require(!pump.TryRender(Input(), 0) && pump.State == RenderPumpState.Faulted,
        "Final permission exception was not fail closed.");
    Require(driver.GetBufferCalls == 1 && driver.ReleaseCalls == 1 &&
        driver.LastReleaseFrames == 0 && driver.NonzeroReleaseCalls == 0,
        "A throwing final gate left a packet acquired or delivered.");
    pump.StopOnOwnerThread();
});
Check("device loss during GetBuffer revokes and discards acquired packet", () =>
{
    using var driver = new FakeDriver();
    var pump = NewPump(driver);
    driver.OnGetBuffer = pump.DeviceDisconnected;
    pump.Start();
    Require(!pump.TryRender(Input(), 0) && pump.State == RenderPumpState.Faulted,
        "Disconnect did not fault the pump.");
    Require(driver.LastReleaseFrames == 0 && driver.NonzeroReleaseCalls == 0,
        "Device loss still delivered a packet.");
    pump.StopOnOwnerThread();
});
Check("stopped pump cannot restart; new pump starts a fresh epoch", () =>
{
    using var oldDriver = new FakeDriver();
    var oldPump = NewPump(oldDriver);
    oldPump.Start(); oldPump.StopOnOwnerThread();
    Throws<InvalidOperationException>(oldPump.Start);
    Require(oldPump.SubmissionFence.IsRevoked, "Old session did not revoke.");
    using var freshDriver = new FakeDriver();
    var freshPump = NewPump(freshDriver);
    Require(!freshPump.SubmissionFence.IsRevoked, "Fresh session inherited revocation.");
    freshPump.Start();
    Require(freshPump.TryRender(Input(), 0), "Explicitly new pump failed to render.");
    freshPump.StopOnOwnerThread();
});
Check("128 synchronized mute-before-release interleavings deliver zero stale packets", () =>
{
    var elapsed = Stopwatch.StartNew();
    int staleDelivered = 0;
    for (int iteration = 0; iteration < 128; iteration++)
    {
        using var driver = new FakeDriver();
        using var reached = new ManualResetEventSlim();
        using var continueRender = new ManualResetEventSlim();
        var pump = NewPump(driver, beforeDeliveryFence: () =>
        {
            reached.Set();
            Require(continueRender.Wait(TimeSpan.FromSeconds(5)), "Stress probe timeout.");
        });
        Exception? error = null;
        var worker = new Thread(() =>
        {
            try { pump.Start(); pump.TryRender(Input(), 0); pump.StopOnOwnerThread(); }
            catch (Exception ex) { error = ex; }
        });
        worker.Start();
        try
        {
            Require(reached.Wait(TimeSpan.FromSeconds(5)), "Stress release stage absent.");
            pump.EmergencyMute();
        }
        finally { continueRender.Set(); }
        Require(worker.Join(TimeSpan.FromSeconds(5)) && error is null, "Stress worker failed.");
        staleDelivered += driver.NonzeroReleaseCalls;
        Require(driver.ReleaseCalls == 1 && driver.LastReleaseFrames == 0,
            "Stress run did not pair a discarded packet.");
    }
    elapsed.Stop();
    Console.WriteLine($"RACE_METRIC iterations=128 stale_delivered={staleDelivered} elapsed_ms={elapsed.Elapsed.TotalMilliseconds:F3}");
    Require(staleDelivered == 0, "Mute-before-release stress leaked audio.");
});
Check("64 in-flight release interleavings never deliver a later packet", () =>
{
    var elapsed = Stopwatch.StartNew();
    int inFlightDelivered = 0;
    int laterDelivered = 0;
    for (int iteration = 0; iteration < 64; iteration++)
    {
        using var driver = new FakeDriver();
        using var entered = new ManualResetEventSlim();
        using var resumeRelease = new ManualResetEventSlim();
        using var resumeLater = new ManualResetEventSlim();
        driver.OnBeforeReleaseCommit = () =>
        {
            entered.Set();
            Require(resumeRelease.Wait(TimeSpan.FromSeconds(5)), "Stress release timeout.");
        };
        var pump = NewPump(driver);
        Exception? error = null;
        var worker = new Thread(() =>
        {
            try
            {
                pump.Start();
                pump.TryRender(Input(), 0);
                Require(resumeLater.Wait(TimeSpan.FromSeconds(5)), "Later block timeout.");
                pump.TryRender(Input(), Frames);
                pump.StopOnOwnerThread();
            }
            catch (Exception ex) { error = ex; }
        });
        worker.Start();
        Require(entered.Wait(TimeSpan.FromSeconds(5)), "Stress ReleaseBuffer stage absent.");
        var mute = Task.Run(pump.EmergencyMute);
        try
        {
            Require(SpinWait.SpinUntil(() => pump.SubmissionFence.IsRevoked, TimeSpan.FromSeconds(5)),
                "Stress mute latch absent.");
            Require(!mute.IsCompleted, "Stress mute crossed active release without waiting.");
        }
        finally { resumeRelease.Set(); }
        Require(mute.Wait(TimeSpan.FromSeconds(5)), "Stress mute did not quiesce.");
        inFlightDelivered += driver.NonzeroReleaseCalls;
        int beforeLater = driver.NonzeroReleaseCalls;
        resumeLater.Set();
        Require(worker.Join(TimeSpan.FromSeconds(5)) && error is null, "Stress worker failed.");
        laterDelivered += driver.NonzeroReleaseCalls - beforeLater;
    }
    elapsed.Stop();
    Console.WriteLine($"RACE_METRIC iterations=64 in_flight_delivered={inFlightDelivered} later_delivered={laterDelivered} elapsed_ms={elapsed.Elapsed.TotalMilliseconds:F3}");
    Require(inFlightDelivered == 64 && laterDelivered == 0,
        "Post-mute packet delivered or in-flight accounting changed.");
});
Check("uncontended emergency mute duration is measured without a hard time gate", () =>
{
    const int samples = 512;
    var elapsedTicks = new long[samples];
    for (int iteration = 0; iteration < samples; iteration++)
    {
        using var driver = new FakeDriver();
        var pump = NewPump(driver);
        pump.Start();
        long began = Stopwatch.GetTimestamp();
        pump.EmergencyMute();
        elapsedTicks[iteration] = Stopwatch.GetTimestamp() - began;
        Require(pump.State == RenderPumpState.SafeMuted && pump.SubmissionFence.IsRevoked &&
            driver.NonzeroReleaseCalls == 0,
            "Uncontended mute measurement did not revoke the pump.");
        pump.StopOnOwnerThread();
    }
    Array.Sort(elapsedTicks);
    double microsecondsPerTick = 1_000_000d / Stopwatch.Frequency;
    int p95Index = (int)Math.Ceiling(samples * 0.95) - 1;
    Console.WriteLine($"MUTE_METRIC scenario=uncontended_fake_driver samples={samples} " +
        $"stopwatch_frequency_hz={Stopwatch.Frequency} " +
        $"min_ticks={elapsedTicks[0]} p95_ticks={elapsedTicks[p95Index]} max_ticks={elapsedTicks[^1]} " +
        $"min_us={elapsedTicks[0] * microsecondsPerTick:F3} " +
        $"p95_us={elapsedTicks[p95Index] * microsecondsPerTick:F3} " +
        $"max_us={elapsedTicks[^1] * microsecondsPerTick:F3}");
});

Check("offline probe starts muted and emits no samples before explicit offline start", () =>
{
    var probe = new OfflineControlledOutputProbeSignal();
    float[] block = Enumerable.Repeat(1f,
        OfflineControlledOutputProbeSignal.BlockFrames * OfflineControlledOutputProbeSignal.Channels).ToArray();
    Require(!probe.TryGenerateNextBlock(block) && block.All(x => x == 0) &&
        probe.State == OfflineProbeState.Muted && probe.FramesGenerated == 0,
        "Offline probe emitted before start.");
});
Check("offline probe bounds duration, stereo peak and 100 ms edge ramps", () =>
{
    var probe = new OfflineControlledOutputProbeSignal();
    float[] block = new float[OfflineControlledOutputProbeSignal.BlockFrames *
        OfflineControlledOutputProbeSignal.Channels];
    probe.BeginOfflineGeneration();
    float peak = 0;
    float first = float.NaN, last = float.NaN;
    double startPeak = 0, middlePeak = 0, endPeak = 0;
    int blocks = 0;
    while (probe.TryGenerateNextBlock(block))
    {
        if (blocks == 0) first = block[0];
        for (int frame = 0; frame < OfflineControlledOutputProbeSignal.BlockFrames; frame++)
        {
            int position = blocks * OfflineControlledOutputProbeSignal.BlockFrames + frame;
            float left = block[frame * 2], right = block[frame * 2 + 1];
            Require(float.IsFinite(left) && left == right &&
                Math.Abs(left + right) <= OfflineControlledOutputProbeSignal.MaximumSummedStereoPeak + 1e-8f,
                "Probe sample is nonfinite, unbalanced, or exceeds conservative summed stereo ceiling.");
            double abs = Math.Abs(left);
            peak = Math.Max(peak, (float)abs);
            if (position < 441) startPeak = Math.Max(startPeak, abs);
            if (position is >= 22050 and < 22491) middlePeak = Math.Max(middlePeak, abs);
            if (position >= 43659) endPeak = Math.Max(endPeak, abs);
        }
        last = block[^1];
        blocks++;
        Require(blocks <= 100, "Probe generated longer than one second.");
    }
    Require(blocks == 100 && probe.FramesGenerated == 44100 &&
        probe.State == OfflineProbeState.Finished && first == 0 && last == 0 &&
        peak <= OfflineControlledOutputProbeSignal.MaximumPerChannelPeak + 1e-8f &&
        middlePeak > startPeak && middlePeak > endPeak,
        "One-shot duration, peak, or edge ramps are wrong.");
    Array.Fill(block, 1f);
    Require(!probe.TryGenerateNextBlock(block) && block.All(x => x == 0),
        "Completed probe restarted or retained the prior sample block.");
    Throws<InvalidOperationException>(probe.BeginOfflineGeneration);
});
Check("offline stop stays silent and cannot rearm", () =>
{
    var probe = new OfflineControlledOutputProbeSignal();
    float[] block = new float[882];
    probe.BeginOfflineGeneration();
    Require(probe.TryGenerateNextBlock(block) && block.Any(x => x != 0),
        "Probe did not produce its bounded in-memory signal.");
    probe.Stop();
    Array.Fill(block, 1f);
    Require(!probe.TryGenerateNextBlock(block) && block.All(x => x == 0) &&
        probe.State == OfflineProbeState.Stopped,
        "Stopped probe emitted or retained a sample.");
    Throws<InvalidOperationException>(probe.BeginOfflineGeneration);
});
Check("offline malformed block faults and clears the entire destination", () =>
{
    var probe = new OfflineControlledOutputProbeSignal();
    probe.BeginOfflineGeneration();
    float[] malformed = Enumerable.Repeat(1f, 881).ToArray();
    Require(!probe.TryGenerateNextBlock(malformed) && malformed.All(x => x == 0) &&
        probe.State == OfflineProbeState.Faulted && probe.FramesGenerated == 0,
        "Malformed output block did not fail closed.");
    float[] block = Enumerable.Repeat(1f, 882).ToArray();
    Require(!probe.TryGenerateNextBlock(block) && block.All(x => x == 0),
        "Faulted probe emitted a later block.");
    Throws<InvalidOperationException>(probe.BeginOfflineGeneration);
});

Console.WriteLine($"Render pump validation passed: {checks} checks");

internal sealed class FakeDriver : ISharedRenderDriver, IDisposable
{
    private readonly IntPtr _memory = Marshal.AllocHGlobal(16 * 2 * sizeof(float));
    private bool _acquired;
    private int _requested;
    public bool IsHardware { get; set; }
    public string EndpointId => "{render-test-exact}";
    public int SampleRate => 44100;
    public int Channels => 2;
    public int BufferFrames { get; set; } = 16;
    public int Padding { get; set; }
    public bool ThrowOnGetBuffer { get; set; }
    public bool ThrowOnRelease { get; set; }
    public bool ThrowOnStartAfterSideEffect { get; set; }
    public bool NullBuffer { get; set; }
    public Action? OnStart { get; set; }
    public Action? OnGetBuffer { get; set; }
    public Action? OnBeforeReleaseCommit { get; set; }
    public int StartCalls { get; private set; }
    public int StopCalls { get; private set; }
    public int GetBufferCalls { get; private set; }
    public int ReleaseCalls { get; private set; }
    public int LastReleaseFrames { get; private set; } = -1;
    public int NonzeroReleaseCalls { get; private set; }
    public float[] LastWritten { get; private set; } = [];
    public void Start()
    {
        StartCalls++;
        OnStart?.Invoke();
        if (ThrowOnStartAfterSideEffect) throw new IOException("Fake Start failure after partial stream opening.");
    }
    public int GetCurrentPadding() => Padding;
    public IntPtr GetBuffer(int frames)
    {
        GetBufferCalls++;
        if (ThrowOnGetBuffer) throw new IOException("Fake GetBuffer failure.");
        if (_acquired) throw new InvalidOperationException("Nested GetBuffer.");
        _acquired = true;
        _requested = frames;
        OnGetBuffer?.Invoke();
        return NullBuffer ? IntPtr.Zero : _memory;
    }
    public void ReleaseBuffer(int framesWritten, uint flags)
    {
        ReleaseCalls++;
        if (!_acquired || (framesWritten != 0 && framesWritten != _requested))
            throw new InvalidOperationException("Unpaired ReleaseBuffer.");
        OnBeforeReleaseCommit?.Invoke();
        _acquired = false;
        LastReleaseFrames = framesWritten;
        if (framesWritten > 0)
        {
            NonzeroReleaseCalls++;
            LastWritten = new float[framesWritten * Channels];
            Marshal.Copy(_memory, LastWritten, 0, LastWritten.Length);
        }
        if (ThrowOnRelease) throw new IOException("Fake ReleaseBuffer failure.");
    }
    public void Stop() => StopCalls++;
    public void Dispose() => Marshal.FreeHGlobal(_memory);
}

internal sealed class FakeGate : IAudioOutputSafetyGate
{
    private int _permissionChecks;
    public bool MayTargetPhysicalEndpoint { get; set; }
    public bool Permit { get; set; } = true;
    public int PermitThroughCheck { get; set; } = int.MaxValue;
    public float? BadOutput { get; set; }
    public int ThrowOnPermissionCheck { get; set; } = int.MaxValue;
    public Action<int>? OnPermissionCheck { get; set; }
    public Action? OnFilterStart { get; set; }
    public int MuteCalls { get; private set; }
    public bool IsOutputPermitted
    {
        get
        {
            int check = Interlocked.Increment(ref _permissionChecks);
            OnPermissionCheck?.Invoke(check);
            if (check == ThrowOnPermissionCheck) throw new IOException("Fake gate failure.");
            return Permit && check <= PermitThroughCheck;
        }
    }
    public bool Filter(ReadOnlySpan<float> source, Span<float> destination)
    {
        OnFilterStart?.Invoke();
        destination.Clear();
        if (!Permit) return false;
        for (int i = 0; i < source.Length; i++) destination[i] = BadOutput ?? source[i] * 0.1f;
        return true;
    }
    public void EmergencyMute() { MuteCalls++; Permit = false; }
    public void NotifyDeviceDisconnected() { MuteCalls++; Permit = false; }
    public void NotifyFault(string reason) { MuteCalls++; Permit = false; }
}
