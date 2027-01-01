using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using QRCoder;

namespace PhotoMarket.Core;

public sealed record LanAddress(string Name, IPAddress Address)
{
    public override string ToString() => $"{Name} ({Address})";

    /// <summary>Networks through which a phone can see the computer. Wi-Fi comes first.</summary>
    public static IReadOnlyList<LanAddress> GetAll() =>
    [
        .. NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up
                && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
            .Select(n => (Adapter: n, Properties: n.GetIPProperties()))
            .Where(n => n.Properties.GatewayAddresses.Count > 0)
            .OrderBy(n => n.Adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 0 : 1)
            .SelectMany(n => n.Properties.UnicastAddresses
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => new LanAddress(n.Adapter.Name, a.Address))),
    ];
}

public static class QrImage
{
    /// <summary>Draws a QR code with white margins. Each module takes <paramref name="moduleSize"/> pixels.</summary>
    public static PixelImage Create(string text, int moduleSize)
    {
        using var generator = new QRCodeGenerator();
        using var code = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var modules = code.ModuleMatrix;
        var side = modules.Count * moduleSize;
        var pixels = new byte[side * side * 4];
        for (var i = 0; i < side * side; i++)
        {
            var dark = modules[i / side / moduleSize][i % side / moduleSize];
            pixels.AsSpan(i * 4, 3).Fill(dark ? (byte)0 : (byte)255);
            pixels[i * 4 + 3] = 255;
        }
        return new PixelImage(side, side, pixels);
    }
}

/// <summary>
/// A page for a phone on the home network: receives files into the sandbox and gives out the ones selected on the computer.
/// Works while the transfer window is open. The address contains a random key, without it the server answers 404.
/// </summary>
public sealed class PhoneTransferServer : IAsyncDisposable
{
    private const int MaxHeaderBytes = 16 * 1024;
    private const int BufferSize = 256 * 1024;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    private readonly Sandbox _sandbox;
    private readonly IReadOnlyList<MediaItem> _shared;
    private readonly string _token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accepting;

    /// <param name="shared">Files from the computer that the phone can download.</param>
    public PhoneTransferServer(Sandbox sandbox, IPAddress address, IReadOnlyList<MediaItem> shared)
    {
        _sandbox = sandbox;
        _shared = shared;
        _listener = new TcpListener(address, 0);
        _listener.Start();
        Url = new Uri($"http://{_listener.LocalEndpoint}/{_token}/");
        _accepting = AcceptAsync();
    }

    /// <summary>Raised on a background thread for every received file.</summary>
    public event Action<ImportResult>? Received;

    public Uri Url { get; }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        await _accepting;
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException) when (!_stop.IsCancellationRequested)
            {
                // The phone dropped the connection before we accepted it.
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                return;
            }
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        using (var idle = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
        {
            try
            {
                idle.CancelAfter(IdleTimeout);
                await using var stream = client.GetStream();
                // Only reading needs a buffer: a shared one prevents answering while it holds unread data.
                var input = new BufferedStream(stream, BufferSize);
                if (await ReadRequestAsync(input, idle.Token) is { } request)
                    await RouteAsync(request, input, stream, idle);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or UnauthorizedAccessException or COMException)
            {
                // The phone left the network or the transfer was closed. The incomplete temporary file is already deleted.
            }
        }
    }

    private async Task RouteAsync(Request request, Stream input, Stream stream, CancellationTokenSource idle)
    {
        var (path, query) = request.Target.IndexOf('?') is var q and >= 0
            ? (request.Target[..q], request.Target[(q + 1)..])
            : (request.Target, "");
        var parts = path.Split('/', StringSplitOptions.None); // "", key, action, parameter
        if (parts.Length < 3 || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(parts[1]), Encoding.UTF8.GetBytes(_token)))
        {
            await RespondAsync(stream, 404, "Не найдено", idle.Token);
            return;
        }

        switch (request.Method, parts[2])
        {
            case ("GET", ""):
                await RespondAsync(stream, 200, PhonePage.Render(_shared), idle.Token, "text/html");
                break;
            case ("GET", "file") when parts.Length == 4
                && int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < _shared.Count:
                await SendFileAsync(_shared[index], stream, idle);
                break;
            case ("PUT", "upload"):
                await ReceiveFileAsync(request, query, input, stream, idle);
                break;
            default:
                await RespondAsync(stream, 404, "Не найдено", idle.Token);
                break;
        }
    }

    private async Task ReceiveFileAsync(
        Request request, string query, Stream input, Stream stream, CancellationTokenSource idle)
    {
        if (request.ContentLength is not { } length)
        {
            await RespondAsync(stream, 411, "Телефон не сообщил размер файла", idle.Token);
            return;
        }
        var values = ParseQuery(query);
        var name = SafeFileName(values.GetValueOrDefault("name", ""));
        if (MediaTypes.KindOf(name) is null)
        {
            await RejectAsync(415, "Это не фото, видео или аудио");
            return;
        }
        if (length > new DriveInfo(Path.GetPathRoot(_sandbox.Root)!).AvailableFreeSpace)
        {
            await RejectAsync(507, "На компьютере не хватает места");
            return;
        }
        if (request.ExpectsContinue)
        {
            await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), idle.Token);
            await stream.FlushAsync(idle.Token);
        }

        var modified = long.TryParse(values.GetValueOrDefault("modified"), NumberStyles.None, CultureInfo.InvariantCulture, out var ms)
            && ms < DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime
            : DateTime.UtcNow;

        var temp = _sandbox.NewTempPath();
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, useAsync: true))
                await CopyAsync(input, output, length, idle);
            var result = await _sandbox.AddReceivedAsync(temp, name, modified, _stop.Token);
            Received?.Invoke(result);
            await RespondAsync(stream, 200, result.Status == ImportStatus.Duplicate ? "Уже есть на компьютере" : "Готово", idle.Token);
        }
        finally
        {
            await Sandbox.DeleteTempAsync(temp);
        }

        // The browser shows the reason for a refusal only if it is allowed to finish sending the file.
        async Task RejectAsync(int status, string text)
        {
            if (!request.ExpectsContinue)
                await CopyAsync(input, Stream.Null, length, idle);
            await RespondAsync(stream, status, text, idle.Token);
        }
    }

    private static async Task SendFileAsync(MediaItem item, Stream stream, CancellationTokenSource idle)
    {
        await using var file = await item.OpenReadAsync();
        await WriteHeadAsync(stream, 200, "application/octet-stream", file.Length, idle.Token,
            $"Content-Disposition: attachment; filename*=UTF-8''{Uri.EscapeDataString(item.Name)}\r\n");
        await CopyAsync(file, stream, file.Length, idle);
        await stream.FlushAsync(idle.Token);
    }

    private static async Task CopyAsync(Stream from, Stream to, long length, CancellationTokenSource idle)
    {
        var buffer = new byte[BufferSize];
        while (length > 0)
        {
            idle.CancelAfter(IdleTimeout); // The pause is limited, not the whole transfer: a large video takes a long time.
            var read = await from.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length)), idle.Token);
            if (read == 0)
                throw new EndOfStreamException();
            await to.WriteAsync(buffer.AsMemory(0, read), idle.Token);
            length -= read;
        }
        idle.CancelAfter(IdleTimeout);
    }

    private static async Task<Request?> ReadRequestAsync(Stream stream, CancellationToken ct)
    {
        var header = new List<byte>(1024);
        var one = new byte[1];
        while (!(header.Count >= 4 && header[^1] == '\n' && header[^2] == '\r' && header[^3] == '\n'))
        {
            if (header.Count > MaxHeaderBytes || await stream.ReadAsync(one, ct) == 0)
                return null;
            header.Add(one[0]);
        }

        var lines = Encoding.ASCII.GetString([.. header]).Split("\r\n");
        var start = lines[0].Split(' ');
        if (start.Length != 3 || !start[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
            return null;

        long? length = null;
        var expectsContinue = false;
        foreach (var line in lines.Skip(1))
        {
            if (line.IndexOf(':') is not (var colon and > 0))
                continue;
            var value = line.AsSpan(colon + 1).Trim();
            if (line.AsSpan(0, colon).Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                length = parsed;
            else if (line.AsSpan(0, colon).Equals("Expect", StringComparison.OrdinalIgnoreCase))
                expectsContinue = value.Equals("100-continue", StringComparison.OrdinalIgnoreCase);
        }
        return new Request(start[0], start[1], length, expectsContinue);
    }

    private static async Task RespondAsync(Stream stream, int status, string text, CancellationToken ct, string type = "text/plain")
    {
        var body = Encoding.UTF8.GetBytes(text);
        await WriteHeadAsync(stream, status, $"{type}; charset=utf-8", body.Length, ct);
        await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }

    private static async Task WriteHeadAsync(
        Stream stream, int status, string type, long length, CancellationToken ct, string extra = "") =>
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\n" +
            $"Content-Type: {type}\r\nContent-Length: {length}\r\n{extra}" +
            "Connection: close\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\n" +
            "Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; connect-src 'self'\r\n\r\n"), ct);

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var values = new Dictionary<string, string>();
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            if (pair.IndexOf('=') is var eq and > 0)
                values[pair[..eq]] = Uri.UnescapeDataString(pair[(eq + 1)..]);
        }
        return values;
    }

    /// <summary>The name comes from the network, so folders, forbidden characters and names like CON are removed from it.</summary>
    internal static string SafeFileName(string name)
    {
        name = name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
        var invalid = Path.GetInvalidFileNameChars();
        name = new string([.. name.Select(c => invalid.Contains(c) ? '_' : c)]).Trim(' ', '.');
        var extension = Path.GetExtension(name);
        var stem = Path.GetFileNameWithoutExtension(name);
        if (stem.Length > 100)
            stem = stem[..100];
        var device = stem.Split('.')[0].ToUpperInvariant();
        var reserved = device is "CON" or "PRN" or "AUX" or "NUL"
            || device.Length == 4 && (device.StartsWith("COM") || device.StartsWith("LPT")) && char.IsDigit(device[3]);
        return (reserved ? "_" : "") + stem + extension;
    }

    private sealed record Request(string Method, string Target, long? ContentLength, bool ExpectsContinue);
}
