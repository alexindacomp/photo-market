using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using PhotoMarket.Core;
using Windows.System;

namespace PhotoMarket.App;

/// <summary>A conversation with Claude through the API. The tools run in the same server that works with Claude Desktop.</summary>
public sealed partial class AssistantDialog : ContentDialog
{
    private readonly string _apiKey;
    private readonly IReadOnlyDictionary<string, string> _environment;
    private readonly IReadOnlyList<MediaItem> _selection;
    private readonly CancellationTokenSource _closed = new();
    private McpTools? _tools;
    private ClaudeAssistant? _claude;
    private Task _work = Task.CompletedTask;

    public AssistantDialog(string apiKey, IReadOnlyDictionary<string, string> environment, IReadOnlyList<MediaItem> selection)
    {
        _apiKey = apiKey;
        _environment = environment;
        _selection = selection;
        InitializeComponent();
        Hint.Text = selection.Count == 0
            ? "Напишите, что сделать с файлами. Claude найдёт их сам."
            : $"Напишите, что сделать с выбранными файлами ({selection.Count}).";
    }

    /// <summary>Shows the window. Closing it stops an unfinished request.</summary>
    public async Task RunAsync()
    {
        await ShowAsync();
        _closed.Cancel();
        await _work;
        _claude?.Dispose();
        if (_tools is { } tools)
            await tools.DisposeAsync();
    }

    private void OnSend(object sender, RoutedEventArgs e) => Start();

    private void OnRequestKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
            return;
        e.Handled = true;
        Start();
    }

    private void Start()
    {
        var request = Request.Text.Trim();
        if (request.Length > 0 && _work.IsCompleted)
            _work = AskAsync(request);
    }

    private async Task AskAsync(string request)
    {
        Add(request, own: true);
        Request.Text = "";
        Send.IsEnabled = false;
        Step.Text = "Claude думает…";
        Working.Visibility = Visibility.Visible;
        try
        {
            _tools ??= await McpTools.StartAsync(
                Path.Combine(AppContext.BaseDirectory, ClaudeExtension.ServerFileName), _environment, _closed.Token);
            _claude ??= new ClaudeAssistant(_apiKey, _tools);
            var answer = await _claude.AskAsync(request, _selection, new Progress<string>(step => Step.Text = $"{step}…"), _closed.Token);
            Add(answer.Length > 0 ? answer : "Готово.", own: false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ServiceException ex)
        {
            Fail(ex.Message);
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
            Fail($"Непредвиденная ошибка. Подробности в {ErrorLog.FilePath}");
        }
        Working.Visibility = Visibility.Collapsed;
        Send.IsEnabled = true;
        Request.Focus(FocusState.Programmatic);

        void Fail(string text)
        {
            Add(text, own: false);
            Request.Text = request; // So that the request does not have to be typed again.
        }
    }

    private void Add(string text, bool own)
    {
        Talk.Children.Add(new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            Style = (Style)Application.Current.Resources[own ? "BodyStrongTextBlockStyle" : "BodyTextBlockStyle"],
        });
        Scroll.UpdateLayout();
        Scroll.ChangeView(null, Scroll.ScrollableHeight, null);
    }
}
