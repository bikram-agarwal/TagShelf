using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TagShelf.App.Shell;

public readonly record struct ProcessDiagnosticSnapshot(
    double CpuPercent,
    long PrivateBytes,
    long WorkingSetBytes,
    long ManagedHeapBytes,
    int Gen0Collections,
    int Gen1Collections,
    int Gen2Collections,
    ulong? GpuVramUsageBytes,
    ulong? GpuVramBudgetBytes);

/// <summary>
/// Lightweight on-demand sampler for the F12 diagnostic HUD. Only allocated/active while the HUD is visible.
/// </summary>
public sealed class ProcessDiagnosticsSampler : IDisposable
{
    private static readonly Guid IidDxgiFactory1 = new("770AAE78-F26F-4DBA-A829-253C83D1B387");
    private static readonly Guid IidDxgiAdapter3 = new("645967A4-1392-4310-A798-8053CE3E93FD");
    private const uint DxgiMemorySegmentGroupLocal = 0;

    private readonly Process _process = Process.GetCurrentProcess();
    private TimeSpan _lastCpuTime;
    private long _lastTimestamp;
    private bool _hasBaseline;
    private nint _dxgiAdapter3;
    private bool _dxgiInitialized;

    public ProcessDiagnosticSnapshot Sample()
    {
        _process.Refresh();
        TimeSpan currentCpu = _process.TotalProcessorTime;
        long nowTimestamp = Stopwatch.GetTimestamp();

        double cpuPercent = 0;
        if (_hasBaseline)
        {
            double elapsedSeconds = (nowTimestamp - _lastTimestamp) / (double)Stopwatch.Frequency;
            if (elapsedSeconds > 0.01)
            {
                double cpuSeconds = (currentCpu - _lastCpuTime).TotalSeconds;
                cpuPercent = Math.Clamp((cpuSeconds / (elapsedSeconds * Environment.ProcessorCount)) * 100.0, 0.0, 100.0);
            }
        }

        _lastCpuTime = currentCpu;
        _lastTimestamp = nowTimestamp;
        _hasBaseline = true;

        var (vramUsage, vramBudget) = SampleGpuVram();

        return new ProcessDiagnosticSnapshot(
            CpuPercent: cpuPercent,
            PrivateBytes: _process.PrivateMemorySize64,
            WorkingSetBytes: _process.WorkingSet64,
            ManagedHeapBytes: GC.GetTotalMemory(forceFullCollection: false),
            Gen0Collections: GC.CollectionCount(0),
            Gen1Collections: GC.CollectionCount(1),
            Gen2Collections: GC.CollectionCount(2),
            GpuVramUsageBytes: vramUsage,
            GpuVramBudgetBytes: vramBudget);
    }

    private (ulong? Usage, ulong? Budget) SampleGpuVram()
    {
        if (!_dxgiInitialized)
        {
            _dxgiInitialized = true;
            _dxgiAdapter3 = AcquirePrimaryAdapter3();
        }

        if (_dxgiAdapter3 == 0) return (null, null);

        try
        {
            unsafe
            {
                nint* vtable = *(nint**)_dxgiAdapter3;
                var queryVideoMemoryInfo = (delegate* unmanaged[Stdcall]<nint, uint, uint, out DxgiQueryVideoMemoryInfo, int>)vtable[14];
                int hr = queryVideoMemoryInfo(_dxgiAdapter3, 0, DxgiMemorySegmentGroupLocal, out var memoryInfo);
                if (hr >= 0)
                {
                    return (memoryInfo.CurrentUsage, memoryInfo.Budget);
                }
            }
        }
        catch
        {
            // Fall through to unavailable
        }

        return (null, null);
    }

    private static nint AcquirePrimaryAdapter3()
    {
        nint factory = 0;
        nint adapter1 = 0;
        try
        {
            Guid factoryIid = IidDxgiFactory1;
            int hrFactory = CreateDXGIFactory1(in factoryIid, out factory);
            if (hrFactory < 0 || factory == 0) return 0;

            unsafe
            {
                nint* factoryVtable = *(nint**)factory;
                var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, out nint, int>)factoryVtable[12];
                int hrAdapter = enumAdapters1(factory, 0, out adapter1);
                if (hrAdapter < 0 || adapter1 == 0) return 0;
            }

            Guid adapter3Iid = IidDxgiAdapter3;
            int hrQuery = Marshal.QueryInterface(adapter1, in adapter3Iid, out nint adapter3);
            return hrQuery >= 0 ? adapter3 : 0;
        }
        catch
        {
            return 0;
        }
        finally
        {
            if (adapter1 != 0) Marshal.Release(adapter1);
            if (factory != 0) Marshal.Release(factory);
        }
    }

    public void Dispose()
    {
        if (_dxgiAdapter3 != 0)
        {
            Marshal.Release(_dxgiAdapter3);
            _dxgiAdapter3 = 0;
        }
        _process.Dispose();
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(in Guid riid, out nint factory);

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiQueryVideoMemoryInfo
    {
        public ulong Budget;
        public ulong CurrentUsage;
        public ulong AvailableForReservation;
        public ulong CurrentReservation;
    }
}
