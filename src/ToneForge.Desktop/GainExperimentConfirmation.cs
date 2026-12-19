using System.Windows;
using ToneForge.Desktop.ViewModels;

namespace ToneForge.Desktop;

internal sealed class GainExperimentConfirmation : IGainExperimentConfirmation
{
    public bool Confirm(bool isSimulation)
    {
        string environment = isSimulation ? "SANAL KATANA" : "GERÇEK KATANA USB";
        string message = $"{environment} üzerinde geçici Gain deneyi yapılacak.\n\n" +
            "Önce ham Gain 96 olarak tekrar okunacak. Değer 95'e indirilip RQ1 ile doğrulanacak; " +
            "ardından 96 geri yüklenecek ve tekrar okunacak.\n\n" +
            (isSimulation ? "" :
                "Amfinin FİZİKSEL MODEL ETİKETİNDE KATANA-50 yazdığını şimdi doğruladınız mı?\n\n") +
            (isSimulation ? "Bu işlem yalnız sanal adaptörde yürütülecek.\n\n" :
                "MASTER ses düğmesi düşük mü? Amfi kullanımını ve ses düzeyini güvenli tuttunuz mu?\n\n") +
            "Beklenmeyen yanıt veya bağlantı kaybında ek yazma durur. Deneyi başlatmak istiyor musunuz?";
        return MessageBox.Show(message, "TONEFORGE · Gain deney onayı",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }
}
