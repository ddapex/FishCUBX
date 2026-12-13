using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace CubixFishBot;

public sealed class ScreenGrabber : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hWnd, ref POINT p);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int w, int h,
        IntPtr hdcSrc, int xSrc, int ySrc, int rop);

    const int SRCCOPY = 0x00CC0020;

    public IntPtr Hwnd { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int OriginX { get; private set; }
    public int OriginY { get; private set; }
    public double Scale { get; private set; } = 1.0;
    public double CenterX => Width / 2.0;
    public double CenterY => Height / 2.0;

    Bitmap _bmp;
    Graphics _gfx;
    IntPtr _screenDc;

    public ScreenGrabber(IntPtr hwnd)
    {
        Hwnd = hwnd;
        SetProcessDPIAware();
        RefreshGeometry();
        _bmp = new Bitmap(Width, Height, PixelFormat.Format32bppRgb);
        _gfx = Graphics.FromImage(_bmp);
        _screenDc = GetDC(IntPtr.Zero);
    }

    public void RefreshGeometry()
    {
        RECT r;
        if (!GetClientRect(Hwnd, out r)) throw new InvalidOperationException("GetClientRect failed");
        POINT p = new POINT();
        ClientToScreen(Hwnd, ref p);
        Width = Math.Max(1, r.Right - r.Left);
        Height = Math.Max(1, r.Bottom - r.Top);
        OriginX = p.X;
        OriginY = p.Y;

        double aspect = (double)Width / Height;
        const double targetAspect = 1920.0 / 1080.0;
        double scaleValue = aspect < targetAspect
            ? Height / (1.0 + (targetAspect - aspect))
            : Height;
        Scale = scaleValue / 1080.0;

        if (_bmp != null && (_bmp.Width != Width || _bmp.Height != Height))
        {
            _gfx?.Dispose();
            _bmp.Dispose();
            _bmp = new Bitmap(Width, Height, PixelFormat.Format32bppRgb);
            _gfx = Graphics.FromImage(_bmp);
        }
    }

    public Bitmap Capture()
    {
        IntPtr dc = _gfx.GetHdc();
        try
        {
            BitBlt(dc, 0, 0, Width, Height, _screenDc, OriginX, OriginY, SRCCOPY);
        }
        finally
        {
            _gfx.ReleaseHdc(dc);
        }
        return _bmp;
    }

    public Bitmap CloneCurrent() => (Bitmap)_bmp.Clone();
    public Bitmap Current => _bmp;

    public BitmapData Lock() =>
        _bmp.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);

    public void Unlock(BitmapData d) => _bmp.UnlockBits(d);

    public bool IsForeground => GetForegroundWindow() == Hwnd;

    /// <summary>
    /// Ставит курсор в центр клиентской области.  Вызывать только когда игра
    /// НЕ в фокусе: в захваченной мыши SetCursorPos резко крутит камеру.
    /// </summary>
    public static void MoveCursorToCenter(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero || IsIconic(hwnd)) return;
            if (!GetClientRect(hwnd, out RECT r)) return;
            int w = r.Right - r.Left;
            int h = r.Bottom - r.Top;
            if (w < 100 || h < 100) return;
            POINT p = new POINT();
            if (!ClientToScreen(hwnd, ref p)) return;
            SetCursorPos(p.X + w / 2, p.Y + h / 2);
        }
        catch { }
    }

    public int ToScreenX(double designX) => (int)Math.Round(CenterX + (designX - 960.0) * Scale);
    public int ToScreenY(double designY) => (int)Math.Round(CenterY + (designY - 540.0) * Scale);

    public void Dispose()
    {
        _gfx?.Dispose();
        _bmp?.Dispose();
        if (_screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, _screenDc);
    }
}
