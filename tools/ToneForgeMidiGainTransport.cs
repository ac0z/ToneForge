// Phase 2 hardware adapter. This file exposes no general SysEx output method:
// only the observed KATANA temporary Gain RQ1 and one-byte 95/96 DT1 are allowed.
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using ToneForge.AppCore;
using ToneForge.Gain;
using ToneForge.Protocol;

public sealed class ToneForgeMidiGainTransport : IGainSysExTransport
{
    private const uint MhdrDone = 0x00000001;
    private const uint MidiErrStillPlaying = 65;
    private static readonly byte[] ModelId = { 0, 0, 0, 0x33 };
    private static readonly byte[] GainAddress = { 0x60, 0, 0, 0x52 };
    private static readonly byte[] OneByte = { 0, 0, 0, 1 };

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
    private static extern uint midiOutReset(IntPtr handle);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint midiOutClose(IntPtr handle);

    public static bool IsAllowedRequest(byte[] request)
    {
        byte[] expected = RolandSysEx.CreateRequest(0, ModelId, GainAddress, OneByte);
        return Equal(request, expected);
    }

    public static bool IsAllowedDataSet(byte[] message)
    {
        DataSetFrame frame;
        if (message == null || message.Length != 15 ||
            !RolandSysEx.TryParseDataSet(message, out frame)) return false;
        return frame.DeviceId == 0 && Equal(frame.ModelId, ModelId) &&
            Equal(frame.Address, GainAddress) && frame.Data.Length == 1 &&
            (frame.Data[0] == 95 || frame.Data[0] == 96);
    }

    public byte[] Request(byte[] request, int timeoutMilliseconds)
    {
        if (!IsAllowedRequest(request))
            throw new InvalidOperationException("Only temporary Gain one-byte RQ1 is allowed");
        ValidateTimeout(timeoutMilliseconds);
        EnsureToneStudioClosed();

        ToneForgeReadResult result = ToneForgeMidiRead.ReadGainTemporary(timeoutMilliseconds);
        if (result == null) throw new IOException("WinMM Gain reader returned no result");
        if (!String.IsNullOrEmpty(result.Error))
            throw new IOException("WinMM Gain read failed: " + result.Error);
        if (result.SentHex != Hex(request))
            throw new InvalidDataException("WinMM Gain reader sent a different RQ1");
        if (result.TimedOut) return null;
        if (String.IsNullOrWhiteSpace(result.ReceivedHex))
            throw new InvalidDataException("WinMM Gain reader returned no raw response");
        // Return the untouched raw response. GainController checks model, address,
        // length, checksum, and value before accepting it.
        return ParseHex(result.ReceivedHex);
    }

    public void Send(byte[] message, int timeoutMilliseconds)
    {
        if (!IsAllowedDataSet(message))
            throw new InvalidOperationException("Only temporary Gain DT1 values 95 or 96 are allowed");
        // The shared registry is a second physical-write gate. The fixed Gain
        // controller still requires its own pre-read, journal and restore.
        ParameterSafetyPolicy.DemandBoundedWrite("TemporaryGain", message[12],
            BoundedWriteWorkflow.Gain96To95To96);
        ValidateTimeout(timeoutMilliseconds);
        EnsureToneStudioClosed();
        uint outputId = FindUniqueKatanaOutput();
        Transmit(outputId, message, timeoutMilliseconds);
    }

    // Shared internally by the equally narrow NS1 adapter. Neither adapter
    // exposes a general SysEx write method to an application caller.
    internal static uint FindUniqueKatanaOutput()
    {
        int selected = -1;
        foreach (ToneForgeMidiPort port in ToneForgeMidiIdentity.ListPorts())
        {
            if (port.Direction != "Output" || port.ResultCode != 0 ||
                !String.Equals(port.Name, "KATANA", StringComparison.OrdinalIgnoreCase)) continue;
            if (selected >= 0) throw new InvalidOperationException("Ambiguous KATANA MIDI output");
            selected = port.Index;
        }
        if (selected < 0) throw new InvalidOperationException("KATANA MIDI output not found");
        return (uint)selected;
    }

    internal static void Transmit(uint outputId, byte[] message, int timeoutMilliseconds)
    {
        IntPtr output = IntPtr.Zero;
        IntPtr data = IntPtr.Zero;
        IntPtr header = IntPtr.Zero;
        bool prepared = false;
        bool submitted = false;
        bool completed = false;
        Exception operationError = null;
        string cleanupError = null;
        uint headerSize = (uint)Marshal.SizeOf(typeof(MidiHeader));
        try
        {
            Check(midiOutOpen(out output, outputId, IntPtr.Zero, IntPtr.Zero, 0), "midiOutOpen");
            data = Marshal.AllocHGlobal(message.Length);
            Marshal.Copy(message, 0, data, message.Length);
            header = Marshal.AllocHGlobal((int)headerSize);
            Marshal.StructureToPtr(new MidiHeader { Data = data,
                BufferLength = (uint)message.Length, ReservedArray = new IntPtr[8] }, header, false);
            Check(midiOutPrepareHeader(output, header, headerSize), "midiOutPrepareHeader");
            prepared = true;
            Check(midiOutLongMsg(output, header, headerSize), "midiOutLongMsg");
            submitted = true;

            var timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < timeoutMilliseconds)
            {
                MidiHeader current = (MidiHeader)Marshal.PtrToStructure(header, typeof(MidiHeader));
                if ((current.Flags & MhdrDone) != 0) { completed = true; break; }
                Thread.Sleep(5);
            }
            if (!completed)
                throw new TimeoutException("WinMM Gain DT1 completion timed out; delivery is uncertain");
        }
        catch (Exception ex) { operationError = ex; }
        finally
        {
            // Reset only this output handle if completion was uncertain. Never free
            // a MIDIHDR still owned by the driver.
            if (output != IntPtr.Zero && submitted && !completed)
                AppendError(midiOutReset(output), "midiOutReset", ref cleanupError);
            if (prepared)
            {
                uint code = Unprepare(output, header, headerSize);
                if (code == 0) prepared = false;
                else AppendError(code, "midiOutUnprepareHeader", ref cleanupError);
            }
            if (output != IntPtr.Zero)
            {
                uint code = midiOutClose(output);
                if (code != 0) AppendError(code, "midiOutClose", ref cleanupError);
            }
            if (!prepared)
            {
                if (header != IntPtr.Zero) Marshal.FreeHGlobal(header);
                if (data != IntPtr.Zero) Marshal.FreeHGlobal(data);
            }
        }

        if (operationError != null && cleanupError != null)
            throw new IOException(operationError.Message + "; cleanup: " + cleanupError, operationError);
        if (operationError != null) ExceptionDispatchInfo.Capture(operationError).Throw();
        if (cleanupError != null) throw new IOException("WinMM Gain DT1 cleanup failed: " + cleanupError);
    }

    private static uint Unprepare(IntPtr output, IntPtr header, uint headerSize)
    {
        uint code = midiOutUnprepareHeader(output, header, headerSize);
        if (code != MidiErrStillPlaying) return code;
        midiOutReset(output);
        var timer = Stopwatch.StartNew();
        while (code == MidiErrStillPlaying && timer.ElapsedMilliseconds < 2000)
        {
            Thread.Sleep(10);
            code = midiOutUnprepareHeader(output, header, headerSize);
        }
        return code;
    }

    private static void EnsureToneStudioClosed()
    {
        Process[] processes = Process.GetProcessesByName("BOSS TONE STUDIO for KATANA");
        try
        {
            if (processes.Length != 0)
                throw new InvalidOperationException("Close BOSS Tone Studio before independent MIDI access");
        }
        finally { foreach (Process process in processes) process.Dispose(); }
    }

    private static void ValidateTimeout(int timeoutMilliseconds)
    {
        if (timeoutMilliseconds < 500 || timeoutMilliseconds > 10000)
            throw new ArgumentOutOfRangeException("timeoutMilliseconds");
    }

    private static byte[] ParseHex(string text)
    {
        string[] items = text.Split(new char[] { ' ', '\t', '\r', '\n' },
            StringSplitOptions.RemoveEmptyEntries);
        var result = new byte[items.Length];
        for (int i = 0; i < items.Length; i++)
            result[i] = Convert.ToByte(items[i], 16);
        return result;
    }

    private static bool Equal(byte[] a, byte[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    private static string Hex(byte[] bytes) { return BitConverter.ToString(bytes).Replace('-', ' '); }

    private static void Check(uint code, string operation)
    {
        if (code != 0) throw new IOException(operation + " returned WinMM " + code);
    }

    private static void AppendError(uint code, string operation, ref string error)
    {
        if (code == 0) return;
        string detail = operation + " returned WinMM " + code;
        error = error == null ? detail : error + "; " + detail;
    }
}
