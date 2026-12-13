using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace CubixFishBot;

public struct Sample
{
    public int X;
    public int Y;
    public byte R;
    public byte G;
    public byte B;
}

public sealed class Tex
{
    public int Width { get; private set; }
    public int Height { get; private set; }
    public byte[] R { get; private set; }
    public byte[] G { get; private set; }
    public byte[] B { get; private set; }
    public byte[] A { get; private set; }

    public static Tex Load(string path)
    {
        using var src = new Bitmap(path);
        // Do NOT draw through GDI+: DrawImageUnscaled damages palette alpha
        // (pufferfish texture is the worst case: only 13 of 153 opaque texels survive).
        using var bmp = src.Clone(new Rectangle(0, 0, src.Width, src.Height), PixelFormat.Format32bppArgb);

        var t = new Tex { Width = bmp.Width, Height = bmp.Height };
        int n = t.Width * t.Height;
        t.R = new byte[n];
        t.G = new byte[n];
        t.B = new byte[n];
        t.A = new byte[n];

        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte[] row = new byte[Math.Abs(data.Stride)];
            for (int y = 0; y < bmp.Height; y++)
            {
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                for (int x = 0; x < bmp.Width; x++)
                {
                    int si = x * 4;
                    int di = y * bmp.Width + x;
                    t.B[di] = row[si];
                    t.G[di] = row[si + 1];
                    t.R[di] = row[si + 2];
                    t.A[di] = row[si + 3];
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return t;
    }

    public Sample[] MakeSamples(int step, byte minAlpha = 250)
    {
        if (step < 1) step = 1;
        var list = new System.Collections.Generic.List<Sample>(Width * Height / (step * step) + 1);
        for (int y = 0; y < Height; y += step)
        {
            for (int x = 0; x < Width; x += step)
            {
                int i = y * Width + x;
                if (A[i] < minAlpha) continue;
                list.Add(new Sample { X = x, Y = y, R = R[i], G = G[i], B = B[i] });
            }
        }
        return list.ToArray();
    }
}
