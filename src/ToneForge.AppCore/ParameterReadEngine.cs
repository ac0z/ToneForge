#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ToneForge.Protocol;

namespace ToneForge.AppCore;

// This codec constructs bytes in memory. It has no MIDI port, send method or
// generic physical-write entry point. Physical DT1 remains in the two fixed
// Gain and NS1 controllers with their own pre-read, journal and restore gates.
public static class ParameterSysExCodec
{
    private static readonly byte[] ModelId = { 0, 0, 0, 0x33 };
    private const byte DeviceId = 0;

    public static byte[] BuildReadRequest(UniversalParameterDescriptor parameter,
        ParameterReadIntent intent = ParameterReadIntent.Operational)
    {
        ParameterSafetyPolicy.DemandRead(parameter, intent);
        return RolandSysEx.CreateRequest(DeviceId, ModelId, parameter.Address!,
            EncodeSize(parameter.DataLength!.Value));
    }

    // In-memory fixtures and simulation only. No API below transmits this DT1.
    public static byte[] BuildSimulationDataSet(UniversalParameterDescriptor parameter, int value)
    {
        if (!UniversalParameterRegistry.Katana50.IsCanonical(parameter) ||
            parameter.Address is not { Length: 4 } || parameter.DataLength is not int length)
            throw new InvalidOperationException("Yalnız kayıtlı, adresi bilinen parametre simüle edilir.");
        byte[] data = EncodeValue(value, length);
        byte[] address = parameter.Address;
        var frame = new byte[14 + data.Length];
        frame[0] = 0xF0; frame[1] = 0x41; frame[2] = DeviceId;
        Buffer.BlockCopy(ModelId, 0, frame, 3, 4);
        frame[7] = 0x12;
        Buffer.BlockCopy(address, 0, frame, 8, 4);
        Buffer.BlockCopy(data, 0, frame, 12, data.Length);
        frame[frame.Length - 2] = RolandSysEx.Checksum(frame, 8, 4 + data.Length);
        frame[frame.Length - 1] = 0xF7;
        return frame;
    }

    public static int DecodeReadResponse(UniversalParameterDescriptor parameter,
        byte[] request, byte[] response)
    {
        if (!UniversalParameterRegistry.Katana50.IsCanonical(parameter) ||
            parameter.Address is not { Length: 4 } || parameter.DataLength is not int length)
            throw new InvalidDataException("Yanıt adresi doğrulanmamış parametreye bağlanamaz.");
        if (request == null || response == null ||
            !RolandSysEx.TryMatchReadResponse(request, response, out DataSetFrame frame) ||
            frame.Data.Length != length ||
            !request.SequenceEqual(RolandSysEx.CreateRequest(DeviceId, ModelId,
                parameter.Address, EncodeSize(length))))
            throw new InvalidDataException("SysEx yanıtı istekle tam eşleşmiyor.");
        return DecodeValue(frame.Data);
    }

    public static bool ValidateChecksum(byte[]? message)
    {
        if (message == null || message.Length < 15 || message[0] != 0xF0 ||
            message[1] != 0x41 || message[^1] != 0xF7) return false;
        if (message[7] == 0x12) return RolandSysEx.TryParseDataSet(message, out _);
        if (message[7] != 0x11 || message.Length != 18) return false;
        for (int i = 2; i < message.Length - 1; i++)
            if (message[i] > 0x7F) return false;
        return RolandSysEx.Checksum(message, 8, 8) == message[16];
    }

    public static int DecodeValue(byte[] data)
    {
        if (data == null || data.Length is < 1 or > 4)
            throw new InvalidDataException("Parametre veri boyutu 1–4 bayt olmalıdır.");
        long decoded = 0;
        foreach (byte item in data)
        {
            if (item > 0x7F) throw new InvalidDataException("SysEx verisi 7-bit olmalıdır.");
            decoded = (decoded << 7) | item;
        }
        return checked((int)decoded);
    }

    private static byte[] EncodeValue(int value, int length)
    {
        if (length is < 1 or > 4 || value < 0 || value >= (1L << (length * 7)))
            throw new ArgumentOutOfRangeException(nameof(value), "Değer belirtilen 7-bit uzunluğa sığmıyor.");
        var bytes = new byte[length];
        for (int i = length - 1; i >= 0; i--)
        {
            bytes[i] = (byte)(value & 0x7F);
            value >>= 7;
        }
        return bytes;
    }

    private static byte[] EncodeSize(int length)
    {
        if (length is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(length));
        return new byte[] { 0, 0, 0, (byte)length };
    }
}

// The session factory owns port selection and locking. This engine works with
// either the read-only WinMM adapter or the simulated adapter; the engine itself
// does not open a MIDI port or expose a physical DT1 send path.
public interface IParameterReadSession : IAsyncDisposable
{
    // Return null on timeout, a raw first SysEx response, or throw on disconnect.
    // Implementations must honor cancellation/timeout and quarantine late
    // replies from a timed-out attempt before accepting a retry. Roland RQ1
    // has no transaction number, so address correlation alone cannot prove
    // freshness across attempts.
    Task<byte[]?> ExchangeAsync(byte[] request, int timeoutMilliseconds,
        CancellationToken cancellationToken);
}

public interface IParameterReadSessionFactory
{
    ValueTask<IParameterReadSession> OpenAsync(CancellationToken cancellationToken);
}

public sealed record ParameterReadOptions(int TimeoutMilliseconds = 2000, int MaxAttempts = 1);

public sealed record ParameterReadAuditRecord(DateTimeOffset TimeUtc, string Key,
    int Attempt, string Direction, string Hex, string Outcome);

public interface IParameterReadAuditSink
{
    void Record(ParameterReadAuditRecord record);
}

public sealed class ParameterReadResult
{
    public UniversalParameterDescriptor Parameter { get; }
    public int Value { get; }
    public int Attempts { get; }
    public byte[] Request { get; }
    public byte[] Response { get; }

    internal ParameterReadResult(UniversalParameterDescriptor parameter, int value,
        int attempts, byte[] request, byte[] response)
    {
        Parameter = parameter;
        Value = value;
        Attempts = attempts;
        Request = (byte[])request.Clone();
        Response = (byte[])response.Clone();
    }
}

public sealed class ParameterReadEngine
{
    private readonly IParameterReadSessionFactory sessionFactory;
    private readonly IParameterReadAuditSink? audit;

    public ParameterReadEngine(IParameterReadSessionFactory sessionFactory,
        IParameterReadAuditSink? audit = null)
    {
        this.sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
        this.audit = audit;
    }

    // Call after a separately authorized fixed workflow writes. This method
    // itself sends only RQ1 and never grants a write or resolves a journal.
    public async Task<ParameterReadResult> VerifyReadBackAsync(string key, int expectedValue,
        ParameterReadIntent intent = ParameterReadIntent.Operational,
        ParameterReadOptions? options = null, CancellationToken cancellationToken = default)
    {
        ParameterReadResult result = await ReadAsync(key, intent, options, cancellationToken);
        if (result.Value != expectedValue)
            throw new InvalidDataException(
                $"Geri okuma uyuşmuyor: {key}, beklenen {expectedValue}, gelen {result.Value}.");
        return result;
    }

    public async Task<ParameterReadResult> ReadAsync(string key,
        ParameterReadIntent intent = ParameterReadIntent.Operational,
        ParameterReadOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new ParameterReadOptions();
        if (options.TimeoutMilliseconds is < 100 or > 10000 ||
            options.MaxAttempts is < 1 or > 3)
            throw new ArgumentOutOfRangeException(nameof(options), "Okuma zaman aşımı/tekrar sınırı geçersiz.");
        UniversalParameterDescriptor parameter = UniversalParameterRegistry.Katana50.Require(key);
        byte[] request = ParameterSysExCodec.BuildReadRequest(parameter, intent);
        // A single session is held throughout retries, preventing intervening
        // clients from being deliberately introduced by this engine.
        await using IParameterReadSession session = await sessionFactory.OpenAsync(cancellationToken);
        for (int attempt = 1; attempt <= options.MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Intent is logged before ExchangeAsync; the physical driver may
            // still reject the request before midiOutLongMsg succeeds.
            Log(key, attempt, "TX", request, "RQ1 PLANNED");
            byte[]? response;
            Task<byte[]?>? exchangeTask = null;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(options.TimeoutMilliseconds);
                exchangeTask = session.ExchangeAsync((byte[])request.Clone(),
                    options.TimeoutMilliseconds, deadline.Token);
                // Enforce the deadline even if an adapter forgets to observe
                // the cancellation token. A still-running exchange cannot be
                // retried safely: its late DT1 may be mistaken for a new RQ1.
                response = await exchangeTask.WaitAsync(deadline.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (exchangeTask is { IsCompleted: false })
                {
                    _ = exchangeTask.ContinueWith(task => _ = task.Exception,
                        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted,
                        TaskScheduler.Default);
                }
                Log(key, attempt, "RX", null, "TIMEOUT; RETRY UNSAFE");
                throw new TimeoutException("Parametre RQ1 taşıyıcısı zaman sınırını aştı: " + key);
            }
            catch (Exception exception) when (exception is IPhysicalParameterReadEvidence evidence)
            {
                if (!string.IsNullOrWhiteSpace(evidence.RawSentHex))
                    LogRaw(key, attempt, "TX", evidence.RawSentHex,
                        "WINMM REPORTED RQ1; VERIFY WITH REQUEST");
                LogRaw(key, attempt, "RX", evidence.RawReceivedHex, evidence.Outcome);
                throw;
            }
            catch (PhysicalParameterReadInterlockException)
            {
                Log(key, attempt, "RX", null, "RETRY BLOCKED");
                throw;
            }
            catch (IOException)
            {
                Log(key, attempt, "RX", null, "DISCONNECTED");
                throw;
            }
            catch (TimeoutException)
            {
                Log(key, attempt, "RX", null, "TIMEOUT; RETRY UNSAFE");
                throw;
            }
            if (response == null)
            {
                Log(key, attempt, "RX", null, "TIMEOUT");
                if (attempt == options.MaxAttempts)
                    throw new TimeoutException("Parametre RQ1 yanıtı zaman aşımına uğradı: " + key);
                continue;
            }
            int value;
            try { value = ParameterSysExCodec.DecodeReadResponse(parameter, request, response); }
            catch (InvalidDataException)
            {
                Log(key, attempt, "RX", response, "INVALID; RETRY DISABLED");
                throw;
            }
            Log(key, attempt, "RX", response, "MATCHED");
            return new ParameterReadResult(parameter, value, attempt, request, response);
        }
        throw new InvalidOperationException("Erişilemeyen RQ1 durumu.");
    }

    private void Log(string key, int attempt, string direction, byte[]? data, string outcome) =>
        audit?.Record(new ParameterReadAuditRecord(DateTimeOffset.UtcNow, key, attempt,
            direction, data == null ? "" : BitConverter.ToString(data).Replace('-', ' '), outcome));

    private void LogRaw(string key, int attempt, string direction, string? hex, string outcome) =>
        audit?.Record(new ParameterReadAuditRecord(DateTimeOffset.UtcNow, key, attempt,
            direction, hex ?? "", outcome));
}
