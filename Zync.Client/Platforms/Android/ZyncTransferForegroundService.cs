using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.Net.Wifi;
using Android.OS;
using AndroidX.Core.App;

namespace Zync.Client.Platforms.Android;

[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeDataSync)]
public class ZyncTransferForegroundService : Service
{
    private const string ChannelId = "zync_transfer_channel";
    private const int NotificationId = 4107;

    private PowerManager.WakeLock? _wakeLock;
    private WifiManager.WifiLock? _wifiLock;

    public static void Start(string? message = null)
    {
        try
        {
            var context = Platform.AppContext;
            var intent = new Intent(context, typeof(ZyncTransferForegroundService));
            intent.PutExtra("message", message ?? "Transferring files over local Wi-Fi...");

            if (OperatingSystem.IsAndroidVersionAtLeast(26))
                context.StartForegroundService(intent);
            else
                context.StartService(intent);
        }
        catch
        {
            // Best-effort foreground service start
        }
    }

    public static void Stop()
    {
        try
        {
            var context = Platform.AppContext;
            var intent = new Intent(context, typeof(ZyncTransferForegroundService));
            context.StopService(intent);
        }
        catch
        {
            // Best-effort foreground service stop
        }
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        EnsureNotificationChannel();

        var message = intent?.GetStringExtra("message") ?? "Transferring files over local Wi-Fi...";
        var notification = new NotificationCompat.Builder(this, ChannelId)
            .SetContentTitle("Zync transfer in progress")!
            .SetContentText(message)!
            .SetSmallIcon(Resource.Mipmap.appicon)!
            .SetOngoing(true)!
            .SetSilent(true)!
            .SetPriority(NotificationCompat.PriorityLow)!
            .Build()!;

        if (OperatingSystem.IsAndroidVersionAtLeast(29))
            StartForeground(NotificationId, notification, ForegroundService.TypeDataSync);
        else
            StartForeground(NotificationId, notification);

        AcquireLocks();
        return StartCommandResult.Sticky;
    }

    public override void OnDestroy()
    {
        ReleaseLocks();
        base.OnDestroy();
    }

    private void EnsureNotificationChannel()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
            return;

        var manager = GetSystemService(NotificationService) as NotificationManager;
        if (manager is null || manager.GetNotificationChannel(ChannelId) is not null)
            return;

        var channel = new NotificationChannel(ChannelId, "Zync Transfers", NotificationImportance.Low)
        {
            Description = "Keeps encrypted Wi-Fi file transfers active in the background."
        };
        manager.CreateNotificationChannel(channel);
    }

    private void AcquireLocks()
    {
        try
        {
            if (_wakeLock is null)
            {
                var pm = GetSystemService(PowerService) as PowerManager;
                _wakeLock = pm?.NewWakeLock(WakeLockFlags.Partial, "Zync::TransferWakeLock");
                _wakeLock?.SetReferenceCounted(false);
            }

            if (_wakeLock is not null && !_wakeLock.IsHeld)
                _wakeLock.Acquire();
        }
        catch { }

        try
        {
            if (_wifiLock is null)
            {
                var wm = ApplicationContext?.GetSystemService(WifiService) as WifiManager;
#pragma warning disable CA1422
                _wifiLock = wm?.CreateWifiLock(global::Android.Net.WifiMode.FullHighPerf, "Zync::TransferWifiLock");
#pragma warning restore CA1422
                _wifiLock?.SetReferenceCounted(false);
            }

            if (_wifiLock is not null && !_wifiLock.IsHeld)
                _wifiLock.Acquire();
        }
        catch { }
    }

    private void ReleaseLocks()
    {
        try
        {
            if (_wakeLock is not null && _wakeLock.IsHeld)
                _wakeLock.Release();
            _wakeLock?.Dispose();
            _wakeLock = null;
        }
        catch { }

        try
        {
            if (_wifiLock is not null && _wifiLock.IsHeld)
                _wifiLock.Release();
            _wifiLock?.Dispose();
            _wifiLock = null;
        }
        catch { }
    }
}
