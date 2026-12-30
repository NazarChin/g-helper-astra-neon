using System.ComponentModel;
using System.Runtime.InteropServices;

namespace GHelper.USB;

internal sealed unsafe class GdiCapture : IDisposable
{
    private const int Width = 64, Height = 36;
    private readonly Rectangle area;
    private nint screenDC, memoryDC, bitmap, previous;
    private readonly byte* pixels;

    // Remaining BITMAPINFOHEADER fields are zero (uncompressed BI_RGB).
    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
    }

    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(nint dc, int mode);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateDIBSection(nint dc, in BitmapInfoHeader info, uint usage, out byte* bits, nint section, uint offset);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool StretchBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, int sw, int sh, uint rop);

    public GdiCapture(Screen screen)
    {
        area = AmbientSampler.ContentArea(screen);
        BitmapInfoHeader info = new()
        {
            Size = (uint)sizeof(BitmapInfoHeader), Width = Width, Height = -Height, Planes = 1, BitCount = 32
        };
        try
        {
            screenDC = GetDC(0);
            if (screenDC == 0 || (memoryDC = CreateCompatibleDC(screenDC)) == 0)
                throw new InvalidOperationException("Unable to create desktop DC");
            bitmap = CreateDIBSection(screenDC, info, 0, out pixels, 0, 0);
            if (bitmap == 0) throw new Win32Exception();
            previous = SelectObject(memoryDC, bitmap);
            if (previous == 0 || SetStretchBltMode(memoryDC, 3) == 0) // COLORONCOLOR
                throw new InvalidOperationException("Unable to select desktop DIB");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Capture(AmbientSampler sampler, Color[] colors)
    {
        if (!StretchBlt(memoryDC, 0, 0, Width, Height, screenDC, area.X, area.Y, area.Width, area.Height, 0x00CC0020))
            throw new Win32Exception();
        GdiFlush();
        // Average 4x3 sparse samples before weighting, like the DXGI grid. In-place
        // reduction keeps small bright text from dominating an otherwise dark UI.
        byte* dst = pixels;
        for (int y = 0; y < Height; y += 3)
        {
            for (int x = 0; x < Width; x += 4)
            {
                int b = 0, g = 0, r = 0;
                for (int dy = 0; dy < 3; dy++)
                {
                    byte* p = pixels + ((y + dy) * Width + x) * 4;
                    for (int dx = 0; dx < 4; dx++, p += 4)
                    {
                        b += p[0];
                        g += p[1];
                        r += p[2];
                    }
                }
                dst[0] = (byte)((b + 6) / 12);
                dst[1] = (byte)((g + 6) / 12);
                dst[2] = (byte)((r + 6) / 12);
                dst += 4;
            }
        }
        sampler.Sample(pixels, Width / 4, Height / 3, Width, true, colors);
    }

    public void Dispose()
    {
        if (previous != 0) SelectObject(memoryDC, previous);
        if (bitmap != 0) DeleteObject(bitmap);
        if (memoryDC != 0) DeleteDC(memoryDC);
        if (screenDC != 0) ReleaseDC(0, screenDC);
        previous = bitmap = memoryDC = screenDC = 0;
    }
}
