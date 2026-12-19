using ToneForge.PassiveReadProbe;
using ToneForge.AppCore;

int checks = 0;
void Check(bool condition, string label)
{
    if (!condition) throw new Exception("FAILED: " + label);
    checks++;
    Console.WriteLine("PASS " + label);
}

var expected = new (string Key, string Address, int Length, string Request, int RawValue, string RawData)[] {
    ("NS1_ON_OFF", "60 00 06 63", 1, "F0 41 00 00 00 00 33 11 60 00 06 63 00 00 00 01 36 F7", 1, "01"),
    ("NS1_THRESHOLD", "60 00 06 64", 1, "F0 41 00 00 00 00 33 11 60 00 06 64 00 00 00 01 35 F7", 47, "2F"),
    ("CHAIN_PATTERN", "60 00 12 00", 1, "F0 41 00 00 00 00 33 11 60 00 12 00 00 00 00 01 0D F7", 0, "00"),
    ("REVERB_EFFECT_LEVEL", "60 00 06 18", 1, "F0 41 00 00 00 00 33 11 60 00 06 18 00 00 00 01 01 F7", 0, "00"),
    ("EQ_LOW_GAIN", "60 00 01 32", 1, "F0 41 00 00 00 00 33 11 60 00 01 32 00 00 00 01 6C F7", 20, "14"),
    ("MOD_PHASER_RATE", "60 00 02 76", 1, "F0 41 00 00 00 00 33 11 60 00 02 76 00 00 00 01 27 F7", 80, "50"),
    ("DELAY_TIME", "60 00 05 62", 2, "F0 41 00 00 00 00 33 11 60 00 05 62 00 00 00 02 37 F7", 342, "02 56"),
    ("DELAY_FEEDBACK", "60 00 05 64", 1, "F0 41 00 00 00 00 33 11 60 00 05 64 00 00 00 01 36 F7", 35, "23"),
    ("MOD_PHASER_DEPTH", "60 00 02 77", 1, "F0 41 00 00 00 00 33 11 60 00 02 77 00 00 00 01 26 F7", 40, "28")
};

var allowed = PassiveCandidateProbe.Allowlist;
Check(allowed.Count == expected.Length && allowed.Select(c => c.Key).SequenceEqual(expected.Select(e => e.Key)),
    "dokuz tam adresli açık salt okunur izin listesi");
Check(ParameterCatalog.Readable.Count == 11 &&
      !ParameterCatalog.Readable.Any(p => allowed.Any(c => c.Key == p.Key)),
    "mevcut 11 doğrulanmış adres listesi genişlemedi");

foreach (var row in expected)
{
    var candidate = PassiveCandidateProbe.Resolve(row.Key);
    Check(candidate.AddressHex == row.Address && candidate.Length == row.Length,
        row.Key + " adres/boyut");
    Check(PassiveCandidateProbe.Hex(candidate.CreateRequest()) == row.Request,
        row.Key + " RQ1/checksum");
    var sim = new SimulatedCandidateTransport();
    CandidateProbeRun result = PassiveCandidateProbe.Run(new[] { row.Key }, sim, 2000, true);
    CandidateProbeEntry entry = result.Entries.Single();
    Check(result.Success && result.ReadOnly && result.IsSimulation && sim.RequestCount == 1 &&
          entry.Success && entry.RawValue == row.RawValue && entry.RawDataHex == row.RawData &&
          entry.RequestHex.Split(' ')[7] == "11" && entry.ResponseHex?.Split(' ')[7] == "12",
        row.Key + " tekil sanal RQ1/DT1 ve değer çözümleme");
}

var noTransport = new SimulatedCandidateTransport();
try
{
    PassiveCandidateProbe.Run(new[] { "NO_SUCH_ADDRESS" }, noTransport, 2000, true);
    throw new Exception("Unknown key accepted");
}
catch (ArgumentException) { Check(noTransport.RequestCount == 0, "bilinmeyen adres MIDI öncesi reddedildi"); }

try
{
    PassiveCandidateProbe.Run(new[] { "NS1_ON_OFF", "DELAY_TIME" }, noTransport, 2000, true);
    throw new Exception("Multiple keys accepted");
}
catch (ArgumentException) { Check(noTransport.RequestCount == 0, "bir çağrıda ikinci adres reddedildi"); }

foreach (string key in new[] { "NS1_ON_OFF", "DELAY_TIME" })
{
    foreach (CandidateSimFault fault in new[] {
        CandidateSimFault.Timeout, CandidateSimFault.Disconnect,
        CandidateSimFault.WrongDevice, CandidateSimFault.WrongModel,
        CandidateSimFault.WrongAddress, CandidateSimFault.WrongLength,
        CandidateSimFault.CorruptChecksum, CandidateSimFault.DifferentRequest })
    {
        var broken = new SimulatedCandidateTransport();
        broken.EnqueueFault(fault);
        CandidateProbeRun failure = PassiveCandidateProbe.Run(new[] { key }, broken, 2000, true);
        Check(!failure.Success && failure.StoppedAfterError && failure.Entries.Count == 1 &&
            broken.RequestCount == 1 && !failure.Entries[0].Success,
            key + " hatalı yanıt/kopma sonrası dur: " + fault);
    }
}

foreach (int timeout in new[] { 0, 499, 10001 })
{
    var fake = new SimulatedCandidateTransport();
    try
    {
        PassiveCandidateProbe.Run(new[] { "NS1_ON_OFF" }, fake, timeout, true);
        throw new Exception("Timeout bound accepted: " + timeout);
    }
    catch (ArgumentOutOfRangeException)
    {
        Check(fake.RequestCount == 0, "timeout sınırı " + timeout);
    }
}

Console.WriteLine($"{checks} Phase 4 salt okunur probe doğrulaması geçti; fiziksel MIDI erişimi yapılmadı.");
