using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace TaskbarInfo;

/// <summary>
/// 贴在主任务栏空白处的透明置顶窗口。不注入 explorer，只是归任务栏所有；本程序卡住时会自动脱离，见 WatchHang。
/// </summary>
sealed class BarWindow : Window
{
    // 几乎全透明的底色：看不见，但让整格都能响应鼠标
    static readonly Brush Idle = new SolidColorBrush(Color.FromArgb(1, 128, 128, 128));

    /// <summary>点了会变的项目，这些状态算“开着”，加一层底色。</summary>
    static readonly HashSet<string> On = ["开", "播放", "运行中", "制热", "制冷", "自动", "除湿", "送风",
        "eco", "electric", "gas", "heat_pump", "high_demand", "performance"]; // 后面这些是热水器的

    internal readonly SidesPanel _panel = new();
    // 一项都没有时留个入口，否则没有地方能打开设置
    internal readonly Border _add = new()
    {
        Width = 40, HorizontalAlignment = HorizontalAlignment.Left, Background = Idle, ToolTip = "设置",
        Child = new TextBlock { Text = "\uE710", FontFamily = new("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
    };
    readonly Dictionary<string, string> _texts = []; // 每个 Id 最近一次的数值，重建格子时不用重新等
    readonly Dictionary<string, (long Since, double Widest)> _widths = []; // 见 HoldWidth
    Native.WinEventProc? _onOrder; // 必须保持引用，否则委托会被回收
    internal Func<long> Now = () => Environment.TickCount64;
    internal Func<string, Config, Metric> Create = Metrics.Create; // 测试换成假的
    readonly HashSet<string> _busy = []; // 点了还没做完的
    readonly Dictionary<string, long> _asked = []; // 正等着再点一下确认的，和开始问的时刻
    readonly Dictionary<string, int> _presses = []; // 点完了几次；点之前开始读的数已经过时，要丢掉
    Config _config;
    CancellationTokenSource _polling = new();
    internal SettingsWindow? _settings;
    nint _hwnd, _owner; // _owner 是已经认下的任务栏，见 StickTo
    bool _closed;
    volatile FreeArea? _free; // 由后台线程更新；量到之前不显示

    public BarWindow(Config config)
    {
        _config = config;
        Title = "TaskbarInfo";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Content = new Grid { Children = { _panel, _add } };
        _add.MouseLeftButtonUp += (_, _) => OpenSettings();

        var settings = new MenuItem { Header = "设置…" };
        settings.Click += (_, _) => OpenSettings();
        var exit = new MenuItem { Header = "退出" };
        exit.Click += (_, _) => Application.Current.Shutdown();
        ContextMenu = new ContextMenu { Items = { settings, exit } };
        // 本窗口平时不抢焦点；开菜单时要激活，否则点别处菜单不会关
        ContextMenuOpening += (_, _) => { Native.ClaimForeground(); Native.SetForegroundWindow(_hwnd); };

        _panel.PlacesChanged += () => Dispatcher.BeginInvoke(ShowPlaces, DispatcherPriority.ContextIdle);
        _panel.MouseLeftButtonDown += OnDragStart;
        _panel.MouseMove += OnDragMove;
        _panel.MouseLeftButtonUp += (_, e) =>
        {
            var cell = _dragMoved ? null : _dragCell;
            _panel.ReleaseMouseCapture();
            // 按下后移到外面再松开，算反悔
            if (cell is not null && new Rect(cell.RenderSize).Contains(e.GetPosition(cell))) Press(cell.Item.Id);
        };
        _panel.LostMouseCapture += (_, _) => OnDragEnd();

        // 右键后按 Alt+F4 会关掉窗口但程序还在。只能从菜单退出（Shutdown 不受 Cancel 影响）
        Closing += (_, e) => e.Cancel = true;
        Closed += (_, _) => _closed = true;
        SourceInitialized += OnSourceInitialized;
    }

    void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        var ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE);
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);

        HostSensors.Start();
        BuildCells();
        StartPolling();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) => Reposition();
        timer.Start();
        Reposition();
        // 点击任务栏会把它提到最前面盖住我们，立即补回来
        _onOrder = Native.OnOrderChanged(Reposition);
        SystemEvents.UserPreferenceChanged += (_, _) => Dispatcher.BeginInvoke(ApplyLook);
        _ = Task.Run(TrackFreeArea);
        _ = Task.Run(() => WatchHang(Dispatcher, () => { Native.SetOwner(_hwnd, 0); _owner = 0; }));

        if (!File.Exists(Config.DefaultPath)) // 首次运行
        {
            _config.Save();
            Dispatcher.BeginInvoke(OpenSettings);
        }
    }

    // ---- 内容 ----

    /// <summary>换成另一份配置。只有项目集合或 HA 连接变了才重新开始读取。</summary>
    internal void Apply(Config config)
    {
        var old = _config;
        _config = config;
        Switches.Forget(config.Items.Select(i => i.Id));
        BuildCells();
        if ((old.HaUrl, old.HaTokenEncrypted) != (config.HaUrl, config.HaTokenEncrypted)
            || !old.Items.Select(i => i.Id).ToHashSet().SetEquals(config.Items.Select(i => i.Id)))
            StartPolling();
    }

    void BuildCells()
    {
        _dragCell = null; // 正在拖就放弃；要在释放捕获之前，否则会当成松手去保存
        _panel.Cursor = null;
        _panel.ReleaseMouseCapture();
        _panel.Children.Clear();
        _widths.Clear();
        _asked.Clear(); // 新格子上没有“确认”两个字
        foreach (var item in _config.Items) _panel.Children.Add(NewCell(item, _texts.GetValueOrDefault(item.Id, "—")));
        _add.Visibility = _config.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplyLook();
    }

    Cell NewCell(Item item, string text)
    {
        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = item.Label, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis },
            },
        };
        var cell = new Cell(item) { Child = stack, Padding = new Thickness(8, 0, 8, 0), MinWidth = 40, MaxWidth = 150, Background = Idle, Clickable = Create(item.Id, _config).Click is not null };
        if (!cell.Clickable) return cell;
        stack.Children.Add(new TextBlock { Text = "失败", Height = 0, Visibility = Visibility.Hidden }); // 给“确认”“失败”留够宽，免得一点就挤动别的格子
        cell.On = On.Contains(text);
        cell.MouseEnter += (_, _) => cell.InvalidateVisual();
        cell.MouseLeave += (_, _) => cell.InvalidateVisual();
        return cell;
    }

    void ShowPlaces() => _settings?.ShowPlaces([.. _panel.Hidden.Select(c => c.Item.Id)], [.. _panel.Borrowed.Select(c => c.Item.Id)], _panel.Free.Left, _panel.Free.Right);

    /// <summary>
    /// 这一项放到某一侧放不放得下。已经在任务栏上的按现在的宽度算；
    /// 否则临时量一下，数值依次取：以前显示过的、设置窗口里看到的、这种信息的典型长度。
    /// </summary>
    internal bool Fits(Item item, string text, bool right) => Try(item, text, cell => _panel.Fits(cell, right));

    /// <summary>同上，但别的格子都不动，只换掉 old 那一格；old 是空字符串时放在空位上。</summary>
    internal bool FitsAt(Item item, string text, bool right, string old) => Try(item, text, cell =>
        _panel.Visible(right).Where(c => c.Item.Id != old).Append(cell).Sum(c => c.DesiredSize.Width) <= _panel.Room(right) + 0.5);

    bool Try(Item item, string text, Func<Cell, bool> check)
    {
        var cell = _panel.Children.Cast<Cell>().FirstOrDefault(c => c.Item.Id == item.Id);
        var isNew = cell is null;
        if (_texts.TryGetValue(item.Id, out var known) && known != "—") text = known;
        if (text == "") text = Metrics.Create(item.Id, _config).Sample;
        _panel.UpdateLayout();
        if (cell is null)
        {
            _panel.Children.Add(cell = NewCell(item, text));
            ApplyLook();
            cell.Measure(new Size(double.PositiveInfinity, _panel.ActualHeight)); // 只量它自己，不重排别的格子
        }
        var fits = check(cell);
        if (isNew) _panel.Children.Remove(cell);
        return fits;
    }

    void ApplyLook()
    {
        var look = _config.Look;
        // 选的字体没有中文时用雅黑补
        FontFamily = new FontFamily((look.Font == "" ? "Segoe UI Variable Text" : look.Font) + ", Microsoft YaHei UI");
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        var light = key?.GetValue("SystemUsesLightTheme") is 1;
        var label = ParseColor(look.LabelColor) ?? (light ? Color.FromRgb(0x50, 0x50, 0x50) : Color.FromRgb(0xCC, 0xCC, 0xCC));
        var value = ParseColor(look.ValueColor) ?? (light ? Color.FromRgb(0x1B, 0x1B, 0x1B) : Colors.White);
        ((TextBlock)_add.Child).Foreground = new SolidColorBrush(value);
        foreach (Cell cell in _panel.Children) StyleCell(cell);

        // 普通的一格有多宽，用来算还空着几个位置
        var sample = NewCell(new() { Label = "CPU 温度" }, "100°C");
        System.Windows.Documents.TextElement.SetFontFamily(sample, System.Windows.Documents.TextElement.GetFontFamily(_panel));
        StyleCell(sample);
        sample.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        _panel.SlotWidth = sample.DesiredSize.Width;
        _panel.InvalidateArrange();

        void StyleCell(Cell cell)
        {
            cell.MaxWidth = 150 * Math.Max(1, look.ValueSize / 13); // 默认字号下放得下最长的 IP
            var lines = ((StackPanel)cell.Child).Children;
            Style((TextBlock)lines[0], look.LabelSize, FontWeights.Normal, label);
            foreach (var line in lines.Cast<TextBlock>().Skip(1)) Style(line, look.ValueSize, FontWeight.FromOpenTypeWeight(Math.Clamp(look.ValueWeight, 1, 999)), value);
        }

        static void Style(TextBlock text, double size, FontWeight weight, Color color)
        {
            text.FontSize = Math.Clamp(size, 6, 24);
            text.FontWeight = weight;
            text.Foreground = new SolidColorBrush(color);
        }
    }

    public static Color? ParseColor(string hex) =>
        hex.Length == 7 && hex[0] == '#' && int.TryParse(hex[1..], System.Globalization.NumberStyles.HexNumber, null, out var rgb)
            ? Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb) : null;

    // ---- 读取 ----

    void StartPolling()
    {
        _polling.Cancel();
        _polling = new();
        foreach (var id in _config.Items.Select(i => i.Id).Distinct()) Poll(Create(id, _config), _polling.Token);
    }

    /// <summary>每个项目各读各的，慢的（ping、HA）不会拖住别的。async void：没预料到的异常直接崩溃，而不是静默停止更新。</summary>
    async void Poll(Metric metric, CancellationToken stop)
    {
        while (true)
        {
            string text;
            var failed = false;
            var presses = _presses.GetValueOrDefault(metric.Id);
            // 数据来源五花八门（驱动、COM、网络），任何一项读失败都只影响它自己
            try { text = await Task.Run(metric.Read, stop) ?? "—"; }
            catch (Exception) { text = "—"; failed = true; }
            if (stop.IsCancellationRequested) return;
            if (!_busy.Contains(metric.Id) && !_asked.ContainsKey(metric.Id) && presses == _presses.GetValueOrDefault(metric.Id)) SetText(metric.Id, text);

            // 对齐到整秒：时钟准点跳，各项同时刷新
            try { await Task.Delay(NextWait(metric.Seconds, failed, DateTimeOffset.Now.ToUnixTimeMilliseconds()), stop); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>点了一格：做完马上重读，不等下一次刷新。做完之前再点不理会。</summary>
    internal async void Press(string id)
    {
        if (_asked.TryGetValue(id, out var since) && Now() - since < DoubleClick) return; // 双击的第二下，还没看到“确认”
        if (Create(id, _config) is not { Click: { } click } metric || !_busy.Add(id)) return;
        Fade(0.5);
        var confirmed = _asked.Remove(id);
        string note;
        try { note = await Task.Run(() => click(confirmed)) switch { Pressed.Confirm => "确认", Pressed.Sent => "完成", _ => "" }; }
        catch (OperationCanceledException) { note = "超时"; } // 做没做成不知道，不能自动重来
        catch (Exception) { note = "失败"; } // 和读取一样，来源五花八门，做不成都只影响这一格
        Fade(1);
        if (note != "")
        {
            ShowNote(note);
            var asked = Now();
            if (note == "确认") { _asked[id] = asked; _busy.Remove(id); }
            await Task.Delay(note == "确认" ? 2 * NoteShown : NoteShown);
            if (note == "确认")
            {
                if (!_asked.TryGetValue(id, out var latest) || latest != asked) return; // 已经点了第二下，由那一次收尾；或者格子重画过了
                _asked.Remove(id);
                _busy.Add(id);
            }
        }
        string text;
        try { text = await Task.Run(metric.Read) ?? "—"; }
        catch (Exception) { text = "—"; }
        _busy.Remove(id);
        _presses[id] = _presses.GetValueOrDefault(id) + 1;
        SetText(id, text);

        void Fade(double value) { foreach (var cell in Cells()) cell.Child.Opacity = value; }
        void ShowNote(string value) { foreach (var cell in Cells()) ((TextBlock)((StackPanel)cell.Child).Children[1]).Text = value; }
        IEnumerable<Cell> Cells() => _panel.Children.Cast<Cell>().Where(c => c.Item.Id == id);
    }

    internal TimeSpan NoteShown = TimeSpan.FromSeconds(2);
    internal int DoubleClick = 500; // 毫秒

    internal static int NextWait(int seconds, bool failed, long now)
    {
        var period = (failed ? Math.Min(seconds, 15) : seconds) * 1000L; // 登录时网络常常还没连上，失败了早点再试
        return (int)(period - now % period + 20);
    }

    internal void SetText(string id, string text)
    {
        _texts[id] = text;
        foreach (Cell cell in _panel.Children)
        {
            if (cell.Item.Id != id) continue;
            ((TextBlock)((StackPanel)cell.Child).Children[1]).Text = text;
            cell.On = cell.Clickable && On.Contains(text);
            HoldWidth(cell, id);
        }
    }

    /// <summary>
    /// 格子立刻变宽，但要等一分钟才收窄到这一分钟里的最大宽度：
    /// 马上收窄的话网速一跳后面的格子都跟着晃，从不收窄的话末尾的格子会一直放不下。
    /// </summary>
    void HoldWidth(Border cell, string id)
    {
        var padding = cell.Padding.Left + cell.Padding.Right;
        cell.Child.Measure(new Size(cell.MaxWidth - padding, double.PositiveInfinity));
        var width = Math.Max(40, cell.Child.DesiredSize.Width + padding);
        var (since, widest) = _widths.GetValueOrDefault(id, (Now(), 0));
        widest = Math.Max(widest, width);
        cell.MinWidth = Math.Max(cell.MinWidth, width);
        if (Now() - since >= 60_000)
        {
            cell.MinWidth = widest;
            (since, widest) = (Now(), width);
        }
        _widths[id] = (since, widest);
    }

    void OpenSettings()
    {
        Native.ClaimForeground(); // 否则窗口会开在别的窗口后面
        if (_settings is null)
        {
            _settings = new SettingsWindow(_config) { Fits = Fits, FitsAt = FitsAt };
            _settings.Preview += Apply;
            _settings.Closed += (_, _) => _settings = null;
            _settings.Show();
            ShowPlaces();
        }
        _settings.Show(); // 可能正藏着等 Home Assistant 连接
        _settings.Activate();
    }

    // ---- 拖动换顺序 ----

    Cell? _dragCell;
    bool _dragHome; // 开始拖动时显示在右侧（可能是借来的）
    double _dragFrom;
    internal bool _dragMoved;

    void OnDragStart(object sender, MouseButtonEventArgs e)
    {
        _dragFrom = e.GetPosition(_panel).X;
        _dragCell = _panel.Children.Cast<Cell>().FirstOrDefault(c => c.IsAncestorOf((DependencyObject)e.OriginalSource));
        _dragMoved = false;
        _dragHome = _dragCell is not null && _panel.Visible(true).Contains(_dragCell);
        if (_dragCell is not null) _panel.CaptureMouse();
    }

    void OnDragMove(object sender, MouseEventArgs e)
    {
        if (_dragCell is null) return;
        var x = e.GetPosition(_panel).X;
        if (!_dragMoved && Math.Abs(x - _dragFrom) < SystemParameters.MinimumHorizontalDragDistance) return;
        _dragMoved = true;
        _dragCell.Dragged = true;

        DragTo(_dragCell, x);
    }

    /// <summary>把一格拖到坐标 x。过了图标区的中点就换到另一侧，那一侧放不下时留在原来一侧。</summary>
    internal void DragTo(Cell cell, double x)
    {
        _panel.UpdateLayout(); // 鼠标动得快时，上一次挪动还没排版
        var right = x > (_panel.Room(false) + _panel.ActualWidth - _panel.Room(true)) / 2;
        // 回到原来那一侧总是可以的：那边原先放不下的格子可能已经补上了它的空位
        bool Settled() => right == cell.Right && _panel.Visible(right).Contains(cell);
        var blocked = !Settled() && right != _dragHome && !_panel.Fits(cell, right);
        _panel.Cursor = blocked ? Cursors.No : null;
        if (blocked) right = !right;
        if (!Settled())
        {
            Place(cell, right, 0); // 先放最前，保证看得见；下面再按坐标往后挪
            _panel.UpdateLayout();
        }

        var cells = _panel.Visible(right);
        var widths = cells.Select(c => c.DesiredSize.Width).ToList();
        var from = cells.IndexOf(cell);
        if (from < 0) return;
        var to = DragOrder.IndexAt(widths, from, right ? x - (_panel.ActualWidth - widths.Sum()) : x);
        if (to == from) return;
        // 显示的顺序里夹着借来的格子，换算成在自己这一侧里排第几
        int Own(int count) => cells.Where(c => c != cell).Take(count).Count(c => c.Right == right);
        if (Own(to) != Own(from)) Place(cell, right, Own(to));
    }

    void Place(Cell cell, bool right, int index)
    {
        _panel.Children.Remove(cell);
        cell.Right = right;
        var others = _panel.Side(right).ToList();
        _panel.Children.Insert(index < others.Count ? _panel.Children.IndexOf(others[index]) : _panel.Children.Count, cell);
        _panel.Replan();
    }

    void OnDragEnd()
    {
        if (_dragCell is null) return;
        _dragCell.Dragged = false;
        _dragCell = null;
        _panel.Cursor = null;
        if (!_dragMoved) return;
        var items = _panel.Side(false).Concat(_panel.Side(true)).Select(c => new Item { Id = c.Item.Id, Label = c.Item.Label, Right = c.Right }).ToList();
        if (_settings is not null) { _settings.SetOrder(items); return; } // 设置窗口开着时由它保存，免得两边互相覆盖
        _config.Items = items;
        _config.Save();
    }

    // ---- 位置 ----

    internal void Reposition()
    {
        if (_closed) return; // 退出时窗口一关，前台就会切换，回调还会再来一次
        var tray = Native.FindWindow("Shell_TrayWnd", null);
        Native.GetWindowRect(tray, out var bar);
        var monitor = Native.MonitorOf(tray);
        // 有全屏程序时系统会取消任务栏的置顶；竖向或已自动隐藏的任务栏也没有位置可放
        var free = _free;
        var show = tray != 0 && free is not null
            && (Native.GetWindowLongPtr(tray, Native.GWL_EXSTYLE) & Native.WS_EX_TOPMOST) != 0
            && bar.Width > bar.Height
            && bar.Top < monitor.Bottom - 8 && bar.Bottom > monitor.Top + 8;
        if (!show) { Visibility = Visibility.Hidden; return; }

        // 一个窗口从左侧空白铺到托盘。中间盖着任务栏图标的部分完全透明，系统会把鼠标直接交给下面的任务栏
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var gap = (int)(8 * scale);
        var left = Math.Max(bar.Left, free!.Left) + gap;
        var right = Math.Min(bar.Right, free.Right) - gap;
        Width = Math.Max(1, (right - left) / scale);
        _panel.SetRoom(Math.Max(0, (free.Start - gap - left) / scale), Math.Max(0, (right - free.Icons - gap) / scale));
        _add.HorizontalAlignment = _panel.Room(false) < _add.Width ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        Height = bar.Height / scale;
        Visibility = Visibility.Visible;
        StickTo(tray, _hwnd, ref _owner, left, bar.Top);
    }

    /// <summary>
    /// 放到任务栏上层。打开搜索或开始菜单时，系统会把任务栏提到普通置顶窗口够不着的层级，只有归它所有的窗口会跟着上去。
    /// explorer 重启后任务栏是新的，要重新认。认过没有要自己记：任务栏升上去以后，系统会说没有主人，这时再认一次反而会断开。
    /// </summary>
    internal static void StickTo(nint tray, nint hwnd, ref nint owner, int left, int top)
    {
        if (owner != tray && Native.SetOwner(hwnd, tray)) owner = tray;
        Native.GetWindowRect(hwnd, out var me);
        if (me.Left != left || me.Top != top || Native.IsAbove(tray, hwnd))
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, left, top, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
    }

    /// <summary>点任务栏时，系统要等归它所有的窗口答话。所以界面一秒没反应就先脱离，恢复后 Reposition 会重新认。</summary>
    internal static async Task WatchHang(Dispatcher ui, Action stuck)
    {
        while (!ui.HasShutdownStarted)
        {
            var alive = ui.InvokeAsync(() => { }, DispatcherPriority.Send).Task;
            if (await Task.WhenAny(alive, Task.Delay(1000)) != alive)
            {
                stuck();
                await alive;
            }
            await Task.Delay(500);
        }
    }

    /// <summary>用 UI 自动化读任务栏上所有按钮的位置，算出两段空白。跨进程调用，放后台线程。</summary>
    async Task TrackFreeArea()
    {
        var request = new CacheRequest(); // 一次把要用的属性都取回来，不用每个按钮再问一遍
        request.Add(AutomationElement.AutomationIdProperty);
        request.Add(AutomationElement.ClassNameProperty);
        request.Add(AutomationElement.BoundingRectangleProperty);
        while (true)
        {
            try
            {
                var tray = Native.FindWindow("Shell_TrayWnd", null);
                Native.GetWindowRect(tray, out var bar);
                var root = AutomationElement.FromHandle(tray);
                AutomationElementCollection found;
                using (request.Activate())
                    found = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                _free = FreeArea.From(bar, [.. found.Cast<AutomationElement>().Select(b => b.Cached)
                    .Where(b => !b.BoundingRectangle.IsEmpty).Select(b => (b.AutomationId, b.ClassName, b.BoundingRectangle))]) ?? _free;
            }
            catch (Exception) { } // explorer 重启等情况会抛各种 COM 异常；保留旧边界，3 秒后重试
            await Task.Delay(3000);
        }
    }

    internal sealed class Cell(Item item) : Border
    {
        public Item Item => item;
        public bool Right = item.Right; // 拖动时先改这里，松手才写进配置
        public bool Clickable { get; init; }
        bool _on, _dragged;
        public bool On { get => _on; set { if (_on != value) { _on = value; InvalidateVisual(); } } }
        public bool Dragged { get => _dragged; set { _dragged = value; InvalidateVisual(); } }

        /// <summary>整格的底色几乎透明、只为接住鼠标；看得见的这层上下留边，像任务栏自己的按钮。</summary>
        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            var strength = (On ? 45 : 0) + (Dragged ? 70 : Clickable && IsMouseOver ? 30 : 0);
            if (strength > 0) dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb((byte)strength, 128, 128, 128)), null, new(1, 4, Math.Max(0, ActualWidth - 2), Math.Max(0, ActualHeight - 8)), 4, 4);
        }
    }

    /// <summary>
    /// 左侧的格子从左端排起，右侧的整体靠右端。放不下的格子借另一侧的空位（排在靠图标的那一头），
    /// 两侧都放不下才整格不显示，避免盖住任务栏图标。
    /// </summary>
    internal sealed class SidesPanel : Panel
    {
        double _left = double.PositiveInfinity, _right = double.PositiveInfinity; // 量到空位之前不限
        List<Cell> _onLeft = [], _onRight = []; // 现在各侧看得见的，按显示顺序
        bool _sticky = true;

        /// <summary>两侧都放不下而没显示的格子。</summary>
        public HashSet<Cell> Hidden { get; private set; } = [];
        /// <summary>显示在另一侧的格子。</summary>
        public HashSet<Cell> Borrowed { get; private set; } = [];
        /// <summary>两侧各还放得下几个普通的格子。</summary>
        public (int Left, int Right) Free { get; private set; }
        public double SlotWidth { get; set; } = double.PositiveInfinity;
        /// <summary>上面三个有变化。</summary>
        public event Action? PlacesChanged;

        public void SetRoom(double left, double right)
        {
            if ((left, right) == (_left, _right)) return;
            (_left, _right) = (left, right);
            InvalidateArrange();
        }

        /// <summary>用户动过顺序：下一次按新顺序从头排，不管哪些是已经借出去的。</summary>
        public void Replan()
        {
            _sticky = false;
            InvalidateArrange();
        }

        public double Room(bool right) => right ? _right : _left;
        public IEnumerable<Cell> Side(bool right) => InternalChildren.Cast<Cell>().Where(c => c.Right == right);
        public List<Cell> Visible(bool right) => right ? _onRight : _onLeft;

        /// <summary>按给定的顺序和左右侧排一遍，返回各侧看得见的格子和放不下的格子。</summary>
        /// <param name="sticky">已经借出去的要宽裕一些才回来，否则数值宽度一变就来回跳。</param>
        (List<Cell> Left, List<Cell> Right, HashSet<Cell> Hidden) Plan(IEnumerable<(Cell Cell, bool Right)> cells, bool sticky)
        {
            List<Cell>[] own = [[], []], borrowed = [[], []];
            double[] free = [_left + 0.5, _right + 0.5];
            List<(Cell Cell, int Side)> rest = [];
            foreach (var (cell, right) in cells)
            {
                var (side, width) = (right ? 1 : 0, cell.DesiredSize.Width);
                if (width + (sticky && Borrowed.Contains(cell) ? 24 : 0) > free[side]) { rest.Add((cell, 1 - side)); continue; }
                free[side] -= width;
                own[side].Add(cell);
            }
            HashSet<Cell> hidden = [];
            foreach (var (cell, side) in rest)
            {
                if (cell.DesiredSize.Width > free[side]) { hidden.Add(cell); continue; }
                free[side] -= cell.DesiredSize.Width;
                borrowed[side].Add(cell);
            }
            return ([.. own[0], .. borrowed[0]], [.. borrowed[1], .. own[1]], hidden);
        }

        /// <summary>把一格放到某一侧：它自己放得下，也不会把别的格子挤没。</summary>
        public bool Fits(Cell cell, bool right)
        {
            var plan = Plan(InternalChildren.Cast<Cell>().Where(c => c != cell).Select(c => (c, c.Right)).Append((cell, right)), sticky: false);
            return (right ? plan.Right : plan.Left).Contains(cell) && plan.Hidden.IsSubsetOf(Hidden);
        }

        protected override Size MeasureOverride(Size available)
        {
            foreach (UIElement child in InternalChildren) child.Measure(new Size(double.PositiveInfinity, available.Height));
            return default; // 大小由窗口定
        }

        protected override Size ArrangeOverride(Size final)
        {
            (_onLeft, _onRight, var hidden) = Plan(InternalChildren.Cast<Cell>().Select(c => (c, c.Right)), _sticky);
            _sticky = true;
            HashSet<Cell> borrowed = [.. _onLeft.Where(c => c.Right), .. _onRight.Where(c => !c.Right)];
            var free = (Count(false), Count(true));
            var changed = !hidden.SetEquals(Hidden) || !borrowed.SetEquals(Borrowed) || free != Free;
            (Hidden, Borrowed, Free) = (hidden, borrowed, free);

            Place(_onLeft, 0);
            Place(_onRight, final.Width - _onRight.Sum(c => c.DesiredSize.Width));
            foreach (var cell in hidden) { cell.Arrange(new Rect()); cell.Opacity = 0; }
            if (changed) PlacesChanged?.Invoke();
            return final;

            int Count(bool right) => double.IsFinite(Room(right)) ? (int)Math.Max(0, (Room(right) + 0.5 - Visible(right).Sum(c => c.DesiredSize.Width)) / SlotWidth) : 0;
            void Place(List<Cell> cells, double x)
            {
                foreach (var cell in cells)
                {
                    cell.Arrange(new Rect(x, 0, cell.DesiredSize.Width, final.Height));
                    cell.Opacity = 1;
                    x += cell.DesiredSize.Width;
                }
            }
        }
    }

    /// <summary>任务栏上的两段空白，屏幕物理像素：Left 到 Start，Icons 到 Right。</summary>
    internal sealed record FreeArea(int Left, int Start, int Icons, int Right)
    {
        /// <summary>
        /// 由任务栏上所有按钮的位置算出；认不出“开始”或托盘时返回 null。
        /// 搜索刚弹出时，系统偶尔会把整个桌面的按钮都报上来，包括副屏任务栏的，所以只认 bar 里面的。
        /// </summary>
        public static FreeArea? From(Native.RECT bar, IEnumerable<(string Id, string Class, Rect Box)> found)
        {
            var buttons = found.Where(b => (b.Box.Left + b.Box.Right) / 2 is var x && (b.Box.Top + b.Box.Bottom) / 2 is var y
                && x > bar.Left && x < bar.Right && y > bar.Top && y < bar.Bottom).ToList();
            var tray = buttons.Where(b => b.Class.StartsWith("SystemTray.")).Select(b => b.Box.Left).DefaultIfEmpty(double.NaN).Min();
            var widgets = buttons.FirstOrDefault(b => b.Id == "WidgetsButton").Box; // 没有时宽度为 0
            var icons = buttons.Where(b => !b.Class.StartsWith("SystemTray.") && b.Id != "WidgetsButton").ToList();
            var start = icons.FirstOrDefault(b => b.Id == "StartButton").Box;
            if (double.IsNaN(tray) || start.Width == 0) return null;

            var iconsEnd = icons.Max(b => b.Box.Right);
            // 任务栏图标靠左时，“小组件”会跑到右边去
            var left = widgets.Width > 0 && widgets.Right <= start.Left ? widgets.Right : 0;
            var right = widgets.Width > 0 && widgets.Left >= iconsEnd ? widgets.Left : tray;
            return new((int)left, (int)start.Left, (int)iconsEnd, (int)right);
        }
    }
}
