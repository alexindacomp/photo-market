using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using PhotoMarket.Core;
using Windows.System;

namespace PhotoMarket.App;

/// <summary>One API key: saving, replacing and deleting.</summary>
public sealed partial class ApiKeyCard : UserControl
{
    private readonly ISecrets _secrets;
    private readonly Secret _secret;

    public ApiKeyCard(ISecrets secrets, Secret secret, string service, string hint, string address)
    {
        _secrets = secrets;
        _secret = secret;
        InitializeComponent();
        TitleText.Text = $"{service} API";
        HintText.Text = hint;
        Link.Content = $"Получить ключ {service}";
        Link.NavigateUri = new Uri(address);
        AutomationProperties.SetName(Key, $"Ключ {service} API");
        AutomationProperties.SetName(SaveButton, $"Сохранить ключ {service}");
        AutomationProperties.SetName(DeleteButton, $"Удалить ключ {service}");
        Refresh();
    }

    public event Action? Saved;

    public void Refresh()
    {
        var saved = _secrets[_secret] is not null;
        Key.PlaceholderText = saved ? "Ключ сохранён. Вставьте новый, чтобы заменить" : "Вставьте ключ";
        DeleteButton.Visibility = saved ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnKeyChanged(object sender, RoutedEventArgs e) => SaveButton.IsEnabled = Key.Password.Trim().Length > 0;

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
            return;
        e.Handled = true;
        Save();
    }

    private void OnSave(object sender, RoutedEventArgs e) => Save();

    private void Save()
    {
        if (Key.Password.Trim() is not { Length: > 0 } key)
            return;
        _secrets[_secret] = key;
        Key.Password = "";
        Refresh();
        Saved?.Invoke();
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        _secrets[_secret] = null;
        Refresh();
    }
}
