using System.Runtime.InteropServices;
using PhotoMarket.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace PhotoMarket.App;

/// <summary>Passes files to other programs: through the Share menu and the clipboard.</summary>
public sealed class FileSharing
{
    private const int ClipboardBusy = unchecked((int)0x800401D0); // CLIPBRD_E_CANT_OPEN

    private readonly nint _window;
    private List<IStorageItem> _pending = [];

    public FileSharing(nint window)
    {
        _window = window;
        DataTransferManagerInterop.GetForWindow(window).DataRequested += (_, args) =>
        {
            if (_pending.Count == 0)
                return;
            var data = args.Request.Data;
            data.Properties.Title = _pending.Count == 1 ? _pending[0].Name : $"Файлы ({_pending.Count})";
            data.RequestedOperation = DataPackageOperation.Copy;
            data.SetStorageItems(_pending);
        };
    }

    public async Task ShareAsync(IReadOnlyList<MediaItem> items)
    {
        _pending = await ToStorageFilesAsync(items);
        DataTransferManagerInterop.ShowShareUIForWindow(_window);
    }

    public async Task CopyAsync(IReadOnlyList<MediaItem> items)
    {
        var data = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        data.SetStorageItems(await ToStorageFilesAsync(items));
        await RetryWhileBusyAsync(() => Clipboard.SetContent(data));
        await RetryWhileBusyAsync(Clipboard.Flush); // The files stay on the clipboard after the program is closed.
    }

    public static async Task CopyTextAsync(string text)
    {
        var data = new DataPackage();
        data.SetText(text);
        await RetryWhileBusyAsync(() => Clipboard.SetContent(data));
        await RetryWhileBusyAsync(Clipboard.Flush);
    }

    /// <summary>All programs share the clipboard, and clipboard managers briefly occupy it right after a write.</summary>
    private static async Task RetryWhileBusyAsync(Action action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (COMException ex) when (ex.HResult == ClipboardBusy && attempt < 10)
            {
                await Task.Delay(50);
            }
        }
    }

    public static async Task<List<IStorageItem>> ToStorageFilesAsync(IReadOnlyList<MediaItem> items) =>
        [.. await Task.WhenAll(items.Select(i => StorageFile.GetFileFromPathAsync(i.Path).AsTask()))];
}
