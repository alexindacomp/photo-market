using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoMarket.Core;

namespace PhotoMarket.App;

public sealed partial class MailDialog : ContentDialog
{
    private readonly Gmail _gmail;
    private readonly IReadOnlyList<MediaItem> _files;
    private readonly bool _tooHeavy;
    private readonly CancellationTokenSource _closed = new();
    private bool _sending;

    public MailDialog(Gmail gmail, IReadOnlyList<MediaItem> files)
    {
        _gmail = gmail;
        _files = files;
        InitializeComponent();
        From.Text = $"От: {gmail.Address}";
        var size = files.Sum(f => f.Size);
        var names = string.Join(", ", files.Take(5).Select(f => f.Name)) + (files.Count > 5 ? $" и ещё {files.Count - 5}" : "");
        Attachments.Text = $"Вложения ({files.Count}, {FileSize.Format(size)}): {names}";
        _tooHeavy = size > Gmail.MaxAttachments;
        if (_tooHeavy)
            ShowStatus($"Gmail принимает вложения до {FileSize.Format(Gmail.MaxAttachments)}. Сначала сожмите файлы или выберите меньше.");
        UpdateSendButton();
        Closed += (_, _) => _closed.Cancel();
    }

    /// <summary>The message has been sent.</summary>
    public bool IsSent { get; private set; }

    /// <summary>The window was closed while sending, and it is unknown whether the message got through.</summary>
    public bool IsInterrupted => _sending && !IsSent;

    private void OnRecipientsChanged(object sender, TextChangedEventArgs e) => UpdateSendButton();

    private void UpdateSendButton() =>
        IsPrimaryButtonEnabled = !_sending && !_tooHeavy && MailDraft.ParseRecipients(To.Text) is not null;

    private async void OnSend(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true; // The window closes by itself when Gmail accepts the message.
        if (_sending || MailDraft.ParseRecipients(To.Text) is not { } recipients)
            return;
        SetSending(true);
        string error;
        try
        {
            await _gmail.SendAsync(new MailDraft(recipients, Subject.Text, Body.Text, _files),
                new Progress<double>(f => Sending.Value = f), _closed.Token);
            IsSent = true;
            Hide();
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is ServiceException or IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
            error = $"Непредвиденная ошибка. Подробности в {ErrorLog.FilePath}";
        }
        SetSending(false);
        ShowStatus(error);
    }

    private void SetSending(bool value)
    {
        _sending = value;
        To.IsEnabled = Subject.IsEnabled = Body.IsEnabled = !value;
        Sending.Value = 0;
        Sending.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        Status.Visibility = Visibility.Collapsed;
        UpdateSendButton();
    }

    private void ShowStatus(string text)
    {
        Status.Text = text;
        Status.Visibility = Visibility.Visible;
    }
}
