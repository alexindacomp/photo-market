using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhotoMarket.Core;

/// <summary>An OAuth client of the Desktop app type that the user creates in Google Cloud.</summary>
public sealed record GoogleClient(string Id, string Secret)
{
    /// <summary>Reads the client_secret_….json file downloaded from Google Cloud.</summary>
    public static GoogleClient Parse(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is JsonObject root && root["installed"] is JsonObject client
                && (string?)client["client_id"] is { Length: > 0 } id && (string?)client["client_secret"] is { Length: > 0 } secret)
                return new GoogleClient(id, secret);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new ServiceException("Это не файл клиента Google.", ex);
        }
        throw new ServiceException("Это не файл клиента Google для ПК. При создании клиента выберите тип Desktop app.");
    }
}

/// <summary>Sends mail through the Gmail API. Asks Google only for permission to send: the program cannot read mail.</summary>
public sealed class Gmail(ISecrets secrets, HttpMessageHandler? handler = null) : IDisposable
{
    /// <summary>Gmail's limit for attachments.</summary>
    public const long MaxAttachments = 25 * 1024 * 1024;

    private const string SendScope = "https://www.googleapis.com/auth/gmail.send";
    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(5);

    private readonly HttpClient _http = new(handler ?? new SocketsHttpHandler()) { Timeout = TimeSpan.FromMinutes(10) };
    private (string Token, DateTime ExpiresUtc)? _access;

    /// <summary>The address of the connected mailbox, or null.</summary>
    public string? Address => secrets[Secret.GmailToken] is null ? null : secrets[Secret.GmailAddress] ?? "Gmail";

    /// <summary>Opens the Google sign-in in the browser and waits for the answer at a local address.</summary>
    public async Task SignInAsync(GoogleClient client, Action<Uri> openBrowser, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SignInTimeout);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var redirect = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(48));
        var state = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(24));
        openBrowser(new Uri("https://accounts.google.com/o/oauth2/v2/auth?" + Query(
            ("client_id", client.Id),
            ("redirect_uri", redirect),
            ("response_type", "code"),
            ("scope", $"openid email {SendScope}"),
            ("code_challenge", Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))),
            ("code_challenge_method", "S256"),
            ("state", state))));

        JsonObject token;
        try
        {
            var code = await WaitForCodeAsync(listener, state, timeout.Token);
            token = await RequestTokenAsync(timeout.Token,
                ("client_id", client.Id), ("client_secret", client.Secret), ("code", code),
                ("code_verifier", verifier), ("grant_type", "authorization_code"), ("redirect_uri", redirect));
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ServiceException("Вход в Google не завершён за 5 минут. Попробуйте ещё раз.", ex);
        }
        if (!((string?)token["scope"] ?? "").Split(' ').Contains(SendScope))
            throw new ServiceException("Google не дал право отправлять письма. Войдите ещё раз и отметьте этот пункт.");
        if ((string?)token["refresh_token"] is not { } refresh)
            throw new ServiceException("Google не прислал ключ для повторного входа. Войдите ещё раз.");

        secrets[Secret.GoogleClientId] = client.Id;
        secrets[Secret.GoogleClientSecret] = client.Secret;
        secrets[Secret.GmailAddress] = EmailFrom((string?)token["id_token"]);
        secrets[Secret.GmailToken] = refresh;
        Remember(token);
    }

    /// <summary>Forgets the mailbox on this computer and revokes access at Google.</summary>
    /// <returns>false if Google did not answer and access has to be revoked manually in the account.</returns>
    public async Task<bool> SignOutAsync(CancellationToken ct = default)
    {
        var token = secrets[Secret.GmailToken];
        secrets[Secret.GmailToken] = null;
        secrets[Secret.GmailAddress] = null;
        _access = null;
        if (token is null)
            return true;
        try
        {
            using var response = await _http.PostAsync("https://oauth2.googleapis.com/revoke", Form(("token", token)), ct);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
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
            Content = new MailContent(draft, secrets[Secret.GmailAddress], progress),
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
            throw new ServiceException($"Gmail не отправил письмо. {details}".Trim());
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
        if (secrets[Secret.GmailToken] is not { } refresh)
            throw new ServiceException("Почта не подключена. Войдите в Google в настройках.");
        return Remember(await RequestTokenAsync(ct,
            ("client_id", secrets[Secret.GoogleClientId] ?? ""), ("client_secret", secrets[Secret.GoogleClientSecret] ?? ""),
            ("grant_type", "refresh_token"), ("refresh_token", refresh)));
    }

    private string Remember(JsonObject token)
    {
        var value = (string?)token["access_token"] ?? throw new ServiceException("Google прислал непонятный ответ. Попробуйте ещё раз.");
        var seconds = (int?)token["expires_in"] ?? 3600;
        _access = (value, DateTime.UtcNow.AddSeconds(seconds - 60));
        return value;
    }

    private async Task<JsonObject> RequestTokenAsync(CancellationToken ct, params (string, string)[] fields)
    {
        try
        {
            using var response = await _http.PostAsync(TokenEndpoint, Form(fields), ct);
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!.AsObject();
            if (response.IsSuccessStatusCode)
                return body;
            var error = (string?)body["error"];
            if (error == "invalid_grant")
            {
                secrets[Secret.GmailToken] = null;
                throw new ServiceException("Вход в Google устарел. Войдите снова в настройках.");
            }
            throw new ServiceException($"Google отклонил вход: {(string?)body["error_description"] ?? error}");
        }
        catch (HttpRequestException ex)
        {
            throw new ServiceException($"Нет связи с Google. {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new ServiceException("Google прислал непонятный ответ. Попробуйте ещё раз.", ex);
        }
    }

    /// <summary>Waits for the browser to come back with a code. Requests with a foreign state or for the site icon are skipped.</summary>
    private static async Task<string> WaitForCodeAsync(TcpListener listener, string state, CancellationToken ct)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            await using var stream = client.GetStream();
            string? line;
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
            patience.CancelAfter(TimeSpan.FromSeconds(5)); // The browser may open a spare connection and stay silent.
            try
            {
                line = await new StreamReader(stream, Encoding.ASCII, leaveOpen: true).ReadLineAsync(patience.Token);
            }
            catch (Exception ex) when (ex is IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                continue;
            }
            var query = ParseQuery(line?.Split(' ') is [_, var target, ..] ? target : "");
            if (query.GetValueOrDefault("state") != state)
            {
                await RespondAsync(stream, "404 Not Found", "", ct);
                continue;
            }
            var code = query.GetValueOrDefault("code");
            await RespondAsync(stream, "200 OK",
                code is null ? "Вход отменён. Вернитесь в PhotoMarket." : "Готово. Вернитесь в PhotoMarket, эту вкладку можно закрыть.", ct);
            return code ?? throw new ServiceException("Вход в Google отменён.");
        }
    }

    private static async Task RespondAsync(NetworkStream stream, string status, string text, CancellationToken ct)
    {
        var page = Encoding.UTF8.GetBytes($"<!doctype html><meta charset=utf-8><title>PhotoMarket</title><p style=\"font:18px sans-serif;margin:3em\">{text}</p>");
        try
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {page.Length}\r\nConnection: close\r\n\r\n"), ct);
            await stream.WriteAsync(page, ct);
        }
        catch (IOException)
        {
            // The tab was closed. The code is already received, the answer page is optional.
        }
    }

    private static Dictionary<string, string> ParseQuery(string target) =>
        target[(target.IndexOf('?') + 1)..].Split('&')
            .Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
            .GroupBy(p => p[0]).ToDictionary(g => g.Key, g => WebUtility.UrlDecode(g.First()[1]));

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

    private static FormUrlEncodedContent Form(params (string Name, string Value)[] fields) =>
        new(fields.Select(f => KeyValuePair.Create(f.Name, f.Value)));

    private static string Query(params (string Name, string Value)[] fields) =>
        string.Join('&', fields.Select(f => $"{f.Name}={Uri.EscapeDataString(f.Value)}"));
}
