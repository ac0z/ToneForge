using System.Runtime.InteropServices;

namespace ToneForge.Audio;

/// <summary>
/// WASAPI render calls are owned by one render worker. This contract is internal and
/// has no production factory or physical activation path in Phase 6E. The fake driver
/// exercises the exact GetCurrentPadding/GetBuffer/ReleaseBuffer sequence.
/// </summary>
internal interface ISharedRenderDriver
{
    bool IsHardware { get; }
    string EndpointId { get; }
    int SampleRate { get; }
    int Channels { get; }
    int BufferFrames { get; }
    void Start();
    int GetCurrentPadding();
    IntPtr GetBuffer(int frames);
    void ReleaseBuffer(int framesWritten, uint flags);
    void Stop();
}

internal enum RenderPumpState { Prepared, Running, SafeMuted, Faulted, Stopped }

/// <summary>
/// Serializes the final permission check with delivery to the render driver.
/// Revocation latches immediately and then waits for an already entered release
/// to finish. Once Revoke returns, no later nonzero packet can be submitted by
/// this fence. A release already in flight when revocation begins can complete;
/// the OS and device may also still contain previously delivered frames.
/// </summary>
internal sealed class RenderSubmissionFence
{
    private readonly object _sync = new();
    private long _epoch = 1;
    private int _revoked;

    internal long Epoch => Volatile.Read(ref _epoch);
    internal bool IsRevoked => Volatile.Read(ref _revoked) != 0;

    /// <summary>Called only by the render owner after a successful GetBuffer.</summary>
    internal bool Release(ISharedRenderDriver driver, IAudioOutputSafetyGate gate,
        int frames, bool filled, long blockEpoch)
    {
        lock (_sync)
        {
            bool submit;
            try
            {
                submit = filled && Volatile.Read(ref _revoked) == 0 &&
                    blockEpoch == _epoch && gate.IsOutputPermitted &&
                    // A gate may revoke synchronously while checking permission.
                    Volatile.Read(ref _revoked) == 0 && blockEpoch == _epoch;
            }
            catch
            {
                // A throwing gate cannot leave GetBuffer unmatched.
                driver.ReleaseBuffer(0, 0);
                throw;
            }
            // ReleaseBuffer(0) discards a successfully acquired shared-mode packet.
            // Keep the final check and COM handoff in the same critical section.
            driver.ReleaseBuffer(submit ? frames : 0, 0);
            return submit;
        }
    }

    /// <summary>
    /// Fast atomic latch followed by a quiescence barrier. A caller must not hold
    /// a controller lock: the permission check inside Release may read the controller.
    /// </summary>
    internal void Revoke()
    {
        Volatile.Write(ref _revoked, 1);
        lock (_sync)
            _epoch = checked(_epoch + 1);
    }
}

/// <summary>
/// Single-thread render worker core. Construction and tests cannot initialize a
/// physical WASAPI stream: hardware drivers are rejected before their Start method.
/// The native driver must only be connected after a separately approved physical
/// route, output safety gate, and same-thread worker lifecycle exist.
/// </summary>
internal sealed class WasapiRenderPump
{
    private readonly ISharedRenderDriver _driver;
    private readonly IAudioOutputSafetyGate _safetyGate;
    private readonly float[] _gated;
    private readonly int _blockFrames;
    private readonly int _channels;
    private readonly string _endpointId;
    private readonly RenderSubmissionFence _submissionFence = new();
    private readonly Action? _beforeDeliveryFence;
    private int _ownerThreadId;
    private int _state;
    private int _muteRequested;
    private long _nextFrame;
    private long _blocksWritten;
    private long _bufferFullBlocks;
    private string? _lastFault;
    private bool _driverStopped;

    internal WasapiRenderPump(ISharedRenderDriver driver, string explicitEndpointId,
        int sampleRate, int channels, int blockFrames, IAudioOutputSafetyGate safetyGate,
        Action? beforeDeliveryFence = null)
    {
        _driver = driver ?? throw new ArgumentNullException(nameof(driver));
        _safetyGate = safetyGate ?? throw new ArgumentNullException(nameof(safetyGate));
        if (string.IsNullOrWhiteSpace(explicitEndpointId) ||
            !string.Equals(driver.EndpointId, explicitEndpointId, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The render endpoint must match the exact selected ID.", nameof(explicitEndpointId));
        if (sampleRate is < 8000 or > 192000 || channels is < 1 or > 8 ||
            blockFrames is < 1 or > 8192 || blockFrames > sampleRate ||
            driver.SampleRate != sampleRate || driver.Channels != channels ||
            driver.BufferFrames < blockFrames || driver.BufferFrames > sampleRate)
            throw new NotSupportedException("Exact float32 render format and bounded endpoint buffer are required.");
        if (driver.IsHardware || safetyGate.MayTargetPhysicalEndpoint)
            throw new InvalidOperationException("Physical WASAPI output is disabled in Phase 6E.");
        _endpointId = explicitEndpointId;
        _blockFrames = blockFrames;
        _channels = channels;
        _gated = new float[checked(blockFrames * channels)];
        _beforeDeliveryFence = beforeDeliveryFence;
    }

    internal RenderPumpState State => (RenderPumpState)Volatile.Read(ref _state);
    internal string EndpointId => _endpointId;
    internal int SampleRate => _driver.SampleRate;
    internal int Channels => _channels;
    internal int BlockFrames => _blockFrames;
    internal long BlocksWritten => Interlocked.Read(ref _blocksWritten);
    internal long BufferFullBlocks => Interlocked.Read(ref _bufferFullBlocks);
    internal string? LastFault => Volatile.Read(ref _lastFault);
    internal RenderSubmissionFence SubmissionFence => _submissionFence;

    /// <summary>Start must run on the worker that will call GetBuffer and Stop.</summary>
    internal void Start()
    {
        if (State != RenderPumpState.Prepared) throw new InvalidOperationException("A new pump is required.");
        if (_driver.IsHardware || _safetyGate.MayTargetPhysicalEndpoint)
            throw new InvalidOperationException("Physical WASAPI output is disabled in Phase 6E.");
        if (Volatile.Read(ref _muteRequested) != 0 || _submissionFence.IsRevoked)
            throw new InvalidOperationException("Output was revoked before startup.");
        _ownerThreadId = Environment.CurrentManagedThreadId;
        try
        {
            _driver.Start();
            if (Volatile.Read(ref _muteRequested) != 0)
                throw new InvalidOperationException("Output muted during startup.");
            Volatile.Write(ref _state, (int)RenderPumpState.Running);
        }
        catch (Exception ex)
        {
            Fault(ex);
            // Start can fail after the driver has partially opened its stream, or
            // an emergency mute can arrive just after a successful Start. The
            // render owner must close that stream before leaving this method.
            try { StopDriverOnOwnerThread(); }
            catch (Exception stopEx)
            {
                Volatile.Write(ref _lastFault,
                    $"Startup failed: {ex.Message}; render cleanup failed: {stopEx.Message}");
            }
            throw;
        }
    }

    /// <summary>
    /// The only sample path to GetBuffer. Gate, finite/ceiling check, padding check,
    /// GetBuffer, copy and ReleaseBuffer all execute on the same worker. If a buffer
    /// was acquired but not filled, ReleaseBuffer(0) still closes the pair.
    /// </summary>
    internal unsafe bool TryRender(ReadOnlySpan<float> input, long framePosition)
    {
        AssertOwner();
        long blockEpoch = _submissionFence.Epoch;
        if (State != RenderPumpState.Running || Volatile.Read(ref _muteRequested) != 0 ||
            _submissionFence.IsRevoked) return false;
        if (input.Length != _gated.Length || framePosition != _nextFrame)
        {
            Fault(new InvalidDataException("Render block size or frame position mismatch."));
            return false;
        }
        try
        {
            _gated.AsSpan().Clear();
            if (!_safetyGate.Filter(input, _gated) || Volatile.Read(ref _muteRequested) != 0 ||
                !_safetyGate.IsOutputPermitted)
            {
                EmergencyMute();
                return false;
            }
            foreach (float sample in _gated)
                if (!float.IsFinite(sample) || Math.Abs(sample) > VirtualOutputSafetyGate.OutputCeiling)
                    throw new InvalidDataException("Output safety gate produced an invalid or excessive sample.");

            int padding = _driver.GetCurrentPadding();
            if (padding < 0 || padding > _driver.BufferFrames)
                throw new InvalidDataException("WASAPI returned invalid render padding.");
            if (_blocksWritten > 0 && padding == 0)
                throw new InvalidDataException("Render queue drained after prior output; possible underrun.");
            if (_driver.BufferFrames - padding < _blockFrames)
            {
                Interlocked.Increment(ref _bufferFullBlocks);
                return false;
            }

            IntPtr pointer = _driver.GetBuffer(_blockFrames);
            bool filled = false;
            bool released = false;
            try
            {
                if (pointer == IntPtr.Zero)
                    throw new InvalidDataException("WASAPI returned a null render buffer.");
                if (Volatile.Read(ref _muteRequested) != 0 || !_safetyGate.IsOutputPermitted)
                    return false;
                _gated.AsSpan().CopyTo(new Span<float>((void*)pointer, _gated.Length));
                if (Volatile.Read(ref _muteRequested) != 0 || !_safetyGate.IsOutputPermitted)
                    return false;
                filled = true;
                // Deterministic test seam immediately before the final delivery fence.
                // Product construction leaves this null, with no callback on the worker.
                _beforeDeliveryFence?.Invoke();
            }
            finally
            {
                // ReleaseBuffer must pair with GetBuffer on this exact worker.
                // The fence serializes revocation and this last delivery point.
                bool submitted = _submissionFence.Release(_driver, _safetyGate,
                    _blockFrames, filled && Volatile.Read(ref _muteRequested) == 0,
                    blockEpoch);
                if (submitted)
                {
                    _nextFrame = checked(_nextFrame + _blockFrames);
                    Interlocked.Increment(ref _blocksWritten);
                    released = true;
                }
                else EmergencyMute();
            }
            return released;
        }
        catch (Exception ex)
        {
            Fault(ex);
            return false;
        }
    }

    /// <summary>
    /// Revokes the current epoch and waits for any in-flight ReleaseBuffer to
    /// finish. It makes no COM call on the caller thread. Never call from an
    /// audio callback that requires a strictly nonblocking request.
    /// </summary>
    internal void EmergencyMute()
    {
        Volatile.Write(ref _muteRequested, 1);
        _submissionFence.Revoke();
        _safetyGate.EmergencyMute();
        if (State == RenderPumpState.Running)
            Volatile.Write(ref _state, (int)RenderPumpState.SafeMuted);
    }

    internal void DeviceDisconnected()
    {
        Volatile.Write(ref _muteRequested, 1);
        _submissionFence.Revoke();
        _safetyGate.NotifyDeviceDisconnected();
        Volatile.Write(ref _lastFault, "Selected render endpoint disconnected.");
        Volatile.Write(ref _state, (int)RenderPumpState.Faulted);
    }

    /// <summary>Must be invoked on the render worker after it has stopped submitting blocks.</summary>
    internal void StopOnOwnerThread()
    {
        AssertOwner();
        if (State == RenderPumpState.Stopped) return;
        EmergencyMute();
        try { StopDriverOnOwnerThread(); }
        catch (Exception ex) { Fault(ex); throw; }
        if (State != RenderPumpState.Faulted)
            Volatile.Write(ref _state, (int)RenderPumpState.Stopped);
    }

    private void AssertOwner()
    {
        if (_ownerThreadId == 0 || Environment.CurrentManagedThreadId != _ownerThreadId)
            throw new InvalidOperationException("Render API calls must stay on the Start/GetBuffer/Stop owner thread.");
    }

    private void StopDriverOnOwnerThread()
    {
        if (_driverStopped) return;
        _driver.Stop();
        _driverStopped = true;
    }

    private void Fault(Exception ex)
    {
        Volatile.Write(ref _muteRequested, 1);
        _submissionFence.Revoke();
        Volatile.Write(ref _lastFault, ex.Message);
        _safetyGate.NotifyFault(ex.Message);
        Volatile.Write(ref _state, (int)RenderPumpState.Faulted);
    }
}
