using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using ToneForge.Replay;

internal static class InterruptedChecks
{
    private static JsonNode Fixture(string name)
    {
        using Stream input = Assembly.GetExecutingAssembly().GetManifestResourceStream($"interrupted-{name}.json")
            ?? throw new InvalidOperationException($"Missing interrupted fixture {name}.");
        return JsonNode.Parse(input)!;
    }

    private static async Task<InterruptedReplay> Run(JsonNode trace)
    {
        using var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(trace));
        return await SweepReplay.RunInterruptedAsync(stream);
    }

    private static JsonArray Attempts(JsonNode trace) => trace["Reads"]![1]!["Attempts"]!.AsArray();
    private static JsonArray Events(JsonNode trace, int attempt) => Attempts(trace)[attempt - 1]!["Events"]!.AsArray();

    public static async Task<int> RunAsync()
    {
        int checks = 0;
        void Check(bool passed, string purpose)
        {
            if (!passed) throw new InvalidOperationException("Interrupted replay failed: " + purpose);
            checks++;
        }

        async Task Reject(Action<JsonNode> change, string diagnostic)
        {
            JsonNode trace = Fixture("timeout");
            change(trace);
            try { await Run(trace); }
            catch (InvalidDataException error) when (error.Message.Contains(diagnostic, StringComparison.Ordinal))
            {
                checks++;
                return;
            }
            throw new InvalidOperationException("Expected trace error containing " + diagnostic);
        }

        var expected = new InterruptedReplay(Interruption.Timeout,
            new(2, "PanelGain", 1, 110), new(1, "AmpType", 1, 5, 4), 1, new(2, "PanelGain", 2, 130, 5));
        Check(await Run(Fixture("timeout")) == expected, "attribute the retry to the fresh frame");
        Check(await Run(Fixture("timeout")) == expected, "repeat the same virtual timeline");
        Check(await Run(Fixture("invalid-reply")) == new InterruptedReplay(Interruption.InvalidReply,
            new(1, "AmpType", 1, 5), null, 0, null), "reject corrupt checksum on the first read");
        Check(await Run(Fixture("truncated")) == new InterruptedReplay(Interruption.Truncated,
            new(1, "AmpType", 1, 0), null, 0, null), "missing response without a timeout marker");

        var staleOnly = Fixture("timeout");
        Events(staleOnly, 2).RemoveAt(1);
        Check(await Run(staleOnly) == expected with { Recovery = null },
            "a matching reply from attempt one cannot complete attempt two");

        var between = Fixture("timeout");
        var late = Events(between, 2)[0]!.DeepClone();
        late["AtMs"] = 112;
        Events(between, 1).Add(late);
        Check(await Run(between) == expected with { Quarantined = 2 },
            "quarantine after the deadline and during the next attempt");

        var timeoutOnly = Fixture("timeout");
        Attempts(timeoutOnly).RemoveAt(1);
        Check(await Run(timeoutOnly) == expected with { Recovery = null, Quarantined = 0 },
            "single recorded timeout without retry");

        var partial = Fixture("timeout");
        Attempts(partial).RemoveAt(1);
        Events(partial, 1).Clear();
        Events(partial, 1).Add(new JsonObject
        {
            ["AtMs"] = 12, ["Kind"] = "reply", ["FromAttempt"] = 1, ["Hex"] = "F0 41"
        });
        Check(await Run(partial) == expected with
        {
            Cause = Interruption.Truncated, FirstFailure = new(2, "PanelGain", 1, 12),
            Quarantined = 0, Recovery = null
        }, "an incomplete SysEx frame preserves the valid prefix");
        Events(partial, 1)[0]!["Hex"] = partial["Reads"]![0]!["Attempts"]![0]!["Events"]![0]!["Hex"]!.DeepClone();
        Check((await Run(partial)).Cause == Interruption.InvalidReply, "valid DT1 for the wrong address");
        partial["Reads"]!.AsArray().RemoveAt(1);
        Check((await Run(partial)).FirstFailure == new ReadPoint(2, "PanelGain", 1, 5),
            "capture ended before the next request");

        await Reject(t => t["Mode"] = "physical-rq1-sweep", "interrupted simulation");
        await Reject(t => t["TimeoutMs"] = -1, "timeout");
        await Reject(t => t["Reads"]![1]!["Key"] = "AmpType", "expected PanelGain");
        await Reject(t => Attempts(t)[1]!["RequestHex"] = "F7", "RQ1 mismatch");
        await Reject(t => Events(t, 1)[0]!["AtMs"] = 109, "deadline");
        await Reject(t => Events(t, 2)[0]!["AtMs"] = 114, "timestamps");
        await Reject(t => Events(t, 2)[1]!["FromAttempt"] = 3, "source attempt");
        await Reject(t => Events(t, 2)[1]!["AtMs"] = 215, "Missing explicit timeout");
        await Reject(t => Events(t, 2)[1]!["Kind"] = "disconnect", "reply or timeout");
        await Reject(t => Events(t, 2)[1]!["Hex"] = "zz", "Malformed reply hex");
        await Reject(t => Events(t, 2)[0]!["FromAttempt"] = 2, "Unexpected events");
        return checks;
    }
}
