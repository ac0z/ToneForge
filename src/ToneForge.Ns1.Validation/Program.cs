// Donanımsız NS1 deneyi: gerçek WinMM portunu asla açmaz.
using System.IO;
using ToneForge.Gain;
using ToneForge.Ns1;
using ToneForge.Protocol;
using static NsFrames;

int checks = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAILED: " + name);
    checks++;
    Console.WriteLine("PASS " + name);
}

// Exact serial frames are asserted independently of the transport's state machine.
byte[] rq = RolandSysEx.CreateRequest(0, new byte[] { 0, 0, 0, 0x33 },
    new byte[] { 0x60, 0, 6, 0x64 }, new byte[] { 0, 0, 0, 1 });
Check(OfflineNsTransport.Hex(rq) == ThresholdRequest &&
    RolandSysEx.Checksum(rq, 8, 8) == rq[16], "NS1 Threshold exact RQ1 ve checksum");
Check(OfflineNsTransport.Hex(GainController.CreateSingleByteDataSet(0,
    new byte[] { 0, 0, 0, 0x33 }, new byte[] { 0x60, 0, 6, 0x64 }, 48)) == Change48,
    "NS1 48 exact DT1 ve checksum");
Check(OfflineNsTransport.Hex(GainController.CreateSingleByteDataSet(0,
    new byte[] { 0, 0, 0, 0x33 }, new byte[] { 0x60, 0, 6, 0x64 }, 47)) == Restore47,
    "NS1 47 exact DT1 ve checksum");
byte[] expectedReply = GainController.CreateSingleByteDataSet(0,
    new byte[] { 0, 0, 0, 0x33 }, new byte[] { 0x60, 0, 6, 0x64 }, 47);
byte[] unexpectedReply = GainController.CreateSingleByteDataSet(0,
    new byte[] { 0, 0, 0, 0x33 }, new byte[] { 0x60, 0, 6, 0x65 }, 47);
Check(ToneForgeMidiRead.ClassifyReadResponse(rq, expectedReply, true) ==
    ToneForgeResponseDisposition.Matched,
    "NS1 sıkı okuyucu eşleşen ilk yanıtı kabul eder");
Check(ToneForgeMidiRead.ClassifyReadResponse(rq, unexpectedReply, true) ==
    ToneForgeResponseDisposition.RejectedUnexpected,
    "NS1 sıkı okuyucu ilk beklenmeyen SysEx'te durur");
Check(ToneForgeMidiRead.ClassifyReadResponse(rq, unexpectedReply, false) ==
    ToneForgeResponseDisposition.Ignored,
    "önceki salt okunur araştırma davranışı korunur");
Check(ToneForgeMidiNs1Transport.IsAllowedRequest(rq) &&
    ToneForgeMidiNs1Transport.IsAllowedRequest(Ns1ThresholdProtocol.OnOffRequest()) &&
    ToneForgeMidiNs1Transport.IsAllowedDataSet(Ns1ThresholdProtocol.ThresholdDataSet(47)) &&
    ToneForgeMidiNs1Transport.IsAllowedDataSet(Ns1ThresholdProtocol.ThresholdDataSet(48)),
    "gerçek taşıyıcı yalnız iki RQ1 ve iki DT1 çerçevesini kabul eder");
Check(!ToneForgeMidiNs1Transport.IsAllowedRequest(null!) &&
    !ToneForgeMidiNs1Transport.IsAllowedDataSet(null!),
    "boş SysEx çerçevesi izin listesini geçemez");
foreach (byte[] mutation in Mutations(rq, 11, 0x65, 16))
    Check(!ToneForgeMidiNs1Transport.IsAllowedRequest(mutation),
        "bilinmeyen adres / bozuk RQ1 checksum MIDI öncesi reddedilir");
byte[] wrongModel = (byte[])rq.Clone(); wrongModel[6] = 0x34;
Check(!ToneForgeMidiNs1Transport.IsAllowedRequest(wrongModel),
    "yanlış model RQ1 reddedilir");
byte[] wrongDevice = (byte[])rq.Clone(); wrongDevice[2] = 1;
Check(!ToneForgeMidiNs1Transport.IsAllowedRequest(wrongDevice),
    "yanlış cihaz RQ1 reddedilir");
foreach (int data in new[] { 0, 46, 49, 100, 127 })
{
    byte[] other = GainController.CreateSingleByteDataSet(0,
        new byte[] { 0, 0, 0, 0x33 }, new byte[] { 0x60, 0, 6, 0x64 }, (byte)data);
    Check(!ToneForgeMidiNs1Transport.IsAllowedDataSet(other),
        $"gerçek taşıyıcı NS1 değeri {data} DT1 reddeder");
}
byte[] otherAddress = GainController.CreateSingleByteDataSet(0,
    new byte[] { 0, 0, 0, 0x33 }, new byte[] { 0x60, 0, 6, 0x65 }, 48);
Check(!ToneForgeMidiNs1Transport.IsAllowedDataSet(otherAddress),
    "NS1 komşu adrese DT1 reddedilir");
byte[] badDt1 = Ns1ThresholdProtocol.ThresholdDataSet(48);
badDt1[13] = (byte)((badDt1[13] + 1) & 0x7F);
Check(!ToneForgeMidiNs1Transport.IsAllowedDataSet(badDt1),
    "bozuk DT1 checksum reddedilir");
byte[] badDt1Model = Ns1ThresholdProtocol.ThresholdDataSet(48);
badDt1Model[6] = 0x34;
Check(!ToneForgeMidiNs1Transport.IsAllowedDataSet(badDt1Model),
    "yanlış model DT1 reddedilir");
byte[] badDt1Device = Ns1ThresholdProtocol.ThresholdDataSet(48);
badDt1Device[2] = 1;
Check(!ToneForgeMidiNs1Transport.IsAllowedDataSet(badDt1Device),
    "yanlış cihaz DT1 reddedilir");
foreach (byte disallowed in new byte[] { 0, 46, 49, 127 })
{
    bool rejected = false;
    try { Ns1ThresholdProtocol.ThresholdDataSet(disallowed); }
    catch (ArgumentOutOfRangeException) { rejected = true; }
    Check(rejected, $"protokol üreticisi izin dışı {disallowed} değerini reddeder");
}

{
    var midi = new OfflineNsTransport();
    var journal = new OfflineNsJournal();
    midi.Journal = journal;
    var controller = new Ns1ThresholdController(midi, journal);
    Check(controller.ReadOnOff(1000) == 1 && controller.ReadThreshold(1000) == 47 &&
        midi.SendCount == 0, "salt okunur ON ve Threshold sorgusu DT1 göndermez");
    var result = controller.Execute(1000);
    Check(result.IsRestored && result.OriginalValue == 47 &&
        result.ChangedReadback == 48 && result.RestoredReadback == 47,
        "47→48→47 bağımsız geri okumayla tamamlandı");
    Check(midi.SendCount == 2 && midi.Sent.SequenceEqual(new[] { Change48, Restore47 }) &&
        midi.WorkingThreshold == 47 && midi.StoredPresetThreshold == 47,
        "yalnız iki izinli geçici DT1; sanal preset modeli korunur");
    Check(journal.Begun && journal.SaveCount > 0 && midi.FirstSendAfterJournalBegin &&
        result.JournalPath != null, "ilk DT1 öncesi kalıcı günlük kapısı");
    Check(!controller.WriteLockedOut, "doğrulanmış geri yükleme kilit bırakmaz");
    // A second controller models a separate session without another experimental write.
    var after = new Ns1ThresholdController(midi, new OfflineNsJournal());
    Check(after.ReadThreshold(1000) == 47 && midi.SendCount == 2,
        "ayrı oturumda 47 salt okunur kontrolü");
}

{
    // The production simulator has a distinct working value and stored-preset
    // model. This checks code behavior, not the real amplifier's persistence.
    var simulated = new SimulatedNs1Transport();
    var result = new Ns1ThresholdController(simulated, new OfflineNsJournal()).Execute(1000);
    Check(result.IsRestored && simulated.WorkingThreshold == 47 &&
        simulated.StoredPresetThreshold == 47 && simulated.SendCount == 2,
        "üretim simülatörü 47→48→47 ve sanal preset ayrımı");
    Check(simulated.SentFrames.Select(OfflineNsTransport.Hex).SequenceEqual(
        new[] { Change48, Restore47 }), "üretim simülatörü yalnız beklenen iki DT1 aldı");
}

{
    var simulated = new SimulatedNs1Transport();
    simulated.EnqueueRequestFault(Ns1SimRequestFault.Timeout);
    var result = new Ns1ThresholdController(simulated, new OfflineNsJournal()).Execute(1000);
    Check(!result.IsRestored && simulated.SendCount == 0,
        "üretim simülatörü ön RQ1 timeout sonrası DT1 göndermez");
}

{
    var simulated = new SimulatedNs1Transport();
    simulated.EnqueueSendFault(Ns1SimSendFault.Ignore);
    var controller = new Ns1ThresholdController(simulated, new OfflineNsJournal());
    var result = controller.Execute(1000);
    Check(!result.IsRestored && simulated.SendCount == 1 && controller.WriteLockedOut,
        "üretim simülatörü cihazın yok saydığı değişimi başarı saymaz");
}

{
    string folder = Path.Combine(Path.GetTempPath(),
        "ToneForge-Ns1Validation-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    try
    {
        var fileJournal = new FileNs1ThresholdJournal(folder);
        var midi = new OfflineNsTransport();
        var controller = new Ns1ThresholdController(midi, fileJournal);
        var result = controller.Execute(1000);
        Check(result.IsRestored && result.JournalPath != null &&
            File.Exists(result.JournalPath),
            "gerçek dosya günlüğü geri yükleme ve ham trafiği diske aldı");
        Check(FileNs1ThresholdJournal.FindUnresolved(folder) != null,
            "ayrı oturum kanıtı yokken yeni yazma kilidi sürer");
        var repeat = new Ns1ThresholdController(midi, new OfflineNsJournal());
        Check(repeat.ReadThreshold(1000) == 47,
            "ayrı controller oturumunda son 47 RQ1 değeri");
        fileJournal.ConfirmSeparateSessionReadback(result.JournalPath!, repeat.Traffic);
        Check(FileNs1ThresholdJournal.FindUnresolved(folder) == null,
            "tam ayrı oturum RQ1/DT1 kanıtı kilidi çözer");
        string interrupted = Path.Combine(folder, "ns1-interrupted.tmp");
        File.WriteAllText(interrupted, "pending");
        Check(FileNs1ThresholdJournal.FindUnresolved(folder) != null,
            "yarım kalan atomik günlük dosyası kilidi yeniden açar");
        File.Delete(interrupted);
        string json = File.ReadAllText(result.JournalPath!);
        File.WriteAllText(result.JournalPath!, json.Replace("\"Status\": \"Restored\"",
            "\"Status\": \"Prepared\"", StringComparison.Ordinal));
        Check(FileNs1ThresholdJournal.FindUnresolved(folder) != null,
            "bozulmuş çözülmüş günlük yeniden kilitlenir");
    }
    finally
    {
        foreach (string file in Directory.GetFiles(folder)) File.Delete(file);
        Directory.Delete(folder);
    }
}

foreach (int initial in new[] { 0, 46, 48, 49, 100, 127 })
{
    var midi = new OfflineNsTransport(initial);
    var controller = new Ns1ThresholdController(midi, new OfflineNsJournal());
    var result = controller.Execute(1000);
    Check(!result.IsRestored && midi.SendCount == 0,
        $"başlangıç değeri {initial} iken 48 yazımı reddedilir");
}

foreach (byte on in new byte[] { 0, 2 })
{
    var midi = new OfflineNsTransport(47, on);
    var result = new Ns1ThresholdController(midi, new OfflineNsJournal()).Execute(1000);
    Check(!result.IsRestored && midi.SendCount == 0,
        $"NS1 ON={on} iken hiçbir DT1 yok");
}

foreach (NsReplyFault fault in new[] { NsReplyFault.Timeout, NsReplyFault.Disconnect,
    NsReplyFault.WrongDevice, NsReplyFault.WrongModel, NsReplyFault.WrongAddress,
    NsReplyFault.WrongLength, NsReplyFault.BadChecksum, NsReplyFault.WrongValue })
{
    var midi = new OfflineNsTransport { Fault = fault, FaultAtSendCount = 0 };
    var result = new Ns1ThresholdController(midi, new OfflineNsJournal()).Execute(1000);
    Check(!result.IsRestored && midi.SendCount == 0,
        $"ilk sorguda {fault}: yazma öncesi dur");
}

foreach (NsReplyFault fault in new[] { NsReplyFault.Timeout, NsReplyFault.Disconnect,
    NsReplyFault.WrongDevice, NsReplyFault.WrongModel, NsReplyFault.WrongAddress,
    NsReplyFault.WrongLength, NsReplyFault.BadChecksum, NsReplyFault.WrongValue })
{
    var midi = new OfflineNsTransport { Fault = fault, FaultAtSendCount = 1 };
    var controller = new Ns1ThresholdController(midi, new OfflineNsJournal());
    var result = controller.Execute(1000);
    Check(!result.IsRestored && midi.SendCount == 1 && controller.WriteLockedOut,
        $"48 geri okumasında {fault}: yeni yazma ve başarı yok");
    var again = controller.Execute(1000);
    Check(!again.IsRestored && midi.SendCount == 1,
        $"48 belirsizliğinden sonra {fault}: kilit kalıcı");
}

{
    var midi = new OfflineNsTransport { Fault = NsReplyFault.BadChecksum,
        FaultAtSendCount = 1, FaultOnce = true };
    var controller = new Ns1ThresholdController(midi, new OfflineNsJournal());
    var result = controller.Execute(1000);
    Check(result.Status == "RecoveryRestored" && !result.IsRestored &&
        result.RestoredReadback == 47 && midi.WorkingThreshold == 47 &&
        midi.SendCount == 2 && controller.WriteLockedOut,
        "tek bozuk 48 yanıtından sonra temiz RQ1 çiftiyle yalnız güvenli geri yükleme; deney başarı değil");
    Check(midi.Sent.SequenceEqual(new[] { Change48, Restore47 }),
        "kurtarma yolu üçüncü veya başka adrese DT1 üretmez");
}

{
    var midi = new OfflineNsTransport { Fault = NsReplyFault.Timeout, FaultAtSendCount = 2 };
    var controller = new Ns1ThresholdController(midi, new OfflineNsJournal());
    var result = controller.Execute(1000);
    Check(!result.IsRestored && midi.SendCount == 2 && controller.WriteLockedOut,
        "geri yazma kabul edilse bile timeout başarı sayılmaz");
}

{
    var midi = new OfflineNsTransport { ThrowOnSendNumber = 1 };
    var controller = new Ns1ThresholdController(midi, new OfflineNsJournal());
    var result = controller.Execute(1000);
    Check(!result.IsRestored && midi.SendCount == 1 && controller.WriteLockedOut,
        "ilk DT1 bağlantı kopması kesin başarı sayılmaz");
}

{
    var midi = new OfflineNsTransport { ThrowOnSendNumber = 2 };
    var controller = new Ns1ThresholdController(midi, new OfflineNsJournal());
    var result = controller.Execute(1000);
    Check(!result.IsRestored && midi.SendCount == 2 && controller.WriteLockedOut &&
        midi.WorkingThreshold == 48,
        "geri yükleme gönderimi koparsa durum belirsiz ve kilitli");
}

{
    var midi = new OfflineNsTransport();
    var journal = new OfflineNsJournal { FailBegin = true };
    var result = new Ns1ThresholdController(midi, journal).Execute(1000);
    Check(!result.IsRestored && midi.SendCount == 0,
        "günlük başlangıç kaydı başarısızsa DT1 yok");
}

{
    var midi = new OfflineNsTransport();
    var journal = new OfflineNsJournal { FailSaveNumber = 1 };
    var controller = new Ns1ThresholdController(midi, journal);
    var result = controller.Execute(1000);
    Check(!result.IsRestored && midi.SendCount == 0 && controller.WriteLockedOut,
        "ilk DT1 niyeti fsync edilemezse fiziksel taşıyıcıya hiçbir yazı yok");
}

{
    var midi = new OfflineNsTransport();
    var journal = new OfflineNsJournal { FailSaveNumber = 2 };
    var controller = new Ns1ThresholdController(midi, journal);
    var result = controller.Execute(1000);
    Check(!result.IsRestored && midi.SendCount == 1 && controller.WriteLockedOut,
        "DT1 kabulünden sonra günlük hatası yeni yazmayı durdurur");
}

foreach (int timeout in new[] { 0, 499, 10001 })
{
    var midi = new OfflineNsTransport();
    var controller = new Ns1ThresholdController(midi, new OfflineNsJournal());
    try { controller.Execute(timeout); }
    catch (ArgumentOutOfRangeException)
    {
        Check(midi.RequestCount == 0 && midi.SendCount == 0,
            $"timeout sınırı {timeout} MIDI öncesi reddedildi");
        continue;
    }
    throw new Exception("FAILED: geçersiz timeout kabul edildi: " + timeout);
}

Console.WriteLine($"TOTAL: {checks} Phase 4.5 NS1 doğrulaması geçti; fiziksel MIDI erişimi yapılmadı.");

static IEnumerable<byte[]> Mutations(byte[] original, int addressIndex, byte otherAddress, int checksumIndex)
{
    byte[] other = (byte[])original.Clone();
    other[addressIndex] = otherAddress;
    other[checksumIndex] = RolandSysEx.Checksum(other, 8, 8);
    yield return other;
    other = (byte[])original.Clone();
    other[checksumIndex] = (byte)((other[checksumIndex] + 1) & 0x7F);
    yield return other;
}

static class NsFrames
{
    public const string OnRequest = "F0 41 00 00 00 00 33 11 60 00 06 63 00 00 00 01 36 F7";
    public const string ThresholdRequest = "F0 41 00 00 00 00 33 11 60 00 06 64 00 00 00 01 35 F7";
    public const string Change48 = "F0 41 00 00 00 00 33 12 60 00 06 64 30 06 F7";
    public const string Restore47 = "F0 41 00 00 00 00 33 12 60 00 06 64 2F 07 F7";
}

enum NsReplyFault { None, Timeout, Disconnect, WrongDevice, WrongModel, WrongAddress,
    WrongLength, BadChecksum, WrongValue }

sealed class OfflineNsJournal : INs1ThresholdJournal
{
    public bool Begun { get; private set; }
    public bool FailBegin { get; init; }
    public int FailSaveNumber { get; init; }
    public int SaveCount { get; private set; }
    public string Begin(Ns1ExperimentResult prepared)
    {
        if (FailBegin) throw new IOException("Sanal kalıcı günlük açılamadı");
        Begun = true;
        return "simulation-journal.json";
    }
    public void Save(string path, Ns1ExperimentResult current)
    {
        if (!Begun || path != "simulation-journal.json")
            throw new IOException("Geçersiz sanal günlük");
        SaveCount++;
        if (SaveCount == FailSaveNumber)
            throw new IOException("Sanal fsync başarısız");
    }
}

sealed class OfflineNsTransport : INs1ThresholdTransport
{
    private static readonly byte[] Model = { 0, 0, 0, 0x33 };
    private static readonly byte[] ThresholdAddress = { 0x60, 0, 6, 0x64 };
    private static readonly byte[] OnAddress = { 0x60, 0, 6, 0x63 };
    public int RequestCount { get; private set; }
    public int SendCount { get; private set; }
    public int WorkingThreshold { get; private set; }
    public int StoredPresetThreshold { get; }
    public byte OnOff { get; }
    public NsReplyFault Fault { get; init; }
    public int FaultAtSendCount { get; init; } = -1;
    public bool FaultOnce { get; init; }
    private bool faultConsumed;
    public int ThrowOnSendNumber { get; init; }
    public bool FirstSendAfterJournalBegin { get; private set; }
    public OfflineNsJournal? Journal { get; set; }
    public List<string> Sent { get; } = new();

    public OfflineNsTransport(int initialThreshold = 47, byte initialOnOff = 1)
    {
        WorkingThreshold = initialThreshold;
        StoredPresetThreshold = initialThreshold;
        OnOff = initialOnOff;
    }

    public byte[]? Request(byte[] request, int timeoutMilliseconds)
    {
        RequestCount++;
        string hex = Hex(request);
        if (hex != ThresholdRequest && hex != OnRequest)
            throw new InvalidDataException("NS1 dışı veya checksum hatalı RQ1: " + hex);
        NsReplyFault fault = FaultAtSendCount == SendCount && (!FaultOnce || !faultConsumed)
            ? Fault : NsReplyFault.None;
        if (fault != NsReplyFault.None) faultConsumed = true;
        if (fault == NsReplyFault.Disconnect) throw new IOException("Sanal bağlantı kesildi");
        if (fault == NsReplyFault.Timeout) return null;
        bool threshold = hex == ThresholdRequest;
        byte data = threshold ? (byte)WorkingThreshold : OnOff;
        if (fault == NsReplyFault.WrongValue) data = threshold ? (byte)49 : (byte)2;
        byte[] reply = GainController.CreateSingleByteDataSet(0, Model,
            threshold ? ThresholdAddress : OnAddress, data);
        switch (fault)
        {
            case NsReplyFault.WrongDevice: reply[2] = 1; break;
            case NsReplyFault.WrongModel: reply[6] = 0x34; break;
            case NsReplyFault.WrongAddress: reply[11] = 0x65;
                reply[13] = RolandSysEx.Checksum(reply, 8, 5); break;
            case NsReplyFault.WrongLength:
                byte[] longer = new byte[16];
                Buffer.BlockCopy(reply, 0, longer, 0, 13);
                longer[13] = 0;
                longer[14] = RolandSysEx.Checksum(longer, 8, 6);
                longer[15] = 0xF7;
                return longer;
            case NsReplyFault.BadChecksum: reply[13] = (byte)((reply[13] + 1) & 0x7F); break;
        }
        return reply;
    }

    public void Send(byte[] message, int timeoutMilliseconds)
    {
        SendCount++;
        string hex = Hex(message);
        Sent.Add(hex);
        if (hex != Change48 && hex != Restore47)
            throw new InvalidDataException("NS1 47/48 dışı DT1: " + hex);
        if (SendCount == 1) FirstSendAfterJournalBegin = Journal?.Begun == true;
        if (ThrowOnSendNumber == SendCount) throw new IOException("Sanal bağlantı kesildi");
        WorkingThreshold = hex == Change48 ? 48 : 47;
    }

    public static string Hex(byte[] value) => BitConverter.ToString(value).Replace('-', ' ');
}
