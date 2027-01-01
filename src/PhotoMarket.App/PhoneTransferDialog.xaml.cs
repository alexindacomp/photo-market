using System.Net.Sockets;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoMarket.Core;

namespace PhotoMarket.App;

public sealed partial class PhoneTransferDialog : ContentDialog
{
    private readonly Sandbox _sandbox;
    private readonly IReadOnlyList<MediaItem> _shared;
    private readonly IReadOnlyList<LanAddress> _networks = LanAddress.GetAll();
    private readonly List<string> _received = [];
    private PhoneTransferServer? _server;
    private int _duplicates;

    /// <param name="shared">Files the phone can download. An empty list means receiving only.</param>
    public PhoneTransferDialog(Sandbox sandbox, IReadOnlyList<MediaItem> shared)
    {
        _sandbox = sandbox;
        _shared = shared;
        InitializeComponent();
        Hint.Text = shared.Count == 0
            ? "Наведите камеру телефона на код и выберите файлы на открывшейся странице. Они сразу попадут в сендбокс."
            : $"Наведите камеру телефона на код и скачайте выбранные файлы ({shared.Count}) на открывшейся странице.";
        foreach (var network in _networks)
            Network.Items.Add(network.ToString());
        Network.Visibility = _networks.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (_networks.Count > 0)
            Network.SelectedIndex = 0;
        else
            ShowFailure("Компьютер не подключён к сети. Подключитесь к Wi-Fi и откройте это окно снова.");
    }

    /// <summary>Shows the window and returns the paths of the received files.</summary>
    public async Task<IReadOnlyList<string>> RunAsync()
    {
        await ShowAsync();
        if (_server is { } server)
            await server.DisposeAsync();
        return _received;
    }

    private async void OnNetworkChanged(object sender, SelectionChangedEventArgs e)
    {
        var previous = _server;
        _server = null;
        try
        {
            var server = new PhoneTransferServer(_sandbox, _networks[Network.SelectedIndex].Address, _shared);
            server.Received += result => DispatcherQueue.TryEnqueue(() => OnReceived(result));
            _server = server;
            Code.Source = Bitmaps.Create(QrImage.Create(server.Url.AbsoluteUri, 8));
            Code.Visibility = Visibility.Visible;
            Address.Text = server.Url.AbsoluteUri;
            Status.Text = "Жду телефон";
        }
        catch (SocketException ex)
        {
            ShowFailure($"Не удалось открыть доступ в этой сети: {ex.Message}");
        }
        if (previous is not null)
            await previous.DisposeAsync();
    }

    private void OnReceived(ImportResult result)
    {
        if (result.Path is { } path)
            _received.Add(path);
        if (result.Status == ImportStatus.Duplicate)
            _duplicates++;
        Status.Text = $"Принято: {_received.Count - _duplicates}"
            + (_duplicates > 0 ? $", уже были: {_duplicates}" : "")
            + $". Последний файл: {result.Source}";
    }

    private void ShowFailure(string text)
    {
        Code.Visibility = Visibility.Collapsed;
        Address.Text = "";
        Status.Text = text;
    }
}