#nullable enable
// Phase 4.5: a fixed, hardware-independent NS1 Threshold transaction.
// This module cannot open MIDI or write an arbitrary parameter/value.
using System;
using System.Collections.Generic;
using System.IO;
using ToneForge.Protocol;

namespace ToneForge.Ns1;

public interface INs1ThresholdTransport
{
    byte[]? Request(byte[] request, int timeoutMilliseconds);
    void Send(byte[] message, int timeoutMilliseconds);
}

// Begin and every Save must be durable before returning. An implementation that
// cannot fsync must throw; the controller never sends a DT1 after that failure.
public interface INs1ThresholdJournal
{
    string Begin(Ns1ExperimentResult prepared);
    void Save(string path, Ns1ExperimentResult current);
}

public sealed class Ns1TrafficRecord
{
    public DateTimeOffset TimeUtc { get; init; } = DateTimeOffset.UtcNow;
    public string Operation { get; init; } = "";
    public string Direction { get; init; } = "";
    public string? Hex { get; init; }
    public string Outcome { get; init; } = "";
}

public sealed class Ns1ExperimentResult
{
    public string Status { get; internal set; } = "Rejected";
    public int? OriginalValue { get; internal set; }
    public int RequestedValue => 48;
    public int? ChangedReadback { get; internal set; }
    public int? RestoredReadback { get; internal set; }
    public int? InitialOnOff { get; internal set; }
    public int? FinalOnOff { get; internal set; }
    public bool WriteAttempted { get; internal set; }
    public bool IsRestored => Status == "Restored" && OriginalValue == 47 &&
        ChangedReadback == 48 && RestoredReadback == 47 && FinalOnOff == 1;
    public string? Error { get; internal set; }
    public string? JournalPath { get; internal set; }
    public Ns1TrafficRecord[] Traffic { get; internal set; } = Array.Empty<Ns1TrafficRecord>();
}

public static class Ns1ThresholdProtocol
{
    private static readonly byte[] Model = { 0, 0, 0, 0x33 };
    private static readonly byte[] Threshold = { 0x60, 0, 0x06, 0x64 };
    private static readonly byte[] OnOff = { 0x60, 0, 0x06, 0x63 };
    private static readonly byte[] OneByte = { 0, 0, 0, 1 };
    public const byte DeviceId = 0;
    public static byte[] ModelId => (byte[])Model.Clone();
    public static byte[] ThresholdAddress => (byte[])Threshold.Clone();
    public static byte[] OnOffAddress => (byte[])OnOff.Clone();
    public static byte[] ThresholdRequest() => RolandSysEx.CreateRequest(DeviceId, Model, Threshold, OneByte);
    public static byte[] OnOffRequest() => RolandSysEx.CreateRequest(DeviceId, Model, OnOff, OneByte);

    public static byte[] ThresholdDataSet(byte value)
    {
        if (value != 47 && value != 48)
            throw new ArgumentOutOfRangeException(nameof(value), "Only NS1 Threshold 47 or 48 is authorized.");
        byte[] frame = new byte[15];
        frame[0] = 0xF0; frame[1] = 0x41; frame[2] = DeviceId;
        Buffer.BlockCopy(Model, 0, frame, 3, 4);
        frame[7] = 0x12;
        Buffer.BlockCopy(Threshold, 0, frame, 8, 4);
        frame[12] = value;
        frame[13] = RolandSysEx.Checksum(frame, 8, 5);
        frame[14] = 0xF7;
        return frame;
    }

    public static bool IsAllowedRequest(byte[]? frame) => Equal(frame, ThresholdRequest()) ||
        Equal(frame, OnOffRequest());

    public static bool IsAllowedDataSet(byte[]? frame) => Equal(frame, ThresholdDataSet(47)) ||
        Equal(frame, ThresholdDataSet(48));

    private static bool Equal(byte[]? left, byte[] right)
    {
        if (left == null || left.Length != right.Length) return false;
        for (int i = 0; i < right.Length; i++) if (left[i] != right[i]) return false;
        return true;
    }
}

public sealed class Ns1ThresholdController
{
    private readonly INs1ThresholdTransport transport;
    private readonly INs1ThresholdJournal journal;
    private readonly List<Ns1TrafficRecord> traffic = new();
    private bool writeLockedOut;

    public Ns1ThresholdController(INs1ThresholdTransport transport, INs1ThresholdJournal journal)
    {
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        this.journal = journal ?? throw new ArgumentNullException(nameof(journal));
    }

    public bool WriteLockedOut => writeLockedOut;
    public Ns1TrafficRecord[] Traffic => traffic.ToArray();
    public int ReadThreshold(int timeoutMilliseconds) => ReadOne(
        Ns1ThresholdProtocol.ThresholdRequest(), "NS1_THRESHOLD", timeoutMilliseconds);
    public int ReadOnOff(int timeoutMilliseconds) => ReadOne(
        Ns1ThresholdProtocol.OnOffRequest(), "NS1_ON_OFF", timeoutMilliseconds);

    public Ns1ExperimentResult Execute(int timeoutMilliseconds)
    {
        ValidateTimeout(timeoutMilliseconds);
        var result = new Ns1ExperimentResult();
        if (writeLockedOut)
            return Finish(result, "WriteLockedOut", "Önceki NS1 işlemi belirsiz; yeni DT1 kilitli.");

        try
        {
            int on1 = ReadOnOff(timeoutMilliseconds);
            int first = ReadThreshold(timeoutMilliseconds);
            int on2 = ReadOnOff(timeoutMilliseconds);
            int second = ReadThreshold(timeoutMilliseconds);
            result.InitialOnOff = on1;
            result.OriginalValue = first;
            if (on1 != 1 || on2 != 1 || first != 47 || second != 47)
                return Finish(result, "Rejected", "NS1 ON=1 ve iki Threshold=47 ön okuması doğrulanmadı; DT1 yok.");
        }
        catch (Exception ex)
        {
            return Finish(result, "PreReadFailed", "Ön okuma başarısız; DT1 yok: " + ex.Message);
        }

        try
        {
            result.Status = "Prepared";
            Snapshot(result);
            result.JournalPath = journal.Begin(result);
            if (string.IsNullOrWhiteSpace(result.JournalPath))
                throw new InvalidDataException("Dayanıklı günlük yolu boş.");
        }
        catch (Exception ex)
        {
            return Finish(result, "JournalFailed", "İlk değer dayanıklı günlüğe alınamadı; DT1 yok: " + ex.Message);
        }

        try { SendValue(result, 48, "ChangeAttempting", timeoutMilliseconds); }
        catch (Exception ex) { return Fault(result, "ChangeSendFailed", ex.Message); }

        try { result.ChangedReadback = ReadThreshold(timeoutMilliseconds); }
        catch (TimeoutException ex)
        {
            return RecoverAfterUnreadableChange(result, timeoutMilliseconds, ex.Message);
        }
        catch (InvalidDataException ex)
        {
            return RecoverAfterUnreadableChange(result, timeoutMilliseconds, ex.Message);
        }
        catch (Exception ex)
        {
            return Fault(result, "ChangeVerificationFailed", ex.Message);
        }
        if (result.ChangedReadback != 48)
            return Fault(result, "ChangeVerificationFailed",
                "Değişim RQ1 değeri 48 değil; yeni yazma yok.");
        try { Save(result, "ChangedVerified"); }
        catch (Exception ex) { return Fault(result, "JournalUnresolved", ex.Message); }

        try { SendValue(result, 47, "RestoreAttempting", timeoutMilliseconds); }
        catch (Exception ex) { return Fault(result, "RestoreSendFailed", ex.Message); }

        try
        {
            result.RestoredReadback = ReadThreshold(timeoutMilliseconds);
            if (result.RestoredReadback != 47)
                return Fault(result, "RestoreVerificationFailed", "Geri okuma 47 değil; geri yükleme doğrulanmadı.");
            result.FinalOnOff = ReadOnOff(timeoutMilliseconds);
            if (result.FinalOnOff != 1)
                return Fault(result, "RestoreVerificationFailed", "Son NS1 ON/OFF değeri 1 değil.");
        }
        catch (Exception ex) { return Fault(result, "RestoreVerificationFailed", ex.Message); }

        return FinishAndSave(result, "Restored", null);
    }

    private Ns1ExperimentResult RecoverAfterUnreadableChange(Ns1ExperimentResult result,
        int timeoutMilliseconds, string firstError)
    {
        // A malformed or timed-out first readback never authorizes another
        // experimental write. One fresh, fully validated RQ1 pair may justify
        // only the known-original restore frame. A disconnect gets no recovery.
        writeLockedOut = true;
        try
        {
            int on = ReadOnOff(timeoutMilliseconds);
            int value = ReadThreshold(timeoutMilliseconds);
            if (on != 1 || value != 48)
                return FinishAndSave(result, "ChangeVerificationFailed",
                    firstError + "; güvenilir kurtarma ön koşulu yok (ON=" + on + ", Threshold=" + value + ").");
            SendValue(result, 47, "RecoveryRestoreAttempting", timeoutMilliseconds);
            result.RestoredReadback = ReadThreshold(timeoutMilliseconds);
            result.FinalOnOff = ReadOnOff(timeoutMilliseconds);
            if (result.RestoredReadback != 47 || result.FinalOnOff != 1)
                return FinishAndSave(result, "RestoreVerificationFailed",
                    firstError + "; kurtarma geri okuması 47/ON=1 değil.");
            return FinishAndSave(result, "RecoveryRestored",
                "İlk değişim geri okuması bozuldu: " + firstError +
                "; ayrı kurtarmada 47 doğrulandı. Deney başarısı sayılmaz; yazma kilidi sürer.");
        }
        catch (Exception ex)
        {
            return FinishAndSave(result, "RecoveryFailed",
                firstError + "; güvenli kurtarma başarısız: " + ex.Message);
        }
    }

    private int ReadOne(byte[] request, string name, int timeoutMilliseconds)
    {
        ValidateTimeout(timeoutMilliseconds);
        Record("RQ1 " + name, "TX", request, "attempt");
        byte[]? response;
        try { response = transport.Request(request, timeoutMilliseconds); }
        catch (Exception ex)
        {
            Record("RQ1 " + name, "ERROR", null, ex.GetType().Name + ": " + ex.Message);
            throw;
        }
        if (response == null)
        {
            Record("RQ1 " + name, "ERROR", null, "timeout");
            throw new TimeoutException(name + " RQ1 zaman aşımı.");
        }
        Record("DT1 " + name, "RX", response, "received");
        if (!RolandSysEx.TryMatchReadResponse(request, response, out DataSetFrame? frame) ||
            frame == null || frame.Data.Length != 1)
        {
            Record("DT1 " + name, "ERROR", null,
                "device/model/address/length/checksum mismatch");
            throw new InvalidDataException(name + " geçersiz DT1 yanıtı.");
        }
        return frame.Data[0];
    }

    private void SendValue(Ns1ExperimentResult result, byte value, string stage,
        int timeoutMilliseconds)
    {
        byte[] frame = Ns1ThresholdProtocol.ThresholdDataSet(value);
        // Log and fsync the attempt before MIDI transmission. If saving fails,
        // no DT1 reaches the transport.
        result.WriteAttempted = true;
        Record("DT1 NS1_THRESHOLD", "TX", frame, "attempt; transport delivery unconfirmed");
        Save(result, stage);
        try
        {
            transport.Send(frame, timeoutMilliseconds);
            Record("DT1 NS1_THRESHOLD", "STATUS", null,
                "transport accepted; device state requires RQ1");
            Save(result, stage + "Sent");
        }
        catch (Exception ex)
        {
            Record("DT1 NS1_THRESHOLD", "ERROR", null,
                ex.GetType().Name + ": " + ex.Message);
            throw;
        }
    }

    private void Save(Ns1ExperimentResult result, string stage)
    {
        result.Status = stage;
        Snapshot(result);
        journal.Save(result.JournalPath!, result);
    }

    private Ns1ExperimentResult Fault(Ns1ExperimentResult result, string status, string error)
    {
        writeLockedOut = true;
        return FinishAndSave(result, status, error);
    }

    private Ns1ExperimentResult FinishAndSave(Ns1ExperimentResult result, string status, string? error)
    {
        Finish(result, status, error);
        try { journal.Save(result.JournalPath!, result); }
        catch (Exception ex)
        {
            writeLockedOut = true;
            return Finish(result, "JournalUnresolved",
                "Sonuç günlüğü yazılamadı; yeni DT1 kilitli: " + ex.Message);
        }
        return result;
    }

    private Ns1ExperimentResult Finish(Ns1ExperimentResult result, string status, string? error)
    {
        result.Status = status;
        result.Error = error;
        Snapshot(result);
        return result;
    }

    private void Snapshot(Ns1ExperimentResult result) => result.Traffic = Traffic;

    private void Record(string operation, string direction, byte[]? frame, string outcome) =>
        traffic.Add(new Ns1TrafficRecord { Operation = operation, Direction = direction,
            Hex = frame == null ? null : BitConverter.ToString(frame).Replace('-', ' '),
            Outcome = outcome });

    private static void ValidateTimeout(int timeoutMilliseconds)
    {
        if (timeoutMilliseconds is < 500 or > 10_000)
            throw new ArgumentOutOfRangeException(nameof(timeoutMilliseconds));
    }
}
