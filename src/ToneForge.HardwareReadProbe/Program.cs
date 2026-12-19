using System.Text.Json;
using ToneForge.AppCore;

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 2;
}

if (args.Length == 1 && args[0] == "--list")
{
    foreach (UniversalParameterDescriptor entry in UniversalParameterRegistry.Katana50.All
        .Where(p => p.ReadAccess != ParameterReadAccess.None))
        Console.WriteLine($"{entry.Key,-29} {entry.AddressHex} bytes={entry.DataLength} " +
            $"{entry.ReadAccess}  {entry.VerificationLevel}");
    return 0;
}

if (args.Length == 1 && args[0] == "--preflight")
{
    // SetupAPI and WinMM endpoint enumeration only: no MIDI port is opened.
    ProbeInfo probe = new HardwareKatanaAdapter().Probe();
    Console.WriteLine(JsonSerializer.Serialize(new {
        CheckedAtUtc = DateTimeOffset.UtcNow,
        probe.State, probe.DeviceLabel, probe.InputPortName, probe.OutputPortName,
        probe.Error, SendsSysEx = false,
        ModelCaveat = "USB kimliği KATANA ailesini gösterir; KATANA-50 alt modeli etiketten doğrulanmalıdır."
    }, new JsonSerializerOptions { WriteIndented = true }));
    return probe.CanConnect ? 0 : 1;
}

bool physical = false, simulate = false, modelConfirmed = false, research = false;
bool readAll = false, simulateAll = false, includeResearch = false;
string? key = null, outputPath = null;
int? simulatedValue = null;
int timeout = 2000;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--read": physical = true; break;
        case "--simulate": simulate = true; break;
        case "--read-all": readAll = true; break;
        case "--simulate-all": simulateAll = true; break;
        case "--include-research": includeResearch = true; break;
        case "--model-confirmed": modelConfirmed = true; break;
        case "--research": research = true; break;
        case "--key" when i + 1 < args.Length: key = args[++i]; break;
        case "--output" when i + 1 < args.Length: outputPath = args[++i]; break;
        case "--value" when i + 1 < args.Length && int.TryParse(args[i + 1], out int value):
            simulatedValue = value; i++; break;
        case "--timeout-ms" when i + 1 < args.Length && int.TryParse(args[i + 1], out int ms):
            timeout = ms; i++; break;
        default: return Fail("Geçersiz argüman: " + args[i]);
    }
}
if (readAll || simulateAll)
{
    if (readAll == simulateAll || physical || simulate || research || key != null ||
        simulatedValue != null || !includeResearch ||
        (readAll && !modelConfirmed) || (simulateAll && modelConfirmed) ||
        string.IsNullOrWhiteSpace(outputPath) || timeout is < 500 or > 10000)
        return Fail("Kullanım: (--read-all --model-confirmed | --simulate-all) " +
            "--include-research --output <yeni.json> [--timeout-ms 2000]");
    return await RunSweepAsync(readAll, outputPath, timeout);
}
if (physical == simulate || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(outputPath) ||
    includeResearch || (physical && (!modelConfirmed || simulatedValue != null)) ||
    (simulate && simulatedValue == null) || timeout is < 500 or > 10000)
    return Fail("Kullanım: --list | --preflight | " +
        "(--read --model-confirmed | --simulate --value <ham-değer>) " +
        "--key <izinli-anahtar> --output <yeni.json> [--research] [--timeout-ms 2000]");

UniversalParameterDescriptor descriptor;
ParameterReadIntent intent = research ? ParameterReadIntent.ExplicitResearch :
    ParameterReadIntent.Operational;
try
{
    descriptor = UniversalParameterRegistry.Katana50.Require(key);
    ParameterSafetyPolicy.DemandRead(descriptor, intent);
    _ = ParameterSysExCodec.BuildReadRequest(descriptor, intent);
    outputPath = Path.GetFullPath(outputPath);
    if (!Directory.Exists(Path.GetDirectoryName(outputPath)))
        throw new DirectoryNotFoundException("Kanıt çıktı dizini mevcut olmalı.");
}
catch (Exception error)
{
    return Fail(error.GetType().Name + ": " + error.Message);
}

var audit = new BoundedParameterReadAuditSink(20);
var record = new HardwareReadProbeRecord {
    StartedAtUtc = DateTimeOffset.UtcNow, Mode = physical ? "physical-rq1" : "simulation",
    Key = descriptor.Key, AddressHex = descriptor.AddressHex!, DataLength = descriptor.DataLength!.Value,
    ReadAccess = descriptor.ReadAccess.ToString(), ResearchIntent = research,
    ModelLabelConfirmedByOperator = physical && modelConfirmed,
    ModelCaveat = "Firmware sürümü bilinmiyor; USB kimliği KATANA-50 alt modelini tek başına kanıtlamaz."
};
await using var output = new FileStream(outputPath!, FileMode.CreateNew, FileAccess.Write,
    FileShare.None, 4096, FileOptions.WriteThrough);
try
{
    IParameterReadSessionFactory sessions;
    if (physical) sessions = new WinMmParameterReadSessionFactory();
    else
    {
        var simulatedSessions = new SimulatedParameterReadSessionFactory();
        simulatedSessions.SetValue(descriptor.Key, simulatedValue!.Value);
        sessions = simulatedSessions;
    }
    var engine = new ParameterReadEngine(sessions, audit);
    ParameterReadResult result = await engine.ReadAsync(descriptor.Key, intent,
        new ParameterReadOptions(timeout, 1));
    record.Succeeded = true;
    record.Value = result.Value;
    record.RequestHex = Hex(result.Request);
    record.ResponseHex = Hex(result.Response);
}
catch (Exception error)
{
    record.Error = error.GetType().Name + ": " + error.Message;
    Console.Error.WriteLine(record.Error);
}
finally
{
    record.FinishedAtUtc = DateTimeOffset.UtcNow;
    record.Audit = audit.Records.ToArray();
    byte[] json = JsonSerializer.SerializeToUtf8Bytes(record,
        new JsonSerializerOptions { WriteIndented = true });
    await output.WriteAsync(json);
    output.Flush(true);
}
Console.WriteLine($"{(record.Succeeded ? "OK" : "FAILED")} | {record.Mode} | " +
    $"{record.Key} | {outputPath}");
return record.Succeeded ? 0 : 1;

static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace('-', ' ');

static async Task<int> RunSweepAsync(bool physical, string outputPath, int timeout)
{
    UniversalParameterDescriptor[] eligible = UniversalParameterRegistry.Katana50.All
        .Where(p => p.ReadAccess != ParameterReadAccess.None).ToArray();
    // Explicit exact-count gate prevents a future catalog edit silently
    // expanding physical reads or omitting an already validated field.
    if (eligible.Length != 20 || eligible.Count(p => p.ReadAccess == ParameterReadAccess.Operational) != 11 ||
        eligible.Count(p => p.ReadAccess == ParameterReadAccess.ResearchOnly) != 9)
        return Fail("20 alanlı kanıtlı okuma izin listesi değişti; süpürme kapalı.");
    string[] sentinels = { "AmpType", "PanelGain", "SignalChainPattern" };
    UniversalParameterDescriptor[] ordered = sentinels
        .Select(key => UniversalParameterRegistry.Katana50.Require(key))
        .Concat(eligible.Where(p => !sentinels.Contains(p.Key, StringComparer.Ordinal)))
        .Concat(sentinels.Select(key => UniversalParameterRegistry.Katana50.Require(key)))
        .ToArray();
    if (ordered.Length != 23) return Fail("Beklenen sentinel okuma sayısı bozuldu.");
    outputPath = Path.GetFullPath(outputPath);
    if (!Directory.Exists(Path.GetDirectoryName(outputPath)))
        return Fail("Kanıt çıktı dizini mevcut olmalı.");
    // Reserve the evidence path before any physical RQ1.
    await using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write,
        FileShare.None, 4096, FileOptions.WriteThrough);
    var audit = new BoundedParameterReadAuditSink(128);
    var record = new HardwareReadSweepRecord {
        StartedAtUtc = DateTimeOffset.UtcNow,
        Mode = physical ? "physical-rq1-sweep" : "simulation-sweep",
        ModelLabelConfirmedByOperator = physical,
        ModelCaveat = "Firmware sürümü bilinmiyor; USB kimliği KATANA-50 alt modelini tek başına kanıtlamaz."
    };
    try
    {
        IParameterReadSessionFactory sessions;
        if (physical) sessions = new WinMmParameterReadSessionFactory();
        else
        {
            var simulated = new SimulatedParameterReadSessionFactory();
            foreach (UniversalParameterDescriptor parameter in eligible)
                simulated.SetValue(parameter.Key, parameter.Key switch {
                    "TemporaryGain" => 95, "NoiseSuppressorThreshold" => 47,
                    "DelayTime" => 342, _ => 4
                });
            sessions = simulated;
        }
        var engine = new ParameterReadEngine(sessions, audit);
        var baseline = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < ordered.Length; i++)
        {
            UniversalParameterDescriptor parameter = ordered[i];
            record.FailedKey = parameter.Key;
            ParameterReadIntent intent = parameter.ReadAccess == ParameterReadAccess.Operational
                ? ParameterReadIntent.Operational : ParameterReadIntent.ExplicitResearch;
            ParameterReadResult result = await engine.ReadAsync(parameter.Key, intent,
                new ParameterReadOptions(timeout, 1));
            string stage = i < 3 ? "sentinel-before" : i >= 20 ? "sentinel-after" : "parameter";
            record.Entries.Add(new HardwareReadSweepEntry {
                Stage = stage, Key = parameter.Key, AddressHex = parameter.AddressHex!,
                DataLength = parameter.DataLength!.Value, Value = result.Value,
                RequestHex = Hex(result.Request), ResponseHex = Hex(result.Response)
            });
            if (i < 3) baseline.Add(parameter.Key, result.Value);
            if (i >= 20 && result.Value != baseline[parameter.Key])
                throw new InvalidDataException("Baş/son sentinel değişti: " + parameter.Key +
                    " önce=" + baseline[parameter.Key] + " sonra=" + result.Value);
        }
        record.FailedKey = null;
        record.Succeeded = true;
    }
    catch (Exception error)
    {
        record.Error = error.GetType().Name + ": " + error.Message;
        Console.Error.WriteLine(record.Error);
    }
    finally
    {
        record.FinishedAtUtc = DateTimeOffset.UtcNow;
        record.Audit = audit.Records.ToArray();
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(record,
            new JsonSerializerOptions { WriteIndented = true });
        await output.WriteAsync(json);
        output.Flush(true);
    }
    Console.WriteLine($"{(record.Succeeded ? "OK" : "FAILED")} | {record.Mode} | " +
        $"{record.Entries.Count}/23 | {outputPath}");
    return record.Succeeded ? 0 : 1;
}

internal sealed class HardwareReadProbeRecord
{
    public DateTimeOffset StartedAtUtc { get; set; }
    public DateTimeOffset FinishedAtUtc { get; set; }
    public string Mode { get; set; } = "";
    public string Key { get; set; } = "";
    public string AddressHex { get; set; } = "";
    public int DataLength { get; set; }
    public string ReadAccess { get; set; } = "";
    public bool ResearchIntent { get; set; }
    public bool ModelLabelConfirmedByOperator { get; set; }
    public string ModelCaveat { get; set; } = "";
    public bool Succeeded { get; set; }
    public int? Value { get; set; }
    public string? RequestHex { get; set; }
    public string? ResponseHex { get; set; }
    public string? Error { get; set; }
    public ParameterReadAuditRecord[] Audit { get; set; } = Array.Empty<ParameterReadAuditRecord>();
}

internal sealed class HardwareReadSweepRecord
{
    public DateTimeOffset StartedAtUtc { get; set; }
    public DateTimeOffset FinishedAtUtc { get; set; }
    public string Mode { get; set; } = "";
    public bool ModelLabelConfirmedByOperator { get; set; }
    public string ModelCaveat { get; set; } = "";
    public bool Succeeded { get; set; }
    public string? FailedKey { get; set; }
    public string? Error { get; set; }
    public List<HardwareReadSweepEntry> Entries { get; set; } = new();
    public ParameterReadAuditRecord[] Audit { get; set; } = Array.Empty<ParameterReadAuditRecord>();
}

internal sealed class HardwareReadSweepEntry
{
    public string Stage { get; set; } = "";
    public string Key { get; set; } = "";
    public string AddressHex { get; set; } = "";
    public int DataLength { get; set; }
    public int Value { get; set; }
    public string RequestHex { get; set; } = "";
    public string ResponseHex { get; set; } = "";
}
