// Salt okunur MIDI Universal Device Inquiry. .NET Framework 4.8 ile derlenebilir.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

public sealed class ToneForgeMidiPort
{
    public string Direction { get; set; }
    public int Index { get; set; }
    public string Name { get; set; }
    public uint ResultCode { get; set; }
}

public sealed class ToneForgeIdentityResult
{
    public string InputPort { get; set; }
    public string OutputPort { get; set; }
    public string SentHex { get; set; }
    public string ReceivedHex { get; set; }
    public bool IsUniversalIdentityReply { get; set; }
    public bool TimedOut { get; set; }
    public long ElapsedMilliseconds { get; set; }
    public string Error { get; set; }
}

public sealed class ToneForgeMidiIdentity
{
    private const uint CallbackFunction = 0x00030000;
    private const uint MimLongData = 0x3C4;
    private const uint MhdrDone = 0x00000001;
    private static readonly byte[] Inquiry = { 0xF0, 0x7E, 0x7F, 0x06, 0x01, 0xF7 };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MidiInCaps
    {
        public ushort ManufacturerId;
        public ushort ProductId;
        public uint DriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Name;
        public uint Support;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MidiOutCaps
    {
        public ushort ManufacturerId;
        public ushort ProductId;
        public uint DriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Name;
        public ushort Technology;
        public ushort Voices;
        public ushort Notes;
        public ushort ChannelMask;
        public uint Support;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MidiHeader
    {
        public IntPtr Data;
        public uint BufferLength;
        public uint BytesRecorded;
        public IntPtr User;
        public uint Flags;
        public IntPtr Next;
        public IntPtr Reserved;
        public uint Offset;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public IntPtr[] ReservedArray;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void MidiInCallback(IntPtr handle, uint message, IntPtr instance,
        IntPtr parameter1, IntPtr parameter2);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint midiInGetNumDevs();
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint midiOutGetNumDevs();
    [DllImport("winmm.dll", EntryPoint = "midiInGetDevCapsW", CharSet = CharSet.Unicode)]
    private static extern uint midiInGetDevCaps(UIntPtr id, out MidiInCaps caps, uint size);
    [DllImport("winmm.dll", EntryPoint = "midiOutGetDevCapsW", CharSet = CharSet.Unicode)]
    private static extern uint midiOutGetDevCaps(UIntPtr id, out MidiOutCaps caps, uint size);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint midiInOpen(out IntPtr handle, uint id, MidiInCallback callback,
        IntPtr instance, uint flags);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint midiInPrepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint midiInAddBuffer(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint midiInStart(IntPtr handle);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint midiInReset(IntPtr handle);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint midiInUnprepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint midiInClose(IntPtr handle);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint midiOutOpen(out IntPtr handle, uint id, IntPtr callback,
        IntPtr instance, uint flags);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint midiOutPrepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint midiOutLongMsg(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint midiOutUnprepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint midiOutClose(IntPtr handle);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint midiOutReset(IntPtr handle);

    private readonly ManualResetEvent responseReady = new ManualResetEvent(false);
    private readonly MidiInCallback callback;
    private byte[] response;
    private string callbackError;

    private ToneForgeMidiIdentity()
    {
        callback = OnMidiIn;
    }

    public static ToneForgeMidiPort[] ListPorts()
    {
        var ports = new List<ToneForgeMidiPort>();
        for (uint i = 0; i < midiInGetNumDevs(); i++)
        {
            MidiInCaps caps;
            uint code = midiInGetDevCaps(new UIntPtr(i), out caps,
                (uint)Marshal.SizeOf(typeof(MidiInCaps)));
            ports.Add(new ToneForgeMidiPort { Direction = "Input", Index = (int)i,
                Name = code == 0 ? caps.Name : null, ResultCode = code });
        }
        for (uint i = 0; i < midiOutGetNumDevs(); i++)
        {
            MidiOutCaps caps;
            uint code = midiOutGetDevCaps(new UIntPtr(i), out caps,
                (uint)Marshal.SizeOf(typeof(MidiOutCaps)));
            ports.Add(new ToneForgeMidiPort { Direction = "Output", Index = (int)i,
                Name = code == 0 ? caps.Name : null, ResultCode = code });
        }
        return ports.ToArray();
    }

    public static ToneForgeIdentityResult SendOneInquiry(string inputName, string outputName,
        int timeoutMilliseconds)
    {
        if (timeoutMilliseconds < 500 || timeoutMilliseconds > 10000)
            throw new ArgumentOutOfRangeException("timeoutMilliseconds");
        int inputId = FindUniquePort("Input", inputName);
        int outputId = FindUniquePort("Output", outputName);
        var probe = new ToneForgeMidiIdentity();
        try { return probe.Execute((uint)inputId, (uint)outputId, inputName, outputName,
            timeoutMilliseconds); }
        finally { probe.responseReady.Dispose(); }
    }

    private static int FindUniquePort(string direction, string name)
    {
        int selected = -1;
        foreach (ToneForgeMidiPort port in ListPorts())
        {
            if (port.Direction != direction || port.ResultCode != 0 ||
                !String.Equals(port.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (selected >= 0) throw new InvalidOperationException("Ambiguous MIDI port: " + name);
            selected = port.Index;
        }
        if (selected < 0) throw new InvalidOperationException("MIDI port not found: " + name);
        return selected;
    }

    private ToneForgeIdentityResult Execute(uint inputId, uint outputId, string inputName,
        string outputName, int timeoutMilliseconds)
    {
        IntPtr input = IntPtr.Zero, output = IntPtr.Zero;
        IntPtr inputData = IntPtr.Zero, inputHeader = IntPtr.Zero;
        IntPtr outputData = IntPtr.Zero, outputHeader = IntPtr.Zero;
        bool inputPrepared = false, outputPrepared = false;
        uint headerSize = (uint)Marshal.SizeOf(typeof(MidiHeader));
        try
        {
            Check(midiInOpen(out input, inputId, callback, IntPtr.Zero, CallbackFunction), "midiInOpen");
            inputData = Marshal.AllocHGlobal(256);
            inputHeader = Marshal.AllocHGlobal((int)headerSize);
            MidiHeader inHdr = NewHeader(inputData, 256);
            Marshal.StructureToPtr(inHdr, inputHeader, false);
            Check(midiInPrepareHeader(input, inputHeader, headerSize), "midiInPrepareHeader");
            inputPrepared = true;
            Check(midiInAddBuffer(input, inputHeader, headerSize), "midiInAddBuffer");
            Check(midiInStart(input), "midiInStart");

            Check(midiOutOpen(out output, outputId, IntPtr.Zero, IntPtr.Zero, 0), "midiOutOpen");
            outputData = Marshal.AllocHGlobal(Inquiry.Length);
            Marshal.Copy(Inquiry, 0, outputData, Inquiry.Length);
            outputHeader = Marshal.AllocHGlobal((int)headerSize);
            MidiHeader outHdr = NewHeader(outputData, Inquiry.Length);
            Marshal.StructureToPtr(outHdr, outputHeader, false);
            Check(midiOutPrepareHeader(output, outputHeader, headerSize), "midiOutPrepareHeader");
            outputPrepared = true;

            var timer = Stopwatch.StartNew();
            Check(midiOutLongMsg(output, outputHeader, headerSize), "midiOutLongMsg");
            bool received = responseReady.WaitOne(timeoutMilliseconds);
            timer.Stop();
            byte[] reply = received ? response : null;
            return new ToneForgeIdentityResult {
                InputPort = inputName, OutputPort = outputName,
                SentHex = Hex(Inquiry), ReceivedHex = reply == null ? null : Hex(reply),
                IsUniversalIdentityReply = IsIdentityReply(reply), TimedOut = !received,
                ElapsedMilliseconds = timer.ElapsedMilliseconds, Error = callbackError
            };
        }
        finally
        {
            if (input != IntPtr.Zero) midiInReset(input);
            if (inputPrepared) midiInUnprepareHeader(input, inputHeader, headerSize);
            if (input != IntPtr.Zero) midiInClose(input);
            if (outputPrepared)
            {
                var spin = Stopwatch.StartNew();
                bool completed = false;
                while (spin.ElapsedMilliseconds < 2000)
                {
                    MidiHeader hdr = (MidiHeader)Marshal.PtrToStructure(outputHeader, typeof(MidiHeader));
                    if ((hdr.Flags & MhdrDone) != 0) { completed = true; break; }
                    Thread.Sleep(10);
                }
                // Flush only this handle if the six-byte request unexpectedly remains pending.
                if (!completed) midiOutReset(output);
                midiOutUnprepareHeader(output, outputHeader, headerSize);
            }
            if (output != IntPtr.Zero) midiOutClose(output);
            if (inputHeader != IntPtr.Zero) Marshal.FreeHGlobal(inputHeader);
            if (inputData != IntPtr.Zero) Marshal.FreeHGlobal(inputData);
            if (outputHeader != IntPtr.Zero) Marshal.FreeHGlobal(outputHeader);
            if (outputData != IntPtr.Zero) Marshal.FreeHGlobal(outputData);
            GC.KeepAlive(callback);
        }
    }

    private void OnMidiIn(IntPtr handle, uint message, IntPtr instance, IntPtr parameter1,
        IntPtr parameter2)
    {
        if (message != MimLongData || parameter1 == IntPtr.Zero) return;
        try
        {
            MidiHeader header = (MidiHeader)Marshal.PtrToStructure(parameter1, typeof(MidiHeader));
            int length = (int)Math.Min(header.BytesRecorded, 256u);
            if (length <= 0 || response != null) return;
            var bytes = new byte[length];
            Marshal.Copy(header.Data, bytes, 0, length);
            response = bytes;
            responseReady.Set();
        }
        catch (Exception ex)
        {
            // Managed exceptions must not cross a WinMM callback boundary.
            callbackError = ex.GetType().Name + ": " + ex.Message;
            responseReady.Set();
        }
    }

    private static MidiHeader NewHeader(IntPtr data, int length)
    {
        return new MidiHeader { Data = data, BufferLength = (uint)length,
            ReservedArray = new IntPtr[8] };
    }

    private static void Check(uint result, string operation)
    {
        if (result != 0) throw new InvalidOperationException(operation + " returned WinMM " + result);
    }

    private static string Hex(byte[] bytes)
    {
        return BitConverter.ToString(bytes).Replace('-', ' ');
    }

    private static bool IsIdentityReply(byte[] bytes)
    {
        return bytes != null && bytes.Length >= 7 && bytes[0] == 0xF0 &&
            bytes[1] == 0x7E && bytes[3] == 0x06 && bytes[4] == 0x02 &&
            bytes[bytes.Length - 1] == 0xF7;
    }
}
