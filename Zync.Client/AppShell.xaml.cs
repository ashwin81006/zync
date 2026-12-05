using Zync.Client.Views;

namespace Zync.Client;

public partial class AppShell : Shell
{
    public AppShell()
    {
        InitializeComponent();

        Routing.RegisterRoute(nameof(SendPage), typeof(SendPage));
        Routing.RegisterRoute(nameof(ReceivePage), typeof(ReceivePage));
        Routing.RegisterRoute(nameof(QrScannerPage), typeof(QrScannerPage));
    }
}
