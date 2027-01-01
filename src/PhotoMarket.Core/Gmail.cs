using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhotoMarket.Core;

/// <summary>Sends mail through the Gmail API. Asks Google only for permission to send: the program cannot read mail.</summary>
public sealed class Gmail : IDisposable
{
    /// <summary>Gmail's limit for attachments.</summary>
    public const long MaxAttachments = 25 * 1024 * 1024;

    private const string SendScope = "https://www.googleapis.com/auth/gmail.send";
    private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(5);

    private readonly ISecrets _secrets;
    private readonly HttpClient _http;
    private readonly GoogleSignIn _google;
    private (string Token, DateTime ExpiresUtc)? _access;

    public Gmail(ISecrets secrets, HttpMessageHandler? handler = null)
    {
        _secrets = secrets;
        _http = new HttpClient(handler ?? new SocketsHttpHandler()) { Timeout = TimeSpan.FromMinutes(10) };
        _google = new GoogleSignIn(_http);
    }

    /// <summary>The address of the connected mailbox, or null.</summary>
    public string? Address => _secrets[Secret.GmailToken] is null ? null : _secrets[Secret.GmailAddress] ?? "Gmail";

    /// <summary>Opens the Google sign-in in the browser and waits for the answer at a local address.</summary>
    public async Task SignInAsync(GoogleClient client, Action<Uri> openBrowser, CancellationToken ct = default)
    {
        GoogleGrant grant;
        try
        {
            grant = await _google.AuthorizeAsync(client, $"openid email {SendScope}", openBrowser, SignInTimeout, ct);
        }
        catch (ExpiredGrantException ex)
        {
            throw new ServiceException("Вход в Google не удался. Попробуйте ещё раз.", ex);
        }
        if (!grant.Allows(SendScope))
            throw new ServiceException("Google не дал право отправлять письма. Войдите ещё раз и отметьте этот пункт.");
        if ((string?)grant.Token["refresh_token"] is not { } refresh)
            throw new ServiceException("Google не прислал ключ для повторного входа. Войдите ещё раз.");

        _secrets[Secret.GoogleClientId] = client.Id;
        _secrets[Secret.GoogleClientSecret] = client.Secret;
        _secrets[Secret.GmailAddress] = EmailFrom((string?)grant.Token["id_token"]);
        _secrets[Secret.GmailToken] = refresh;
        Remember(grant.Token);
    }

    /// <summary>Forgets the mailbox on this computer and revokes access at Google.</summary>
    /// <returns>false if Google did not answer and access has to be revoked manually in the account.</returns>
    public async Task<bool> SignOutAsync(CancellationToken ct = default)
    {
        var token = _secrets[Secret.GmailToken];
        _secrets[Secret.GmailToken] = null;
        _secrets[Secret.GmailAddress] = null;
        _access = null;
        return token is null || await _google.RevokeAsync(token, ct);
    }

    /// <summary>Sends a message. There are no retries, so that the recipient does not get it twice.</summary>
    /// <param name="progress">A fraction from 0 to 1.</param>
    public async Task SendAsync(MailDraft draft, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (draft.Files.Sum(f => f.Size) > MaxAttachments)
            throw new ServiceException($"Gmail принимает вложения до {FileSize.Format(MaxAttachments)}. Сожмите файлы или отправьте частями.");
        using var message = new HttpRequestMessage(
            HttpMethod.Post, "https://gmail.googleapis.com/upload/gmail/v1/users/me/messages/send?uploadType=media")
        {
            Content = new MailContent(draft, _secrets[Secret.GmailAddress], progress),
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetAccessTokenAsync(ct));
        try
        {
            using var response = await _http.SendAsync(message, ct);
            if (response.IsSuccessStatusCode)
                return;
            var details = ApiError.Read(await response.Content.ReadAsStringAsync(ct));
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                _access = null;
            throw new ServiceException(response.StatusCode == HttpStatusCode.Forbidden
                ? $"Gmail не дал отправить письмо. Проверьте, что в Google Cloud включён Gmail API. {details}".Trim()
                : $"Gmail не отправил письмо. {details}".Trim());
        }
        catch (HttpRequestException ex)
        {
            throw new ServiceException("Связь с Gmail оборвалась. Проверьте папку «Отправленные», прежде чем повторять.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ServiceException("Gmail слишком долго не отвечает. Проверьте папку «Отправленные», прежде чем повторять.", ex);
        }
    }

    public void Dispose() => _http.Dispose();

    private async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        if (_access is { } access && access.ExpiresUtc > DateTime.UtcNow)
            return access.Token;
        if (_secrets[Secret.GmailToken] is not { } refresh)
            throw new ServiceException("Почта не подключена. Войдите в Google в настройках.");
        if (await _google.RefreshAsync(GoogleClient.From(_secrets) ?? new GoogleClient("", ""), refresh, ct) is { } token)
            return Remember(token);
        _secrets[Secret.GmailToken] = null;
        throw new ServiceException("Вход в Google устарел. Войдите снова в настройках.");
    }

    private string Remember(JsonObject token)
    {
        var value = GoogleSignIn.AccessToken(token);
        var seconds = (int?)token["expires_in"] ?? 3600;
        _access = (value, DateTime.UtcNow.AddSeconds(seconds - 60));
        return value;
    }

    /// <summary>The signature is not checked: the token came directly from Google over HTTPS.</summary>
    private static string? EmailFrom(string? idToken)
    {
        try
        {
            return idToken?.Split('.') is [_, var payload, _]
                ? (string?)JsonNode.Parse(Base64Url.DecodeFromChars(payload))?["email"] : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
