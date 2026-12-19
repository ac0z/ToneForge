#nullable enable
// No WinMM, USB, or physical MIDI access: NS1 transaction test double.
using System;
using System.Collections.Generic;
using System.IO;
using ToneForge.Protocol;

namespace ToneForge.Ns1;

public enum Ns1SimRequestFault
{
    None, Timeout, Disconnect, WrongDevice, WrongModel, WrongAddress,
    WrongLength, CorruptChecksum, WrongValue
}

public enum Ns1SimSendFault
{
    None, Ignore, Disconnect
}

public sealed class SimulatedNs1Transport : INs1ThresholdTransport
{
    private readonly Queue<Ns1SimRequestFault> requestFaults = new();
    private readonly Queue<Ns1SimSendFault> sendFaults = new();
    private readonly List<byte[]> sentFrames = new();
    private int threshold;
    private int onOff;

    public SimulatedNs1Transport(int initialThreshold = 47, byte initialOnOff = 1)
    {
        if (initialThreshold < 0 || initialThreshold > 127)
            throw new ArgumentOutOfRangeException(nameof(initialThreshold));
        if (initialOnOff > 1) throw new ArgumentOutOfRangeException(nameof(initialOnOff));
        threshold = initialThreshold;
        onOff = initialOnOff;
        StoredPresetThreshold = initialThreshold;
    }

    public int RequestCount { get; private set; }
    public int SendCount { get; private set; }
    public bool IsConnected { get; private set; } = true;
    public int WorkingThreshold => threshold;
    public int WorkingOnOff => onOff;
    public int StoredPresetThreshold { get; }
    public IReadOnlyList<byte[]> SentFrames => sentFrames.AsReadOnly();
    public void EnqueueRequestFault(Ns1SimRequestFault fault) => requestFaults.Enqueue(fault);
    public void EnqueueSendFault(Ns1SimSendFault fault) => sendFaults.Enqueue(fault);
    public void Disconnect() => IsConnected = false;
    public void SetThresholdForTest(int raw)
    {
        if (raw < 0 || raw > 127) throw new ArgumentOutOfRangeException(nameof(raw));
        threshold = raw;
    }

    public byte[]? Request(byte[] request, int timeoutMilliseconds)
    {
        EnsureConnected();
        if (!Ns1ThresholdProtocol.IsAllowedRequest(request))
            throw new InvalidDataException("Sanal NS1 yalnız izinli tek bayt RQ1 kabul eder.");
        RequestCount++;
        Ns1SimRequestFault fault = requestFaults.Count == 0 ? Ns1SimRequestFault.None : requestFaults.Dequeue();
        if (fault == Ns1SimRequestFault.Disconnect)
        {
            IsConnected = false;
            throw new IOException("Sanal MIDI bağlantısı kesildi.");
        }
        if (fault == Ns1SimRequestFault.Timeout) return null;

        bool thresholdRequest = Equal(request, Ns1ThresholdProtocol.ThresholdRequest());
        byte[] model = Ns1ThresholdProtocol.ModelId;
        byte[] address = thresholdRequest ? Ns1ThresholdProtocol.ThresholdAddress :
            Ns1ThresholdProtocol.OnOffAddress;
        byte device = Ns1ThresholdProtocol.DeviceId;
        if (fault == Ns1SimRequestFault.WrongDevice) device++;
        if (fault == Ns1SimRequestFault.WrongModel) model[3]++;
        if (fault == Ns1SimRequestFault.WrongAddress) address[3]++;
        byte[] data = { (byte)(thresholdRequest ? threshold : onOff) };
        if (fault == Ns1SimRequestFault.WrongValue)
            data[0] = thresholdRequest ? (byte)49 : (byte)0;
        if (fault == Ns1SimRequestFault.WrongLength)
            data = new byte[] { data[0], 0 };
        byte[] frame = new byte[14 + data.Length];
        frame[0] = 0xF0; frame[1] = 0x41; frame[2] = device;
        Buffer.BlockCopy(model, 0, frame, 3, 4); frame[7] = 0x12;
        Buffer.BlockCopy(address, 0, frame, 8, 4);
        Buffer.BlockCopy(data, 0, frame, 12, data.Length);
        frame[^2] = RolandSysEx.Checksum(frame, 8, 4 + data.Length);
        frame[^1] = 0xF7;
        if (fault == Ns1SimRequestFault.CorruptChecksum)
            frame[^2] = (byte)((frame[^2] + 1) & 0x7F);
        return frame;
    }

    public void Send(byte[] message, int timeoutMilliseconds)
    {
        EnsureConnected();
        if (!Ns1ThresholdProtocol.IsAllowedDataSet(message))
            throw new InvalidDataException("Sanal NS1 yalnız Threshold 47/48 geçici DT1 kabul eder.");
        SendCount++;
        sentFrames.Add((byte[])message.Clone());
        Ns1SimSendFault fault = sendFaults.Count == 0 ? Ns1SimSendFault.None : sendFaults.Dequeue();
        if (fault == Ns1SimSendFault.Disconnect)
        {
            IsConnected = false;
            throw new IOException("Sanal MIDI bağlantısı kesildi; DT1 teslimi belirsiz.");
        }
        if (fault == Ns1SimSendFault.Ignore) return;
        DataSetFrame? parsed;
        if (!RolandSysEx.TryParseDataSet(message, out parsed) || parsed == null)
            throw new InvalidDataException("Sanal DT1 geçersiz.");
        threshold = parsed.Data[0];
    }

    private void EnsureConnected()
    {
        if (!IsConnected) throw new IOException("Sanal MIDI bağlantısı kesildi.");
    }

    private static bool Equal(byte[] left, byte[] right)
    {
        if (left.Length != right.Length) return false;
        for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
        return true;
    }
}
