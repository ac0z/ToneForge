using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ToneForge.AppCore;
using ToneForge.Gain;

public static class Program
{
    private static int count;
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidDataException("FAIL: " + name);
        count++;
        Console.WriteLine("PASS: " + name);
    }

    public static async Task Main()
    {
        SnapshotComparisonValidation.Run(Check);
        var knowledge = ParameterCatalog.Knowledge;
        Check(knowledge.Count >= 52 && knowledge.Select(p => p.Key).Distinct().Count() ==
            knowledge.Count, "research catalog has unique keys and broad categories");
        Check(knowledge.Count(p => p.IndependentReadEnabled) == 11 &&
            ParameterCatalog.Readable.All(p =>
                knowledge.Any(k => k.Key == p.Key && k.AddressHex == p.AddressHex &&
                    k.DataLength == 1 && k.IndependentReadEnabled)),
            "desktop snapshot retains its eleven verified RQ1 addresses");
        Check(knowledge.Count(p => p.IndependentWriteEnabled) == 2 &&
            ParameterCatalog.FindKnowledge("TemporaryGain") is { IndependentWriteEnabled: true,
                KnownMin: 95, KnownMax: 96, EvidenceLevel: EvidenceLevel.ControlledGainWrite },
            "temporary Gain retains its bounded write experiment");
        Check(ParameterCatalog.FindKnowledge("NoiseSuppressorThreshold") is {
                AddressHex: "60 00 06 64", DataLength: 1,
                MemoryScope: MemoryScope.Temporary,
                EvidenceLevel: EvidenceLevel.ControlledNs1Write,
                IndependentReadEnabled: false, IndependentWriteEnabled: true,
                KnownMin: 47, KnownMax: 48 } ns1 &&
            ns1.EvidencePaths.Contains("evidence/phase45-ns1-experiment-2026-10-20.json") &&
            ns1.EvidencePaths.Contains("evidence/phase45-ns1-postread-2026-10-20.json") &&
            knowledge.Where(p => p.IndependentWriteEnabled).All(p =>
                p.Key is "TemporaryGain" or "NoiseSuppressorThreshold"),
            "only separately verified Gain and NS1 bounded experiments are writable");
        Check(knowledge.Where(p => p.EvidenceLevel < EvidenceLevel.IndependentRead).All(p =>
                !p.IndependentReadEnabled && !p.IndependentWriteEnabled) &&
            knowledge.Count(p => p.EvidenceLevel == EvidenceLevel.IndependentRead &&
                !p.IndependentReadEnabled && !p.IndependentWriteEnabled) == 8,
            "eight strict research CLI reads remain outside desktop snapshot and writing");
        Check(ParameterCatalog.FindKnowledge("DelayTime") is { DataLength: 2,
                IndependentReadEnabled: false, MemoryScope: MemoryScope.Temporary } &&
            ParameterCatalog.FindKnowledge("ModulationAssignment") is {
                AddressHex: null, EvidenceLevel: EvidenceLevel.Candidate },
            "multi-byte and unmapped candidate remain research-only");
        Check(knowledge.All(p => p.EvidencePaths.Count > 0 && p.Dependencies.All(d =>
                d.Key != p.Key && knowledge.Any(k => k.Key == d.Key))),
            "every catalog entry has a source and valid dependency keys");
        string[] phase4Passive = { "NoiseSuppressorRelease", "CabinetResonance",
            "GlobalEqOn", "GlobalEqType" };
        Check(phase4Passive.All(key => ParameterCatalog.FindKnowledge(key) is
            { EvidenceLevel: EvidenceLevel.PassiveTraffic, IndependentReadEnabled: false,
                IndependentWriteEnabled: false } item &&
            item.EvidencePaths.Contains("evidence/tone-studio-winmm-phase4-2026-10-20.json") &&
            item.EvidencePaths.Contains("evidence/phase4-passive-findings-2026-10-20.json")),
            "remaining Phase 4 UI and WinMM correlations do not open RQ1 or DT1");
        Check(ParameterCatalog.FindKnowledge("GlobalEqOn") is {
                AddressHex: "00 00 04 32", DataLength: 1, MemoryScope: MemoryScope.System } &&
            ParameterCatalog.FindKnowledge("GlobalEqType") is {
                AddressHex: "00 00 04 3F", DataLength: 1, MemoryScope: MemoryScope.System },
            "Global EQ switch and type are documented as system-scope metadata only");
        string[] dynamicUi = { "ReverbLevel", "EqLowGain",
            "Fx1PhaserRate", "Fx1PhaserDepth", "DelayTime", "DelayFeedback" };
        Check(dynamicUi.All(key => ParameterCatalog.FindKnowledge(key) is {
                EvidenceLevel: EvidenceLevel.IndependentRead, IndependentReadEnabled: false,
                IndependentWriteEnabled: false } item &&
                item.EvidencePaths.Contains("evidence/tone-studio-winmm-phase4-controls-2026-10-20.json") &&
                item.EvidencePaths.Contains("evidence/phase4-independent-read-summary-2026-10-20.json")) &&
            new[] { "NoiseSuppressorOn", "SignalChainPattern" }.All(key =>
                ParameterCatalog.FindKnowledge(key) is {
                    EvidenceLevel: EvidenceLevel.IndependentRead,
                    IndependentReadEnabled: false, IndependentWriteEnabled: false }),
            "six UI-correlated and two passive block research reads remain research-only");
        Check(ParameterCatalog.FindKnowledge("EqLowGain") is {
                AddressHex: "60 00 01 32", DataLength: 1 } &&
            ParameterCatalog.FindKnowledge("Fx1PhaserRate") is {
                AddressHex: "60 00 02 76", DataLength: 1 } &&
            ParameterCatalog.FindKnowledge("Fx1PhaserDepth") is {
                AddressHex: "60 00 02 77", DataLength: 1 } &&
            ParameterCatalog.FindKnowledge("DelayTime") is {
                AddressHex: "60 00 05 62", DataLength: 2 },
            "dynamic traffic validates address and single/dual-byte lengths");
        Check(dynamicUi.Select(ParameterCatalog.FindKnowledge).Where(p => p != null)
            .SelectMany(p => p!.Dependencies)
            .Any(d => d.Kind == ParameterDependencyKind.AudibleWhenEnabled) &&
            !knowledge.SelectMany(p => p.Dependencies).Any(d =>
                d.Note.Contains("düzenlemek için açık")),
            "effect enable relation is audibility context rather than edit permission");
        var forged = new VerifiedParameter("Fx1Type", 0x60, 0, 1, 0x41,
            CapabilityLevel.ReadOnly, "installed map only");
        bool forgedRejected = false;
        try { ParameterCatalog.Request(forged); }
        catch (InvalidOperationException) { forgedRejected = true; }
        Check(forgedRejected, "mapped-only address cannot create an independent RQ1");

        using (var session = AmplifierSessionFactory.CreateSimulation())
        {
            Check(session.IsSimulation, "simulation isolation");
            await session.ConnectAsync(CancellationToken.None);
            Check(session.CurrentSnapshot.State == ConnectionState.Simulation, "simulation connect");
            DeviceSnapshot snapshot = await session.RefreshAsync(CancellationToken.None);
            Check(snapshot.AmpTypeRaw == 4 && snapshot.AmpTypeLabel == "Brown", "Amp Type read");
            Check(snapshot.PanelGain == 95 && snapshot.TemporaryGain == 96, "separate Gain addresses");
            Check(snapshot.Volume == 49 && snapshot.Bass == 54 && snapshot.Middle == 54 &&
                snapshot.Treble == 51 && snapshot.Presence == 16, "panel volume and EQ reads");
            Check(snapshot.BoosterMod == 0 && snapshot.DelayFx == 0 && snapshot.Reverb == 0,
                "combined effect selector reads");
            Check(ParameterCatalog.Readable.All(p => snapshot.GetRawValue(p.Key) != null) &&
                snapshot.GetRawValue("Fx1Type") == null &&
                snapshot.GetRawValue("ModulationAssignment") == null,
                "simulation exposes live values only for independently read parameters");
            Check(session.Traffic.Count(e => e.Direction == "TX" && e.Operation.StartsWith("RQ1")) == 14,
                "eleven whitelisted RQ1 plus three coherence sentinels");
            GainExperimentResult rejected = await session.RunGainExperimentAsync(false, true,
                CancellationToken.None);
            Check(rejected.Status == "Rejected" && !session.Traffic.Any(e =>
                e.Operation == "DT1" && e.Direction == "TX"), "MASTER confirmation gate");
            GainExperimentResult result = await session.RunGainExperimentAsync(true, true,
                CancellationToken.None);
            Check(result.IsRestored && result.Original == 96 && result.Changed == 95 &&
                result.Restored == 96, "verified 96 to 95 to 96 transaction");
            Check(session.Traffic.Count(e => e.Operation == "DT1" && e.Direction == "TX") == 2,
                "only two temporary Gain DT1 frames");
            Check(session.CurrentSnapshot.TemporaryGain == 96, "confirmed Gain snapshot");
            await session.DisconnectAsync();
            Check(session.CurrentSnapshot.State == ConnectionState.Disconnected, "logical disconnect");
        }

        using (var session = AmplifierSessionFactory.CreateSimulation())
        {
            await session.ConnectAsync(CancellationToken.None);
            session.SetPanelCodeForTest("AmpType", 3);
            session.SetPanelCodeForTest("BoosterMod", 57);
            session.SetPanelCodeForTest("DelayFx", 78);
            session.SetPanelCodeForTest("Reverb", 18);
            DeviceSnapshot observed = await session.RefreshAsync(CancellationToken.None);
            Check(observed.AmpTypeLabel == "Lead" && observed.BoosterMod == 57 &&
                observed.DelayFx == 78 && observed.Reverb == 18 &&
                observed.TemporaryGain == 96,
                "simulation can replay observed nonzero PANEL selector codes without inventing DSP values");
            Check(!session.Traffic.Any(e => e.Operation == "DT1" && e.Direction == "TX"),
                "simulation panel replay is read-only");
            bool invalidKeyRejected = false;
            bool invalidByteRejected = false;
            try { session.SetPanelCodeForTest("DelayTime", 50); }
            catch (ArgumentException) { invalidKeyRejected = true; }
            try { session.SetPanelCodeForTest("BoosterMod", 128); }
            catch (ArgumentOutOfRangeException) { invalidByteRejected = true; }
            Check(invalidKeyRejected && invalidByteRejected,
                "simulation refuses candidate keys and non-MIDI data bytes");
        }

        using (var session = AmplifierSessionFactory.CreateSimulation())
        {
            await session.ConnectAsync(CancellationToken.None);
            GainExperimentResult result = await session.RunGainExperimentAsync(true, false,
                CancellationToken.None);
            Check(result.IsRestored && session.IsSimulation,
                "virtual device does not require physical model label");
        }

        string physicalGateDirectory = Path.Combine(Path.GetTempPath(),
            "ToneForgeAppCoreValidation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(physicalGateDirectory);
        try
        {
            var fake = new FakeHardwareAdapter();
            using var session = new KatanaAmplifierSession(fake, physicalGateDirectory);
            await session.ConnectAsync(CancellationToken.None);
            GainExperimentResult rejected = await session.RunGainExperimentAsync(true, false,
                CancellationToken.None);
            Check(rejected.Status == "Rejected" && rejected.Error!.Contains("KATANA-50") &&
                fake.RequestCount == 0 && fake.SendCount == 0,
                "hardware model confirmation gate blocks all RQ1 and DT1");
        }
        finally { Directory.Delete(physicalGateDirectory); }

        foreach (SimulatedReadFault fault in new[] { SimulatedReadFault.CorruptChecksum,
            SimulatedReadFault.WrongAddress, SimulatedReadFault.WrongModel,
            SimulatedReadFault.WrongDevice, SimulatedReadFault.WrongLength,
            SimulatedReadFault.Timeout })
        {
            using var session = AmplifierSessionFactory.CreateSimulation();
            await session.ConnectAsync(CancellationToken.None);
            session.EnqueueReadFault(fault);
            DeviceSnapshot snapshot = await session.RefreshAsync(CancellationToken.None);
            Check(snapshot.State == ConnectionState.Error && snapshot.AmpTypeRaw == null,
                "read fault " + fault + " rejected without stale value");
            Check(!session.Traffic.Any(e => e.Operation == "DT1" && e.Direction == "TX"),
                "read fault " + fault + " does not write");
        }

        using (var session = AmplifierSessionFactory.CreateSimulation())
        {
            await session.ConnectAsync(CancellationToken.None);
            session.EnqueueReadFault(SimulatedReadFault.Disconnect);
            DeviceSnapshot snapshot = await session.RefreshAsync(CancellationToken.None);
            Check(snapshot.State == ConnectionState.Disconnected && snapshot.TemporaryGain == null,
                "disconnection becomes visible");
        }

        using (var session = AmplifierSessionFactory.CreateSimulation())
        {
            await session.ConnectAsync(CancellationToken.None);
            session.SchedulePanelGainChangeAfterReads(11, 94);
            DeviceSnapshot snapshot = await session.RefreshAsync(CancellationToken.None);
            Check(snapshot.State == ConnectionState.Error && snapshot.PanelGain == null &&
                snapshot.TemporaryGain == null && snapshot.Error!.Contains("değişti"),
                "mid-refresh channel or panel change invalidates atomic snapshot");
        }

        using (var session = AmplifierSessionFactory.CreateSimulation())
        {
            await session.ConnectAsync(CancellationToken.None);
            session.SetTemporaryGainForTest(95);
            GainExperimentResult result = await session.RunGainExperimentAsync(true, true,
                CancellationToken.None);
            Check(result.Status == "Rejected" && result.Error!.Contains("96") &&
                !session.Traffic.Any(e => e.Operation == "DT1" && e.Direction == "TX"),
                "original 96 is mandatory; no transaction write");
        }

        using (var session = AmplifierSessionFactory.CreateSimulation())
        {
            await session.ConnectAsync(CancellationToken.None);
            session.EnqueueGainSendFault(ToneForge.Gain.SimulatedSendFault.None);
            session.EnqueueGainSendFault(ToneForge.Gain.SimulatedSendFault.Ignore);
            GainExperimentResult result = await session.RunGainExperimentAsync(true, true,
                CancellationToken.None);
            Check(!result.IsRestored && result.Status == "RestoreVerificationFailed",
                "restore failure reported");
            Check(session.CurrentSnapshot.State == ConnectionState.Error &&
                session.CurrentSnapshot.TemporaryGain == null, "unknown Gain not shown as verified");
            GainExperimentResult retry = await session.RunGainExperimentAsync(true, true,
                CancellationToken.None);
            Check(retry.Status == "Rejected" && retry.Error!.Contains("kilitlendi"),
                "write locked after uncertain restore");
        }

        string journalDirectory = Path.Combine(Path.GetTempPath(),
            "ToneForgeAppCoreValidation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(journalDirectory);
        try
        {
            using (var session = AmplifierSessionFactory.CreateSimulationForValidation(journalDirectory))
            {
                await session.ConnectAsync(CancellationToken.None);
                session.EnqueueGainSendFault(ToneForge.Gain.SimulatedSendFault.None);
                session.EnqueueGainSendFault(ToneForge.Gain.SimulatedSendFault.Ignore);
                GainExperimentResult failed = await session.RunGainExperimentAsync(true, true,
                    CancellationToken.None);
                Check(!failed.IsRestored && failed.JournalPath != null &&
                    File.Exists(failed.JournalPath), "failed transaction journal persisted");
            }
            using (var restarted = AmplifierSessionFactory.CreateSimulationForValidation(journalDirectory))
            {
                await restarted.ConnectAsync(CancellationToken.None);
                Check(restarted.CurrentSnapshot.GainWriteLocked &&
                    restarted.CurrentSnapshot.GainWriteLockReason != null,
                    "unresolved journal lock survives session restart");
                GainExperimentResult rejected = await restarted.RunGainExperimentAsync(true, true,
                    CancellationToken.None);
                Check(rejected.Status == "Rejected" && !restarted.Traffic.Any(e =>
                    e.Operation == "DT1" && e.Direction == "TX"),
                    "mode or restart cannot bypass persistent write lock");
            }
            File.WriteAllText(Path.Combine(journalDirectory, "gain-corrupt.json"), "not-json");
            Check(GainSafetyJournal.FindUnresolved(journalDirectory) != null,
                "corrupt journal fails closed");
        }
        finally
        {
            foreach (string file in Directory.GetFiles(journalDirectory)) File.Delete(file);
            Directory.Delete(journalDirectory);
        }

        string safeAbortDirectory = Path.Combine(Path.GetTempPath(),
            "ToneForgeAppCoreValidation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(safeAbortDirectory);
        try
        {
            using (var session = AmplifierSessionFactory.CreateSimulationForValidation(safeAbortDirectory))
            {
                await session.ConnectAsync(CancellationToken.None);
                session.EnqueueGainRequestFault(ToneForge.Gain.SimulatedRequestFault.None);
                session.EnqueueGainRequestFault(ToneForge.Gain.SimulatedRequestFault.Timeout);
                GainExperimentResult aborted = await session.RunGainExperimentAsync(true, true,
                    CancellationToken.None);
                Check(aborted.Status == "PreReadFailed" && !session.Traffic.Any(e =>
                    e.Operation == "DT1" && e.Direction == "TX"),
                    "second pre-read timeout aborts before DT1");
                Check(session.CurrentSnapshot.State == ConnectionState.Error &&
                    session.CurrentSnapshot.TemporaryGain == null &&
                    !session.CurrentSnapshot.GainWriteLocked,
                    "no-write abort clears unverified Gain without permanent lock");
                Check(aborted.JournalPath != null &&
                    File.ReadAllText(aborted.JournalPath).Contains("AbortedNoWrite") &&
                    GainSafetyJournal.FindUnresolved(safeAbortDirectory) == null,
                    "no-write abort journal is resolved");
            }
            using (var restarted = AmplifierSessionFactory.CreateSimulationForValidation(safeAbortDirectory))
            {
                await restarted.ConnectAsync(CancellationToken.None);
                Check(!restarted.CurrentSnapshot.GainWriteLocked,
                    "no-write abort permits a later reviewed experiment");
            }
            File.WriteAllText(Path.Combine(safeAbortDirectory, "gain-crash.json"),
                "{\"Schema\":\"ToneForge.Phase3.GainExperiment.v1\",\"Status\":\"Prepared\"}");
            Check(GainSafetyJournal.FindUnresolved(safeAbortDirectory) != null,
                "crashed Prepared journal remains locked");
        }
        finally
        {
            foreach (string file in Directory.GetFiles(safeAbortDirectory)) File.Delete(file);
            Directory.Delete(safeAbortDirectory);
        }

        string restoredDirectory = Path.Combine(Path.GetTempPath(),
            "ToneForgeAppCoreValidation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(restoredDirectory);
        try
        {
            using (var session = AmplifierSessionFactory.CreateSimulationForValidation(restoredDirectory))
            {
                await session.ConnectAsync(CancellationToken.None);
                GainExperimentResult restored = await session.RunGainExperimentAsync(true, true,
                    CancellationToken.None);
                Check(restored.IsRestored && restored.JournalPath != null &&
                    File.Exists(restored.JournalPath), "verified restore journal persisted");
                Check(GainSafetyJournal.FindUnresolved(restoredDirectory) == null,
                    "verified restore journal resolves durable gate");
            }
            using (var restarted = AmplifierSessionFactory.CreateSimulationForValidation(restoredDirectory))
            {
                await restarted.ConnectAsync(CancellationToken.None);
                Check(!restarted.CurrentSnapshot.GainWriteLocked,
                    "verified restore remains cleared after restart");
            }
        }
        finally
        {
            foreach (string file in Directory.GetFiles(restoredDirectory)) File.Delete(file);
            Directory.Delete(restoredDirectory);
        }

        using (var session = AmplifierSessionFactory.CreateSimulation())
        {
            await session.ConnectAsync(CancellationToken.None);
            for (int i = 0; i < 30; i++)
                await session.RefreshAsync(CancellationToken.None);
            TrafficEntry[] entries = session.Traffic.ToArray();
            Check(entries.Length == 1000 && entries[0].Sequence > 1 &&
                entries.Zip(entries.Skip(1)).All(pair => pair.First.Sequence < pair.Second.Sequence),
                "bounded diagnostics retain monotonic sequence after trimming");
        }

        using (var session = AmplifierSessionFactory.CreateSimulation())
        {
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            try
            {
                await session.ConnectAsync(cancel.Token);
                throw new InvalidDataException("Cancellation was ignored");
            }
            catch (OperationCanceledException) { }
            Check(session.Traffic.Count == 0, "pre-cancelled connect sends nothing");
        }

        Console.WriteLine($"TOTAL: {count} checks passed");
    }

    private sealed class FakeHardwareAdapter : IKatanaAdapter, IGainSysExTransport
    {
        public bool IsSimulation => false;
        public int RequestCount { get; private set; }
        public int SendCount { get; private set; }
        public ProbeInfo Probe() => new() { State = ConnectionState.Available,
            DeviceLabel = "Fake hardware; no MIDI port" };
        public IGainSysExTransport GainTransport => this;
        public byte[]? Request(VerifiedParameter parameter, byte[] request, int timeoutMilliseconds)
        {
            RequestCount++;
            throw new InvalidOperationException("Hardware request must not run in validation");
        }
        public byte[] Request(byte[] request, int timeoutMilliseconds)
        {
            RequestCount++;
            throw new InvalidOperationException("Gain request must not run in validation");
        }
        public void Send(byte[] message, int timeoutMilliseconds)
        {
            SendCount++;
            throw new InvalidOperationException("Gain send must not run in validation");
        }
    }
}
