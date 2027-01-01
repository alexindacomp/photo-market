using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PhotoMarket.Core;

public enum DriveKind { Usb, SdCard }

public sealed record ExternalDrive(string Root, string Label, DriveKind Kind, long TotalSize)
{
    public string DisplayName
    {
        get
        {
            var name = Label.Length > 0 ? Label : Kind == DriveKind.SdCard ? "SD-карта" : "USB-накопитель";
            return $"{name} ({Root.TrimEnd('\\')})";
        }
    }
}

/// <summary>
/// Watches external drives. The window calls <see cref="RefreshAsync"/> on WM_DEVICECHANGE,
/// and infrequent polling covers card readers that do not report a card change.
/// </summary>
public sealed class DriveMonitor(Func<IReadOnlyList<ExternalDrive>> probe) : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly CancellationTokenSource _stop = new();

    public DriveMonitor() : this(ExternalDrives.GetAll) { }

    /// <summary>Raised on a background thread and only when the list has really changed.</summary>
    public event Action<IReadOnlyList<ExternalDrive>>? Changed;

    public IReadOnlyList<ExternalDrive> Current { get; private set; } = [];

    public void Start() => _ = PollAsync(_stop.Token);

    public async Task RefreshAsync()
    {
        await _lock.WaitAsync();
        try
        {
            var drives = await Task.Run(probe);
            if (drives.SequenceEqual(Current))
                return;
            Current = drives;
            Changed?.Invoke(drives);
        }
        finally
        {
            _lock.Release();
        }
    }

    public void Dispose() => _stop.Cancel();

    private async Task PollAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(PollInterval);
            do await RefreshAsync();
            while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) { }
    }
}

public static partial class ExternalDrives
{
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const int BusTypeUsb = 7, BusTypeSd = 12, BusTypeMmc = 13;
    private const int BusTypeOffset = 28; // STORAGE_DEVICE_DESCRIPTOR.BusType

    public static IReadOnlyList<ExternalDrive> GetAll()
    {
        var result = new List<ExternalDrive>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                // Windows treats USB disks and SSDs as Fixed, so the bus type decides, not DriveType.
                if (drive.DriveType is not (DriveType.Removable or DriveType.Fixed) || !drive.IsReady)
                    continue;
                DriveKind? kind = GetBusType(drive.Name) switch
                {
                    BusTypeSd or BusTypeMmc => DriveKind.SdCard,
                    BusTypeUsb => DriveKind.Usb,
                    _ => drive.DriveType == DriveType.Removable ? DriveKind.Usb : null,
                };
                if (kind is { } k)
                    result.Add(new ExternalDrive(drive.Name, drive.VolumeLabel, k, drive.TotalSize));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The drive was removed during polling.
            }
        }
        return result;
    }

    private static int? GetBusType(string root)
    {
        // Zero access allows asking for disk properties without administrator rights.
        using var handle = CreateFile($@"\\.\{root[0]}:", 0, 3, 0, 3, 0, 0);
        if (handle.IsInvalid)
            return null;
        Span<byte> query = stackalloc byte[12]; // StorageDeviceProperty, PropertyStandardQuery
        query.Clear();
        Span<byte> output = stackalloc byte[1024];
        return DeviceIoControl(handle, IoctlStorageQueryProperty, query, query.Length, output, output.Length, out var read, 0)
            && read >= BusTypeOffset + sizeof(int)
            ? BitConverter.ToInt32(output[BusTypeOffset..])
            : null;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(
        string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeFileHandle device, uint code, ReadOnlySpan<byte> input, int inputSize,
        Span<byte> output, int outputSize, out int returned, nint overlapped);
}
