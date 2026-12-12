using System.Runtime.InteropServices;
using System.Text;

namespace DeepSeekCHAN.Services.Hardware;

/// <summary>
/// CUDA 驱动 API（nvcuda.dll）探测。属性编号通过在本机 RTX 4070 Laptop 上与 GPU-Z 的
/// CUDA 分节逐项比对确定（SM=36、时钟 1980000 kHz、显存 8001000 kHz、位宽 128、L2 33554432 等）。
/// </summary>
internal static class CudaProbe
{
    private const int AttrMaxThreadsPerBlock = 1;
    private const int AttrMaxBlockDimX = 2;
    private const int AttrMaxBlockDimY = 3;
    private const int AttrMaxBlockDimZ = 4;
    private const int AttrMaxGridDimX = 5;
    private const int AttrMaxGridDimY = 6;
    private const int AttrMaxGridDimZ = 7;
    private const int AttrMaxSharedMemoryPerBlock = 8;
    private const int AttrTotalConstantMemory = 9;
    private const int AttrWarpSize = 10;
    private const int AttrMaxPitch = 11;
    private const int AttrMaxRegistersPerBlock = 12;
    private const int AttrClockRate = 13;
    private const int AttrTextureAlignment = 14;
    private const int AttrGpuOverlap = 15;
    private const int AttrMultiProcessorCount = 16;
    private const int AttrKernelExecTimeout = 17;
    private const int AttrIntegrated = 18;
    private const int AttrCanMapHostMemory = 19;
    private const int AttrComputeMode = 20;
    private const int AttrEccEnabled = 32;
    private const int AttrTccDriver = 35;
    private const int AttrMemoryClockRate = 36;
    private const int AttrMemoryBusWidth = 37;
    private const int AttrL2CacheSize = 38;
    private const int AttrMaxThreadsPerMultiProcessor = 39;
    private const int AttrAsyncEngineCount = 40;
    private const int AttrComputeCapabilityMajor = 75;
    private const int AttrComputeCapabilityMinor = 76;
    private const int AttrMaxSharedMemoryPerMultiprocessor = 81;
    private const int AttrMaxRegistersPerMultiprocessor = 82;
    private const int AttrMaxBlocksPerMultiprocessor = 106;
    private const int AttrPersistingL2CacheMaxSize = 108;
    private const int AttrMaxSharedMemoryPerBlockOptin = 97;

    private static bool _tried;
    private static int _count;

    public sealed record Info(
        string Name, int Major, int Minor, int MultiProcessors, int ClockKhz, int MemoryClockKhz,
        int BusWidth, int L2Cache, int PersistingL2, long GlobalMemory, int EccEnabled, int TccDriver,
        int ComputeMode, int AsyncEngines, int Integrated, int CanMapHostMemory, int KernelTimeout,
        int MaxThreadsPerBlock, int MaxBlockX, int MaxBlockY, int MaxBlockZ,
        int MaxGridX, int MaxGridY, int MaxGridZ, int MaxSharedPerBlock, int MaxSharedPerBlockOptin,
        int TotalConstant, int WarpSize, int MaxPitch, int MaxRegistersPerBlock, int TextureAlignment,
        int GpuOverlap, int MaxThreadsPerMultiProcessor, int MaxSharedPerMultiProcessor,
        int MaxRegistersPerMultiProcessor, int MaxBlocksPerMultiProcessor);

    public static int Devices
    {
        get
        {
            EnsureInit();
            return _count;
        }
    }

    private static void EnsureInit()
    {
        if (_tried) return;
        _tried = true;
        try
        {
            if (cuInit(0) != 0) return;
            if (cuDeviceGetCount(out var count) != 0) return;
            _count = count;
        }
        catch
        {
            _count = 0;
        }
    }

    public static Info? Read(int ordinal)
    {
        EnsureInit();
        if (ordinal < 0 || ordinal >= _count) return null;
        try
        {
            if (cuDeviceGet(out var device, ordinal) != 0) return null;
            var name = new StringBuilder(256);
            if (cuDeviceGetName(name, name.Capacity, device) != 0) return null;

            // 首选 cuDeviceTotalMem：不需要建立上下文，最省事也最可靠。
            var total = 0L;
            try
            {
                if (cuDeviceTotalMemV2(out var deviceBytes, device) == 0) total = (long)deviceBytes;
            }
            catch (EntryPointNotFoundException)
            {
            }
            catch (DllNotFoundException)
            {
            }

            // cuMemGetInfo 需要当前上下文；没有上下文时返回 0，所以先保留/设置主上下文。
            if (total <= 0 && cuDevicePrimaryCtxRetain(out var context, device) == 0 && context != IntPtr.Zero)
            {
                try
                {
                    if (cuCtxSetCurrent(context) == 0 && cuMemGetInfo(out _, out var totalBytes) == 0)
                    {
                        total = (long)totalBytes;
                    }
                }
                finally
                {
                    cuDevicePrimaryCtxRelease(device);
                }
            }

            return new Info(
                name.ToString(),
                Attribute(AttrComputeCapabilityMajor, device),
                Attribute(AttrComputeCapabilityMinor, device),
                Attribute(AttrMultiProcessorCount, device),
                Attribute(AttrClockRate, device),
                Attribute(AttrMemoryClockRate, device),
                Attribute(AttrMemoryBusWidth, device),
                Attribute(AttrL2CacheSize, device),
                Attribute(AttrPersistingL2CacheMaxSize, device),
                total,
                Attribute(AttrEccEnabled, device),
                Attribute(AttrTccDriver, device),
                Attribute(AttrComputeMode, device),
                Attribute(AttrAsyncEngineCount, device),
                Attribute(AttrIntegrated, device),
                Attribute(AttrCanMapHostMemory, device),
                Attribute(AttrKernelExecTimeout, device),
                Attribute(AttrMaxThreadsPerBlock, device),
                Attribute(AttrMaxBlockDimX, device),
                Attribute(AttrMaxBlockDimY, device),
                Attribute(AttrMaxBlockDimZ, device),
                Attribute(AttrMaxGridDimX, device),
                Attribute(AttrMaxGridDimY, device),
                Attribute(AttrMaxGridDimZ, device),
                Attribute(AttrMaxSharedMemoryPerBlock, device),
                Attribute(AttrMaxSharedMemoryPerBlockOptin, device),
                Attribute(AttrTotalConstantMemory, device),
                Attribute(AttrWarpSize, device),
                Attribute(AttrMaxPitch, device),
                Attribute(AttrMaxRegistersPerBlock, device),
                Attribute(AttrTextureAlignment, device),
                Attribute(AttrGpuOverlap, device),
                Attribute(AttrMaxThreadsPerMultiProcessor, device),
                Attribute(AttrMaxSharedMemoryPerMultiprocessor, device),
                Attribute(AttrMaxRegistersPerMultiprocessor, device),
                Attribute(AttrMaxBlocksPerMultiprocessor, device));
        }
        catch
        {
            return null;
        }
    }

    private static int Attribute(int attribute, int device)
        => cuDeviceGetAttribute(out var value, attribute, device) == 0 ? value : 0;

    [DllImport("nvcuda.dll", EntryPoint = "cuInit")]
    private static extern int cuInit(uint flags);

    [DllImport("nvcuda.dll", EntryPoint = "cuDeviceGetCount")]
    private static extern int cuDeviceGetCount(out int count);

    [DllImport("nvcuda.dll", EntryPoint = "cuDeviceGet")]
    private static extern int cuDeviceGet(out int device, int ordinal);

    [DllImport("nvcuda.dll", EntryPoint = "cuDeviceGetName", CharSet = CharSet.Ansi)]
    private static extern int cuDeviceGetName(StringBuilder name, int length, int device);

    [DllImport("nvcuda.dll", EntryPoint = "cuDeviceGetAttribute")]
    private static extern int cuDeviceGetAttribute(out int value, int attribute, int device);

    [DllImport("nvcuda.dll", EntryPoint = "cuDevicePrimaryCtxRetain")]
    private static extern int cuDevicePrimaryCtxRetain(out IntPtr context, int device);

    [DllImport("nvcuda.dll", EntryPoint = "cuDevicePrimaryCtxRelease")]
    private static extern int cuDevicePrimaryCtxRelease(int device);

    [DllImport("nvcuda.dll", EntryPoint = "cuCtxSetCurrent")]
    private static extern int cuCtxSetCurrent(IntPtr context);

    [DllImport("nvcuda.dll", EntryPoint = "cuDeviceTotalMem_v2")]
    private static extern int cuDeviceTotalMemV2(out ulong bytes, int device);

    [DllImport("nvcuda.dll", EntryPoint = "cuMemGetInfo")]
    private static extern int cuMemGetInfo(out ulong free, out ulong total);
}
