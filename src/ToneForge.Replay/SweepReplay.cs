using System.Text.Json;
using ToneForge.AppCore;

namespace ToneForge.Replay;

public sealed record ReplaySummary(int Reads, int Parameters, int Sentinels, int AuditRecords);

public static class SweepReplay
{
    // Pin the exported sweep contract independently of changes to catalog iteration order.
    private static readonly string[] Sentinels = ["AmpType", "PanelGain", "SignalChainPattern"];
    private static readonly string[] Plan =
    [
        .. Sentinels,
        "TemporaryGain", "Volume", "Bass", "Middle", "Treble", "Presence", "BoosterMod",
        "DelayFx", "Reverb", "DelayTime", "DelayFeedback", "ReverbLevel", "NoiseSuppressorOn",
        "NoiseSuppressorThreshold", "EqLowGain", "Fx1PhaserRate", "Fx1PhaserDepth",
        .. Sentinels
    ];

    public static async Task<ReplaySummary> RunAsync(Stream input)
    {
        using var json = await JsonDocument.ParseAsync(input, new JsonDocumentOptions
        {
            AllowDuplicateProperties = false,
            MaxDepth = 8
        });
        JsonElement sweep = json.RootElement;
        Expect(sweep, "Mode", "simulation-sweep");
        Require(sweep, "Succeeded", JsonValueKind.True);
        Require(sweep, "ModelLabelConfirmedByOperator", JsonValueKind.False);
        Require(sweep, "FailedKey", JsonValueKind.Null);
        Require(sweep, "Error", JsonValueKind.Null);
        JsonElement entries = Require(sweep, "Entries", JsonValueKind.Array);
        JsonElement audit = Require(sweep, "Audit", JsonValueKind.Array);
        var baseline = new Dictionary<string, int>(StringComparer.Ordinal);
        int parameterCount = Plan.Length - Sentinels.Length;

        for (int i = 0; i < Plan.Length; ++i)
        {
            string key = Plan[i];
            try
            {
                if (i >= entries.GetArrayLength())
                    throw new InvalidDataException("Missing entry.");
                JsonElement entry = entries[i];
                Expect(entry, "Key", key);
                Expect(entry, "Stage", i < Sentinels.Length ? "sentinel-before"
                    : i >= parameterCount ? "sentinel-after" : "parameter");
                var parameter = UniversalParameterRegistry.Katana50.Find(key);
                if (parameter is null || parameter.ReadAccess == ParameterReadAccess.None)
                    throw new InvalidDataException("The current catalog does not allow this read.");
                Expect(entry, "AddressHex", parameter.AddressHex!);
                Expect(entry, "DataLength", parameter.DataLength!.Value);

                var log = new BoundedParameterReadAuditSink(2);
                var transport = new RecordedExchange(entry);
                var engine = new ParameterReadEngine(transport, log);
                var intent = parameter.ReadAccess == ParameterReadAccess.Operational
                    ? ParameterReadIntent.Operational : ParameterReadIntent.ExplicitResearch;
                ParameterReadResult result;
                try
                {
                    result = await engine.ReadAsync(key, intent);
                }
                catch (InvalidDataException error) when (transport.ResponseDelivered)
                {
                    throw new InvalidDataException(
                        "ResponseHex failed SysEx validation. Check framing, address, device, size and checksum.", error);
                }
                Expect(entry, "Value", result.Value);
                if (i < Sentinels.Length)
                    baseline.Add(key, result.Value);
                if (i >= parameterCount && baseline[key] != result.Value)
                    throw new InvalidDataException($"Sentinel changed from {baseline[key]} to {result.Value}.");

                // A self-consistent replacement of both frames and audit still has to
                // agree with HardwareReadProbe's fixed --simulate-all inputs.
                int expected = key switch
                {
                    "TemporaryGain" => 95,
                    "NoiseSuppressorThreshold" => 47,
                    "DelayTime" => 342,
                    _ => 4
                };
                if (result.Value != expected)
                    throw new InvalidDataException($"Expected simulated value {expected}, decoded {result.Value}.");

                CheckAudit(audit, 2 * i, log.Records);
            }
            catch (InvalidDataException error)
            {
                throw new InvalidDataException($"Read {i + 1} ({key}): {error.Message}", error);
            }
        }
        if (entries.GetArrayLength() != Plan.Length || audit.GetArrayLength() != 2 * Plan.Length)
            throw new InvalidDataException("Unexpected entries or audit records after the closing sentinels.");
        return new ReplaySummary(Plan.Length, parameterCount, baseline.Count, audit.GetArrayLength());
    }

    private static void CheckAudit(JsonElement audit, int index, IReadOnlyList<ParameterReadAuditRecord> records)
    {
        if (records.Count != 2)
            throw new InvalidDataException("Expected one TX/RX pair from the read engine.");
        foreach (var actual in records)
        {
            if (index >= audit.GetArrayLength())
                throw new InvalidDataException($"Missing {actual.Direction} audit record.");
            JsonElement saved = audit[index++];
            try
            {
                Expect(saved, "Direction", actual.Direction);
                Expect(saved, "Key", actual.Key);
                Expect(saved, "Attempt", actual.Attempt);
                Expect(saved, "Hex", actual.Hex);
                Expect(saved, "Outcome", actual.Outcome);
            }
            catch (InvalidDataException error)
            {
                throw new InvalidDataException($"Audit record {index}: {error.Message}", error);
            }
        }
    }

    private static JsonElement Require(JsonElement item, string field, JsonValueKind kind)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(field, out var property)
            || property.ValueKind != kind)
            throw new InvalidDataException($"Missing or invalid {field}. Expected {kind}.");
        return property;
    }

    private static void Expect(JsonElement item, string field, string expected)
    {
        var actual = Require(item, field, JsonValueKind.String);
        if (!actual.ValueEquals(expected))
            throw new InvalidDataException($"{field} expected '{expected}', got {actual.GetRawText()}.");
    }

    private static void Expect(JsonElement item, string field, int expected)
    {
        var actual = Require(item, field, JsonValueKind.Number);
        if (!actual.TryGetInt32(out int value) || value != expected)
            throw new InvalidDataException($"{field} expected {expected}, got {actual.GetRawText()}.");
    }

    // The only transport instantiated by this command. Recreate the RQ1 from
    // the catalog and feed the recorded DT1 back through the production decoder.
    private sealed class RecordedExchange(JsonElement entry) : IParameterReadSessionFactory, IParameterReadSession
    {
        public bool ResponseDelivered { get; private set; }

        public ValueTask<IParameterReadSession> OpenAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<IParameterReadSession>(this);
        }

        public Task<byte[]?> ExchangeAsync(byte[] request, int timeoutMilliseconds, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Expect(entry, "RequestHex", BitConverter.ToString(request).Replace('-', ' '));
            string hex = Require(entry, "ResponseHex", JsonValueKind.String).GetString()!;
            try
            {
                byte[] response = Convert.FromHexString(hex.Replace(" ", ""));
                Expect(entry, "ResponseHex", BitConverter.ToString(response).Replace('-', ' '));
                ResponseDelivered = true;
                return Task.FromResult<byte[]?>(response);
            }
            catch (FormatException error)
            {
                throw new InvalidDataException("ResponseHex must contain hexadecimal byte pairs.", error);
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
