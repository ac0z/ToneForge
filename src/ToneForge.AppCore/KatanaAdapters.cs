#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using ToneForge.Gain;
using ToneForge.Protocol;

namespace ToneForge.AppCore;

internal sealed class ProbeInfo
{
    public ConnectionState State { get; init; }
    public string DeviceLabel { get; init; } = "—";
    public string InputPortName { get; init; } = "—";
    public string OutputPortName { get; init; } = "—";
    public string? Error { get; init; }
    public bool CanConnect => State == ConnectionState.Available || State == ConnectionState.Simulation;
}

internal interface IKatanaAdapter
{
    bool IsSimulation { get; }
    ProbeInfo Probe();
    byte[]? Request(VerifiedParameter parameter, byte[] request, int timeoutMilliseconds);
    IGainSysExTransport GainTransport { get; }
}

internal sealed class HardwareKatanaAdapter : IKatanaAdapter
{
    private readonly IGainSysExTransport gainTransport = new PreflightGainTransport();
    public bool IsSimulation => false;
    public IGainSysExTransport GainTransport => gainTransport;

    public ProbeInfo Probe()
    {
        int count = SetupApiKatanaDetector.CountPresentKatanaUsbDevices();
        if (count == 0)
            return new ProbeInfo { State = ConnectionState.Disconnected,
                Error = "KATANA USB VID_0582&PID_01D8 bağlı değil." };
        if (count != 1)
            return new ProbeInfo { State = ConnectionState.Error,
                Error = "Birden fazla eşleşen KATANA USB aygıtı var; port seçimi belirsiz." };

        const string label = "KATANA USB (alt model doğrulanmadı)";
        if (ToneStudioIsRunning())
            return new ProbeInfo { State = ConnectionState.Busy, DeviceLabel = label,
                Error = "BOSS Tone Studio açık. MIDI port çakışmasını önlemek için kapatın." };

        ToneForgeMidiPort[] ports = ToneForgeMidiIdentity.ListPorts();
        ToneForgeMidiPort[] inputs = ports.Where(p => p.Direction == "Input" && p.ResultCode == 0 &&
            string.Equals(p.Name, "KATANA", StringComparison.OrdinalIgnoreCase)).ToArray();
        ToneForgeMidiPort[] outputs = ports.Where(p => p.Direction == "Output" && p.ResultCode == 0 &&
            string.Equals(p.Name, "KATANA", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (inputs.Length != 1 || outputs.Length != 1)
            return new ProbeInfo { State = ConnectionState.Error, DeviceLabel = label,
                InputPortName = inputs.Length == 1 ? inputs[0].Name : "—",
                OutputPortName = outputs.Length == 1 ? outputs[0].Name : "—",
                Error = "Tam bir KATANA MIDI giriş/çıkış çifti bulunamadı. DAW CTRL ve CTRL portları kullanılmaz." };
        return new ProbeInfo { State = ConnectionState.Available, DeviceLabel = label,
            InputPortName = inputs[0].Name, OutputPortName = outputs[0].Name };
    }

    public byte[]? Request(VerifiedParameter parameter, byte[] request, int timeoutMilliseconds)
    {
        if (!ParameterCatalog.Readable.Contains(parameter) ||
            !Equal(request, ParameterCatalog.Request(parameter)))
            throw new InvalidOperationException("Doğrulanmamış RQ1 adresi engellendi.");
        EnsureReady();
        ToneForgeReadResult result = parameter.Key switch
        {
            "AmpType" => ToneForgeMidiRead.ReadAmpType(timeoutMilliseconds),
            "PanelGain" => ToneForgeMidiRead.ReadGainPanel(timeoutMilliseconds),
            "TemporaryGain" => ToneForgeMidiRead.ReadGainTemporary(timeoutMilliseconds),
            _ => ToneForgeMidiRead.ReadKnownPanel(parameter.Key, timeoutMilliseconds)
        };
        if (result == null) throw new IOException("WinMM okuyucusu sonuç döndürmedi.");
        if (!string.Equals(result.SentHex, Hex(request), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("WinMM okuyucusunun gönderdiği RQ1 beklenenden farklı.");
        if (!string.IsNullOrWhiteSpace(result.Error))
            throw new IOException("WinMM RQ1 hatası: " + result.Error);
        if (string.IsNullOrWhiteSpace(result.ReceivedHex))
            return result.TimedOut ? null : throw new InvalidDataException("Boş WinMM yanıtı.");
        return ParseHex(result.ReceivedHex);
    }

    private static void EnsureReady()
    {
        ProbeInfo probe = new HardwareKatanaAdapter().Probe();
        if (!probe.CanConnect) throw new IOException(probe.Error ?? "KATANA hazır değil.");
    }

    private static bool ToneStudioIsRunning()
    {
        Process[] processes = Process.GetProcessesByName("BOSS TONE STUDIO for KATANA");
        try { return processes.Length != 0; }
        finally { foreach (Process process in processes) process.Dispose(); }
    }

    private sealed class PreflightGainTransport : IGainSysExTransport
    {
        private readonly ToneForgeMidiGainTransport legacy = new ToneForgeMidiGainTransport();
        public byte[] Request(byte[] request, int timeoutMilliseconds)
        {
            EnsureReady();
            return legacy.Request(request, timeoutMilliseconds);
        }
        public void Send(byte[] message, int timeoutMilliseconds)
        {
            EnsureReady();
            legacy.Send(message, timeoutMilliseconds);
        }
    }

    private static bool Equal(byte[]? left, byte[] right) =>
        left != null && left.SequenceEqual(right);

    private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace('-', ' ');

    private static byte[] ParseHex(string hex)
    {
        string[] tokens = hex.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return tokens.Select(t => Convert.ToByte(t, 16)).ToArray();
    }
}

internal static class SetupApiKatanaDetector
{
    private const uint DigcfPresent = 0x02;
    private const uint DigcfAllClasses = 0x04;
    private const int ErrorNoMoreItems = 259;
    private const int ErrorInsufficientBuffer = 122;
    private static readonly IntPtr InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevInfoData
    {
        public uint Size;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetClassDevsW", CharSet = CharSet.Unicode,
        SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(IntPtr classGuid, string? enumerator,
        IntPtr parent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint index,
        ref SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInstanceIdW",
        CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInstanceId(IntPtr deviceInfoSet,
        ref SpDevInfoData deviceInfoData, StringBuilder id, uint capacity,
        out uint requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    public static int CountPresentKatanaUsbDevices()
    {
        IntPtr set = SetupDiGetClassDevs(IntPtr.Zero, null, IntPtr.Zero,
            DigcfPresent | DigcfAllClasses);
        if (set == InvalidHandle)
            throw new IOException("SetupDiGetClassDevs hata kodu " + Marshal.GetLastWin32Error());
        int count = 0;
        try
        {
            for (uint index = 0; ; index++)
            {
                var info = new SpDevInfoData { Size = (uint)Marshal.SizeOf<SpDevInfoData>() };
                if (!SetupDiEnumDeviceInfo(set, index, ref info))
                {
                    int code = Marshal.GetLastWin32Error();
                    if (code == ErrorNoMoreItems) break;
                    throw new IOException("SetupDiEnumDeviceInfo hata kodu " + code);
                }
                var id = new StringBuilder(512);
                if (!SetupDiGetDeviceInstanceId(set, ref info, id, (uint)id.Capacity,
                    out uint needed))
                {
                    int code = Marshal.GetLastWin32Error();
                    if (code != ErrorInsufficientBuffer || needed == 0 || needed > 32768)
                        throw new IOException("SetupDiGetDeviceInstanceId hata kodu " + code);
                    id = new StringBuilder((int)needed);
                    if (!SetupDiGetDeviceInstanceId(set, ref info, id,
                        (uint)id.Capacity, out _))
                        throw new IOException("SetupDiGetDeviceInstanceId yeniden deneme hata kodu " +
                            Marshal.GetLastWin32Error());
                }
                if (id.ToString().StartsWith("USB\\VID_0582&PID_01D8\\",
                    StringComparison.OrdinalIgnoreCase)) count++;
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return count;
    }
}

public enum SimulatedReadFault
{
    None, Timeout, Disconnect, CorruptChecksum, WrongAddress, WrongModel, WrongDevice, WrongLength
}

internal sealed class SimulatedKatanaAdapter : IKatanaAdapter
{
    private readonly Dictionary<string, byte> values = new()
    {
        ["AmpType"] = 4, ["PanelGain"] = 95, ["Volume"] = 49,
        ["Bass"] = 54, ["Middle"] = 54, ["Treble"] = 51,
        ["Presence"] = 16, ["BoosterMod"] = 0, ["DelayFx"] = 0,
        ["Reverb"] = 0
    };
    private readonly Queue<SimulatedReadFault> faults = new();
    private SimulatedGainTransport gainTransport = new(ParameterCatalog.TemporaryGainSpec, 96);
    private bool connected = true;
    private int requestCount;
    private int? mutationAtRead;
    private byte mutationPanelGain;
    public bool IsSimulation => true;
    public IGainSysExTransport GainTransport => gainTransport;
    public int ReadDelayMilliseconds { get; set; }
    public SimulatedGainTransport GainFaults => gainTransport;

    public ProbeInfo Probe() => connected
        ? new ProbeInfo { State = ConnectionState.Simulation,
            DeviceLabel = "Sanal KATANA-50", InputPortName = "SIM-KATANA IN",
            OutputPortName = "SIM-KATANA OUT" }
        : new ProbeInfo { State = ConnectionState.Disconnected,
            DeviceLabel = "Sanal KATANA-50", Error = "Sanal cihaz bağlantısı kesildi." };

    public void EnqueueFault(SimulatedReadFault fault) => faults.Enqueue(fault);
    public void SetPanelCodeForTest(string key, int raw)
    {
        if (raw < 0 || raw > 0x7F) throw new ArgumentOutOfRangeException(nameof(raw));
        lock (values)
        {
            if (!values.ContainsKey(key))
                throw new ArgumentException("Yalnız doğrulanmış PANEL okuma anahtarı simüle edilebilir.",
                    nameof(key));
            values[key] = (byte)raw;
        }
    }
    public void SchedulePanelGainChangeAfterReads(int completedReads, byte newValue)
    {
        if (completedReads < 0 || newValue > 100)
            throw new ArgumentOutOfRangeException(nameof(completedReads));
        mutationAtRead = completedReads + 1;
        mutationPanelGain = newValue;
    }
    public void DisconnectDevice() { connected = false; gainTransport.Disconnect(); }
    public void ReconnectDevice()
    {
        connected = true;
        gainTransport = new SimulatedGainTransport(ParameterCatalog.TemporaryGainSpec, 96);
    }
    public void SetTemporaryGainForTest(int raw)
    {
        if (raw != 95 && raw != 96)
            throw new ArgumentOutOfRangeException(nameof(raw));
        byte[] frame = GainController.CreateSingleByteDataSet(
            ParameterCatalog.DeviceId, ParameterCatalog.ModelId,
            new byte[] { 0x60, 0, 0, 0x52 }, (byte)raw);
        gainTransport.Send(frame, ParameterCatalog.ReadTimeoutMilliseconds);
    }

    public byte[]? Request(VerifiedParameter parameter, byte[] request, int timeoutMilliseconds)
    {
        if (!connected) throw new IOException("Sanal cihaz bağlantısı kesildi.");
        if (!ParameterCatalog.Readable.Contains(parameter) ||
            !request.SequenceEqual(ParameterCatalog.Request(parameter)))
            throw new InvalidOperationException("Sanal cihaz doğrulanmamış RQ1'i engelledi.");
        requestCount++;
        if (mutationAtRead == requestCount)
        {
            lock (values) values["PanelGain"] = mutationPanelGain;
            mutationAtRead = null;
        }
        if (ReadDelayMilliseconds > 0)
        {
            Thread.Sleep(Math.Min(ReadDelayMilliseconds, timeoutMilliseconds));
            if (ReadDelayMilliseconds >= timeoutMilliseconds) return null;
        }
        SimulatedReadFault fault = faults.Count == 0 ? SimulatedReadFault.None : faults.Dequeue();
        if (fault == SimulatedReadFault.Disconnect)
        {
            DisconnectDevice();
            throw new IOException("Sanal MIDI bağlantısı kesildi.");
        }
        if (fault == SimulatedReadFault.Timeout) return null;
        if (parameter.Key == "TemporaryGain" && fault == SimulatedReadFault.None)
            return gainTransport.Request(request, timeoutMilliseconds);

        byte[] model = (byte[])ParameterCatalog.ModelId.Clone();
        byte[] address = (byte[])parameter.Address.Clone();
        byte device = ParameterCatalog.DeviceId;
        if (fault == SimulatedReadFault.WrongModel) model[3]++;
        if (fault == SimulatedReadFault.WrongAddress) address[3]++;
        if (fault == SimulatedReadFault.WrongDevice) device++;
        byte value;
        if (parameter.Key == "TemporaryGain") value = (byte)gainTransport.WorkingGain;
        else lock (values) value = values[parameter.Key];
        byte[] response = GainController.CreateSingleByteDataSet(device, model, address, value);
        if (fault == SimulatedReadFault.CorruptChecksum)
            response[13] = (byte)((response[13] + 1) & 0x7F);
        if (fault == SimulatedReadFault.WrongLength)
        {
            var twoBytes = new byte[16];
            Array.Copy(response, twoBytes, 13);
            twoBytes[13] = 0;
            twoBytes[14] = RolandSysEx.Checksum(twoBytes, 8, 6);
            twoBytes[15] = 0xF7;
            return twoBytes;
        }
        return response;
    }
}
