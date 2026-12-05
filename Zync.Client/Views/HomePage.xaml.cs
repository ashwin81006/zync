using Microsoft.Maui.Controls;

namespace Zync.Client.Views;

public partial class HomePage : ContentPage
{
    public HomePage()
    {
        InitializeComponent();
    }

    private async void OnSendTapped(object? sender, TappedEventArgs e)
    {
        await Shell.Current.GoToAsync("//SendPage");
    }

    private async void OnReceiveTapped(object? sender, TappedEventArgs e)
    {
        await Shell.Current.GoToAsync("//ReceivePage");
    }
}
