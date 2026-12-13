using System;
using System.Drawing;
using System.Drawing.Imaging;

namespace CubixFishBot;

/// <summary>
/// Снимок инвентаря: 27 слотов основного + 9 хотбара (как в ванильном GUI).
/// Иконки — вырезанные из экрана картинки слотов, чтобы не зависеть от
/// названий предметов и ресурспаков.
/// </summary>
public sealed class InventorySnapshot : IDisposable
{
    public const int Cols = 9;
    public const int Rows = 4;
    public const int TotalSlots = Cols * Rows;
    public const int MainRows = 3;

    public readonly Bitmap[] Icons = new Bitmap[TotalSlots];
    public readonly bool[] Occupied = new bool[TotalSlots];
    public int Scale;
    public DateTime TakenAt;

    public int UsedSlots
    {
        get
        {
            int n = 0;
            for (int i = 0; i < Occupied.Length; i++) if (Occupied[i]) n++;
            return n;
        }
    }

    public int FreeSlots => TotalSlots - UsedSlots;

    public void Dispose()
    {
        for (int i = 0; i < Icons.Length; i++)
        {
            Icons[i]?.Dispose();
            Icons[i] = null;
        }
    }
}

/// <summary>
/// Ищет на экране ванильный контейнер (инвентарь/сундук) по сетке слотов
/// и вырезает иконки.  Геометрия инвентаря в 1.7.10 фиксированная:
/// панель 176x166, слоты 18x18, основные ряды с texture-y=84, хотбар с 142.
/// GUI scale может быть 1..6, панель всегда по центру.
/// </summary>
public static unsafe class InventoryReader
{
    // Ванильные цвета панели и рамки слота.
    static readonly Rgb Panel = new Rgb(198, 198, 198);
    static readonly Rgb SlotBorder = new Rgb(55, 55, 55);

    /// <summary>
    /// Пытается найти панель контейнера.  left/top — экранные координаты
    /// левого верхнего угла панели в физических пикселях.
    /// </summary>
    public static bool TryLocate(Frame f, out int scale, out int left, out int top)
    {
        scale = 0;
        left = top = 0;
        if (f == null) return false;

        int maxScale = Math.Min(6, Math.Min(f.Width / 176, f.Height / 166));
        for (int s = 1; s <= maxScale; s++)
        {
            int cx = (f.Width - 176 * s) / 2;
            int cy = (f.Height - 166 * s) / 2;

            // В оконном режиме при нечётной разнице размеров Minecraft
            // считает guiLeft в масштабированных координатах, поэтому
            // физическое смещение может отличаться на несколько пикселей.
            int[] offsets = { 0, -1, 1, -s, s };
            for (int oy = 0; oy < offsets.Length; oy++)
            {
                for (int ox = 0; ox < offsets.Length; ox++)
                {
                    int l = cx + offsets[ox];
                    int t = cy + offsets[oy];
                    if (l < 0 || t < 0 || l + 176 * s > f.Width || t + 166 * s > f.Height)
                        continue;
                    if (Matches(f, l, t, s))
                    {
                        scale = s;
                        left = l;
                        top = t;
                        return true;
                    }
                }
            }
        }
        return false;
    }

    static bool Matches(Frame f, int left, int top, int s)
    {
        // Углы панели — ровный светло-серый фон (без слотов и игрока).
        int bgOk = 0;
        if (Near(f, left, top, 4, 4, s, Panel, 8)) bgOk++;
        if (Near(f, left, top, 170, 4, s, Panel, 8)) bgOk++;
        if (Near(f, left, top, 4, 80, s, Panel, 8)) bgOk++;
        if (Near(f, left, top, 170, 80, s, Panel, 8)) bgOk++;
        if (bgOk < 3) return false;

        // Верхняя тёмная рамка каждого слота не перекрывается предметом.
        int slotsOk = 0;
        for (int r = 0; r < InventorySnapshot.Rows; r++)
        {
            int ty = r == InventorySnapshot.MainRows ? 141 : 83 + r * 18;
            for (int c = 0; c < InventorySnapshot.Cols; c++)
            {
                int tx = 7 + c * 18;
                if (Near(f, left, top, tx, ty, s, SlotBorder, 12)) slotsOk++;
            }
        }
        return slotsOk >= 31;
    }

    static bool Near(Frame f, int left, int top, int tx, int ty, int s, Rgb want, int tol)
    {
        var c = f.Raw(left + tx * s + s / 2, top + ty * s + s / 2);
        return Math.Abs(c.R - want.R) <= tol
            && Math.Abs(c.G - want.G) <= tol
            && Math.Abs(c.B - want.B) <= tol;
    }

    /// <summary>
    /// Вырезает 36 слотов.  Пустой слот — ровный серый прямоугольник;
    /// предмет добавляет заметный разброс цветов.  Порог не зависит от
    /// подсветки под курсором (подсветка тоже ровная).
    /// </summary>
    public static InventorySnapshot Scan(Frame f, int scale, int left, int top)
    {
        var snap = new InventorySnapshot
        {
            Scale = scale,
            TakenAt = DateTime.Now
        };

        for (int r = 0; r < InventorySnapshot.Rows; r++)
        {
            int ty = r == InventorySnapshot.MainRows ? 142 : 84 + r * 18;
            for (int c = 0; c < InventorySnapshot.Cols; c++)
            {
                int tx = 8 + c * 18;
                int idx = r * InventorySnapshot.Cols + c;
                int px = left + tx * scale;
                int py = top + ty * scale;
                int size = 16 * scale;

                if (px < 0 || py < 0 || px + size > f.Width || py + size > f.Height)
                    continue;

                int min = 255, max = 0;
                for (int y = 0; y < size; y++)
                {
                    byte* row = f.Ptr + (long)(py + y) * f.Stride + px * 4;
                    for (int x = 0; x < size; x++)
                    {
                        int b = row[x * 4 + 0];
                        int g = row[x * 4 + 1];
                        int rr = row[x * 4 + 2];
                        if (rr < min) min = rr;
                        if (rr > max) max = rr;
                        if (g < min) min = g;
                        if (g > max) max = g;
                        if (b < min) min = b;
                        if (b > max) max = b;
                    }
                }

                bool occupied = (max - min) > 12;
                snap.Occupied[idx] = occupied;
                if (occupied)
                    snap.Icons[idx] = Crop(f, px, py, size);
            }
        }
        return snap;
    }

    static Bitmap Crop(Frame f, int px, int py, int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        var bd = bmp.LockBits(new Rectangle(0, 0, size, size),
            ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte* dst = (byte*)bd.Scan0;
            for (int y = 0; y < size; y++)
            {
                byte* src = f.Ptr + (long)(py + y) * f.Stride + px * 4;
                for (int x = 0; x < size; x++)
                {
                    dst[x * 4 + 0] = src[x * 4 + 0];
                    dst[x * 4 + 1] = src[x * 4 + 1];
                    dst[x * 4 + 2] = src[x * 4 + 2];
                    dst[x * 4 + 3] = 255;
                }
                dst += bd.Stride;
            }
        }
        finally
        {
            bmp.UnlockBits(bd);
        }
        return bmp;
    }
}
