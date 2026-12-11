using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DeepSeekCHAN.Services.Imaging;

/// <summary>
/// wimgapi.dll 的最小封装。所有数值来自 Windows Imaging API 文档与 Dism++ 的调用方式。
/// 保持这一层只做 P/Invoke，方便第三方版本变化时替换。
/// </summary>
internal static class WimNative
{
    public const uint GenericRead = 0x80000000;
    public const uint GenericWrite = 0x40000000;
    public const uint GenericMount = 0x20000000;

    public const uint CreateNew = 1;
    public const uint CreateAlways = 2;
    public const uint OpenExisting = 3;
    public const uint OpenAlways = 4;

    public const uint CompressNone = 0;
    public const uint CompressXpress = 1;
    public const uint CompressLzx = 2;
    public const uint CompressLzms = 3;

    public const uint MountReadOnly = 0x00000001;

    public const uint FlagVerify = 0x00000001;

    [DllImport("wimgapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr WIMCreateFile(
        string wimPath,
        uint desiredAccess,
        uint creationDisposition,
        uint flagsAndAttributes,
        uint compressionType,
        out uint creationResult);

    [DllImport("wimgapi.dll", SetLastError = true)]
    public static extern bool WIMCloseHandle(IntPtr handle);

    [DllImport("wimgapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr WIMLoadImage(IntPtr wimHandle, uint imageIndex);

    [DllImport("wimgapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr WIMCaptureImage(IntPtr wimHandle, string path, uint captureFlags);

    [DllImport("wimgapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool WIMApplyImage(IntPtr imageHandle, string path, uint applyFlags);

    [DllImport("wimgapi.dll", SetLastError = true)]
    public static extern bool WIMExportImage(IntPtr imageHandle, IntPtr targetWimHandle, uint flags);

    [DllImport("wimgapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool WIMSplitFile(IntPtr wimHandle, string partPath, ref long partSize, uint flags);

    [DllImport("wimgapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool WIMMountImageHandle(IntPtr imageHandle, string mountPath, uint mountFlags);

    [DllImport("wimgapi.dll", SetLastError = true)]
    public static extern bool WIMUnmountImageHandle(IntPtr imageHandle, uint unmountFlags);

    [DllImport("wimgapi.dll", SetLastError = true)]
    public static extern bool WIMCommitImageHandle(IntPtr imageHandle, uint commitFlags, out IntPtr newImageHandle);

    [DllImport("wimgapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool WIMUnmountImage(string mountPath, string wimPath, uint imageIndex, bool commitChanges);

    [DllImport("wimgapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool WIMAddImagePath(IntPtr imageHandle, string path, uint flags);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WimMountList
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string WimPath;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string MountPath;
        public uint ImageIndex;
        public int MountedForRW;
    }

    [DllImport("wimgapi.dll", SetLastError = true)]
    public static extern bool WIMGetMountedImages([Out] WimMountList[] mountList, ref uint size);

    [DllImport("wimgapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool WIMRemountImage(string mountPath, uint flags);

    [DllImport("wimgapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool WIMSetTemporaryPath(IntPtr wimHandle, string path);

    [DllImport("wimgapi.dll", SetLastError = true)]
    public static extern bool WIMGetImageInformation(IntPtr imageHandle, out IntPtr imageInfo, out uint size);

    [DllImport("wimgapi.dll", SetLastError = true)]
    public static extern IntPtr WIMRegisterLogFile(string logPath, uint flags);

    [DllImport("wimgapi.dll", SetLastError = true)]
    public static extern bool WIMUnregisterLogFile(IntPtr logHandle);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);

    public static void FreeImageInfo(IntPtr pointer) => LocalFree(pointer);

    public static string LastError()
    {
        var code = Marshal.GetLastWin32Error();
        return new Win32Exception(code).Message + "（" + code + "）";
    }

    public static bool IsInvalid(IntPtr handle) => handle == IntPtr.Zero || handle == new IntPtr(-1);
}
