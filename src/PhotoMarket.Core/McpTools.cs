using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace PhotoMarket.Core;

/// <summary>
/// Tools from the program's MCP server. The assistant in the window gets the same abilities and the same limits
/// as Claude Desktop and ChatGPT.
/// </summary>
public sealed class McpTools : IAssistantTools, IAsyncDisposable
{
    private readonly McpClient _client;

    private McpTools(McpClient client, IReadOnlyList<AssistantTool> tools)
    {
        _client = client;
        Tools = tools;
    }

    public string Instructions => _client.ServerInstructions ?? "";

    public IReadOnlyList<AssistantTool> Tools { get; }

    /// <param name="server">Path to PhotoMarket.Mcp.exe.</param>
    public static async Task<McpTools> StartAsync(
        string server, IReadOnlyDictionary<string, string> environment, CancellationToken ct = default)
    {
        if (!File.Exists(server))
            throw new ServiceException($"Рядом с программой нет {Path.GetFileName(server)}. Соберите программу через publish.ps1.");
        try
        {
            return await ConnectAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "photomarket",
                Command = server,
                Arguments = [],
                EnvironmentVariables = environment.ToDictionary(p => p.Key, p => (string?)p.Value),
            }), ct);
        }
        catch (Exception ex) when (ex is IOException or McpException or TimeoutException or InvalidOperationException)
        {
            throw new ServiceException($"Не удалось запустить инструменты программы. {ex.Message}", ex);
        }
    }

    public static async Task<McpTools> ConnectAsync(IClientTransport transport, CancellationToken ct = default)
    {
        var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
        var tools = await client.ListToolsAsync(cancellationToken: ct);
        return new McpTools(client,
            [.. tools.Select(t => new AssistantTool(t.Name, t.Title ?? t.Name, t.Description, t.JsonSchema)).OrderBy(t => t.Name, StringComparer.Ordinal)]);
    }

    public async Task<AssistantToolResult> CallAsync(string name, JsonObject input, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(input.ToJsonString());
        var arguments = document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
        try
        {
            var result = await _client.CallToolAsync(name, arguments, cancellationToken: ct);
            return new AssistantToolResult(new JsonArray([.. result.Content.Select(ToClaude).OfType<JsonObject>()]), result.IsError is true);
        }
        catch (McpException ex)
        {
            // Claude will see the reason and correct the call.
            return new AssistantToolResult(new JsonArray(new JsonObject { ["type"] = "text", ["text"] = ex.Message }), IsError: true);
        }
        catch (IOException ex)
        {
            throw new ServiceException("Инструменты программы перестали отвечать. Закройте это окно и откройте снова.", ex);
        }
    }

    public ValueTask DisposeAsync() => _client.DisposeAsync();

    private static JsonObject? ToClaude(ContentBlock block) => block switch
    {
        TextContentBlock text => new JsonObject { ["type"] = "text", ["text"] = text.Text },
        ImageContentBlock image => new JsonObject
        {
            ["type"] = "image",
            ["source"] = new JsonObject
            {
                ["type"] = "base64",
                ["media_type"] = image.MimeType,
                ["data"] = Convert.ToBase64String(image.DecodedData.Span),
            },
        },
        _ => null,
    };
}
