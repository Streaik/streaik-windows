using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace Streaik.Windows;

// AI Happey's native chart test technique: XAML bitmap rendering omits the chart's composition surface.
internal static class ChartScreenCapture
{
    internal static int CountPlotPixels(Window window, FrameworkElement chart)
    {
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
        if (GetForegroundWindow() != handle) throw new InvalidOperationException("The chart smoke test must be the foreground window.");
        var root = (FrameworkElement)window.Content;
        var bounds = chart.TransformToVisual(root).TransformBounds(new(0, 0, chart.ActualWidth, chart.ActualHeight));
        var scale = root.XamlRoot.RasterizationScale;
        var origin = new Point { X = (int)(bounds.X * scale), Y = (int)(bounds.Y * scale) };
        if (!ClientToScreen(handle, ref origin)) throw new InvalidOperationException("Cannot locate the chart area.");
        var width = (int)(bounds.Width * scale);
        var height = (int)(bounds.Height * scale);
        var info = new BitmapInfo { Size = (uint)Marshal.SizeOf<BitmapInfo>(), Width = width, Height = -height, Planes = 1, BitCount = 32 };
        var screen = GetDC(IntPtr.Zero);
        IntPtr target = IntPtr.Zero, bitmap = IntPtr.Zero, previous = IntPtr.Zero;
        try
        {
            target = CreateCompatibleDC(screen);
            bitmap = CreateDIBSection(screen, ref info, 0, out var pixels, IntPtr.Zero, 0);
            if (screen == IntPtr.Zero || target == IntPtr.Zero || bitmap == IntPtr.Zero)
                throw new InvalidOperationException("Cannot capture the native chart area.");
            previous = SelectObject(target, bitmap);
            if (!BitBlt(target, 0, 0, width, height, screen, origin.X, origin.Y, 0x00CC0020))
                throw new InvalidOperationException("Cannot read native chart pixels.");
            var bytes = new byte[checked(width * height * 4)];
            Marshal.Copy(pixels, bytes, 0, bytes.Length);
            var plotted = 0;
            for (var i = 0; i < bytes.Length; i += 4)
                if (Math.Max(bytes[i], Math.Max(bytes[i + 1], bytes[i + 2])) - Math.Min(bytes[i], Math.Min(bytes[i + 1], bytes[i + 2])) > 40) plotted++;
            return plotted;
        }
        finally
        {
            if (previous != IntPtr.Zero) SelectObject(target, previous);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (target != IntPtr.Zero) DeleteDC(target);
            if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screen);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfo
    {
        public uint Size; public int Width, Height; public ushort Planes, BitCount;
        public uint Compression, SizeImage; public int XPelsPerMeter, YPelsPerMeter; public uint ClrUsed, ClrImportant;
    }
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ClientToScreen(IntPtr window, ref Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr value);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool BitBlt(IntPtr target, int x, int y, int width, int height, IntPtr source, int sourceX, int sourceY, uint operation);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(IntPtr value);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteDC(IntPtr dc);
}
