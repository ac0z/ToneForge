using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ToneForge.Replay;

using Stream fixture = Assembly.GetExecutingAssembly().GetManifestResourceStream("simulation-sweep.json")
    ?? throw new InvalidOperationException("Missing simulation fixture.");
using var reader = new StreamReader(fixture);
string original = reader.ReadToEnd();
int checks = 0;

static async Task<ReplaySummary> Run(string json)
{
    using var input = new MemoryStream(Encoding.UTF8.GetBytes(json));
    return await SweepReplay.RunAsync(input);
}

async Task Reject(Action<JsonNode> mutate, string diagnostic)
{
    var sweep = JsonNode.Parse(original)!;
    mutate(sweep);
    try { await Run(sweep.ToJsonString()); }
    catch (InvalidDataException error) when (error.Message.Contains(diagnostic, StringComparison.Ordinal))
    {
        checks++;
        return;
    }
    throw new Exception("Expected replay rejection containing " + diagnostic);
}

if (await Run(original) != new ReplaySummary(23, 20, 3, 46))
    throw new Exception("Unexpected result for an unmodified simulated sweep.");
checks++;

await Reject(s => s["Mode"] = "physical-rq1-sweep", "Mode");
await Reject(s => s["Succeeded"] = false, "Succeeded");
await Reject(s => s["Error"] = "timeout", "Error");
await Reject(s => s["Entries"]![1]!["Key"] = "AmpType", "Read 2 (PanelGain): Key");
await Reject(s => s["Entries"]![3]!["Stage"] = "sentinel-before", "Read 4 (TemporaryGain): Stage");
await Reject(s => s["Entries"]!.AsArray().RemoveAt(5), "Read 6 (Bass): Key");
await Reject(s => s["Entries"]!.AsArray().RemoveAt(22), "Read 23 (SignalChainPattern): Missing entry");
await Reject(s => s["Entries"]!.AsArray().Add(null), "Unexpected entries");
await Reject(s => s["Entries"]![0]!["AddressHex"] = "00 00 04 21", "AddressHex");
await Reject(s => s["Entries"]![12]!["DataLength"] = 1, "Read 13 (DelayTime): DataLength");
await Reject(s => s["Entries"]![12]!["Value"] = 86, "Value expected 342");
await Reject(s => s["Entries"]![0]!["RequestHex"] = s["Entries"]![1]!["RequestHex"]!.DeepClone(),
    "Read 1 (AmpType): RequestHex");
await Reject(s => s["Entries"]![0]!["ResponseHex"] = "F0 XX F7", "hexadecimal byte pairs");
await Reject(s => s["Entries"]![0]!["ResponseHex"] = "F0 41 00 00 00 00 33 12 00 00 04 20 04 59 F7",
    "ResponseHex failed SysEx validation");
await Reject(s => s["Entries"]![0]!["ResponseHex"] = s["Entries"]![1]!["ResponseHex"]!.DeepClone(),
    "ResponseHex failed SysEx validation");
await Reject(s => s["Audit"]![1]!["Hex"] = "F7", "Read 1 (AmpType): Audit record 2: Hex");
await Reject(s => s["Audit"]![2]!["Attempt"] = 2, "Audit record 3: Attempt");
await Reject(s => s["Audit"]!.AsArray().RemoveAt(45), "Missing RX audit record");

// Valid DT1 with AmpType 5 and a matching checksum. Change both representations
// so that only the sentinel check or the pinned simulator input can catch this.
static void ChangeAmpType(JsonNode sweep, int index)
{
    const string frame = "F0 41 00 00 00 00 33 12 00 00 04 20 05 57 F7";
    sweep["Entries"]![index]!["ResponseHex"] = frame;
    sweep["Entries"]![index]!["Value"] = 5;
    sweep["Audit"]![2 * index + 1]!["Hex"] = frame;
}
await Reject(s => ChangeAmpType(s, 20), "Read 21 (AmpType): Sentinel changed from 4 to 5");
await Reject(s => ChangeAmpType(s, 0), "Expected simulated value 4, decoded 5");

foreach (string malformed in new[] { "{", """{"Mode":"invalid","Mode":"simulation-sweep"}""" })
{
    try { await Run(malformed); }
    catch (JsonException) { checks++; continue; }
    throw new Exception("Expected malformed or duplicate JSON properties to be rejected.");
}

checks += await InterruptedChecks.RunAsync();
Console.WriteLine($"Replay validation passed: {checks} checks");
