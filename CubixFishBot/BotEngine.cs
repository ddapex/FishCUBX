using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;

namespace CubixFishBot;

public enum BotMode { None, Basic, Balance }

public sealed class BotEngine
{
    public event Action<string> Log;
    public event Action<string> StatusChanged;
    public event Action<InventorySnapshot> InventoryChanged;
    public event Action InventoryFull;
    public bool Running => _running;
    public volatile bool AutoFish = true;

    volatile bool _running;
    volatile bool _stopRequested;
    Thread _thread;
    ScreenGrabber _grab;
    BotAssets _assets;
    AudioWatcher _audio;
    IntPtr _hwnd;
    DateTime _lastSnap = DateTime.MinValue;
    readonly ConcurrentQueue<(Bitmap, string)> _snaps = new();
    Thread _saver;
    volatile bool _manualSnapRequested;
    volatile bool _inventoryScanRequested;
    volatile bool _inventoryOpen;

    public IntPtr GameWindow => _hwnd;

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool IsIconic(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    public static string DescribeWindow(IntPtr hwnd)
    {
        try
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            var p = Process.GetProcessById((int)pid);
            return $"{p.ProcessName} «{p.MainWindowTitle}»";
        }
        catch { return "?"; }
    }

    public static IntPtr FindGameWindow()
    {
        // Важно: у OpenCode в заголовке тоже есть слово "Minecraft".
        // Поэтому ищем только java-процесс (Minecraft 1.7.10 — javaw.exe)
        // или окно с классом LWJGL, а не просто по заголовку.
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                var h = p.MainWindowHandle;
                if (h == IntPtr.Zero) continue;
                string name = p.ProcessName ?? "";
                bool isJava = name.Equals("javaw", StringComparison.OrdinalIgnoreCase)
                           || name.Equals("java", StringComparison.OrdinalIgnoreCase)
                           || name.Equals("Minecraft", StringComparison.OrdinalIgnoreCase);
                bool lwjgl = false;
                try
                {
                    var sb = new System.Text.StringBuilder(64);
                    GetClassName(h, sb, sb.Capacity);
                    lwjgl = sb.ToString().IndexOf("LWJGL", StringComparison.OrdinalIgnoreCase) >= 0;
                }
                catch { }
                if (!isJava && !lwjgl) continue;
                string t = p.MainWindowTitle ?? "";
                if (lwjgl || t.IndexOf("Minecraft", StringComparison.OrdinalIgnoreCase) >= 0)
                    return h;
            }
            catch { }
        }
        return IntPtr.Zero;
    }

    public bool Start(bool scanInventory = false)
    {
        if (_running) return true;
        _stopRequested = false;
        _inventoryScanRequested = scanInventory;
        _inventoryOpen = false;
        _hwnd = FindGameWindow();
        if (_hwnd == IntPtr.Zero)
        {
            Log?.Invoke("Minecraft не найден. Запусти игру.");
            return false;
        }
        Log?.Invoke("игра: " + DescribeWindow(_hwnd));
        try
        {
            if (IsIconic(_hwnd))
            {
                Log?.Invoke("игра свернута — разворачиваю");
                ShowWindow(_hwnd, 9);
                Thread.Sleep(350);
            }
            _grab?.Dispose();
            _grab = new ScreenGrabber(_hwnd);
            for (int i = 0; i < 25 && (_grab.Width < 640 || _grab.Height < 480); i++)
            {
                Thread.Sleep(100);
                _grab.RefreshGeometry();
            }
            if (_grab.Width < 640 || _grab.Height < 480)
            {
                Log?.Invoke($"Окно игры слишком маленькое ({_grab.Width}x{_grab.Height}). Разверни игру.");
                return false;
            }
            _assets = BotAssets.Load(Path.Combine(AppContext.BaseDirectory, "assets"));
        }
        catch (Exception ex)
        {
            Log?.Invoke("Ошибка загрузки ресурсов: " + ex.Message);
            return false;
        }

        try
        {
            GetWindowThreadProcessId(_hwnd, out uint gamePid);
            _audio = new AudioWatcher();
            if (_audio.Start((int)gamePid))
                Log?.Invoke($"звук: слушаю только Minecraft (pid {gamePid}, {_audio.FormatDescription}) — поклёвку ловлю по всплеску");
            else
                Log?.Invoke("звук: Minecraft loopback не запустился (" + _audio.LastError + "), работаю по поплавку");
        }
        catch (Exception ex)
        {
            _audio = null;
            Log?.Invoke("звук: ошибка запуска (" + ex.Message + "), работаю по поплавку");
        }

        Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "debug"));
        _running = true;
        StartSaver();
        _thread = new Thread(Loop) { IsBackground = true, Name = "bot" };
        _thread.Start();
        Log?.Invoke($"Бот запущен. Окно {_grab.Width}x{_grab.Height}, scale={_grab.Scale:F3}");
        return true;
    }

    void StartSaver()
    {
        if (_saver != null && _saver.IsAlive) return;
        _saver = new Thread(() =>
        {
            while (_running || !_snaps.IsEmpty)
            {
                if (_snaps.TryDequeue(out var item))
                {
                    try
                    {
                        string dir = Path.Combine(AppContext.BaseDirectory, "debug");
                        Directory.CreateDirectory(dir);
                        item.Item1.Save(Path.Combine(dir, item.Item2 + ".png"), ImageFormat.Png);
                    }
                    catch { }
                    finally { item.Item1.Dispose(); }
                }
                else Thread.Sleep(30);
            }
        }) { IsBackground = true, Name = "snap" };
        _saver.Start();
    }

    public void Stop()
    {
        if (!_running)
        {
            _stopRequested = false;
            return;
        }
        _running = false;
        try { _thread?.Join(1500); } catch { }
        try { _audio?.Dispose(); } catch { }
        _audio = null;
        _inventoryOpen = false;
        ReleaseAll();
        StatusChanged?.Invoke("Остановлен");
        Log?.Invoke("Бот остановлен.");
    }

    public void SnapshotNow()
    {
        if (_grab == null) { Log?.Invoke("Бот ещё не запущен."); return; }
        _manualSnapRequested = true;
    }

    /// <summary>
    /// Просит бота один раз открыть инвентарь (E), снять сетку и закрыть.
    /// Работает только между забросами, чтобы не пропустить поклёвку.
    /// </summary>
    public void RequestInventoryScan()
    {
        _inventoryScanRequested = true;
    }

    void PublishInventory(InventorySnapshot snap)
    {
        var h = InventoryChanged;
        if (h == null) { snap?.Dispose(); return; }
        try { h(snap); }
        catch { snap?.Dispose(); }
    }

    void SaveSnap(string tag)
    {
        if (_grab == null) return;
        var now = DateTime.Now;
        bool manual = tag.StartsWith("manual");
        if (!manual && (now - _lastSnap).TotalMilliseconds < 250) return;
        _lastSnap = now;
        if (_snaps.Count > 40) return;
        try
        {
            var bmp = _grab.CloneCurrent();
            _snaps.Enqueue((bmp, tag + "_" + now.ToString("HHmmss_fff")));
        }
        catch { }
    }

    bool _lmbDown;
    DateTime _lastLmbChange = DateTime.MinValue;

    void SetLmb(bool down)
    {
        if (down == _lmbDown) return;
        if ((DateTime.Now - _lastLmbChange).TotalMilliseconds < 18) return;
        if (down) Input.LeftDown(); else Input.LeftUp();
        _lmbDown = down;
        _lastLmbChange = DateTime.Now;
    }

    void ReleaseAll()
    {
        try { if (_lmbDown) Input.LeftUp(); } catch { }
        _lmbDown = false;
    }

    void Loop()
    {
        var clock = Stopwatch.StartNew();
        double lastT = 0;
        BotMode mode = BotMode.None;
        double modeSince = 0;
        double lastSeen = 0;
        int lastClickMs = -100000;
        DateTime lastPark = DateTime.MinValue;
        DateTime lastDirection = DateTime.MinValue;
        bool targetKnown = false;
        int targetTop = 0, targetBottom = 0;
        double prevIndY = 0;
        double filtV = 0;
        bool havePrevY = false;
        var histT = new System.Collections.Generic.List<double>();
        var histY = new System.Collections.Generic.List<double>();
        string lastStatus = "";
        int lastScoreLog = -100;
        DateTime lastArrowLog = DateTime.MinValue;
        int fishPhase = 0; // 0 idle, 1 waiting bite, 2 reeling
        double fishPhaseAt = 0, castAt = -100, bobberBase = 0, lastBobberAt = -1;
        double bobberBaseX = 0;
        bool bobberBaseKnown = false;
        DateTime lastBobberJumpLog = DateTime.MinValue;
        int lastAudioSeq = 0;
        double lastAudioLog = -100, castAudioMax = 0;
        bool audioSilenceWarned = false;
        int audioDumps = 0;
        float castAudioPeakMax = 0;
        bool audioDiagLogged = false;
        bool gameFocused = true;
        long lastGeomTick = 0;
        bool inventoryOpen = false;
        double lastInvScan = -100;

        void Status(string s)
        {
            if (inventoryOpen) s = "Инвентарь открыт";
            if (s == lastStatus) return;
            lastStatus = s;
            try { StatusChanged?.Invoke(s); } catch { }
        }

        bool CanAct() => _grab != null && _grab.IsForeground && !inventoryOpen;

        while (_running && !_stopRequested)
        {
            if (_grab == null) break;
            if (Environment.TickCount64 - lastGeomTick > 500)
            {
                lastGeomTick = Environment.TickCount64;
                try { _grab.RefreshGeometry(); } catch { }
            }
            if (!_grab.IsForeground)
            {
                if (gameFocused)
                {
                    gameFocused = false;
                    ReleaseAll();
                    mode = BotMode.None;
                    Log?.Invoke("Игра потеряла фокус — пауза. Впереди: " + DescribeWindow(GetForegroundWindow()));
                }
                if (_manualSnapRequested)
                {
                    _manualSnapRequested = false;
                    Log?.Invoke("Скриншот: переключись в игру.");
                }
                Status("Игра не в фокусе");
                Thread.Sleep(120);
                continue;
            }
            if (!gameFocused)
            {
                gameFocused = true;
                Log?.Invoke("Игра снова в фокусе.");
            }

            if (_inventoryScanRequested)
            {
                _inventoryScanRequested = false;
                if (mode != BotMode.None)
                {
                    Log?.Invoke("инвентарь: скан недоступен во время мини-игры");
                }
                else if (fishPhase == 2)
                {
                    Log?.Invoke("инвентарь: вот-вот откроется мини-игра — скан отменён");
                }
                else
                {
                    if (fishPhase == 1)
                    {
                        // Сматываем леску: иначе поклёвка во время скана
                        // останется незамеченной.
                        ReleaseAll();
                        if (CanAct()) Input.ClickRight(22);
                        fishPhase = 0;
                        castAt = clock.Elapsed.TotalSeconds;
                        Thread.Sleep(260);
                        Log?.Invoke("инвентарь: смотал удочку для скана");
                    }
                    bool openedByUs = false;
                    bool ok = false;
                    bool full = false;
                    try
                    {
                        _grab.Capture();
                        bool alreadyOpen = false;
                        using (var pre = new Frame(_grab))
                            alreadyOpen = InventoryReader.TryLocate(pre, out _, out _, out _);

                        if (!alreadyOpen)
                        {
                            ReleaseAll();
                            Input.PressKey(Input.VK_E, 18);
                            openedByUs = true;
                            Thread.Sleep(320);
                            _grab.Capture();
                        }

                        using (var sf = new Frame(_grab))
                        {
                            ok = InventoryReader.TryLocate(sf, out int isc, out int il, out int it);
                            if (ok)
                            {
                                var snap = InventoryReader.Scan(sf, isc, il, it);
                                _inventoryOpen = true;
                                Log?.Invoke($"инвентарь: свободно {snap.FreeSlots} из {InventorySnapshot.TotalSlots} слотов");
                                full = snap.FreeSlots == 0;
                                PublishInventory(snap);
                            }
                        }
                        if (!ok)
                            Log?.Invoke("инвентарь: сетка не найдена — проверь GUI scale и открой E вручную");
                    }
                    catch (Exception ex)
                    {
                        Log?.Invoke("инвентарь: ошибка скана " + ex.Message);
                    }
                    finally
                    {
                        if (openedByUs && _grab.IsForeground)
                        {
                            // Пока инвентарь открыт, ставим курсор в центр.
                            // После закрытия E игра забирает мышь из этой точки,
                            // и камера смотрит прямо, а не уезжает вниз.
                            ScreenGrabber.MoveCursorToCenter(_grab.Hwnd);
                            Thread.Sleep(40);
                            Input.PressKey(Input.VK_E, 18);
                            Thread.Sleep(220);
                        }
                    }
                    if (full)
                    {
                        Log?.Invoke("инвентарь полон (0 свободных) — останавливаю бота");
                        _stopRequested = true;
                        var h = InventoryFull;
                        if (h != null) { try { h(); } catch { } }
                    }
                    continue;
                }
            }

            try { _grab.Capture(); }
            catch { Thread.Sleep(50); continue; }

            var audio = _audio;
            string pendingSnap = null;
            double t;
            double basic;
            double balance;
            double progress;
            bool basicHere;
            bool balanceHere;
            var frame = new Frame(_grab);
            try
            {
                t = clock.Elapsed.TotalSeconds;
                lastT = t;

                int invS = 0, invL = 0, invT = 0;
                try
                {
                    inventoryOpen = InventoryReader.TryLocate(frame, out invS, out invL, out invT);
                }
                catch { inventoryOpen = false; }

                if (inventoryOpen)
                {
                    if (!_inventoryOpen)
                    {
                        _inventoryOpen = true;
                        Log?.Invoke("инвентарь открыт — пауза");
                    }
                    ReleaseAll();
                    Status("Инвентарь открыт");
                    if ((t - lastInvScan) > 0.7)
                    {
                        lastInvScan = t;
                        try { PublishInventory(InventoryReader.Scan(frame, invS, invL, invT)); }
                        catch { }
                    }
                }
                else if (_inventoryOpen)
                {
                    _inventoryOpen = false;
                    Log?.Invoke("инвентарь закрыт — продолжаю");
                }

                int audioSeqNow = audio?.BiteSeq ?? 0;
                bool newAudioBite = audioSeqNow != lastAudioSeq;
                if (newAudioBite) lastAudioSeq = audioSeqNow;

                basic = Vision.BasicScore(frame, _assets, out _);
                balance = Vision.BalanceScore(frame, _assets);
                progress = Vision.ProgressScore(frame, _assets);
                int nowMs = (int)(t * 1000);

                if (nowMs - lastScoreLog > 1500 && (basic > 0.2 || balance > 0.2 || progress > 0.4))
                {
                    lastScoreLog = nowMs;
                    Log?.Invoke($"scores: basic={basic:F2} progress={progress:F2} balance={balance:F2}");
                }

                basicHere = (progress > 0.55 || basic > 0.72) && basic >= balance;

                // Одного сходства с шаблоном мало: ночная вода/окно OpenCode
                // дают balance≈0.5.  Настоящая мини-игра Balance обязательно
                // содержит шкалу-индикатор и зону-цель.  Без них — не входим,
                // чтобы не спамить D в игре/чужом окне.
                balanceHere = false;
                if (balance > 0.45 && balance > basic && progress < 0.55)
                {
                    bool hasIndicator = Vision.FindIndicator(frame, out _, out _, out _);
                    bool hasTarget = Vision.FindTargetHeight(frame, out _, out _);
                    balanceHere = hasIndicator && hasTarget;
                }

                if (basicHere)
                {
                    if (mode != BotMode.Basic)
                    {
                        ReleaseAll();
                        mode = BotMode.Basic;
                        modeSince = t;
                        lastClickMs = -100000;
                        lastPark = DateTime.MinValue;
                        fishPhase = 0;
                        Log?.Invoke($"Basic мини-игра найдена (score {basic:F2}).");
                        Status("Basic: ловлю рыбу");
                        pendingSnap = "basic_enter";
                    }
                    lastSeen = t;

                    bool alphaReady = basic > 0.72 || (t - modeSince) > 0.9;
                    if ((t - modeSince) > 0.30 && alphaReady)
                    {
                        if ((DateTime.Now - lastPark).TotalMilliseconds > 100)
                        {
                            Input.MoveTo(_grab.ToScreenX(960), _grab.ToScreenY(750));
                            lastPark = DateTime.Now;
                        }

                        var m = Vision.FindCenterItem(frame, _assets);
                        if (m.Found && m.Current)
                        {
                            // Кликаем только рыбу, которая только что вошла справа
                            // (x >= 900).  Рыба после клика продолжает уезжать
                            // влево, поэтому повторно по ней не кликнем — даже
                            // если сервер ещё не убрал её из списка.
                            bool justEntered = m.X >= 900;
                            bool cooldownOk = nowMs - lastClickMs > 340;
                            if (m.IsFish && justEntered && cooldownOk && (DateTime.Now - lastPark).TotalMilliseconds > 35 && CanAct())
                            {
                                Input.MoveTo(_grab.ToScreenX(960), _grab.ToScreenY(750));
                                Thread.Sleep(6);
                                Input.ClickLeft(16);
                                lastPark = DateTime.Now;
                                lastClickMs = nowMs;
                                Log?.Invoke($"клик: {m.Name} x={m.X:F0} score={m.Score:F2}");
                                pendingSnap ??= "basic_click";
                            }
                        }
                    }
                }
                else if (balanceHere)
                {
                    if (mode != BotMode.Balance)
                    {
                        ReleaseAll();
                        mode = BotMode.Balance;
                        modeSince = t;
                        targetKnown = false;
                        havePrevY = false;
                        filtV = 0;
                        lastDirection = DateTime.MinValue;
                        histT.Clear();
                        histY.Clear();
                        fishPhase = 0;
                        Log?.Invoke($"Balance мини-игра найдена (score {balance:F2}).");
                        Status("Balance: держу индикатор");
                        pendingSnap = "balance_enter";
                    }
                    lastSeen = t;

                    if (!targetKnown)
                    {
                        if (Vision.FindTargetHeight(frame, out targetTop, out targetBottom))
                        {
                            targetKnown = true;
                            Log?.Invoke($"target zone: {targetTop}..{targetBottom} (h={targetBottom - targetTop})");
                            pendingSnap ??= "balance_target";
                        }
                    }

                    // Стрелка показывает нужную клавишу: A или D.
                    // Неверная клавиша сбрасывает прогресс мини-игры,
                    // поэтому D на стрелку A больше не жмём.
                    Vision.ArrowScores(frame, _assets, out double arrowL, out double arrowR);
                    double arrowScore = Math.Max(arrowL, arrowR);
                    if (arrowScore > 0.42)
                    {
                        bool pressA = arrowL >= arrowR;
                        ushort key = pressA ? Input.VK_A : Input.VK_D;
                        if (CanAct() && (DateTime.Now - lastDirection).TotalMilliseconds > 120)
                        {
                            Input.PressKey(key, 10);
                            lastDirection = DateTime.Now;
                        }
                        if ((DateTime.Now - lastArrowLog).TotalMilliseconds > 350)
                        {
                            lastArrowLog = DateTime.Now;
                            Log?.Invoke($"стрелка {(pressA ? "A" : "D")} (score {arrowScore:F2}) — жму {(pressA ? "A" : "D")}");
                        }
                    }

                    if (Vision.FindIndicator(frame, out double yc, out _, out _))
                    {
                        if (havePrevY)
                        {
                            histT.Add(t);
                            histY.Add(yc);
                            while (histT.Count > 2 && histT[0] < t - 0.10)
                            {
                                histT.RemoveAt(0);
                                histY.RemoveAt(0);
                            }
                            double v = 0;
                            double span = t - histT[0];
                            if (span > 0.035) v = (yc - histY[0]) / span;
                            if (double.IsNaN(v) || double.IsInfinity(v)) v = 0;
                            filtV = Math.Max(-350, Math.Min(350, v));
                        }
                        else
                        {
                            histT.Add(t);
                            histY.Add(yc);
                            havePrevY = true;
                        }
                        prevIndY = yc;

                        if ((t - modeSince) > 0.20)
                        {
                            // PD -> bang-bang.  Indicator moves down for +y.
                            double aDes = 4.6 * (Vision.TargetCenterY - yc) - 1.15 * filtV;
                            bool wantHold = aDes < -12 ? true : aDes > 12 ? false : _lmbDown;
                            SetLmb(wantHold);
                        }
                    }
                    else if ((t - modeSince) > 0.6)
                    {
                        ReleaseAll();
                        havePrevY = false;
                        histT.Clear();
                        histY.Clear();
                    }
                }
                else if (mode != BotMode.None)
                {
                    if ((t - lastSeen) > 1.0)
                    {
                        ReleaseAll();
                        Log?.Invoke($"Мини-игра закрыта ({mode}).");
                        mode = BotMode.None;
                        Status("Ожидание мини-игры");
                        pendingSnap = "closed";
                        // После каждой мини-игры проверяем инвентарь:
                        // если мест нет — бот остановится.
                        _inventoryScanRequested = true;
                    }
                }
                else if (AutoFish)
                {
                    if (fishPhase == 0)
                    {
                        Status("Авто: забрасываю");
                        if ((t - lastSeen) > 1.2 && (t - castAt) > 1.2 && CanAct())
                        {
                            // Не двигаем курсор: в игре мышь захвачена, и SetCursorPos
                            // резко поворачивает камеру (выглядит как рывок).
                            // Клик и так уходит в игру, потому что она в фокусе.
                            Input.ClickRight(22);
                            castAt = t;
                            fishPhase = 1;
                            bobberBaseKnown = false;
                            lastBobberAt = -1;
                            castAudioMax = 0;
                            castAudioPeakMax = 0;
                            audioSilenceWarned = false;
                            audioDiagLogged = false;
                            Log?.Invoke("авто: заброс удочки");
                            pendingSnap ??= "cast";
                        }
                    }
                    else if (fishPhase == 1)
                    {
                        bool audioOk = audio != null && audio.Running;
                        Status(audioOk ? "Авто: жду поклёвку (звук)" : "Авто: жду поклёвку");
                        double bx = 0, by = 0;
                        int bobCnt = 0;
                        bool seen = !inventoryOpen && Vision.FindBobber(frame, out bx, out by, out bobCnt);
                        double sinceSeen = t - lastBobberAt;
                        if (seen) lastBobberAt = t;

                        float lvl = audioOk ? audio.LastLevel : 0;
                        float bg = audioOk ? audio.LastBaseline : 0;
                        float pk = audioOk ? audio.LastPeak : 0;
                        if (lvl > castAudioMax) castAudioMax = lvl;
                        if (pk > castAudioPeakMax) castAudioPeakMax = pk;
                        if (audioOk && !audioDiagLogged && (t - castAt) > 1.2)
                        {
                            audioDiagLogged = true;
                            Log?.Invoke($"звук: события={audio.DataEvents} блоков={audio.Blocks} макс.ур.={audio.MaxLevel:F4} макс.пик={audio.MaxPeak:F4}");
                        }

                        bool audioBite = audioOk && newAudioBite && audio.MsSinceBite < 650;
                        bool visualBite = false;
                        if (seen)
                        {
                            if (!bobberBaseKnown || sinceSeen > 2.0)
                            {
                                bool first = !bobberBaseKnown;
                                bobberBase = by;
                                bobberBaseX = bx;
                                bobberBaseKnown = true;
                                if (first)
                                    Log?.Invoke($"авто: поплавок виден y={by:F0} x={bx:F0} (px {bobCnt})");
                            }
                            else if (Math.Abs(by - bobberBase) > 80 || Math.Abs(bx - bobberBaseX) > 160)
                            {
                                // Красный цветок/моб/частица — это не поплавок.
                                // Раньше такой выброс сдвигал базу, и следующий
                                // кадр с настоящим поплавком выглядел как поклёвка.
                                if ((DateTime.Now - lastBobberJumpLog).TotalMilliseconds > 1000)
                                {
                                    lastBobberJumpLog = DateTime.Now;
                                    Log?.Invoke($"авто: поплавок: выброс y={by:F0} x={bx:F0} (база y={bobberBase:F0} x={bobberBaseX:F0}) — игнорирую");
                                }
                            }
                            else if (by > bobberBase + 9)
                            {
                                // при рабочем звуке поплавок — только резерв, решает всплеск
                                visualBite = !audioOk || by > bobberBase + 26;
                            }
                            else
                            {
                                bobberBase = bobberBase * 0.97 + by * 0.03;
                                bobberBaseX = bobberBaseX * 0.97 + bx * 0.03;
                            }
                        }

                        if ((t - castAt) > 1.4 && (audioBite || visualBite))
                        {
                            if (!CanAct()) continue;
                            Input.ClickRight(22);
                            if (audioBite)
                                Log?.Invoke($"авто: звук поклёвки ур.={audio.LastBiteLevel:F4} фон={audio.LastBiteBaseline:F4} пик={audio.LastBitePeak:F4} — подсёк");
                            else
                                Log?.Invoke($"авто: поплавок y {bobberBase:F0}->{by:F0} — подсёк");
                            if (audioOk && audioDumps < 30)
                            {
                                audioDumps++;
                                audio.DumpWav(audioBite ? "bite" : "visual_bite");
                            }
                            pendingSnap ??= "bite";
                            fishPhase = 2;
                            fishPhaseAt = t;
                        }

                        if (!inventoryOpen && (t - lastAudioLog) > 3.0)
                        {
                            lastAudioLog = t;
                            if (audioOk)
                                Log?.Invoke($"авто: жду, звук ур.={lvl:F4} фон={bg:F4} пик={pk:F4} макс.ур.={castAudioMax:F4} макс.пик={castAudioPeakMax:F4}" + (seen ? $" поплавок y={by:F0}" : " поплавок не вижу"));
                            else if (seen)
                                Log?.Invoke($"авто: жду, поплавок y={by:F0} (px {bobCnt})");
                        }
                        if (audioOk && !audioSilenceWarned && (t - castAt) > 4 && audio.Blocks < 5)
                        {
                            audioSilenceWarned = true;
                            Log?.Invoke("звук: Minecraft не отдаёт звук — проверь, что громкость игры не выключена");
                        }

                        if (!inventoryOpen && (t - castAt) > 60)
                        {
                            Log?.Invoke("авто: 60с без поклёвки — перезаброс");
                            if (CanAct())
                            {
                                Input.ClickRight(22);
                            }
                            // Возвращаемся в фазу заброса: иначе удочка
                            // остаётся смотанной и бот просто ждёт ещё 30-60с.
                            fishPhase = 0;
                            castAt = t;
                            bobberBaseKnown = false;
                            lastBobberAt = -1;
                            castAudioMax = 0;
                            castAudioPeakMax = 0;
                        }
                    }
                    else
                    {
                        Status("Авто: подсёк, жду мини-игру");
                        // сервер открывает мини-игру не мгновенно (в логе видели ~2 с)
                        if ((t - fishPhaseAt) > 3.5)
                        {
                            fishPhase = 0;
                            castAt = t;
                        }
                    }
                }
                else
                {
                    Status("Ожидание мини-игры");
                }
            }
            finally
            {
                frame.Dispose();
            }

            if (_manualSnapRequested)
            {
                _manualSnapRequested = false;
                pendingSnap = "manual_" + DateTime.Now.ToString("HHmmss_fff");
                try { audio?.DumpWav("manual_audio"); } catch { }
            }
            if (pendingSnap != null) SaveSnap(pendingSnap);

            Thread.Sleep(3);
        }
        ReleaseAll();

        // Если бот остановился сам (полный инвентарь), а UI ещё не успел
        // вызвать Stop(), прибираемся здесь, чтобы не оставить звук и клавиши.
        if (_stopRequested && _running)
        {
            _running = false;
            try { _audio?.Dispose(); } catch { }
            _audio = null;
            _inventoryOpen = false;
            StatusChanged?.Invoke("Остановлен");
            Log?.Invoke("Бот остановлен.");
        }
    }
}
