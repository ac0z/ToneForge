using System.Runtime.InteropServices;

namespace ToneForge.Audio;

/// <summary>
/// No Phase 6E code can issue this capability. A later, separately approved
/// physical-output integration must deliberately add a scoped issuer.
/// </summary>
internal sealed class PhysicalRenderAuthorization
{
    private PhysicalRenderAuthorization() { }
}

/// <summary>
/// Native WASAPI shared render transport, intentionally not connected to a product
/// entrypoint. OpenExplicit initializes a physical stream; Phase 6E never calls it.
/// The render pump rejects IsHardware, so this class cannot emit through the
/// currently exposed engine. Opening/arming it needs a later approved integration.
/// </summary>
internal sealed class WasapiNativeRenderDriver : ISharedRenderDriver
{
    private static readonly Guid RenderClientId = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    private const long RequestedBufferDuration100ns = 1_000_000; // 100 ms planning request
    private readonly int _ownerThreadId;
    private ComApartment? _apartment;
    private IMMDeviceEnumeratorNative? _enumerator;
    private IMMDeviceNative? _device;
    private IAudioClientNative? _audioClient;
    private IAudioRenderClientNative? _renderClient;
    private bool _started;
    private bool _bufferAcquired;
    private int _acquiredFrames;
    private bool _disposed;

    private WasapiNativeRenderDriver(string endpointId, int sampleRate, int channels)
    {
        EndpointId = endpointId;
        SampleRate = sampleRate;
        Channels = channels;
        _ownerThreadId = Environment.CurrentManagedThreadId;
    }

    public bool IsHardware => true;
    public string EndpointId { get; }
    public int SampleRate { get; }
    public int Channels { get; }
    public int BufferFrames { get; private set; }
    internal double? ApiReportedLatencyMilliseconds { get; private set; }

    /// <summary>
    /// Future, explicit physical integration only. This method is deliberately
    /// unreachable from WasapiSharedRenderAdapter or FullDuplexAudioEngine.
    /// It has no default-device fallback and rechecks active render metadata.
    /// </summary>
    internal static WasapiNativeRenderDriver OpenExplicitOnRenderThread(
        string renderEndpointId, int sampleRate, int channels,
        PhysicalRenderAuthorization authorization)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (string.IsNullOrWhiteSpace(renderEndpointId))
            throw new ArgumentException("An exact render endpoint ID is required.", nameof(renderEndpointId));
        if (sampleRate is < 8000 or > 192000 || channels is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        // Read-only endpoint catalog check before IAudioClient.Initialize.
        AudioEndpointInfo endpoint = WasapiEndpointCatalog.Enumerate().FirstOrDefault(x =>
            string.Equals(x.Id, renderEndpointId, StringComparison.OrdinalIgnoreCase) &&
            x.Direction == "Render" && x.State == CoreAudioNative.DeviceStateActive &&
            x.Error is null) ?? throw new ArgumentException("The exact active render endpoint is unavailable.", nameof(renderEndpointId));
        if (endpoint.SampleRate != sampleRate || endpoint.Channels != channels ||
            endpoint.BitsPerSample != 32 ||
            !endpoint.FormatDescription.Contains("float", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("The exact render mix format must be interleaved float32.");

        var driver = new WasapiNativeRenderDriver(renderEndpointId, sampleRate, channels);
        try
        {
            driver._apartment = new ComApartment();
            driver._enumerator = (IMMDeviceEnumeratorNative)new MMDeviceEnumeratorCom();
            CoreAudioNative.Check(driver._enumerator.GetDevice(renderEndpointId, out var device),
                "IMMDeviceEnumerator.GetDevice(exact render ID)");
            driver._device = device;
            CoreAudioNative.Check(device.GetState(out uint state), "IMMDevice.GetState(render)");
            if (state != CoreAudioNative.DeviceStateActive)
                throw new IOException("The render endpoint became inactive.");
            Guid clientId = CoreAudioNative.AudioClientId;
            CoreAudioNative.Check(device.Activate(ref clientId, CoreAudioNative.ClsCtxAll,
                IntPtr.Zero, out IntPtr rawClient), "IMMDevice.Activate(IAudioClient)");
            driver._audioClient = ComObject.FromPointer<IAudioClientNative>(rawClient);
            IntPtr mix = IntPtr.Zero;
            try
            {
                CoreAudioNative.Check(driver._audioClient.GetMixFormat(out mix),
                    "IAudioClient.GetMixFormat(render)");
                WaveFormatDescriptor format = WaveFormatDescriptor.Read(mix);
                if (!format.IsFloat32 || format.SampleRate != sampleRate ||
                    format.Channels != channels || format.BlockAlign != channels * sizeof(float))
                    throw new NotSupportedException("Render endpoint mix format changed before initialization.");
                CoreAudioNative.Check(driver._audioClient.Initialize(CoreAudioNative.SharedMode,
                    0, RequestedBufferDuration100ns, 0, mix, IntPtr.Zero),
                    "IAudioClient.Initialize(shared render)");
            }
            finally { if (mix != IntPtr.Zero) Marshal.FreeCoTaskMem(mix); }
            CoreAudioNative.Check(driver._audioClient.GetBufferSize(out uint frames),
                "IAudioClient.GetBufferSize(render)");
            if (frames is < 1 or > 192000)
                throw new InvalidDataException("WASAPI returned an invalid render buffer size.");
            driver.BufferFrames = checked((int)frames);
            if (driver._audioClient.GetStreamLatency(out long latency100ns) >= 0)
                driver.ApiReportedLatencyMilliseconds = latency100ns / 10_000.0;
            Guid serviceId = RenderClientId;
            CoreAudioNative.Check(driver._audioClient.GetService(ref serviceId, out IntPtr rawRender),
                "IAudioClient.GetService(IAudioRenderClient)");
            driver._renderClient = ComObject.FromPointer<IAudioRenderClientNative>(rawRender);
            return driver;
        }
        catch
        {
            driver.DisposeOnOwnerThread();
            throw;
        }
    }

    public void Start()
    {
        AssertOwner();
        if (_started || _disposed || _audioClient is null || _renderClient is null)
            throw new InvalidOperationException("Render stream is unavailable or already started.");
        CoreAudioNative.Check(_audioClient.Start(), "IAudioClient.Start(render)");
        _started = true;
    }

    public int GetCurrentPadding()
    {
        AssertRunning();
        CoreAudioNative.Check(_audioClient!.GetCurrentPadding(out uint padding),
            "IAudioClient.GetCurrentPadding(render)");
        return checked((int)padding);
    }

    public IntPtr GetBuffer(int frames)
    {
        AssertRunning();
        if (_bufferAcquired || frames < 1 || frames > BufferFrames)
            throw new InvalidOperationException("Invalid or nested render buffer request.");
        CoreAudioNative.Check(_renderClient!.GetBuffer(checked((uint)frames), out IntPtr data),
            "IAudioRenderClient.GetBuffer");
        _bufferAcquired = true;
        _acquiredFrames = frames;
        return data;
    }

    public void ReleaseBuffer(int framesWritten, uint flags)
    {
        AssertRunning();
        if (!_bufferAcquired || (framesWritten != 0 && framesWritten != _acquiredFrames))
            throw new InvalidOperationException("Unpaired render buffer release.");
        try
        {
            CoreAudioNative.Check(_renderClient!.ReleaseBuffer(checked((uint)framesWritten), flags),
                "IAudioRenderClient.ReleaseBuffer");
        }
        finally { _bufferAcquired = false; _acquiredFrames = 0; }
    }

    public void Stop()
    {
        AssertOwner();
        if (_bufferAcquired)
            throw new InvalidOperationException("Cannot stop with an unreleased render buffer.");
        if (_started && _audioClient is not null)
        {
            try
            {
                CoreAudioNative.Check(_audioClient.Stop(), "IAudioClient.Stop(render)");
                // Reset is valid only for a stopped stream. It flushes pending
                // WASAPI frames before the COM objects are released; it cannot
                // retract samples already handed to the device or made audible.
                CoreAudioNative.Check(_audioClient.Reset(), "IAudioClient.Reset(render)");
            }
            finally { _started = false; DisposeOnOwnerThread(); }
        }
        else DisposeOnOwnerThread();
    }

    internal void DisposeOnOwnerThread()
    {
        AssertOwner();
        if (_disposed) return;
        _disposed = true;
        // IAudioRenderClient is released on its GetService thread, per WASAPI.
        ComObject.Release(_renderClient);
        ComObject.Release(_audioClient);
        ComObject.Release(_device);
        ComObject.Release(_enumerator);
        _renderClient = null;
        _audioClient = null;
        _device = null;
        _enumerator = null;
        _apartment?.Dispose();
        _apartment = null;
    }

    private void AssertRunning()
    {
        AssertOwner();
        if (!_started || _disposed) throw new InvalidOperationException("Render stream is not active.");
    }

    private void AssertOwner()
    {
        if (Environment.CurrentManagedThreadId != _ownerThreadId)
            throw new InvalidOperationException("All render COM calls and releases must use the opening thread.");
    }
}

[ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioRenderClientNative
{
    [PreserveSig] int GetBuffer(uint frames, out IntPtr data);
    [PreserveSig] int ReleaseBuffer(uint framesWritten, uint flags);
}
