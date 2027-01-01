using System.Runtime.InteropServices;
using Windows.Security.Credentials;

namespace PhotoMarket.Core;

/// <summary>Ошибка внешнего сервиса с текстом, который можно показать пользователю.</summary>
public sealed class ServiceException(string message, Exception? inner = null) : Exception(message, inner);

public enum Secret { ClaudeKey, OpenAiKey, GoogleClientId, GoogleClientSecret, GmailToken, GmailAddress }

/// <summary>Ключи и токены. Чтение отсутствующего значения возвращает null, запись null удаляет его.</summary>
public interface ISecrets
{
    string? this[Secret secret] { get; set; }
}

/// <summary>Хранит ключи в диспетчере учётных данных Windows: они зашифрованы и не попадают в файлы программы.</summary>
public sealed class WindowsSecrets : ISecrets
{
    private const string Resource = "PhotoMarket";
    private const int NotFound = unchecked((int)0x80070490);

    private readonly PasswordVault _vault = new();

    public WindowsSecrets()
    {
        // Версия 1.0.0 хранила здесь токен GitHub для обновлений. Больше он не нужен.
        if (Find("GitHubToken") is { } unused)
            _vault.Remove(unused);
    }

    public string? this[Secret secret]
    {
        get
        {
            if (Find(secret.ToString()) is not { } credential)
                return null;
            credential.RetrievePassword();
            return credential.Password;
        }
        set
        {
            if (Find(secret.ToString()) is { } old)
                _vault.Remove(old);
            if (!string.IsNullOrEmpty(value))
                _vault.Add(new PasswordCredential(Resource, secret.ToString(), value));
        }
    }

    private PasswordCredential? Find(string name)
    {
        try
        {
            return _vault.Retrieve(Resource, name);
        }
        catch (COMException ex) when (ex.HResult == NotFound)
        {
            return null;
        }
    }
}
