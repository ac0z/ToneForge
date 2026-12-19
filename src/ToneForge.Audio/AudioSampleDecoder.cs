using System.Buffers.Binary;

namespace ToneForge.Audio;

internal static class AudioSampleDecoder
{
    internal static float[] Decode(ReadOnlySpan<byte> source, WaveFormatDescriptor format, uint frames, bool silent)
    {
        int sampleCount = checked((int)(frames * format.Channels));
        var samples = new float[sampleCount];
        DecodeInto(source, format, frames, silent, samples);
        return samples;
    }

    internal static void DecodeInto(ReadOnlySpan<byte> source, WaveFormatDescriptor format, uint frames,
        bool silent, Span<float> destination)
    {
        int sampleCount = checked((int)(frames * format.Channels));
        if (destination.Length < sampleCount)
            throw new ArgumentException("Destination is too small for the capture packet.", nameof(destination));
        destination = destination[..sampleCount];
        // Silent WASAPI packets contain no valid sample bytes. Clear the reused buffer so samples
        // from a preceding non-silent packet cannot leak into the WAV, meter, DSP, or progress UI.
        if (silent)
        {
            destination.Clear();
            return;
        }
        int bytesPerSample = format.BitsPerSample / 8;
        if (format.BitsPerSample % 8 != 0 || bytesPerSample * format.Channels != format.BlockAlign ||
            source.Length < checked((int)(frames * format.BlockAlign)))
            throw new InvalidDataException("Invalid WASAPI frame layout.");

        if (format.IsFloat32)
        {
            for (int i = 0; i < sampleCount; i++)
            {
                float value = BinaryPrimitives.ReadSingleLittleEndian(source.Slice(i * 4, 4));
                if (!float.IsFinite(value)) throw new InvalidDataException("Capture packet contains a non-finite float sample.");
                destination[i] = value;
            }
            return;
        }
        if (!format.IsPcm) throw new NotSupportedException($"Unsupported capture format: {format.Description}");
        switch (format.BitsPerSample)
        {
            case 16:
                for (int i = 0; i < sampleCount; i++)
                    destination[i] = BinaryPrimitives.ReadInt16LittleEndian(source.Slice(i * 2, 2)) / 32768f;
                break;
            case 24:
                for (int i = 0; i < sampleCount; i++)
                {
                    int offset = i * 3;
                    int value = source[offset] | source[offset + 1] << 8 | source[offset + 2] << 16;
                    if ((value & 0x800000) != 0) value |= unchecked((int)0xFF000000);
                    destination[i] = value / 8388608f;
                }
                break;
            case 32:
                for (int i = 0; i < sampleCount; i++)
                    destination[i] = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(i * 4, 4)) / 2147483648f;
                break;
            default:
                throw new NotSupportedException($"Unsupported PCM sample width: {format.BitsPerSample}");
        }
    }

    internal static (float Rms, float Peak) Measure(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return (0, 0);
        double sumSquares = 0;
        float peak = 0;
        foreach (float sample in samples)
        {
            if (!float.IsFinite(sample)) continue;
            sumSquares += (double)sample * sample;
            peak = Math.Max(peak, Math.Abs(sample));
        }
        return ((float)Math.Sqrt(sumSquares / samples.Length), peak);
    }
}
