using Microsoft.Maui.Controls;
using Zync.Client.ViewModels;

namespace Zync.Client.Views;

public partial class SendPage : ContentPage
{
    private readonly SendViewModel _viewModel;

    public SendPage(SendViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = viewModel;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _viewModel.TrySubmitPreparedBatch();
    }
}
