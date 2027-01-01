namespace PhotoMarket.Core;

/// <summary>What a model is for. Versions of the same kind can replace each other.</summary>
public enum AiModelKind { Background, Enhancement, Objects }

/// <param name="Url">An address with the revision in its path, so the file behind it never changes.</param>
public sealed record AiModel(string FileName, Uri Url, long Size, string Sha256)
{
    public AiModelKind Kind { get; init; }
    public string Name { get; init; } = "";

    /// <summary>When the version came out. Tells which of two versions is newer.</summary>
    public DateOnly Released { get; init; }

    public string Description { get; init; } = "";
    public string License { get; init; } = "";
    internal AiNeeds Needs { get; init; } = new(0, 0, 0);
}

/// <summary>
/// Every model version the program can work with. A new version is added here only after a check:
/// models differ in their input and output, so an arbitrary file would not work.
/// </summary>
public static class AiModels
{
    private const long MB = 1024 * 1024;

    /// <summary>The first version of each kind is the recommended one.</summary>
    public static IReadOnlyList<AiModel> All { get; } =
    [
        new("birefnet-lite-fp16.onnx",
            new Uri("https://huggingface.co/onnx-community/BiRefNet_lite-ONNX/resolve/de15b22ba131738a16dff04aab8bdf8dc32e3ac1/onnx/model_fp16.onnx"),
            114_538_221, "d39b897ceb16ae654c1731f3dba0cf9b368d9cae74b5a57459b455cc8bfec402")
        {
            Kind = AiModelKind.Background, Name = "BiRefNet lite", Released = new(2024, 8, 19), License = "MIT",
            Description = "Быстрая, работает на видеокарте.",
            Needs = new(GpuCommit: 9216 * MB, CpuCommit: 7168 * MB, CpuPhysical: 6144 * MB),
        },
        new("birefnet-fp16.onnx",
            new Uri("https://huggingface.co/onnx-community/BiRefNet-ONNX/resolve/534d3c82d3bb8b2f0867db6dfbc3a525b8e42f67/onnx/model_fp16.onnx"),
            489_666_272, "3654c741eb80bd926ada8fed1713b506ccf8d30eb1f6487e87eb9f234f33df09")
        {
            Kind = AiModelKind.Background, Name = "BiRefNet", Released = new(2024, 8, 19), License = "MIT",
            Description = "Полная: точнее на волосах и тонких деталях, но медленнее. Работает на процессоре.",
            Needs = new(AiNeeds.Never, CpuCommit: 7168 * MB, CpuPhysical: 6144 * MB),
        },
        new("realesr-general-x4v3.onnx",
            new Uri("https://huggingface.co/jonathanst29/tinier-upscale-models/resolve/899dc1e4b22bbf1955c2f1739c085edc080cb366/realesr-general-x4v3.onnx"),
            4_866_396, "924ebad6532777303582d4ce7811849b88869231a3ae7093e0f21200249df8d5")
        {
            Kind = AiModelKind.Enhancement, Name = "Real-ESRGAN general x4v3", Released = new(2022, 4, 24), License = "BSD-3-Clause",
            Description = "Быстрая, работает на видеокарте.",
            Needs = new(GpuCommit: 1024 * MB, CpuCommit: 1024 * MB, CpuPhysical: 512 * MB),
        },
        new("realesrgan-x4plus.onnx",
            new Uri("https://huggingface.co/jonathanst29/tinier-upscale-models/resolve/899dc1e4b22bbf1955c2f1739c085edc080cb366/realesrgan-x4plus.onnx"),
            67_051_618, "4ed6a45a8185bde6c8d7c7790a6e80e3c5b9f608946f634021068dd0fd0473c8")
        {
            Kind = AiModelKind.Enhancement, Name = "Real-ESRGAN x4plus", Released = new(2021, 7, 22), License = "BSD-3-Clause",
            Description = "Чётче рисует детали, но намного медленнее: несколько минут даже на небольшое фото. Работает на процессоре.",
            Needs = new(AiNeeds.Never, CpuCommit: 3072 * MB, CpuPhysical: 2048 * MB),
        },
        new("lama-2025jan.onnx",
            new Uri("https://huggingface.co/opencv/inpainting_lama/resolve/aee6d22f0a13e5e35af1c9a1c3afd62841fc6f3f/inpainting_lama_2025jan.onnx"),
            92_591_623, "7df918ac3921d3daf0aae1d219776cf0dc4e4935f035af81841b40adcf74fdf2")
        {
            Kind = AiModelKind.Objects, Name = "LaMa 2025", Released = new(2025, 1, 1), License = "Apache-2.0",
            Description = "Сжатая версия от OpenCV. Работает на процессоре.",
            Needs = new(AiNeeds.Never, CpuCommit: 1024 * MB, CpuPhysical: 768 * MB),
        },
        new("lama-fp32.onnx",
            new Uri("https://huggingface.co/Carve/LaMa-ONNX/resolve/c3c0c9e468934d62e79c329e35d82dd09ff8c444/lama_fp32.onnx"),
            208_044_816, "1faef5301d78db7dda502fe59966957ec4b79dd64e16f03ed96913c7a4eb68d6")
        {
            Kind = AiModelKind.Objects, Name = "LaMa 2024", Released = new(2024, 5, 14), License = "Apache-2.0",
            Description = "Без сжатия: файл вдвое больше, большие области иногда закрашивает чище. Работает на процессоре.",
            Needs = new(AiNeeds.Never, CpuCommit: 1024 * MB, CpuPhysical: 768 * MB),
        },
    ];

    public static IEnumerable<AiModel> Of(AiModelKind kind) => All.Where(m => m.Kind == kind);

    public static AiModel Recommended(AiModelKind kind) => Of(kind).First();

    public static AiModelKind KindFor(AiTool tool) => tool switch
    {
        AiTool.RemoveBackground => AiModelKind.Background,
        AiTool.RemoveObject => AiModelKind.Objects,
        _ => AiModelKind.Enhancement,
    };
}

/// <summary>Keeps models on disk. They are not part of the program: they are downloaded on request when needed.</summary>
public sealed class AiModelStore(string folder, HttpMessageHandler? handler = null)
{
    public static string DefaultFolder =>
        Environment.GetEnvironmentVariable("PHOTOMARKET_MODELS") is { Length: > 0 } custom ? custom
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PhotoMarket", "models");

    // Next to the models, so that the window and the MCP server use the same versions.
    private string ChoiceFile => Path.Combine(folder, "versions.txt");

    public string PathOf(AiModel model) => Path.Combine(folder, model.FileName);

    public bool IsInstalled(AiModel model) => new FileInfo(PathOf(model)) is { Exists: true } file && file.Length == model.Size;

    /// <summary>The version the tools use: the chosen one, or any downloaded one, or the recommended one that is yet to be downloaded.</summary>
    public AiModel Current(AiModelKind kind)
    {
        var chosen = ReadChoice();
        return AiModels.Of(kind).Where(IsInstalled).OrderByDescending(m => chosen.Contains(m.FileName)).FirstOrDefault()
            ?? AiModels.Recommended(kind);
    }

    public AiModel Current(AiTool tool) => Current(AiModels.KindFor(tool));

    /// <summary>Switches the tools to this version. Other downloaded versions stay on disk.</summary>
    public void Use(AiModel model)
    {
        var rest = ReadChoice().Where(name => AiModels.All.Any(m => m.FileName == name && m.Kind != model.Kind));
        Directory.CreateDirectory(folder);
        var temp = ChoiceFile + ".tmp";
        File.WriteAllLines(temp, [.. rest, model.FileName]);
        File.Move(temp, ChoiceFile, overwrite: true);
    }

    public void Delete(AiModel model) => File.Delete(PathOf(model));

    /// <summary>Downloads a model and checks its hash: a file with different content is not saved.</summary>
    /// <param name="progress">A fraction from 0 to 1.</param>
    public async Task DownloadAsync(AiModel model, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, model.Url);
            await VerifiedDownload.SaveAsync(handler, request, PathOf(model), model.Size, model.Sha256, progress, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidDataException)
        {
            throw new MediaProcessingException($"Не удалось скачать модель. {ex.Message}", ex);
        }
    }

    private string[] ReadChoice()
    {
        try
        {
            return File.ReadAllLines(ChoiceFile);
        }
        catch (IOException) // There is no choice yet, or the other process is writing it right now.
        {
            return [];
        }
    }
}
