using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Provider;
using Zync.Client.Services;
using Zync.Contracts.Enums;
using Zync.Contracts.Models;
using AndroidUri = Android.Net.Uri;

namespace Zync.Client;

[Activity(
    Theme = "@style/Maui.SplashTheme",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
[IntentFilter(
    [Intent.ActionSend, Intent.ActionSendMultiple],
    Categories = [Intent.CategoryDefault],
    DataMimeTypes = ["*/*", "image/*", "text/plain"])]
public class MainActivity : MauiAppCompatActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        HandleShareIntent(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        HandleShareIntent(intent);
    }

    private void HandleShareIntent(Intent? intent)
    {
        if (intent is null)
            return;

        var action = intent.Action;
        if (action != Intent.ActionSend && action != Intent.ActionSendMultiple)
            return;

        var sharedService = IPlatformApplication.Current?.Services.GetService<ISharedContentService>();
        if (sharedService is null)
            return;

        var type = intent.Type ?? string.Empty;

        // 1. Shared text / URL (Chrome, Notes, etc.)
        if (action == Intent.ActionSend && type == "text/plain")
        {
            var sharedText = intent.GetStringExtra(Intent.ExtraText);
            if (!string.IsNullOrWhiteSpace(sharedText))
            {
                sharedService.SetPending(TransferBatchType.LinkOrText, [TransferItem.FromLinkOrText(sharedText)]);
                return;
            }
        }

        // 2. Shared single or multiple files/images
        var uris = new List<AndroidUri>();
        if (action == Intent.ActionSend)
        {
            var singleUri = GetParcelableExtraCompat<AndroidUri>(intent, Intent.ExtraStream);
            if (singleUri is not null)
                uris.Add(singleUri);
        }
        else if (action == Intent.ActionSendMultiple)
        {
            var multiUris = GetParcelableArrayListExtraCompat<AndroidUri>(intent, Intent.ExtraStream);
            if (multiUris is not null)
                uris.AddRange(multiUris);
        }

        if (uris.Count == 0)
            return;

        bool isImageBatch = type.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
        var items = new List<TransferItem>();

        foreach (var uri in uris)
        {
            var item = CopyUriToCache(uri, isImageBatch);
            if (item is not null)
                items.Add(item);
        }

        if (items.Count > 0)
        {
            var batchType = isImageBatch ? TransferBatchType.Image : TransferBatchType.File;
            sharedService.SetPending(batchType, items);
        }
    }

    private TransferItem? CopyUriToCache(AndroidUri uri, bool isImage)
    {
        try
        {
            var fileName = ResolveDisplayName(uri) ?? $"shared_{Guid.NewGuid():N}";
            var extension = Path.GetExtension(fileName);
            var cacheDir = Path.Combine(FileSystem.CacheDirectory, "zync-shared");
            Directory.CreateDirectory(cacheDir);
            var destPath = Path.Combine(cacheDir, $"{Guid.NewGuid():N}_{Path.GetFileName(fileName)}");

            using var input = ContentResolver?.OpenInputStream(uri);
            if (input is null)
                return null;

            using (var output = File.Create(destPath))
            {
                input.CopyTo(output);
            }

            long size = new FileInfo(destPath).Length;
            return TransferItem.FromFile(fileName, extension, destPath, size, isImage);
        }
        catch
        {
            return null;
        }
    }

    private string? ResolveDisplayName(AndroidUri uri)
    {
        try
        {
            using var cursor = ContentResolver?.Query(uri, [IOpenableColumns.DisplayName], null, null, null);
            if (cursor is not null && cursor.MoveToFirst())
            {
                int idx = cursor.GetColumnIndex(IOpenableColumns.DisplayName);
                if (idx >= 0)
                    return cursor.GetString(idx);
            }
        }
        catch
        {
            // Fallback below
        }

        return uri.LastPathSegment;
    }

    private static T? GetParcelableExtraCompat<T>(Intent intent, string name) where T : Java.Lang.Object
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            return intent.GetParcelableExtra(name, Java.Lang.Class.FromType(typeof(T))) as T;

#pragma warning disable CA1422
        return intent.GetParcelableExtra(name) as T;
#pragma warning restore CA1422
    }

    private static List<T>? GetParcelableArrayListExtraCompat<T>(Intent intent, string name) where T : Java.Lang.Object
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            return intent.GetParcelableArrayListExtra(name, Java.Lang.Class.FromType(typeof(T)))?.Cast<T>().ToList();

#pragma warning disable CA1422
        return intent.GetParcelableArrayListExtra(name)?.Cast<T>().ToList();
#pragma warning restore CA1422
    }
}
