using System.Runtime.InteropServices;

namespace SnippingToolPlus.Services;

/// <summary>
/// Fast, non-blocking Win32 Unicode text clipboard helper.
/// Bypasses WPF's OLE Clipboard (OleSetClipboard + OleFlushClipboard), which can stall
/// the UI thread for 1–3+ seconds when Windows Clipboard History, IMEs, or clipboard
/// managers transiently lock the clipboard upon WM_CLIPBOARDUPDATE.
/// </summary>
public static class ClipboardService
{
    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    /// <summary>
    /// Writes plain Unicode text directly to the Win32 clipboard in &lt; 1 ms.
    /// The OS takes ownership of the HGLOBAL immediately so data persists after app exit.
    /// </summary>
    public static bool TrySetText(string text)
    {
        if (text == null) return false;

        int byteCount = (text.Length + 1) * sizeof(char);

        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                Thread.Sleep(8);
                continue;
            }

            IntPtr hGlobal = IntPtr.Zero;
            try
            {
                if (!EmptyClipboard())
                {
                    Thread.Sleep(8);
                    continue;
                }

                hGlobal = GlobalAlloc(GMEM_MOVEABLE, (nuint)byteCount);
                if (hGlobal == IntPtr.Zero)
                    return false;

                IntPtr locked = GlobalLock(hGlobal);
                if (locked == IntPtr.Zero)
                {
                    GlobalFree(hGlobal);
                    hGlobal = IntPtr.Zero;
                    return false;
                }

                try
                {
                    Marshal.Copy(text.ToCharArray(), 0, locked, text.Length);
                    Marshal.WriteInt16(locked, text.Length * sizeof(char), 0); // NUL terminator
                }
                finally
                {
                    GlobalUnlock(hGlobal);
                }

                if (SetClipboardData(CF_UNICODETEXT, hGlobal) == IntPtr.Zero)
                {
                    GlobalFree(hGlobal);
                    hGlobal = IntPtr.Zero;
                    Thread.Sleep(8);
                    continue;
                }

                // Ownership transferred to the OS on success — do NOT free hGlobal.
                hGlobal = IntPtr.Zero;
                return true;
            }
            finally
            {
                if (hGlobal != IntPtr.Zero)
                    GlobalFree(hGlobal);
                CloseClipboard();
            }
        }

        return false;
    }
}
