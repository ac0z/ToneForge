using System.Buffers.Binary;

namespace ToneForge.Audio;

public sealed record FloatWaveData(int SampleRate, int Channels, float[] InterleavedSamples)
{
    public int Frames => InterleavedSamples.Length / Channels;
}

/// <summary>Reads bounded IEEE float32 RIFF/WAVE files for offline analysis; no audio device is opened.</summary>
public static class FloatWaveReader
{
    public const int MaximumSamples = 20_000_000;
    public const long MaximumFileBytes = 256L * 1024 * 1024;

    public static FloatWaveData Read(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        if (stream.Length > MaximumFileBytes)
            throw new InvalidDataException("WAV exceeds the bounded offline file size.");
        if (stream.Length < 44 || System.Text.Encoding.ASCII.GetString(reader.ReadBytes(4)) != "RIFF")
            throw new InvalidDataException("Expected a RIFF WAV file.");
        uint riffSize = reader.ReadUInt32();
        long riffEnd = riffSize + 8L;
        if (riffEnd > stream.Length || System.Text.Encoding.ASCII.GetString(reader.ReadBytes(4)) != "WAVE")
            throw new InvalidDataException("Truncated or invalid WAVE header.");

        int rate = 0, channels = 0, blockAlign = 0;
        bool float32 = false;
        long dataOffset = -1;
        uint dataSize = 0;
        while (stream.Position + 8 <= riffEnd)
        {
            string chunk = System.Text.Encoding.ASCII.GetString(reader.ReadBytes(4));
            uint size = reader.ReadUInt32();
            long next = checked(stream.Position + size + (size & 1));
            if (next > riffEnd) throw new InvalidDataException("WAV chunk extends beyond RIFF container.");
            if (chunk == "fmt ")
            {
                if (size < 16) throw new InvalidDataException("Invalid WAV format chunk.");
                ushort tag = reader.ReadUInt16();
                channels = reader.ReadUInt16();
                rate = checked((int)reader.ReadUInt32());
                _ = reader.ReadUInt32();
                blockAlign = reader.ReadUInt16();
                ushort bits = reader.ReadUInt16();
                float32 = tag == 3 && bits == 32;
            }
            else if (chunk == "data")
            {
                dataOffset = stream.Position;
                dataSize = size;
            }
            stream.Position = next;
        }
        if (!float32 || rate is < 8000 or > 192000 || channels is < 1 or > 8 || blockAlign != channels * 4)
            throw new NotSupportedException("Only finite IEEE float32 WAV with 1-8 channels is supported.");
        if (dataOffset < 0 || dataSize == 0 || dataSize % blockAlign != 0)
            throw new InvalidDataException("WAV data is missing or incomplete.");
        long count = dataSize / 4L;
        if (count > MaximumSamples) throw new InvalidDataException("WAV exceeds the bounded offline analysis size.");
        var samples = new float[checked((int)count)];
        stream.Position = dataOffset;
        byte[] buffer = new byte[64 * 1024];
        int sampleIndex = 0;
        while (sampleIndex < samples.Length)
        {
            int bytes = Math.Min(buffer.Length, (samples.Length - sampleIndex) * 4);
            stream.ReadExactly(buffer.AsSpan(0, bytes));
            for (int i = 0; i < bytes; i += 4)
            {
                float sample = BinaryPrimitives.ReadSingleLittleEndian(buffer.AsSpan(i, 4));
                if (!float.IsFinite(sample)) throw new InvalidDataException("WAV contains a non-finite sample.");
                samples[sampleIndex++] = sample;
            }
        }
        return new FloatWaveData(rate, channels, samples);
    }
}
