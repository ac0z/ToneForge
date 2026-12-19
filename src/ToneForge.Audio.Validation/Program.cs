using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using ToneForge.Audio;
using ToneForge.Dsp;
using ToneForge.ToneDoctor;

if (args.Length == 0 || args[0] == "test")
{
    await RunTests();
    return;
}

if (args[0] == "list")
{
    bool probe = args.Contains("--probe-formats", StringComparer.OrdinalIgnoreCase);
    var report = new
    {
        SchemaVersion = 1,
        CapturedAtUtc = DateTimeOffset.UtcNow,
        Method = "IMMDeviceEnumerator / IAudioClient read-only queries; no Initialize or Start",
        FormatCandidateScope = "44.1/48/96 kHz, mono/stereo, PCM16/24 and float32; WAVEFORMATEX/EXTENSIBLE; not exhaustive",
        Endpoints = WasapiEndpointCatalog.Enumerate(probe)
    };
    string json = JsonSerializer.Serialize(report, JsonOptions());
    string? outPath = Option("--out");
    if (outPath is not null) File.WriteAllText(outPath, json);
    Console.WriteLine(json);
    return;
}

if (args[0] == "meter-benchmark")
{
    string? output = Option("--out");
    object benchmark = RunMeterBenchmark();
    if (output is not null) WriteNewJson(Path.GetFullPath(output), benchmark);
    Console.WriteLine(JsonSerializer.Serialize(benchmark, JsonOptions()));
    return;
}

if (args[0] == "simulate-6d")
{
    string? output = Option("--out");
    if (output is null) throw new ArgumentException("--out is required for simulate-6d");
    string fullOutput = Path.GetFullPath(output);
    if (File.Exists(fullOutput)) throw new IOException("Simulation report already exists; refusing overwrite.");
    bool wallClock = args.Contains("--wall-clock", StringComparer.OrdinalIgnoreCase);
    int seconds = int.Parse(Option("--duration-seconds") ?? "300",
        System.Globalization.CultureInfo.InvariantCulture);
    string effects = Option("--effects") ?? "six";
    object report = VirtualRealtimeAudioEngineValidation.BenchmarkFiveMinutes(wallClock, seconds, effects,
        progress: completedSeconds => Console.WriteLine($"Virtual sink: {completedSeconds}/{seconds} s"));
    WriteNewJson(fullOutput, report);
    Console.WriteLine(JsonSerializer.Serialize(report, JsonOptions()));
    return;
}

if (args[0] == "replay-6d")
{
    string input = Option("--in") ?? throw new ArgumentException("--in is required for replay-6d");
    string output = Option("--out") ?? throw new ArgumentException("--out is required for replay-6d");
    string fullInput = Path.GetFullPath(input), fullOutput = Path.GetFullPath(output);
    if (string.Equals(fullInput, fullOutput, StringComparison.OrdinalIgnoreCase))
        throw new ArgumentException("Replay report cannot overwrite its input WAV.");
    if (File.Exists(fullOutput)) throw new IOException("Replay report already exists; refusing overwrite.");
    object report = VirtualRealtimeAudioEngineValidation.ReplayWav(fullInput);
    WriteNewJson(fullOutput, report);
    Console.WriteLine(JsonSerializer.Serialize(report, JsonOptions()));
    return;
}

if (args[0] == "capture")
{
    string id = Option("--id") ?? throw new ArgumentException("--id is required");
    string confirmation = Option("--confirm-id") ?? throw new ArgumentException("--confirm-id is required");
    string path = Option("--out") ?? throw new ArgumentException("--out is required");
    double seconds = double.Parse(Option("--seconds") ?? throw new ArgumentException("--seconds is required"),
        System.Globalization.CultureInfo.InvariantCulture);
    if (id != confirmation) throw new ArgumentException("--confirm-id must exactly match --id");
    string sidecar = Path.GetFullPath(path) + ".json";
    if (File.Exists(sidecar)) throw new IOException("Capture sidecar already exists; it will not be overwritten.");
    AudioEndpointInfo selected = WasapiEndpointCatalog.GetCaptureEndpoints()
        .Single(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
    Console.WriteLine($"Selected capture endpoint: {selected.Name}\nID: {selected.Id}\n" +
        $"Windows mix: {selected.SampleRate} Hz / {selected.Channels} channels / {selected.FormatDescription}\n" +
        $"Output: {Path.GetFullPath(path)}\nDuration limit: {seconds:F2} s");
    Console.Out.Flush();
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; stop.Cancel(); };
    AudioCaptureResult result;
    try
    {
        result = await new WasapiCaptureService(BuildCaptureOptions()).CaptureAsync(id, path,
            TimeSpan.FromSeconds(seconds), null, stop.Token);
    }
    catch (AudioCaptureException ex)
    {
        WriteNewJson(sidecar, new
        {
            SchemaVersion = 2,
            Status = "Failed; partial WAV may exist",
            EndpointId = id,
            PartialWavPath = ex.PartialWavPath,
            Error = ex.InnerException?.Message ?? ex.Message,
            ErrorHResult = ex.InnerException is null ? null : $"0x{ex.InnerException.HResult:X8}",
            ex.Diagnostics
        });
        throw;
    }
    WriteNewJson(sidecar, new
    {
        SchemaVersion = 2,
        Method = "WASAPI shared capture, selected MMDevice capture endpoint, no loopback/render",
        Result = result,
        Caveats = new[]
        {
            "Driver stream latency is reported by IAudioClient and is not a measured round-trip latency.",
            "Peak/RMS reveal signal energy, not independently verified guitar routing or wet/dry identity.",
            "This is a polling capture worker, not an audio callback. Next packet size is not total buffer occupancy.",
            "Process CPU and GC include other threads; WASAPI does not provide verified dropped-frame/overrun counts.",
            "No render endpoint was opened and no audio was played."
        }
    });
    Console.WriteLine(File.ReadAllText(sidecar));
    return;
}

if (args[0] == "capture-pair")
{
    string primaryId = Option("--primary-id") ?? throw new ArgumentException("--primary-id is required");
    string confirmPrimary = Option("--confirm-primary-id") ?? throw new ArgumentException("--confirm-primary-id is required");
    string secondaryId = Option("--secondary-id") ?? throw new ArgumentException("--secondary-id is required");
    string confirmSecondary = Option("--confirm-secondary-id") ?? throw new ArgumentException("--confirm-secondary-id is required");
    string primaryPath = Path.GetFullPath(Option("--primary-out") ?? throw new ArgumentException("--primary-out is required"));
    string secondaryPath = Path.GetFullPath(Option("--secondary-out") ?? throw new ArgumentException("--secondary-out is required"));
    string reportPath = Path.GetFullPath(Option("--report") ?? throw new ArgumentException("--report is required"));
    double seconds = double.Parse(Option("--seconds") ?? throw new ArgumentException("--seconds is required"),
        System.Globalization.CultureInfo.InvariantCulture);
    if (seconds <= 0 || seconds > 5 || !double.IsFinite(seconds))
        throw new ArgumentOutOfRangeException(nameof(seconds), "Paired capture is limited to five seconds.");
    if (primaryId != confirmPrimary || secondaryId != confirmSecondary || primaryId == secondaryId)
        throw new ArgumentException("Each selected capture ID needs an exact, distinct confirmation.");
    if (Path.GetExtension(primaryPath).ToLowerInvariant() != ".wav" ||
        Path.GetExtension(secondaryPath).ToLowerInvariant() != ".wav" ||
        Path.GetExtension(reportPath).ToLowerInvariant() != ".json")
        throw new ArgumentException("Paired outputs need two WAV paths and one JSON report path.");
    if (new[] { primaryPath, secondaryPath, reportPath }.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 3)
        throw new ArgumentException("Paired output paths must be distinct.");
    if (File.Exists(primaryPath) || File.Exists(secondaryPath) || File.Exists(reportPath))
        throw new IOException("Paired capture never overwrites an existing WAV or report.");
    if (new[] { primaryPath, secondaryPath, reportPath }
        .Any(p => !Directory.Exists(Path.GetDirectoryName(p))))
        throw new DirectoryNotFoundException("Each paired output directory must already exist.");
    var endpoints = WasapiEndpointCatalog.GetCaptureEndpoints();
    AudioEndpointInfo primary = endpoints.Single(x => string.Equals(x.Id, primaryId, StringComparison.OrdinalIgnoreCase));
    AudioEndpointInfo secondary = endpoints.Single(x => string.Equals(x.Id, secondaryId, StringComparison.OrdinalIgnoreCase));
    if (!primary.Name.Contains("PRIMARY", StringComparison.OrdinalIgnoreCase) ||
        !secondary.Name.Contains("SECONDARY", StringComparison.OrdinalIgnoreCase) ||
        !primary.Name.Contains("KATANA", StringComparison.OrdinalIgnoreCase) ||
        !secondary.Name.Contains("KATANA", StringComparison.OrdinalIgnoreCase) ||
        primary.Error is not null || secondary.Error is not null)
        throw new ArgumentException("Both endpoints must be active KATANA capture endpoints with explicit PRIMARY/SECONDARY names.");
    Console.WriteLine($"PRIMARY capture: {primary.Name}\nID: {primary.Id}\nWAV: {primaryPath}\n" +
        $"SECONDARY capture: {secondary.Name}\nID: {secondary.Id}\nWAV: {secondaryPath}\n" +
        $"Report: {reportPath}\nDuration limit: {seconds:F2} s\nNo render, loopback or MIDI.");
    Console.Out.Flush();
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; stop.Cancel(); };
    var service = new WasapiCaptureService(BuildCaptureOptions());
    Task<AudioCaptureResult> primaryTask = service.CaptureAsync(primaryId, primaryPath, TimeSpan.FromSeconds(seconds), null, stop.Token);
    Task<AudioCaptureResult> secondaryTask = service.CaptureAsync(secondaryId, secondaryPath, TimeSpan.FromSeconds(seconds), null, stop.Token);
    // Both shared capture streams run on separate MTA workers. Start is near-concurrent, not synchronized.
    Task<AudioCaptureResult> first = await Task.WhenAny(primaryTask, secondaryTask);
    if (first.IsFaulted) stop.Cancel();
    try
    {
        await Task.WhenAll(primaryTask, secondaryTask);
    }
    catch (Exception ex)
    {
        stop.Cancel();
        WriteNewJson(reportPath, new
        {
            SchemaVersion = 1,
            Status = "Failed or interrupted; inspect partial WAV files",
            PrimaryWavPath = primaryPath,
            SecondaryWavPath = secondaryPath,
            PrimaryComplete = primaryTask.IsCompletedSuccessfully,
            SecondaryComplete = secondaryTask.IsCompletedSuccessfully,
            Error = ex.Message,
            PrimaryDiagnostics = (primaryTask.Exception?.GetBaseException() as AudioCaptureException)?.Diagnostics,
            SecondaryDiagnostics = (secondaryTask.Exception?.GetBaseException() as AudioCaptureException)?.Diagnostics
        });
        throw;
    }
    AudioCaptureResult p = await primaryTask, s = await secondaryTask;
    double overlap = Math.Max(0, (Min(p.EndedAtUtc, s.EndedAtUtc) -
        Max(p.StartedAtUtc, s.StartedAtUtc)).TotalMilliseconds);
    WriteNewJson(reportPath, new
    {
        SchemaVersion = 1,
        Status = p.StoppedByTimeLimit && s.StoppedByTimeLimit ? "Completed" : "Stopped early; inspect both results",
        Method = "Two separate WASAPI shared capture workers on selected KATANA endpoints; near-concurrent starts, no render/MIDI",
        Primary = p,
        Secondary = s,
        WorkerSessionOverlapMilliseconds = overlap,
        Caveat = "Worker session times include setup/teardown, so overlap is not audio sample overlap. Different endpoint streams are not sample-synchronized. QPC first-packet positions may aid alignment when no timestamp error is flagged; this capture alone does not prove wet/dry identity."
    });
    Console.WriteLine(File.ReadAllText(reportPath));
    return;
}

if (args[0] == "analyze")
{
    string input = Option("--in") ?? throw new ArgumentException("--in is required");
    string output = Option("--out") ?? throw new ArgumentException("--out is required");
    Console.WriteLine(AnalyzeWavFile(input, output));
    return;
}

throw new ArgumentException("Usage: test | list [--probe-formats] [--out path.json] | meter-benchmark [--out new.json] | simulate-6d --out new.json [--wall-clock] [--duration-seconds 1..300] [--effects one|six] | replay-6d --in captured.wav --out new.json | capture --id ID --confirm-id ID --seconds N --out path.wav [--meter-mode optimized|legacy --prewarm-meter on|off --meter on|off --progress on|off --progress-every N --buffer-ms 10..200 --memory-dsp off|six --prewarm-dsp on|off] | capture-pair --primary-id ID --confirm-primary-id ID --primary-out a.wav --secondary-id ID --confirm-secondary-id ID --secondary-out b.wav --seconds <=5 --report pair.json [same safe variants] | analyze --in input.wav --out output.json");

string? Option(string name)
{
    for (int i = 1; i < args.Length - 1; i++)
        if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
    return null;
}

CaptureExperimentOptions BuildCaptureOptions()
{
    string meterModeText = Option("--meter-mode") ?? "optimized";
    CaptureMeterMode meterMode = meterModeText switch
    {
        "optimized" => CaptureMeterMode.Optimized,
        "legacy" => CaptureMeterMode.LegacyTwoPass,
        _ => throw new ArgumentException("--meter-mode must be optimized or legacy.")
    };
    bool prewarm = OnOff("--prewarm-meter", meterMode == CaptureMeterMode.Optimized);
    bool meter = OnOff("--meter", true);
    bool progress = OnOff("--progress", true);
    string dsp = Option("--memory-dsp") ?? "off";
    if (dsp is not ("off" or "six"))
        throw new ArgumentException("--memory-dsp must be off or six.");
    return new CaptureExperimentOptions
    {
        MeterMode = meterMode,
        PrewarmMeter = prewarm,
        EnableMetering = meter,
        EnableProgressReporting = progress,
        ProgressEveryNthPacket = int.Parse(Option("--progress-every") ?? "1",
            System.Globalization.CultureInfo.InvariantCulture),
        RequestedEndpointBufferMilliseconds = double.Parse(Option("--buffer-ms") ?? "100",
            System.Globalization.CultureInfo.InvariantCulture),
        MemoryOnlyDspName = dsp == "six" ? "ToneForge six-effect software chain; scratch only" : null,
        MemoryOnlyDspFactory = dsp == "six" ?
            (sampleRate, channels, maxBlockFrames) => new SixEffectMemoryProcessor(sampleRate, channels, maxBlockFrames) : null,
        PrewarmMemoryOnlyDsp = OnOff("--prewarm-dsp", false)
    };
}

bool OnOff(string name, bool defaultValue) => (Option(name) ?? (defaultValue ? "on" : "off")) switch
{
    "on" => true,
    "off" => false,
    _ => throw new ArgumentException($"{name} must be on or off.")
};

static JsonSerializerOptions JsonOptions() => new() { WriteIndented = true };

// ToneDoctor represents digital silence as -Infinity dBFS. JSON has no infinity number, so
// analysis reports encode it as the JSON string "-Infinity" rather than changing the metric.
static JsonSerializerOptions AnalysisJsonOptions() => new()
{
    WriteIndented = true,
    NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
};

static void WriteNewJson(string path, object value)
{
    using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    JsonSerializer.Serialize(stream, value, JsonOptions());
}

static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a <= b ? a : b;
static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a >= b ? a : b;

static object RunMeterBenchmark()
{
    const int blocks = 20_000;
    float[] samples = new float[441 * 2];
    for (int i = 0; i < samples.Length; i++)
        samples[i] = 0.3f * MathF.Sin((float)(2 * Math.PI * 440 * i / 44100));
    double[] squares = new double[2];
    float[] peaks = new float[2];
    long[] clipped = new long[2];
    CaptureMeter.WarmUp(2);
    for (int i = 0; i < 128; i++)
        _ = CaptureMeter.Accumulate(samples, 2, squares, peaks, clipped);
    Array.Clear(squares); Array.Clear(peaks); Array.Clear(clipped);
    var stopwatch = Stopwatch.StartNew();
    long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
    (float rms, float peak) last = default;
    for (int i = 0; i < blocks; i++)
        last = CaptureMeter.Accumulate(samples, 2, squares, peaks, clipped);
    stopwatch.Stop();
    long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
    return new
    {
        SchemaVersion = 1,
        Method = "Hardware-free 20,000 warmed 441-frame stereo metering blocks; one process, no audio endpoint",
        Runtime = Environment.Version.ToString(),
        Blocks = blocks,
        FramesPerBlock = 441,
        Channels = 2,
        ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds,
        AverageMicrosecondsPerBlock = stopwatch.Elapsed.TotalMilliseconds * 1000 / blocks,
        ThreadAllocatedBytes = allocated,
        LastBlockRms = last.rms,
        LastBlockPeak = last.peak,
        Caveat = "This measures only the extracted metering kernel after warm-up; no WASAPI, file I/O, scheduling stress or physical stream is measured."
    };
}

static string AnalyzeWavFile(string input, string output)
{
    string source = Path.GetFullPath(input);
    string destination = Path.GetFullPath(output);
    if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
        throw new ArgumentException("Analysis output must differ from the source WAV path.", nameof(output));
    if (File.Exists(destination)) throw new IOException("Analysis output already exists; it will not be overwritten.");
    FloatWaveData wav = FloatWaveReader.Read(source);
    ToneDoctorResult analysis = ToneDoctorAnalyzer.Analyze(wav.InterleavedSamples, wav.SampleRate, wav.Channels);
    string hash;
    using (var inputStream = File.OpenRead(source))
        hash = Convert.ToHexString(SHA256.HashData(inputStream));
    string json = JsonSerializer.Serialize(new
    {
        SchemaVersion = 1,
        AnalyzedAtUtc = DateTimeOffset.UtcNow,
        InputWavPath = source,
        InputSha256 = hash,
        Method = "Offline finite IEEE float32 WAV decode; ToneDoctorAnalyzer pure FFT/signal metrics; no audio endpoint opened",
        Caveat = "These metrics are measurements of the file; guitar source, wet/dry route and acoustic noise are not independently verified.",
        DbfsEncoding = "Zero amplitude is -Infinity dBFS. Non-finite dBFS values are JSON strings such as \"-Infinity\", not JSON numbers.",
        Analysis = analysis
    }, AnalysisJsonOptions());
    using var outputStream = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    using var writer = new StreamWriter(outputStream);
    writer.Write(json);
    return json;
}

static async Task RunTests()
{
    int checks = 0;
    void Check(bool condition, string label)
    {
        if (!condition) throw new Exception("FAILED: " + label);
        checks++;
        Console.WriteLine("PASS " + label);
    }
    string temp = Path.Combine(Path.GetTempPath(), "toneforge-audio-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(temp);
    try
    {
        VirtualRealtimeAudioEngineValidation.Run(Check);
        string writerPath = Path.Combine(temp, "writer.wav");
        using (var writer = new FloatWaveWriter(writerPath, 44100, 2))
        {
            writer.Write([0f, 0.25f, -0.5f, 1f]);
            Check(writer.FramesWritten == 2, "WAV interleaved frame count");
        }
        byte[] wav = File.ReadAllBytes(writerPath);
        Check(wav.Length == 72 && System.Text.Encoding.ASCII.GetString(wav, 0, 4) == "RIFF" &&
            BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(4, 4)) == wav.Length - 8 &&
            System.Text.Encoding.ASCII.GetString(wav, 8, 4) == "WAVE", "RIFF size and WAVE header");
        Check(BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(20, 2)) == 3 &&
            BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(22, 2)) == 2 &&
            BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(24, 4)) == 44100 &&
            BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(44, 4)) == 2 &&
            BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(52, 4)) == 16,
            "IEEE float WAV format, fact frames and data size");
        Check(Math.Abs(BinaryPrimitives.ReadSingleLittleEndian(wav.AsSpan(64, 4)) - (-0.5f)) < 0.0001f,
            "WAV sample layout");
        FloatWaveData decoded = FloatWaveReader.Read(writerPath);
        Check(decoded.SampleRate == 44100 && decoded.Channels == 2 && decoded.Frames == 2 &&
            decoded.InterleavedSamples[2] == -0.5f, "bounded WAV reader round-trip");
        using (JsonDocument replay = JsonSerializer.SerializeToDocument(
            VirtualRealtimeAudioEngineValidation.ReplayWav(writerPath)))
            Check(replay.RootElement.GetProperty("InputFrames").GetInt32() == 2 &&
                replay.RootElement.GetProperty("OutputFramesIncludingPadding").GetInt32() == 441 &&
                replay.RootElement.GetProperty("FinalBlockZeroPaddingFrames").GetInt32() == 439 &&
                replay.RootElement.GetProperty("Engine").GetProperty("RenderedBlocks").GetInt64() == 1 &&
                replay.RootElement.GetProperty("Engine").GetProperty("OutputUnderruns").GetInt64() == 0,
                "offline WAV replay pads only the final block and uses virtual output");
        string truncatedPath = Path.Combine(temp, "truncated.wav");
        File.WriteAllBytes(truncatedPath, wav[..^1]);
        try { FloatWaveReader.Read(truncatedPath); throw new Exception("Truncated WAV accepted"); }
        catch (InvalidDataException) { Check(true, "truncated RIFF rejected"); }
        string outsideRiffPath = Path.Combine(temp, "outside-riff.wav");
        byte[] outsideRiff = (byte[])wav.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(outsideRiff.AsSpan(4, 4), 40u);
        File.WriteAllBytes(outsideRiffPath, outsideRiff);
        try { FloatWaveReader.Read(outsideRiffPath); throw new Exception("Data outside declared RIFF accepted"); }
        catch (InvalidDataException) { Check(true, "data chunk outside declared RIFF rejected"); }
        byte[] sourceBefore = File.ReadAllBytes(writerPath);
        try { AnalyzeWavFile(writerPath, writerPath); throw new Exception("Same-file analysis output accepted"); }
        catch (ArgumentException) { Check(File.ReadAllBytes(writerPath).SequenceEqual(sourceBefore), "same-path analysis cannot overwrite WAV"); }
        string preexistingAnalysis = Path.Combine(temp, "analysis.json");
        File.WriteAllText(preexistingAnalysis, "KEEP");
        try { AnalyzeWavFile(writerPath, preexistingAnalysis); throw new Exception("Existing analysis overwritten"); }
        catch (IOException) { Check(File.ReadAllText(preexistingAnalysis) == "KEEP", "existing analysis output preserved"); }
        string silentWavPath = Path.Combine(temp, "digital-silence.wav");
        using (var silentWriter = new FloatWaveWriter(silentWavPath, 44100, 2))
            silentWriter.Write(new float[512 * 2]);
        string silentAnalysisPath = Path.Combine(temp, "digital-silence-analysis.json");
        string silentAnalysisJson = AnalyzeWavFile(silentWavPath, silentAnalysisPath);
        using (JsonDocument silentReport = JsonDocument.Parse(silentAnalysisJson))
        {
            JsonElement analysis = silentReport.RootElement.GetProperty("Analysis");
            Check(analysis.GetProperty("Rms").GetDouble() == 0 &&
                analysis.GetProperty("Peak").GetDouble() == 0 &&
                analysis.GetProperty("RmsDbfs").GetString() == "-Infinity" &&
                analysis.GetProperty("PeakDbfs").GetString() == "-Infinity" &&
                analysis.GetProperty("ChannelLevels")[0].GetProperty("RmsDbfs").GetString() == "-Infinity" &&
                analysis.GetProperty("Spectrum")[0].GetProperty("LevelDbfs").GetString() == "-Infinity" &&
                silentReport.RootElement.GetProperty("DbfsEncoding").GetString()!.Contains("JSON strings") &&
                File.ReadAllText(silentAnalysisPath) == silentAnalysisJson,
                "digital silence keeps -Infinity dBFS semantics in valid documented JSON strings");
        }
        string occupiedSilentAnalysis = Path.Combine(temp, "occupied-silent-analysis.json");
        File.WriteAllText(occupiedSilentAnalysis, "KEEP");
        try { AnalyzeWavFile(silentWavPath, occupiedSilentAnalysis); throw new Exception("Silent analysis output overwritten"); }
        catch (IOException) { Check(File.ReadAllText(occupiedSilentAnalysis) == "KEEP", "silent analysis still refuses existing output"); }
        using (var finiteWriter = new FloatWaveWriter(Path.Combine(temp, "finite.wav"), 44100, 1))
        {
            try { finiteWriter.Write([float.NaN]); throw new Exception("Non-finite sample accepted"); }
            catch (InvalidDataException) { Check(finiteWriter.FramesWritten == 0, "non-finite WAV sample rejected before data write"); }
        }
        try { using var invalid = new FloatWaveWriter(Path.Combine(temp, "invalid.wav"), 44100, 0); throw new Exception("Invalid channel accepted"); }
        catch (ArgumentOutOfRangeException) { Check(true, "WAV channel bounds"); }
        try { using var invalid = new FloatWaveWriter(Path.Combine(temp, "invalid-rate.wav"), 768000, 2); throw new Exception("Invalid rate accepted"); }
        catch (ArgumentOutOfRangeException) { Check(true, "WAV sample-rate bounds"); }

        var floatFormat = new WaveFormatDescriptor(3, 2, 44100, 8, 32, 32, Guid.Empty);
        var reusedPackets = new CapturePacketBuffers(floatFormat, 4);
        byte[] originalRawStorage = reusedPackets.RawBytes;
        Check(reusedPackets.PreparePacket(2) == 16 && reusedPackets.CapacityFrames == 4,
            "capture packet buffers are bounded by the endpoint frame count");
        float[] firstValues = [0.25f, -0.5f, 0.75f, -1f];
        for (int i = 0; i < firstValues.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(originalRawStorage.AsSpan(i * 4, 4), firstValues[i]);
        Span<float> firstPacket = reusedPackets.DecodePrepared(silent: false);
        Check(firstPacket.SequenceEqual(firstValues) && ReferenceEquals(originalRawStorage, reusedPackets.RawBytes),
            "reused capture buffers decode finite float packet without replacing storage");
        string reusedWavPath = Path.Combine(temp, "reused-buffer.wav");
        string baselineWavPath = Path.Combine(temp, "baseline-buffer.wav");
        using (var reusedWriter = new FloatWaveWriter(reusedWavPath, 44100, 2)) reusedWriter.Write(firstPacket);
        using (var baselineWriter = new FloatWaveWriter(baselineWavPath, 44100, 2)) baselineWriter.Write(firstValues);
        Check(File.ReadAllBytes(reusedWavPath).SequenceEqual(File.ReadAllBytes(baselineWavPath)),
            "reused decoded packet writes byte-identical IEEE float WAV");
        AudioFrameSnapshot retainedSnapshot = CapturePacketBuffers.CreateProgressSnapshot(firstPacket,
            2, 44100, 0.5f, 1f, DateTimeOffset.UtcNow, 7, 50);
        reusedPackets.PreparePacket(1);
        Span<float> silentPacket = reusedPackets.DecodePrepared(silent: true);
        Check(silentPacket.Length == 2 && silentPacket.SequenceEqual(new float[] { 0, 0 }) &&
            retainedSnapshot.InterleavedSamples.SequenceEqual(firstValues) &&
            !ReferenceEquals(retainedSnapshot.InterleavedSamples, firstValues) &&
            retainedSnapshot.PacketIndex == 7,
            "silent short packet clears only active samples and asynchronous progress owns a copy");
        reusedPackets.PreparePacket(4);
        for (int i = 0; i < 8; i++)
            BinaryPrimitives.WriteSingleLittleEndian(originalRawStorage.AsSpan(i * 4, 4), i / 8f);
        Check(reusedPackets.DecodePrepared(silent: false).Length == 8 &&
            retainedSnapshot.InterleavedSamples.SequenceEqual(firstValues) &&
            ReferenceEquals(originalRawStorage, reusedPackets.RawBytes),
            "later packet reuses storage without changing a queued progress snapshot");
        try { reusedPackets.PreparePacket(5); throw new Exception("Oversized packet accepted"); }
        catch (InvalidDataException) { Check(true, "packet larger than endpoint buffer fails before native copy"); }
        try { _ = new CapturePacketBuffers(floatFormat, 44101); throw new Exception("Oversized endpoint buffer accepted"); }
        catch (InvalidDataException) { Check(true, "endpoint buffer larger than one second is rejected"); }

        byte[] pcm16 = [0, 128, 255, 127];
        byte[] pcm24 = [0, 0, 128, 255, 255, 127];
        byte[] pcm32 = [0, 0, 0, 128, 255, 255, 255, 127];
        foreach ((ushort bits, byte[] raw, float negative, float positive) in new[]
        {
            ((ushort)16, pcm16, -1f, 32767f / 32768f),
            ((ushort)24, pcm24, -1f, 8388607f / 8388608f),
            ((ushort)32, pcm32, -1f, 2147483647f / 2147483648f)
        })
        {
            var pcmFormat = new WaveFormatDescriptor(1, 1, 44100, (ushort)(bits / 8), bits, bits, Guid.Empty);
            float[] target = [9, 9, 9];
            AudioSampleDecoder.DecodeInto(raw, pcmFormat, 2, false, target);
            Check(target[0] == negative && target[1] == positive && target[2] == 9 &&
                AudioSampleDecoder.Decode(raw, pcmFormat, 2, false).SequenceEqual(target[..2]),
                $"PCM{bits} DecodeInto preserves legacy signed sample values and untouched tail");
        }
        float[] shortDestination = [9, 9, 9, 9];
        AudioSampleDecoder.DecodeInto(ReadOnlySpan<byte>.Empty, floatFormat, 1, true, shortDestination);
        Check(shortDestination.SequenceEqual(new float[] { 0, 0, 9, 9 }),
            "silent decode clears active span without touching unused output capacity");
        try { AudioSampleDecoder.DecodeInto([0], floatFormat, 1, false, new float[2]); throw new Exception("Truncated packet accepted"); }
        catch (InvalidDataException) { Check(true, "truncated raw capture packet rejected"); }
        try { AudioSampleDecoder.DecodeInto([], floatFormat, 1, true, new float[1]); throw new Exception("Short destination accepted"); }
        catch (ArgumentException) { Check(true, "undersized destination rejected even for silent packet"); }
        byte[] invalidFloat = new byte[8];
        BinaryPrimitives.WriteSingleLittleEndian(invalidFloat.AsSpan(0, 4), float.NaN);
        try { AudioSampleDecoder.DecodeInto(invalidFloat, floatFormat, 1, false, new float[2]); throw new Exception("NaN capture sample accepted"); }
        catch (InvalidDataException) { Check(true, "non-finite float capture packet rejected"); }

        // Warm the no-progress packet path, then measure managed allocations without opening an endpoint.
        for (int i = 0; i < 32; i++) { reusedPackets.PreparePacket(4); _ = reusedPackets.DecodePrepared(false); }
        long beforePacketAllocations = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++) { reusedPackets.PreparePacket(4); _ = reusedPackets.DecodePrepared(false); }
        long packetAllocations = GC.GetAllocatedBytesForCurrentThread() - beforePacketAllocations;
        Check(packetAllocations == 0,
            "10,000 warmed no-progress packet prepare/decode cycles allocate no managed bytes");

        var simulation = new SimulatedAudioCaptureService();
        string simPath = Path.Combine(temp, "sim.wav");
        AudioCaptureResult sim = await simulation.CaptureAsync(SimulatedAudioCaptureService.EndpointId,
            simPath, TimeSpan.FromMilliseconds(20), null, CancellationToken.None);
        Check(sim.FramesCaptured == 882 && sim.SampleRate == 44100 && sim.Channels == 2 && sim.StoppedByTimeLimit,
            "synthetic source duration and exact frame cap");
        Check(sim.ChannelStatistics.Count == 2 && sim.ChannelStatistics[0].Peak is > 0.19f and < 0.21f &&
            sim.ChannelStatistics[0].ClippedSamples == 0, "synthetic per-channel meter");
        Check(sim.Diagnostics.PacketCount == 2 && sim.Diagnostics.StreamStartCount == 1 &&
            sim.Diagnostics.StreamRestartCount == 0 && sim.Diagnostics.VerifiedDroppedFrames is null,
            "synthetic diagnostics distinguish measured packets from unknown loss");
        Check(BinaryPrimitives.ReadUInt32LittleEndian(File.ReadAllBytes(simPath).AsSpan(52, 4)) == 882 * 2 * 4,
            "synthetic output WAV finalized");
        try { await simulation.CaptureAsync("RENDER_ENDPOINT", Path.Combine(temp, "forbidden.wav"),
                TimeSpan.FromSeconds(1), null, CancellationToken.None); throw new Exception("Invalid endpoint accepted"); }
        catch (ArgumentException) { Check(!File.Exists(Path.Combine(temp, "forbidden.wav")), "simulation endpoint allowlist"); }
        try { await simulation.CaptureAsync(SimulatedAudioCaptureService.EndpointId, writerPath,
                TimeSpan.FromSeconds(1), null, CancellationToken.None); throw new Exception("Overwrite accepted"); }
        catch (IOException) { Check(true, "existing WAV protected"); }
        try { await simulation.CaptureAsync(SimulatedAudioCaptureService.EndpointId, Path.Combine(temp, "too-long.wav"),
                TimeSpan.FromMinutes(6), null, CancellationToken.None); throw new Exception("Duration overflow accepted"); }
        catch (ArgumentOutOfRangeException) { Check(true, "capture duration cap"); }

        using var cancellation = new CancellationTokenSource();
        cancellation.CancelAfter(15);
        string stoppedPath = Path.Combine(temp, "stopped.wav");
        AudioCaptureResult stopped = await simulation.CaptureAsync(SimulatedAudioCaptureService.EndpointId,
            stoppedPath, TimeSpan.FromSeconds(2), null, cancellation.Token);
        Check(!stopped.StoppedByTimeLimit && stopped.FramesCaptured < 2 * 44100 &&
            BinaryPrimitives.ReadUInt32LittleEndian(File.ReadAllBytes(stoppedPath).AsSpan(52, 4)) == stopped.FramesCaptured * 8,
            "cancel stops and finalizes WAV");

        string disconnectedPath = Path.Combine(temp, "disconnected.wav");
        try
        {
            await new SimulatedAudioCaptureService { DisconnectAfterFrames = 441 }.CaptureAsync(
                SimulatedAudioCaptureService.EndpointId, disconnectedPath, TimeSpan.FromSeconds(1), null, CancellationToken.None);
            throw new Exception("Simulated disconnect did not stop");
        }
        catch (AudioCaptureException ex)
        {
            Check(ex.PartialWavPath == disconnectedPath &&
                BinaryPrimitives.ReadUInt32LittleEndian(File.ReadAllBytes(disconnectedPath).AsSpan(52, 4)) == 441 * 8,
                "simulated disconnect preserves valid partial WAV");
            Check(ex.Diagnostics is { StreamFailureCount: 1, DeviceReconnectCount: 0, StreamRestartCount: 0 },
                "simulated disconnect reports fail-stop without claiming reconnect");
        }

        var timeline = new CapturePacketDiagnosticsTracker(4410, 44100, 10);
        timeline.ObserveStart();
        timeline.ObserveNextPacket(441);
        timeline.ObservePacket(441, 0x1, 0, 1000, 0);
        timeline.ObservePacketProcessing(0.4, 0.1);
        timeline.ObservePacket(441, 0, 441, 2000, 441);
        timeline.ObservePacketProcessing(0.3, 0.08);
        timeline.ObservePacket(441, 0x5, 1000, 3000, 882);
        timeline.ObservePacketProcessing(11, 0.2, 0.5, 8, 1.5, 882, 0.7);
        timeline.ObserveEmptyPoll();
        timeline.ObserveDrain(3);
        var observations = timeline.Snapshot(1.5, 2, 1, 0, 0);
        Check(observations.FirstPacketDiscontinuityCount == 1 && observations.LaterDiscontinuityCount == 1 &&
            observations.PositionGapFrames == 118 && observations.TimestampErrorPackets == 1 &&
            observations.Anomalies.Count == 2 && observations.Anomalies[1].PositionGapFrames == 118,
            "packet timeline separates startup discontinuity, later glitch and position gap");
        Check(observations.MaxNextPacketFrames == 441 && observations.MaxNextPacketPercentOfBuffer == 10 &&
            observations.EndpointBufferMilliseconds == 100 && observations.EmptyPollCount == 1 &&
            observations.MaxPacketsPerDrain == 3 && observations.PacketProcessingOverDevicePeriodCount == 1 &&
            observations.MaxBufferHoldMilliseconds == 0.2 && observations.MaxWaveWriteMilliseconds == 8 &&
            observations.TimingOutliers is [{ PacketIndex: 2, WavFrameOffset: 882, ThreadCpuMilliseconds: 0.7 }],
            "next-packet buffer proxy and packet timing are bounded and labeled");
        Check(observations.InitialPacketTimings.Count == 3 &&
            observations.InitialPacketTimings[0].PacketIndex == 0 &&
            observations.InitialPacketTimings[2].PacketIndex == 2 &&
            observations.InitialPacketTimings[2].TotalMilliseconds == 11,
            "first capture packet timing retains bounded indexed observations");
        Check(WindowsThreadCpuClock.DeltaMilliseconds(10000, 20000) == 1 &&
            WindowsThreadCpuClock.DeltaMilliseconds(20000, 10000) is null,
            "thread CPU counter delta remains distinct from wall-clock packet time");
        if (OperatingSystem.IsWindows())
            Check(WindowsThreadCpuClock.Read100NanosecondUnits() is >= 0,
                "Windows current-thread CPU clock is readable without an audio stream");
        CaptureMeter.WarmUp(2);
        float[] meterSamples = [0.25f, -1.1f, float.NaN, 0f, -0.5f, 1f];
        double[] meterSquares = new double[2];
        float[] meterPeaks = new float[2];
        long[] meterClipped = new long[2];
        var metered = CaptureMeter.Accumulate(meterSamples, 2, meterSquares, meterPeaks, meterClipped);
        var referenceMeter = AudioSampleDecoder.Measure(meterSamples);
        Check(Math.Abs(metered.Rms - referenceMeter.Rms) < 0.00001f &&
            metered.Peak == referenceMeter.Peak && meterPeaks[0] == 0.5f && meterPeaks[1] == 1.1f &&
            meterClipped[0] == 0 && meterClipped[1] == 2 &&
            Math.Abs(meterSquares[0] - 0.3125) < 0.00001 && Math.Abs(meterSquares[1] - 2.21) < 0.00001,
            "prewarmed one-pass capture meter matches prior block and per-channel calculations");
        double[] legacySquares = new double[2];
        float[] legacyPeaks = new float[2];
        long[] legacyClipped = new long[2];
        var legacyMetered = CaptureMeter.LegacyTwoPass(meterSamples, 2,
            legacySquares, legacyPeaks, legacyClipped);
        Check(legacyMetered == referenceMeter &&
            legacySquares.SequenceEqual(meterSquares) &&
            legacyPeaks.SequenceEqual(meterPeaks) &&
            legacyClipped.SequenceEqual(meterClipped),
            "unoptimized two-pass reconstruction preserves block and per-channel meter results");
        Check(observations.VerifiedDroppedFrames is null && observations.VerifiedCaptureOverruns is null &&
            observations.VerifiedRenderUnderruns is null && observations.ProcessCpuPercentOfMachineCapacity == 1.5 &&
            observations.ProcessGcPauseMilliseconds == 2,
            "unknown xrun counters remain unknown; process resources are reported separately");
        var distribution = new CapturePacketDiagnosticsTracker(4410, 44100, null);
        distribution.SetCaptureVariant(new AudioCaptureVariant
        {
            PrewarmMeter = false, ProgressEveryNthPacket = 10,
            MemoryOnlyDsp = true, MemoryOnlyDspName = "synthetic"
        });
        distribution.ObserveStart(2.5);
        distribution.ObserveFirstPacketAfterStart(11.2);
        foreach (double interval in new[] { 10.0, 10.1, 58.0 })
            distribution.ObserveInterpacketInterval(interval);
        foreach (double time in new[] { 0.5, 1.0, 5.0, 10.0, 20.0, 50.0, 100.0 })
            distribution.ObservePacketProcessing(time, 0.1, 0.2, 0.3, 0.4,
                memoryOnlyDspMilliseconds: time == 100 ? 2 : 0.1,
                packetAudioDurationMilliseconds: 1);
        distribution.ObservePollingSleep(8.25, 5);
        AudioCaptureDiagnostics measured = distribution.Snapshot();
        AudioTimingDistribution timings = measured.PacketProcessingTimingMilliseconds;
        Check(timings.Count == 7 && timings.Min == 0.5 && timings.Mean == 186.5 / 7 &&
            timings.Max == 100 && timings.P50 is > 9.9 and < 10.1 &&
            timings.P95 is > 99 and <= 100 && timings.P99 is > 99 and <= 100,
            "bounded packet-time histogram reports min/mean/p50/p95/p99/max");
        Check(timings.HistogramUpperBoundsMilliseconds.SequenceEqual(new double[] { 1, 5, 10, 20, 50 }) &&
            timings.HistogramCounts.SequenceEqual(new long[] { 1, 1, 1, 1, 1, 2 }) &&
            timings.HistogramCounts.Sum() == timings.Count,
            "fixed display histogram bins sum to packet count");
        Check(measured.PacketInterarrivalTimingMilliseconds.Count == 3 &&
            measured.PacketInterarrivalTimingMilliseconds.Max == 58 &&
            measured.StreamStartCallDurationMilliseconds == 2.5 &&
            measured.FirstPacketAfterStartMilliseconds == 11.2 &&
            measured.PollingSleepOvershootTimingMilliseconds.Max == 3.25,
            "polling intervals, startup and sleep overshoot remain separate measurements");
        Check(measured.MemoryOnlyDspTimingMilliseconds.Count == 7 &&
            measured.MemoryOnlyDspOverPacketDurationCount == 1 &&
            measured.CaptureVariant.ProgressEveryNthPacket == 10 &&
            !measured.CaptureVariant.PrewarmMeter,
            "memory-only DSP load and capture variant are explicit");
        Check(new AudioTimingDistribution().P99 is null &&
            new CapturePacketDiagnosticsTracker(4410, 44100, 10).Snapshot().PacketProcessingTimingMilliseconds.Count == 0,
            "empty timing metrics are unknown rather than fabricated zero latency");
        try { _ = new WasapiCaptureService(new CaptureExperimentOptions { ProgressEveryNthPacket = 0 }); throw new Exception("Invalid progress cadence accepted"); }
        catch (ArgumentOutOfRangeException) { Check(true, "invalid progress cadence rejected before endpoint access"); }
        try { _ = new WasapiCaptureService(new CaptureExperimentOptions { MeterMode = CaptureMeterMode.LegacyTwoPass }); throw new Exception("Legacy prewarm accepted"); }
        catch (ArgumentException) { Check(true, "two-pass reconstruction rejects explicit prewarm before endpoint access"); }
        _ = new WasapiCaptureService(new CaptureExperimentOptions
        {
            MeterMode = CaptureMeterMode.LegacyTwoPass, PrewarmMeter = false
        });
        Check(true, "unwarmed two-pass capture option accepted without opening endpoint");
        try { _ = new WasapiCaptureService(new CaptureExperimentOptions { EnableMetering = false }); throw new Exception("Meterless progress accepted"); }
        catch (ArgumentException) { Check(true, "meterless progress rejected before endpoint access"); }
        try { _ = new WasapiCaptureService(new CaptureExperimentOptions { RequestedEndpointBufferMilliseconds = 1 }); throw new Exception("Unsafe buffer size accepted"); }
        catch (ArgumentOutOfRangeException) { Check(true, "unsafe buffer request rejected before endpoint access"); }
        Check(new AudioFrameSnapshot([], 2, 44100, 0, 0, DateTimeOffset.UtcNow)
        {
            PacketIndex = 7, ObservedNextPacketPercentOfBuffer = 10
        } is { PacketIndex: 7, ObservedNextPacketPercentOfBuffer: 10 },
            "live snapshot packet index and next-packet buffer ratio are labeled");
        var first64 = new CapturePacketDiagnosticsTracker(4410, 44100, null);
        for (int i = 0; i < 80; i++)
        {
            first64.ObservePacket(441, 0, (ulong)(i * 441), (ulong)(i * 100000), i * 441);
            first64.ObservePacketProcessing(0.1 + i / 1000.0, 0.01,
                wavFrameOffset: i * 441, memoryOnlyDspMilliseconds: i / 1000.0);
        }
        Check(first64.Snapshot().InitialPacketTimings is { Count: 64 } early &&
            early[0].PacketIndex == 0 && early[63].PacketIndex == 63 &&
            early[63].MemoryOnlyDspMilliseconds == 0.063,
            "first-packet timing trace is capped at 64 entries with no later overwrite");
        const int invalidatedHResult = unchecked((int)0x88890004);
        Check(CaptureStopGuard.TryStop(() => 0) is null &&
            CaptureStopGuard.TryStop(() => invalidatedHResult) is { HResult: invalidatedHResult },
            "Stop guard distinguishes successful and failed HRESULT without throwing");
        var originalDisconnect = new System.Runtime.InteropServices.COMException("GetBuffer device invalidated", invalidatedHResult);
        CaptureStopFailure? stopDuringDisconnect = CaptureStopGuard.TryStop(() =>
            throw new System.Runtime.InteropServices.COMException("Stop device invalidated", invalidatedHResult));
        var stopTracker = new CapturePacketDiagnosticsTracker(4410, 44100, 10);
        stopTracker.ObserveFailure(originalDisconnect);
        if (stopDuringDisconnect is CaptureStopFailure stopError) stopTracker.ObserveStopFailure(stopError);
        Check(originalDisconnect.Message == "GetBuffer device invalidated" &&
            stopTracker.Snapshot() is
            {
                StreamFailureCount: 1, DeviceInvalidationCount: 1, StopFailureCount: 1,
                LastStopFailureHResult: "0x88890004"
            },
            "simulated disconnect keeps original capture failure and counts Stop cleanup failure");
        var constructed = new List<ProbeMemoryProcessor>();
        IAudioMemoryProcessor fresh = CaptureMemoryProcessorPreparation.Prepare((_, _, _) =>
        {
            var processor = new ProbeMemoryProcessor();
            constructed.Add(processor);
            return processor;
        }, 44100, 2, 441, prewarm: true)!;
        Check(constructed.Count == 2 &&
            constructed[0].ProcessCalls == CaptureMemoryProcessorPreparation.WarmupBlocks &&
            constructed[1].ProcessCalls == 0 && ReferenceEquals(fresh, constructed[1]),
            "DSP warmup exercises disposable instance before returning untouched live instance");
        float[] captured = [0.25f, -0.25f, 0.5f, -0.5f];
        float[] scratch = new float[captured.Length];
        CaptureMemoryProcessorPreparation.ProcessDetached(fresh, captured, scratch, 2);
        Check(captured.SequenceEqual(new[] { 0.25f, -0.25f, 0.5f, -0.5f }) &&
            scratch.SequenceEqual(new[] { 0.5f, 0f, 0.75f, -0.25f }) &&
            constructed[1].ProcessCalls == 1,
            "memory-only DSP mutates scratch copy without changing source samples");
        try { _ = new WasapiCaptureService(new CaptureExperimentOptions { PrewarmMemoryOnlyDsp = true }); throw new Exception("DSP warmup without processor accepted"); }
        catch (ArgumentException) { Check(true, "DSP warmup without memory-only processor rejected before endpoint access"); }
        timeline.ObserveFailure(new System.Runtime.InteropServices.COMException("device invalidated", unchecked((int)0x88890004)));
        Check(timeline.Snapshot().DeviceInvalidationCount == 1 && timeline.Snapshot().StreamFailureCount == 1 &&
            timeline.Snapshot().DeviceReconnectCount == 0 && timeline.Snapshot().StreamRestartCount == 0,
            "invalidated device fails closed without automatic restart");

        var capture = new AudioEndpointInfo { Id = "cap", Name = "capture", Direction = "Capture", State = 1,
            SampleRate = 44100, Channels = 2, BitsPerSample = 32, FormatDescription = "IEEE float 32-bit" };
        var routeRender = new AudioEndpointInfo { Id = "render", Name = "render", Direction = "Render", State = 1,
            SampleRate = 44100, Channels = 2, BitsPerSample = 32, FormatDescription = "IEEE float 32-bit" };
        var off = LiveAudioRoutePolicy.Assess(capture, routeRender, new LiveAudioRouteEvidence());
        Check(!off.SafetyGatesPassed && off.BlockReasons.Contains(LiveOutputBlockReason.OutputOff) &&
            off.BlockReasons.Contains(LiveOutputBlockReason.SessionApprovalMissing),
            "live route defaults to output off and requires session approval");
        var routeEvidence = new LiveAudioRouteEvidence
        {
            OutputRequested = true, EndpointRelationship = AudioEndpointRelationship.SamePhysicalDevice,
            PhysicalRouteVerified = true, FeedbackPathExcluded = true,
            DoubleMonitoringExcluded = true, SafeOutputLevelConfirmed = true,
            ExplicitSessionApproval = true
        };
        Check(LiveAudioRoutePolicy.Assess(capture, routeRender, routeEvidence).SafetyGatesPassed,
            "all independent live routing gates are required");
        Check(!LiveAudioRoutePolicy.Assess(capture, routeRender, routeEvidence with { FeedbackPathExcluded = false }).SafetyGatesPassed &&
            !LiveAudioRoutePolicy.Assess(capture, routeRender, routeEvidence with { EndpointRelationship = AudioEndpointRelationship.Unknown }).SafetyGatesPassed &&
            !LiveAudioRoutePolicy.Assess(routeRender, capture, routeEvidence).SafetyGatesPassed,
            "feedback, unknown physical route and swapped directions block live output");
        Check(!LiveAudioRoutePolicy.Assess(capture, routeRender, routeEvidence with { OutputRequested = false }).SafetyGatesPassed &&
            !LiveAudioRoutePolicy.Assess(capture, routeRender, routeEvidence with { ExplicitSessionApproval = false }).SafetyGatesPassed,
            "live output request and session approval are independent gates");
        Check(!LiveAudioRoutePolicy.Assess(capture with { SampleRate = 48000 }, routeRender, routeEvidence).SafetyGatesPassed &&
            LiveAudioRoutePolicy.Assess(capture with { SampleRate = 48000 }, routeRender, routeEvidence)
                .BlockReasons.Contains(LiveOutputBlockReason.FormatMismatch),
            "mismatched capture/render sample rates fail preflight");
        Check(!LiveAudioRoutePolicy.Assess(capture with { Channels = 0 }, routeRender, routeEvidence).SafetyGatesPassed &&
            LiveAudioRoutePolicy.Assess(capture with { Channels = 0 }, routeRender, routeEvidence)
                .BlockReasons.Contains(LiveOutputBlockReason.FormatNotVerified),
            "unknown channel layout fails preflight");
        // Exercise the same selection gate as CaptureWorker without discovering real endpoints.
        AudioEndpointInfo[] inventory = [capture, routeRender, capture with { Id = "inactive", State = 2 }];
        Check(WasapiCaptureService.RequireActiveCaptureEndpoint(inventory, capture.Id) == capture,
            "the selected active capture endpoint is accepted");
        foreach (string id in new[] { "missing", routeRender.Id, "inactive" })
        {
            try
            {
                WasapiCaptureService.RequireActiveCaptureEndpoint(inventory, id);
                throw new Exception($"Invalid capture endpoint accepted: {id}");
            }
            catch (ArgumentException ex) when (ex.ParamName == "endpointId")
            {
                Check(true, $"capture gate rejects {id} before opening a stream");
            }
        }
        Console.WriteLine($"{checks} audio backend validation checks passed; no physical audio stream opened.");
    }
    finally { Directory.Delete(temp, recursive: true); }
}

internal sealed class SixEffectMemoryProcessor : IAudioMemoryProcessor
{
    private readonly DspChain _chain;

    internal SixEffectMemoryProcessor(int sampleRate, int channels, int maxBlockFrames)
    {
        _chain = new DspChain(sampleRate, channels, maxBlockFrames);
        foreach (string typeId in DspEffectFactory.SupportedTypeIds)
            _chain.Add(DspEffectFactory.Create(typeId));
    }

    public void Process(Span<float> interleavedSamples, int frames) => _chain.Process(interleavedSamples, frames);
}

internal sealed class ProbeMemoryProcessor : IAudioMemoryProcessor
{
    internal int ProcessCalls { get; private set; }
    public void Process(Span<float> interleavedSamples, int frames)
    {
        ProcessCalls++;
        for (int i = 0; i < interleavedSamples.Length; i++)
            interleavedSamples[i] += 0.25f;
    }
}
