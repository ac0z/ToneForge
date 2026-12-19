using System.IO;
using System.Windows.Controls;
using System.Windows.Threading;
using ToneForge.AppCore;
using ToneForge.Desktop.ViewModels;

namespace ToneForge.Desktop.Validation;

internal static class PresetComparisonChecks
{
    internal static async Task RunAsync(MainViewModel vm, SimulatedAmplifierSession simulator,
        MainWindow window, string directory, Action<bool, string> check)
    {
        var pickerA = (ComboBox)window.FindName("PresetPickerA");
        var pickerB = (ComboBox)window.FindName("PresetPickerB");
        var button = (Button)window.FindName("ComparePresetsButton");
        var toggle = (CheckBox)window.FindName("PresetDifferencesOnly");
        var table = (DataGrid)window.FindName("PresetComparisonTable");
        var comparison = vm.PresetComparison;
        check(!button.IsEnabled && !toggle.IsEnabled && table.IsReadOnly &&
            !comparison.HasResult && comparison.Choices.Count == 1,
            "comparison needs two saved presets and starts with an empty read-only table");

        var store = new ToneForgePresetStore(directory);
        var a = store.Save(new ToneForgePreset
        {
            Name = "Test", AmplifierModel = "Virtual",
            ParameterRawValues = new() { ["PanelGain"] = 11, ["TemporaryGain"] = 69, ["Volume"] = 0 },
            EqRawValues = new() { ["Bass"] = 0 }
        });
        var b = store.Save(new ToneForgePreset
        {
            Name = "Test", AmplifierModel = "Virtual", AmpTypeRaw = 0,
            ParameterRawValues = new() { ["PanelGain"] = 0, ["TemporaryGain"] = 71, ["Bass"] = 0 }
        });
        string pathA = Path.Combine(directory, $"{a.Id:N}.json");
        string pathB = Path.Combine(directory, $"{b.Id:N}.json");
        byte[] originalA = File.ReadAllBytes(pathA), originalB = File.ReadAllBytes(pathB);
        int traffic = simulator.Traffic.Count;
        var editor = (vm.SelectedPreset, vm.PresetName, vm.PresetNotes, vm.PresetTags,
            vm.PresetPreview, vm.PedalboardStatus, vm.SoftwareChainSummary);
        await comparison.RefreshCommand.ExecuteAsync();
        var first = comparison.Choices.Single(p => p.Id == a.Id);
        var second = comparison.Choices.Single(p => p.Id == b.Id);
        pickerA.SetCurrentValue(ComboBox.SelectedItemProperty, first);
        pickerB.SetCurrentValue(ComboBox.SelectedItemProperty, first);
        await Dispatcher.Yield(DispatcherPriority.Background);
        check(!button.IsEnabled && comparison.Left == first && comparison.Right == first,
            "selecting the same preset twice cannot compare it with itself");
        pickerB.SetCurrentValue(ComboBox.SelectedItemProperty, second);
        await Dispatcher.Yield(DispatcherPriority.Background);
        check(button.IsEnabled && button.Command == comparison.CompareCommand &&
            comparison.Left == first && comparison.Right == second,
            "A and B selections are independent even when the preset names match");
        await comparison.CompareCommand.ExecuteAsync();
        await Dispatcher.Yield(DispatcherPriority.Background);
        window.UpdateLayout();
        PresetDifferenceRow Row(string key) => comparison.Rows.Single(row => row.Difference.Key == key);
        check(table.Items.Count == 5 && toggle.IsEnabled && comparison.Status.Contains("2 değişti") &&
            Row("PanelGain") is { Name: "Panel Gain", A: "11", B: "0" } &&
            Row("TemporaryGain") is { Name: "Geçici Gain", A: "69", B: "71" },
            "comparison displays panel and temporary gain separately with raw values");
        check(Row("Volume") is { A: "0", B: "—", Difference.Change: SnapshotChange.Removed } &&
            Row("AmpType") is { A: "—", B: "0", Difference.Change: SnapshotChange.Added } &&
            Row("Bass").Difference.Change == SnapshotChange.Unchanged,
            "an absent value differs from zero in both directions");
        toggle.SetCurrentValue(CheckBox.IsCheckedProperty, true);
        await Dispatcher.Yield(DispatcherPriority.Background);
        check(table.Items.Count == 4 && comparison.Rows.All(row => row.Difference.Change != SnapshotChange.Unchanged)
            && comparison.Status.Contains("1 aynı"), "filtering preserves counts for all saved fields");
        check(File.ReadAllBytes(pathA).SequenceEqual(originalA) && File.ReadAllBytes(pathB).SequenceEqual(originalB),
            "reading and filtering do not modify either saved preset");

        comparison.Right = null;
        check(!comparison.HasResult && comparison.Rows.Count == 0 && !comparison.CompareCommand.CanExecute(null),
            "a selection change clears stale rows immediately");
        comparison.Right = second;
        b.ParameterRawValues["PanelGain"] = 128;
        store.Save(b);
        await comparison.CompareCommand.ExecuteAsync();
        check(!comparison.HasResult && comparison.Status.Contains("değişti"),
            "replacing a saved preset requires a refreshed selection");
        await comparison.RefreshCommand.ExecuteAsync();
        await comparison.CompareCommand.ExecuteAsync();
        check(Row("PanelGain").Difference.Change == SnapshotChange.Invalid && comparison.Status.Contains("1 geçersiz"),
            "out-of-range readings are marked invalid and remain visible under the differences filter");
        File.WriteAllText(pathB, "{}");
        await comparison.CompareCommand.ExecuteAsync();
        check(!comparison.HasResult && comparison.Rows.Count == 0 && comparison.Status.Contains("geçersiz"),
            "corrupt preset files clear previously successful results");
        await comparison.RefreshCommand.ExecuteAsync();
        check(comparison.Right == null && comparison.LibraryWarning.Contains("1 kayıt"),
            "refresh removes unreadable choices and explains the omission");
        check(simulator.Traffic.Count == traffic && editor == (vm.SelectedPreset, vm.PresetName, vm.PresetNotes,
            vm.PresetTags, vm.PresetPreview, vm.PedalboardStatus, vm.SoftwareChainSummary),
            "preset comparison never edits the current draft, changes the board or generates MIDI traffic");
    }
}
