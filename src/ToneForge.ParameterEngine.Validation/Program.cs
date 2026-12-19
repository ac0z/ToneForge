using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ToneForge.AppCore;

internal static class Program
{
    private static int checks;

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidDataException("FAIL: " + name);
        checks++;
        Console.WriteLine("PASS: " + name);
    }

    private static async Task ExpectAsync<T>(Func<Task> operation, string name)
        where T : Exception
    {
        try { await operation(); }
        catch (T) { Check(true, name); return; }
        throw new InvalidDataException("FAIL: " + name);
    }

    private static void Expect<T>(Action operation, string name) where T : Exception
    {
        try { operation(); }
        catch (T) { Check(true, name); return; }
        throw new InvalidDataException("FAIL: " + name);
    }

    public static async Task Main()
    {
        UniversalParameterRegistry registry = UniversalParameterRegistry.Katana50;
        Check(registry.All.Count == ParameterCatalog.Knowledge.Count &&
            registry.All.Select(p => p.Key).Distinct(StringComparer.Ordinal).Count() == registry.All.Count,
            "all existing knowledge is mapped once");
        Check(registry.All.Count(p => p.ReadAccess == ParameterReadAccess.Operational) == 11 &&
            registry.All.Count(p => p.ReadAccess == ParameterReadAccess.ResearchOnly) == 9 &&
            registry.All.Count(p => p.ReadAccess == ParameterReadAccess.None) == registry.All.Count - 20,
            "11 operational and 9 explicit research-only reads remain separated");
        Check(registry.All.Count(p => p.WriteAccess == ParameterWriteAccess.BoundedWorkflowOnly) == 2 &&
            !registry.All.Any(p => p.VerificationLevel == ParameterVerificationLevel.FullControl ||
                p.WriteAccess == ParameterWriteAccess.FullControl),
            "no parameter is granted full control");
        Check(registry.All.All(p => p.EvidencePaths.Count > 0 && p.Dependencies.All(d =>
            registry.Find(d.Key) != null && d.Key != p.Key)),
            "evidence and dependency keys survive migration");
        Check(registry.All.All(p => p.AmplifierModel == "KATANA-50" &&
            p.FirmwareScope.Contains("Bilinmiyor") && p.DefaultValue == null),
            "model is scoped and unverified firmware/defaults stay unknown");
        Check(registry.Require("TemporaryGain") is {
            AddressHex: "60 00 00 52", DataLength: 1, MinimumValue: 95, MaximumValue: 96,
            RangeKind: ParameterRangeKind.DemonstratedWriteWindow,
            VerificationLevel: ParameterVerificationLevel.WriteVerified } &&
            registry.Require("NoiseSuppressorThreshold") is {
                AddressHex: "60 00 06 64", DataLength: 1, MinimumValue: 47, MaximumValue: 48,
                ReadAccess: ParameterReadAccess.ResearchOnly,
                VerificationLevel: ParameterVerificationLevel.WriteVerified },
            "two write windows are exact and never described as complete ranges");
        Check(registry.Require("DelayTime") is { DataLength: 2,
            ReadAccess: ParameterReadAccess.ResearchOnly,
            VerificationLevel: ParameterVerificationLevel.ReadVerified,
            MinimumValue: null, MaximumValue: null },
            "dual-byte research read has unknown bounds");
        Check(registry.Require("Fx1Type") is { ReadAccess: ParameterReadAccess.None,
            WriteAccess: ParameterWriteAccess.None,
            VerificationLevel: ParameterVerificationLevel.Discovered } &&
            registry.Require("ModulationAssignment").Address == null,
            "mapped and conceptual fields stay discovered only");
        Expect<KeyNotFoundException>(() => registry.Require("not a key"),
            "unknown key rejected");

        var amp = registry.Require("AmpType");
        byte[] ampRequest = ParameterSysExCodec.BuildReadRequest(amp);
        Check(Convert.ToHexString(ampRequest) ==
            "F04100000000331100000420000000015BF7" &&
            ParameterSysExCodec.ValidateChecksum(ampRequest),
            "generic RQ1 matches archived Amp Type frame and checksum");
        byte[] ampResponse = ParameterSysExCodec.BuildSimulationDataSet(amp, 4);
        Check(ParameterSysExCodec.ValidateChecksum(ampResponse) &&
            ParameterSysExCodec.DecodeReadResponse(amp, ampRequest, ampResponse) == 4,
            "generic DT1 simulation and strict RQ1 response decode");
        var ns1 = registry.Require("NoiseSuppressorThreshold");
        byte[] nsRequest = ParameterSysExCodec.BuildReadRequest(ns1,
            ParameterReadIntent.ExplicitResearch);
        Check(Convert.ToHexString(nsRequest) ==
            "F041000000003311600006640000000135F7",
            "NS1 research RQ1 exact archived frame");
        byte[] nsResponse = ParameterSysExCodec.BuildSimulationDataSet(ns1, 47);
        Check(Convert.ToHexString(nsResponse) == "F041000000003312600006642F07F7" &&
            ParameterSysExCodec.DecodeReadResponse(ns1, nsRequest, nsResponse) == 47,
            "NS1 simulation DT1 matches archived 47 reply");
        var delay = registry.Require("DelayTime");
        byte[] delayRequest = ParameterSysExCodec.BuildReadRequest(delay,
            ParameterReadIntent.ExplicitResearch);
        byte[] delayResponse = ParameterSysExCodec.BuildSimulationDataSet(delay, 300);
        Check(delayRequest[15] == 2 && delayResponse[12] == 2 && delayResponse[13] == 44 &&
            ParameterSysExCodec.DecodeReadResponse(delay, delayRequest, delayResponse) == 300,
            "two-byte value uses 7-bit big-endian encoding and exact length");
        byte[] badChecksum = (byte[])ampResponse.Clone(); badChecksum[^2] ^= 1;
        Check(!ParameterSysExCodec.ValidateChecksum(badChecksum), "corrupt checksum rejected");
        Expect<InvalidDataException>(() => ParameterSysExCodec.DecodeReadResponse(amp,
            ampRequest, badChecksum), "bad checksum cannot be decoded");
        byte[] wrongRequest = (byte[])ampRequest.Clone(); wrongRequest[2] ^= 1;
        Expect<InvalidDataException>(() => ParameterSysExCodec.DecodeReadResponse(amp,
            wrongRequest, ampResponse), "request device correlation enforced");
        byte[] wrongModel = (byte[])ampResponse.Clone(); wrongModel[6] ^= 1;
        Expect<InvalidDataException>(() => ParameterSysExCodec.DecodeReadResponse(amp,
            ampRequest, wrongModel), "response model correlation enforced");
        byte[] invalidByte = (byte[])ampResponse.Clone(); invalidByte[12] = 0x80;
        Expect<InvalidDataException>(() => ParameterSysExCodec.DecodeReadResponse(amp,
            ampRequest, invalidByte), "8-bit data byte rejected");
        Expect<ArgumentOutOfRangeException>(() =>
            ParameterSysExCodec.BuildSimulationDataSet(amp, 128),
            "single byte encoding refuses overflow");
        Expect<InvalidDataException>(() => ParameterSysExCodec.DecodeValue(Array.Empty<byte>()),
            "zero-byte value rejected");
        Expect<InvalidDataException>(() => ParameterSysExCodec.DecodeReadResponse(
            registry.Require("ModulationAssignment"), ampRequest, ampResponse),
            "unmapped concept cannot decode a physical response");

        Expect<UnauthorizedAccessException>(() => ParameterSysExCodec.BuildReadRequest(
            registry.Require("Fx1Type"), ParameterReadIntent.ExplicitResearch),
            "static candidate cannot build hardware RQ1");
        Expect<UnauthorizedAccessException>(() => ParameterSysExCodec.BuildReadRequest(ns1),
            "research-only RQ1 requires explicit research intent");
        Expect<UnauthorizedAccessException>(() => ParameterSafetyPolicy.DemandGenericPhysicalWrite(
            "TemporaryGain", 95), "generic physical DT1 denied even for bounded Gain");
        Expect<UnauthorizedAccessException>(() => ParameterSafetyPolicy.DemandGenericPhysicalWrite(
            "EqLowGain", 50), "generic physical DT1 denied for EQ");
        ParameterSafetyPolicy.DemandBoundedWrite("TemporaryGain", 95,
            BoundedWriteWorkflow.Gain96To95To96);
        ParameterSafetyPolicy.DemandBoundedWrite("TemporaryGain", 96,
            BoundedWriteWorkflow.Gain96To95To96);
        Check(true, "Gain workflow admits only its demonstrated pair");
        ParameterSafetyPolicy.DemandBoundedWrite("NoiseSuppressorThreshold", 47,
            BoundedWriteWorkflow.Ns147To48To47);
        ParameterSafetyPolicy.DemandBoundedWrite("NoiseSuppressorThreshold", 48,
            BoundedWriteWorkflow.Ns147To48To47);
        Check(true, "NS1 workflow admits only its demonstrated pair");
        foreach (int invalid in new[] { -1, 0, 46, 49, 127, 128 })
            Expect<UnauthorizedAccessException>(() => ParameterSafetyPolicy.DemandBoundedWrite(
                "NoiseSuppressorThreshold", invalid, BoundedWriteWorkflow.Ns147To48To47),
                "NS1 invalid write value " + invalid + " denied");
        Expect<UnauthorizedAccessException>(() => ParameterSafetyPolicy.DemandBoundedWrite(
            "TemporaryGain", 94, BoundedWriteWorkflow.Gain96To95To96),
            "Gain value below demonstrated window denied");
        Expect<UnauthorizedAccessException>(() => ParameterSafetyPolicy.DemandBoundedWrite(
            "TemporaryGain", 97, BoundedWriteWorkflow.Gain96To95To96),
            "Gain value above demonstrated window denied");
        Expect<UnauthorizedAccessException>(() => ParameterSafetyPolicy.DemandBoundedWrite(
            "TemporaryGain", 95, BoundedWriteWorkflow.Ns147To48To47),
            "wrong workflow identity denied");
        Expect<UnauthorizedAccessException>(() => ParameterSafetyPolicy.DemandBoundedWrite(
            "EqLowGain", 50, BoundedWriteWorkflow.Gain96To95To96),
            "read-verified EQ does not inherit write permission");

        var simulated = new SimulatedParameterReadSessionFactory();
        simulated.SetValue("AmpType", 4);
        simulated.SetValue("DelayTime", 300);
        simulated.SetValue("NoiseSuppressorThreshold", 47);
        var audit = new BoundedParameterReadAuditSink(4);
        var engine = new ParameterReadEngine(simulated, audit);
        ParameterReadResult ampRead = await engine.ReadAsync("AmpType");
        Check(ampRead.Value == 4 && ampRead.Attempts == 1 &&
            ampRead.Request.SequenceEqual(ampRequest) &&
            ampRead.Response.SequenceEqual(ampResponse) &&
            simulated.SessionsOpened == simulated.SessionsClosed,
            "independent simulated read closes its session");
        ParameterReadResult delayRead = await engine.ReadAsync("DelayTime",
            ParameterReadIntent.ExplicitResearch);
        Check(delayRead.Value == 300 && delayRead.Response.SequenceEqual(delayResponse),
            "explicit research read decodes multi-byte value");
        ParameterReadResult readBack = await engine.VerifyReadBackAsync("NoiseSuppressorThreshold",
            47, ParameterReadIntent.ExplicitResearch);
        Check(readBack.Value == 47, "read-back verifies a separately authorized transaction value");
        await ExpectAsync<InvalidDataException>(() => engine.VerifyReadBackAsync(
            "NoiseSuppressorThreshold", 48, ParameterReadIntent.ExplicitResearch),
            "mismatched read-back is never reported as success");
        await ExpectAsync<UnauthorizedAccessException>(() => engine.ReadAsync("DelayTime"),
            "default engine does not auto-read research fields");
        Check(simulated.SessionsOpened == 4 && simulated.SessionsClosed == 4,
            "denied read opens no session");
        await ExpectAsync<UnauthorizedAccessException>(() => engine.ReadAsync("Fx1Type",
            ParameterReadIntent.ExplicitResearch), "mapped-only engine read denied before session");
        Check(simulated.SessionsOpened == 4,
            "mapped-only address never reaches transport");
        simulated.EnqueueFault(SimulatedParameterReadFault.Timeout);
        ParameterReadResult retried = await engine.ReadAsync("AmpType",
            options: new ParameterReadOptions(200, 2));
        Check(retried.Value == 4 && retried.Attempts == 2 &&
            simulated.SessionsOpened == 5 && simulated.SessionsClosed == 5,
            "read-only timeout retries once in same closed session");
        for (int i = 0; i < 3; i++) simulated.EnqueueFault(SimulatedParameterReadFault.Timeout);
        await ExpectAsync<TimeoutException>(() => engine.ReadAsync("AmpType",
            options: new ParameterReadOptions(200, 3)),
            "bounded repeated timeout fails after three RQ1 attempts");
        Check(simulated.SessionsOpened == simulated.SessionsClosed,
            "timeout path releases session");
        var stalled = new StalledFactory();
        await ExpectAsync<TimeoutException>(() => new ParameterReadEngine(stalled).ReadAsync(
            "AmpType", options: new ParameterReadOptions(100, 3)),
            "engine deadline stops an adapter that ignores cancellation");
        Check(stalled.Exchanges == 1 && stalled.Closed == 1,
            "noncooperative timed-out exchange is not retried and session is closed");
        foreach (SimulatedParameterReadFault fault in new[] {
            SimulatedParameterReadFault.CorruptChecksum,
            SimulatedParameterReadFault.WrongAddress,
            SimulatedParameterReadFault.WrongModel,
            SimulatedParameterReadFault.WrongDevice,
            SimulatedParameterReadFault.WrongLength,
            SimulatedParameterReadFault.InvalidDataByte })
        {
            simulated.EnqueueFault(fault);
            await ExpectAsync<InvalidDataException>(() => engine.ReadAsync("AmpType",
                options: new ParameterReadOptions(200, 3)),
                "malformed response fails closed without retry: " + fault);
        }
        simulated.EnqueueFault(SimulatedParameterReadFault.Disconnect);
        await ExpectAsync<IOException>(() => engine.ReadAsync("AmpType"),
            "simulated disconnect stops read without retry");
        Check(simulated.SessionsOpened == simulated.SessionsClosed,
            "all errors release session");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await ExpectAsync<OperationCanceledException>(() => engine.ReadAsync("AmpType",
            cancellationToken: cancelled.Token), "cancelled read opens no session");
        Check(simulated.SessionsOpened == simulated.SessionsClosed,
            "cancellation does not leak a session");
        Check(audit.Records.Count == 4 && audit.Records.All(r =>
            r.Key == "AmpType" && r.TimeUtc != default) &&
            audit.Records.Any(r => r.Outcome == "DISCONNECTED"),
            "bounded audit records raw operations and terminal error");
        Expect<ArgumentOutOfRangeException>(() => new BoundedParameterReadAuditSink(0),
            "zero audit capacity rejected");
        await ExpectAsync<ArgumentOutOfRangeException>(() => engine.ReadAsync("AmpType",
            options: new ParameterReadOptions(2000, 4)),
            "retry count cannot exceed safe bound");
        Check(simulated.SessionsOpened == simulated.SessionsClosed,
            "validation completes with no live MIDI session");

        checks += await WinMmParameterReadValidation.RunAsync();
        Console.WriteLine($"TOTAL: {checks} checks passed");
    }

    private sealed class StalledFactory : IParameterReadSessionFactory, IParameterReadSession
    {
        private readonly TaskCompletionSource<byte[]?> neverCompletes = new();
        public int Exchanges { get; private set; }
        public int Closed { get; private set; }
        public ValueTask<IParameterReadSession> OpenAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<IParameterReadSession>(this);
        public Task<byte[]?> ExchangeAsync(byte[] request, int timeoutMilliseconds,
            CancellationToken cancellationToken)
        {
            Exchanges++;
            return neverCompletes.Task; // deliberately ignores the deadline
        }
        public ValueTask DisposeAsync()
        {
            Closed++;
            return ValueTask.CompletedTask;
        }
    }
}
