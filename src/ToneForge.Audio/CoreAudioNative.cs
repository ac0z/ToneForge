using System.Runtime.InteropServices;

namespace ToneForge.Audio;

// Core Audio COM declarations. Product paths initialize capture streams only;
// the future render transport is unconnected and hardware-start remains disabled.
internal static class CoreAudioNative
{
    internal const uint DeviceStateActive = 0x1;
    internal const uint ClsCtxAll = 0x17;
    internal const int CaptureFlow = 1;
    internal const int RenderFlow = 0;
    internal const int SharedMode = 0;
    internal const int ExclusiveMode = 1;
    internal const uint BufferFlagsSilent = 0x2;
    internal const uint BufferFlagsDiscontinuity = 0x1;

    internal static readonly Guid AudioClientId = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    internal static readonly Guid AudioClient3Id = new("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42");
    internal static readonly Guid AudioCaptureClientId = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    internal static readonly PropertyKey FriendlyNameKey = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);

    [DllImport("ole32.dll", ExactSpelling = true)]
    internal static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    internal static extern void CoUninitialize();

    [DllImport("ole32.dll", ExactSpelling = true)]
    internal static extern int PropVariantClear(ref PropertyVariant variant);

    internal static void Check(int hr, string operation)
    {
        if (hr < 0)
            throw new COMException($"{operation} failed: 0x{hr:X8}", hr);
    }

    internal static string Hex(int hr) => $"0x{hr:X8}";
}

[StructLayout(LayoutKind.Sequential)]
internal struct PropertyKey(Guid formatId, uint propertyId)
{
    public Guid FormatId = formatId;
    public uint PropertyId = propertyId;
}

[StructLayout(LayoutKind.Explicit)]
internal struct PropertyVariant
{
    [FieldOffset(0)] public ushort VariantType;
    [FieldOffset(8)] public IntPtr StringPointer;
}

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
internal class MMDeviceEnumeratorCom { }

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceEnumeratorNative
{
    [PreserveSig] int EnumAudioEndpoints(int flow, uint stateMask, out IMMDeviceCollectionNative devices);
    [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IntPtr device);
    [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDeviceNative device);
    [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr callback);
    [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr callback);
}

[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceCollectionNative
{
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int Item(uint index, out IMMDeviceNative device);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceNative
{
    [PreserveSig] int Activate(ref Guid iid, uint context, IntPtr parameters, out IntPtr instance);
    [PreserveSig] int OpenPropertyStore(uint access, out IPropertyStoreNative store);
    [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    [PreserveSig] int GetState(out uint state);
}

[ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPropertyStoreNative
{
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int GetAt(uint index, out PropertyKey key);
    [PreserveSig] int GetValue(ref PropertyKey key, out PropertyVariant value);
    [PreserveSig] int SetValue(ref PropertyKey key, ref PropertyVariant value);
    [PreserveSig] int Commit();
}

[ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClientNative
{
    [PreserveSig] int Initialize(int mode, uint flags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
    [PreserveSig] int GetBufferSize(out uint frames);
    [PreserveSig] int GetStreamLatency(out long latency100ns);
    [PreserveSig] int GetCurrentPadding(out uint padding);
    [PreserveSig] int IsFormatSupported(int mode, IntPtr format, IntPtr closestMatchPointer);
    [PreserveSig] int GetMixFormat(out IntPtr format);
    [PreserveSig] int GetDevicePeriod(out long defaultPeriod100ns, out long minimumPeriod100ns);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr eventHandle);
    [PreserveSig] int GetService(ref Guid serviceId, out IntPtr service);
}

[ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioCaptureClientNative
{
    [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
    [PreserveSig] int ReleaseBuffer(uint framesRead);
    [PreserveSig] int GetNextPacketSize(out uint frames);
}

internal sealed class ComApartment : IDisposable
{
    private readonly bool _initialized;

    public ComApartment()
    {
        int hr = CoreAudioNative.CoInitializeEx(IntPtr.Zero, 0); // COINIT_MULTITHREADED
        if (hr == 0 || hr == 1) _initialized = true;
        else if (hr != unchecked((int)0x80010106)) CoreAudioNative.Check(hr, "CoInitializeEx"); // already initialized as STA
    }

    public void Dispose()
    {
        if (_initialized) CoreAudioNative.CoUninitialize();
    }
}

internal static class ComObject
{
    internal static T FromPointer<T>(IntPtr pointer) where T : class
    {
        try { return (T)Marshal.GetTypedObjectForIUnknown(pointer, typeof(T)); }
        finally { Marshal.Release(pointer); }
    }

    internal static void Release(object? value)
    {
        if (value is not null) Marshal.ReleaseComObject(value);
    }
}
