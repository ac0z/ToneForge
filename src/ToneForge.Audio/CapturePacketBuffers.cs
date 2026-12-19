namespace ToneForge.Audio;

/// <summary>
/// Reuses fixed raw and decoded packet storage for one capture worker. The endpoint buffer may
/// be at most one second and each packet must fit it. Progress snapshots own a copy.
/// </summary>
internal sealed class CapturePacketBuffers
{
    private readonly WaveFormatDescriptor _format;
    private readonly int _capacityFrames;
    private uint _packetFrames;
    private int _packetByteCount;
    private readonly byte[] _rawBytes;
    private readonly float[] _samples;

    internal CapturePacketBuffers(WaveFormatDescriptor format, uint endpointBufferFrames)
    {
        if (format.SampleRate is < 8000 or > 192000 || format.Channels is < 1 or > 8 ||
            format.BlockAlign == 0 || endpointBufferFrames == 0 ||
            endpointBufferFrames > format.SampleRate)
            throw new InvalidDataException("Invalid capture format or endpoint buffer size.");
        _format = format;
        _capacityFrames = checked((int)endpointBufferFrames);
        _rawBytes = new byte[checked(_capacityFrames * format.BlockAlign)];
        _samples = new float[checked(_capacityFrames * format.Channels)];
    }

    internal byte[] RawBytes => _rawBytes;
    internal int CapacityFrames => _capacityFrames;

    internal int PreparePacket(uint frames)
    {
        if (frames > _format.SampleRate || frames > _capacityFrames)
            throw new InvalidDataException("Capture packet exceeds the bounded endpoint buffer.");
        int neededFrames = checked((int)frames);
        _packetFrames = frames;
        _packetByteCount = checked(neededFrames * _format.BlockAlign);
        return _packetByteCount;
    }

    internal Span<float> DecodePrepared(bool silent)
    {
        Span<float> packetSamples = _samples.AsSpan(0, checked((int)(_packetFrames * _format.Channels)));
        AudioSampleDecoder.DecodeInto(_rawBytes.AsSpan(0, _packetByteCount), _format,
            _packetFrames, silent, packetSamples);
        return packetSamples;
    }

    internal static AudioFrameSnapshot CreateProgressSnapshot(ReadOnlySpan<float> packetSamples,
        int channels, int sampleRate, float rms, float peak, DateTimeOffset timestampUtc,
        long packetIndex, double? observedNextPacketPercentOfBuffer)
        => new(packetSamples.ToArray(), channels, sampleRate, rms, peak, timestampUtc)
        {
            PacketIndex = packetIndex,
            ObservedNextPacketPercentOfBuffer = observedNextPacketPercentOfBuffer
        };
}
