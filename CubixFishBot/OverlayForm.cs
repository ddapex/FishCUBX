using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace CubixFishBot;

/// <summary>
/// Полупрозрачный оверлей поверх игры (слева сверху): статус, последние
/// события и сетка инвентаря.  Окно не забирает фокус и пропускает клики
/// сквозь себя, чтобы не мешать игре и боту.
/// </summary>
public sealed class OverlayForm : Form
{
    const int WS_EX_LAYERED = 0x00080000;
    const int WS_EX_TRANSPARENT = 0x00000020;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_NOACTIVATE = 0x08000000;
    const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    const uint ULW_ALPHA = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }

    [StructLayout(LayoutKind.Sequential)]
    struct SIZE { public int CX, CY; public SIZE(int x, int y) { CX = x; CY = y; } }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("user32.dll")]
    static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst,
        ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, uint dwFlags);
    [DllImport("user32.dll")]
    static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);

    const int W = 560;
    const int H = 382;
    const int Pad = 14;
    const int Cell = 32;
    const int Gap = 3;
    const int HotbarGap = 5;

    readonly Queue<string> _log = new();
    readonly System.Windows.Forms.Timer _timer = new();
    readonly Font _fontTitle = new("Segoe UI Semibold", 15f);
    readonly Font _fontStatus = new("Segoe UI Semibold", 10.5f);
    readonly Font _fontSmall = new("Segoe UI", 8f);
    readonly Font _fontLog = new("Consolas", 8.5f);
    readonly Font _fontGridTitle = new("Segoe UI Semibold", 9.5f);
    readonly Font _fontFree = new("Segoe UI Semibold", 28f);

    string _status = "Ожидание";
    InventorySnapshot _inventory;
    bool _dirty = true;

    public OverlayForm()
    {
        SetStyle(ControlStyles.Opaque, true);
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(12, 12);
        ClientSize = new Size(W, H);
        BackColor = Color.Black;
        DoubleBuffered = true;

        _timer.Interval = 120;
        _timer.Tick += (_, _) =>
        {
            if (_dirty) { _dirty = false; Render(); }
        };
        _timer.Start();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (Environment.GetEnvironmentVariable("CUBIX_OVERLAY_CAPTURE") != "1")
        {
            try { SetWindowDisplayAffinity(Handle, WDA_EXCLUDEFROMCAPTURE); } catch { }
        }
        Render();
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }
    protected override void OnPaint(PaintEventArgs e) { }

    public void SetStatus(string s)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(new Action(() => SetStatus(s))); return; }
        if (s == null) s = "";
        if (_status == s) return;
        _status = s;
        _dirty = true;
    }

    public void AddLog(string s)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(new Action(() => AddLog(s))); return; }
        if (string.IsNullOrWhiteSpace(s)) return;
        string line = $"{DateTime.Now:HH:mm:ss} " + s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (line.Length > 90) line = line.Substring(0, 89) + "…";
        _log.Enqueue(line);
        while (_log.Count > 7) _log.Dequeue();
        _dirty = true;
    }

    public void SetInventory(InventorySnapshot snap)
    {
        if (IsDisposed)
        {
            snap?.Dispose();
            return;
        }
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(() => SetInventory(snap))); }
            catch { snap?.Dispose(); }
            return;
        }
        var old = _inventory;
        _inventory = snap;
        old?.Dispose();
        _dirty = true;
    }

    void Render()
    {
        if (!IsHandleCreated || IsDisposed) return;

        using var bmp = new Bitmap(W, H, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.Clear(Color.Transparent);

            using (var path = Rounded(new Rectangle(0, 0, W - 1, H - 1), 12))
            using (var fill = new SolidBrush(Color.FromArgb(168, 8, 10, 14)))
            using (var border = new Pen(Color.FromArgb(80, 255, 255, 255), 1f))
            {
                g.FillPath(fill, path);
                g.DrawPath(border, path);
            }

            // Заголовок и статус.
            DrawText(g, "CubixFish", _fontTitle, Color.White, Pad, 8, 300);
            DrawText(g, "F7 — скрыть", _fontSmall, Color.FromArgb(150, 170, 180), W - Pad - 100, 16, 100,
                StringAlignment.Far);

            var statusColor = StatusColor(_status);
            using (var dot = new SolidBrush(statusColor))
                g.FillEllipse(dot, Pad + 1, 43, 8, 8);
            DrawText(g, _status, _fontStatus, statusColor, Pad + 15, 34, W - Pad * 2 - 15);

            using (var line = new Pen(Color.FromArgb(55, 255, 255, 255), 1f))
                g.DrawLine(line, Pad, 63, W - Pad, 63);

            // Последние события.
            float y = 69;
            foreach (var line in _log)
            {
                DrawText(g, line, _fontLog, Color.FromArgb(238, 220, 230, 225), Pad - 1, y, W - Pad * 2 + 2);
                y += 15;
            }
            if (_log.Count == 0)
                DrawText(g, "лог пуст — нажми Старт (F8)", _fontLog,
                    Color.FromArgb(150, 165, 175), Pad - 1, y, W - Pad * 2 + 2);

            using (var line = new Pen(Color.FromArgb(55, 255, 255, 255), 1f))
                g.DrawLine(line, Pad, 179, W - Pad, 179);

            DrawText(g, "Инвентарь", _fontGridTitle, Color.White, Pad, 188, 150);
            DrawText(g, "E / F6 — обновить", _fontSmall, Color.FromArgb(140, 160, 170), W - Pad - 150, 191, 150,
                StringAlignment.Far);

            DrawInventory(g);

            using (var line = new Pen(Color.FromArgb(45, 255, 255, 255), 1f))
                g.DrawLine(line, Pad, H - 1, W - Pad, H - 1);
        }

        PushToScreen(bmp);
    }

    void DrawInventory(Graphics g)
    {
        int gridX = Pad;
        int gridY = 212;
        int gridW = InventorySnapshot.Cols * Cell + (InventorySnapshot.Cols - 1) * Gap;
        var snap = _inventory;

        for (int r = 0; r < InventorySnapshot.Rows; r++)
        {
            for (int c = 0; c < InventorySnapshot.Cols; c++)
            {
                int x = gridX + c * (Cell + Gap);
                int y = gridY + r * (Cell + Gap) + (r >= InventorySnapshot.MainRows ? HotbarGap : 0);
                var cellRect = new Rectangle(x, y, Cell, Cell);
                using var path = Rounded(cellRect, 4);
                int idx = r * InventorySnapshot.Cols + c;
                bool occ = snap != null && snap.Occupied[idx];
                using (var fill = new SolidBrush(occ
                    ? Color.FromArgb(75, 90, 115, 135)
                    : Color.FromArgb(38, 255, 255, 255)))
                using (var edge = new Pen(Color.FromArgb(occ ? 110 : 55, 255, 255, 255), 1f))
                {
                    g.FillPath(fill, path);
                    g.DrawPath(edge, path);
                }

                if (occ && snap.Icons[idx] != null)
                {
                    int icon = Cell - 4;
                    g.DrawImage(snap.Icons[idx], new Rectangle(x + 2, y + 2, icon, icon));
                }
            }
        }

        // Справа — крупно свободные слоты и время скана.
        int sx = gridX + gridW + 20;
        int sw = W - Pad - sx;
        using (var sep = new Pen(Color.FromArgb(45, 255, 255, 255), 1f))
            g.DrawLine(sep, sx - 9, gridY, sx - 9, gridY + 4 * Cell + 3 * Gap + HotbarGap);

        DrawText(g, "свободно", _fontSmall, Color.FromArgb(160, 180, 190), sx, gridY, sw);
        if (snap != null)
        {
            var freeColor = snap.FreeSlots > 0 ? Color.FromArgb(125, 230, 150) : Color.FromArgb(255, 110, 100);
            DrawText(g, snap.FreeSlots.ToString(), _fontFree, freeColor, sx - 4, gridY + 11, sw);
            DrawText(g, $"из {InventorySnapshot.TotalSlots} слотов", _fontSmall,
                Color.FromArgb(170, 185, 195), sx, gridY + 56, sw);
            DrawText(g, $"занято {snap.UsedSlots}", _fontSmall,
                Color.FromArgb(170, 185, 195), sx, gridY + 74, sw);
            DrawText(g, $"скан {snap.TakenAt:HH:mm:ss}", _fontSmall,
                Color.FromArgb(125, 145, 155), sx, gridY + 110, sw);
        }
        else
        {
            DrawText(g, "—", _fontFree, Color.FromArgb(120, 130, 140), sx - 4, gridY + 11, sw);
            DrawText(g, "нажми E в игре", _fontSmall, Color.FromArgb(170, 185, 195), sx, gridY + 56, sw);
            DrawText(g, "или F6", _fontSmall, Color.FromArgb(170, 185, 195), sx, gridY + 74, sw);
        }
    }

    static Color StatusColor(string s)
    {
        s ??= "";
        if (s.Contains("не в фокусе") || s.Contains("найдена") || s.Contains("ошиб", StringComparison.OrdinalIgnoreCase))
            return Color.FromArgb(255, 190, 90);
        if (s.Contains("Остановлен") || s.Contains("Ожидание"))
            return Color.FromArgb(170, 180, 190);
        if (s.Contains("Инвентарь"))
            return Color.FromArgb(130, 200, 255);
        return Color.FromArgb(125, 230, 150);
    }

    static void DrawText(Graphics g, string text, Font font, Color color, float x, float y, float w,
        StringAlignment align = StringAlignment.Near)
    {
        using var fmt = new StringFormat
        {
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap,
            Alignment = align,
            LineAlignment = StringAlignment.Near
        };
        var rect = new RectangleF(x, y, w, font.GetHeight(g) + 3);
        using (var shadow = new SolidBrush(Color.FromArgb(170, 0, 0, 0)))
            g.DrawString(text, font, shadow, new RectangleF(x + 1, y + 1, w, rect.Height), fmt);
        using (var brush = new SolidBrush(color))
            g.DrawString(text, font, brush, rect, fmt);
    }

    static GraphicsPath Rounded(Rectangle r, int radius)
    {
        int d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    void PushToScreen(Bitmap bmp)
    {
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr hBmp = IntPtr.Zero;
        IntPtr old = IntPtr.Zero;
        try
        {
            hBmp = bmp.GetHbitmap(Color.FromArgb(0));
            old = SelectObject(memDc, hBmp);
            var dst = new POINT(Left, Top);
            var size = new SIZE(W, H);
            var src = new POINT(0, 0);
            var blend = new BLENDFUNCTION
            {
                BlendOp = 0,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = 1
            };
            UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(memDc, old);
            if (hBmp != IntPtr.Zero) DeleteObject(hBmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Stop();
            _timer.Dispose();
            _inventory?.Dispose();
            _inventory = null;
            _fontTitle.Dispose();
            _fontStatus.Dispose();
            _fontSmall.Dispose();
            _fontLog.Dispose();
            _fontGridTitle.Dispose();
            _fontFree.Dispose();
        }
        base.Dispose(disposing);
    }
}
