using ModelContextProtocol.Server;
using PhotoMarket.Core;
using PhotoMarket.Mcp;

// Стандартный вывод занят протоколом MCP, поэтому писать в консоль отсюда нельзя.
var sandbox = new Sandbox(Environment.GetEnvironmentVariable("PHOTOMARKET_SANDBOX") is { Length: > 0 } root ? root : Sandbox.DefaultRoot);
var tools = new PhotoTools(sandbox, Ffmpeg.Locate(), new PhotoAi(sandbox, new AiModelStore(AiModelStore.DefaultFolder)), ExternalDrives.GetAll);
var options = PhotoServer.CreateOptions(tools);
await using var transport = new StdioServerTransport(options);
await using var server = McpServer.Create(transport, options);
await server.RunAsync();
