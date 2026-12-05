using System.Windows.Input;
using Zync.Client.Services;
using Zync.Client.Views;
using Zync.Contracts.Enums;
using Zync.Contracts.Models;

namespace Zync.Client.ViewModels;

public class HomeViewModel : BaseViewModel
{
    private readonly ISessionService _sessionService;
    private string _statusText = "Idle — Ready to start";

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public ICommand NavigateToSendFilesCommand { get; }
    public ICommand NavigateToSendImagesCommand { get; }
    public ICommand NavigateToSendTextCommand { get; }
    public ICommand NavigateToReceiveCommand { get; }

    public HomeViewModel(ISessionService sessionService)
    {
        _sessionService = sessionService;
        _sessionService.SessionChanged += OnSessionChanged;

        UpdateStatus(_sessionService.CurrentSession);

        NavigateToSendFilesCommand = new Command(async () => await Shell.Current.GoToAsync($"{nameof(SendPage)}?mode=file"));
        NavigateToSendImagesCommand = new Command(async () => await Shell.Current.GoToAsync($"{nameof(SendPage)}?mode=image"));
        NavigateToSendTextCommand = new Command(async () => await Shell.Current.GoToAsync($"{nameof(SendPage)}?mode=text"));
        NavigateToReceiveCommand = new Command(async () => await Shell.Current.GoToAsync(nameof(ReceivePage)));
    }

    private void OnSessionChanged(object? sender, TransferSession session)
    {
        MainThread.BeginInvokeOnMainThread(() => UpdateStatus(session));
    }

    private void UpdateStatus(TransferSession session)
    {
        StatusText = session.State switch
        {
            SessionState.Idle => "Idle — Ready to start",
            SessionState.WaitingForScan => $"Waiting for scan ({session.Role})",
            SessionState.Paired => $"Paired ({session.Role})",
            SessionState.AwaitingApproval => "Awaiting receiver approval",
            SessionState.Transferring => "Transferring batch...",
            SessionState.Verifying => "Verifying SHA-256...",
            SessionState.Completed => "Completed",
            SessionState.Cancelled => "Cancelled",
            SessionState.Failed => string.IsNullOrWhiteSpace(session.FailureReason) ? "Failed" : $"Failed: {session.FailureReason}",
            _ => session.State.ToString()
        };
    }
}
