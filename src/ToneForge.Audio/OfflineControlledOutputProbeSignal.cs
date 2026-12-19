namespace ToneForge.Audio;

/// <summary>
/// Inert, in-memory signal for validating the limits proposed for a future single
/// physical-output experiment. This class has no renderer, endpoint, authorization,
/// capture, or MIDI reference. It does not grant permission to open an audio stream.
/// The independent wall-clock watchdog and physical level controls are outside it.
/// </summary>
internal sealed class OfflineControlledOutputProbeSignal
{
    internal const int SampleRate = 44100;
    internal const int Channels = 2;
    internal const int BlockFrames = 441;
    internal const int MaximumFrames = SampleRate; // At most one second of samples.
    internal const int RampFrames = SampleRate / 10; // 100 ms at each edge.
    internal const float MaximumPerChannelPeak = 0.005f;
    internal const float MaximumSummedStereoPeak = 0.01f;
    internal const int FrequencyHz = 440;

    private readonly object _sync = new();
    private int _state = (int)OfflineProbeState.Muted;
    private int _framesGenerated;

    internal OfflineProbeState State => (OfflineProbeState)Volatile.Read(ref _state);
    internal int FramesGenerated => Volatile.Read(ref _framesGenerated);

    /// <summary>One-shot, offline generation only. No endpoint can be opened here.</summary>
    internal void BeginOfflineGeneration()
    {
        lock (_sync)
        {
            if (State != OfflineProbeState.Muted)
                throw new InvalidOperationException("A fresh offline probe is required after stop or completion.");
            Volatile.Write(ref _state, (int)OfflineProbeState.Generating);
        }
    }

    /// <summary>
    /// Always clears the full destination first. A malformed block permanently
    /// faults this one-shot generator. The final block ends at exact zero.
    /// </summary>
    internal bool TryGenerateNextBlock(Span<float> destination)
    {
        lock (_sync)
        {
            destination.Clear();
            if (destination.Length != BlockFrames * Channels)
            {
                Volatile.Write(ref _state, (int)OfflineProbeState.Faulted);
                return false;
            }
            if (State != OfflineProbeState.Generating) return false;
            int firstFrame = _framesGenerated;
            if (firstFrame >= MaximumFrames)
            {
                Volatile.Write(ref _state, (int)OfflineProbeState.Finished);
                return false;
            }
            for (int frame = 0; frame < BlockFrames; frame++)
            {
                int position = firstFrame + frame;
                double envelope = Math.Min(1.0,
                    Math.Min(position / (double)RampFrames,
                        (MaximumFrames - 1 - position) / (double)RampFrames));
                float sample = (float)(MaximumPerChannelPeak * envelope *
                    Math.Sin(2.0 * Math.PI * FrequencyHz * position / SampleRate));
                destination[frame * Channels] = sample;
                destination[frame * Channels + 1] = sample;
            }
            Volatile.Write(ref _framesGenerated, firstFrame + BlockFrames);
            if (_framesGenerated == MaximumFrames)
                Volatile.Write(ref _state, (int)OfflineProbeState.Finished);
            return true;
        }
    }

    /// <summary>Drains in-flight memory generation; cannot retract handed-off audio.</summary>
    internal void Stop()
    {
        lock (_sync)
            if (State != OfflineProbeState.Faulted)
                Volatile.Write(ref _state, (int)OfflineProbeState.Stopped);
    }
}

internal enum OfflineProbeState { Muted, Generating, Finished, Stopped, Faulted }
