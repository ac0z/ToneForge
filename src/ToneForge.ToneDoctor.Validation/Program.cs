using ToneForge.ToneDoctor;

int count = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new Exception("FAIL: " + description);
    Console.WriteLine("PASS: " + description);
    count++;
}

const int rate = 48000;
const int frames = rate;
float[] Sine(double frequency, double amplitude = 0.5)
{
    var samples = new float[frames];
    for (int i = 0; i < samples.Length; i++)
        samples[i] = (float)(amplitude * Math.Sin(2 * Math.PI * frequency * i / rate));
    return samples;
}

double ExpectedDb(double amplitude) => 20 * Math.Log10(amplitude);
bool Near(double actual, double expected, double tolerance = 0.2) =>
    Math.Abs(actual - expected) <= tolerance;

var sine = ToneDoctorAnalyzer.Analyze(Sine(1000), rate, 1);
Check(sine.FrameCount == frames && sine.ChannelCount == 1 && sine.SampleRate == rate,
    "mono frame metadata");
Check(Near(sine.Peak, 0.5, 0.001) && Near(sine.Rms, 0.5 / Math.Sqrt(2), 0.001),
    "sine peak and RMS amplitude");
Check(Near(sine.PeakDbfs, ExpectedDb(0.5), 0.02) &&
    Near(sine.RmsDbfs, ExpectedDb(0.5 / Math.Sqrt(2)), 0.02),
    "sine levels in dBFS");
Check(sine.CrestFactorDb is double crest && Near(crest, 3.0103, 0.05),
    "sine crest factor");
Check(sine.SpectralCentroidHz is double centroid && Near(centroid, 1000, 35) &&
    sine.SpectralRolloffHz is double rolloff && Near(rolloff, 1000, 40),
    "sine FFT centroid and 85 percent rolloff");
Check(sine.Spectrum.Count == 2049 &&
    sine.Spectrum.OrderByDescending(bin => bin.LevelDbfs).First().FrequencyHz is > 975 and < 1025,
    "FFT bin frequency and peak");
Check(sine.EstimatedNoiseFloorDbfs is double floor && double.IsFinite(floor) &&
    sine.ObservedDynamicRangeDb is double range && range >= 0 && range < 2,
    "spectral floor and observed short-time range are finite");
Check(!sine.ClippingDetected && sine.Suggestions.All(s => s.Code != "possible_clipping"),
    "ordinary sine does not trigger clipping");

var unitSine = ToneDoctorAnalyzer.Analyze(Sine(1000, 1.0), rate, 1);
Check(!unitSine.ClippingDetected,
    "single-sample full-scale sine peak is not a clipping plateau");

var clipped = Sine(1000, 2.0);
for (int i = 0; i < clipped.Length; i++)
    clipped[i] = Math.Clamp(clipped[i], -1, 1);
var clippedResult = ToneDoctorAnalyzer.Analyze(clipped, rate, 1);
Check(clippedResult.ClippingDetected &&
    clippedResult.Suggestions.Any(s => s.Code == "possible_clipping"),
    "flat-topped sine clipping and tentative advice");

var silence = ToneDoctorAnalyzer.Analyze(new float[4096], rate, 1);
Check(silence.Rms == 0 && silence.Peak == 0 &&
    double.IsNegativeInfinity(silence.RmsDbfs) &&
    silence.CrestFactorDb is null && silence.SpectralCentroidHz is null &&
    silence.EstimatedNoiseFloorDbfs is null && !silence.ClippingDetected,
    "silence reports no invented spectrum statistics or clipping");
Check(silence.Suggestions.Count == 1 && silence.Suggestions[0].Code == "low_signal",
    "silence gives only a low-signal observation");

var shortBuffer = ToneDoctorAnalyzer.Analyze([0.25f, -0.25f], rate, 1);
Check(shortBuffer.Spectrum.Count == 0 && shortBuffer.SpectralCentroidHz is null &&
    Near(shortBuffer.Rms, 0.25), "short valid PCM keeps time-domain measures");

var stereo = new float[frames * 2];
var left = Sine(440);
for (int i = 0; i < frames; i++) stereo[2 * i] = left[i];
var stereoResult = ToneDoctorAnalyzer.Analyze(stereo, rate, 2);
Check(stereoResult.ChannelLevels.Count == 2 &&
    Near(stereoResult.ChannelLevels[0].Rms, 0.5 / Math.Sqrt(2), 0.001) &&
    stereoResult.ChannelLevels[1].Rms == 0 &&
    Near(stereoResult.Rms, 0.25, 0.001),
    "interleaved stereo tracks independent channels without cancellation");
Check(stereoResult.SpectralCentroidHz is double stereoCentroid &&
    Near(stereoCentroid, 440, 30), "stereo spectrum uses active channel");

var lowTone = ToneDoctorAnalyzer.Analyze(Sine(80), rate, 1);
var highTone = ToneDoctorAnalyzer.Analyze(Sine(8000), rate, 1);
Check(lowTone.Suggestions.Any(s => s.Code == "low_frequency_energy") &&
    highTone.Suggestions.Any(s => s.Code == "high_frequency_energy"),
    "low and high band dominance suggestions are conditional");

var quiet = ToneDoctorAnalyzer.Analyze(Sine(1000, 0.001), rate, 1);
Check(quiet.Suggestions.Any(s => s.Code == "low_signal") &&
    !quiet.ClippingDetected, "low signal estimate remains separate from clipping");

var multi = new float[frames];
for (int i = 0; i < frames; i++)
    multi[i] = (float)(0.3 * Math.Sin(2 * Math.PI * 400 * i / rate) +
        0.2 * Math.Sin(2 * Math.PI * 3000 * i / rate));
var multiResult = ToneDoctorAnalyzer.Analyze(multi, rate, 1);
Check(multiResult.Spectrum.Any(bin => Math.Abs(bin.FrequencyHz - 400) < 15 &&
    bin.LevelDbfs > -20) && multiResult.Spectrum.Any(bin =>
    Math.Abs(bin.FrequencyHz - 3000) < 15 && bin.LevelDbfs > -20),
    "multi-tone spectrum resolves both components");

var transient = new float[frames];
for (int i = frames / 4; i < frames / 2; i++)
    transient[i] = (float)(0.6 * Math.Sin(2 * Math.PI * 1000 * i / rate));
var transientResult = ToneDoctorAnalyzer.Analyze(transient, rate, 1);
Check(transientResult.ObservedDynamicRangeDb is double dynamicSpan && dynamicSpan > 40,
    "transient has an observed RMS envelope span (not hardware dynamic range)");

var rng = new Random(786);
var white = new float[frames];
for (int i = 0; i < frames; i++) white[i] = (float)(0.2 * (2 * rng.NextDouble() - 1));
var whiteResult = ToneDoctorAnalyzer.Analyze(white, rate, 1);
double whiteCentroid = whiteResult.SpectralCentroidHz ?? 0;
Check(whiteCentroid > 0 &&
    whiteCentroid > 8500 && whiteCentroid < 16000 &&
    whiteResult.Suggestions.Any(s => s.Code == "possible_broadband_noise"),
    "deterministic white noise has broad spectrum and tentative noise observation");

// Voss-McCartney style octave-row generator: reproducible 1/f-like noise for
// relative spectral testing, not a calibrated reference recording.
var pink = new float[frames];
var rows = new double[16];
for (int row = 0; row < rows.Length; row++) rows[row] = 2 * rng.NextDouble() - 1;
for (int i = 0; i < frames; i++)
{
    int row = i == 0 ? 0 : Math.Min(15, System.Numerics.BitOperations.TrailingZeroCount((uint)i));
    rows[row] = 2 * rng.NextDouble() - 1;
    pink[i] = (float)(0.35 * rows.Sum() / rows.Length);
}
var pinkResult = ToneDoctorAnalyzer.Analyze(pink, rate, 1);
Check(pinkResult.SpectralCentroidHz is double pinkCentroid &&
    pinkCentroid > 0 && pinkCentroid < whiteCentroid,
    "pink-like noise has lower centroid than white noise");

void Reject(Action action, string description)
{
    try { action(); }
    catch (ArgumentException) { Check(true, description); return; }
    throw new Exception("FAIL: " + description);
}
Reject(() => ToneDoctorAnalyzer.Analyze([], rate, 1), "empty buffer rejected");
Reject(() => ToneDoctorAnalyzer.Analyze([0, 1, 2], rate, 2),
    "incomplete interleaved frame rejected");
Reject(() => ToneDoctorAnalyzer.Analyze([float.NaN], rate, 1),
    "NaN sample rejected");
Reject(() => ToneDoctorAnalyzer.Analyze([float.PositiveInfinity], rate, 1),
    "infinite sample rejected");
Reject(() => ToneDoctorAnalyzer.Analyze([0], 0, 1),
    "invalid sample rate rejected");
Reject(() => ToneDoctorAnalyzer.Analyze([0], rate, 0),
    "invalid channel count rejected");

Console.WriteLine($"Tone Doctor validation passed: {count} checks.");
