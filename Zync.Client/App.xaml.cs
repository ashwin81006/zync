using Microsoft.Extensions.DependencyInjection;

namespace Zync.Client;

public partial class App : Application
{
	public App()
	{
		InitializeComponent();
	}

	protected override Window CreateWindow(IActivationState? activationState)
	{
		var window = new Window(new AppShell());

#if WINDOWS || MACCATALYST
		window.Width = 960;
		window.Height = 640;
		window.MinimumWidth = 420;
		window.MinimumHeight = 580;
#endif

		return window;
	}
}
