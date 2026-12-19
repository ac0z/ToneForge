#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ToneForge.AppCore;

// This adapter has no DT1/send API. Every accepted request must be the exact
// RQ1 generated from one of the twenty independently read KATANA-50 entries.
public sealed class WinMmParameterReadSessionFactory : IParameterReadSessionFactory
{
    private const string MidiMutexName = @"Local\ToneForge-Katana-Midi-Session";
    private static readonly PhysicalReadInterlock ProcessInterlock = new();
    private readonly IVerifiedWinMmReader reader;
    private readonly PhysicalReadInterlock interlock;
    private readonly bool useProcessMutex;

    public WinMmParameterReadSessionFactory()
        : this(new VerifiedWinMmReader(), ProcessInterlock, true) { }

    internal WinMmParameterReadSessionFactory(IVerifiedWinMmReader reader,
        PhysicalReadInterlock interlock, bool useProcessMutex)
    {
        this.reader = reader ?? throw new ArgumentNullException(nameof(reader));
        this.interlock = interlock ?? throw new ArgumentNullException(nameof(interlock));
        this.useProcessMutex = useProcessMutex;
    }

    public ValueTask<IParameterReadSession> OpenAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        interlock.DemandHealthy();
        return ValueTask.FromResult<IParameterReadSession>(new Session(this));
    }

    private static UniversalParameterDescriptor Resolve(byte[] request)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        // The caller cannot supply an arbitrary address, size, device or model.
        // The engine checks Operational vs ExplicitResearch before reaching here.
        foreach (UniversalParameterDescriptor parameter in UniversalParameterRegistry.Katana50.All)
        {
            if (parameter.ReadAccess == ParameterReadAccess.None) continue;
            if (request.SequenceEqual(ParameterSysExCodec.BuildReadRequest(parameter,
                ParameterReadIntent.ExplicitResearch))) return parameter;
        }
        throw new UnauthorizedAccessException("Fiziksel WinMM adaptörü yalnız doğrulanmış RQ1 çerçevesini kabul eder.");
    }

    private byte[]? Read(UniversalParameterDescriptor parameter, byte[] request,
        int timeoutMilliseconds, CancellationToken cancellationToken)
    {
        if (timeoutMilliseconds is < 500 or > 10000)
            throw new ArgumentOutOfRangeException(nameof(timeoutMilliseconds),
                "Gerçek WinMM okuması için süre 500–10000 ms olmalıdır.");
        cancellationToken.ThrowIfCancellationRequested();
        interlock.DemandHealthy();

        using var mutex = useProcessMutex ? new Mutex(false, MidiMutexName) : null;
        bool entered = false;
        try
        {
            if (mutex != null)
            {
                while (!entered)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    interlock.DemandHealthy();
                    try { entered = mutex.WaitOne(100); }
                    catch (AbandonedMutexException) { entered = true; }
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            interlock.DemandHealthy();
            ProbeInfo probe;
            try { probe = reader.Probe(); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                throw new PhysicalParameterReadException(
                    "KATANA ön denetimi başarısız: " + error.Message,
                    "PREFLIGHT FAILED; NO RQ1", null, null, error);
            }
            if (!probe.CanConnect)
                throw new PhysicalParameterReadException(
                    probe.Error ?? "KATANA MIDI portları hazır değil.",
                    "PREFLIGHT REJECTED; NO RQ1", null, null);

            // The WinMM legacy read is synchronous and cannot be cancelled in
            // the middle of midiOutLongMsg. A deadline/cancel poisons this
            // process' reader; DisposeAsync waits for native cleanup, and no
            // second RQ1 may consume a late DT1 with the same address.
            using CancellationTokenRegistration cancellation = cancellationToken.Register(
                () => interlock.Poison("WinMM isteği sürerken iptal/zaman aşımı oluştu."));
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                ToneForgeReadResult result = reader.Read(parameter.Key, timeoutMilliseconds);
                if (result == null)
                    throw new IOException("WinMM okuyucusu sonuç döndürmedi.");
                if (!HexMatches(result.SentHex, request))
                    throw new PhysicalParameterReadException(
                        "WinMM gönderilen RQ1 kanonik istekle uyuşmuyor.",
                        "INVALID SENT RQ1", result.SentHex, result.ReceivedHex);
                if (!string.IsNullOrWhiteSpace(result.Error))
                    throw new PhysicalParameterReadException(
                        "WinMM RQ1/port temizleme hatası: " + result.Error,
                        "PORT ERROR", result.SentHex, result.ReceivedHex);
                if (result.TimedOut || !result.Matched)
                {
                    if (!string.IsNullOrWhiteSpace(result.ReceivedHex))
                        throw new PhysicalParameterReadException(
                            "RQ1 sırasında ilgisiz/beklenmeyen SysEx alındı.",
                            "UNEXPECTED SYSEX; RETRY UNSAFE", result.SentHex, result.ReceivedHex);
                    throw new PhysicalParameterReadTimeoutException(
                        "Fiziksel RQ1 zaman aşımı; geç DT1 ayırt edilemez.",
                        result.SentHex, result.ReceivedHex);
                }
                if (string.IsNullOrWhiteSpace(result.ReceivedHex))
                    throw new PhysicalParameterReadException(
                        "WinMM eşleşti dedi fakat ham DT1 boş.",
                        "INVALID EMPTY DT1", result.SentHex, result.ReceivedHex);
                byte[] response;
                try
                {
                    response = ParseHex(result.ReceivedHex);
                    _ = ParameterSysExCodec.DecodeReadResponse(parameter, request, response);
                }
                catch (InvalidDataException error)
                {
                    throw new PhysicalParameterReadException(
                        "Fiziksel DT1 doğrulaması başarısız: " + error.Message,
                        "INVALID PHYSICAL DT1; RETRY UNSAFE",
                        result.SentHex, result.ReceivedHex, error);
                }
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);
                return response;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                interlock.Poison("WinMM RQ1 hatası; geç/yanlış DT1 riski: " + error.GetType().Name);
                if (error is IPhysicalParameterReadEvidence) throw;
                throw new PhysicalParameterReadException(
                    "WinMM okuyucusu başarısız: " + error.Message,
                    "PORT ERROR; RETRY UNSAFE", null, null, error);
            }
        }
        finally { if (entered) mutex!.ReleaseMutex(); }
    }

    private static bool HexMatches(string? hex, byte[] expected)
    {
        try { return hex != null && ParseHex(hex).SequenceEqual(expected); }
        catch (InvalidDataException) { return false; }
    }

    private static byte[] ParseHex(string hex)
    {
        string[] tokens = hex.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) throw new InvalidDataException("Boş SysEx çerçevesi.");
        var bytes = new byte[tokens.Length];
        for (int i = 0; i < tokens.Length; i++)
            if (tokens[i].Length != 2 || !byte.TryParse(tokens[i],
                System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out bytes[i]))
                throw new InvalidDataException("WinMM geçersiz SysEx hex döndürdü.");
        return bytes;
    }

    private sealed class Session : IParameterReadSession
    {
        private readonly WinMmParameterReadSessionFactory owner;
        private readonly object gate = new();
        private Task<byte[]?>? pending;
        private bool disposed;
        private bool used;

        public Session(WinMmParameterReadSessionFactory owner) => this.owner = owner;

        public Task<byte[]?> ExchangeAsync(byte[] request, int timeoutMilliseconds,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            UniversalParameterDescriptor parameter = Resolve(request);
            byte[] canonicalRequest = (byte[])request.Clone();
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException(nameof(Session));
                if (used) throw new PhysicalParameterReadInterlockException(
                    "Fiziksel RQ1 oturumu yalnız bir istek kabul eder; geç yanıtla tekrar yapılamaz.");
                owner.interlock.DemandHealthy();
                used = true;
                pending = Task.Run(() => owner.Read(parameter, canonicalRequest,
                    timeoutMilliseconds, cancellationToken), CancellationToken.None);
                return pending;
            }
        }

        public async ValueTask DisposeAsync()
        {
            Task<byte[]?>? active;
            lock (gate) { disposed = true; active = pending; }
            if (active != null)
                try { await active.ConfigureAwait(false); }
                catch { /* Engine reports the original transport/deadline error. */ }
        }
    }
}

public sealed class PhysicalParameterReadInterlockException : IOException
{
    public PhysicalParameterReadInterlockException(string message) : base(message) { }
}

public interface IPhysicalParameterReadEvidence
{
    string? RawSentHex { get; }
    string? RawReceivedHex { get; }
    string Outcome { get; }
}

public sealed class PhysicalParameterReadException : IOException, IPhysicalParameterReadEvidence
{
    public string? RawSentHex { get; }
    public string? RawReceivedHex { get; }
    public string Outcome { get; }

    public PhysicalParameterReadException(string message, string outcome,
        string? rawSentHex, string? rawReceivedHex, Exception? inner = null)
        : base(message, inner)
    {
        Outcome = outcome;
        RawSentHex = rawSentHex;
        RawReceivedHex = rawReceivedHex;
    }
}

public sealed class PhysicalParameterReadTimeoutException : TimeoutException, IPhysicalParameterReadEvidence
{
    public string? RawSentHex { get; }
    public string? RawReceivedHex { get; }
    public string Outcome => "TIMEOUT; RETRY UNSAFE";

    public PhysicalParameterReadTimeoutException(string message,
        string? rawSentHex, string? rawReceivedHex) : base(message)
    {
        RawSentHex = rawSentHex;
        RawReceivedHex = rawReceivedHex;
    }
}

internal sealed class PhysicalReadInterlock
{
    private string? reason;
    public bool IsPoisoned => Volatile.Read(ref reason) != null;

    public void Poison(string message) =>
        Interlocked.CompareExchange(ref reason, message, null);

    public void DemandHealthy()
    {
        string? fault = Volatile.Read(ref reason);
        if (fault != null)
            throw new PhysicalParameterReadInterlockException(
                "Fiziksel okuma bu süreçte kilitlendi; cihazı yeniden bağlayıp uygulamayı yeniden başlatın. " + fault);
    }
}

internal interface IVerifiedWinMmReader
{
    ProbeInfo Probe();
    ToneForgeReadResult Read(string key, int timeoutMilliseconds);
}

internal sealed class VerifiedWinMmReader : IVerifiedWinMmReader
{
    public ProbeInfo Probe() => new HardwareKatanaAdapter().Probe();

    internal static string? ResearchCandidateKey(string key) => key switch
    {
        "NoiseSuppressorOn" => "NS1_ON_OFF",
        "NoiseSuppressorThreshold" => "NS1_THRESHOLD",
        "SignalChainPattern" => "CHAIN_PATTERN",
        "ReverbLevel" => "REVERB_EFFECT_LEVEL",
        "EqLowGain" => "EQ_LOW_GAIN",
        "Fx1PhaserRate" => "MOD_PHASER_RATE",
        "DelayTime" => "DELAY_TIME",
        "DelayFeedback" => "DELAY_FEEDBACK",
        "Fx1PhaserDepth" => "MOD_PHASER_DEPTH",
        _ => null
    };

    public ToneForgeReadResult Read(string key, int timeoutMilliseconds)
    {
        string? researchKey = ResearchCandidateKey(key);
        if (researchKey != null)
            return ToneForgeMidiRead.ReadPhase4PassiveCandidate(researchKey, timeoutMilliseconds);
        return key switch
        {
            "AmpType" => ToneForgeMidiRead.ReadAmpType(timeoutMilliseconds),
            "PanelGain" => ToneForgeMidiRead.ReadGainPanel(timeoutMilliseconds),
            "TemporaryGain" => ToneForgeMidiRead.ReadGainTemporary(timeoutMilliseconds),
            "Volume" or "Bass" or "Middle" or "Treble" or "Presence" or
            "BoosterMod" or "DelayFx" or "Reverb" =>
                ToneForgeMidiRead.ReadKnownPanel(key, timeoutMilliseconds),
            _ => throw new UnauthorizedAccessException(
                "Doğrulanmamış parametrenin WinMM RQ1 yolu yok.")
        };
    }
}
