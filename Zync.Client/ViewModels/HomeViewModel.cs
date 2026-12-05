using System.Windows.Input;
using Zync.Client.Views;

namespace Zync.Client.ViewModels;

public class HomeViewModel : BaseViewModel
{
    public ICommand NavigateToSendFilesCommand { get; }
    public ICommand NavigateToSendImagesCommand { get; }
    public ICommand NavigateToSendTextCommand { get; }
    public ICommand NavigateToReceiveCommand { get; }

    public HomeViewModel()
    {
        NavigateToSendFilesCommand = new Command(async () => await Shell.Current.GoToAsync($"{nameof(SendPage)}?mode=file"));
        NavigateToSendImagesCommand = new Command(async () => await Shell.Current.GoToAsync($"{nameof(SendPage)}?mode=image"));
        NavigateToSendTextCommand = new Command(async () => await Shell.Current.GoToAsync($"{nameof(SendPage)}?mode=text"));
        NavigateToReceiveCommand = new Command(async () => await Shell.Current.GoToAsync(nameof(ReceivePage)));
    }
}
