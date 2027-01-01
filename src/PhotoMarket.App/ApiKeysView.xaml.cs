using Microsoft.UI.Xaml.Controls;
using PhotoMarket.Core;

namespace PhotoMarket.App;

/// <summary>Keys for the paid APIs.</summary>
public sealed partial class ApiKeysView : UserControl
{
    private readonly List<ApiKeyCard> _cards = [];

    /// <param name="only">The key that is needed right now, or null to show all of them.</param>
    public ApiKeysView(ISecrets secrets, Secret? only = null)
    {
        InitializeComponent();
        Add(Secret.ClaudeKey, "Claude", "Для кнопки «Попросить Claude».", "https://platform.claude.com/settings/keys");
        Add(Secret.OpenAiKey, "OpenAI", "Для изменения фото по описанию.", "https://platform.openai.com/api-keys");

        void Add(Secret secret, string service, string hint, string address)
        {
            if (only is not null && only != secret)
                return;
            var card = new ApiKeyCard(secrets, secret, service, hint, address);
            card.Saved += () => Saved?.Invoke();
            _cards.Add(card);
            Cards.Children.Add(card);
        }
    }

    public event Action? Saved;

    public void Refresh() => _cards.ForEach(c => c.Refresh());
}
