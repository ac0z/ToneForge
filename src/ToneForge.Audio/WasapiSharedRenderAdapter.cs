namespace ToneForge.Audio;

/// <summary>
/// An explicit WASAPI shared-mode render endpoint candidate. The Phase 6E adapter
/// validates read-only endpoint metadata and the format contract, but deliberately
/// has no path to IAudioClient.Initialize/Start or IAudioRenderClient.GetBuffer.
/// Physical route, audible destination, feedback, and session approval are not
/// established by a Windows endpoint name or mix-format query.
/// </summary>
public sealed class WasapiSharedRenderAdapter : IAudioBlockRenderer
{
    private WasapiSharedRenderAdapter(AudioEndpointInfo capture, AudioEndpointInfo render,
        int blockFrames)
    {
        CaptureEndpointId = capture.Id;
        RenderEndpointId = render.Id;
        RenderEndpointName = render.Name;
        SampleRate = render.SampleRate;
        Channels = render.Channels;
        BlockFrames = blockFrames;
        MixFormatDescription = render.FormatDescription;
        RequestedBufferFrames = checked(blockFrames * 10);
    }

    public string CaptureEndpointId { get; }
    public string RenderEndpointId { get; }
    public string RenderEndpointName { get; }
    public string MixFormatDescription { get; }
    public int SampleRate { get; }
    public int Channels { get; }
    public int BlockFrames { get; }
    public int RequestedBufferFrames { get; }
    public int? ActualEndpointBufferFrames => null;
    public double? ApiReportedRenderLatencyMilliseconds => null;
    public bool IsPhysical => true;
    public bool IsStreamInitialized => false;
    public bool PhysicalRouteVerified => false;

    /// <summary>
    /// Reads active endpoint identity/format only. Enumerate does not Initialize or
    /// Start a WASAPI stream. No default endpoint fallback is used.
    /// </summary>
    public static WasapiSharedRenderAdapter DiscoverCandidate(string captureEndpointId,
        string renderEndpointId, int blockFrames)
    {
        if (string.IsNullOrWhiteSpace(captureEndpointId) || string.IsNullOrWhiteSpace(renderEndpointId))
            throw new ArgumentException("Explicit capture and render endpoint IDs are required.");
        IReadOnlyList<AudioEndpointInfo> endpoints = WasapiEndpointCatalog.Enumerate();
        AudioEndpointInfo capture = endpoints.FirstOrDefault(x =>
            string.Equals(x.Id, captureEndpointId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Direction, "Capture", StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("The exact active capture endpoint was not found.", nameof(captureEndpointId));
        AudioEndpointInfo render = endpoints.FirstOrDefault(x =>
            string.Equals(x.Id, renderEndpointId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Direction, "Render", StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("The exact active render endpoint was not found.", nameof(renderEndpointId));
        return PrepareFromMetadata(capture, render, blockFrames);
    }

    /// <summary>Pure preflight for saved endpoint metadata and hardware-free tests.</summary>
    public static WasapiSharedRenderAdapter PrepareFromMetadata(AudioEndpointInfo capture,
        AudioEndpointInfo render, int blockFrames)
    {
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(render);
        if (blockFrames is < 1 or > 8192)
            throw new ArgumentOutOfRangeException(nameof(blockFrames));
        if (string.IsNullOrWhiteSpace(capture.Id) || string.IsNullOrWhiteSpace(render.Id) ||
            string.Equals(capture.Id, render.Id, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Two distinct, explicit endpoint IDs are required.");
        if (!string.Equals(capture.Direction, "Capture", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(render.Direction, "Render", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Capture and render endpoint directions are required.");
        if (capture.State != CoreAudioNative.DeviceStateActive ||
            render.State != CoreAudioNative.DeviceStateActive ||
            capture.Error is not null || render.Error is not null)
            throw new ArgumentException("Both endpoints must have a usable active metadata snapshot.");
        if (capture.SampleRate is < 8000 or > 192000 || capture.Channels is < 1 or > 8 ||
            capture.BitsPerSample != 32 || !IsFloat32(capture.FormatDescription) ||
            render.SampleRate != capture.SampleRate || render.Channels != capture.Channels ||
            render.BitsPerSample != capture.BitsPerSample || !IsFloat32(render.FormatDescription))
            throw new NotSupportedException("Exact matching interleaved float32 capture/render mix formats are required; resampling is not implemented.");
        if (blockFrames > capture.SampleRate)
            throw new ArgumentOutOfRangeException(nameof(blockFrames));
        // The requested size is a planning number only. Windows chooses the real
        // buffer at Initialize/GetBufferSize, and no such call occurs in Phase 6E.
        _ = checked(blockFrames * 10);
        return new WasapiSharedRenderAdapter(capture, render, blockFrames);
    }

    /// <summary>
    /// There is no physical render authorization or stream in Phase 6E. This method
    /// remains fail-closed even if a caller bypasses FullDuplexAudioEngine.
    /// </summary>
    public void Start() =>
        throw new InvalidOperationException("Physical WASAPI rendering is disabled: route verification and scoped approval are absent.");

    public void Render(ReadOnlySpan<float> interleavedSamples, long renderFramePosition) =>
        throw new InvalidOperationException("Physical WASAPI rendering is disabled: route verification, scoped approval, and an initialized renderer are absent.");

    public void Stop() { /* No physical stream can start in this phase. */ }

    private static bool IsFloat32(string description) =>
        !string.IsNullOrWhiteSpace(description) &&
        description.Contains("float", StringComparison.OrdinalIgnoreCase) &&
        description.Contains("32", StringComparison.OrdinalIgnoreCase);
}
