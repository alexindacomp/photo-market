using System.IO.Compression;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhotoMarket.Core;

/// <summary>Builds the .mcpb extension file through which Claude Desktop connects the program's MCP server.</summary>
public static class ClaudeExtension
{
    public const string ServerFileName = "PhotoMarket.Mcp.exe";

    private static readonly string[] ServerFiles = [ServerFileName, "onnxruntime.dll", "DirectML.dll"];

    // Cyrillic stays readable instead of turning into \u codes.
    private static readonly JsonWriterOptions Indented = new() { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// The server is placed inside the file because Claude copies the extension to its own folder.
    /// </summary>
    /// <param name="programFolder">The folder with the built program.</param>
    /// <param name="environment">Environment variables for the server: the extension does not know where the sandbox and models are.</param>
    public static void Create(string programFolder, string target, IReadOnlyDictionary<string, string> environment)
    {
        var temp = target + ".part";
        try
        {
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
            {
                using (var stream = zip.CreateEntry("manifest.json").Open())
                using (var json = new Utf8JsonWriter(stream, Indented))
                    Manifest(environment).WriteTo(json);
                foreach (var name in ServerFiles)
                    zip.CreateEntryFromFile(Path.Combine(programFolder, name), "server/" + name);
            }
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static JsonObject Manifest(IReadOnlyDictionary<string, string> environment)
    {
        var variables = new JsonObject();
        foreach (var (name, value) in environment)
            variables[name] = value;
        return new JsonObject
        {
            ["manifest_version"] = "0.3",
            ["name"] = "photomarket",
            ["display_name"] = "PhotoMarket",
            ["version"] = AppVersion.Text,
            ["description"] = "Фото, видео и аудио из сендбокса PhotoMarket: найти, посмотреть, изменить, сжать, удалить фон.",
            ["author"] = new JsonObject { ["name"] = "PhotoMarket" },
            ["server"] = new JsonObject
            {
                ["type"] = "binary",
                ["entry_point"] = "server/" + ServerFileName,
                ["mcp_config"] = new JsonObject
                {
                    ["command"] = "${__dirname}/server/" + ServerFileName,
                    ["args"] = new JsonArray(),
                    ["env"] = variables,
                },
            },
            ["compatibility"] = new JsonObject { ["platforms"] = new JsonArray("win32") },
        };
    }
}
