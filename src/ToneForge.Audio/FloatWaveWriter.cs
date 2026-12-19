using System.Runtime.InteropServices;

namespace ToneForge.Audio;

/// <summary>Bounded, streaming IEEE float WAV writer. The RIFF/fact/data sizes are finalized on Dispose.</summary>
public sealed class FloatWaveWriter : IDisposable
{
    private readonly FileStream _stream;
    private readonly BinaryWriter _writer;
    private readonly int _channels;
    private bool _disposed;
    private long _frames;

    public FloatWaveWriter(string path, int sampleRate, int channels)
    {
        if (sampleRate is < 8000 or > 192000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels is < 1 or > 8) throw new ArgumentOutOfRangeException(nameof(channels));
        _channels = channels;
        _stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        _writer = new BinaryWriter(_stream);
        _writer.Write("RIFF"u8);
        _writer.Write(0u); // patched on Dispose
        _writer.Write("WAVE"u8);
        _writer.Write("fmt "u8);
        _writer.Write(16u);
        _writer.Write((ushort)3); // WAVE_FORMAT_IEEE_FLOAT
        _writer.Write((ushort)channels);
        _writer.Write((uint)sampleRate);
        _writer.Write(checked((uint)(sampleRate * channels * sizeof(float))));
        _writer.Write(checked((ushort)(channels * sizeof(float))));
        _writer.Write((ushort)32);
        _writer.Write("fact"u8);
        _writer.Write(4u);
        _writer.Write(0u); // frames per channel, patched on Dispose
        _writer.Write("data"u8);
        _writer.Write(0u); // data bytes, patched on Dispose
    }

    public long FramesWritten => _frames;

    public void Write(ReadOnlySpan<float> interleavedSamples)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (interleavedSamples.Length % _channels != 0)
            throw new ArgumentException("Samples must contain complete interleaved frames.", nameof(interleavedSamples));
        long incomingFrames = interleavedSamples.Length / _channels;
        if ((_frames + incomingFrames) * _channels * sizeof(float) > uint.MaxValue - 48)
            throw new InvalidOperationException("Classic RIFF WAV size limit exceeded.");
        foreach (float sample in interleavedSamples)
            if (!float.IsFinite(sample)) throw new InvalidDataException("WAV sample must be finite.");
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("WAV writer requires little-endian PCM.");
        _stream.Write(MemoryMarshal.AsBytes(interleavedSamples));
        _frames += incomingFrames;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            long fileLength = _stream.Position;
            _stream.Position = 4;
            _writer.Write(checked((uint)(fileLength - 8)));
            _stream.Position = 44;
            _writer.Write(checked((uint)_frames));
            _stream.Position = 52;
            _writer.Write(checked((uint)(_frames * _channels * sizeof(float))));
            _writer.Flush();
        }
        finally { _writer.Dispose(); }
    }
}
