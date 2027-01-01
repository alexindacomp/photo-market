using System.Buffers.Text;
using System.Net;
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

    /// <summary>The saved client, or null if the user has not added one yet.</summary>
    public static GoogleClient? From(ISecrets secrets) =>
        secrets[Core.Secret.GoogleClientId] is { } id && secrets[Core.Secret.GoogleClientSecret] is { } secret
            ? new GoogleClient(id, secret) : null;

    /// <summary>Saves the client. A sign-in made with another client is forgotten: Google would not accept it from this one.</summary>
    public void Save(ISecrets secrets)
    {
        if (this == From(secrets))
            return;
        secrets[Core.Secret.GoogleClientId] = Id;
        secrets[Core.Secret.GoogleClientSecret] = Secret;
        secrets[Core.Secret.GmailToken] = null;
        secrets[Core.Secret.GmailAddress] = null;
        secrets[Core.Secret.GooglePhotosToken] = null;
    }
}

/// <summary>Advice for the error that Google shows in the browser, where the program cannot see it.</summary>
public static class GoogleHelp
{
    public const string TestUsers =
        "Если в браузере «Ошибка 403: access_denied», добавьте свой адрес в Google Cloud: Audience → Test users.";
}

/// <param name="Answer">Parameters that Google added to the return address, for example the picked files.</param>
internal sealed record GoogleGrant(JsonObject Token, IReadOnlyDictionary<string, string> Answer)
{
    public string AccessToken => GoogleSignIn.AccessToken(Token);

    public bool Allows(string scope) => ((string?)Token["scope"] ?? "").Split(' ').Contains(scope);
}

/// <summary>Signs in to Google in the user's browser and exchanges codes for tokens.</summary>
internal sealed class GoogleSignIn(HttpClient http)
{
    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";

    /// <summary>Opens Google in the browser and waits for the answer at a local address.</summary>
    public async Task<GoogleGrant> AuthorizeAsync(
        GoogleClient client, string scope, Action<Uri> openBrowser, TimeSpan patience, CancellationToken ct,
        params (string Name, string Value)[] extra)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(patience);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var redirect = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(48));
        var state = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(24));
        openBrowser(new Uri("https://accounts.google.com/o/oauth2/v2/auth?" + Query([
            ("client_id", client.Id),
            ("redirect_uri", redirect),
            ("response_type", "code"),
            ("scope", scope),
            ("code_challenge", Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))),
            ("code_challenge_method", "S256"),
            ("state", state),
            .. extra])));
        try
        {
            var answer = await WaitForAnswerAsync(listener, state, timeout.Token);
            var token = await RequestTokenAsync(timeout.Token,
                ("client_id", client.Id), ("client_secret", client.Secret), ("code", answer["code"]),
                ("code_verifier", verifier), ("grant_type", "authorization_code"), ("redirect_uri", redirect));
            return new GoogleGrant(token, answer);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ServiceException($"Вход в Google не завершён за {patience.TotalMinutes:0} минут. {GoogleHelp.TestUsers}", ex);
        }
    }

    /// <summary>Gets a new access token. Returns null if the saved sign-in no longer works.</summary>
    public async Task<JsonObject?> RefreshAsync(GoogleClient client, string refreshToken, CancellationToken ct)
    {
        try
        {
            return await RequestTokenAsync(ct,
                ("client_id", client.Id), ("client_secret", client.Secret),
                ("grant_type", "refresh_token"), ("refresh_token", refreshToken));
        }
        catch (ExpiredGrantException)
        {
            return null;
        }
    }

    /// <summary>Withdraws a permission given to the program.</summary>
    /// <returns>false if Google did not confirm it and the user has to do it in the account.</returns>
    public async Task<bool> RevokeAsync(string token, CancellationToken ct)
    {
        try
        {
            using var response = await http.PostAsync("https://oauth2.googleapis.com/revoke", Form(("token", token)), ct);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    public static string AccessToken(JsonObject token) =>
        (string?)token["access_token"] ?? throw new ServiceException("Google прислал непонятный ответ. Попробуйте ещё раз.");

    public static FormUrlEncodedContent Form(params (string Name, string Value)[] fields) =>
        new(fields.Select(f => KeyValuePair.Create(f.Name, f.Value)));

    private async Task<JsonObject> RequestTokenAsync(CancellationToken ct, params (string, string)[] fields)
    {
        try
        {
            using var response = await http.PostAsync(TokenEndpoint, Form(fields), ct);
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!.AsObject();
            if (response.IsSuccessStatusCode)
                return body;
            var error = (string?)body["error"];
            if (error == "invalid_grant")
                throw new ExpiredGrantException();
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
    private static async Task<Dictionary<string, string>> WaitForAnswerAsync(TcpListener listener, string state, CancellationToken ct)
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
            var answer = ParseQuery(line?.Split(' ') is [_, var target, ..] ? target : "");
            if (answer.GetValueOrDefault("state") != state)
            {
                await RespondAsync(stream, "404 Not Found", "", ct);
                continue;
            }
            var signedIn = answer.ContainsKey("code");
            await RespondAsync(stream, "200 OK",
                signedIn ? "Готово. Вернитесь в PhotoMarket, эту вкладку можно закрыть." : "Вход отменён. Вернитесь в PhotoMarket.", ct);
            return signedIn ? answer : throw new ServiceException("Вход в Google отменён. " + GoogleHelp.TestUsers);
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

    private static string Query(IEnumerable<(string Name, string Value)> fields) =>
        string.Join('&', fields.Select(f => $"{f.Name}={Uri.EscapeDataString(f.Value)}"));
}

/// <summary>Google no longer accepts a saved sign-in or a code.</summary>
internal sealed class ExpiredGrantException() : Exception("Вход в Google устарел.");
