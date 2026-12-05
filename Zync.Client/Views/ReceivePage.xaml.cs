using Microsoft.Maui.Controls;
using Zync.Client.ViewModels;

namespace Zync.Client.Views;

public partial class ReceivePage : ContentPage
{
    private readonly ReceiveViewModel _viewModel;

    public ReceivePage(ReceiveViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = viewModel;
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _viewModel.CleanupIfWaiting();
    }
}
