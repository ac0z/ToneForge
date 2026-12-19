using System.Runtime.InteropServices;

namespace ToneForge.Audio;

/// <summary>Read-only MMDevice and WASAPI format/period discovery. Does not initialize an audio stream.</summary>
public static class WasapiEndpointCatalog
{
    public static IReadOnlyList<AudioEndpointInfo> GetCaptureEndpoints() => EnumerateInternal(false, false);

    public static IReadOnlyList<AudioEndpointInfo> Enumerate(bool probeFormatCandidates = false) =>
        EnumerateInternal(true, probeFormatCandidates);

    private static IReadOnlyList<AudioEndpointInfo> EnumerateInternal(bool includeRender, bool probeFormatCandidates)
    {
        if (!OperatingSystem.IsWindows()) return [];
        using var apartment = new ComApartment();
        var enumerator = (IMMDeviceEnumeratorNative)new MMDeviceEnumeratorCom();
        var result = new List<AudioEndpointInfo>();
        try
        {
            AddFlow(CoreAudioNative.CaptureFlow, "Capture");
            if (includeRender) AddFlow(CoreAudioNative.RenderFlow, "Render");
        }
        finally { ComObject.Release(enumerator); }
        return result;

        void AddFlow(int flow, string direction)
        {
            CoreAudioNative.Check(enumerator.EnumAudioEndpoints(flow, CoreAudioNative.DeviceStateActive, out var collection), "EnumAudioEndpoints");
            try
            {
                CoreAudioNative.Check(collection.GetCount(out uint count), "IMMDeviceCollection.GetCount");
                for (uint i = 0; i < count; i++)
                {
                    CoreAudioNative.Check(collection.Item(i, out var device), "IMMDeviceCollection.Item");
                    try { result.Add(ReadEndpoint(device, direction, probeFormatCandidates)); }
                    finally { ComObject.Release(device); }
                }
            }
            finally { ComObject.Release(collection); }
        }
    }

    private static AudioEndpointInfo ReadEndpoint(IMMDeviceNative device, string direction, bool probeCandidates)
    {
        CoreAudioNative.Check(device.GetId(out string id), "IMMDevice.GetId");
        CoreAudioNative.Check(device.GetState(out uint state), "IMMDevice.GetState");
        string name = ReadFriendlyName(device) ?? id;
        IAudioClientNative? client = null;
        IntPtr format = IntPtr.Zero;
        try
        {
            Guid iid = CoreAudioNative.AudioClientId;
            CoreAudioNative.Check(device.Activate(ref iid, CoreAudioNative.ClsCtxAll, IntPtr.Zero, out IntPtr raw), "IMMDevice.Activate(IAudioClient)");
            client = ComObject.FromPointer<IAudioClientNative>(raw);
            CoreAudioNative.Check(client.GetMixFormat(out format), "IAudioClient.GetMixFormat");
            var wave = WaveFormatDescriptor.Read(format);
            double? defaultPeriod = null, minimumPeriod = null;
            int periodHr = client.GetDevicePeriod(out long default100ns, out long min100ns);
            if (periodHr >= 0)
            {
                defaultPeriod = default100ns / 10000.0;
                minimumPeriod = min100ns / 10000.0;
            }
            var shared = TrySharedPeriods(client, format);
            return new AudioEndpointInfo
            {
                Id = id, Name = name, Direction = direction, State = state,
                SampleRate = checked((int)wave.SampleRate), Channels = wave.Channels,
                BitsPerSample = wave.BitsPerSample, FormatDescription = wave.Description,
                DevicePeriodMilliseconds = defaultPeriod,
                MinimumDevicePeriodMilliseconds = minimumPeriod,
                DefaultSharedPeriodFrames = shared.Default,
                FundamentalSharedPeriodFrames = shared.Fundamental,
                MinimumSharedPeriodFrames = shared.Minimum,
                MaximumSharedPeriodFrames = shared.Maximum,
                SharedPeriodError = shared.Error,
                FormatCandidates = probeCandidates ? ProbeFormatCandidates(client) : []
            };
        }
        catch (Exception ex)
        {
            return new AudioEndpointInfo { Id = id, Name = name, Direction = direction, State = state, Error = ex.Message };
        }
        finally
        {
            if (format != IntPtr.Zero) Marshal.FreeCoTaskMem(format);
            ComObject.Release(client);
        }
    }

    private static string? ReadFriendlyName(IMMDeviceNative device)
    {
        if (device.OpenPropertyStore(0, out var store) < 0) return null; // STGM_READ
        try
        {
            var key = CoreAudioNative.FriendlyNameKey;
            if (store.GetValue(ref key, out var variant) < 0) return null;
            try { return variant.VariantType == 31 ? Marshal.PtrToStringUni(variant.StringPointer) : null; } // VT_LPWSTR
            finally { CoreAudioNative.PropVariantClear(ref variant); }
        }
        finally { ComObject.Release(store); }
    }

    private static (uint? Default, uint? Fundamental, uint? Minimum, uint? Maximum, string? Error)
        TrySharedPeriods(IAudioClientNative client, IntPtr format)
    {
        IntPtr unknown = IntPtr.Zero, client3 = IntPtr.Zero;
        try
        {
            unknown = Marshal.GetIUnknownForObject(client);
            Guid iid = CoreAudioNative.AudioClient3Id;
            int hr = Marshal.QueryInterface(unknown, in iid, out client3);
            if (hr < 0) return (null, null, null, null, CoreAudioNative.Hex(hr));
            IntPtr vtable = Marshal.ReadIntPtr(client3);
            IntPtr method = Marshal.ReadIntPtr(vtable, 18 * IntPtr.Size);
            var getPeriods = Marshal.GetDelegateForFunctionPointer<GetSharedPeriodsDelegate>(method);
            hr = getPeriods(client3, format, out uint def, out uint fundamental, out uint min, out uint max);
            return hr < 0 ? (null, null, null, null, CoreAudioNative.Hex(hr)) : (def, fundamental, min, max, null);
        }
        catch (Exception ex) { return (null, null, null, null, ex.Message); }
        finally
        {
            if (client3 != IntPtr.Zero) Marshal.Release(client3);
            if (unknown != IntPtr.Zero) Marshal.Release(unknown);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetSharedPeriodsDelegate(IntPtr self, IntPtr format,
        out uint defaultFrames, out uint fundamentalFrames, out uint minimumFrames, out uint maximumFrames);

    private static IReadOnlyList<AudioFormatSupport> ProbeFormatCandidates(IAudioClientNative client)
    {
        var rows = new List<AudioFormatSupport>();
        foreach (int rate in new[] { 44100, 48000, 96000 })
        foreach (int channels in new[] { 1, 2 })
        foreach ((int bits, bool floating) in new[] { (16, false), (24, false), (32, true) })
        foreach (bool extensible in new[] { false, true })
        {
            IntPtr format = extensible
                ? WaveFormatDescriptor.CreateExtensibleCandidate((uint)rate, (ushort)channels, (ushort)bits, floating)
                : WaveFormatDescriptor.CreateCandidate((uint)rate, (ushort)channels, (ushort)bits, floating);
            IntPtr closestSlot = Marshal.AllocCoTaskMem(IntPtr.Size);
            try
            {
                Marshal.WriteIntPtr(closestSlot, IntPtr.Zero);
                int shared = client.IsFormatSupported(CoreAudioNative.SharedMode, format, closestSlot);
                IntPtr closest = Marshal.ReadIntPtr(closestSlot);
                if (closest != IntPtr.Zero) Marshal.FreeCoTaskMem(closest);
                // An exclusive query requires a NULL closest-match pointer. No stream is opened.
                int exclusive = client.IsFormatSupported(CoreAudioNative.ExclusiveMode, format, IntPtr.Zero);
                rows.Add(new AudioFormatSupport
                {
                    Descriptor = extensible ? "WAVEFORMATEXTENSIBLE" : "WAVEFORMATEX",
                    SampleRate = rate, Channels = channels, BitsPerSample = bits,
                    Encoding = floating ? "IEEE float" : "PCM",
                    SharedHResult = CoreAudioNative.Hex(shared), ExclusiveHResult = CoreAudioNative.Hex(exclusive),
                    SharedExact = shared == 0, ExclusiveExact = exclusive == 0
                });
            }
            finally
            {
                Marshal.FreeCoTaskMem(closestSlot);
                Marshal.FreeCoTaskMem(format);
            }
        }
        return rows;
    }
}
