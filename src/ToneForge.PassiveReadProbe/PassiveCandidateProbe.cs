using System.Diagnostics;
using ToneForge.Protocol;

namespace ToneForge.PassiveReadProbe;

public interface IReadOnlyCandidateTransport
{
    ToneForgeReadResult Request(ToneForgePassiveReadCandidate candidate, int timeoutMilliseconds);
}

public sealed class CandidateProbeEntry
{
    public string Key { get; init; } = "";
    public string AddressHex { get; init; } = "";
    public int Length { get; init; }
    public string Evidence { get; init; } = "";
    public DateTimeOffset StartedAtUtc { get; init; }
    public DateTimeOffset FinishedAtUtc { get; init; }
    public string RequestHex { get; init; } = "";
    public string? ResponseHex { get; init; }
    public string? RawDataHex { get; init; }
    public int? RawValue { get; init; }
    public bool Success { get; init; }
    public string? Error { get; init; }
}

public sealed class CandidateProbeRun
{
    public string Schema { get; init; } = "ToneForge.Phase4.PassiveCandidateRead.v1";
    public bool ReadOnly { get; init; } = true;
    public bool IsSimulation { get; init; }
    public string DeviceLabel { get; init; } = "KATANA-50 fiziksel etiket — kullanıcı teyidi";
    public string Firmware { get; init; } = "bilinmiyor";
    public IReadOnlyList<string> ExplicitAllowedKeys { get; init; } = Array.Empty<string>();
    public IReadOnlyList<CandidateProbeEntry> Entries { get; init; } = Array.Empty<CandidateProbeEntry>();
    public bool Success { get; init; }
    public bool StoppedAfterError { get; init; }
    public DateTimeOffset StartedAtUtc { get; init; }
    public DateTimeOffset FinishedAtUtc { get; init; }
}

public static class PassiveCandidateProbe
{
    public static IReadOnlyList<ToneForgePassiveReadCandidate> Allowlist =>
        ToneForgeMidiRead.Phase4PassiveCandidates;

    public static ToneForgePassiveReadCandidate Resolve(string key) =>
        Allowlist.SingleOrDefault(c => string.Equals(c.Key, key, StringComparison.Ordinal)) ??
        throw new ArgumentException("Adres Phase 4 salt okunur aday izin listesinde değil: " + key,
            nameof(key));

    public static CandidateProbeRun Run(IReadOnlyList<string> explicitKeys,
        IReadOnlyCandidateTransport transport, int timeoutMilliseconds, bool isSimulation)
    {
        ArgumentNullException.ThrowIfNull(explicitKeys);
        ArgumentNullException.ThrowIfNull(transport);
        if (explicitKeys.Count != 1)
            throw new ArgumentException("Tek bir açık --allow anahtarı gerekli.", nameof(explicitKeys));
        if (timeoutMilliseconds is < 500 or > 10_000)
            throw new ArgumentOutOfRangeException(nameof(timeoutMilliseconds));
        ToneForgePassiveReadCandidate[] candidates = explicitKeys.Select(Resolve).ToArray();

        DateTimeOffset start = DateTimeOffset.UtcNow;
        var entries = new List<CandidateProbeEntry>();
        foreach (ToneForgePassiveReadCandidate candidate in candidates)
        {
            byte[] request = candidate.CreateRequest();
            if (request.Length != 18 || request[7] != 0x11)
                throw new InvalidOperationException("Yalnız RQ1 istek çerçevesi kabul edilir.");
            DateTimeOffset started = DateTimeOffset.UtcNow;
            string requestHex = Hex(request);
            string? responseHex = null;
            string? rawDataHex = null;
            int? value = null;
            string? error = null;
            try
            {
                ToneForgeReadResult result = transport.Request(candidate, timeoutMilliseconds);
                if (result == null) throw new InvalidDataException("MIDI taşıyıcısı sonuç döndürmedi.");
                responseHex = result.ReceivedHex;
                byte[] actualRequest = ParseHex(result.SentHex);
                if (!actualRequest.SequenceEqual(request))
                    throw new InvalidDataException("Taşıyıcının gönderdiği RQ1 izinli istekten farklı.");
                if (!string.IsNullOrWhiteSpace(result.Error))
                    throw new IOException("WinMM: " + result.Error);
                if (string.IsNullOrWhiteSpace(responseHex))
                    throw new TimeoutException("RQ1 yanıtı alınmadı.");
                byte[] response = ParseHex(responseHex);
                if (!RolandSysEx.TryMatchReadResponse(request, response,
                    out DataSetFrame? frame) || frame == null || frame.Data.Length != candidate.Length)
                    throw new InvalidDataException("DT1 yanıtının cihaz/model/adres/boyut/checksum eşleşmesi başarısız.");
                int decoded = Decode7BitValue(frame.Data);
                rawDataHex = Hex(frame.Data);
                if (!result.Matched || result.TimedOut || result.Value != decoded ||
                    !string.Equals(result.DataHex, rawDataHex, StringComparison.Ordinal))
                    throw new InvalidDataException("Taşıyıcı durumu çözülen DT1 yanıtıyla uyuşmuyor.");
                value = decoded;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
            }
            entries.Add(new CandidateProbeEntry {
                Key = candidate.Key, AddressHex = candidate.AddressHex,
                Length = candidate.Length, Evidence = candidate.Evidence,
                StartedAtUtc = started, FinishedAtUtc = DateTimeOffset.UtcNow,
                RequestHex = requestHex, ResponseHex = responseHex,
                RawDataHex = rawDataHex,
                RawValue = value, Success = error == null, Error = error
            });
            if (error != null) break;
        }
        return new CandidateProbeRun {
            IsSimulation = isSimulation,
            DeviceLabel = isSimulation ? "Sanal KATANA-50" :
                "KATANA-50 fiziksel etiket — kullanıcı teyidi",
            ExplicitAllowedKeys = explicitKeys.ToArray(), Entries = entries,
            Success = entries.Count == candidates.Length && entries.All(e => e.Success),
            StoppedAfterError = entries.Any(e => !e.Success),
            StartedAtUtc = start, FinishedAtUtc = DateTimeOffset.UtcNow
        };
    }

    public static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace('-', ' ');

    private static int Decode7BitValue(byte[] data)
    {
        int value = 0;
        foreach (byte part in data) value = (value << 7) | part;
        return value;
    }

    public static byte[] ParseHex(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<byte>();
        string[] tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return tokens.Select(token => Convert.ToByte(token, 16)).ToArray();
    }
}

public sealed class RealCandidateTransport : IReadOnlyCandidateTransport
{
    private const string ProcessMutexName = @"Local\ToneForge-Katana-Midi-Session";

    public ToneForgeReadResult Request(ToneForgePassiveReadCandidate candidate,
        int timeoutMilliseconds)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        // Acquire the same per-process transaction gate used by the desktop.
        using var mutex = new Mutex(false, ProcessMutexName);
        bool entered;
        try { entered = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { entered = true; }
        if (!entered) throw new IOException("TONEFORGE MIDI oturumu meşgul.");
        try
        {
            EnsureNoOtherMidiClient();
            return ToneForgeMidiRead.ReadPhase4PassiveCandidate(candidate.Key,
                timeoutMilliseconds);
        }
        finally { mutex.ReleaseMutex(); }
    }

    private static void EnsureNoOtherMidiClient()
    {
        foreach (string processName in new[] {
            "BOSS TONE STUDIO for KATANA", "ToneForge.Desktop", "ToneForge.HardwareProbe" })
        {
            Process[] processes = Process.GetProcessesByName(processName);
            try
            {
                if (processes.Length != 0)
                    throw new IOException(processName + " açık; MIDI port çakışması önlendi.");
            }
            finally { foreach (Process process in processes) process.Dispose(); }
        }
        // During development the WPF app can run under dotnet.exe, so its
        // executable name alone is not enough to detect an open window.
        foreach (Process process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.MainWindowTitle.StartsWith("TONEFORGE",
                        StringComparison.OrdinalIgnoreCase))
                        throw new IOException("TONEFORGE masaüstü arayüzü açık; MIDI port çakışması önlendi.");
                }
                catch (System.ComponentModel.Win32Exception) { /* Inaccessible unrelated process. */ }
                catch (InvalidOperationException) { /* Exited unrelated process. */ }
            }
        }
    }
}

public enum CandidateSimFault
{
    None, Timeout, Disconnect, WrongDevice, WrongModel, WrongAddress, WrongLength,
    CorruptChecksum, DifferentRequest
}

public sealed class SimulatedCandidateTransport : IReadOnlyCandidateTransport
{
    private readonly Queue<CandidateSimFault> faults = new();
    public int RequestCount { get; private set; }
    public void EnqueueFault(CandidateSimFault fault) => faults.Enqueue(fault);

    public ToneForgeReadResult Request(ToneForgePassiveReadCandidate candidate,
        int timeoutMilliseconds)
    {
        RequestCount++;
        CandidateSimFault fault = faults.Count == 0 ? CandidateSimFault.None : faults.Dequeue();
        if (fault == CandidateSimFault.Disconnect)
            throw new IOException("Sanal MIDI bağlantısı kesildi.");
        byte[] request = candidate.CreateRequest();
        if (fault == CandidateSimFault.DifferentRequest) request[11] ^= 1;
        if (fault == CandidateSimFault.Timeout)
            return new ToneForgeReadResult { SentHex = PassiveCandidateProbe.Hex(request),
                TimedOut = true, Matched = false };

        byte[] address = candidate.CreateRequest()[8..12];
        byte[] data = candidate.Key switch {
            "NS1_ON_OFF" => new byte[] { 1 },
            "NS1_THRESHOLD" => new byte[] { 0x2F },
            "CHAIN_PATTERN" => new byte[] { 0 },
            "REVERB_EFFECT_LEVEL" => new byte[] { 0 },
            "EQ_LOW_GAIN" => new byte[] { 0x14 },
            "MOD_PHASER_RATE" => new byte[] { 0x50 },
            "DELAY_TIME" => new byte[] { 0x02, 0x56 },
            "DELAY_FEEDBACK" => new byte[] { 0x23 },
            "MOD_PHASER_DEPTH" => new byte[] { 0x28 },
            _ => throw new ArgumentException("Bilinmeyen sanal aday: " + candidate.Key)
        };
        byte device = fault == CandidateSimFault.WrongDevice ? (byte)1 : (byte)0;
        byte[] model = { 0, 0, 0, fault == CandidateSimFault.WrongModel ? (byte)0x34 : (byte)0x33 };
        if (fault == CandidateSimFault.WrongAddress) address[3]++;
        if (fault == CandidateSimFault.WrongLength)
            data = data.Length == 1 ? new byte[] { data[0], 0 } : new byte[] { data[0] };
        byte[] response = new byte[14 + data.Length];
        response[0] = 0xF0; response[1] = 0x41; response[2] = device;
        Array.Copy(model, 0, response, 3, 4); response[7] = 0x12;
        Array.Copy(address, 0, response, 8, 4);
        Array.Copy(data, 0, response, 12, data.Length);
        response[^2] = RolandSysEx.Checksum(response, 8, 4 + data.Length);
        response[^1] = 0xF7;
        if (fault == CandidateSimFault.CorruptChecksum)
            response[^2] = (byte)((response[^2] + 1) & 0x7F);
        return new ToneForgeReadResult {
            SentHex = PassiveCandidateProbe.Hex(request),
            ReceivedHex = PassiveCandidateProbe.Hex(response),
            Matched = true, TimedOut = false,
            DataHex = PassiveCandidateProbe.Hex(data),
            Value = data.Aggregate(0, (value, part) => (value << 7) | part)
        };
    }
}
