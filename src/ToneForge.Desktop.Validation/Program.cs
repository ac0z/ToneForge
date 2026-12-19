using System.Windows;
using System.Windows.Threading;
using System.Windows.Media.Imaging;
using System.IO;
using System.Text;
using System.Text.Json;
using ToneForge.AppCore;
using ToneForge.Audio;
using ToneForge.Desktop;
using ToneForge.Desktop.ViewModels;

namespace ToneForge.Desktop.Validation;

internal static class Program
{
    private static int passed;

    [STAThread]
    private static int Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        Dispatcher dispatcher = app.Dispatcher;
        SynchronizationContext.SetSynchronizationContext(
            new DispatcherSynchronizationContext(dispatcher));
        int exitCode = 1;
        dispatcher.BeginInvoke(async () =>
        {
            try
            {
                await RunAsync();
                Console.WriteLine($"Desktop ViewModel: {passed} checks passed.");
                exitCode = 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
            }
            finally
            {
                dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
            }
        });
        Dispatcher.Run();
        app.Shutdown();
        return exitCode;
    }

    private static async Task RunAsync()
    {
        Check(!App.HardwareRequested([]) && !App.HardwareRequested(["--simulate"]) &&
            !App.HardwareRequested(["--hardwar"]) &&
            !App.HardwareRequested(["--hardware", "--simulate"]) &&
            !App.HardwareRequested(["--hardware", "--hardware"]) &&
            App.HardwareRequested(["--hardware"]),
            "only a single explicit --hardware argument opts into physical devices");
        var approval = new TestConfirmation();
        var simulator = AmplifierSessionFactory.CreateSimulation();
        var researchFixture = new SimulatedParameterReadSessionFactory();
        researchFixture.SetValue("Fx1PhaserRate", 53);
        researchFixture.SetValue("DelayTime", 400);
        string presetDirectory = Path.Combine(Path.GetTempPath(),
            "toneforge-phase5-ui-" + Guid.NewGuid().ToString("N"));
        string audioTestDirectory = Path.Combine(Path.GetTempPath(),
            "toneforge-audiolab-ui-" + Guid.NewGuid().ToString("N"));
        var vm = new MainViewModel(simulator, approval, presetDirectory,
            audioOutputDirectory: audioTestDirectory,
            researchReadFactory: researchFixture);
        await vm.InitializeAsync();
        Check(vm.ConnectionLabel == "SANAL MOD", "simulation connects");
        Check(vm.AudioCaptureEndpoints.Single().Endpoint == SimulatedAudioCaptureService.Endpoint &&
            vm.AudioRenderEndpoints.Count == 0 &&
            vm.DiagnosticEntries.Count > 0 && vm.DiagnosticEntries.All(d => d.Source == "SANAL"),
            "offline startup exposes a synthetic input and only simulated amplifier traffic");
        Check(vm.ValidationStatus.Contains("11/11"), "eleven validated simulated reads");
        Check(vm.AudioDurations.Select(choice => choice.Seconds).SequenceEqual(new[] { 5, 10, 30, 60 }) &&
            vm.SelectedAudioDuration?.Seconds == 10 && vm.SelectedAudioEndpoint is null &&
            !vm.StartAudioRecordingCommand.CanExecute(null) &&
            !vm.AudioIsRecording,
            "Audio Lab starts with a visible finite duration and no preselected recording endpoint");
        Check(vm.AudioLiveOutputSafetyStatus.Contains("DISABLED") &&
            vm.AudioLiveOutputSafetyStatus.Contains("fiziksel render kapalı") &&
            !vm.AudioEmergencyMuteCommand.CanExecute(null) &&
            !vm.AudioPhysicalOutputStartCommand.CanExecute(null) &&
            vm.SelectedAudioRenderEndpoint is null &&
            vm.AudioRoutingRows.Count == 4 &&
            vm.AudioRoutingRows.Last().Status == "ENGELLİ",
            "Phase 6D routing UI starts disabled with no output selection or active route");
        Check(vm.AudioCaptureStreamStatus.Contains("KAPALI") &&
            vm.AudioRenderStreamStatus.Contains("KAPALI") &&
            vm.AudioFullDuplexStatus.Contains("ETKİN DEĞİL") &&
            vm.AudioClockDriftStatus.Contains("ÖLÇÜLMEDİ") &&
            vm.AudioRoutingValidationStatus.Contains("DOĞRULANMADI") &&
            vm.AudioLatencyBreakdownRows.Count == 8 &&
            vm.AudioLatencyBreakdownRows.Last().Value == "ölçülmedi" &&
            vm.AudioOutputGateRows.Count == 4,
            "Phase 6E diagnostics distinguish inactive capture/render, unknown drift and physical latency");
        Check(vm.AudioSafetyDiagnosticRows.Count == 9 &&
            vm.AudioSafetyDiagnosticRows.Single(row => row.Name == "Safety Controller State").Value == "DISABLED" &&
            vm.AudioSafetyDiagnosticRows.Single(row => row.Name == "Emergency Mute").Value == "SESSİZ MANDALI ETKİN" &&
            vm.AudioSafetyDiagnosticRows.Single(row => row.Name == "Output Armed / Disarmed").Value == "DISARMED" &&
            vm.AudioSafetyDiagnosticRows.Single(row => row.Name == "Pending Audio Frames").Value == "ÖLÇÜLMEDİ" &&
            vm.AudioSafetyDiagnosticRows.Single(row => row.Name == "Device Connection State").Value == "ÇIKIŞ SEÇİLMEDİ",
            "Phase 6F Audio Lab diagnostics show disabled, unmeasured physical-output state");
        int midiBeforeAudioSample = simulator.Traffic.Count;
        await vm.AnalyzeSampleAudioCommand.ExecuteAsync();
        Check(vm.AudioAnalysisSource.Contains("SENTETİK") &&
            vm.AudioRmsText != "—" && vm.AudioWaveformPath != "M 0,45 L 320,45" &&
            vm.AudioSpectrumPath != "M 0,88 L 320,88" &&
            !vm.AudioIsRecording && simulator.Traffic.Count == midiBeforeAudioSample,
            "synthetic Audio Lab preview calculates waveform and spectrum without capture or MIDI");
        if (vm.AudioCaptureEndpoints.Count > 0)
        {
            vm.SelectedAudioEndpoint = vm.AudioCaptureEndpoints[0];
            Check(vm.AudioSelectedEndpointDetail.Contains(vm.SelectedAudioEndpoint.Endpoint.Name) &&
                vm.AudioSelectedEndpointDetail.Contains("ID:") &&
                vm.StartAudioRecordingCommand.CanExecute(null) &&
                !vm.AudioIsRecording && simulator.Traffic.Count == midiBeforeAudioSample,
                "explicit capture selection displays exact endpoint before recording");
            vm.SelectedAudioEndpoint = null;
        }
        var renderOnly = new AudioEndpointInfo
        {
            Id = "TEST_RENDER_ONLY", Name = "Test speaker", Direction = "Render",
            State = 1, SampleRate = 44100, Channels = 2, BitsPerSample = 32,
            FormatDescription = "IEEE float 32-bit"
        };
        vm.SelectedAudioEndpoint = new AudioEndpointChoice(renderOnly);
        Check(!vm.StartAudioRecordingCommand.CanExecute(null),
            "Audio Lab refuses a render endpoint even if injected into the selection model");
        vm.SelectedAudioEndpoint = null;
        int midiBeforeOutputInspection = simulator.Traffic.Count;
        vm.SelectedAudioRenderEndpoint = new AudioRenderEndpointChoice(renderOnly);
        Check(vm.AudioSelectedRenderEndpointDetail.Contains("kullanılmıyor") &&
            vm.AudioRoutingRows.Last().Destination == renderOnly.Name &&
            vm.AudioRoutingRows.Last().Status == "ENGELLİ" &&
            vm.AudioLiveOutputSafetyStatus.Contains("DISABLED") &&
            simulator.Traffic.Count == midiBeforeOutputInspection,
            "render endpoint selection is informational and cannot arm a route or send MIDI");
        var captureReference = new AudioEndpointInfo
        {
            Id = "TEST_CAPTURE_ONLY", Name = "Test input", Direction = "Capture",
            State = 1, SampleRate = 44100, Channels = 2, BitsPerSample = 32,
            FormatDescription = "IEEE float 32-bit", DevicePeriodMilliseconds = 10
        };
        vm.SelectedAudioEndpoint = new AudioEndpointChoice(captureReference);
        Check(!vm.StartAudioRecordingCommand.CanExecute(null),
            "an injected capture endpoint cannot start in simulation");
        Check(vm.AudioRoutingValidationStatus.Contains("YALNIZ FORMAT EŞLEŞİYOR") &&
            vm.AudioRoutingValidationStatus.Contains("fiziksel hedef") &&
            vm.AudioLatencyBreakdownRows.Single(row => row.Stage == "Capture aygıt dönemi")
                .Value.Contains("10") &&
            !vm.AudioPhysicalOutputStartCommand.CanExecute(null),
            "matching Windows mix metadata remains informational and cannot arm physical output");
        vm.SelectedAudioRenderEndpoint = new AudioRenderEndpointChoice(
            renderOnly with { SampleRate = 48000 });
        Check(vm.AudioRoutingValidationStatus.Contains("FORMAT UYUŞMAZLIĞI") &&
            vm.AudioOutputGateRows.Single(row => row.Gate == "Routing/format").Detail
                .Contains("FORMAT UYUŞMAZLIĞI") &&
            !vm.AudioPhysicalOutputStartCommand.CanExecute(null),
            "sample-rate mismatch blocks route claims and keeps physical output disabled");
        vm.SelectedAudioRenderEndpoint = new AudioRenderEndpointChoice(
            renderOnly with { FormatDescription = "Unknown" });
        Check(vm.AudioRoutingValidationStatus.Contains("DOĞRULANMADI") &&
            !vm.AudioPhysicalOutputStartCommand.CanExecute(null),
            "unknown render format cannot be presented as a validated route");
        vm.SelectedAudioEndpoint = new AudioEndpointChoice(renderOnly);
        Check(vm.AudioRoutingValidationStatus.Contains("GEÇERSİZ") &&
            !vm.AudioPhysicalOutputStartCommand.CanExecute(null),
            "wrong endpoint direction is visible and cannot arm physical output");
        vm.SelectedAudioEndpoint = null;
        vm.SelectedAudioRenderEndpoint = null;
        Check(vm.AmplifierParameters.All(p => p.Badge == "READ-ONLY") &&
            vm.EffectParameters.All(p => p.Badge == "READ-ONLY"),
            "unverified parameters are read only");
        Check(vm.EffectCategories.Select(category => category.Key).OrderBy(key => key)
            .SequenceEqual(new[] { "Booster", "Cabinet", "Delay", "EQ", "FX", "Modulation",
                "Noise Suppressor", "Reverb", "Signal Chain" }.OrderBy(key => key)),
            "hardware effect categories are navigable");
        Check(ParameterCatalog.Knowledge.Count == 52 && vm.KnowledgeSummary.Contains("52 katalog") &&
            vm.KnowledgeSummary.Contains("11 otomatik RQ1 + 8 araştırma aracı RQ1 + 1 sınırlı NS1 CLI"),
            "latest metadata count and independent-read boundary are visible");
        Check(vm.ResearchReadChoices.Count == 9 &&
            vm.ResearchReadChoices.All(choice =>
                UniversalParameterRegistry.Katana50.Require(choice.Key).ReadAccess ==
                ParameterReadAccess.ResearchOnly) && researchFixture.SessionsOpened == 0,
            "explicit research picker exposes only nine previously verified addresses and starts idle");
        using (IAmplifierSession physicalWithoutPorts = new FakeHardwareSession())
        {
            bool physicalFixtureRejected = false;
            try
            {
                _ = new MainViewModel(physicalWithoutPorts, approval,
                    researchReadFactory: researchFixture);
            }
            catch (ArgumentException error) when (error.ParamName == "researchReadFactory")
            {
                physicalFixtureRejected = true;
            }
            Check(physicalFixtureRejected,
                "physical UI cannot label a simulated research transport as a real RQ1");
        }
        Check(vm.ChainStages.Count > 0 && vm.ChainStages.All(stage =>
            stage.Source == "KATANA DSP" && stage.Status == "Sıra araştırılıyor"),
            "signal-chain sketch does not claim validated ordering");
        int trafficBeforeBrowse = simulator.Traffic.Count;
        bool candidatesNeverShowLiveValues = true;
        int researchRowsWithCorrectBadge = 0;
        foreach (KnowledgeCategoryRow category in vm.EffectCategories)
        {
            vm.SelectedEffectCategory = category;
            if (vm.SelectedEffectParameters.Count != ParameterCatalog.Knowledge.Count(item =>
                    item.Category == category.Key))
                candidatesNeverShowLiveValues = false;
            foreach (var item in ParameterCatalog.Knowledge.Where(item =>
                         item.Category == category.Key && !item.IndependentReadEnabled))
            {
                KnowledgeRow row = vm.SelectedEffectParameters.Single(row => row.Name == item.DisplayName);
                if (row.CurrentValue != "—" || row.VerificationLabel is "SANAL RQ1" or "CANLI RQ1")
                    candidatesNeverShowLiveValues = false;
                if (item.EvidenceLevel == EvidenceLevel.IndependentRead &&
                    row.VerificationLabel == "BAĞIMSIZ RQ1 · ARAŞTIRMA ARACI")
                    researchRowsWithCorrectBadge++;
            }
        }
        Check(candidatesNeverShowLiveValues, "candidates are metadata, never simulated live reads");
        Check(researchRowsWithCorrectBadge == 8,
            "eight research-only reads are labeled without claiming live snapshot values");
        Check(simulator.Traffic.Count == trafficBeforeBrowse,
            "browsing static catalog sends no MIDI traffic");
        vm.SelectedEffectCategory = vm.EffectCategories.Single(category =>
            category.Key == "Noise Suppressor");
        Check(vm.SelectedEffectParameters.Single(row => row.Name == "NS1 Threshold") is {
                CurrentValue: "—", VerificationLabel: "NS1 47↔48 · CLI DENEYİ" } ns1Row &&
            ns1Row.RangeDetail.Contains("Doğrulanmış deney penceresi: 47–48") &&
            ns1Row.Caution.Contains("genel sürgü kapalıdır") &&
            simulator.Traffic.Count == trafficBeforeBrowse,
            "NS1 bounded CLI capability is displayed without a live slider or MIDI write");
        vm.SelectedEffectCategory = vm.EffectCategories.Single(category => category.Key == "Booster");
        Check(vm.SelectedEffectParameters.Any(row => row.Name.Contains("ortak panel") &&
            row.VerificationLabel == "SANAL RQ1") &&
            vm.SelectedEffectParameters.Any(row => row.VerificationLabel == "PAKET HARİTASI"),
            "category separates verified panel code from static DSP candidates");
        EffectCatalogLoadResult catalog = EffectCatalogReader.LoadBundled();
        Console.WriteLine("Efekt kataloğu: " + catalog.Status);
        Check(catalog.Effects.Count == 74 && vm.FilteredAlgorithms.Count == 74 &&
            vm.AlgorithmCatalogStatus.Contains("74 statik"),
            "bundled algorithm inventory is available in desktop UI");
        Check(catalog.Effects.All(effect => effect.SupportDetail.Contains("bilinmiyor") &&
            effect.Parameters.Count > 0) &&
            catalog.Effects.Any(effect => effect.Parameters.Any(parameter =>
                parameter.AddressDetail.Contains("2 bayt"))),
            "catalog keeps effect support unknown and preserves two-byte fields");
        Check(catalog.Effects.Single(effect => effect.Id == "ns1").Parameters
                .Single(parameter => parameter.Name == "NS1: THRESHOLD").EvidenceDetail
                .Contains("47/48") &&
            catalog.Effects.Single(effect => effect.Id == "fx1-phaser").Parameters
                .Single(parameter => parameter.Name == "RATE").EvidenceDetail
                .Contains("bağımsız RQ1") &&
            catalog.Effects.Single(effect => effect.Id == "od-ds").Parameters
                .Single(parameter => parameter.Name == "OD/DS: DRIVE").EvidenceDetail
                .Contains("tekil RQ1 kanıtı yok"),
            "algorithm browser distinguishes exact previously read addresses from static candidates");
        int trafficBeforeAlgorithmBrowse = simulator.Traffic.Count;
        vm.SelectedAlgorithmCategory = vm.AlgorithmCategories.Single(category =>
            category.Key == "modulation");
        Check(vm.FilteredAlgorithms.Count == 23 && vm.SelectedAlgorithm is not null &&
            simulator.Traffic.Count == trafficBeforeAlgorithmBrowse,
            "algorithm filtering sends no MIDI traffic");
        const string unsafeCatalog = """
            {"schemaVersion":1,"effects":[{"id":"unsafe","name":"Unsafe","category":"booster",
             "slot":"FX1","writeAllowed":true,"verificationStatus":"statik-aday",
             "hardwareSupport":"bilinmiyor","selectionCode":null,"parameters":[]}]}
            """;
        bool rejectedWriteFlag = false;
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(unsafeCatalog));
            _ = EffectCatalogReader.Read(stream);
        }
        catch (InvalidDataException) { rejectedWriteFlag = true; }
        Check(rejectedWriteFlag, "catalog parser rejects effect write authorization");

        Check(vm.HardwarePedals.Count == 7 && vm.SoftwarePedals.Count == 7 &&
            vm.PedalboardSlots.Count == 14 && vm.PedalboardStatus.Contains("74 donanım adayı"),
            "virtual pedalboard has separate hardware and software draft lanes");
        int trafficBeforeDraft = simulator.Traffic.Count;
        vm.SelectedPedalboardSlot = vm.HardwarePedals.Single(row => row.Kind == PedalboardSlotKind.Booster);
        Check(vm.PedalboardEffects.Count > 0 && vm.PedalboardEffects.All(effect =>
            effect.Status == "Donanım adayı"),
            "hardware pedal offers only catalog candidates for its slot");
        vm.SelectedPedalboardSlot = vm.HardwarePedals.Single(row => row.Kind == PedalboardSlotKind.NoiseSuppressor);
        vm.SelectedPedalboardEffect = vm.PedalboardEffects.Single(effect => effect.Id == "ns1");
        Check(vm.HardwareEffectSummary.Contains("donanım yazması kapalı") &&
            vm.HardwareEffectParameters.Single(row => row.Name == "NS1: THRESHOLD") is
                { EvidenceDetail: var ns1Evidence, RangeDetail: var ns1Range } &&
            ns1Evidence.Contains("47/48") && ns1Range.Contains("yazma kapalı") &&
            simulator.Traffic.Count == trafficBeforeDraft,
            "hardware pedalboard previews bounded NS1 evidence without a write");
        vm.SelectedPedalboardSlot = vm.HardwarePedals.Single(row => row.Kind == PedalboardSlotKind.Modulation);
        vm.SelectedPedalboardEffect = vm.PedalboardEffects.Single(effect => effect.Id == "fx1-phaser");
        vm.SelectedResearchRead = vm.ResearchReadChoices.Single(choice =>
            choice.Key == "Fx1PhaserRate");
        await vm.ResearchReadCommand.ExecuteAsync();
        Check(vm.ResearchReadStatus.Contains("Fx1PhaserRate") &&
            vm.ResearchReadStatus.Contains("60 00 02 76") &&
            vm.ResearchReadStatus.Contains("ham 53") &&
            vm.ResearchReadStatus.Contains("etkin algoritma") &&
            researchFixture.SessionsOpened == 1 && researchFixture.SessionsClosed == 1 &&
            vm.DiagnosticEntries.Count(entry => entry.Source == "SANAL RQ1" &&
                entry.Summary.Contains("Fx1PhaserRate")) == 2 &&
            simulator.Traffic.Count == trafficBeforeDraft,
            "explicit simulated RQ1 displays raw address sample and records TX/RX without amplifier writes");
        Check(vm.HardwareEffectParameters.Single(row => row.Name == "RATE") is
                { AddressDetail: var rateAddress, EvidenceDetail: var rateEvidence,
                    ReadbackDetail: var rateReadback } &&
            rateAddress.Contains("60 00 02 76") &&
            rateEvidence.Contains("bağımsız RQ1") &&
            rateReadback.Contains("ham 53") && rateReadback.Contains("etkinliği bilinmiyor") &&
            simulator.Traffic.Count == trafficBeforeDraft,
            "modulation preview shows address sample without claiming Phaser is active");
        vm.SelectedResearchRead = vm.ResearchReadChoices.Single(choice => choice.Key == "DelayTime");
        researchFixture.EnqueueFault(SimulatedParameterReadFault.WrongAddress);
        await vm.ResearchReadCommand.ExecuteAsync();
        Check(vm.ResearchReadStatus.Contains("başarısız") &&
            vm.HardwareEffectParameters.Single(row => row.Name == "RATE")
                .ReadbackDetail.Contains("istenmedi") &&
            researchFixture.SessionsOpened == 2 && researchFixture.SessionsClosed == 2 &&
            simulator.Traffic.Count == trafficBeforeDraft,
            "malformed simulated DT1 clears prior research sample and never writes amplifier");
        vm.SelectedPedalboardSlot = vm.HardwarePedals.Single(row => row.Kind == PedalboardSlotKind.Booster);
        vm.SelectedPedalboardEffect = vm.PedalboardEffects.Single(effect => effect.Id == "od-ds");
        await vm.AssignPedalboardCommand.ExecuteAsync();
        await vm.MovePedalRightCommand.ExecuteAsync();
        Check(vm.HardwarePedals.Single(row => row.Kind == PedalboardSlotKind.Booster) is
                { Position: 2, Status: "DONANIM ADAYI · ETKİN DEĞİL" } &&
            simulator.Traffic.Count == trafficBeforeDraft,
            "draft hardware effect assignment and reorder never touch MIDI");
        vm.SelectedPedalboardSlot = vm.SoftwarePedals.Single(row => row.Kind == PedalboardSlotKind.Delay);
        Check(vm.PedalboardEffects.Any(effect => effect.Id == "toneforge-delay-plan"),
            "working software delay stays in separate DSP lane");
        await vm.AssignPedalboardCommand.ExecuteAsync();
        Check(vm.SoftwareEditorEnabled && vm.SoftwareParameters.Any(row => row.Key == "time_ms") &&
            vm.SoftwareChainSummary.Contains("1 atanmış efekt") &&
            vm.PedalboardEffects.All(effect => effect.Status == "Çevrimdışı DSP"),
            "assigned software delay exposes bounded offline DSP controls");
        vm.SelectedSoftwareParameter = vm.SoftwareParameters.Single(row => row.Key == "time_ms");
        vm.SoftwareParameterInput = "500";
        await vm.ApplySoftwareParameterCommand.ExecuteAsync();
        Check(vm.SoftwareParameters.Single(row => row.Key == "time_ms").Value == 500,
            "software delay time applies within range");
        vm.SoftwareParameterInput = "3000";
        await vm.ApplySoftwareParameterCommand.ExecuteAsync();
        Check(vm.SoftwareParameters.Single(row => row.Key == "time_ms").Value == 500 &&
            vm.SoftwareDspStatus.Contains("aralığında"),
            "software parameter rejects out-of-range edit");
        vm.SoftwareSelectedWet = 0.4;
        vm.SoftwareSelectedBypassed = true;
        Check(vm.SoftwareChainSummary.Contains("0 etkin") &&
            Math.Abs(vm.SoftwareSelectedWet - 0.4) < 0.001,
            "offline software bypass and wet/dry remain local");
        await vm.NewPresetCommand.ExecuteAsync();
        Check(vm.PresetValues.Count == 11 && vm.PresetValues.Any(row =>
            row.Name.Contains("Bass") && row.RawValue.Length > 0),
            "local preset exposes copied raw values separately from live controls");
        vm.PresetName = "Phase 5 test tonu";
        vm.PresetTags = "taslak, test";
        vm.PresetNotes = "Sadece yerel kayıt";
        await vm.SavePresetCommand.ExecuteAsync();
        Check(vm.Presets.Count == 1 && vm.PresetStatus.Contains("Yerel preset kaydedildi") &&
            simulator.Traffic.Count == trafficBeforeDraft,
            "preset save stores local draft without MIDI");
        await vm.ResetPedalboardCommand.ExecuteAsync();
        await vm.LoadPresetCommand.ExecuteAsync();
        Check(vm.PresetName == "Phase 5 test tonu" && vm.PresetNotes == "Sadece yerel kayıt" &&
            vm.PresetValues.Count == 11 &&
            vm.HardwarePedals.Single(row => row.Kind == PedalboardSlotKind.Booster).Position == 2 &&
            vm.SoftwarePedals.Single(row => row.Kind == PedalboardSlotKind.Delay).EffectName ==
                "Yazılım Delay" && simulator.Traffic.Count == trafficBeforeDraft,
            "preset load restores local pedalboard without device writes");
        vm.SelectedPedalboardSlot = vm.SoftwarePedals.Single(row => row.Kind == PedalboardSlotKind.Delay);
        Check(vm.SoftwareSelectedBypassed && Math.Abs(vm.SoftwareSelectedWet - 0.4) < 0.001 &&
            vm.SoftwareParameters.Single(row => row.Key == "time_ms").Value == 500 &&
            simulator.Traffic.Count == trafficBeforeDraft,
            "preset restores local DSP bypass, mix, and parameter without MIDI");

        vm.MasterLowConfirmed = true;
        await vm.SimulateTimeoutCommand.ExecuteAsync();
        Check(vm.ConnectionLabel == "BAĞLANTI HATASI" && !vm.MasterLowConfirmed,
            "timeout shows error and clears MASTER confirmation");
        Check(vm.SelectedEffectParameters.All(row => row.VerificationLabel != "SANAL RQ1"),
            "failed snapshot clears live effect verification badges");
        await vm.SimulateReconnectCommand.ExecuteAsync();
        Check(vm.ConnectionLabel == "SANAL MOD" && vm.ValidationStatus.Contains("11/11"),
            "simulation reconnect refreshes values");

        vm.MasterLowConfirmed = true;
        approval.Approved = false;
        int before = simulator.Traffic.Count(t => t.Operation == "DT1");
        await vm.GainExperimentCommand.ExecuteAsync();
        Check(approval.Count == 1 && simulator.Traffic.Count(t => t.Operation == "DT1") == before,
            "denied modal causes no Gain write");
        approval.Approved = true;
        await vm.GainExperimentCommand.ExecuteAsync();
        Check(vm.StatusMessage.Contains("geri yüklendi") &&
            vm.TemporaryGainText == "96" && !vm.MasterLowConfirmed &&
            simulator.Traffic.Count(t => t.Operation == "DT1") > before,
            "approved bounded Gain experiment restores 96");
        var previewWindow = new MainWindow { DataContext = vm };
        FrameworkElement? root = previewWindow.Content as FrameworkElement;
        root?.Measure(new Size(1290, 850));
        root?.Arrange(new Rect(0, 0, 1290, 850));
        root?.UpdateLayout();
        Check(root is not null &&
            root.ActualWidth > 900 && root.ActualHeight > 600,
            "Phase 5 WPF window constructs and lays out with a simulated view model");
        await PresetComparisonChecks.RunAsync(vm, simulator, previewWindow, presetDirectory, Check);
        var audioSelector = (System.Windows.Controls.ComboBox)previewWindow.FindName("AudioCaptureEndpointSelector")!;
        var audioStart = (System.Windows.Controls.Button)previewWindow.FindName("AudioRecordStartButton")!;
        Check(audioSelector is not null && audioSelector.SelectedItem is null &&
            audioStart is not null && !audioStart.IsEnabled,
            "Audio Lab WPF card keeps Start disabled until a capture endpoint is selected");
        var compareButton = previewWindow.FindName("CompareCaptureButton") as System.Windows.Controls.Button
            ?? throw new InvalidOperationException("PRIMARY/SECONDARY comparison button is missing.");
        var diagnosticsPanel = previewWindow.FindName("AudioDiagnosticsExpander") as System.Windows.Controls.Expander
            ?? throw new InvalidOperationException("Audio diagnostics panel is missing.");
        Check(!compareButton.IsEnabled && !diagnosticsPanel.IsExpanded,
            "Phase 6C WPF diagnostics and PRIMARY/SECONDARY comparison stay opt-in");
        var routingPanel = previewWindow.FindName("AudioRoutingPanel") as System.Windows.Controls.Border
            ?? throw new InvalidOperationException("Phase 6D routing panel is missing.");
        var renderSelector = previewWindow.FindName("AudioRenderEndpointSelector") as System.Windows.Controls.ComboBox
            ?? throw new InvalidOperationException("Phase 6D output reference selector is missing.");
        var emergencyButton = previewWindow.FindName("AudioEmergencyMuteButton") as System.Windows.Controls.Button
            ?? throw new InvalidOperationException("Phase 6D emergency mute button is missing.");
        Check(routingPanel.ActualWidth > 0 && renderSelector.SelectedItem is null &&
            !emergencyButton.IsEnabled && vm.AudioLiveOutputSafetyStatus.Contains("DISABLED"),
            "Phase 6D WPF routing panel keeps emergency mute disabled without an attached live session");
        var duplexPanel = previewWindow.FindName("AudioFullDuplexDiagnosticsPanel") as System.Windows.Controls.Border
            ?? throw new InvalidOperationException("Phase 6E full-duplex panel is missing.");
        var latencyPanel = previewWindow.FindName("AudioLatencyBreakdownExpander") as System.Windows.Controls.Expander
            ?? throw new InvalidOperationException("Phase 6E latency breakdown is missing.");
        var safetyPanel = previewWindow.FindName("AudioOutputSafetyPanel") as System.Windows.Controls.Border
            ?? throw new InvalidOperationException("Phase 6E output safety panel is missing.");
        var safetyDiagnostics = previewWindow.FindName("AudioSafetyDiagnosticsExpander") as System.Windows.Controls.Expander
            ?? throw new InvalidOperationException("Phase 6F safety diagnostics panel is missing.");
        var physicalStart = previewWindow.FindName("AudioPhysicalOutputStartButton") as System.Windows.Controls.Button
            ?? throw new InvalidOperationException("Phase 6E physical output button is missing.");
        Check(duplexPanel.ActualWidth > 0 && latencyPanel.IsExpanded &&
            safetyPanel.ActualWidth > 0 && safetyDiagnostics.IsExpanded &&
            !physicalStart.IsEnabled &&
            Equals(physicalStart.Content, "FİZİKSEL ÇIKIŞ · PROJE YOLU DIŞINDA") &&
            vm.AudioOutputGateRows.Single(row => row.Gate == "Fiziksel çıkış izni").Detail
                .Contains("ürün yolundan çıkarıldı") &&
            vm.AudioLatencyBreakdownRows.Last().Value == "ölçülmedi",
            "WPF retains historical audio diagnostics and keeps USB physical output outside the product path");
        var hardwareList = (System.Windows.Controls.ListBox)previewWindow.FindName("HardwarePedalList")!;
        var softwareList = (System.Windows.Controls.ListBox)previewWindow.FindName("SoftwarePedalList")!;
        var hardwareEvidence = previewWindow.FindName("HardwareEffectEvidencePanel") as System.Windows.Controls.Border
            ?? throw new InvalidOperationException("Hardware effect evidence panel is missing.");
        var hardwareNoWrite = previewWindow.FindName("HardwareEffectNoWriteBadge") as System.Windows.Controls.TextBlock
            ?? throw new InvalidOperationException("Hardware MIDI write boundary badge is missing.");
        hardwareList.SelectedItem = vm.HardwarePedals.Single(row => row.Kind == PedalboardSlotKind.Booster);
        Check(vm.SelectedPedalboardSlot?.Environment == EffectExecutionEnvironment.HardwareKatanaDsp &&
            hardwareEvidence.ActualWidth > 0 &&
            hardwareNoWrite.Text.Contains("YENİ MIDI/SYSEX YAZMA ONAYI YOK") &&
            vm.HardwareEffectParameters.Count > 0 &&
            softwareList.SelectedItem is null && vm.PedalboardEffects.All(choice =>
                choice.Status == "Donanım adayı"),
            "WPF hardware pedal selection exposes evidence without enabling control");
        softwareList.SelectedItem = vm.SoftwarePedals.Single(row => row.Kind == PedalboardSlotKind.Delay);
        Check(vm.SelectedPedalboardSlot?.Environment == EffectExecutionEnvironment.SoftwareToneForgeDsp &&
            hardwareList.SelectedItem is null && vm.HardwareEffectParameters.Count == 0 &&
            vm.PedalboardEffects.All(choice =>
                choice.Status == "Çevrimdışı DSP"),
            "WPF software pedal selection isolates offline DSP effects");
        string? capturePath = Environment.GetEnvironmentVariable("TONEFORGE_UI_CAPTURE");
        if (!string.IsNullOrWhiteSpace(capturePath))
        {
            var scroll = (System.Windows.Controls.ScrollViewer)previewWindow.FindName("MainScroll")!;
            scroll.ScrollToVerticalOffset(scroll.ScrollableHeight * 0.72);
            root!.UpdateLayout();
            var bitmap = new RenderTargetBitmap(1290, 850, 96, 96,
                System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var capture = File.Create(capturePath);
            encoder.Save(capture);
        }
        string? audioCapturePath = Environment.GetEnvironmentVariable("TONEFORGE_UI_CAPTURE_AUDIO");
        if (!string.IsNullOrWhiteSpace(audioCapturePath))
        {
            var scroll = (System.Windows.Controls.ScrollViewer)previewWindow.FindName("MainScroll")!;
            scroll.ScrollToVerticalOffset(160);
            root!.UpdateLayout();
            var bitmap = new RenderTargetBitmap(1290, 850, 96, 96,
                System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var capture = File.Create(audioCapturePath);
            encoder.Save(capture);
        }
        string? routingCapturePath = Environment.GetEnvironmentVariable("TONEFORGE_UI_CAPTURE_AUDIO_ROUTING");
        if (!string.IsNullOrWhiteSpace(routingCapturePath))
        {
            routingPanel.BringIntoView();
            root!.UpdateLayout();
            var bitmap = new RenderTargetBitmap(1290, 850, 96, 96,
                System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var capture = File.Create(routingCapturePath);
            encoder.Save(capture);
        }
        string? diagnosticCapturePath = Environment.GetEnvironmentVariable(
            "TONEFORGE_UI_CAPTURE_AUDIO_DIAGNOSTICS");
        if (!string.IsNullOrWhiteSpace(diagnosticCapturePath))
        {
            diagnosticsPanel.IsExpanded = true;
            root!.UpdateLayout();
            diagnosticsPanel.BringIntoView();
            root.UpdateLayout();
            var bitmap = new RenderTargetBitmap(1290, 850, 96, 96,
                System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var capture = File.Create(diagnosticCapturePath);
            encoder.Save(capture);
        }
        string? comparisonCapturePath = Environment.GetEnvironmentVariable(
            "TONEFORGE_UI_CAPTURE_AUDIO_COMPARISON");
        if (!string.IsNullOrWhiteSpace(comparisonCapturePath))
        {
            diagnosticsPanel.IsExpanded = false;
            root!.UpdateLayout();
            compareButton.BringIntoView();
            root.UpdateLayout();
            var bitmap = new RenderTargetBitmap(1290, 850, 96, 96,
                System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var capture = File.Create(comparisonCapturePath);
            encoder.Save(capture);
        }
        int midiBeforeEmergency = simulator.Traffic.Count;
        await vm.AudioEmergencyMuteCommand.ExecuteAsync();
        Check(!vm.AudioEmergencyMuteCommand.CanExecute(null) &&
            vm.AudioLiveOutputSafetyStatus.Contains("DISABLED") &&
            vm.AudioLiveOutputSafetyStatus.Contains("canlı akış yok", StringComparison.OrdinalIgnoreCase) &&
            vm.AudioRoutingRows.Last().Status == "ENGELLİ" &&
            simulator.Traffic.Count == midiBeforeEmergency,
            "disabled emergency mute has no side effect, live-route claim, or MIDI traffic");
        await vm.AudioPhysicalOutputStartCommand.ExecuteAsync();
        Check(!vm.AudioPhysicalOutputStartCommand.CanExecute(null) &&
            vm.AudioRenderStreamStatus.Contains("KAPALI") &&
            vm.AudioLatencyBreakdownRows.Last().Value == "ölçülmedi" &&
            simulator.Traffic.Count == midiBeforeEmergency,
            "disabled physical output command cannot open a stream or claim latency");
        vm.SelectedPedalboardSlot = vm.HardwarePedals.Single(row =>
            row.Kind == PedalboardSlotKind.Modulation);
        vm.SelectedPedalboardEffect = vm.PedalboardEffects.Single(effect =>
            effect.Id == "fx1-phaser");
        vm.SelectedResearchRead = vm.ResearchReadChoices.Single(choice =>
            choice.Key == "Fx1PhaserRate");
        await vm.ResearchReadCommand.ExecuteAsync();
        Check(vm.ResearchReadStatus.Contains("ham 53"),
            "explicit raw research sample is visible before a new amplifier snapshot");
        await vm.RefreshCommand.ExecuteAsync();
        Check(vm.ResearchReadStatus.Contains("geçersiz sayıldı") &&
            vm.HardwareEffectParameters.Single(row => row.Name == "RATE")
                .ReadbackDetail.Contains("istenmedi"),
            "a refreshed amplifier snapshot clears the prior research address sample");
        await vm.ShutdownAsync();
        var audioSimSession = AmplifierSessionFactory.CreateSimulation();
        var audioVm = new MainViewModel(audioSimSession, approval, presetDirectory,
            audioOutputDirectory: audioTestDirectory);
        await audioVm.InitializeAsync();
        int beforeDemo = audioSimSession.Traffic.Count;
        audioVm.SelectedResearchRead = audioVm.ResearchReadChoices.Single(choice => choice.Key == "DelayTime");
        await audioVm.ResearchReadCommand.ExecuteAsync();
        Check(audioVm.ResearchReadStatus.Contains("SANAL") &&
            audioVm.ResearchReadStatus.Contains("ham 342") &&
            audioVm.DiagnosticEntries.Count(entry => entry.Source == "SANAL RQ1") == 2 &&
            audioSimSession.Traffic.Count == beforeDemo,
            "desktop demo decodes the same two-byte delay as the simulated CLI sweep without port traffic");
        audioVm.SelectedAudioEndpoint = audioVm.AudioCaptureEndpoints.Single();
        await audioVm.RefreshAudioEndpointsCommand.ExecuteAsync();
        Check(audioVm.StartAudioRecordingCommand.CanExecute(null) &&
            audioVm.AudioSelectedEndpointDetail.Contains(SimulatedAudioCaptureService.EndpointId) &&
            !audioVm.AudioIsRecording &&
            audioVm.AudioRoutingRows.First().Source == SimulatedAudioCaptureService.Endpoint.Name &&
            audioVm.AudioRoutingRows.Last().Status == "ENGELLİ",
            "simulated audio endpoint is displayed and explicitly selected before capture");
        Task audioRun = audioVm.StartAudioRecordingCommand.ExecuteAsync();
        Check(audioVm.AudioIsRecording && !audioVm.AudioCanSelectEndpoint &&
            audioVm.AudioCaptureStreamStatus.Contains("AÇIK") &&
            audioVm.AudioRenderStreamStatus.Contains("KAPALI") &&
            !audioVm.AnalyzeSampleAudioCommand.CanExecute(null) &&
            audioVm.AudioRoutingRows.First().Status == "CAPTURE AÇIK" &&
            audioVm.AudioRoutingRows.Last().Status == "ENGELLİ",
            "recording locks source, duration, and synthetic analysis controls");
        await Task.Delay(120);
        await audioVm.StopAudioRecordingCommand.ExecuteAsync();
        await audioRun;
        Check(!audioVm.AudioIsRecording && audioVm.AudioStatus.Contains("kullanıcı durdurdu") &&
            audioVm.AudioRoutingRows.First().Status == "SEÇİM BEKLİYOR" &&
            audioVm.AudioRecordings.Count == 1 &&
            File.Exists(audioVm.AudioRecordings[0].FullPath) &&
            new FileInfo(audioVm.AudioRecordings[0].FullPath).Length > 44 &&
            audioSimSession.Traffic.All(entry => entry.Operation != "DT1"),
            "simulated UI Start/Stop finalizes bounded WAV without physical audio or MIDI writes");
        string capturedWav = audioVm.AudioRecordings[0].FullPath;
        Check(File.Exists(capturedWav + ".json") &&
            audioVm.AudioDiagnosticsExportStatus.Contains(capturedWav + ".json") &&
            AudioLabEvidence.ReadResultForWav(capturedWav) is { Diagnostics.StreamStartCount: 1 },
            "Audio Lab automatically exports capture diagnostics beside completed WAV");
        using (JsonDocument syntheticEvidence = JsonDocument.Parse(File.ReadAllText(capturedWav + ".json")))
            Check(syntheticEvidence.RootElement.GetProperty("Method").GetString()!.StartsWith("Synthetic"),
                "simulated capture evidence identifies its synthetic origin");
        foreach ((PedalboardSlotKind kind, string effectId) in new[]
                 {
                     (PedalboardSlotKind.NoiseSuppressor, "toneforge-noise-gate"),
                     (PedalboardSlotKind.Modulation, "toneforge-compressor"),
                     (PedalboardSlotKind.Booster, "toneforge-overdrive"),
                     (PedalboardSlotKind.Eq, "toneforge-eq-plan"),
                     (PedalboardSlotKind.Delay, "toneforge-delay-plan"),
                     (PedalboardSlotKind.Reverb, "toneforge-reverb")
                 })
        {
            audioVm.SelectedPedalboardSlot = audioVm.SoftwarePedals.Single(row => row.Kind == kind);
            audioVm.SelectedPedalboardEffect = audioVm.PedalboardEffects.Single(choice =>
                choice.Id == effectId);
            await audioVm.AssignPedalboardCommand.ExecuteAsync();
        }
        Check(audioVm.SoftwareChainSummary.Contains("6 atanmış efekt") &&
            audioVm.SoftwareChainSummary.Contains("6 etkin"),
            "all six software effects map to the offline pedalboard lane");
        Check(audioVm.SelectedAudioRecording is not null &&
            audioVm.ProcessSelectedWavCommand.CanExecute(null),
            "captured WAV and assigned software effect enable offline export");
        string originalWav = audioVm.SelectedAudioRecording!.FullPath;
        await audioVm.ProcessSelectedWavCommand.ExecuteAsync();
        Check(audioVm.AudioRecordings.Count == 2 && File.Exists(originalWav) &&
            audioVm.AudioOfflineStatus.Contains("dışa aktarıldı") &&
            audioVm.AudioBeforeAfter.Contains("ÖNCE") &&
            audioVm.AudioSpectralText.Contains("bant değişimi") &&
            audioVm.AudioDspCpuText.Contains("Çevrimdışı DSP") &&
            audioSimSession.Traffic.All(entry => entry.Operation != "DT1"),
            "offline software DSP exports a second WAV with before/after meters and no MIDI");
        string processedWav = Directory.EnumerateFiles(audioTestDirectory, "*-dsp-*.wav").Single();
        using (JsonDocument provenance = JsonDocument.Parse(File.ReadAllText(processedWav + ".json")))
        {
            JsonElement provenanceRoot = provenance.RootElement;
            Check(provenanceRoot.GetProperty("mode").GetString() == "offline-wav-only" &&
                provenanceRoot.GetProperty("chain").GetProperty("Effects").GetArrayLength() == 6 &&
                provenanceRoot.GetProperty("inputSha256").GetString()?.Length == 64 &&
                provenanceRoot.GetProperty("outputSha256").GetString()?.Length == 64 &&
                provenanceRoot.GetProperty("report").GetProperty("TailFrames").GetInt32() > 0 &&
                provenanceRoot.GetProperty("safety").GetString()!.Contains("Ses çıkışı") &&
                audioSimSession.Traffic.All(entry => entry.Operation != "DT1"),
                "offline export sidecar preserves six-effect state, hashes, bounded tail, and no-output claim");
        }
        await audioVm.ShutdownAsync();

        var disconnectVm = new MainViewModel(AmplifierSessionFactory.CreateSimulation(), approval, presetDirectory,
            audioCaptureService: new SimulatedAudioCaptureService { DisconnectAfterFrames = 441 },
            audioOutputDirectory: audioTestDirectory);
        await disconnectVm.InitializeAsync();
        disconnectVm.SelectedAudioEndpoint = disconnectVm.AudioCaptureEndpoints.Single();
        await disconnectVm.StartAudioRecordingCommand.ExecuteAsync();
        Check(!disconnectVm.AudioIsRecording && disconnectVm.SelectedAudioEndpoint is null &&
            disconnectVm.AudioStatus.Contains("Kayıt başarısız") &&
            disconnectVm.AudioRecordings.Count == 3,
            "simulated disconnect stops capture, clears stale selection, and exposes partial WAV");
        string partialWav = disconnectVm.AudioRecordings.First(row =>
            row.FullPath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(row.FullPath + ".json") &&
            File.ReadAllText(row.FullPath + ".json").Contains("Failed; partial WAV may exist")).FullPath;
        Check(disconnectVm.AudioDiagnosticsExportStatus.Contains("Başarısız/kısmi") &&
            File.Exists(partialWav + ".json") &&
            AudioLabEvidence.ReadResultForWav(partialWav) is null,
            "failed capture exports marked partial diagnostics without claiming success");
        await disconnectVm.ShutdownAsync();

        var timing = new AudioTimingDistribution
        {
            Count = 10, Min = 0.1, Mean = 7.0, P50 = 5, P95 = 12, P99 = 51, Max = 52,
            HistogramCounts = [1, 2, 2, 4, 0, 1]
        };
        var diagnostics = new AudioCaptureDiagnostics
        {
            EndpointBufferFrames = 4410, EndpointBufferMilliseconds = 100,
            MaxNextPacketFrames = 441, MaxNextPacketPercentOfBuffer = 10,
            PacketProcessingTimingMilliseconds = timing,
            PacketInterarrivalTimingMilliseconds = timing,
            FirstPacketDiscontinuityCount = 1, LaterDiscontinuityCount = 0,
            MemoryOnlyDspTimingMilliseconds = timing,
            MemoryOnlyDspOverPacketDurationCount = 1,
            CaptureVariant = new AudioCaptureVariant { ProgressEveryNthPacket = 10,
                MemoryOnlyDsp = true, MemoryOnlyDspName = "Altı efekt" }
        };
        Check(AudioLabDiagnosticsPresentation.TimingSummary(diagnostics).Contains("p99") &&
            AudioLabDiagnosticsPresentation.Histogram(timing).Count == 6 &&
            AudioLabDiagnosticsPresentation.Histogram(timing)[5].Count == 1 &&
            AudioLabDiagnosticsPresentation.Stages(diagnostics).Count == 5 &&
            AudioLabDiagnosticsPresentation.Discontinuities(diagnostics).Contains("İlk pakette 1") &&
            AudioLabDiagnosticsPresentation.DspLoad(diagnostics).Contains("Altı efekt"),
            "polling timing percentiles, real histogram bins, discontinuities, and memory-only DSP render accurately");
        Check(AudioLabDiagnosticsPresentation.Buffer(diagnostics).Contains("toplam buffer doluluğu değildir") &&
            AudioLabDiagnosticsPresentation.Buffer(diagnostics).Contains("bilinmiyor") &&
            AudioLabDiagnosticsPresentation.Variant(diagnostics).Contains("her 10. pakette"),
            "diagnostic labels preserve occupancy and unknown-xrun measurement limits");

        const int pairRate = 44100, pairFrames = 44100;
        string primaryWav = Path.Combine(audioTestDirectory, "test-primary.wav");
        string secondaryWav = Path.Combine(audioTestDirectory, "test-secondary.wav");
        float[] primarySamples = new float[pairFrames * 2];
        float[] secondarySamples = new float[pairFrames * 2];
        for (int i = 0; i < pairFrames; i++)
        {
            double envelope = i < pairFrames / 3 ? 0.3 : i < pairFrames * 2 / 3 ? 0.9 : 0.45;
            float signal = (float)(envelope * Math.Sin(2 * Math.PI * 220 * i / pairRate));
            primarySamples[i * 2] = primarySamples[i * 2 + 1] = signal * 0.2f;
            secondarySamples[i * 2] = secondarySamples[i * 2 + 1] = signal * 0.1f;
        }
        using (var primaryWriter = new FloatWaveWriter(primaryWav, pairRate, 2))
            primaryWriter.Write(primarySamples);
        using (var secondaryWriter = new FloatWaveWriter(secondaryWav, pairRate, 2))
            secondaryWriter.Write(secondarySamples);
        DateTimeOffset pairStart = DateTimeOffset.UtcNow;
        var primaryCapture = new AudioCaptureResult("PRIMARY-ID", primaryWav,
            pairFrames, TimeSpan.FromSeconds(1), true, null, 0)
        {
            EndpointName = "PRIMARY (2- KATANA)", SampleRate = pairRate, Channels = 2,
            StartedAtUtc = pairStart, EndedAtUtc = pairStart.AddSeconds(1)
        };
        var secondaryCapture = new AudioCaptureResult("SECONDARY-ID", secondaryWav,
            pairFrames, TimeSpan.FromSeconds(1), true, null, 0)
        {
            EndpointName = "SECONDARY (2- KATANA)", SampleRate = pairRate, Channels = 2,
            StartedAtUtc = pairStart.AddMilliseconds(10), EndedAtUtc = pairStart.AddSeconds(1.01)
        };
        AudioLabEvidence.Export(primaryCapture);
        AudioLabEvidence.Export(secondaryCapture);
        AudioCaptureComparisonReport pair = AudioCaptureComparison.Compare(primaryCapture,
            secondaryCapture);
        Check(pair.NearConcurrentStarts && pair.BestEnvelopeCorrelation is > 0.9 &&
            pair.PrimaryMinusSecondaryRmsDb is > 5.9 and < 6.1 &&
            pair.PrimarySha256.Length == 64 && pair.SecondarySha256.Length == 64,
            "offline PRIMARY/SECONDARY comparison validates WAV identity, level and near-concurrent envelope");
        string primaryEvidencePath = primaryWav + ".json";
        string originalPrimaryEvidence = File.ReadAllText(primaryEvidencePath);
        bool rejectedHashMismatch = false;
        try
        {
            File.WriteAllText(primaryEvidencePath,
                originalPrimaryEvidence.Replace(pair.PrimarySha256, new string('0', 64),
                    StringComparison.OrdinalIgnoreCase));
            try { AudioCaptureComparison.Compare(primaryCapture, secondaryCapture); }
            catch (InvalidDataException) { rejectedHashMismatch = true; }
        }
        finally { File.WriteAllText(primaryEvidencePath, originalPrimaryEvidence); }
        Check(rejectedHashMismatch,
            "comparison rejects changed WAV evidence hash instead of reporting forged provenance");
        AudioCaptureComparisonReport sequential = AudioCaptureComparison.Compare(primaryCapture,
            secondaryCapture with { StartedAtUtc = pairStart.AddSeconds(5),
                EndedAtUtc = pairStart.AddSeconds(6) });
        Check(!sequential.NearConcurrentStarts && sequential.BestEnvelopeCorrelation is null &&
            sequential.BestEnvelopeLagMilliseconds is null,
            "separate performances do not produce a fabricated lag or correlation");
        string silentWav = Path.Combine(audioTestDirectory, "test-secondary-silent.wav");
        using (var silentWriter = new FloatWaveWriter(silentWav, pairRate, 2))
            silentWriter.Write(new float[441 * 2]);
        var silentCapture = secondaryCapture with
        {
            WavPath = silentWav, FramesCaptured = 441,
            Duration = TimeSpan.FromSeconds(0.01)
        };
        AudioCaptureComparisonReport silentComparison = AudioCaptureComparison.Compare(
            primaryCapture, silentCapture);
        Check(silentComparison.PrimaryMinusSecondaryRmsDb is null &&
            silentComparison.SecondaryRmsDbfs is null &&
            JsonSerializer.Serialize(silentComparison).Contains("SecondaryRmsDbfs"),
            "silent capture comparison remains JSON-safe and does not invent a finite dB difference");
        var compareVm = new MainViewModel(AmplifierSessionFactory.CreateSimulation(), approval, presetDirectory,
            audioOutputDirectory: audioTestDirectory);
        Check(compareVm.AudioPrimaryComparisons.Count == 1 &&
            compareVm.AudioSecondaryComparisons.Count == 1 &&
            !compareVm.CompareAudioCapturesCommand.CanExecute(null),
            "comparison finds only verified PRIMARY and SECONDARY capture evidence and needs explicit selection");
        compareVm.SelectedPrimaryComparison = compareVm.AudioPrimaryComparisons[0];
        compareVm.SelectedSecondaryComparison = compareVm.AudioSecondaryComparisons[0];
        Check(compareVm.CompareAudioCapturesCommand.CanExecute(null),
            "comparison becomes available for explicitly chosen source WAVs");
        await compareVm.CompareAudioCapturesCommand.ExecuteAsync();
        string exportedComparison = Directory.EnumerateFiles(audioTestDirectory,
            "toneforge-primary-secondary-comparison-*.json").Single();
        Check(compareVm.AudioComparisonStatus.Contains("RMS") &&
            compareVm.AudioComparisonStatus.Contains("fiziksel gecikme değil") &&
            File.Exists(exportedComparison) &&
            File.ReadAllText(exportedComparison).Contains("PrimaryMinusSecondaryRmsDb"),
            "Audio Lab exports bounded paired WAV evidence without physical render or MIDI");
        await compareVm.ShutdownAsync();
        string verifiedAudioDirectory = Path.GetFullPath(audioTestDirectory);
        if (!verifiedAudioDirectory.StartsWith(Path.GetFullPath(Path.GetTempPath()),
                StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(verifiedAudioDirectory).StartsWith("toneforge-audiolab-ui-",
                StringComparison.Ordinal))
            throw new InvalidOperationException("Test Audio Lab dizini beklenen geçici alanın dışında.");
        if (Directory.Exists(verifiedAudioDirectory))
            Directory.Delete(verifiedAudioDirectory, recursive: true);

        string verifiedPresetDirectory = Path.GetFullPath(presetDirectory);
        string expectedTempPrefix = Path.GetFullPath(Path.GetTempPath());
        if (!verifiedPresetDirectory.StartsWith(expectedTempPrefix,
                StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(verifiedPresetDirectory).StartsWith("toneforge-phase5-ui-",
                StringComparison.Ordinal))
            throw new InvalidOperationException("Test preset dizini beklenen geçici alanın dışında.");
        if (Directory.Exists(verifiedPresetDirectory))
            Directory.Delete(verifiedPresetDirectory, recursive: true);

        var modelGate = new FakeHardwareSession(new DeviceSnapshot
        {
            State = ConnectionState.Connected, TemporaryGain = 96
        });
        var modelVm = new MainViewModel(modelGate, approval, presetDirectory,
            audioOutputDirectory: audioTestDirectory);
        modelVm.MasterLowConfirmed = true;
        Check(!modelVm.GainExperimentCommand.CanExecute(null),
            "hardware Gain requires physical model confirmation");
        modelVm.PhysicalKatana50Confirmed = true;
        Check(modelVm.GainExperimentCommand.CanExecute(null),
            "hardware Gain gate can open only after both confirmations");
        await modelVm.ShutdownAsync();

        var lockedHardware = new FakeHardwareSession(new DeviceSnapshot
        {
            State = ConnectionState.Connected, TemporaryGain = 96,
            GainWriteLocked = true, GainWriteLockReason = "Journal unresolved"
        });
        var lockedVm = new MainViewModel(lockedHardware, approval, presetDirectory,
            audioOutputDirectory: audioTestDirectory);
        lockedVm.MasterLowConfirmed = true;
        lockedVm.PhysicalKatana50Confirmed = true;
        Check(!lockedVm.GainExperimentCommand.CanExecute(null) &&
            lockedVm.GainGateReason.Contains("Journal unresolved"),
            "unresolved journal disables Gain in UI");
        await lockedVm.ShutdownAsync();

        var delayed = new FakeHardwareSession { DelayDisconnect = true };
        var closeVm = new MainViewModel(delayed, approval, presetDirectory,
            audioOutputDirectory: audioTestDirectory);
        Task closeOne = closeVm.ShutdownAsync();
        Task closeTwo = closeVm.ShutdownAsync();
        if (!ReferenceEquals(closeOne, closeTwo) || closeOne.IsCompleted)
            throw new InvalidOperationException("Repeated close did not await one pending shutdown.");
        delayed.ReleaseDisconnect();
        await Task.WhenAll(closeOne, closeTwo);
        Check(closeOne.IsCompletedSuccessfully && closeTwo.IsCompletedSuccessfully,
            "repeated close waits for one finished shutdown");
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException("FAILED: " + name);
        passed++;
        Console.WriteLine("PASS " + name);
    }

    private sealed class TestConfirmation : IGainExperimentConfirmation
    {
        public bool Approved { get; set; }
        public int Count { get; private set; }
        public bool Confirm(bool isSimulation)
        {
            if (!isSimulation) throw new InvalidOperationException("Hardware modal reached in a simulation test.");
            Count++;
            return Approved;
        }
    }

    private sealed class FakeHardwareSession : IAmplifierSession
    {
        private readonly TaskCompletionSource disconnect =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public FakeHardwareSession(DeviceSnapshot? initial = null) =>
            CurrentSnapshot = initial ?? new DeviceSnapshot { State = ConnectionState.Disconnected };
        public bool DelayDisconnect { get; set; }
        public bool IsSimulation => false;
        public DeviceSnapshot Snapshot => CurrentSnapshot;
        public DeviceSnapshot CurrentSnapshot { get; private set; }
        public IReadOnlyList<TrafficEntry> Traffic => Array.Empty<TrafficEntry>();
        public event EventHandler? StateChanged;
        public Task ConnectAsync(CancellationToken token) => Task.CompletedTask;
        public Task<DeviceSnapshot> RefreshAsync(CancellationToken token) =>
            Task.FromResult(CurrentSnapshot);
        public Task DisconnectAsync()
        {
            CurrentSnapshot = new DeviceSnapshot { State = ConnectionState.Disconnected };
            StateChanged?.Invoke(this, EventArgs.Empty);
            return DelayDisconnect ? disconnect.Task : Task.CompletedTask;
        }
        public Task<GainExperimentResult> RunGainExperimentAsync(bool confirmed,
            bool physicalKatana50Confirmed,
            CancellationToken token) => throw new InvalidOperationException("Unexpected hardware write.");
        public void ReleaseDisconnect() => disconnect.TrySetResult();
        public void Dispose() { }
    }
}
