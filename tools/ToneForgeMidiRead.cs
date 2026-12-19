// KATANA-50 icin canli trafik ile gozlenen 1-2 baytlik adreslerde salt okunur WinMM RQ1.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using ToneForge.Protocol;

public sealed class ToneForgeReadResult
{
    public string StartedAtUtc { get; set; }
    public string FinishedAtUtc { get; set; }
    public string InputPort { get; set; }
    public string OutputPort { get; set; }
    public string Parameter { get; set; }
    public string AddressHex { get; set; }
    public string SentHex { get; set; }
    public string ReceivedHex { get; set; }
    public bool Matched { get; set; }
    public int? Value { get; set; }
    public string DataHex { get; set; }
    public bool TimedOut { get; set; }
    public long ElapsedMilliseconds { get; set; }
    public string Error { get; set; }
}

public enum ToneForgeResponseDisposition { Matched, Ignored, RejectedUnexpected }

// Phase 4: These are only passive block observations, not members of the
// independently verified 11-field AppCore ParameterCatalog.Readable list.
// Immutable descriptors prevent a caller from replacing an approved address.
public sealed class ToneForgePassiveReadCandidate
{
    private readonly byte[] address;
    private readonly int length;
    internal ToneForgePassiveReadCandidate(string key, byte a, byte b, byte c, byte d,
        string evidence, int length = 1)
    {
        if (length != 1 && length != 2) throw new ArgumentOutOfRangeException("length");
        Key = key;
        address = new byte[] { a, b, c, d };
        Evidence = evidence;
        this.length = length;
    }

    public string Key { get; private set; }
    public string Evidence { get; private set; }
    public string AddressHex { get { return BitConverter.ToString(address).Replace('-', ' '); } }
    public int Length { get { return length; } }
    public byte[] CreateRequest()
    {
        return RolandSysEx.CreateRequest(0, new byte[] { 0, 0, 0, 0x33 },
            (byte[])address.Clone(), new byte[] { 0, 0, 0, (byte)length });
    }

    internal byte[] CopyAddress() { return (byte[])address.Clone(); }
}

public sealed class ToneForgeMidiRead
{
    private const uint CallbackFunction = 0x00030000;
    private const uint MimLongData = 0x03C4;
    private const uint MimLongError = 0x03C6;
    private const uint MhdrDone = 0x00000001;
    private const uint MidiErrStillPlaying = 65;
    private const int InputBufferCount = 4;
    private const int InputBufferLength = 512;
    private static readonly byte[] ModelId = { 0, 0, 0, 0x33 };
    private static readonly byte[] AmpTypeAddress = { 0, 0, 0x04, 0x20 };
    private static readonly byte[] GainTemporaryAddress = { 0x60, 0, 0, 0x52 };
    private static readonly byte[] GainPanelAddress = { 0, 0, 0x04, 0x21 };
    private static readonly byte[] OneByte = { 0, 0, 0, 1 };
    private static readonly System.Collections.ObjectModel.ReadOnlyCollection<ToneForgePassiveReadCandidate>
        phase4PassiveCandidates = Array.AsReadOnly(new[] {
            new ToneForgePassiveReadCandidate("NS1_ON_OFF", 0x60, 0, 0x06, 0x63,
                "evidence/phase4-passive-findings-2026-10-20.json seq=46 ON; gain capture seq=86/129"),
            new ToneForgePassiveReadCandidate("NS1_THRESHOLD", 0x60, 0, 0x06, 0x64,
                "evidence/tone-studio-winmm-phase4-controls-2026-10-20.json seq=68..77 2F/47 restored"),
            new ToneForgePassiveReadCandidate("CHAIN_PATTERN", 0x60, 0, 0x12, 0,
                "evidence/phase4-passive-findings-2026-10-20.json seq=57 00/CHAIN1; gain capture seq=92/135 01"),
            new ToneForgePassiveReadCandidate("REVERB_EFFECT_LEVEL", 0x60, 0, 0x06, 0x18,
                "evidence/tone-studio-winmm-phase4-controls-2026-10-20.json seq=78..87 00/0 restored"),
            new ToneForgePassiveReadCandidate("EQ_LOW_GAIN", 0x60, 0, 0x01, 0x32,
                "evidence/tone-studio-winmm-phase4-controls-2026-10-20.json seq=88..97 raw14/UI0 restored"),
            new ToneForgePassiveReadCandidate("MOD_PHASER_RATE", 0x60, 0, 0x02, 0x76,
                "evidence/tone-studio-winmm-phase4-controls-2026-10-20.json seq=98..107 50/80 restored"),
            new ToneForgePassiveReadCandidate("DELAY_TIME", 0x60, 0, 0x05, 0x62,
                "evidence/tone-studio-winmm-phase4-controls-2026-10-20.json seq=108..117 02 56/342 restored", 2),
            new ToneForgePassiveReadCandidate("DELAY_FEEDBACK", 0x60, 0, 0x05, 0x64,
                "evidence/tone-studio-winmm-phase4-controls-2026-10-20.json seq=118..127 23/35 restored"),
            new ToneForgePassiveReadCandidate("MOD_PHASER_DEPTH", 0x60, 0, 0x02, 0x77,
                "evidence/tone-studio-winmm-phase4-controls-2026-10-20.json seq=128..137 28/40 restored")
        });

    public static System.Collections.Generic.IReadOnlyList<ToneForgePassiveReadCandidate>
        Phase4PassiveCandidates { get { return phase4PassiveCandidates; } }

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

    private sealed class IncomingMessage
    {
        public IntPtr Header;
        public byte[] Bytes;
        public bool IsError;
    }

    private readonly AutoResetEvent responseReady = new AutoResetEvent(false);
    private readonly MidiInCallback callback;
    private readonly object incomingLock = new object();
    private readonly Queue<IncomingMessage> incoming = new Queue<IncomingMessage>();
    private string callbackError;

    private ToneForgeMidiRead() { callback = OnMidiIn; }

    public static ToneForgeReadResult ReadAmpType(int timeoutMilliseconds)
    {
        return ReadOneByte("Amp Type panel", AmpTypeAddress, timeoutMilliseconds);
    }

    public static ToneForgeReadResult ReadGainTemporary(int timeoutMilliseconds)
    {
        return ReadOneByte("Gain temporary preamp A", GainTemporaryAddress, timeoutMilliseconds);
    }

    public static ToneForgeReadResult ReadGainPanel(int timeoutMilliseconds)
    {
        return ReadOneByte("Gain panel knob position", GainPanelAddress, timeoutMilliseconds);
    }

    // Separate, deliberately tiny research-only RQ1 entry point. It is not
    // connected to the desktop's independently validated 11-field whitelist.
    public static ToneForgeReadResult ReadPhase4PassiveCandidate(string key,
        int timeoutMilliseconds)
    {
        ToneForgePassiveReadCandidate candidate = null;
        foreach (ToneForgePassiveReadCandidate item in phase4PassiveCandidates)
            if (String.Equals(item.Key, key, StringComparison.Ordinal))
            {
                candidate = item;
                break;
            }
        if (candidate == null)
            throw new ArgumentException("Phase 4 passive candidate is not allowlisted", "key");
        return ReadBytes(candidate.Key + " passive research RQ1",
            candidate.CopyAddress(), candidate.Length, timeoutMilliseconds);
    }

    // A controlled write cannot continue after any unexpected SysEx. Unlike
    // passive research reads this path rejects the first unmatched frame.
    public static ToneForgeReadResult ReadNs1Strict(string key, int timeoutMilliseconds)
    {
        if (key != "NS1_ON_OFF" && key != "NS1_THRESHOLD")
            throw new ArgumentException("Only the two fixed NS1 preflight addresses are allowed", nameof(key));
        foreach (ToneForgePassiveReadCandidate candidate in phase4PassiveCandidates)
            if (candidate.Key == key)
                return ReadBytes(candidate.Key + " strict NS1 RQ1",
                    candidate.CopyAddress(), 1, timeoutMilliseconds, true);
        throw new InvalidOperationException("NS1 address was not found in the fixed whitelist");
    }

    public static ToneForgeResponseDisposition ClassifyReadResponse(byte[] request,
        byte[] response, bool rejectUnexpected)
    {
        if (request == null || response == null)
            throw new ArgumentNullException(request == null ? nameof(request) : nameof(response));
        DataSetFrame frame;
        if (RolandSysEx.TryMatchReadResponse(request, response, out frame))
            return ToneForgeResponseDisposition.Matched;
        return rejectUnexpected ? ToneForgeResponseDisposition.RejectedUnexpected :
            ToneForgeResponseDisposition.Ignored;
    }

    // Only addresses included in the live 75-byte PANEL DT1 block are exposed.
    // Booster/Mod and Delay/FX are shared selector codes, not separate DSP levels.
    public static ToneForgeReadResult ReadKnownPanel(string parameter, int timeoutMilliseconds)
    {
        if (parameter == null) throw new ArgumentNullException("parameter");
        int offset;
        switch (parameter)
        {
            case "Volume": offset = 0x22; break;
            case "Bass": offset = 0x23; break;
            case "Middle": offset = 0x24; break;
            case "Treble": offset = 0x25; break;
            case "Presence": offset = 0x26; break;
            case "BoosterMod": offset = 0x27; break;
            case "DelayFx": offset = 0x28; break;
            case "Reverb": offset = 0x29; break;
            default: throw new ArgumentException("Unverified panel parameter", "parameter");
        }
        return ReadOneByte(parameter + " panel code",
            new byte[] { 0, 0, 0x04, (byte)offset }, timeoutMilliseconds);
    }

    private static ToneForgeReadResult ReadOneByte(string parameter, byte[] address,
        int timeoutMilliseconds)
    {
        return ReadBytes(parameter, address, 1, timeoutMilliseconds);
    }

    private static ToneForgeReadResult ReadBytes(string parameter, byte[] address,
        int length, int timeoutMilliseconds)
    {
        return ReadBytes(parameter, address, length, timeoutMilliseconds, false);
    }

    private static ToneForgeReadResult ReadBytes(string parameter, byte[] address,
        int length, int timeoutMilliseconds, bool rejectUnexpected)
    {
        if (timeoutMilliseconds < 500 || timeoutMilliseconds > 10000)
            throw new ArgumentOutOfRangeException("timeoutMilliseconds");
        if (length != 1 && length != 2) throw new ArgumentOutOfRangeException("length");
        int inputId = FindUniquePort("Input", "KATANA");
        int outputId = FindUniquePort("Output", "KATANA");
        byte[] request = RolandSysEx.CreateRequest(0, ModelId, address,
            length == 1 ? OneByte : new byte[] { 0, 0, 0, 2 });
        var reader = new ToneForgeMidiRead();
        try { return reader.Execute((uint)inputId, (uint)outputId, request,
            parameter, address, timeoutMilliseconds, rejectUnexpected); }
        finally { reader.responseReady.Dispose(); }
    }

    private static int FindUniquePort(string direction, string name)
    {
        int selected = -1;
        foreach (ToneForgeMidiPort port in ToneForgeMidiIdentity.ListPorts())
        {
            if (port.Direction != direction || port.ResultCode != 0 ||
                !String.Equals(port.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (selected >= 0) throw new InvalidOperationException("Ambiguous MIDI port: " + name);
            selected = port.Index;
        }
        if (selected < 0) throw new InvalidOperationException("MIDI port not found: " + name);
        return selected;
    }

    private ToneForgeReadResult Execute(uint inputId, uint outputId, byte[] request,
        string parameter, byte[] address, int timeoutMilliseconds, bool rejectUnexpected)
    {
        IntPtr input = IntPtr.Zero, output = IntPtr.Zero;
        IntPtr[] inputData = new IntPtr[InputBufferCount];
        IntPtr[] inputHeaders = new IntPtr[InputBufferCount];
        bool[] inputPrepared = new bool[InputBufferCount];
        IntPtr outputData = IntPtr.Zero, outputHeader = IntPtr.Zero;
        bool outputPrepared = false;
        ToneForgeReadResult result = null;
        uint headerSize = (uint)Marshal.SizeOf(typeof(MidiHeader));
        try
        {
            Check(midiInOpen(out input, inputId, callback, IntPtr.Zero, CallbackFunction), "midiInOpen");
            for (int i = 0; i < InputBufferCount; i++)
            {
                inputData[i] = Marshal.AllocHGlobal(InputBufferLength);
                inputHeaders[i] = Marshal.AllocHGlobal((int)headerSize);
                Marshal.StructureToPtr(NewHeader(inputData[i], InputBufferLength), inputHeaders[i], false);
                Check(midiInPrepareHeader(input, inputHeaders[i], headerSize), "midiInPrepareHeader");
                inputPrepared[i] = true;
                Check(midiInAddBuffer(input, inputHeaders[i], headerSize), "midiInAddBuffer");
            }
            Check(midiInStart(input), "midiInStart");

            Check(midiOutOpen(out output, outputId, IntPtr.Zero, IntPtr.Zero, 0), "midiOutOpen");
            outputData = Marshal.AllocHGlobal(request.Length);
            Marshal.Copy(request, 0, outputData, request.Length);
            outputHeader = Marshal.AllocHGlobal((int)headerSize);
            Marshal.StructureToPtr(NewHeader(outputData, request.Length), outputHeader, false);
            Check(midiOutPrepareHeader(output, outputHeader, headerSize), "midiOutPrepareHeader");
            outputPrepared = true;

            string started = DateTime.UtcNow.ToString("o");
            var timer = Stopwatch.StartNew();
            Check(midiOutLongMsg(output, outputHeader, headerSize), "midiOutLongMsg");
            byte[] reply = null;
            byte[] lastUnmatched = null;
            DataSetFrame frame = null;
            bool matched = false;
            while (timer.ElapsedMilliseconds < timeoutMilliseconds && callbackError == null)
            {
                int remaining = Math.Max(1, timeoutMilliseconds - (int)timer.ElapsedMilliseconds);
                if (!responseReady.WaitOne(remaining)) break;

                IncomingMessage message;
                while (TryDequeue(out message))
                {
                    if (timer.ElapsedMilliseconds >= timeoutMilliseconds) break;
                    if (message.IsError)
                    {
                        callbackError = "MIM_LONGERROR: damaged or incomplete MIDI SysEx";
                        break;
                    }
                    ToneForgeResponseDisposition disposition = ClassifyReadResponse(
                        request, message.Bytes, rejectUnexpected);
                    if (disposition == ToneForgeResponseDisposition.Matched)
                    {
                        reply = message.Bytes;
                        RolandSysEx.TryMatchReadResponse(request, reply, out frame);
                        matched = true;
                        break;
                    }
                    lastUnmatched = message.Bytes;
                    if (disposition == ToneForgeResponseDisposition.RejectedUnexpected)
                    {
                        callbackError = "Unexpected MIDI SysEx before NS1 RQ1 response";
                        break;
                    }
                    // The callback only copies data. Requeueing is done here, outside WinMM's callback.
                    RequeueInputBuffer(input, message.Header, headerSize);
                }
                if (matched || callbackError != null) break;
            }
            timer.Stop();
            result = new ToneForgeReadResult {
                StartedAtUtc = started, FinishedAtUtc = DateTime.UtcNow.ToString("o"),
                InputPort = "KATANA", OutputPort = "KATANA",
                Parameter = parameter, AddressHex = Hex(address),
                SentHex = Hex(request),
                ReceivedHex = reply == null ? (lastUnmatched == null ? null : Hex(lastUnmatched)) : Hex(reply),
                Matched = matched,
                Value = matched ? (int?)Decode7BitValue(frame.Data) : null,
                DataHex = matched ? Hex(frame.Data) : null,
                TimedOut = !matched && callbackError == null,
                ElapsedMilliseconds = timer.ElapsedMilliseconds,
                Error = callbackError
            };
            return result;
        }
        finally
        {
            string cleanupError = null;
            if (input != IntPtr.Zero) RecordCleanup(midiInReset(input), "midiInReset", ref cleanupError);
            for (int i = 0; i < InputBufferCount; i++)
            {
                if (inputPrepared[i])
                {
                    uint code = midiInUnprepareHeader(input, inputHeaders[i], headerSize);
                    RecordCleanup(code, "midiInUnprepareHeader", ref cleanupError);
                    // If WinMM still owns the header, retain its memory rather than free it early.
                    if (code != 0) continue;
                }
                if (inputHeaders[i] != IntPtr.Zero) Marshal.FreeHGlobal(inputHeaders[i]);
                if (inputData[i] != IntPtr.Zero) Marshal.FreeHGlobal(inputData[i]);
            }
            if (input != IntPtr.Zero) RecordCleanup(midiInClose(input), "midiInClose", ref cleanupError);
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
                if (!completed) RecordCleanup(midiOutReset(output), "midiOutReset", ref cleanupError);
                uint code = midiOutUnprepareHeader(output, outputHeader, headerSize);
                RecordCleanup(code, "midiOutUnprepareHeader", ref cleanupError);
                if (code != 0)
                {
                    // Keep the output data alive if the driver still owns this MIDIHDR.
                    outputHeader = IntPtr.Zero;
                    outputData = IntPtr.Zero;
                }
            }
            if (output != IntPtr.Zero) RecordCleanup(midiOutClose(output), "midiOutClose", ref cleanupError);
            if (outputHeader != IntPtr.Zero) Marshal.FreeHGlobal(outputHeader);
            if (outputData != IntPtr.Zero) Marshal.FreeHGlobal(outputData);
            if (result != null && cleanupError != null)
                result.Error = result.Error == null ? cleanupError : result.Error + "; " + cleanupError;
            GC.KeepAlive(callback);
        }
    }

    private static int Decode7BitValue(byte[] data)
    {
        int value = 0;
        foreach (byte part in data) value = (value << 7) | part;
        return value;
    }

    private bool TryDequeue(out IncomingMessage message)
    {
        lock (incomingLock)
        {
            if (incoming.Count == 0) { message = null; return false; }
            message = incoming.Dequeue();
            return true;
        }
    }

    private void OnMidiIn(IntPtr handle, uint message, IntPtr instance, IntPtr parameter1,
        IntPtr parameter2)
    {
        if ((message != MimLongData && message != MimLongError) || parameter1 == IntPtr.Zero) return;
        try
        {
            MidiHeader header = (MidiHeader)Marshal.PtrToStructure(parameter1, typeof(MidiHeader));
            int length = (int)Math.Min(header.BytesRecorded, InputBufferLength);
            var bytes = new byte[length];
            if (length > 0) Marshal.Copy(header.Data, bytes, 0, length);
            lock (incomingLock)
                incoming.Enqueue(new IncomingMessage { Header = parameter1, Bytes = bytes,
                    IsError = message == MimLongError });
            responseReady.Set();
        }
        catch (Exception ex)
        {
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

    private static void RequeueInputBuffer(IntPtr input, IntPtr header, uint headerSize)
    {
        // An event may wake the reader just before the WinMM callback returns.
        var timer = Stopwatch.StartNew();
        uint code;
        do
        {
            code = midiInAddBuffer(input, header, headerSize);
            if (code != MidiErrStillPlaying || timer.ElapsedMilliseconds >= 100) break;
            Thread.Sleep(1);
        } while (true);
        Check(code, "midiInAddBuffer");
    }

    private static void RecordCleanup(uint code, string operation, ref string error)
    {
        if (code == 0) return;
        string detail = operation + " returned WinMM " + code;
        error = error == null ? detail : error + "; " + detail;
    }

    private static string Hex(byte[] bytes)
    {
        return BitConverter.ToString(bytes).Replace('-', ' ');
    }
}
