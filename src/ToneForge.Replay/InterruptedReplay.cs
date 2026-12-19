using System.Text.Json;
using System.Text.Json.Serialization;
using ToneForge.AppCore;

namespace ToneForge.Replay;

public enum Interruption { Timeout, InvalidReply, Truncated }

public sealed record ReadPoint(int Index, string Key, int Attempt, long AtMs, int? Value = null)
{
    public override string ToString() =>
        $"read {Index} ({Key}), attempt {Attempt}, t={AtMs} ms" + (Value is int value ? $", value {value}" : "");
}

public sealed record InterruptedReplay(Interruption Cause, ReadPoint FirstFailure,
    ReadPoint? LastSuccess, int Quarantined, ReadPoint? Recovery);

public static partial class SweepReplay
{
    // The synthetic recorder supplies provenance that a real DT1 packet lacks.
    private sealed record Trace(string Mode, int TimeoutMs, TraceRead[] Reads);
    private sealed record TraceRead(string Key, TraceAttempt[] Attempts);
    private sealed record TraceAttempt(int SentMs, string RequestHex, TraceEvent[] Events);
    private sealed record TraceEvent(int AtMs, string Kind, int FromAttempt, string? Hex = null);

    private static readonly JsonSerializerOptions TraceOptions = new()
    {
        AllowDuplicateProperties = false,
        MaxDepth = 8,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static async Task<InterruptedReplay> RunInterruptedAsync(Stream input)
    {
        var trace = await JsonSerializer.DeserializeAsync<Trace>(input, TraceOptions);
        if (trace is not { Mode: "interrupted-simulation-v1", TimeoutMs: >= 100 and <= 10000 }
            || trace.Reads.Length > Plan.Length)
            throw new InvalidDataException("Expected an interrupted simulation with a 100–10000 ms timeout.");

        var clock = new TraceClock();
        ReadPoint? last = null;
        for (int i = 0; i < Plan.Length; i++)
        {
            string key = Plan[i];
            if (i == trace.Reads.Length)
                return new(Interruption.Truncated, new(i + 1, key, 1, clock.Now), last, 0, null);
            var read = trace.Reads[i];
            if (read is null || read.Key != key || read.Attempts.Length is < 1 or > 3)
                throw new InvalidDataException($"Read {i + 1} expected {key} with one to three attempts.");

            var transport = new TraceTransport(clock, read, i + 1);
            var engine = new ParameterReadEngine(transport);
            var parameter = UniversalParameterRegistry.Katana50.Require(key);
            var intent = parameter.ReadAccess == ParameterReadAccess.Operational
                ? ParameterReadIntent.Operational : ParameterReadIntent.ExplicitResearch;
            ReadPoint? completed = null;
            try
            {
                var result = await engine.ReadAsync(key, intent,
                    new ParameterReadOptions(trace.TimeoutMs, read.Attempts.Length));
                completed = new(i + 1, key, result.Attempts, clock.Now, result.Value);
            }
            catch (TimeoutException) when (transport.TimedOut) { }
            catch (InvalidDataException) when (transport.Delivered)
            {
                // The production read engine rejected the bytes for this request.
                transport.Fail(Interruption.InvalidReply);
            }
            catch (EndOfStreamException) { transport.Fail(Interruption.Truncated); }

            if (transport.Attempt != read.Attempts.Length)
                throw new InvalidDataException($"Unexpected retry after read {i + 1} ({key}).");
            if (transport.Failure is { } point)
            {
                if (i + 1 != trace.Reads.Length)
                    throw new InvalidDataException("The trace must end with the interrupted read.");
                return new(transport.Cause, point, last, transport.Quarantined, completed);
            }
            last = completed;
        }
        throw new InvalidDataException("The trace contains a complete sweep with no interruption.");
    }

    private sealed class TraceClock
    {
        public long Now { get; private set; }

        public void Advance(int timestamp)
        {
            if (timestamp < Now)
                throw new InvalidDataException("Trace timestamps must be nonnegative and nondecreasing.");
            Now = timestamp;
        }
    }

    // Return null only for an explicit timeout. An incomplete log must never
    // enable a retry or convert a missing reply into a measured timeout.
    private sealed class TraceTransport(TraceClock clock, TraceRead read, int index)
        : IParameterReadSessionFactory, IParameterReadSession
    {
        public int Attempt { get; private set; }
        public int Quarantined { get; private set; }
        public bool Delivered { get; private set; }
        public bool TimedOut { get; private set; }
        public ReadPoint? Failure { get; private set; }
        public Interruption Cause { get; private set; }

        public void Fail(Interruption cause)
        {
            if (Failure is not null) return;
            Cause = cause;
            Failure = new(index, read.Key, Attempt, clock.Now);
        }

        public ValueTask<IParameterReadSession> OpenAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<IParameterReadSession>(this);
        }

        public Task<byte[]?> ExchangeAsync(byte[] request, int timeoutMilliseconds, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = read.Attempts[Attempt++] ?? throw new InvalidDataException("Missing attempt.");
            clock.Advance(current.SentMs);
            if (current.RequestHex != BitConverter.ToString(request).Replace('-', ' '))
                throw new InvalidDataException($"RQ1 mismatch at read {index} ({read.Key}), attempt {Attempt}.");
            long deadline = clock.Now + timeoutMilliseconds;
            TimedOut = false;
            for (int i = 0; i < current.Events.Length; i++)
            {
                var item = current.Events[i] ?? throw new InvalidDataException("Missing event.");
                clock.Advance(item.AtMs);
                if (item.FromAttempt < 1 || item.FromAttempt > Attempt)
                    throw new InvalidDataException("Unknown source attempt.");
                if (item.Kind == "timeout")
                {
                    if (TimedOut || item.Hex != null || item.FromAttempt != Attempt || clock.Now != deadline)
                        throw new InvalidDataException("Invalid timeout event or deadline.");
                    TimedOut = true;
                    Fail(Interruption.Timeout);
                    continue;
                }
                if (item.Kind != "reply")
                    throw new InvalidDataException("Expected a reply or timeout event.");
                if (string.IsNullOrWhiteSpace(item.Hex)) throw new EndOfStreamException();
                byte[] frame;
                try { frame = Convert.FromHexString(item.Hex.Replace(" ", "")); }
                catch (FormatException error) { throw new InvalidDataException("Malformed reply hex.", error); }
                if (BitConverter.ToString(frame).Replace('-', ' ') != item.Hex)
                    throw new InvalidDataException("Expected uppercase byte pairs with single spaces.");
                if (TimedOut || item.FromAttempt < Attempt)
                {
                    Quarantined++;
                    continue;
                }
                if (clock.Now >= deadline)
                    throw new InvalidDataException("Missing explicit timeout at the recorded deadline.");
                if (i + 1 != current.Events.Length)
                    throw new InvalidDataException("Unexpected events after the current reply.");
                if (frame[^1] != 0xF7)
                    throw new EndOfStreamException();
                Delivered = true;
                return Task.FromResult<byte[]?>(frame);
            }
            if (TimedOut) return Task.FromResult<byte[]?>(null);
            throw new EndOfStreamException();
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
