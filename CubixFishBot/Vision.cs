using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;

namespace CubixFishBot;

public struct Rgb
{
    public byte R;
    public byte G;
    public byte B;
    public Rgb(byte r, byte g, byte b) { R = r; G = g; B = b; }
    public int MaxDiff(Rgb o)
    {
        int dr = Math.Abs(R - o.R);
        int dg = Math.Abs(G - o.G);
        int db = Math.Abs(B - o.B);
        return Math.Max(dr, Math.Max(dg, db));
    }
    public override string ToString() => $"{R},{G},{B}";
}

public sealed unsafe class Frame : IDisposable
{
    readonly ScreenGrabber _grab;
    readonly Bitmap _bmp;
    readonly BitmapData _data;
    public readonly byte* Ptr;
    public readonly int Stride;
    public readonly int Width;
    public readonly int Height;
    public readonly double Scale;
    public readonly double CenterX;
    public readonly double CenterY;

    public Frame(ScreenGrabber grab)
    {
        _grab = grab;
        _bmp = grab.Current;
        _data = grab.Lock();
        Ptr = (byte*)_data.Scan0;
        Stride = _data.Stride;
        Width = grab.Width;
        Height = grab.Height;
        Scale = grab.Scale;
        CenterX = grab.CenterX;
        CenterY = grab.CenterY;
    }

    public Frame(Bitmap bmp)
    {
        _bmp = bmp;
        _data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        Ptr = (byte*)_data.Scan0;
        Stride = _data.Stride;
        Width = bmp.Width;
        Height = bmp.Height;
        Scale = 1.0;
        CenterX = bmp.Width / 2.0;
        CenterY = bmp.Height / 2.0;
    }

    public Rgb Raw(int x, int y)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height) return default;
        byte* p = Ptr + (long)y * Stride + x * 4;
        return new Rgb(p[2], p[1], p[0]);
    }

    public Rgb Design(double dx, double dy)
    {
        int x = (int)Math.Floor(CenterX + (dx - 960.0) * Scale);
        int y = (int)Math.Floor(CenterY + (dy - 540.0) * Scale);
        return Raw(x, y);
    }

    public void Dispose()
    {
        if (_grab != null) _grab.Unlock(_data);
        else _bmp.UnlockBits(_data);
    }
}

public sealed class ItemTemplate
{
    public string Name;
    public bool IsFish;
    public Tex Tex;
    public Sample[] Samples;
}

public sealed class ItemMatch
{
    public bool Found;
    public bool Current;
    public bool IsFish;
    public string Name = "";
    public double X;
    public double Score;
}

public sealed class BotAssets
{
    public Tex HookRu, HookEn, Scale, Target, Indicator, TimePanel, Progress;
    public Tex ArrowLeft, ArrowRight;
    public Sample[] HookRuSamples, HookEnSamples, ScaleSamples, ProgressSamples, PanelSamples, ArrowLeftSamples, ArrowRightSamples;
    public List<ItemTemplate> Items = new();

    public static BotAssets Load(string dir)
    {
        var a = new BotAssets();
        a.HookRu = Tex.Load(Path.Combine(dir, "textures", "hook_ru.png"));
        a.HookEn = Tex.Load(Path.Combine(dir, "textures", "hook_en.png"));
        a.Scale = Tex.Load(Path.Combine(dir, "textures", "balance_scale.png"));
        a.Target = Tex.Load(Path.Combine(dir, "textures", "balance_target_zone.png"));
        a.Indicator = Tex.Load(Path.Combine(dir, "textures", "balance_indicator.png"));
        a.TimePanel = Tex.Load(Path.Combine(dir, "textures", "balance_time_panel.png"));
        a.ArrowLeft = Tex.Load(Path.Combine(dir, "textures", "balance_direction_left.png"));
        a.ArrowRight = Tex.Load(Path.Combine(dir, "textures", "balance_direction_right.png"));
        a.Progress = Tex.Load(Path.Combine(dir, "textures", "progress.png"));

        a.HookRuSamples = a.HookRu.MakeSamples(10);
        a.HookEnSamples = a.HookEn.MakeSamples(8);
        a.ScaleSamples = a.Scale.MakeSamples(10);
        a.ProgressSamples = a.Progress.MakeSamples(12);
        a.ArrowLeftSamples = a.ArrowLeft.MakeSamples(5);
        a.ArrowRightSamples = a.ArrowRight.MakeSamples(5);

        void Add(string name, bool fish, string file)
        {
            var t = Tex.Load(Path.Combine(dir, "items", file));
            a.Items.Add(new ItemTemplate
            {
                Name = name,
                IsFish = fish,
                Tex = t,
                Samples = t.MakeSamples(1, 255)
            });
        }

        Add("cod", true, "fish_cod_raw.png");
        Add("salmon", true, "fish_salmon_raw.png");
        Add("clownfish", true, "fish_clownfish_raw.png");
        Add("pufferfish", true, "fish_pufferfish_raw.png");
        Add("string", false, "string.png");
        Add("gunpowder", false, "gunpowder.png");
        Add("bone", false, "bone.png");
        Add("bowl", false, "bowl.png");
        return a;
    }
}

public static class Vision
{
    public const double HookRuX = 656, HookRuY = 670, HookRuW = 608, HookRuH = 160;
    public const double HookEnX = 784, HookEnY = 670, HookEnW = 352, HookEnH = 160;
    public const double ScaleX = 888, ScaleY = 268, ScaleW = 144, ScaleH = 544;
    public const double TimePanelX = 1510, TimePanelY = 50, TimePanelW = 360, TimePanelH = 128;
    public const double ArrowLeftX = 575, ArrowLeftY = 440, ArrowW = 128, ArrowH = 112;
    public const double ArrowRightX = 1217;
    public const double ItemY = 885, ItemSize = 112, ItemSpacing = 130;
    public const double TargetCenterY = 494;

    static readonly Rgb[] IndicatorColors =
    {
        new Rgb(230, 176, 55),
        new Rgb(255, 236, 104),
        new Rgb(197, 134, 51)
    };
    static readonly Rgb TargetBorder = new Rgb(207, 255, 61);

    public static double ScoreTex(Frame f, Tex tex, double dx, double dy, double dw, double dh, Sample[] samples, int tol)
    {
        if (samples.Length == 0) return 0;
        double sx = dw / tex.Width;
        double sy = dh / tex.Height;
        int ok = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            var s = samples[i];
            var c = f.Design(dx + (s.X + 0.5) * sx, dy + (s.Y + 0.5) * sy);
            if (Math.Abs(c.R - s.R) <= tol && Math.Abs(c.G - s.G) <= tol && Math.Abs(c.B - s.B) <= tol)
                ok++;
        }
        return (double)ok / samples.Length;
    }

    public static double BasicScore(Frame f, BotAssets a, out bool russian)
    {
        double ru = ScoreTex(f, a.HookRu, HookRuX, HookRuY, HookRuW, HookRuH, a.HookRuSamples, 26);
        double en = ScoreTex(f, a.HookEn, HookEnX, HookEnY, HookEnW, HookEnH, a.HookEnSamples, 26);
        russian = ru >= en;
        return Math.Max(ru, en);
    }

    public static double BalanceScore(Frame f, BotAssets a)
    {
        double s = ScoreTex(f, a.Scale, ScaleX, ScaleY, ScaleW, ScaleH, a.ScaleSamples, 28);
        return s;
    }

    public static double ProgressScore(Frame f, BotAssets a)
    {
        return ScoreTex(f, a.Progress, 96, 846, 1728, 208, a.ProgressSamples, 28);
    }

    public static bool ArrowVisible(Frame f, BotAssets a, out double score)
    {
        double l = ScoreTex(f, a.ArrowLeft, ArrowLeftX, ArrowLeftY, ArrowW, ArrowH, a.ArrowLeftSamples, 30);
        double r = ScoreTex(f, a.ArrowRight, ArrowRightX, ArrowLeftY, ArrowW, ArrowH, a.ArrowRightSamples, 30);
        score = Math.Max(l, r);
        return score > 0.42;
    }

    public static void ArrowScores(Frame f, BotAssets a, out double left, out double right)
    {
        left = ScoreTex(f, a.ArrowLeft, ArrowLeftX, ArrowLeftY, ArrowW, ArrowH, a.ArrowLeftSamples, 30);
        right = ScoreTex(f, a.ArrowRight, ArrowRightX, ArrowLeftY, ArrowW, ArrowH, a.ArrowRightSamples, 30);
    }

    public static bool IsIndicatorColor(Rgb c, int tol = 28)
    {
        for (int i = 0; i < IndicatorColors.Length; i++)
            if (c.MaxDiff(IndicatorColors[i]) <= tol) return true;
        return false;
    }

    // Returns (centerY, top, bottom) in design coordinates.
    public static bool FindIndicator(Frame f, out double centerY, out int top, out int bottom)
    {
        centerY = 0; top = 0; bottom = 0;
        int H = 760, L = 300;
        int[] counts = new int[H - L + 1];
        int maxCount = 0;
        for (int y = L; y <= H; y++)
        {
            int cnt = 0;
            for (int x = 929; x <= 991; x++)
            {
                if (IsIndicatorColor(f.Design(x + 0.5, y + 0.5))) cnt++;
            }
            counts[y - L] = cnt;
            if (cnt > maxCount) maxCount = cnt;
        }
        if (maxCount < 8) return false;

        // largest contiguous group of rows with at least a few matching pixels
        int bestStart = -1, bestLen = 0;
        int start = -1;
        for (int i = 0; i < counts.Length; i++)
        {
            bool on = counts[i] >= 3;
            if (on && start < 0) start = i;
            if (!on && start >= 0)
            {
                int len = i - start;
                if (len > bestLen) { bestLen = len; bestStart = start; }
                start = -1;
            }
        }
        if (start >= 0)
        {
            int len = counts.Length - start;
            if (len > bestLen) { bestLen = len; bestStart = start; }
        }
        if (bestStart < 0 || bestLen < 6) return false;

        int thr = Math.Max(6, (int)(maxCount * 0.35));
        int min = int.MaxValue, max = int.MinValue;
        for (int i = bestStart; i < bestStart + bestLen; i++)
        {
            if (counts[i] >= thr)
            {
                if (i < min) min = i;
                if (i > max) max = i;
            }
        }
        if (min == int.MaxValue) return false;
        top = L + min;
        bottom = L + max;
        centerY = (top + bottom) / 2.0;
        return true;
    }

    public static bool FindTargetHeight(Frame f, out int targetTop, out int targetBottom)
    {
        targetTop = 0; targetBottom = 0;
        var rows = new List<int>();
        for (int y = 400; y <= 590; y++)
        {
            int cnt = 0;
            for (int x = 913; x <= 1007; x++)
            {
                if (f.Design(x + 0.5, y + 0.5).MaxDiff(TargetBorder) <= 26) cnt++;
            }
            if (cnt >= 22) rows.Add(y);
        }
        if (rows.Count < 2) return false;
        var groups = new List<(int a, int b)>();
        int gs = rows[0], last = rows[0];
        for (int i = 1; i < rows.Count; i++)
        {
            if (rows[i] - last <= 2) { last = rows[i]; continue; }
            groups.Add((gs, last));
            gs = last = rows[i];
        }
        groups.Add((gs, last));
        if (groups.Count == 0) return false;
        var g0 = groups[0];
        var g1 = groups[groups.Count - 1];
        if (groups.Count >= 2) { targetTop = g0.a; targetBottom = g1.b; }
        else if (g0.b - g0.a >= 4) { targetTop = g0.a; targetBottom = g0.b; }
        else return false;
        return targetBottom > targetTop + 20;
    }

    // The game considers an item "current" when its 130-px cell contains the
    // horizontal center of the screen: x <= 960 < x + 130  =>  x in (830..960].
    // At 1920 width the row is drawn at x = 125 - xProgress + 130*index, so
    // exactly one icon's left edge falls in that range at any moment.
    public static ItemMatch FindCenterItem(Frame f, BotAssets a)
    {
        ItemTemplate best = null;
        double bestScore = 0;
        int bestX = 0;
        for (int x = 960; x >= 831; x--)
        {
            for (int i = 0; i < a.Items.Count; i++)
            {
                double sc = ScoreItem(f, a.Items[i], x);
                if (sc > bestScore) { bestScore = sc; best = a.Items[i]; bestX = x; }
            }
        }
        if (bestScore >= 0.80)
        {
            return new ItemMatch
            {
                Found = true,
                Current = true,
                IsFish = best.IsFish,
                Name = best.Name,
                X = bestX,
                Score = bestScore
            };
        }
        return new ItemMatch { Found = false };
    }

    // The bobber uses sprite (8,16)-(16,24) of vanilla particles.png:
    // a small red/white float (bright red D32A2A).  Water is blue, so a
    // compact bright-red blob in the world view is the poplavok.
    public static bool FindBobber(Frame f, out double cx, out double cy, out int count)
    {
        cx = cy = 0; count = 0;
        const int X0 = 260, X1 = 1660, Y0 = 150, Y1 = 1000, CELL = 16;
        int gw = (X1 - X0) / CELL + 2;
        int gh = (Y1 - Y0) / CELL + 2;
        var grid = new int[gw * gh];
        for (int y = Y0; y <= Y1; y += 2)
        {
            for (int x = X0; x <= X1; x += 2)
            {
                if (x > 1480 && y > 780) continue; // player's hand / rod
                var c = f.Design(x, y);
                if (c.R < 120 || c.G > 100 || c.B > 100) continue;
                if (c.R - c.G < 60 || c.R - c.B < 50) continue;
                int gx = (x - X0) / CELL, gy = (y - Y0) / CELL;
                grid[gy * gw + gx]++;
            }
        }
        int best = 0, bi = 0;
        for (int i = 0; i < grid.Length; i++) if (grid[i] > best) { best = grid[i]; bi = i; }
        if (best < 8) return false;
        int bcx = X0 + (bi % gw) * CELL + CELL / 2;
        int bcy = Y0 + (bi / gw) * CELL + CELL / 2;

        long sx = 0, sy = 0;
        int n = 0;
        for (int y = Math.Max(Y0, bcy - 44); y <= Math.Min(Y1, bcy + 44); y++)
        {
            for (int x = Math.Max(X0, bcx - 44); x <= Math.Min(X1, bcx + 44); x++)
            {
                if (x > 1480 && y > 780) continue;
                var c = f.Design(x, y);
                if (c.R < 120 || c.G > 100 || c.B > 100) continue;
                if (c.R - c.G < 60 || c.R - c.B < 50) continue;
                sx += x; sy += y; n++;
            }
        }
        if (n < 16 || n > 900) return false;
        cx = (double)sx / n;
        cy = (double)sy / n;
        count = n;
        return true;
    }

    public static double ScoreItem(Frame f, ItemTemplate it, int x)
    {
        var samples = it.Samples;
        if (samples.Length == 0) return 0;
        // Item is drawn at x,885 with 7x scale (design units per texel).
        int ok = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            var s = samples[i];
            var c = f.Design(x + (s.X + 0.5) * 7.0, ItemY + (s.Y + 0.5) * 7.0);
            if (Math.Abs(c.R - s.R) <= 42 && Math.Abs(c.G - s.G) <= 42 && Math.Abs(c.B - s.B) <= 42)
                ok++;
        }
        return (double)ok / samples.Length;
    }
}
