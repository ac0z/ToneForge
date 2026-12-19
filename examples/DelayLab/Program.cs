using System.Globalization;
using System.Text;
using ToneForge.Dsp;

// Measure the public DSP API entirely in memory, including non-aligned block sizes.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const int rate = 48_000;
const int delayMs = 180;
const int period = rate * delayMs / 1000;
const int windows = 6;
const float mix = 0.5f;
const float feedback = 0.68f;

if (args.Length > 1)
{
    Console.Error.WriteLine("Usage: DelayLab [new-plot.svg]");
    return 2;
}

float[] input = new float[period * windows];
for (int i = 0; i < period * 3 / 4; i++)
{
    double t = (double)i / rate;
    double phase = 2 * Math.PI * 110 * t;
    double envelope = (1 - Math.Exp(-1200 * t)) * Math.Exp(-45 * t);
    input[i] = (float)(0.52 * envelope * (Math.Sin(phase)
        + 0.36 * Math.Sin(phase * 2) + 0.19 * Math.Sin(phase * 3)));
}

float[] Render(int blockSize)
{
    var chain = new DspChain(rate, 1, blockSize);
    var delay = new DelayEffect { Wet = mix };
    delay.SetParameter("time_ms", delayMs);
    delay.SetParameter("feedback", feedback);
    chain.Add(delay);
    var signal = (float[])input.Clone();
    for (int i = 0; i < signal.Length; i += blockSize)
    {
        int length = Math.Min(blockSize, signal.Length - i);
        chain.Process(signal.AsSpan(i, length), length);
    }
    return signal;
}

var output = Render(257);
if (!output.AsSpan().SequenceEqual(Render(480)))
    throw new InvalidDataException("Delay changed when the processing block size changed.");

var peaks = new double[windows];
for (int w = 0; w < windows; w++)
{
    // Compare every sample, including silence between echoes, with an independent reference.
    double gain = w == 0 ? 1 - mix : mix * Math.Pow(feedback, w - 1);
    for (int i = 0; i < period; i++)
    {
        float sample = output[period * w + i];
        if (!float.IsFinite(sample) || Math.Abs(sample - input[i] * gain) > 1e-6)
            throw new InvalidDataException($"Unexpected sample in window {w} at frame {i}.");
        peaks[w] = Math.Max(peaks[w], Math.Abs(sample));
    }
    if (peaks[w] <= 0) throw new InvalidDataException($"Empty window {w}.");
    Console.WriteLine($"{w * delayMs,4} ms    {20 * Math.Log10(peaks[w]):F2} dBFS peak");
}
Console.WriteLine("Delay verified across 257- and 480-frame blocks.");
if (args.Length == 1)
{
    using var file = new FileStream(args[0], FileMode.CreateNew, FileAccess.Write);
    using var writer = new StreamWriter(file, new UTF8Encoding(false));
    writer.Write(Plot(output, peaks));
}
return 0;

// Draw a min/max envelope in each horizontal bin so narrow peaks remain visible.
static string Plot(float[] signal, double[] peaks)
{
    const int width = 174;
    const int center = 164;
    double scale = 68 / peaks.Max();
    var svg = new StringBuilder($"""
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 1140 300" width="1140" height="300" font-family="Segoe UI,Arial,sans-serif">
          <title>Measured time-domain response of ToneForge DelayEffect to a synthetic pluck</title>
          <rect width="1140" height="300" rx="16" fill="#101922"/>
          <text x="48" y="44" font-size="24" font-weight="600" fill="#f5f7fb">One pluck, five echoes</text>
          <text x="1092" y="42" text-anchor="end" font-size="16" fill="#bdcbd4">{rate / 1000} kHz &#183; {delayMs} ms delay &#183; {feedback:P0} feedback &#183; {mix:P0} wet</text>
          <path d="M48 {center}h1044" stroke="#435160"/>
        """);
    for (int w = 0; w < windows; w++)
    {
        int x = 48 + w * width;
        string color = w == 0 ? "#f5ba76" : "#5ae1be";
        svg.AppendLine($"""
              <path d="M{x} 95v140" stroke="#334555" stroke-dasharray="3 4"/>
              <text x="{x}" y="80" font-size="15" fill="{color}">{20 * Math.Log10(peaks[w]):F1} dBFS</text>
              <text x="{x}" y="268" font-size="16" fill="#bdcbd4">{w * delayMs} ms</text>
            """);
        svg.Append($"  <path stroke=\"{color}\" stroke-width=\"1.25\" d=\"");
        for (int col = 0; col < width; col++)
        {
            int start = w * period + col * period / width;
            int end = w * period + (col + 1) * period / width;
            float low = 0, high = 0;
            foreach (float value in signal.AsSpan(start, end - start))
            {
                low = Math.Min(low, value);
                high = Math.Max(high, value);
            }
            if (low != high)
                svg.Append($"M{x + col} {center - high * scale:F1}V{center - low * scale:F1}");
        }
        svg.AppendLine("\"/>");
    }
    return svg.AppendLine("</svg>").ToString();
}
