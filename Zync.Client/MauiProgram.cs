using Microsoft.Extensions.Logging;
using ZXing.Net.Maui.Controls;
using Zync.Client.Services;
using Zync.Client.ViewModels;
using Zync.Client.Views;

namespace Zync.Client;

public static class MauiProgram
{
	public static MauiApp CreateMauiApp()
	{
		var builder = MauiApp.CreateBuilder();
		builder
			.UseMauiApp<App>()
			.UseBarcodeReader()
			.ConfigureFonts(fonts =>
			{
				fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
				fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
			});

		builder.Services.AddSingleton<IFileSelectionService, FileSelectionService>();
		builder.Services.AddSingleton<ISessionService, SessionService>();
		builder.Services.AddSingleton<IQrService, QrService>();
		builder.Services.AddSingleton<IStorageService, StorageService>();
		builder.Services.AddSingleton<ISharedContentService, SharedContentService>();
		builder.Services.AddSingleton<PeerTransportService>();
		builder.Services.AddSingleton<IConnectionService>(sp => sp.GetRequiredService<PeerTransportService>());
		builder.Services.AddSingleton<ITransferService>(sp => sp.GetRequiredService<PeerTransportService>());

		builder.Services.AddTransient<HomeViewModel>();
		builder.Services.AddTransient<HomePage>();
		builder.Services.AddTransient<SendViewModel>();
		builder.Services.AddTransient<SendPage>();
		builder.Services.AddTransient<ReceiveViewModel>();
		builder.Services.AddTransient<ReceivePage>();
		builder.Services.AddTransient<QrScannerViewModel>();
		builder.Services.AddTransient<QrScannerPage>();

#if DEBUG
		builder.Logging.AddDebug();
#endif

		return builder.Build();
	}
}
