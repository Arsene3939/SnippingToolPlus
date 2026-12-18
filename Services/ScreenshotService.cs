using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SnippingToolPlus.Services;

public static class ScreenshotService
{
    /// <summary>
    /// Captures the entire virtual desktop (all monitors, physical pixels) into a GDI+ Bitmap
    /// BEFORE showing the overlay, freezing animations and menus just like native Win+Shift+S.
    /// </summary>
    public static (Bitmap bitmap, MonitorService.RECT virtualBounds) CaptureVirtualScreen()
    {
        var bounds = MonitorService.GetVirtualScreenPhysicalBounds();
        int w = Math.Max(1, bounds.Right - bounds.Left);
        int h = Math.Max(1, bounds.Bottom - bounds.Top);

        var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, new System.Drawing.Size(w, h), CopyPixelOperation.SourceCopy);
        }
        return (bmp, bounds);
    }

    public static BitmapSource ToBitmapSource(Bitmap bmp)
    {
        var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        try
        {
            var src = BitmapSource.Create(
                bmp.Width, bmp.Height, 96, 96,
                PixelFormats.Pbgra32, null,
                data.Scan0, data.Stride * bmp.Height, data.Stride);
            src.Freeze();
            return src;
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    public static BitmapSource CropRectangle(Bitmap fullScreen, int relX, int relY, int width, int height)
    {
        int x = Math.Clamp(relX, 0, Math.Max(0, fullScreen.Width - 1));
        int y = Math.Clamp(relY, 0, Math.Max(0, fullScreen.Height - 1));
        int w = Math.Clamp(width, 1, fullScreen.Width - x);
        int h = Math.Clamp(height, 1, fullScreen.Height - y);

        int dstStride = w * 4;
        int totalBytes = dstStride * h;
        unsafe
        {
            byte* nativeBuf = (byte*)NativeMemory.Alloc((nuint)totalBytes);
            try
            {
                var data = fullScreen.LockBits(
                    new Rectangle(x, y, w, h),
                    ImageLockMode.ReadOnly,
                    System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                try
                {
                    byte* srcBase = (byte*)data.Scan0;
                    for (int row = 0; row < h; row++)
                    {
                        Buffer.MemoryCopy(
                            srcBase + (long)row * data.Stride,
                            nativeBuf + (long)row * dstStride,
                            dstStride,
                            dstStride);
                    }
                }
                finally
                {
                    fullScreen.UnlockBits(data);
                }

                var src = BitmapSource.Create(
                    w, h, 96, 96,
                    PixelFormats.Pbgra32, null,
                    (IntPtr)nativeBuf, totalBytes, dstStride);
                src.Freeze();
                return src;
            }
            finally
            {
                NativeMemory.Free(nativeBuf);
            }
        }
    }

    public static BitmapSource CropFreeform(Bitmap fullScreen, IReadOnlyList<System.Drawing.Point> physPoints)
    {
        if (physPoints.Count < 3)
            return CropRectangle(fullScreen, 0, 0, fullScreen.Width, fullScreen.Height);

        int minX = Math.Clamp(physPoints.Min(p => p.X), 0, fullScreen.Width - 1);
        int minY = Math.Clamp(physPoints.Min(p => p.Y), 0, fullScreen.Height - 1);
        int maxX = Math.Clamp(physPoints.Max(p => p.X), minX + 1, fullScreen.Width);
        int maxY = Math.Clamp(physPoints.Max(p => p.Y), minY + 1, fullScreen.Height);

        int w = Math.Max(1, maxX - minX);
        int h = Math.Max(1, maxY - minY);

        using var result = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(result))
        {
            g.Clear(System.Drawing.Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            var localPts = physPoints.Select(p => new System.Drawing.Point(p.X - minX, p.Y - minY)).ToArray();
            using var path = new GraphicsPath();
            path.AddPolygon(localPts);
            g.SetClip(path);
            g.DrawImage(fullScreen, new Rectangle(0, 0, w, h), new Rectangle(minX, minY, w, h), GraphicsUnit.Pixel);
        }
        return ToBitmapSource(result);
    }

    public static void SavePng(BitmapSource source, string filePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(source));
        using var fs = File.Create(filePath);
        enc.Save(fs);
    }

    public static void CopyImageToClipboard(BitmapSource source)
    {
        try
        {
            Clipboard.SetImage(source);
        }
        catch { }
    }
}
