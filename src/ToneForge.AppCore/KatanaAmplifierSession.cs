#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ToneForge.Gain;
using ToneForge.Protocol;

namespace ToneForge.AppCore;

public sealed class KatanaAmplifierSession : IAmplifierSession
{
    private const string ProcessMutexName = @"Local\ToneForge-Katana-Midi-Session";
    private readonly IKatanaAdapter adapter;
    private readonly string? safetyJournalDirectory;
    private readonly SemaphoreSlim serial = new(1, 1);
    private readonly object stateLock = new();
    private readonly List<TrafficEntry> traffic = new();
    private long nextTrafficSequence;
    private DeviceSnapshot snapshot = new();
    private bool connected;
    private bool writeLockedOut;
    private bool disposed;

    internal KatanaAmplifierSession(IKatanaAdapter adapter, string? safetyJournalDirectory = null)
    {
        this.adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        this.safetyJournalDirectory = safetyJournalDirectory;
    }

    public bool IsSimulation => adapter.IsSimulation;
    public DeviceSnapshot Snapshot => CurrentSnapshot;
    public DeviceSnapshot CurrentSnapshot
    {
        get { lock (stateLock) return snapshot.Copy(); }
    }
    public IReadOnlyList<TrafficEntry> Traffic
    {
        get { lock (stateLock) return traffic.ToArray(); }
    }
    public event EventHandler? StateChanged;

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        await ExecuteAsync(token =>
        {
            token.ThrowIfCancellationRequested();
            try
            {
                ProbeInfo probe = adapter.Probe();
                connected = probe.CanConnect;
                DeviceSnapshot fresh = FromProbe(probe, connected);
                ApplyJournalGate(fresh);
                SetSnapshot(fresh);
                Record("STATUS", "Connect", "", probe.Error ?? "Cihaz oturumu hazır.");
            }
            catch (Exception ex)
            {
                connected = false;
                SetSnapshot(new DeviceSnapshot { State = ConnectionState.Error,
                    Error = ex.Message });
                Record("ERROR", "Connect", "", ex.Message);
            }
            return 0;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<DeviceSnapshot> RefreshAsync(CancellationToken cancellationToken)
    {
        return await ExecuteAsync(token =>
        {
            token.ThrowIfCancellationRequested();
            if (!connected) return CurrentSnapshot;
            ProbeInfo probe;
            try { probe = adapter.Probe(); }
            catch (Exception ex)
            {
                connected = false;
                return ReportRefreshFailure(ex.Message, ConnectionState.Error);
            }
            if (!probe.CanConnect)
            {
                connected = false;
                SetSnapshot(FromProbe(probe, false));
                Record("ERROR", "Refresh", "", probe.Error ?? "Cihaz hazır değil.");
                return CurrentSnapshot;
            }

            var fresh = FromProbe(probe, true);
            ApplyJournalGate(fresh);
            try
            {
                var sentinels = new Dictionary<string, byte>();
                foreach (VerifiedParameter parameter in ParameterCatalog.Readable)
                {
                    token.ThrowIfCancellationRequested();
                    byte value = ReadOne(parameter);
                    Assign(fresh, parameter.Key, value);
                    if (IsSentinel(parameter.Key)) sentinels[parameter.Key] = value;
                }
                // A channel change during sequential RQ1s must not yield a mixed snapshot.
                foreach (VerifiedParameter parameter in ParameterCatalog.Readable.Where(
                    p => IsSentinel(p.Key)))
                {
                    token.ThrowIfCancellationRequested();
                    byte after = ReadOne(parameter);
                    if (after != sentinels[parameter.Key])
                        throw new InvalidDataException("Yenileme sırasında kanal/parametre durumu değişti: " +
                            parameter.Key + " ilk=" + sentinels[parameter.Key] + ", son=" + after);
                }
                fresh.SampledAtUtc = DateTimeOffset.UtcNow;
                SetSnapshot(fresh);
                return CurrentSnapshot;
            }
            catch (OperationCanceledException)
            {
                Record("STATUS", "Refresh", "", "İşlem isteğiyle durdu; kalan RQ1 gönderilmedi.");
                throw;
            }
            catch (Exception ex)
            {
                ProbeInfo? afterFailure = null;
                try { afterFailure = adapter.Probe(); } catch { /* Original error is retained. */ }
                ConnectionState state = afterFailure != null && !afterFailure.CanConnect
                    ? afterFailure.State : ConnectionState.Error;
                if (state == ConnectionState.Disconnected) connected = false;
                return ReportRefreshFailure(ex.Message, state);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task DisconnectAsync()
    {
        if (disposed) return;
        await serial.WaitAsync().ConfigureAwait(false);
        try
        {
            connected = false;
            // No WinMM handle survives a Phase 2 read/send call. The logical session ends here.
            DeviceSnapshot old = CurrentSnapshot;
            SetSnapshot(new DeviceSnapshot { State = ConnectionState.Disconnected,
                DeviceLabel = old.DeviceLabel, FirmwareLabel = old.FirmwareLabel,
                InputPortName = old.InputPortName, OutputPortName = old.OutputPortName });
            Record("STATUS", "Disconnect", "", "MIDI oturumu kapatıldı.");
        }
        finally { serial.Release(); }
    }

    public async Task<GainExperimentResult> RunGainExperimentAsync(bool masterLowConfirmed,
        bool physicalKatana50Confirmed, CancellationToken cancellationToken)
    {
        return await ExecuteAsync(token => RunGainExperimentCore(masterLowConfirmed,
                physicalKatana50Confirmed, token),
            cancellationToken).ConfigureAwait(false);
    }

    private GainExperimentResult RunGainExperimentCore(bool masterLowConfirmed,
        bool physicalKatana50Confirmed, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!connected)
            return Rejected("Cihaz oturumu bağlı değil.");
        if (writeLockedOut)
            return Rejected("Önceki belirsiz yazmadan sonra yeni DT1 kilitlendi; cihaz durumu elle incelenmeli.");
        string? existingJournalProblem = AuditJournal();
        if (existingJournalProblem != null)
        {
            writeLockedOut = true;
            DeviceSnapshot unsafeSnapshot = CurrentSnapshot;
            unsafeSnapshot.GainWriteLocked = true;
            unsafeSnapshot.GainWriteLockReason = existingJournalProblem;
            SetSnapshot(unsafeSnapshot);
            return Rejected(existingJournalProblem);
        }
        if (!masterLowConfirmed)
            return Rejected("Fiziksel MASTER ses düzeyinin düşük olduğu onaylanmalı.");
        if (!IsSimulation && !physicalKatana50Confirmed)
            return Rejected("Amfinin fiziksel etiketindeki KATANA-50 modeli bu oturum için doğrulanmalı.");

        ProbeInfo probe;
        try { probe = adapter.Probe(); }
        catch (Exception ex)
        {
            DeviceSnapshot failure = CurrentSnapshot;
            failure.State = ConnectionState.Error;
            failure.Error = "Cihaz ön denetimi başarısız: " + ex.Message;
            failure.TemporaryGain = null;
            SetSnapshot(failure);
            return Rejected(failure.Error);
        }
        if (!probe.CanConnect)
        {
            connected = false;
            SetSnapshot(FromProbe(probe, false));
            return Rejected(probe.Error ?? "Cihaz hazır değil.");
        }

        var initialController = new GainController(adapter.GainTransport,
            ParameterCatalog.TemporaryGainSpec);
        int original;
        try { original = initialController.Read(ParameterCatalog.ReadTimeoutMilliseconds); }
        catch (Exception ex)
        {
            AppendGainTraffic(initialController.Traffic);
            DeviceSnapshot failure = CurrentSnapshot;
            failure.State = ConnectionState.Error;
            failure.Error = "Bağımsız ilk Gain okuması başarısız: " + ex.Message;
            failure.TemporaryGain = null;
            SetSnapshot(failure);
            return Rejected("Bağımsız ilk Gain okuması başarısız: " + ex.Message);
        }
        AppendGainTraffic(initialController.Traffic);
        if (original != 96)
            return Rejected("Yazma kapısı yalnız ilk ham Gain=96 için doğrulandı; okunan değer: " + original);
        token.ThrowIfCancellationRequested();

        string? journalPath = null;
        if (!IsSimulation || safetyJournalDirectory != null)
        {
            try { journalPath = SaveJournal(original, "Prepared", null); }
            catch (Exception ex)
            {
                return Rejected("İlk değer kalıcı günlüğe yazılamadı; DT1 gönderilmedi: " + ex.Message);
            }
        }
        // Cancellation is checked before the durable Prepared journal above. After
        // that point the bounded transaction must run to verification/restore; a
        // cancellation here would strand Prepared without any DT1 to review.
        var controller = new GainController(adapter.GainTransport,
            ParameterCatalog.TemporaryGainSpec);
        GainChangeResult change = controller.ChangeAndRestore(95,
            ParameterCatalog.ReadTimeoutMilliseconds, original);
        AppendGainTraffic(controller.Traffic);

        bool writeAttempted = controller.Traffic.Any(item =>
            item.Operation == "DT1" && item.Direction == "TX");
        bool abortedNoWrite = !writeAttempted &&
            (change.Status == "PreReadFailed" || change.Status == "PreReadChanged" ||
             change.Status == "Rejected");

        bool restored = change.Status == "Restored" && change.OriginalValue == 96 &&
            change.ChangedReadback == 95 && change.RestoredReadback == 96;
        bool uncertain = controller.WriteLockedOut ||
            change.Status == "ChangeSendFailed" ||
            change.Status == "ChangeVerificationFailed" ||
            change.Status == "RestoreSendFailed" ||
            change.Status == "RestoreVerificationFailed";
        if (uncertain || (!restored && !abortedNoWrite && journalPath != null))
        {
            writeLockedOut = true;
            DeviceSnapshot old = CurrentSnapshot;
            old.State = ConnectionState.Error;
            old.TemporaryGain = null;
            old.Error = uncertain
                ? "Gain değişiminden sonra cihaz durumu belirsiz; başka DT1 engellendi. " + change.Error
                : "Gain deneyi doğrulanmadı; güvenlik günlüğü çözülene kadar DT1 engellendi. " + change.Error;
            old.GainWriteLocked = true;
            old.GainWriteLockReason = old.Error;
            SetSnapshot(old);
        }
        else if (restored)
        {
            DeviceSnapshot old = CurrentSnapshot;
            old.TemporaryGain = 96;
            old.Error = null;
            old.SampledAtUtc = DateTimeOffset.UtcNow;
            SetSnapshot(old);
        }
        else if (abortedNoWrite)
        {
            DeviceSnapshot old = CurrentSnapshot;
            old.State = ConnectionState.Error;
            old.TemporaryGain = null;
            old.Error = "Gain ikinci ön okuması doğrulanmadı; hiç DT1 gönderilmedi. " + change.Error;
            SetSnapshot(old);
        }

        string? journalUpdateError = null;
        if (journalPath != null)
        {
            try { SaveJournal(original, abortedNoWrite ? "AbortedNoWrite" : change.Status,
                change, journalPath); }
            catch (Exception ex)
            {
                journalUpdateError = "Sonuç günlüğü güncellenemedi; yeni DT1 kilitlendi: " + ex.Message;
                writeLockedOut = true;
                DeviceSnapshot old = CurrentSnapshot;
                old.State = ConnectionState.Error;
                old.Error = journalUpdateError;
                old.GainWriteLocked = true;
                old.GainWriteLockReason = journalUpdateError;
                SetSnapshot(old);
                Record("ERROR", "Journal", "", journalUpdateError);
            }
        }
        string? error = restored ? null : change.Error ?? "Geri yükleme doğrulanamadı.";
        if (uncertain) error = "Cihaz durumu belirsiz; yeni DT1 kilitlendi. " + error;
        if (abortedNoWrite) error = "Hiç DT1 denenmedi. " + error;
        if (journalUpdateError != null) error = journalUpdateError;
        return new GainExperimentResult
        {
            Status = journalUpdateError == null ? change.Status : "JournalUnresolved",
            Original = change.OriginalValue,
            Changed = change.ChangedReadback,
            Restored = change.RestoredReadback,
            IsRestored = restored,
            Error = error,
            JournalPath = journalPath
        };
    }

    private byte ReadOne(VerifiedParameter parameter)
    {
        byte[] request = ParameterCatalog.Request(parameter);
        Record("TX", "RQ1 " + parameter.Key, Hex(request),
            "İstek hazırlandı; gönderim henüz doğrulanmadı.");
        byte[]? response;
        try { response = adapter.Request(parameter, request,
            ParameterCatalog.ReadTimeoutMilliseconds); }
        catch (Exception ex)
        {
            Record("ERROR", "RQ1 " + parameter.Key, "", ex.Message);
            throw;
        }
        if (response == null)
        {
            Record("ERROR", "RQ1 " + parameter.Key, "", "Zaman aşımı.");
            throw new TimeoutException(parameter.Key + " RQ1 zaman aşımı.");
        }
        Record("STATUS", "RQ1 " + parameter.Key, "", IsSimulation
            ? "Sanal istek tamamlandı; yanıt doğrulanıyor."
            : "WinMM isteği tamamlandı; yanıt doğrulanıyor.");
        Record("RX", "DT1 " + parameter.Key, Hex(response), "Yanıt alındı.");
        if (!RolandSysEx.TryMatchReadResponse(request, response, out DataSetFrame? frame) || frame == null)
        {
            Record("ERROR", "DT1 " + parameter.Key, "", "Cihaz/model/adres/uzunluk/checksum eşleşmedi.");
            throw new InvalidDataException(parameter.Key + " için doğrulanmamış SysEx yanıtı.");
        }
        return frame.Data[0];
    }

    private static void Assign(DeviceSnapshot state, string key, byte value)
    {
        switch (key)
        {
            case "AmpType":
                state.AmpTypeRaw = value;
                state.AmpTypeLabel = value switch
                {
                    0 => "Acoustic", 1 => "Clean", 2 => "Crunch",
                    3 => "Lead", 4 => "Brown", _ => "Bilinmeyen kod " + value
                };
                break;
            case "PanelGain": state.PanelGain = value; break;
            case "TemporaryGain": state.TemporaryGain = value; break;
            case "Volume": state.Volume = value; break;
            case "Bass": state.Bass = value; break;
            case "Middle": state.Middle = value; break;
            case "Treble": state.Treble = value; break;
            case "Presence": state.Presence = value; break;
            case "BoosterMod": state.BoosterMod = value; break;
            case "DelayFx": state.DelayFx = value; break;
            case "Reverb": state.Reverb = value; break;
            default: throw new InvalidOperationException("Doğrulanmamış parametre: " + key);
        }
    }

    private static bool IsSentinel(string key) =>
        key == "AmpType" || key == "PanelGain" || key == "TemporaryGain";

    private DeviceSnapshot ReportRefreshFailure(string message, ConnectionState state)
    {
        DeviceSnapshot failed = CurrentSnapshot;
        failed.State = state;
        failed.Error = message;
        failed.AmpTypeRaw = null;
        failed.AmpTypeLabel = "—";
        failed.PanelGain = failed.TemporaryGain = failed.Volume = null;
        failed.Bass = failed.Middle = failed.Treble = failed.Presence = null;
        failed.BoosterMod = failed.DelayFx = failed.Reverb = null;
        ApplyJournalGate(failed);
        SetSnapshot(failed);
        Record("ERROR", "Refresh", "", message);
        return CurrentSnapshot;
    }

    private static DeviceSnapshot FromProbe(ProbeInfo probe, bool connected) => new()
    {
        State = connected ? (probe.State == ConnectionState.Simulation
            ? ConnectionState.Simulation : ConnectionState.Connected) : probe.State,
        DeviceLabel = probe.DeviceLabel,
        InputPortName = probe.InputPortName,
        OutputPortName = probe.OutputPortName,
        FirmwareLabel = "Bilinmiyor",
        Error = probe.Error
    };

    private static GainExperimentResult Rejected(string error) => new()
    { Status = "Rejected", Error = error };

    private void AppendGainTraffic(IEnumerable<GainTrafficRecord> records)
    {
        foreach (GainTrafficRecord item in records)
        {
            DateTimeOffset timestamp = DateTimeOffset.TryParse(item.TimeUtc, out DateTimeOffset parsed)
                ? parsed : DateTimeOffset.UtcNow;
            Record(item.Direction, item.Operation, item.Hex ?? "", item.Outcome ?? "", timestamp);
        }
    }

    private string SaveJournal(int original, string status, GainChangeResult? change,
        string? existingPath = null)
    {
        string folder = JournalDirectory;
        Directory.CreateDirectory(folder);
        string path = existingPath ?? Path.Combine(folder,
            "gain-" + DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfff") + "-" +
            Guid.NewGuid().ToString("N") + ".json");
        var payload = new
        {
            Schema = "ToneForge.Phase3.GainExperiment.v1",
            CapturedAtUtc = DateTimeOffset.UtcNow,
            Device = CurrentSnapshot.DeviceLabel,
            Firmware = "Unknown",
            AddressHex = "60 00 00 52",
            OriginalRaw = original,
            RequestedRaw = 95,
            Status = status,
            ControllerStatus = change?.Status,
            WriteAttempted = change?.Traffic?.Any(item =>
                item.Operation == "DT1" && item.Direction == "TX") ?? false,
            ChangedReadback = change?.ChangedReadback,
            RestoredReadback = change?.RestoredReadback,
            IsRestored = change?.OriginalRestored ?? false,
            Error = change?.Error,
            TransactionTraffic = change?.Traffic,
            Traffic = Traffic
        };
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(payload,
            new JsonSerializerOptions { WriteIndented = true });
        using (var stream = new FileStream(temporary, FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            stream.Write(json);
            stream.Flush(true);
        }
        File.Move(temporary, path, true);
        Record("STATUS", "Journal", "", "Gain günlüğü: " + path);
        return path;
    }

    private string JournalDirectory => safetyJournalDirectory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ToneForge", "Evidence");

    private string? AuditJournal()
    {
        if (IsSimulation && safetyJournalDirectory == null) return null;
        return GainSafetyJournal.FindUnresolved(JournalDirectory);
    }

    private void ApplyJournalGate(DeviceSnapshot target)
    {
        string? reason = AuditJournal();
        if (reason != null)
        {
            target.GainWriteLocked = true;
            target.GainWriteLockReason = reason;
            Record("ERROR", "Gain write gate", "", reason);
        }
        if (writeLockedOut)
        {
            target.GainWriteLocked = true;
            target.GainWriteLockReason ??= "Bu oturumda belirsiz Gain yazması nedeniyle DT1 kilitlendi.";
        }
    }

    private async Task<T> ExecuteAsync<T>(Func<CancellationToken, T> action,
        CancellationToken cancellationToken)
    {
        if (disposed) throw new ObjectDisposedException(nameof(KatanaAmplifierSession));
        await serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsSimulation) return action(cancellationToken);
                using var mutex = new Mutex(false, ProcessMutexName);
                bool entered = false;
                try
                {
                    while (!entered)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try { entered = mutex.WaitOne(100); }
                        catch (AbandonedMutexException) { entered = true; }
                    }
                    return action(cancellationToken);
                }
                finally { if (entered) mutex.ReleaseMutex(); }
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally { serial.Release(); }
    }

    private void SetSnapshot(DeviceSnapshot updated)
    {
        lock (stateLock) snapshot = updated.Copy();
        EventHandler? handlers = StateChanged;
        if (handlers != null)
            foreach (EventHandler handler in handlers.GetInvocationList())
                try { handler(this, EventArgs.Empty); } catch { /* Observer cannot break a MIDI transaction. */ }
    }

    private void Record(string direction, string operation, string hex, string outcome,
        DateTimeOffset? timeUtc = null)
    {
        lock (stateLock)
        {
            traffic.Add(new TrafficEntry { TimeUtc = timeUtc ?? DateTimeOffset.UtcNow,
                Sequence = ++nextTrafficSequence,
                Direction = direction, Operation = operation, Hex = hex,
                Outcome = outcome, IsSimulation = IsSimulation });
            if (traffic.Count > 1000) traffic.RemoveRange(0, traffic.Count - 1000);
        }
    }

    private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace('-', ' ');

    public void Dispose()
    {
        if (disposed) return;
        DisconnectAsync().GetAwaiter().GetResult();
        disposed = true;
        serial.Dispose();
    }
}

public sealed class SimulatedAmplifierSession : IAmplifierSession
{
    private readonly SimulatedKatanaAdapter adapter = new();
    private readonly KatanaAmplifierSession session;
    internal SimulatedAmplifierSession(string? safetyJournalDirectory = null) =>
        session = new KatanaAmplifierSession(adapter, safetyJournalDirectory);
    public bool IsSimulation => true;
    public DeviceSnapshot Snapshot => session.Snapshot;
    public DeviceSnapshot CurrentSnapshot => session.CurrentSnapshot;
    public IReadOnlyList<TrafficEntry> Traffic => session.Traffic;
    public event EventHandler? StateChanged
    {
        add => session.StateChanged += value;
        remove => session.StateChanged -= value;
    }
    public Task ConnectAsync(CancellationToken token) => session.ConnectAsync(token);
    public Task<DeviceSnapshot> RefreshAsync(CancellationToken token) => session.RefreshAsync(token);
    public Task DisconnectAsync() => session.DisconnectAsync();
    public Task<GainExperimentResult> RunGainExperimentAsync(bool masterLowConfirmed,
        bool physicalKatana50Confirmed, CancellationToken token) =>
        session.RunGainExperimentAsync(masterLowConfirmed, physicalKatana50Confirmed, token);
    public void EnqueueReadFault(SimulatedReadFault fault) => adapter.EnqueueFault(fault);
    public void SetPanelCodeForTest(string key, int raw) => adapter.SetPanelCodeForTest(key, raw);
    public void SchedulePanelGainChangeAfterReads(int completedReads, byte newValue) =>
        adapter.SchedulePanelGainChangeAfterReads(completedReads, newValue);
    public void EnqueueGainRequestFault(SimulatedRequestFault fault) =>
        adapter.GainFaults.EnqueueRequestFault(fault);
    public void EnqueueGainSendFault(SimulatedSendFault fault) =>
        adapter.GainFaults.EnqueueSendFault(fault);
    public void DisconnectDevice() => adapter.DisconnectDevice();
    public void ReconnectDevice() => adapter.ReconnectDevice();
    public void SetTemporaryGainForTest(int raw) => adapter.SetTemporaryGainForTest(raw);
    public int ReadDelayMilliseconds
    {
        get => adapter.ReadDelayMilliseconds;
        set => adapter.ReadDelayMilliseconds = value;
    }
    public void Dispose() => session.Dispose();
}
