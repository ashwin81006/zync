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
    private const int OpenDocumentRequestCode = 9042;
    private static TaskCompletionSource<IReadOnlyList<TransferItem>>? _pendingPickTcs;
    private static bool _pendingPickIsImage;
    private static WeakReference<MainActivity>? _currentActivity;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _currentActivity = new WeakReference<MainActivity>(this);
        HandleShareIntent(Intent);
    }

    protected override void OnResume()
    {
        base.OnResume();
        _currentActivity = new WeakReference<MainActivity>(this);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        HandleShareIntent(intent);
    }

    public static Task<IReadOnlyList<TransferItem>> PickDocumentsAsync(string mimeType, bool isImage)
    {
        if (_currentActivity is null || !_currentActivity.TryGetTarget(out var activity))
            return Task.FromResult<IReadOnlyList<TransferItem>>(Array.Empty<TransferItem>());

        _pendingPickTcs?.TrySetCanceled();
        var tcs = new TaskCompletionSource<IReadOnlyList<TransferItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingPickTcs = tcs;
        _pendingPickIsImage = isImage;

        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType(mimeType);
        intent.PutExtra(Intent.ExtraAllowMultiple, true);
        intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantPersistableUriPermission);

#pragma warning disable CA1422
        activity.StartActivityForResult(intent, OpenDocumentRequestCode);
#pragma warning restore CA1422

        return tcs.Task;
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);

        if (requestCode != OpenDocumentRequestCode)
            return;

        var tcs = Interlocked.Exchange(ref _pendingPickTcs, null);
        if (tcs is null)
            return;

        if (resultCode != Result.Ok || data is null)
        {
            tcs.TrySetResult(Array.Empty<TransferItem>());
            return;
        }

        bool isImage = _pendingPickIsImage;
        var uris = new List<AndroidUri>();

        if (data.ClipData is { ItemCount: > 0 } clip)
        {
            for (int i = 0; i < clip.ItemCount; i++)
            {
                var uri = clip.GetItemAt(i)?.Uri;
                if (uri is not null)
                    uris.Add(uri);
            }
        }
        else if (data.Data is not null)
        {
            uris.Add(data.Data);
        }

        var flags = data.Flags & ActivityFlags.GrantReadUriPermission;
        _ = Task.Run(() =>
        {
            var items = new List<TransferItem>(uris.Count);
            foreach (var uri in uris)
            {
                try
                {
                    if (flags != 0)
                        ContentResolver?.TakePersistableUriPermission(uri, ActivityFlags.GrantReadUriPermission);
                }
                catch
                {
                    // Persistable permission is optional; temporary read grant still works for the session
                }

                var item = BuildTransferItemFromUri(uri, isImage);
                if (item is not null)
                    items.Add(item);
            }

            tcs.TrySetResult(items);
        });
    }

    private TransferItem? BuildTransferItemFromUri(AndroidUri uri, bool isImage)
    {
        try
        {
            var (fileName, sizeBytes) = ResolveUriMetadata(uri);
            fileName ??= $"file_{Guid.NewGuid():N}";
            var extension = Path.GetExtension(fileName);
            return TransferItem.FromFile(fileName, extension, uri.ToString() ?? string.Empty, sizeBytes, isImage);
        }
        catch
        {
            return null;
        }
    }

    private (string? Name, long Size) ResolveUriMetadata(AndroidUri uri)
    {
        string? name = null;
        long size = 0;

        try
        {
            using var cursor = ContentResolver?.Query(
                uri,
                [IOpenableColumns.DisplayName, IOpenableColumns.Size],
                null,
                null,
                null);

            if (cursor is not null && cursor.MoveToFirst())
            {
                int nameIdx = cursor.GetColumnIndex(IOpenableColumns.DisplayName);
                if (nameIdx >= 0 && !cursor.IsNull(nameIdx))
                    name = cursor.GetString(nameIdx);

                int sizeIdx = cursor.GetColumnIndex(IOpenableColumns.Size);
                if (sizeIdx >= 0 && !cursor.IsNull(sizeIdx))
                    size = cursor.GetLong(sizeIdx);
            }
        }
        catch
        {
            // Fallback below
        }

        if (size <= 0)
        {
            try
            {
                using var afd = ContentResolver?.OpenAssetFileDescriptor(uri, "r");
                if (afd is not null && afd.Length > 0)
                    size = afd.Length;
            }
            catch
            {
                // Keep 0 if unknown
            }
        }

        name ??= uri.LastPathSegment;
        return (name, Math.Max(size, 0));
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

        _ = Task.Run(() =>
        {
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
        });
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
