using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;

namespace PhotoMarket.Core;

/// <summary>Загруженная модель с одним входом и одним выходом. Считает на видеокарте, а если не выходит, на процессоре.</summary>
internal sealed partial class AiSession : IDisposable
{
    private readonly string _path;
    private readonly AiNeeds _needs;
    private InferenceSession _session;
    private bool _onGpu;

    public AiSession(string path, AiNeeds needs)
    {
        _path = path;
        _needs = needs;
        try
        {
            EnsureMemory(needs.GpuCommit, 0);
            _session = Open(gpu: true);
            _onGpu = true;
        }
        catch (Exception ex) when (ex is OnnxRuntimeException or MediaProcessingException)
        {
            EnsureMemory(needs.CpuCommit, needs.CpuPhysical);
            _session = Open(gpu: false);
        }
    }

    public float[] Run(float[] input, long[] shape, CancellationToken ct)
    {
        try
        {
            return RunOnce(input, shape, ct);
        }
        catch (OnnxRuntimeException) when (_onGpu && !ct.IsCancellationRequested)
        {
            // Видеокарте не хватило памяти или драйвер её сбросил. Результат от этого не меняется, только время.
            _session.Dispose();
            _onGpu = false;
            EnsureMemory(_needs.CpuCommit, _needs.CpuPhysical);
            _session = Open(gpu: false);
            return RunOnce(input, shape, ct);
        }
    }

    public void Dispose() => _session.Dispose();

    private float[] RunOnce(float[] input, long[] shape, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var options = new RunOptions();
        using var stop = ct.Register(() => options.Terminate = true);
        using var value = OrtValue.CreateTensorValueFromMemory(input, shape);
        try
        {
            using var results = _session.Run(options, [_session.InputNames[0]], [value], [_session.OutputNames[0]]);
            return results[0].GetTensorDataAsSpan<float>().ToArray();
        }
        catch (OnnxRuntimeException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }

    private InferenceSession Open(bool gpu)
    {
        using var options = new SessionOptions { LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_FATAL, EnableMemoryPattern = false };
        if (gpu)
        {
            // Оптимизация графа на процессоре ускоряет, а на видеокарте вчетверо поднимает расход памяти большой модели.
            options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_DISABLE_ALL;
            options.AppendExecutionProvider("DML", new Dictionary<string, string>
            {
                ["performance_preference"] = "high_performance",
                ["device_filter"] = "gpu",
            });
        }
        else
        {
            options.EnableCpuMemArena = false; // Иначе память растёт от запуска к запуску.
        }
        return new InferenceSession(_path, options);
    }

    private static void EnsureMemory(long commit, long physical)
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status))
            return;
        if (status.AvailableCommit < (ulong)commit || status.AvailablePhysical < (ulong)physical)
            throw new MediaProcessingException(
                $"Не хватает памяти: нужно около {FileSize.Format(Math.Max(commit, physical))} свободной. Закройте другие программы и повторите.");
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalCommit, AvailableCommit, TotalVirtual, AvailableVirtual, AvailableExtended;
    }
}

/// <summary>Сколько свободной памяти в байтах нужно модели. Commit включает файл подкачки.</summary>
internal sealed record AiNeeds(long GpuCommit, long CpuCommit, long CpuPhysical);