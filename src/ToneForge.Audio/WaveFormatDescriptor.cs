using System.Runtime.InteropServices;

namespace ToneForge.Audio;

internal readonly record struct WaveFormatDescriptor(
    ushort Tag, ushort Channels, uint SampleRate, ushort BlockAlign, ushort BitsPerSample,
    ushort ValidBitsPerSample, Guid SubFormat)
{
    private static readonly Guid FloatSubformat = new("00000003-0000-0010-8000-00AA00389B71");
    private static readonly Guid PcmSubformat = new("00000001-0000-0010-8000-00AA00389B71");

    internal bool IsFloat32 => BitsPerSample == 32 &&
        (Tag == 3 || (Tag == 0xFFFE && SubFormat == FloatSubformat));

    internal bool IsPcm => Tag == 1 || (Tag == 0xFFFE && SubFormat == PcmSubformat);

    internal string Description => IsFloat32 ? "IEEE float 32-bit" : IsPcm ? $"PCM {BitsPerSample}-bit" : $"Unknown format tag 0x{Tag:X4} ({SubFormat})";

    internal static WaveFormatDescriptor Read(IntPtr p)
    {
        ushort tag = unchecked((ushort)Marshal.ReadInt16(p, 0));
        ushort channels = unchecked((ushort)Marshal.ReadInt16(p, 2));
        uint rate = unchecked((uint)Marshal.ReadInt32(p, 4));
        ushort align = unchecked((ushort)Marshal.ReadInt16(p, 12));
        ushort bits = unchecked((ushort)Marshal.ReadInt16(p, 14));
        ushort cbSize = unchecked((ushort)Marshal.ReadInt16(p, 16));
        ushort validBits = bits;
        Guid subformat = Guid.Empty;
        if (tag == 0xFFFE && cbSize >= 22)
        {
            validBits = unchecked((ushort)Marshal.ReadInt16(p, 18));
            byte[] bytes = new byte[16];
            Marshal.Copy(IntPtr.Add(p, 24), bytes, 0, bytes.Length);
            subformat = new Guid(bytes);
        }
        return new(tag, channels, rate, align, bits, validBits, subformat);
    }

    internal static IntPtr CreateCandidate(uint sampleRate, ushort channels, ushort bits, bool floatingPoint)
    {
        IntPtr p = Marshal.AllocCoTaskMem(18);
        Marshal.WriteInt16(p, 0, floatingPoint ? (short)3 : (short)1);
        Marshal.WriteInt16(p, 2, unchecked((short)channels));
        Marshal.WriteInt32(p, 4, unchecked((int)sampleRate));
        ushort align = checked((ushort)(channels * bits / 8));
        Marshal.WriteInt32(p, 8, checked((int)(sampleRate * align)));
        Marshal.WriteInt16(p, 12, unchecked((short)align));
        Marshal.WriteInt16(p, 14, unchecked((short)bits));
        Marshal.WriteInt16(p, 16, 0);
        return p;
    }

    internal static IntPtr CreateExtensibleCandidate(uint sampleRate, ushort channels, ushort bits, bool floatingPoint)
    {
        IntPtr p = Marshal.AllocCoTaskMem(40);
        Marshal.WriteInt16(p, 0, unchecked((short)0xFFFE));
        Marshal.WriteInt16(p, 2, unchecked((short)channels));
        Marshal.WriteInt32(p, 4, checked((int)sampleRate));
        ushort align = checked((ushort)(channels * bits / 8));
        Marshal.WriteInt32(p, 8, checked((int)(sampleRate * align)));
        Marshal.WriteInt16(p, 12, unchecked((short)align));
        Marshal.WriteInt16(p, 14, unchecked((short)bits));
        Marshal.WriteInt16(p, 16, 22);
        Marshal.WriteInt16(p, 18, unchecked((short)bits));
        Marshal.WriteInt32(p, 20, channels == 1 ? 4 : 3); // front center; front left + right
        byte[] guid = (floatingPoint ? FloatSubformat : PcmSubformat).ToByteArray();
        Marshal.Copy(guid, 0, IntPtr.Add(p, 24), guid.Length);
        return p;
    }
}
