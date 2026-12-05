using Microsoft.Maui.Controls;
using Zync.Client.ViewModels;

namespace Zync.Client.Views;

public partial class HomePage : ContentPage
{
    public HomePage(HomeViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}
