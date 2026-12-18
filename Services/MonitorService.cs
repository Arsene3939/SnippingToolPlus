using System.Runtime.InteropServices;

namespace SnippingToolPlus.Services;

public record MonitorInfo(
    int DxgiOutputIndex,
    int AdapterIndex,
    string DeviceName,
    int Left,
    int Top,
    int Width,
    int Height,
    bool IsPrimary)
{
    public int Right => Left + Width;
    public int Bottom => Top + Height;
}

public record WindowSnapRect(IntPtr Handle, string Title, int Left, int Top, int Width, int Height);

public static class MonitorService
{
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_OUTPUT_DESC
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        public RECT DesktopCoordinates;
        public int AttachedToDesktop;
        public int Rotation;
        public IntPtr Monitor;
    }

    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        void SetPrivateData();
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();
        [PreserveSig] int EnumAdapters(uint adapter, out IntPtr ppAdapter);
        void MakeWindowAssociation();
        void GetWindowAssociation();
        void CreateSwapChain();
        void CreateSoftwareAdapter();
        [PreserveSig] int EnumAdapters1(uint adapter, out IDXGIAdapter1? ppAdapter);
        [PreserveSig] int IsCurrent();
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        void SetPrivateData();
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();
        [PreserveSig] int EnumOutputs(uint output, out IDXGIOutput? ppOutput);
        void GetDesc();
        void CheckInterfaceSupport();
        void GetDesc1();
    }

    [ComImport, Guid("ae02eedb-c735-4690-8d52-5a8dc20213aa"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIOutput
    {
        void SetPrivateData();
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();
        [PreserveSig] int GetDesc(out DXGI_OUTPUT_DESC pDesc);
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IDXGIFactory1 ppFactory);

    public static List<MonitorInfo> GetMonitors()
    {
        var result = new List<MonitorInfo>();
        try
        {
            var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
            if (CreateDXGIFactory1(ref iid, out var factory) == 0 && factory != null)
            {
                try
                {
                    for (uint a = 0; ; a++)
                    {
                        if (factory.EnumAdapters1(a, out var adapter) != 0 || adapter == null) break;
                        try
                        {
                            for (uint o = 0; ; o++)
                            {
                                if (adapter.EnumOutputs(o, out var output) != 0 || output == null) break;
                                try
                                {
                                    if (output.GetDesc(out var desc) == 0 && desc.AttachedToDesktop != 0)
                                    {
                                        var r = desc.DesktopCoordinates;
                                        result.Add(new MonitorInfo(
                                            DxgiOutputIndex: (int)o,
                                            AdapterIndex: (int)a,
                                            DeviceName: desc.DeviceName,
                                            Left: r.Left,
                                            Top: r.Top,
                                            Width: r.Right - r.Left,
                                            Height: r.Bottom - r.Top,
                                            IsPrimary: r.Left == 0 && r.Top == 0));
                                    }
                                }
                                finally
                                {
                                    Marshal.FinalReleaseComObject(output);
                                }
                            }
                        }
                        finally
                        {
                            Marshal.FinalReleaseComObject(adapter);
                        }
                    }
                }
                finally
                {
                    Marshal.FinalReleaseComObject(factory);
                }
            }
        }
        catch { }

        if (result.Count == 0)
        {
            int idx = 0;
            foreach (var s in System.Windows.Forms.Screen.AllScreens)
            {
                result.Add(new MonitorInfo(idx++, 0, s.DeviceName, s.Bounds.Left, s.Bounds.Top, s.Bounds.Width, s.Bounds.Height, s.Primary));
            }
        }
        return result;
    }

    /// <summary>
    /// Finds a single DXGI monitor that completely contains the physical pixel rectangle.
    /// Returns null if the rectangle spans across multiple monitors (caller falls back to gdigrab).
    /// </summary>
    public static MonitorInfo? FindContainingMonitor(int x, int y, int width, int height)
    {
        var monitors = GetMonitors();
        // Prefer adapter 0 first (matches ffmpeg ddagrab default adapter)
        foreach (var m in monitors.OrderBy(m => m.AdapterIndex).ThenBy(m => m.DxgiOutputIndex))
        {
            if (x >= m.Left && y >= m.Top && x + width <= m.Right && y + height <= m.Bottom)
            {
                return m;
            }
        }
        return null;
    }

    public static RECT GetVirtualScreenPhysicalBounds()
    {
        return new RECT
        {
            Left = GetSystemMetrics(76),   // SM_XVIRTUALSCREEN
            Top = GetSystemMetrics(77),    // SM_YVIRTUALSCREEN
            Right = GetSystemMetrics(76) + GetSystemMetrics(78), // SM_CXVIRTUALSCREEN
            Bottom = GetSystemMetrics(77) + GetSystemMetrics(79) // SM_CYVIRTUALSCREEN
        };
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    public static List<WindowSnapRect> GetVisibleWindows(IntPtr excludeHandle)
    {
        var list = new List<WindowSnapRect>();
        var sb = new System.Text.StringBuilder(256);
        int rectSize = Marshal.SizeOf<RECT>();
        EnumWindows((hWnd, _) =>
        {
            if (hWnd == excludeHandle || !IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;

            // Fast cheap filter before cross-process DWM IPC calls
            if (GetWindowTextLength(hWnd) <= 0) return true;

            // Skip cloaked UWP/shell windows
            if (DwmGetWindowAttribute(hWnd, 14 /*DWMWA_CLOAKED*/, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            if (DwmGetWindowAttribute(hWnd, 9 /*DWMWA_EXTENDED_FRAME_BOUNDS*/, out RECT rect, rectSize) != 0)
                return true;

            int w = rect.Right - rect.Left;
            int h = rect.Bottom - rect.Top;
            if (w < 80 || h < 80) return true;

            sb.Clear();
            GetWindowText(hWnd, sb, sb.Capacity);
            var title = sb.ToString();
            if (string.IsNullOrWhiteSpace(title)) return true;

            list.Add(new WindowSnapRect(hWnd, title, rect.Left, rect.Top, w, h));
            return true;
        }, IntPtr.Zero);
        return list;
    }
}
