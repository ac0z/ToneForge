using System.Text;
using System.Text.Json.Nodes;
using ToneForge.AppCore;

int passed = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAIL " + name);
    Console.WriteLine("PASS " + name);
    passed++;
}
void Throws<T>(Action action, string name) where T : Exception
{
    try { action(); }
    catch (T) { Check(true, name); return; }
    throw new Exception("FAIL " + name);
}

string raw = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
    "data", "phase4-effect-catalog.json"), Encoding.UTF8);
EffectCapabilityRegistry Parse(string json) =>
    EffectCapabilityRegistry.Read(new MemoryStream(Encoding.UTF8.GetBytes(json)));

EffectCapabilityRegistry registry = Parse(raw);
Check(registry.Entries.Count == 74, "Katalog 74 algoritma ailesini yükler");
Check(registry.Entries.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() == 74,
    "Efekt kimlikleri benzersizdir");
Check(registry.Entries.All(x => x.Status == EffectSupportStatus.HardwareCandidate &&
    x.ExecutionEnvironment == EffectExecutionEnvironment.HardwareKatanaDsp &&
    !x.IsAvailableOnConnectedHardware && !x.WriteAllowed && x.SelectionCode == null),
    "Statik kayıtlar canlı donanım yetkisine dönüşmez");
Check(registry.Entries.All(x => x.Parameters.Count > 0 && x.Evidence.Count > 0 &&
    x.Dependencies.Count > 0 && x.ModelLimitations.Count > 0),
    "Her aile kanıt, bağımlılık ve model sınırını taşır");
Check(registry.Entries.SelectMany(x => x.Parameters).All(x =>
    !x.WriteAllowed && x.DataLength is >= 1 and <= 4 && x.RangeNote.Length > 0),
    "Parametre adaylarında yazma ve uydurulmuş aralık yoktur");
Check(registry.Find("fx1-phaser")?.SelectorAddressHex == "60 00 01 41" &&
    registry.Find("fx2-phaser")?.SelectorAddressHex == "60 00 03 4D",
    "FX1 ve FX2 seçici adresleri ayrı tutulur");
Check(registry.Find("ns1")?.Parameters.Any(x => x.Name == "NS1: THRESHOLD" &&
    x.AddressHex == "60 00 06 64") == true,
    "NS1 Threshold statik kayıt olarak görünür");
Check(registry.ResolveOrUnknown("unknown-algorithm").Status ==
    EffectSupportStatus.UnsupportedUnknown,
    "Bilinmeyen etki açıkça desteklenmeyen/bilinmeyen durumundadır");
Check(registry.Find("unknown-algorithm") == null,
    "Bilinmeyen etki katalogda kendiliğinden oluşturulmaz");

EffectCapabilityRegistry withSoftware = registry.WithSoftwarePlan(
    "software-chorus-prototype", "Chorus taslağı", "modulation", "Phase 5 mimari taslağı");
EffectCapability? softwareEffect = withSoftware.Find("software-chorus-prototype");
Check(withSoftware.Entries.Count == 75 && registry.Entries.Count == 74 &&
    softwareEffect?.Status == EffectSupportStatus.SoftwareDspPlanned &&
    softwareEffect.ExecutionEnvironment == EffectExecutionEnvironment.SoftwareToneForgeDsp &&
    softwareEffect.SelectorAddressHex == null && softwareEffect.Parameters.Count == 0 &&
    !softwareEffect.WriteAllowed,
    "Yazılım DSP planı donanım adresi ve çalışır efekt yaratmaz");
Throws<InvalidOperationException>(() => registry.WithSoftwarePlan(
    "ns1", "Çakışma", "modulation", "taslak"),
    "Yazılım planı donanım kimliğinin üzerine yazamaz");
Throws<ArgumentException>(() => registry.WithSoftwarePlan(
    "x", " ", "modulation", "taslak"),
    "Boş yazılım planı reddedilir");
EffectCapabilityRegistry withOfflineGate = registry.WithOfflineSoftwareEffect(
    "toneforge-noise-gate", "Noise Gate", "dynamics-filter", "DSP blok/WAV doğrulaması");
var offlineGate = withOfflineGate.Find("toneforge-noise-gate");
Check(offlineGate?.Status == EffectSupportStatus.SoftwareDspOfflineVerified &&
    offlineGate.ExecutionEnvironment == EffectExecutionEnvironment.SoftwareToneForgeDsp &&
    !offlineGate.WriteAllowed && offlineGate.SelectorAddressHex == null,
    "Çalışan çevrim dışı efekt fiziksel yetki kazanmaz");
var offlineGateBoard = new PedalboardDraft(withOfflineGate);
Check(offlineGateBoard.CanAssign(EffectExecutionEnvironment.SoftwareToneForgeDsp,
    PedalboardSlotKind.NoiseSuppressor, "toneforge-noise-gate") &&
    !offlineGateBoard.CanAssign(EffectExecutionEnvironment.SoftwareToneForgeDsp,
        PedalboardSlotKind.Modulation, "toneforge-noise-gate"),
    "Yazılım Noise Gate kendi NS slotuna atanır");
offlineGateBoard.Assign(EffectExecutionEnvironment.SoftwareToneForgeDsp,
    PedalboardSlotKind.NoiseSuppressor, "toneforge-noise-gate");
Check(offlineGateBoard.Warnings.Any(text => text.Contains("canlı ses çıkışı kapalıdır")),
    "Çevrim dışı DSP canlı rota diye gösterilmez");

JsonObject CloneRoot() => (JsonObject)JsonNode.Parse(raw)!.DeepClone();
void Invalid(Action<JsonObject> edit, string name)
{
    JsonObject root = CloneRoot();
    edit(root);
    Throws<InvalidDataException>(() => Parse(root.ToJsonString()), name);
}
Invalid(root => root["schemaVersion"] = 2, "Bilinmeyen katalog şeması reddedilir");
Invalid(root => ((JsonObject)((JsonArray)root["effects"]!)[0]!)["writeAllowed"] = true,
    "Efekt düzeyinde yazma bayrağı reddedilir");
Invalid(root => ((JsonObject)((JsonArray)root["effects"]!)[0]!)["verificationStatus"] = "verified",
    "Statik verinin kendini doğrulanmış ilan etmesi reddedilir");
Invalid(root => ((JsonObject)((JsonArray)root["effects"]!)[0]!)["selectionCode"] = 19,
    "Kanıtsız tür kodu reddedilir");
Invalid(root => ((JsonObject)((JsonArray)((JsonObject)((JsonArray)root["effects"]!)[0]!)["parameters"]!)[0]!)["writeAllowed"] = true,
    "Parametre düzeyinde yazma bayrağı reddedilir");
Invalid(root => ((JsonObject)((JsonArray)((JsonObject)((JsonArray)root["effects"]!)[0]!)["parameters"]!)[0]!)["address"] = "60 00 01 FF",
    "7-bit dışı SysEx adresi reddedilir");
Invalid(root => ((JsonArray)root["effects"]!).Add(((JsonArray)root["effects"]!)[0]!.DeepClone()),
    "Yinelenmiş efekt kimliği reddedilir");

var board = new PedalboardDraft(withSoftware);
Check(board.HardwareEntries.Count == 7 && board.SoftwareEntries.Count == 7 &&
    board.HardwareEntries.All(x => x.IsDraftOnly && x.EffectId == null) &&
    board.SoftwareEntries.All(x => x.IsDraftOnly && x.EffectId == null),
    "Donanım ve yazılım taslakları ayrı yedişer slotla başlar");
Check(board.CanAssign(EffectExecutionEnvironment.HardwareKatanaDsp,
    PedalboardSlotKind.NoiseSuppressor, "ns1") &&
    !board.CanAssign(EffectExecutionEnvironment.SoftwareToneForgeDsp,
        PedalboardSlotKind.NoiseSuppressor, "ns1") &&
    !board.CanAssign(EffectExecutionEnvironment.HardwareKatanaDsp,
        PedalboardSlotKind.Amp, "fx1-phaser"),
    "CanAssign aynı slot ve kaynak kurallarını salt okunur denetler");
Check(board.HardwareEntries.All(x => x.EffectId == null) &&
    board.SoftwareEntries.All(x => x.EffectId == null),
    "CanAssign taslak durumunu değiştirmez");
board.Assign(EffectExecutionEnvironment.HardwareKatanaDsp,
    PedalboardSlotKind.Booster, "od-ds");
board.Assign(EffectExecutionEnvironment.HardwareKatanaDsp,
    PedalboardSlotKind.Modulation, "fx1-phaser");
board.Assign(EffectExecutionEnvironment.HardwareKatanaDsp,
    PedalboardSlotKind.Delay, "delay");
board.Assign(EffectExecutionEnvironment.HardwareKatanaDsp,
    PedalboardSlotKind.Reverb, "reverb");
board.Assign(EffectExecutionEnvironment.HardwareKatanaDsp,
    PedalboardSlotKind.NoiseSuppressor, "ns1");
board.Assign(EffectExecutionEnvironment.HardwareKatanaDsp,
    PedalboardSlotKind.Eq, "fx1-graphic-eq");
board.Assign(EffectExecutionEnvironment.SoftwareToneForgeDsp,
    PedalboardSlotKind.Modulation, "software-chorus-prototype");
Check(board.HardwareEntries.First(x => x.Kind == PedalboardSlotKind.Modulation).SupportStatus ==
    EffectSupportStatus.HardwareCandidate &&
    board.SoftwareEntries.First(x => x.Kind == PedalboardSlotKind.Modulation).SupportStatus ==
    EffectSupportStatus.SoftwareDspPlanned && board.Warnings.Count >= 2,
    "Atamalar aday/plan etiketini korur ve uyarı üretir");
PedalboardSnapshot saved = board.Snapshot();
board.Move(EffectExecutionEnvironment.HardwareKatanaDsp, PedalboardSlotKind.Reverb, 1);
Check(board.HardwareEntries[1].Kind == PedalboardSlotKind.Reverb &&
    board.SoftwareEntries[1].Kind == PedalboardSlotKind.Booster,
    "Taslak sıralama yalnız seçilen zinciri değiştirir");
board.Clear(EffectExecutionEnvironment.HardwareKatanaDsp, PedalboardSlotKind.Booster);
board.Restore(saved);
Check(board.HardwareEntries[1].Kind == PedalboardSlotKind.Booster &&
    board.HardwareEntries[1].EffectId == "od-ds" &&
    board.SoftwareEntries[2].EffectId == "software-chorus-prototype",
    "Anlık görüntü sıralamayı ve iki zincir atamasını geri yükler");
Throws<InvalidOperationException>(() => board.Assign(
    EffectExecutionEnvironment.HardwareKatanaDsp, PedalboardSlotKind.Delay,
    "software-chorus-prototype"), "Yazılım planı donanım zincirine atanamaz");
Throws<InvalidOperationException>(() => board.Assign(
    EffectExecutionEnvironment.SoftwareToneForgeDsp, PedalboardSlotKind.Modulation,
    "fx1-phaser"), "Donanım adayı yazılım zincirine atanamaz");
Throws<InvalidOperationException>(() => board.Assign(
    EffectExecutionEnvironment.HardwareKatanaDsp, PedalboardSlotKind.Amp,
    "fx1-phaser"), "Efekt statik Amp dayanağını değiştiremez");
Throws<InvalidOperationException>(() => board.Assign(
    EffectExecutionEnvironment.HardwareKatanaDsp, PedalboardSlotKind.Reverb,
    "fx1-phaser"), "Uyumsuz kavramsal kategori reddedilir");
Throws<ArgumentException>(() => board.Assign(
    EffectExecutionEnvironment.HardwareKatanaDsp, PedalboardSlotKind.Modulation,
    "does-not-exist"), "Katalog dışı kimlik taslağa eklenmez");
Throws<ArgumentOutOfRangeException>(() => board.Move(
    EffectExecutionEnvironment.HardwareKatanaDsp, PedalboardSlotKind.Modulation, 7),
    "Yedi slot dışına sıralama reddedilir");
Throws<ArgumentOutOfRangeException>(() => board.Move(
    EffectExecutionEnvironment.Unknown, PedalboardSlotKind.Modulation, 0),
    "Bilinmeyen yürütme ortamı reddedilir");

var invalidSoftware = saved.SoftwareSlots.Select(s => s.Kind == PedalboardSlotKind.Modulation
    ? new PedalboardSlotState(s.Kind, "fx1-phaser") : s).ToArray();
Throws<InvalidOperationException>(() => board.Restore(new PedalboardSnapshot(
    saved.HardwareSlots, invalidSoftware)),
    "Geri yükleme zincirler arası atamayı reddeder");
Check(board.HardwareEntries[1].EffectId == "od-ds" &&
    board.SoftwareEntries[2].EffectId == "software-chorus-prototype",
    "Hatalı geri yükleme mevcut durumu kısmen değiştirmez");
Throws<ArgumentException>(() => board.Restore(new PedalboardSnapshot(
    saved.HardwareSlots.Skip(1), saved.SoftwareSlots)),
    "Eksik slotlu görüntü reddedilir");
var duplicateSlots = saved.HardwareSlots.Select((s, i) => i == 0
    ? new PedalboardSlotState(PedalboardSlotKind.Booster, null) : s).ToArray();
Throws<ArgumentException>(() => board.Restore(new PedalboardSnapshot(
    duplicateSlots, saved.SoftwareSlots)),
    "Yinelenmiş slotlu görüntü reddedilir");

Console.WriteLine($"EFECT_REGISTRY_PEDALBOARD_OK {passed} kontrol");
