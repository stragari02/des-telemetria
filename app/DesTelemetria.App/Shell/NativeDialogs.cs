using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace DesTelemetria;

/// <summary>
/// Classic Windows open dialogs (IFileOpenDialog). Unlike Windows.Storage.Pickers, they also work when the app
/// runs as administrator: the WinUI pickers throw in an elevated process, and that closed the app.
/// They are modal to the window that contains <c>owner</c> (main window or a tool window).
/// </summary>
internal static class NativeDialogs
{
    /// <summary>Lets the user choose one or more files. Empty when cancelled.</summary>
    public static List<string> PickFiles(FrameworkElement owner, string filterName, IEnumerable<string> extensions) =>
        Show(Owner(owner), folder: false, multi: true, filterName, extensions);

    /// <summary>Lets the user choose a folder. Null when cancelled.</summary>
    public static string? PickFolder(FrameworkElement owner) =>
        Show(Owner(owner), folder: true, multi: false, null, null).FirstOrDefault();

    private static IntPtr Owner(FrameworkElement e)
    {
        try
        {
            if (e.XamlRoot?.ContentIslandEnvironment is { } env)
                return Microsoft.UI.Win32Interop.GetWindowFromWindowId(env.AppWindowId);
        }
        catch { }
        return WinRT.Interop.WindowNative.GetWindowHandle(App.Shell);
    }

    private const uint FOS_PICKFOLDERS = 0x20, FOS_FORCEFILESYSTEM = 0x40, FOS_ALLOWMULTISELECT = 0x200,
                       FOS_PATHMUSTEXIST = 0x800, FOS_FILEMUSTEXIST = 0x1000;
    private const int ERROR_CANCELLED = unchecked((int)0x800704C7);
    private const uint SIGDN_FILESYSPATH = 0x80058000;

    private static List<string> Show(IntPtr hwnd, bool folder, bool multi, string? filterName, IEnumerable<string>? extensions)
    {
        var result = new List<string>();
        var dialog = (IFileOpenDialog)new FileOpenDialogCoClass();
        try
        {
            dialog.GetOptions(out var o);
            o |= FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST;
            o |= folder ? FOS_PICKFOLDERS : FOS_FILEMUSTEXIST;
            if (multi) o |= FOS_ALLOWMULTISELECT;
            dialog.SetOptions(o);
            if (extensions is not null)
            {
                var spec = string.Join(";", extensions.Select(x => "*" + x));
                dialog.SetFileTypes(2, new[]
                {
                    new FilterSpec { Name = filterName ?? spec, Spec = spec },
                    new FilterSpec { Name = T("All files"), Spec = "*.*" },
                });
            }

            var hr = dialog.Show(hwnd);
            if (hr == ERROR_CANCELLED) return result;
            Marshal.ThrowExceptionForHR(hr);

            dialog.GetResults(out var items);
            items.GetCount(out var n);
            for (uint i = 0; i < n; i++)
            {
                items.GetItemAt(i, out var item);
                item.GetDisplayName(SIGDN_FILESYSPATH, out var p);
                try { if (Marshal.PtrToStringUni(p) is { Length: > 0 } s) result.Add(s); }
                finally { Marshal.FreeCoTaskMem(p); }
            }
        }
        finally { Marshal.ReleaseComObject(dialog); }
        return result;
    }

    // ------------------------------------------------------------------ COM declarations (shobjidl_core.h)
    [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
    private class FileOpenDialogCoClass { }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FilterSpec
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string Name;
        [MarshalAs(UnmanagedType.LPWStr)] public string Spec;
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem ppsi);
        void GetDisplayName(uint sigdnName, out IntPtr ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppvOut);
        void GetPropertyStore(int flags, ref Guid riid, out IntPtr ppv);
        void GetPropertyDescriptionList(IntPtr keyType, ref Guid riid, out IntPtr ppv);
        void GetAttributes(int attribFlags, uint sfgaoMask, out uint psfgaoAttribs);
        void GetCount(out uint pdwNumItems);
        void GetItemAt(uint dwIndex, out IShellItem ppsi);
        void EnumItems(out IntPtr ppenumShellItems);
    }

    [ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog
    {
        // IModalWindow
        [PreserveSig] int Show(IntPtr hwndOwner);
        // IFileDialog
        void SetFileTypes(uint cFileTypes, [MarshalAs(UnmanagedType.LPArray)] FilterSpec[] rgFilterSpec);
        void SetFileTypeIndex(uint iFileType);
        void GetFileTypeIndex(out uint piFileType);
        void Advise(IntPtr pfde, out uint pdwCookie);
        void Unadvise(uint dwCookie);
        void SetOptions(uint fos);
        void GetOptions(out uint pfos);
        void SetDefaultFolder(IShellItem psi);
        void SetFolder(IShellItem psi);
        void GetFolder(out IShellItem ppsi);
        void GetCurrentSelection(out IShellItem ppsi);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetFileName(out IntPtr pszName);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        void GetResult(out IShellItem ppsi);
        void AddPlace(IShellItem psi, int fdap);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        void Close(int hr);
        void SetClientGuid(ref Guid guid);
        void ClearClientData();
        void SetFilter(IntPtr pFilter);
        // IFileOpenDialog
        void GetResults(out IShellItemArray ppenum);
        void GetSelectedItems(out IShellItemArray ppsai);
    }
}
