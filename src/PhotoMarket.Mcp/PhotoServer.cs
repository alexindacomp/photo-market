using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using PhotoMarket.Core;

namespace PhotoMarket.Mcp;

public static class PhotoServer
{
    private const string Instructions =
        """
        PhotoMarket хранит фото, видео и аудио пользователя в сендбоксе, это папка на его компьютере.
        Начинай с list_files, пути для остальных инструментов бери из его ответа. Чтобы увидеть фото, вызови view_photo.
        Каждая обработка создаёт новый файл, исходник не меняется. Удалять и отправлять файлы сервер не умеет.
        После правки проверь результат через view_photo и назови пользователю путь к новому файлу.
        """;

    public static McpServerOptions CreateOptions(PhotoTools tools)
    {
        var json = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions);
        json.TypeInfoResolverChain.Insert(0, ToolJsonContext.Default);

        McpServerTool Tool(Delegate method, string name, string title, bool readOnly = false) =>
            McpServerTool.Create(method, new McpServerToolCreateOptions
            {
                Name = name,
                Title = title,
                ReadOnly = readOnly,
                Destructive = false,
                OpenWorld = false,
                SerializerOptions = json,
            });

        return new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "photomarket", Title = "PhotoMarket", Version = AppVersion.Text },
            ServerInstructions = Instructions,
            ToolCollection =
            [
                Tool(tools.ListDevices, "list_devices", "Подключённые накопители", readOnly: true),
                Tool(tools.ListFiles, "list_files", "Список файлов", readOnly: true),
                Tool(tools.ViewPhotoAsync, "view_photo", "Посмотреть фото", readOnly: true),
                Tool(tools.ImportFilesAsync, "import_files", "Добавить в сендбокс"),
                Tool(tools.EditPhotoAsync, "edit_photo", "Изменить фото"),
                Tool(tools.CompressFilesAsync, "compress_files", "Сжать файлы"),
                Tool(tools.RemoveBackgroundAsync, "remove_background", "Удалить фон"),
                Tool(tools.UpscalePhotosAsync, "upscale_photos", "Увеличить фото"),
                Tool(tools.ReduceNoiseAsync, "reduce_noise", "Убрать шум"),
            ],
        };
    }
}

// Сборка Native AOT не умеет разбирать параметры через отражение, поэтому их типы перечислены здесь.
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true)]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(MediaKind?))]
[JsonSerializable(typeof(CompressionLevel))]
internal sealed partial class ToolJsonContext : JsonSerializerContext;
