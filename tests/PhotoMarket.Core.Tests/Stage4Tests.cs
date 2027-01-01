using System.Buffers.Binary;
using System.Buffers.Text;
using System.IO.Pipelines;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using PhotoMarket.Mcp;
using Xunit;

namespace PhotoMarket.Core.Tests;

public sealed class ClaudeAssistantTests : TempFolderTest
{
    private static readonly MediaItem Photo = new(@"C:\Сендбокс\кот.jpg", "кот.jpg", MediaKind.Photo, 10, DateTime.UtcNow);

    [Fact]
    public async Task Claude_calls_tools_until_the_request_is_done()
    {
        var tools = new FakeTools();
        var web = new FakeWeb(
            (200, Reply("tool_use", """{"type":"thinking","thinking":"","signature":"s"},{"type":"tool_use","id":"t1","name":"view_photo","input":{"path":"a.jpg"}}""")),
            (200, Reply("end_turn", """{"type":"text","text":"Это кот."}""")));
        using var claude = new ClaudeAssistant("key-1", tools, web);
        var steps = new List<string>();

        var answer = await claude.AskAsync("Кто на фото?", [Photo], new Direct<string>(steps.Add));

        Assert.Equal("Это кот.", answer);
        Assert.Equal(["Посмотреть фото"], steps);
        Assert.Equal("""view_photo {"path":"a.jpg"}""", Assert.Single(tools.Calls));
        Assert.Equal("key-1", web.Requests[0].Headers["x-api-key"]);
        var first = JsonNode.Parse(web.Requests[0].Body)!;
        Assert.Contains(Photo.Path, (string)first["messages"]![0]!["content"]![0]!["text"]!);
        Assert.Equal("object", (string)first["tools"]![0]!["input_schema"]!["type"]!);
        var second = JsonNode.Parse(web.Requests[1].Body)!["messages"]!.AsArray();
        Assert.Equal(first["messages"]![0]!.ToJsonString(), second[0]!.ToJsonString()); // The history is not rewritten.
        Assert.Equal(["thinking", "tool_use"], second[1]!["content"]!.AsArray().Select(b => (string)b!["type"]!));
        Assert.Equal("t1", (string)second[2]!["content"]![0]!["tool_use_id"]!);
        Assert.Equal("base64", (string)second[2]!["content"]![0]!["content"]![1]!["source"]!["type"]!);
    }

    [Fact]
    public async Task Failed_request_leaves_no_trace_in_the_conversation()
    {
        var web = new FakeWeb(
            (200, Reply("refusal", "")),
            (200, Reply("end_turn", """{"type":"text","text":"Да."}""")));
        using var claude = new ClaudeAssistant("k", new FakeTools(), web);

        await Assert.ThrowsAsync<ServiceException>(() => claude.AskAsync("первая", []));
        await claude.AskAsync("вторая", []);

        var messages = JsonNode.Parse(web.Requests[1].Body)!["messages"]!.AsArray();
        Assert.Contains("вторая", (string)Assert.Single(messages)!["content"]![0]!["text"]!);
    }

    [Fact]
    public async Task Calls_made_before_a_model_switch_are_dropped()
    {
        var tools = new FakeTools();
        var web = new FakeWeb(
            (200, Reply("tool_use", """
                {"type":"thinking","thinking":"","signature":"s"},{"type":"text","text":"начало"},{"type":"tool_use","id":"old","name":"view_photo","input":{}},
                {"type":"fallback","from":{"model":"a"},"to":{"model":"b"}},{"type":"tool_use","id":"new","name":"view_photo","input":{}}
                """)),
            (200, Reply("end_turn", """{"type":"text","text":"Готово"}""")));
        using var claude = new ClaudeAssistant("k", tools, web);

        await claude.AskAsync("x", []);

        Assert.Single(tools.Calls);
        var echoed = JsonNode.Parse(web.Requests[1].Body)!["messages"]![1]!["content"]!.AsArray();
        Assert.Equal(["text", "fallback", "tool_use"], echoed.Select(b => (string)b!["type"]!));
    }

    [Fact]
    public async Task Overload_is_retried()
    {
        var web = new FakeWeb((529, "{}"), (200, Reply("end_turn", """{"type":"text","text":"Да."}""")));
        using var claude = new ClaudeAssistant("k", new FakeTools(), web);

        Assert.Equal("Да.", await claude.AskAsync("x", []));
    }

    [Theory]
    [InlineData(401, "Ключ Claude не подошёл")]
    [InlineData(400, "credit balance")]
    public async Task Api_errors_are_explained_without_retries(int status, string text)
    {
        var web = new FakeWeb((status, """{"type":"error","error":{"type":"x","message":"Your credit balance is too low"}}"""));
        using var claude = new ClaudeAssistant("k", new FakeTools(), web);

        var error = await Assert.ThrowsAsync<ServiceException>(() => claude.AskAsync("x", []));

        Assert.Contains(text, error.Message);
        Assert.Single(web.Requests);
    }

    [Fact]
    public async Task Real_tools_edit_a_photo()
    {
        var photo = await TestPhotos.CreateAsync(Sandbox.Root, "кот.jpg", 200, 100);
        Pipe toServer = new(), toClient = new();
        var tools = new PhotoTools(Sandbox, Ffmpeg.Locate(), new PhotoAi(Sandbox, new AiModelStore(Device)), () => []);
        await using var server = McpServer.Create(
            new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream()), PhotoServer.CreateOptions(tools));
        _ = server.RunAsync(TestContext.Current.CancellationToken);
        await using var bridge = await McpTools.ConnectAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()));
        var path = JsonValue.Create(photo.Path).ToJsonString();
        var web = new FakeWeb(
            (200, Reply("tool_use", $$$"""{"type":"tool_use","id":"a","name":"edit_photo","input":{"path":{{{path}}},"rotate":90}},{"type":"tool_use","id":"b","name":"view_photo","input":{"path":{{{path}}}}},{"type":"tool_use","id":"c","name":"view_photo","input":{"path":"C:\\Windows\\a.jpg"}}""")),
            (200, Reply("end_turn", """{"type":"text","text":"Повернул."}""")));
        using var claude = new ClaudeAssistant("k", bridge, web);

        await claude.AskAsync("поверни", [photo]);

        Assert.Equal((100, 200), await PhotoCodec.ReadSizeAsync(Path.Combine(Sandbox.Root, "Изменённое", "кот (правка).jpg")));
        var results = JsonNode.Parse(web.Requests[1].Body)!["messages"]![2]!["content"]!.AsArray();
        Assert.Equal([false, false, true], results.Select(r => (bool)r!["is_error"]!));
        Assert.Equal("image/jpeg", (string)results[1]!["content"]![1]!["source"]!["media_type"]!);
        Assert.Contains("сендбокс", bridge.Instructions, StringComparison.OrdinalIgnoreCase);
    }

    private static string Reply(string stop, string blocks) =>
        $$$"""{"id":"m","type":"message","role":"assistant","content":[{{{blocks}}}],"stop_reason":"{{{stop}}}","usage":{}}""";

    private sealed class FakeTools : IAssistantTools
    {
        public List<string> Calls { get; } = [];
        public string Instructions => "";
        public IReadOnlyList<AssistantTool> Tools { get; } =
            [new("view_photo", "Посмотреть фото", "", JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement)];

        public Task<AssistantToolResult> CallAsync(string name, JsonObject input, CancellationToken ct)
        {
            Calls.Add($"{name} {input.ToJsonString()}");
            return Task.FromResult(new AssistantToolResult(JsonNode.Parse(
                """[{"type":"text","text":"1×1"},{"type":"image","source":{"type":"base64","media_type":"image/jpeg","data":"AA=="}}]""")!.AsArray(), false));
        }
    }
}

public sealed class OpenAiImagesTests : TempFolderTest
{
    [Fact]
    public async Task Described_photo_is_saved_as_a_copy()
    {
        var photo = await TestPhotos.CreateAsync(Device, "секрет.jpg", 1500, 1000);
        var drawn = await TestPhotos.CreateAsync(Device, "ответ.jpg", 48, 32);
        var web = new FakeWeb((200, $$"""{"data":[{"b64_json":"{{Convert.ToBase64String(File.ReadAllBytes(drawn.Path))}}"}]}"""));

        var path = await new OpenAiImages(Sandbox, web).EditAsync("key-2", photo, "добавь снег");

        Assert.Equal("секрет (по описанию).jpg", Path.GetFileName(path));
        Assert.Equal((48, 32), await PhotoCodec.ReadSizeAsync(path));
        Assert.Single(SandboxFiles());
        var request = Assert.Single(web.Requests);
        Assert.Equal("Bearer key-2", request.Headers["Authorization"]);
        Assert.Contains("добавь снег", request.Body);
        Assert.Contains("image[]", request.Body);
        Assert.Contains("1504x992", request.Body);
        Assert.DoesNotContain("секрет", request.Body);
    }

    [Theory]
    [InlineData(401, "{}", "Ключ OpenAI")]
    [InlineData(403, """{"error":{"message":"verify"}}""", "verify")]
    [InlineData(400, """{"error":{"code":"moderation_blocked","message":"x"}}""", "Фильтр")]
    [InlineData(200, """{"data":[]}""", "ещё раз")]
    [InlineData(200, "<html>", "ещё раз")]
    public async Task Errors_are_explained(int status, string body, string text)
    {
        var photo = await TestPhotos.CreateAsync(Device, "a.jpg", 20, 20);

        var error = await Assert.ThrowsAsync<ServiceException>(
            () => new OpenAiImages(Sandbox, new FakeWeb((status, body))).EditAsync("k", photo, "x"));

        Assert.Contains(text, error.Message);
        Assert.Empty(SandboxFiles());
    }

    [Theory]
    [InlineData(4000, 3000)]
    [InlineData(100, 100)]
    [InlineData(3000, 1001)]
    [InlineData(720, 1280)]
    [InlineData(2048, 2048)]
    public void Size_follows_the_photo_and_the_limits(int width, int height)
    {
        var size = OpenAiImages.SizeFor(width, height).Split('x').Select(int.Parse).ToArray();

        Assert.All(size, side => Assert.Equal(0, side % 16));
        Assert.InRange(size[0] * size[1], 655_360, 2560 * 1440);
        Assert.Equal((double)width / height, (double)size[0] / size[1], 0.05);
        Assert.True(Math.Max(size[0], size[1]) <= 3840);
    }

    [Fact]
    public void Panorama_size_is_left_to_the_model() => Assert.Equal("auto", OpenAiImages.SizeFor(4000, 1000));
}

public sealed class GmailTests : TempFolderTest
{
    private const string Token = """{"access_token":"at","expires_in":3600,"refresh_token":"rt","scope":"openid https://www.googleapis.com/auth/gmail.send","id_token":"{0}"}""";
    private static readonly GoogleClient Client = new("client", "secret");
    private readonly FakeSecrets _secrets = new();

    [Fact]
    public void Client_file_is_read()
    {
        Assert.Equal(Client, GoogleClient.Parse("""{"installed":{"client_id":"client","client_secret":"secret"}}"""));
        Assert.Throws<ServiceException>(() => GoogleClient.Parse("""{"web":{"client_id":"client","client_secret":"secret"}}"""));
        Assert.Throws<ServiceException>(() => GoogleClient.Parse("не json"));
    }

    [Fact]
    public void Another_client_needs_a_new_sign_in()
    {
        var secrets = new FakeSecrets();
        Client.Save(secrets);
        secrets[Secret.GmailToken] = secrets[Secret.GooglePhotosToken] = "token";

        Client.Save(secrets);
        Assert.NotNull(secrets[Secret.GmailToken]); // The same file again changes nothing.

        var other = new GoogleClient("other", "secret");
        other.Save(secrets);
        Assert.Equal(other, GoogleClient.From(secrets));
        Assert.Null(secrets[Secret.GmailToken]);
        Assert.Null(secrets[Secret.GooglePhotosToken]);
    }

    [Fact]
    public async Task Sign_in_returns_from_the_browser()
    {
        var idToken = $"h.{Base64Url.EncodeToString("""{"email":"me@example.com"}"""u8)}.s";
        var web = new FakeWeb((200, Token.Replace("{0}", idToken)));
        using var gmail = new Gmail(_secrets, web);
        Dictionary<string, string> asked = [];
        var page = "";

        await gmail.SignInAsync(Client, url => _ = Task.Run(async () =>
        {
            asked = Parameters(url.Query);
            using var browser = new HttpClient();
            using var icon = await browser.GetAsync(asked["redirect_uri"] + "/favicon.ico");
            using var forged = await browser.GetAsync(asked["redirect_uri"] + "/?code=evil&state=wrong");
            Assert.Equal(HttpStatusCode.NotFound, forged.StatusCode);
            page = await browser.GetStringAsync($"{asked["redirect_uri"]}/?state={asked["state"]}&code=4%2Fabc");
        }));

        Assert.Equal("me@example.com", gmail.Address);
        Assert.Equal("rt", _secrets[Secret.GmailToken]);
        Assert.StartsWith("http://127.0.0.1:", asked["redirect_uri"]);
        var sent = Parameters(Assert.Single(web.Requests).Body);
        Assert.Equal("4/abc", sent["code"]);
        Assert.Equal(asked["code_challenge"], Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(sent["code_verifier"]))));
    }

    [Theory]
    [InlineData("error=access_denied", "Test users")]
    [InlineData("code=1", "право отправлять")]
    public async Task Incomplete_sign_in_saves_nothing(string answer, string text)
    {
        using var gmail = new Gmail(_secrets, new FakeWeb((200, """{"access_token":"at","refresh_token":"rt","scope":"openid"}""")));

        var error = await Assert.ThrowsAsync<ServiceException>(() => gmail.SignInAsync(Client, url => _ = Task.Run(async () =>
        {
            var asked = Parameters(url.Query);
            using var browser = new HttpClient();
            await browser.GetStringAsync($"{asked["redirect_uri"]}/?state={asked["state"]}&{answer}");
        })));

        Assert.Contains(text, error.Message);
        Assert.Null(gmail.Address);
    }

    [Fact]
    public async Task Letter_arrives_with_its_attachments()
    {
        Connect();
        var file = Path.Combine(Device, "Кот и \"пёс\".jpg".Replace("\"", "'"));
        Directory.CreateDirectory(Device);
        var content = RandomNumberGenerator.GetBytes(200_001);
        File.WriteAllBytes(file, content);
        var web = new FakeWeb((200, """{"access_token":"at","expires_in":3600}"""), (200, "{}"), (200, "{}"));
        using var gmail = new Gmail(_secrets, web);
        var subject = "Фото с отпуска\r\nBcc: evil@example.com " + new string('я', 60);

        await gmail.SendAsync(new MailDraft(["a@example.com", "b@example.com"], subject, "Привет!", [MediaItem.FromPath(file)!]));
        await gmail.SendAsync(new MailDraft(["a@example.com"], "", "", []));

        Assert.Equal(3, web.Requests.Count); // The token is requested once.
        var request = web.Requests[1];
        Assert.Equal("Bearer at", request.Headers["Authorization"]);
        Assert.Equal("message/rfc822", request.Headers["Content-Type"]);
        Assert.Equal(request.Headers["Content-Length"], request.Body.Length.ToString());
        var head = request.Body[..request.Body.IndexOf("\r\n\r\n", StringComparison.Ordinal)];
        Assert.Contains("To: a@example.com, b@example.com\r\n", head);
        Assert.DoesNotContain("\r\nBcc", head);
        Assert.All(request.Body.Split("\r\n"), line => Assert.True(line.Length <= 200 && line.All(c => c < 128)));
        var words = string.Concat(head.Split("=?utf-8?B?").Skip(1).Select(w => Encoding.UTF8.GetString(Convert.FromBase64String(w[..w.IndexOf("?=", StringComparison.Ordinal)]))));
        Assert.Equal(subject.Replace("\r\n", " "), words);
        var parts = request.Body.Split("\r\n--" + head[(head.IndexOf("boundary=\"", StringComparison.Ordinal) + 10)..].Split('"')[0]);
        Assert.Equal("Привет!", Encoding.UTF8.GetString(Decode(parts[1])));
        Assert.Contains("filename*=UTF-8''" + Uri.EscapeDataString(Path.GetFileName(file)), parts[2]);
        Assert.Equal(content, Decode(parts[2]));
        Assert.Equal("--\r\n", parts[3]);

        static byte[] Decode(string part) => Convert.FromBase64String(part[(part.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..]);
    }

    [Fact]
    public async Task Expired_sign_in_asks_to_sign_in_again()
    {
        Connect();
        using var gmail = new Gmail(_secrets, new FakeWeb((400, """{"error":"invalid_grant","error_description":"Token has been expired"}""")));

        var error = await Assert.ThrowsAsync<ServiceException>(() => gmail.SendAsync(new MailDraft(["a@example.com"], "", "", [])));

        Assert.Contains("Войдите снова", error.Message);
        Assert.Null(gmail.Address);
    }

    [Fact]
    public async Task Disabled_gmail_api_is_explained()
    {
        Connect();
        using var gmail = new Gmail(_secrets, new FakeWeb((200, """{"access_token":"at","expires_in":3600}"""), (403, """{"error":{"message":"API disabled"}}""")));

        var error = await Assert.ThrowsAsync<ServiceException>(() => gmail.SendAsync(new MailDraft(["a@example.com"], "", "", [])));

        Assert.Contains("включён Gmail API", error.Message);
        Assert.Contains("API disabled", error.Message);
    }

    [Fact]
    public async Task Too_heavy_letter_is_not_sent()
    {
        Connect();
        var web = new FakeWeb();
        using var gmail = new Gmail(_secrets, web);
        var heavy = new MediaItem("x.mp4", "x.mp4", MediaKind.Video, Gmail.MaxAttachments + 1, DateTime.UtcNow);

        await Assert.ThrowsAsync<ServiceException>(() => gmail.SendAsync(new MailDraft(["a@example.com"], "", "", [heavy])));

        Assert.Empty(web.Requests);
    }

    [Fact]
    public async Task Sign_out_revokes_access()
    {
        Connect();
        var web = new FakeWeb((200, "{}"));
        using var gmail = new Gmail(_secrets, web);

        Assert.True(await gmail.SignOutAsync());

        Assert.Null(gmail.Address);
        Assert.Equal("token=rt", Assert.Single(web.Requests).Body);
    }

    [Theory]
    [InlineData("a@example.com; b@example.com", 2)]
    [InlineData("a@example.com,\nb@example.com c@example.com", 3)]
    [InlineData("a@example.com, кто-то", 0)]
    [InlineData("a@localhost", 0)]
    [InlineData("  ", 0)]
    public void Recipients_are_checked(string text, int count) => Assert.Equal(count, MailDraft.ParseRecipients(text)?.Count ?? 0);

    private void Connect() => _secrets[Secret.GmailToken] = "rt";

    private static Dictionary<string, string> Parameters(string query) =>
        query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => WebUtility.UrlDecode(p[1]));
}

public sealed class BluetoothTests : TempFolderTest
{
    private readonly List<ImportResult> _received = [];

    [Fact]
    public async Task Phone_sends_several_files_in_one_session()
    {
        var big = RandomNumberGenerator.GetBytes(150_000);

        var answers = await SendAsync(
            [.. Connect(), .. File("Кот.jpg", big, time: "20260704T101500Z"), .. File("видео.mp4", [1, 2, 3]), .. Packet(0x81)]);

        Assert.Equal(0xA0, answers[0]);
        Assert.Equal(0xA0, answers[^1]);
        Assert.All(_received, r => Assert.Equal(ImportStatus.Imported, r.Status));
        var photo = Path.Combine(Sandbox.Root, "2026-07", "Кот.jpg");
        Assert.Equal(big, System.IO.File.ReadAllBytes(photo));
        Assert.Equal(new DateTime(2026, 7, 4, 10, 15, 0, DateTimeKind.Utc), System.IO.File.GetLastWriteTimeUtc(photo));
        Assert.Equal(2, SandboxFiles().Length);
    }

    [Fact]
    public async Task Other_files_are_refused_and_the_next_one_arrives()
    {
        var answers = await SendAsync([.. Connect(), .. Packet(0x82, Name("контакт.vcf"), Body([1])), .. File("a.jpg", [5])]);

        Assert.Equal([0xA0, 0xCF, 0xA0], answers);
        Assert.Equal([ImportStatus.Failed, ImportStatus.Imported], _received.Select(r => r.Status));
    }

    [Fact]
    public async Task File_name_cannot_escape_the_sandbox()
    {
        await SendAsync([.. Connect(), .. File(@"..\..\evil.jpg", [7])]);

        Assert.Equal("evil.jpg", Path.GetFileName(Assert.Single(SandboxFiles())));
    }

    [Fact]
    public async Task Interrupted_transfer_leaves_nothing()
    {
        await SendAsync([.. Connect(), .. Packet(0x02, Name("a.jpg"), Length(100), Body(new byte[50]))]);
        Assert.Empty(SandboxFiles());

        var answers = await SendAsync(
            [.. Connect(), .. Packet(0x02, Name("a.jpg"), Body(new byte[50])), .. Packet(0xFF), .. Packet(0x82, Name("b.jpg"), Length(9), Body([1]))]);

        Assert.Equal([0xA0, 0x90, 0xA0, 0xC0], answers);
        Assert.Empty(SandboxFiles());
    }

    [Fact]
    public async Task Foreign_and_broken_requests_are_refused()
    {
        var answers = await SendAsync(
            [.. Packet(0x80, [0x10, 0, 0xFF, 0xFF], [0x46, 0, 4, 1]), .. Packet(0x83), .. Packet(0x82, [0x01, 0xFF, 0xFF, 0])]);

        Assert.Equal([0xC6, 0xC3, 0xC0], answers);
        await Assert.ThrowsAsync<IOException>(() => SendAsync([0x80, 0, 1]));
    }

    private async Task<byte[]> SendAsync(byte[] request)
    {
        var receiver = new ObexReceiver(Sandbox);
        receiver.Received += _received.Add;
        using var output = new MemoryStream();
        await receiver.ServeAsync(new MemoryStream(request), output);
        var answers = new List<byte>();
        for (var data = output.ToArray().AsSpan(); data.Length > 0; data = data[BinaryPrimitives.ReadUInt16BigEndian(data[1..])..])
            answers.Add(data[0]);
        return [.. answers];
    }

    private static byte[] Connect() => Packet(0x80, [0x10, 0, 0xFF, 0xFF]);

    private static byte[] File(string name, byte[] content, string? time = null)
    {
        var chunks = content.Chunk(60_000).ToList();
        return [.. chunks.SelectMany((chunk, i) => Packet(
            (byte)(i == chunks.Count - 1 ? 0x82 : 0x02),
            i > 0 ? [] : [.. Name(name), .. Length(content.Length), .. time is null ? [] : Bytes(0x44, Encoding.ASCII.GetBytes(time))],
            Bytes((byte)(i == chunks.Count - 1 ? 0x49 : 0x48), chunk)))];
    }

    private static byte[] Name(string name) => Bytes(0x01, Encoding.BigEndianUnicode.GetBytes(name + "\0"));

    private static byte[] Body(byte[] content) => Bytes(0x49, content);

    private static byte[] Length(int length)
    {
        var header = new byte[5];
        header[0] = 0xC3;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), length);
        return header;
    }

    private static byte[] Bytes(byte id, byte[] value) => [id, (byte)((value.Length + 3) >> 8), (byte)(value.Length + 3), .. value];

    private static byte[] Packet(byte code, params byte[][] parts)
    {
        var length = 3 + parts.Sum(p => p.Length);
        return [code, (byte)(length >> 8), (byte)length, .. parts.SelectMany(p => p)];
    }
}

/// <summary>Answers with prepared responses in order and remembers the requests.</summary>
internal sealed class FakeWeb(params (int Status, string Body)[] answers) : HttpMessageHandler
{
    public List<(Dictionary<string, string> Headers, string Body)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        _ = request.Content?.Headers.ContentLength; // The header appears after it is accessed.
        Requests.Add((request.Headers.Concat(request.Content?.Headers.AsEnumerable() ?? []).ToDictionary(h => h.Key, h => string.Join(",", h.Value)), body));
        var (status, text) = answers[Requests.Count - 1];
        return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(text) };
    }
}

internal sealed class Direct<T>(Action<T> action) : IProgress<T>
{
    public void Report(T value) => action(value);
}

internal sealed class FakeSecrets : ISecrets
{
    private readonly Dictionary<Secret, string> _values = [];

    public string? this[Secret secret]
    {
        get => _values.GetValueOrDefault(secret);
        set
        {
            _values.Remove(secret);
            if (value is not null)
                _values[secret] = value;
        }
    }
}
