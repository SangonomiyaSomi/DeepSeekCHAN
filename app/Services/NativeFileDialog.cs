using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace DeepSeekCHAN.Services;

/// <summary>
/// 原生 Win32 文件对话框。不用 Windows.Storage.Pickers：应用以管理员身份运行时，
/// WinRT 选择器会在 CoreMessaging 初始化阶段崩溃（0xc000027b）。
/// </summary>
public static class NativeFileDialog
{
    private const uint FOS_OVERWRITEPROMPT = 0x00000002;
    private const uint FOS_STRICTFILETYPES = 0x00000004;
    private const uint FOS_NOCHANGEDIR = 0x00000008;
    private const uint FOS_PICKFOLDERS = 0x00000020;
    private const uint FOS_FORCEFILESYSTEM = 0x00000040;
    private const uint FOS_ALLNONSTORAGEITEMS = 0x00000080;
    private const uint FOS_FILEMUSTEXIST = 0x00001000;
    private const uint FOS_PATHMUSTEXIST = 0x00000800;
    private const uint SIGDN_FILESYSPATH = 0x80058000;
    private const int ERROR_CANCELLED = unchecked((int)0x800704C7);

    public static string? PickFile(Window? window, string filter = "*")
    {
        var dialog = CreateDialog(typeof(FileOpenDialogCoClass));
        if (dialog is null) return null;
        try
        {
            var spec = ToSpec(filter);
            if (spec is not null)
            {
                dialog.SetFileTypes(1, new[] { spec.Value });
                dialog.SetFileTypeIndex(1);
            }

            dialog.SetOptions(FOS_FORCEFILESYSTEM | FOS_FILEMUSTEXIST | FOS_PATHMUSTEXIST | FOS_NOCHANGEDIR);
            return ShowAndGetPath(dialog, window);
        }
        finally
        {
            Release(dialog);
        }
    }

    public static string? PickFolder(Window? window)
    {
        var dialog = CreateDialog(typeof(FileOpenDialogCoClass));
        if (dialog is null) return null;
        try
        {
            dialog.SetOptions(FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST | FOS_NOCHANGEDIR);
            return ShowAndGetPath(dialog, window);
        }
        finally
        {
            Release(dialog);
        }
    }

    public static string? PickSaveFile(Window? window, string suggestedName, string extension, string typeLabel)
    {
        var dialog = CreateDialog(typeof(FileSaveDialogCoClass));
        if (dialog is null) return null;
        try
        {
            var ext = NormalizeExtension(extension);
            if (!string.IsNullOrWhiteSpace(suggestedName))
            {
                var name = suggestedName.EndsWith(ext, StringComparison.OrdinalIgnoreCase) ? suggestedName : suggestedName + ext;
                dialog.SetFileName(name);
            }

            if (!string.IsNullOrWhiteSpace(ext))
            {
                dialog.SetDefaultExtension(ext.TrimStart('.'));
                var spec = new COMDLG_FILTERSPEC
                {
                    pszName = string.IsNullOrWhiteSpace(typeLabel) ? ext : typeLabel,
                    pszSpec = "*" + ext,
                };
                dialog.SetFileTypes(1, new[] { spec });
                dialog.SetFileTypeIndex(1);
            }

            dialog.SetOptions(FOS_OVERWRITEPROMPT | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST | FOS_NOCHANGEDIR);
            return ShowAndGetPath(dialog, window);
        }
        finally
        {
            Release(dialog);
        }
    }

    private static IFileDialog? CreateDialog(Type comType)
    {
        try
        {
            var type = Type.GetTypeFromCLSID(comType.GUID);
            if (type is null) return null;
            return Activator.CreateInstance(type) as IFileDialog;
        }
        catch (COMException)
        {
            return null;
        }
    }

    private static string? ShowAndGetPath(IFileDialog dialog, Window? window)
    {
        var owner = window is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(window);
        if (dialog.Show(owner) != 0)
        {
            return null;
        }

        IShellItem? item = null;
        try
        {
            if (dialog.GetResult(out item) != 0 || item is null)
            {
                return null;
            }

            if (item.GetDisplayName(SIGDN_FILESYSPATH, out var ptr) != 0 || ptr == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                return Marshal.PtrToStringUni(ptr);
            }
            finally
            {
                Marshal.FreeCoTaskMem(ptr);
            }
        }
        catch (COMException ex) when (ex.HResult == ERROR_CANCELLED)
        {
            return null;
        }
        finally
        {
            if (item is not null)
            {
                Release(item);
            }
        }
    }

    private static COMDLG_FILTERSPEC? ToSpec(string filter)
    {
        if (string.IsNullOrWhiteSpace(filter) || filter == "*")
        {
            return null;
        }

        var patterns = filter.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (patterns.Length == 0)
        {
            return null;
        }

        var normalized = patterns.Select(p => p.Contains('*') || p.Contains('?') ? p : "*" + NormalizeExtension(p)).ToArray();
        return new COMDLG_FILTERSPEC
        {
            pszName = string.Join("; ", normalized),
            pszSpec = string.Join("; ", normalized),
        };
    }

    private static string NormalizeExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return string.Empty;
        }

        return (extension.StartsWith('.') ? extension : "." + extension).Trim();
    }

    private static void Release(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            Marshal.FinalReleaseComObject(obj);
        }
    }

    [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
    private class FileOpenDialogCoClass { }

    [ComImport, Guid("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B")]
    private class FileSaveDialogCoClass { }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct COMDLG_FILTERSPEC
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string pszName;
        [MarshalAs(UnmanagedType.LPWStr)] public string pszSpec;
    }

    [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        [PreserveSig] int Show(IntPtr parent);
        [PreserveSig] int SetFileTypes(uint cFileTypes, [MarshalAs(UnmanagedType.LPArray)] COMDLG_FILTERSPEC[] rgFilterSpec);
        [PreserveSig] int SetFileTypeIndex(uint iFileType);
        [PreserveSig] int GetFileTypeIndex(out uint piFileType);
        [PreserveSig] int Advise(IntPtr pfde, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOptions(uint fos);
        [PreserveSig] int GetOptions(out uint pfos);
        [PreserveSig] int SetDefaultFolder(IShellItem psi);
        [PreserveSig] int SetFolder(IShellItem psi);
        [PreserveSig] int GetFolder(out IShellItem ppsi);
        [PreserveSig] int GetCurrentSelection(out IShellItem ppsi);
        [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        [PreserveSig] int GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
        [PreserveSig] int SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        [PreserveSig] int SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
        [PreserveSig] int SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        [PreserveSig] int GetResult(out IShellItem ppsi);
        [PreserveSig] int AddPlace(IShellItem psi, int fdap);
        [PreserveSig] int SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        [PreserveSig] int Close(int hr);
        [PreserveSig] int SetClientGuid(ref Guid guid);
        [PreserveSig] int ClearClientData();
        [PreserveSig] int SetFilter(IntPtr pFilter);
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetParent(out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(uint sigdnName, out IntPtr ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }
}