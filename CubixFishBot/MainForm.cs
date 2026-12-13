using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace CubixFishBot;

public sealed class MainForm : Form
{
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    const int WM_HOTKEY = 0x0312;
    const int ID_START = 1, ID_STOP = 2, ID_SNAP = 3, ID_SCAN = 4, ID_OVERLAY = 5;
    const uint VK_F6 = 0x75, VK_F7 = 0x76, VK_F8 = 0x77, VK_F9 = 0x78, VK_F10 = 0x79;

    readonly BotEngine _engine = new();
    readonly OverlayForm _overlay = new();
    readonly Label _status = new();
    readonly Label _game = new();
    readonly TextBox _log = new();
    readonly Button _start = new();
    readonly Button _stop = new();
    readonly Button _snap = new();
    readonly Button _scan = new();
    readonly CheckBox _minimize = new();
    readonly CheckBox _overlayCheck = new();
    readonly CheckBox _autoFish = new();
    readonly System.Windows.Forms.Timer _uiTimer = new();

    public MainForm()
    {
        Text = "CubixFish Bot";
        ClientSize = new Size(600, 440);
        MinimumSize = new Size(600, 440);
        MaximumSize = new Size(900, 700);
        BackColor = Color.FromArgb(24, 24, 28);
        ForeColor = Color.Gainsboro;
        Font = new Font("Segoe UI", 9.5f);
        StartPosition = FormStartPosition.CenterScreen;

        var title = new Label
        {
            Text = "CubixFish — автоловля",
            Font = new Font("Segoe UI Semibold", 14f),
            ForeColor = Color.White,
            AutoSize = true,
            Location = new Point(14, 12)
        };

        _status.Text = "Ожидание";
        _status.Font = new Font("Segoe UI Semibold", 11f);
        _status.ForeColor = Color.FromArgb(120, 220, 140);
        _status.AutoSize = true;
        _status.Location = new Point(14, 48);

        _game.Text = "Игра: поиск...";
        _game.ForeColor = Color.Gray;
        _game.AutoSize = true;
        _game.Location = new Point(14, 76);

        _start.Text = "Старт (F8)";
        _start.Location = new Point(14, 104);
        _start.Size = new Size(110, 32);
        StyleButton(_start, Color.FromArgb(40, 120, 70));

        _stop.Text = "Стоп (F9)";
        _stop.Location = new Point(132, 104);
        _stop.Size = new Size(100, 32);
        StyleButton(_stop, Color.FromArgb(120, 50, 50));

        _snap.Text = "Скриншот (F10)";
        _snap.Location = new Point(240, 104);
        _snap.Size = new Size(130, 32);
        StyleButton(_snap, Color.FromArgb(55, 55, 65));

        _scan.Text = "Скан инв. (F6)";
        _scan.Location = new Point(384, 48);
        _scan.Size = new Size(120, 26);
        StyleButton(_scan, Color.FromArgb(50, 70, 100));

        _autoFish.Text = "Авто-заброс/подсечка";
        _autoFish.Checked = true;
        _autoFish.ForeColor = Color.Gainsboro;
        _autoFish.AutoSize = true;
        _autoFish.Location = new Point(384, 84);

        _minimize.Text = "Сворачивать при старте";
        _minimize.Checked = true;
        _minimize.ForeColor = Color.Gainsboro;
        _minimize.AutoSize = true;
        _minimize.Location = new Point(384, 110);

        _overlayCheck.Text = "Оверлей (F7)";
        _overlayCheck.Checked = true;
        _overlayCheck.ForeColor = Color.Gainsboro;
        _overlayCheck.AutoSize = true;
        _overlayCheck.Location = new Point(384, 134);

        _log.Multiline = true;
        _log.ReadOnly = true;
        _log.ScrollBars = ScrollBars.Vertical;
        _log.BackColor = Color.FromArgb(14, 14, 17);
        _log.ForeColor = Color.FromArgb(190, 220, 190);
        _log.BorderStyle = BorderStyle.FixedSingle;
        _log.Font = new Font("Consolas", 9f);
        _log.Location = new Point(14, 162);
        _log.Size = new Size(572, 262);
        _log.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;

        Controls.AddRange(new Control[] { title, _status, _game, _start, _stop, _snap, _scan, _autoFish, _minimize, _overlayCheck, _log });

        _engine.AutoFish = _autoFish.Checked;
        _autoFish.CheckedChanged += (_, _) => _engine.AutoFish = _autoFish.Checked;
        _engine.Log += s => InvokeSafe(() => AppendLog(s));
        _engine.StatusChanged += s => InvokeSafe(() =>
        {
            _status.Text = s;
            _overlay.SetStatus(s);
        });
        _engine.InventoryChanged += snap => InvokeSafe(() => _overlay.SetInventory(snap));
        _engine.InventoryFull += () => InvokeSafe(() => StopBot());

        _start.Click += (_, _) => ToggleStart();
        _stop.Click += (_, _) => StopBot();
        _snap.Click += (_, _) => _engine.SnapshotNow();
        _scan.Click += (_, _) => RequestInventoryScan();
        _overlayCheck.CheckedChanged += (_, _) => SetOverlayVisible(_overlayCheck.Checked);

        _uiTimer.Interval = 500;
        _uiTimer.Tick += (_, _) => UpdateGameLabel();
        _uiTimer.Start();

        Load += (_, _) =>
        {
            RegisterHotKey(Handle, ID_START, 0, VK_F8);
            RegisterHotKey(Handle, ID_STOP, 0, VK_F9);
            RegisterHotKey(Handle, ID_SNAP, 0, VK_F10);
            RegisterHotKey(Handle, ID_SCAN, 0, VK_F6);
            RegisterHotKey(Handle, ID_OVERLAY, 0, VK_F7);
            var hwnd = BotEngine.FindGameWindow();
            _game.Text = hwnd == IntPtr.Zero ? "Игра: не найдена (запусти Minecraft)" : "Игра: Minecraft найден";
            SetOverlayVisible(_overlayCheck.Checked);
        };
        FormClosing += (_, _) =>
        {
            _engine.Stop();
            UnregisterHotKey(Handle, ID_START);
            UnregisterHotKey(Handle, ID_STOP);
            UnregisterHotKey(Handle, ID_SNAP);
            UnregisterHotKey(Handle, ID_SCAN);
            UnregisterHotKey(Handle, ID_OVERLAY);
            try { _overlay.Dispose(); } catch { }
        };
    }

    static void StyleButton(Button b, Color back)
    {
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderSize = 0;
        b.BackColor = back;
        b.ForeColor = Color.White;
        b.Font = new Font("Segoe UI Semibold", 9.5f);
        b.Cursor = Cursors.Hand;
    }

    void InvokeSafe(Action a)
    {
        if (IsDisposed) return;
        if (InvokeRequired) BeginInvoke(a);
        else a();
    }

    static readonly object _fileLogLock = new();
    static string _fileLogPath;

    void AppendLog(string s)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {s}\r\n";
        _log.AppendText(line);
        _overlay.AddLog(s);
        if (_log.Lines.Length > 400)
        {
            var lines = _log.Lines;
            _log.Lines = lines[(lines.Length - 300)..];
        }
        try
        {
            lock (_fileLogLock)
            {
                _fileLogPath ??= Path.Combine(AppContext.BaseDirectory, "debug", "bot.log");
                Directory.CreateDirectory(Path.GetDirectoryName(_fileLogPath));
                File.AppendAllText(_fileLogPath, line);
            }
        }
        catch { }
    }

    void ToggleStart()
    {
        if (_engine.Running) { StopBot(); return; }
        var hwnd = BotEngine.FindGameWindow();
        if (hwnd == IntPtr.Zero)
        {
            AppendLog("Minecraft не найден.");
            return;
        }
        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, 9);
            System.Threading.Thread.Sleep(350);
            hwnd = BotEngine.FindGameWindow();
            if (hwnd == IntPtr.Zero) { AppendLog("Minecraft не найден после разворота."); return; }
        }
        bool wasForeground = GetForegroundWindow() == hwnd;
        if (!wasForeground)
        {
            // Пока игра не в фокусе — можно безопасно поставить курсор в её центр.
            // Если игра уже в фокусе, этого делать нельзя: захваченная мышь
            // резко повернёт камеру.
            ScreenGrabber.MoveCursorToCenter(hwnd);
            ForceForeground(hwnd);
        }
        if (!_engine.Start(scanInventory: true)) return;
        _status.Text = "Ожидание мини-игры";
        if (_minimize.Checked) WindowState = FormWindowState.Minimized;
    }

    void RequestInventoryScan()
    {
        if (!_engine.Running)
        {
            AppendLog("Инвентарь: сначала запусти бота (F8).");
            return;
        }
        _engine.RequestInventoryScan();
        AppendLog("Инвентарь: сканирую...");
    }

    void SetOverlayVisible(bool show)
    {
        try
        {
            if (show && !_overlay.Visible) _overlay.Show();
            else if (!show && _overlay.Visible) _overlay.Hide();
        }
        catch { }
    }

    void StopBot()
    {
        _engine.Stop();
        _status.Text = "Остановлен";
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
    }

    void UpdateGameLabel()
    {
        var hwnd = BotEngine.FindGameWindow();
        if (hwnd == IntPtr.Zero) { _game.Text = "Игра: не найдена"; _game.ForeColor = Color.IndianRed; return; }
        bool fg = GetForegroundWindow() == hwnd;
        _game.Text = fg ? "Игра: Minecraft (в фокусе)" : "Игра: Minecraft (не в фокусе)";
        _game.ForeColor = fg ? Color.MediumSeaGreen : Color.Goldenrod;
    }

    static void ForceForeground(IntPtr hwnd)
    {
        try
        {
            // SW_RESTORE только если игра свёрнута, иначе можно снять фуллскрин
            if (IsIconic(hwnd)) ShowWindow(hwnd, 9);
            IntPtr fg = GetForegroundWindow();
            uint fgThread = GetWindowThreadProcessId(fg, out _);
            uint thisThread = GetCurrentThreadId();
            AttachThreadInput(thisThread, fgThread, true);
            SetForegroundWindow(hwnd);
            AttachThreadInput(thisThread, fgThread, false);
        }
        catch { }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY)
        {
            int id = m.WParam.ToInt32();
            if (id == ID_START) ToggleStart();
            else if (id == ID_STOP) StopBot();
            else if (id == ID_SNAP) _engine.SnapshotNow();
            else if (id == ID_SCAN) RequestInventoryScan();
            else if (id == ID_OVERLAY)
            {
                _overlayCheck.Checked = !_overlayCheck.Checked;
            }
        }
        base.WndProc(ref m);
    }
}
