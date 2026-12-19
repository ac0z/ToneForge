using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ToneForge.AppCore;

internal static class WinMmParameterReadValidation
{
    private static int checks;

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidDataException("FAIL: " + name);
        checks++;
        Console.WriteLine("PASS: " + name);
    }

    private static async Task ExpectAsync<T>(Func<Task> action, string name) where T : Exception
    {
        try { await action(); }
        catch (T) { Check(true, name); return; }
        throw new InvalidDataException("FAIL: " + name);
    }

    public static async Task<int> RunAsync()
    {
        var simulatedReader = new FakeReader();
        var interlock = new PhysicalReadInterlock();
        var factory = new WinMmParameterReadSessionFactory(simulatedReader, interlock, false);
        var audit = new BoundedParameterReadAuditSink(100);
        var engine = new ParameterReadEngine(factory, audit);
        UniversalParameterDescriptor[] eligible = UniversalParameterRegistry.Katana50.All
            .Where(p => p.ReadAccess != ParameterReadAccess.None).ToArray();
        Check(eligible.Length == 20, "WinMM factory uses the twenty preverified entries only");
        foreach (UniversalParameterDescriptor parameter in eligible)
        {
            ParameterReadIntent intent = parameter.ReadAccess == ParameterReadAccess.Operational
                ? ParameterReadIntent.Operational : ParameterReadIntent.ExplicitResearch;
            ParameterReadResult result = await engine.ReadAsync(parameter.Key, intent);
            Check(result.Value == FakeReader.ValueFor(parameter) &&
                result.Parameter.Key == parameter.Key && result.Attempts == 1,
                "fixed WinMM read path matches " + parameter.Key);
        }
        Check(simulatedReader.Reads == 20 && simulatedReader.Probes == 20 &&
            audit.Records.Count == 40 && audit.Records.Count(r => r.Direction == "TX") == 20 &&
            audit.Records.Count(r => r.Direction == "RX" && r.Outcome == "MATCHED") == 20,
            "all twenty reads have a matching raw TX/RX audit pair");
        await ExpectAsync<UnauthorizedAccessException>(() => engine.ReadAsync("BoosterType",
            ParameterReadIntent.ExplicitResearch), "static candidate rejected before WinMM");
        await ExpectAsync<UnauthorizedAccessException>(() => engine.ReadAsync("DelayTime"),
            "research-only address requires explicit intent");
        Check(simulatedReader.Reads == 20, "denied parameters never reach WinMM reader");
        await using (IParameterReadSession session = await factory.OpenAsync(CancellationToken.None))
        {
            byte[] dt1 = ParameterSysExCodec.BuildSimulationDataSet(
                UniversalParameterRegistry.Katana50.Require("AmpType"), 4);
            await ExpectAsync<UnauthorizedAccessException>(() => session.ExchangeAsync(dt1, 1000,
                CancellationToken.None), "physical adapter refuses DT1 at transport boundary");
        }

        var timeoutReader = new FakeReader { Mutate = result => {
            result.TimedOut = true; result.Matched = false; result.ReceivedHex = null;
            return result;
        }};
        var timeoutLatch = new PhysicalReadInterlock();
        var timeoutFactory = new WinMmParameterReadSessionFactory(timeoutReader, timeoutLatch, false);
        var timeoutAudit = new BoundedParameterReadAuditSink();
        var timeoutEngine = new ParameterReadEngine(timeoutFactory, timeoutAudit);
        await ExpectAsync<TimeoutException>(() => timeoutEngine.ReadAsync("AmpType",
            options: new ParameterReadOptions(500, 3)),
            "physical timeout terminates without second RQ1");
        Check(timeoutReader.Reads == 1 && timeoutLatch.IsPoisoned &&
            timeoutAudit.Records.Last().Outcome == "TIMEOUT; RETRY UNSAFE" &&
            timeoutAudit.Records.First().Outcome == "RQ1 PLANNED" &&
            timeoutAudit.Records.Any(r => r.Outcome.StartsWith("WINMM REPORTED RQ1")),
            "timeout latches physical reader and has an explicit audit outcome");
        await ExpectAsync<PhysicalParameterReadInterlockException>(() =>
            timeoutEngine.ReadAsync("AmpType"),
            "a second session cannot accept an indistinguishable late DT1");
        Check(timeoutReader.Reads == 1, "latched reader never sends another request");

        var badReader = new FakeReader { Mutate = result => {
            byte[] bytes = ParseHex(result.ReceivedHex!); bytes[^2] ^= 1;
            result.ReceivedHex = Hex(bytes); return result;
        }};
        var badLatch = new PhysicalReadInterlock();
        var badAudit = new BoundedParameterReadAuditSink();
        var badEngine = new ParameterReadEngine(new WinMmParameterReadSessionFactory(
            badReader, badLatch, false), badAudit);
        await ExpectAsync<PhysicalParameterReadException>(() => badEngine.ReadAsync("AmpType"),
            "bad physical DT1 checksum fails before returning a value");
        Check(badLatch.IsPoisoned && badReader.Reads == 1 &&
            badAudit.Records.Last().Outcome.StartsWith("INVALID PHYSICAL DT1") &&
            badAudit.Records.Last().Hex.Length > 0 &&
            badAudit.Records.Any(r => r.Outcome.StartsWith("WINMM REPORTED RQ1")),
            "bad frame latches reader and preserves raw sent/received bytes");

        var unmatchedReader = new FakeReader { Mutate = result => {
            result.Matched = false; result.TimedOut = true; return result;
        }};
        var unmatchedAudit = new BoundedParameterReadAuditSink();
        var unmatchedEngine = new ParameterReadEngine(new WinMmParameterReadSessionFactory(
            unmatchedReader, new PhysicalReadInterlock(), false), unmatchedAudit);
        await ExpectAsync<PhysicalParameterReadException>(() => unmatchedEngine.ReadAsync("AmpType"),
            "unmatched SysEx timeout fails without another RQ1");
        Check(unmatchedReader.Reads == 1 && unmatchedAudit.Records.Last().Hex.Length > 0 &&
            unmatchedAudit.Records.Last().Outcome == "UNEXPECTED SYSEX; RETRY UNSAFE",
            "unmatched physical frame remains in audit as raw evidence");

        var incorrectSentReader = new FakeReader { Mutate = result => {
            result.SentHex = "F0 41 00 F7"; return result;
        }};
        var incorrectSentAudit = new BoundedParameterReadAuditSink();
        var incorrectSentEngine = new ParameterReadEngine(new WinMmParameterReadSessionFactory(
            incorrectSentReader, new PhysicalReadInterlock(), false), incorrectSentAudit);
        await ExpectAsync<PhysicalParameterReadException>(() => incorrectSentEngine.ReadAsync("AmpType"),
            "WinMM-reported transmitted RQ1 must equal canonical request");
        Check(incorrectSentAudit.Records.Last().Outcome == "INVALID SENT RQ1" &&
            incorrectSentAudit.Records.Last().Hex.Length > 0,
            "incorrect sent frame and received frame remain in audit");

        var notReady = new FakeReader { Ready = false };
        var readyLatch = new PhysicalReadInterlock();
        var notReadyAudit = new BoundedParameterReadAuditSink();
        var notReadyEngine = new ParameterReadEngine(new WinMmParameterReadSessionFactory(
            notReady, readyLatch, false), notReadyAudit);
        await ExpectAsync<PhysicalParameterReadException>(() => notReadyEngine.ReadAsync("AmpType"),
            "device preflight blocks a physical request");
        Check(notReady.Reads == 0 && !readyLatch.IsPoisoned,
            "preflight without a sent request leaves reader recoverable");
        Check(notReadyAudit.Records.Count == 2 &&
            notReadyAudit.Records.Last().Outcome == "PREFLIGHT REJECTED; NO RQ1" &&
            notReadyAudit.Records.First().Outcome == "RQ1 PLANNED",
            "busy or ambiguous port is not mislabeled as disconnect or sent RQ1");
        var failedProbe = new FakeReader { ProbeFailure = new IOException("SetupAPI unavailable") };
        var failedProbeAudit = new BoundedParameterReadAuditSink();
        var failedProbeEngine = new ParameterReadEngine(new WinMmParameterReadSessionFactory(
            failedProbe, new PhysicalReadInterlock(), false), failedProbeAudit);
        await ExpectAsync<PhysicalParameterReadException>(() => failedProbeEngine.ReadAsync("AmpType"),
            "SetupAPI preflight failure blocks RQ1");
        Check(failedProbe.Reads == 0 &&
            failedProbeAudit.Records.Last().Outcome == "PREFLIGHT FAILED; NO RQ1",
            "preflight exception is not mislabeled as device disconnect");

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var slowReader = new FakeReader { BeforeReturn = () => {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Fake read release was not signalled.");
        }};
        var slowLatch = new PhysicalReadInterlock();
        var slowFactory = new WinMmParameterReadSessionFactory(slowReader, slowLatch, false);
        var slowEngine = new ParameterReadEngine(slowFactory);
        Task<ParameterReadResult> pending = slowEngine.ReadAsync("AmpType",
            options: new ParameterReadOptions(500, 3));
        Check(entered.Wait(TimeSpan.FromSeconds(2)), "fake WinMM read entered");
        await Task.Delay(700);
        Check(!pending.IsCompleted && slowLatch.IsPoisoned,
            "deadline waits for in-flight native cleanup before releasing session");
        await ExpectAsync<PhysicalParameterReadInterlockException>(async () => {
            await slowFactory.OpenAsync(CancellationToken.None);
        }, "another session is refused while timed-out WinMM is still in flight");
        release.Set();
        await ExpectAsync<TimeoutException>(async () => { await pending; },
            "completed native cleanup still reports original read timeout");
        Check(slowReader.Reads == 1, "in-flight timeout does not retransmit RQ1");

        using var ownerEntered = new ManualResetEventSlim();
        using var ownerRelease = new ManualResetEventSlim();
        Task owner = Task.Run(() => {
            using var mutex = new Mutex(false, @"Local\ToneForge-Katana-Midi-Session");
            mutex.WaitOne();
            try {
                ownerEntered.Set();
                if (!ownerRelease.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Fake MIDI owner release was not signalled.");
            }
            finally { mutex.ReleaseMutex(); }
        });
        Check(ownerEntered.Wait(TimeSpan.FromSeconds(2)),
            "another same-process MIDI owner acquired the shared named mutex");
        var contendedReader = new FakeReader();
        var contendedLatch = new PhysicalReadInterlock();
        var contendedEngine = new ParameterReadEngine(new WinMmParameterReadSessionFactory(
            contendedReader, contendedLatch, true));
        try
        {
            await ExpectAsync<TimeoutException>(() => contendedEngine.ReadAsync("AmpType",
                options: new ParameterReadOptions(500, 1)),
                "named mutex contention expires without opening another WinMM reader");
            Check(contendedReader.Reads == 0 && contendedReader.Probes == 0 &&
                !contendedLatch.IsPoisoned,
                "pre-send mutex deadline does not poison or send RQ1");
        }
        finally { ownerRelease.Set(); await owner; }
        return checks;
    }

    private static byte[] ParseHex(string text) => text.Split(' ').Select(x => Convert.ToByte(x, 16)).ToArray();
    private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace('-', ' ');

    private sealed class FakeReader : IVerifiedWinMmReader
    {
        public int Reads { get; private set; }
        public int Probes { get; private set; }
        public bool Ready { get; set; } = true;
        public Exception? ProbeFailure { get; set; }
        public Func<ToneForgeReadResult, ToneForgeReadResult>? Mutate { get; set; }
        public Action? BeforeReturn { get; set; }

        public ProbeInfo Probe()
        {
            Probes++;
            if (ProbeFailure != null) throw ProbeFailure;
            return new ProbeInfo { State = Ready ? ConnectionState.Available : ConnectionState.Busy,
                Error = Ready ? null : "Tone Studio açık." };
        }

        public ToneForgeReadResult Read(string key, int timeoutMilliseconds)
        {
            Reads++;
            UniversalParameterDescriptor parameter = UniversalParameterRegistry.Katana50.Require(key);
            byte[] request = ParameterSysExCodec.BuildReadRequest(parameter,
                ParameterReadIntent.ExplicitResearch);
            byte[] response = ParameterSysExCodec.BuildSimulationDataSet(parameter, ValueFor(parameter));
            BeforeReturn?.Invoke();
            var result = new ToneForgeReadResult { SentHex = Hex(request), ReceivedHex = Hex(response),
                Matched = true, TimedOut = false, Parameter = key, AddressHex = parameter.AddressHex };
            return Mutate?.Invoke(result) ?? result;
        }

        public static int ValueFor(UniversalParameterDescriptor parameter) => parameter.Key switch
        {
            "TemporaryGain" => 95,
            "NoiseSuppressorThreshold" => 47,
            "DelayTime" => 300,
            _ => 4
        };
    }
}
