using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Radios;
using Windows.Networking.Sockets;

namespace PhotoMarket.Core;

/// <summary>
/// Принимает файлы, которые телефон отправляет через «Поделиться → Bluetooth». Работает, пока открыто окно приёма,
/// и только с сопряжёнными устройствами.
/// </summary>
public sealed class BluetoothReceiver : IDisposable
{
    private readonly RfcommServiceProvider _service;
    private readonly StreamSocketListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly ObexReceiver _receiver;

    private BluetoothReceiver(RfcommServiceProvider service, ObexReceiver receiver)
    {
        _service = service;
        _receiver = receiver;
        _listener.ConnectionReceived += async (_, args) => await ServeAsync(args.Socket);
    }

    /// <exception cref="ServiceException">Bluetooth нет, он выключен или занят.</exception>
    public static async Task<BluetoothReceiver> StartAsync(ObexReceiver receiver)
    {
        try
        {
            var adapter = await BluetoothAdapter.GetDefaultAsync();
            if (adapter is not { IsClassicSupported: true })
                throw new ServiceException("На этом компьютере нет Bluetooth.");
            if (await adapter.GetRadioAsync() is { State: not RadioState.On })
                throw new ServiceException("Bluetooth выключен. Включите его в параметрах Windows и откройте это окно снова.");
            var result = new BluetoothReceiver(await RfcommServiceProvider.CreateAsync(RfcommServiceId.ObexObjectPush), receiver);
            try
            {
                await result._listener.BindServiceNameAsync(
                    result._service.ServiceId.AsString(), SocketProtectionLevel.BluetoothEncryptionWithAuthentication);
                result._service.StartAdvertising(result._listener);
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }
        catch (COMException ex)
        {
            throw new ServiceException($"Не удалось включить приём по Bluetooth. {ex.Message}", ex);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            _service.StopAdvertising();
        }
        catch (COMException)
        {
            // Приём не успел начаться или Bluetooth уже выключили.
        }
        _listener.Dispose();
    }

    private async Task ServeAsync(StreamSocket socket)
    {
        using (socket)
        using (_stop.Token.Register(socket.Dispose)) // Чтение из сокета Windows само на отмену не реагирует.
        {
            try
            {
                await _receiver.ServeAsync(socket.InputStream.AsStreamForRead(), socket.OutputStream.AsStreamForWrite(), _stop.Token);
            }
            catch (Exception ex) when (ex is IOException or COMException or OperationCanceledException or ObjectDisposedException)
            {
                // Телефон отключился или окно закрыли. Недокачанный временный файл уже удалён.
            }
        }
    }
}

/// <summary>Принимающая сторона протокола OBEX Object Push, по которому телефоны передают файлы через Bluetooth.</summary>
public sealed class ObexReceiver(Sandbox sandbox)
{
    private const byte Connect = 0x80, Disconnect = 0x81, Put = 0x02, PutFinal = 0x82, Abort = 0xFF;
    private const byte Continue = 0x90, Success = 0xA0, BadRequest = 0xC0, Forbidden = 0xC3, NotAcceptable = 0xC6,
        UnsupportedType = 0xCF, InternalError = 0xD0;
    private const byte NameHeader = 0x01, LengthHeader = 0xC3, TimeHeader = 0x44, TargetHeader = 0x46, BodyHeader = 0x48, EndOfBodyHeader = 0x49;

    /// <summary>Вызывается в фоновом потоке для каждого файла, в том числе непринятого.</summary>
    public event Action<ImportResult>? Received;

    /// <summary>Имя файла и принятая доля от 0 до 1. Доля равна null, если телефон не назвал размер.</summary>
    public event Action<string, double?>? Progress;

    public async Task ServeAsync(Stream input, Stream output, CancellationToken ct = default)
    {
        Incoming? file = null;
        try
        {
            while (await ReadPacketAsync(input, ct) is var (code, data))
            {
                switch (code)
                {
                    case Connect:
                        // Поле Target означает запрос к другой службе, например к списку контактов.
                        var foreign = data.Length < 4 || Headers(data.AsMemory(4)).Any(h => h.Id == TargetHeader);
                        await RespondAsync(output, foreign ? NotAcceptable : Success, [0x10, 0, 0xFF, 0xFF], ct);
                        break;
                    case Put or PutFinal:
                        file ??= new Incoming(sandbox.NewTempPath());
                        var answer = await StoreAsync(file, data, code == PutFinal, ct);
                        if (answer != Continue)
                        {
                            await file.DisposeAsync();
                            file = null;
                        }
                        await RespondAsync(output, answer, [], ct);
                        break;
                    case Abort:
                        if (file is not null)
                            await file.DisposeAsync();
                        file = null;
                        await RespondAsync(output, Success, [], ct);
                        break;
                    case Disconnect:
                        await RespondAsync(output, Success, [], ct);
                        return;
                    default:
                        await RespondAsync(output, Forbidden, [], ct);
                        break;
                }
            }
        }
        finally
        {
            if (file is not null)
                await file.DisposeAsync();
        }
    }

    private async Task<byte> StoreAsync(Incoming file, byte[] data, bool final, CancellationToken ct)
    {
        try
        {
            foreach (var (id, value) in Headers(data))
            {
                switch (id)
                {
                    case NameHeader:
                        file.Name = PhoneTransferServer.SafeFileName(Encoding.BigEndianUnicode.GetString(value.Span).TrimEnd('\0'));
                        break;
                    case LengthHeader:
                        file.Length = BinaryPrimitives.ReadUInt32BigEndian(value.Span);
                        break;
                    case TimeHeader when DateTime.TryParseExact(Encoding.ASCII.GetString(value.Span).TrimEnd('\0', 'Z'),
                        "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time):
                        file.ModifiedUtc = time;
                        break;
                    case BodyHeader or EndOfBodyHeader:
                        if (MediaTypes.KindOf(file.Name) is null)
                            return Reject(file, UnsupportedType, "это не фото, видео или аудио");
                        await file.Body.WriteAsync(value, ct);
                        break;
                }
            }
            if (MediaTypes.KindOf(file.Name) is null && (final || file.Name.Length > 0))
                return Reject(file, UnsupportedType, "это не фото, видео или аудио");
            var size = file.Size;
            Progress?.Invoke(file.Name, file.Length is > 0 and var length ? Math.Min(1, (double)size / length) : null);
            if (!final)
                return Continue;
            if (size == 0 || file.Length is > 0 and var expected && size != expected)
                return Reject(file, BadRequest, "файл пришёл не полностью");

            await file.Body.DisposeAsync();
            Received?.Invoke(await sandbox.AddReceivedAsync(file.Path, file.Name, file.ModifiedUtc, ct));
            return Success;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Reject(file, InternalError, ex.Message);
        }
        catch (ArgumentOutOfRangeException)
        {
            return Reject(file, BadRequest, "телефон прислал повреждённые данные");
        }
    }

    private byte Reject(Incoming file, byte code, string reason)
    {
        Received?.Invoke(new ImportResult(file.Name.Length > 0 ? file.Name : "Файл без имени", ImportStatus.Failed, Error: reason));
        return code;
    }

    /// <returns>null, если телефон закрыл соединение.</returns>
    private static async Task<(byte Code, byte[] Data)?> ReadPacketAsync(Stream input, CancellationToken ct)
    {
        var head = new byte[3];
        if (await input.ReadAtLeastAsync(head, 3, throwOnEndOfStream: false, ct) < 3)
            return null;
        var length = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(1));
        if (length < 3)
            throw new IOException("Повреждённый пакет OBEX.");
        var data = new byte[length - 3];
        await input.ReadExactlyAsync(data, ct);
        return (head[0], data);
    }

    private static async Task RespondAsync(Stream output, byte code, byte[] data, CancellationToken ct)
    {
        var packet = new byte[3 + data.Length];
        packet[0] = code;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(1), (ushort)packet.Length);
        data.CopyTo(packet, 3);
        await output.WriteAsync(packet, ct);
        await output.FlushAsync(ct);
    }

    /// <summary>Два старших бита номера заголовка задают вид значения: строка, байты с длиной, 1 байт или 4 байта.</summary>
    private static IEnumerable<(byte Id, ReadOnlyMemory<byte> Value)> Headers(ReadOnlyMemory<byte> data)
    {
        while (data.Length > 0)
        {
            var id = data.Span[0];
            var (start, end) = (id >> 6) switch
            {
                2 => (1, 2),
                3 => (1, 5),
                _ when data.Length >= 3 => (3, BinaryPrimitives.ReadUInt16BigEndian(data.Span[1..])),
                _ => throw new ArgumentOutOfRangeException(nameof(data)),
            };
            if (end < start || end > data.Length)
                throw new ArgumentOutOfRangeException(nameof(data));
            yield return (id, data[start..end]);
            data = data[end..];
        }
    }

    private sealed class Incoming(string path) : IAsyncDisposable
    {
        private readonly FileStream _body = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);

        public string Path => path;
        public string Name { get; set; } = "";
        public uint? Length { get; set; }
        public DateTime ModifiedUtc { get; set; } = DateTime.UtcNow;
        public Stream Body => _body;
        public long Size => _body.Position;

        public async ValueTask DisposeAsync()
        {
            await _body.DisposeAsync();
            await Sandbox.DeleteTempAsync(path);
        }
    }
}
