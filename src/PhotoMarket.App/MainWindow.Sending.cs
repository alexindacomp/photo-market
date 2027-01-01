using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using PhotoMarket.Core;
using Windows.ApplicationModel.DataTransfer;

namespace PhotoMarket.App;

/// <summary>Passing files to other programs and dragging them in and out.</summary>
public sealed partial class MainWindow
{
    private readonly Messengers _messengers = new();

    private async void OnCopy(object sender, RoutedEventArgs e) => await CopyAsync();

    private async void OnCopyKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (EditorHost.Child is not null || !ViewModel.ShowGallery) // On other pages the keys belong to the text fields.
            return;
        args.Handled = true;
        await CopyAsync();
    }

    private Task CopyAsync() => SendAsync(async files =>
    {
        await _sharing.CopyAsync(files);
        ViewModel.Notify("Скопировано. Вставьте в чат или письмо через Ctrl+V.", InfoBarSeverity.Success);
    });

    private async void OnShare(object sender, RoutedEventArgs e) => await SendAsync(async files =>
    {
        switch (await new SendDialog(files, _messengers) { XamlRoot = Root.XamlRoot }.AskAsync())
        {
            case SendTarget.Telegram:
                await SendToMessengerAsync(Messenger.Telegram, files);
                break;
            case SendTarget.WhatsApp:
                await SendToMessengerAsync(Messenger.WhatsApp, files);
                break;
            case SendTarget.Viber:
                await SendToMessengerAsync(Messenger.Viber, files);
                break;
            case SendTarget.Gmail:
                await SendMailAsync(files);
                break;
            case SendTarget.Phone:
                await OpenPhoneTransferAsync(files);
                break;
            case SendTarget.Clipboard:
                await CopyAsync();
                break;
            case SendTarget.Other:
                await _sharing.ShareAsync(files);
                break;
        }
    });

    private async Task SendToMessengerAsync(Messenger messenger, IReadOnlyList<MediaItem> files)
    {
        var outcome = await _messengers.SendAsync(messenger, [.. files.Select(f => f.Path)], () => _sharing.CopyAsync(files));
        ViewModel.Notify(outcome == SendOutcome.Opened
            ? $"Файлы переданы в {messenger}. Выберите там чат и подтвердите отправку."
            : $"Файлы скопированы. Откройте нужный чат в {messenger} и нажмите Ctrl+V.", InfoBarSeverity.Success);
    }

    private async Task SendMailAsync(IReadOnlyList<MediaItem> files)
    {
        if (_gmail.Address is null)
            await ShowGoogleAsync(() => _gmail.Address is not null);
        if (_gmail.Address is null)
            return;
        var dialog = new MailDialog(_gmail, files) { XamlRoot = Root.XamlRoot };
        await dialog.ShowAsync();
        if (dialog.IsSent)
            ViewModel.Notify("Письмо отправлено.", InfoBarSeverity.Success);
        else if (dialog.IsInterrupted)
            ViewModel.Notify("Отправка прервана. Проверьте папку «Отправленные»: письмо могло успеть уйти.", InfoBarSeverity.Warning);
    }

    private async Task SendAsync(Func<IReadOnlyList<MediaItem>, Task> send)
    {
        if (!ViewModel.CanSend)
            return;
        var files = ViewModel.Selection;
        ViewModel.IsNoticeOpen = false;
        try
        {
            await send(files);
        }
        catch (ServiceException ex)
        {
            ViewModel.Notify(ex.Message, InfoBarSeverity.Error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            ViewModel.Notify($"Не удалось передать файлы. {ex.Message} (код 0x{ex.HResult:X8})", InfoBarSeverity.Error);
        }
    }

    private void OnDragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        if (!ViewModel.CanSend)
        {
            e.Cancel = true;
            return;
        }
        try
        {
            // The event has no deferral, and messengers expect finished files at once, so we wait here.
            var files = e.Items.OfType<MediaItem>().ToList();
            e.Data.SetStorageItems(Task.Run(() => FileSharing.ToStorageFilesAsync(files)).GetAwaiter().GetResult());
            e.Data.RequestedOperation = DataPackageOperation.Copy;
            _draggingOwnItems = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            e.Cancel = true;
            ViewModel.Notify($"Не удалось перетащить файлы: {ex.Message}", InfoBarSeverity.Error);
        }
    }

    private void OnDragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args) => _draggingOwnItems = false;

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (_draggingOwnItems || !e.DataView.Contains(StandardDataFormats.StorageItems))
            return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Добавить в сендбокс";
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (_draggingOwnItems || !e.DataView.Contains(StandardDataFormats.StorageItems))
            return;
        var items = await e.DataView.GetStorageItemsAsync();
        await ViewModel.ImportAsync([.. items.Select(i => i.Path).Where(p => p.Length > 0)]);
    }
}
