// Phase 4.5: narrowly allowlisted NS1 threshold transport, with one WinMM
// owner for the complete read/change/verify/restore transaction.
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using ToneForge.AppCore;
using ToneForge.Gain;
using ToneForge.Ns1;
using ToneForge.Protocol;

public sealed class ToneForgeMidiNs1Transport : INs1ThresholdTransport, IDisposable
{
    private const string MutexName = @"Local\ToneForge-Katana-Midi-Session";
    private static readonly byte[] Model = { 0, 0, 0, 0x33 };
    private static readonly byte[] OneByte = { 0, 0, 0, 1 };
    private static readonly byte[] OnAddress = { 0x60, 0, 0x06, 0x63 };
    private static readonly byte[] ThresholdAddress = { 0x60, 0, 0x06, 0x64 };
    private static readonly byte[] OnRequest = RolandSysEx.CreateRequest(0, Model, OnAddress, OneByte);
    private static readonly byte[] ThresholdRequest = RolandSysEx.CreateRequest(0, Model, ThresholdAddress, OneByte);
    private static readonly byte[] ChangeFrame = GainController.CreateSingleByteDataSet(
        0, Model, ThresholdAddress, 48);
    private static readonly byte[] RestoreFrame = GainController.CreateSingleByteDataSet(
        0, Model, ThresholdAddress, 47);

    private readonly Mutex gate = new(false, MutexName);
    private bool entered;
    private bool disposed;

    public ToneForgeMidiNs1Transport()
    {
        try
        {
            try { entered = gate.WaitOne(0); }
            catch (AbandonedMutexException) { entered = true; }
            if (!entered) throw new IOException("TONEFORGE MIDI oturumu meşgul.");
            EnsureExclusiveClient();
            EnsureUniquePorts();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static bool IsAllowedRequest(byte[] request) =>
        Equal(request, OnRequest) || Equal(request, ThresholdRequest);

    public static bool IsAllowedDataSet(byte[] message) =>
        Equal(message, ChangeFrame) || Equal(message, RestoreFrame);

    public byte[] Request(byte[] request, int timeoutMilliseconds)
    {
        CheckOpen();
        if (!IsAllowedRequest(request))
            throw new InvalidOperationException("Yalnız NS1 ON/OFF ve Threshold tek bayt RQ1 izinli.");
        ValidateTimeout(timeoutMilliseconds);
        EnsureExclusiveClient();
        string key = Equal(request, OnRequest) ? "NS1_ON_OFF" : "NS1_THRESHOLD";
        ToneForgeReadResult result = ToneForgeMidiRead.ReadNs1Strict(
            key, timeoutMilliseconds);
        if (result == null) throw new IOException("WinMM NS1 okuyucusu sonuç döndürmedi.");
        if (!string.Equals(result.SentHex, Hex(request), StringComparison.Ordinal))
            throw new InvalidDataException("WinMM farklı bir RQ1 gönderdi.");
        if (!string.IsNullOrEmpty(result.Error))
        {
            if (result.Error.StartsWith("Unexpected MIDI SysEx", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(result.ReceivedHex))
                return ParseHex(result.ReceivedHex);
            throw new IOException("WinMM NS1 okuma hatası: " + result.Error);
        }
        // Return an unexpected raw frame too: the controller records it and
        // rejects its device/model/address/length/checksum instead of masking it.
        if (!string.IsNullOrWhiteSpace(result.ReceivedHex))
            return ParseHex(result.ReceivedHex);
        if (result.TimedOut) return null;
        throw new InvalidDataException("NS1 RQ1 yanıtı boş geldi.");
    }

    public void Send(byte[] message, int timeoutMilliseconds)
    {
        CheckOpen();
        if (!IsAllowedDataSet(message))
            throw new InvalidOperationException("Yalnız NS1 Threshold geçici 47/48 DT1 izinli.");
        ParameterSafetyPolicy.DemandBoundedWrite("NoiseSuppressorThreshold", message[12],
            BoundedWriteWorkflow.Ns147To48To47);
        ValidateTimeout(timeoutMilliseconds);
        EnsureExclusiveClient();
        uint outputId = ToneForgeMidiGainTransport.FindUniqueKatanaOutput();
        ToneForgeMidiGainTransport.Transmit(outputId, message, timeoutMilliseconds);
    }

    private static void EnsureUniquePorts()
    {
        int input = 0, output = 0;
        foreach (ToneForgeMidiPort port in ToneForgeMidiIdentity.ListPorts())
        {
            if (port.ResultCode != 0 ||
                !string.Equals(port.Name, "KATANA", StringComparison.OrdinalIgnoreCase)) continue;
            if (port.Direction == "Input") input++;
            if (port.Direction == "Output") output++;
        }
        if (input != 1 || output != 1)
            throw new IOException("Tek bir KATANA WinMM giriş/çıkış çifti gerekli.");
    }

    private static void EnsureExclusiveClient()
    {
        foreach (string processName in new[] {
            "BOSS TONE STUDIO for KATANA", "ToneForge.Desktop",
            "ToneForge.HardwareProbe", "ToneForge.PassiveReadProbe" })
        {
            Process[] processes = Process.GetProcessesByName(processName);
            try
            {
                if (processes.Length != 0)
                    throw new IOException(processName + " açık; MIDI erişimi reddedildi.");
            }
            finally { foreach (Process process in processes) process.Dispose(); }
        }
        foreach (Process process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.MainWindowTitle.StartsWith("TONEFORGE",
                        StringComparison.OrdinalIgnoreCase))
                        throw new IOException("TONEFORGE arayüzü açık; MIDI erişimi reddedildi.");
                }
                catch (System.ComponentModel.Win32Exception) { }
                catch (InvalidOperationException) { }
            }
        }
    }

    private static void ValidateTimeout(int value)
    {
        if (value < 500 || value > 10_000)
            throw new ArgumentOutOfRangeException(nameof(value));
    }

    private void CheckOpen()
    {
        if (disposed || !entered) throw new ObjectDisposedException(nameof(ToneForgeMidiNs1Transport));
    }

    private static byte[] ParseHex(string value)
    {
        string[] tokens = value.Split(new[] { ' ', '\t', '\r', '\n' },
            StringSplitOptions.RemoveEmptyEntries);
        byte[] bytes = new byte[tokens.Length];
        for (int i = 0; i < tokens.Length; i++) bytes[i] = Convert.ToByte(tokens[i], 16);
        return bytes;
    }

    private static bool Equal(byte[] a, byte[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace('-', ' ');

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (entered)
        {
            gate.ReleaseMutex();
            entered = false;
        }
        gate.Dispose();
    }
}
