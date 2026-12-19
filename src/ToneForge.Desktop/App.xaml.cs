using System.Windows;
using ToneForge.AppCore;
using ToneForge.Desktop.ViewModels;

namespace ToneForge.Desktop;

public partial class App : Application
{
    // An empty, ambiguous or mistyped command line must stay offline.
    internal static bool HardwareRequested(string[] args) => args is ["--hardware"];

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var viewModel = new MainViewModel(
            HardwareRequested(e.Args) ? AmplifierSessionFactory.CreateHardware()
                                      : AmplifierSessionFactory.CreateSimulation(),
            new GainExperimentConfirmation());
        var window = new MainWindow { DataContext = viewModel };
        MainWindow = window;
        window.Show();
        _ = viewModel.InitializeAsync();
    }
}
