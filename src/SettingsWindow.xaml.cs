using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

namespace TaskbarInfo;

/// <summary>和 Windows 11 的“设置”一样，改动立即生效并保存，没有“保存”和“取消”。</summary>
public partial class SettingsWindow : Window
{
    internal abstract class Observable : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        protected void Changed(string? name = null) => PropertyChanged?.Invoke(this, new(name)); // null 表示全部属性
    }

    /// <summary>“内容”页里的一个分类。分类和选项平铺在同一个列表里，用 WPF 自带的分组会让长列表失去虚拟化。</summary>
    internal sealed class Section(SettingsWindow owner, string name, List<Choice> choices, bool expanded) : Observable
    {
        public string Name => name;
        public string Icon => name switch
        {
            "CPU" => "\uE950", "显卡" => "\uF211", "内存" => "\uE964", "网络" => "\uE774", "硬盘" => "\uEDA2", "时间" => "\uE917",
            "系统" => "\uE770", "蓝牙电量" => "\uE702", "传感器" => "\uE9CA", "开关" => "\uE7E8", _ => "\uE80F",
        };
        /// <summary>已经打开的那几项。</summary>
        public string Summary => string.Join("、", choices.Where(c => c.Selected).Select(c => c.Title));
        public List<Choice> Choices => choices;
        bool _expanded = expanded;
        public bool Expanded { get => _expanded; set { _expanded = value; owner.Expand(this); } }
        public void Refresh() => Changed(nameof(Summary));
        public override string ToString() => name; // 讲述人读的就是它，下面几个也是
    }

    internal sealed class Choice(SettingsWindow owner, string id, string group, string name, string detail, string value) : Observable
    {
        public string Id => id;
        public string Group => group;
        public string Name => name;
        public string Detail => detail;
        /// <summary>在“CPU”分类下面，“CPU 温度”只写“温度”。</summary>
        public string Title => name.StartsWith(group) && name[group.Length..].TrimStart() is { Length: > 1 } rest && !char.IsDigit(rest[0]) ? rest : name;
        public bool Last { get; set; }
        string _value = value, _note = "";
        public string Value { get => _value; set { _value = value; Changed(nameof(Value)); Changed(nameof(Current)); } }
        /// <summary>“内容”页右边就是“显不显示”的开关，旁边再写一个“开”会看错，所以开关类的不写。</summary>
        public string Current => group.EndsWith("开关") ? "" : Value;
        /// <summary>第二行小字：平时是说明，刚操作完是结果。</summary>
        public string Line => _note == "" ? detail : _note;
        public bool Refused { get; private set; }
        public bool Selected
        {
            get => owner.Find(id) is not null;
            set
            {
                if (value == Selected) return;
                if (value) owner.Add(this); else owner.Remove(this);
            }
        }
        public void Note(string text, bool refused) { (_note, Refused) = (text, refused); Changed(); }
        public void Refresh() => Changed(nameof(Selected));
        public override string ToString() => name;
    }

    /// <summary>“位置”页里的“左侧”“右侧”标题。</summary>
    internal sealed class Side(string name) : Observable
    {
        public string Name => name;
        int _count;
        /// <summary>这一侧一共有几个位置。</summary>
        public int Count { get => _count; set { _count = value; Changed(nameof(Count)); } }
        /// <summary>还空着的位置。</summary>
        public List<Empty> Free { get; } = [];
        bool _full;
        public bool Full { get => _full; set { _full = value; Changed(nameof(Full)); } }
        public override string ToString() => name;
    }

    /// <summary>“位置”页里的一行。</summary>
    internal abstract class Slot : Observable
    {
        string _number = "";
        public string Number { get => _number; set { _number = value; Changed(nameof(Number)); } }
    }

    internal sealed class Empty(bool right) : Slot
    {
        public bool Right => right;
        public override string ToString() => "空";
    }

    /// <summary>放了东西的位置。Item.Right 是它自己在哪一侧，那一侧放不下时可能暂时显示在另一侧。</summary>
    internal sealed class Row(SettingsWindow owner, Item item) : Slot
    {
        public Item Item => item;
        public string Label { get => item.Label; set { item.Label = value; Changed(nameof(Label)); owner.QueuePreview(); } }
        bool _hidden, _borrowed, _editing;
        /// <summary>任务栏上放不下，没有显示。</summary>
        public bool Hidden { get => _hidden; set { _hidden = value; Changed(nameof(Hidden)); } }
        /// <summary>自己那一侧放不下，暂时显示在另一侧。</summary>
        public bool Borrowed { get => _borrowed; set { _borrowed = value; Changed(nameof(Borrowed)); } }
        public bool OnRight => item.Right != _borrowed;
        public bool Editing { get => _editing; set { _editing = value; Changed(nameof(Editing)); owner.UpdatePlaces(); } }
        public override string ToString() => Label;
    }

    sealed record FontChoice(string Source, string Name, FontFamily Family);
    sealed record Swatch(string Name, string Hex, Brush Brush);

    static readonly Swatch[] Palette =
    [
        new("自动", "", new LinearGradientBrush([new(Colors.White, 0.5), new(Color.FromRgb(0x1B, 0x1B, 0x1B), 0.5)], 45)),
        .. new[]
        {
            ("白", "#FFFFFF"), ("黑", "#1B1B1B"), ("灰", "#808080"), ("红", "#E5484D"), ("橙", "#F76B15"), ("黄", "#FFC53D"),
            ("绿", "#30A46C"), ("青", "#12A594"), ("蓝", "#0091FF"), ("紫", "#8E4EC6"), ("粉", "#E93D82"),
        }.Select(c => new Swatch(c.Item1, c.Item2, new SolidColorBrush(BarWindow.ParseColor(c.Item2)!.Value))),
    ];

    readonly List<Choice> _choices = [];
    ObservableCollection<object> _listed = []; // “内容”页现在列出来的 Section 和 Choice
    readonly HashSet<string> _expanded = ["CPU"];
    List<Row> _rows; // 两侧混在一起，只有同一侧之间的先后有意义
    // 照任务栏上现在的样子把 Side、Row、Empty 平铺在一个列表里，由 Arrange 生成。这样跨侧拖动和普通排序是一回事
    readonly ObservableCollection<object> _shown = [];
    readonly Side _leftSide = new("左侧"), _rightSide = new("右侧");
    string _haUrl, _haToken; // 连接成功过的地址和令牌
    string _font, _labelColor = "", _valueColor = ""; // 颜色只在输入框里是完整的写法时才更新
    readonly bool _ready;
    bool _previewQueued;

    /// <summary>任何改动都会触发，参数是新的完整配置。</summary>
    public event Action<Config>? Preview;
    /// <summary>由任务栏窗口提供：某一项（和它现在的数值）放到某一侧（true 为右）放不放得下。</summary>
    internal Func<Item, string, bool, bool> Fits { get; init; } = (_, _, _) => true;
    /// <summary>同上，但不动其他项目，只换掉最后一个参数指的那一项（空字符串表示放在空位上）。</summary>
    internal Func<Item, string, bool, string, bool> FitsAt { get; init; } = (_, _, _, _) => true;

    public SettingsWindow(Config config)
    {
        InitializeComponent();
        _rows = [.. config.Items.Select(i => new Row(this, new() { Id = i.Id, Label = i.Label, Right = i.Right }))];
        Arrange();
        ShowClear();
        (_haUrl, _haToken) = (config.HaUrl, config.HaTokenEncrypted);
        _font = config.Look.Font;

        Url.Text = _haUrl;
        OnTokenTyped(null, null);

        Shown.ItemsSource = _shown;
        _noteTimer.Tick += (_, _) => ClearNote();
        _saveTimer.Tick += (_, _) => { if (Current().Save(tries: 1)) _saveTimer.Stop(); }; // 没存上就过一会儿再试

        WeightBox.ItemsSource = new Dictionary<string, int> { ["细"] = 300, ["常规"] = 400, ["半粗"] = 600, ["粗"] = 700, ["特粗"] = 900 };
        LabelSwatches.ItemsSource = ValueSwatches.ItemsSource = Palette;
        ShowLook(config.Look);
        Loaded += OnLoaded;
        _ready = true;
    }

    async void OnLoaded(object sender, RoutedEventArgs e)
    {
        LoadFonts();
        var metrics = await Task.Run(Metrics.Catalog);
        _choices.InsertRange(0, metrics.Select(m => new Choice(this, m.Id, m.Group, m.Name, m.Detail, "")));
        ShowChoices();
        if (_haUrl != "") _ = LoadEntities(_haUrl, _haToken);

        // 填上当前数值方便挑选；速率类要读两次才有值。会访问外网的不预读
        var byId = _choices.DistinctBy(c => c.Id).ToDictionary(c => c.Id);
        for (var pass = 0; pass < 2; pass++)
        {
            await Task.WhenAll(metrics.Where(m => !m.External && byId[m.Id].Value == "").Select(async m =>
            {
                try { byId[m.Id].Value = await Task.Run(m.Read) ?? ""; }
                catch (Exception) { } // 读不到就留空
            }));
            await Task.Delay(1200);
        }
    }

    // ---- 生效和保存 ----

    readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) }; // 拖滑块时不必每一格都写盘

    Config Current() => new()
    {
        HaUrl = _haUrl,
        HaTokenEncrypted = _haToken,
        Items = [.. _rows.OrderBy(r => r.Item.Right).Select(r => new Item { Id = r.Item.Id, Label = r.Label, Right = r.Item.Right })],
        Look = new()
        {
            Font = _font,
            LabelSize = LabelSize.Value,
            ValueSize = ValueSize.Value,
            ValueWeight = WeightBox.SelectedValue is int w ? w : 600,
            LabelColor = _labelColor,
            ValueColor = _valueColor,
        },
    };

    void QueuePreview()
    {
        if (!_ready || _previewQueued) return;
        _previewQueued = true;
        Dispatcher.BeginInvoke(FlushPreview, DispatcherPriority.Background);
    }

    void FlushPreview()
    {
        if (!_previewQueued) return;
        _previewQueued = false;
        if (!IsLoaded) return;
        Preview?.Invoke(Current());
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        FlushPreview();
        if (_saveTimer.IsEnabled) Current().Save();
        _saveTimer.Stop();
        if (!_connecting) return;
        e.Cancel = true; // 先藏起来，连上并存好再真正关掉
        Hide();
    }

    // ---- Home Assistant ----

    void OnTokenTyped(object? sender, RoutedEventArgs? e) =>
        TokenHint.Visibility = _haToken != "" && Token.Password == "" ? Visibility.Visible : Visibility.Collapsed;

    bool _connecting; // 用户点了“连接”还没有结果

    /// <summary>连上了才换掉原来的地址和令牌，填错不会弄坏正在用的。</summary>
    async void OnConnect(object sender, RoutedEventArgs e)
    {
        var (url, token) = (Url.Text.Trim(), _haToken);
        if (Token.Password.Trim() is { Length: > 0 } typed)
        {
            var config = new Config();
            config.SetToken(typed);
            token = config.HaTokenEncrypted;
        }
        if (url == "") // 不用了
        {
            ShowEntities([]);
            Status.Text = "";
        }
        else
        {
            _connecting = true;
            var connected = await LoadEntities(url, token);
            _connecting = false;
            if (!connected) { Show(); return; } // 等结果时关了窗，就再出来说一声没连上
        }
        (_haUrl, _haToken) = (url, token);
        Token.Clear();
        OnTokenTyped(null, null);
        QueuePreview();
        if (!IsVisible) Close();
    }

    async Task<bool> LoadEntities(string url, string token)
    {
        Connect.IsEnabled = false;
        Status.Text = "正在连接";
        try
        {
            var entities = await HomeAssistant.GetAllAsync(url, new Config { HaTokenEncrypted = token }.GetToken());
            ShowEntities(entities);
            Status.Text = $"已连接，{entities.Count} 个实体";
            return true;
        }
        catch (UriFormatException) { Status.Text = "地址要以 http:// 或 https:// 开头"; }
        catch (OperationCanceledException) { Status.Text = "连接超时"; }
        catch (Exception ex) when (HomeAssistant.IsExpected(ex)) { Status.Text = "连接失败：" + ex.Message; }
        finally { Connect.IsEnabled = true; }
        return false;
    }

    // ---- 内容 ----

    internal void ShowEntities(IEnumerable<Entity> entities)
    {
        _choices.RemoveAll(c => !c.Id.StartsWith('@'));
        _choices.AddRange(entities.OrderByDescending(x => HomeAssistant.CanPress(x.Id)).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(x => new Choice(this, x.Id, HomeAssistant.CanPress(x.Id) ? "Home Assistant 开关" : "Home Assistant", x.Name, x.Id, x.Display)));
        ShowChoices();
    }

    void ShowChoices()
    {
        var search = Search.Text.Trim();
        _listed = [];
        foreach (var group in Matching(search))
        {
            var section = new Section(this, group.Key, [.. group], search != "" || _expanded.Contains(group.Key));
            foreach (var choice in section.Choices) choice.Last = choice == section.Choices[^1];
            _listed.Add(section);
            if (section.Expanded) foreach (var choice in section.Choices) _listed.Add(choice);
        }
        Choices.ItemsSource = _listed;
        if (Picker.IsOpen) ShowPicks();
    }

    IEnumerable<IGrouping<string, Choice>> Matching(string search) => _choices
        .Where(c => new[] { c.Name, c.Group, c.Id, c.Detail }.Any(t => t.Contains(search, StringComparison.OrdinalIgnoreCase)))
        .GroupBy(c => c.Group);

    void Expand(Section section)
    {
        if (Search.Text.Trim() == "") // 搜索时全部展开，不影响平时哪些是展开的
        {
            if (section.Expanded) _expanded.Add(section.Name); else _expanded.Remove(section.Name);
        }
        var at = _listed.IndexOf(section) + 1;
        foreach (var choice in section.Choices)
            if (section.Expanded) _listed.Insert(at++, choice); else _listed.RemoveAt(at);
    }

    void OnSearch(object sender, TextChangedEventArgs e) => ShowChoices();

    Row? Find(string id) => _rows.FirstOrDefault(r => r.Item.Id == id);
    List<Row> On(bool right) => [.. _rows.Where(r => r.Item.Right == right)];

    /// <summary>项目增减，或者只是挪了位置之后。</summary>
    void ItemsChanged(bool moved = false)
    {
        _cleared = null;
        ShowClear();
        Arrange();
        if (!moved)
        {
            foreach (var choice in _choices) choice.Refresh();
            foreach (var section in _listed.OfType<Section>()) section.Refresh();
        }
        QueuePreview();
    }

    readonly Dictionary<string, (string Label, int At, bool Right)> _removed = []; // 关掉又打开时，名称和位置照旧

    void Remember(Row row) => _removed[row.Item.Id] = (row.Label, On(row.Item.Right).IndexOf(row), row.Item.Right);

    void Remove(Row row)
    {
        Remember(row);
        _rows.Remove(row);
        ItemsChanged();
    }

    Row NewRow(Choice choice, bool right) => new(this, new()
    {
        Id = choice.Id, Right = right, Label = _removed.TryGetValue(choice.Id, out var old) ? old.Label : choice.Name,
    });

    /// <summary>打开一项：先放左侧，左侧满了放右侧，都满了就不加。</summary>
    void Add(Choice choice)
    {
        ClearNote();
        FlushPreview(); // 连着开几项时，先让任务栏放好前一项再量
        bool Fit(bool right) => Fits(NewRow(choice, right).Item, choice.Value, right);
        if (_removed.TryGetValue(choice.Id, out var old) && Fit(old.Right))
        {
            var side = On(old.Right);
            _rows.Insert(old.At < side.Count ? _rows.IndexOf(side[old.At]) : _rows.Count, NewRow(choice, old.Right));
        }
        else if (Fit(false)) _rows.Add(NewRow(choice, false));
        else if (Fit(true))
        {
            _rows.Add(NewRow(choice, true));
            Note(() => choice.Note("左侧满了，已放到右侧", false), () => choice.Note("", false));
        }
        else
        {
            Note(() => choice.Note("放不下了，请先关掉一项或调小字号", true), () => choice.Note("", false));
            return;
        }
        ItemsChanged();
    }

    void Remove(Choice choice)
    {
        ClearNote();
        Remove(Find(choice.Id)!);
    }

    // ---- 刚才那一下的结果，写在操作的地方，8 秒后消失 ----

    readonly DispatcherTimer _noteTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    Action? _clearNote;

    void Note(Action show, Action clear)
    {
        ClearNote();
        show();
        _clearNote = clear;
        _noteTimer.Start();
    }

    void ClearNote()
    {
        _noteTimer.Stop();
        _clearNote?.Invoke();
        _clearNote = null;
    }

    // ---- 位置 ----

    (IReadOnlyCollection<string> Hidden, IReadOnlyCollection<string> Borrowed, int Left, int Right) _places = ([], [], 0, 0);

    /// <summary>哪些项目两侧都放不下而没显示，哪些暂时显示在另一侧，两侧各还放得下几个。</summary>
    public void ShowPlaces(IReadOnlyCollection<string> hidden, IReadOnlyCollection<string> borrowed, int freeLeft, int freeRight)
    {
        _places = (hidden, borrowed, freeLeft, freeRight);
        UpdatePlaces();
    }

    void UpdatePlaces()
    {
        // 正在拖的行会从鼠标下面跑开，正在改名的输入框会关掉，所以等操作完再更新
        if (_dragRow is not null || _rows.Any(r => r.Editing)) return;
        foreach (var row in _rows) (row.Hidden, row.Borrowed) = (_places.Hidden.Contains(row.Item.Id), _places.Borrowed.Contains(row.Item.Id));
        foreach (var (side, free) in new[] { (_leftSide, _places.Left), (_rightSide, _places.Right) })
        {
            while (side.Free.Count < free) side.Free.Add(new(side == _rightSide));
            side.Free.RemoveRange(free, side.Free.Count - free);
        }
        Arrange();
        var count = _rows.Count(r => r.Hidden);
        Tabs.Tag = count == 0 ? "" : $"{count} 项放不下";
    }

    /// <summary>更新列表：每一侧先是任务栏上看得见的，再是空位，放不下的在最后、不算位置。</summary>
    void Arrange()
    {
        List<object> order = [];
        foreach (var side in new[] { _leftSide, _rightSide })
        {
            var right = side == _rightSide;
            var own = On(right).Where(r => !r.Borrowed).ToLookup(r => r.Hidden);
            var borrowed = On(!right).Where(r => r.Borrowed);
            List<Slot> slots = [.. right ? borrowed.Concat(own[false]) : own[false].Concat(borrowed), .. side.Free];
            for (var i = 0; i < slots.Count; i++) slots[i].Number = $"{i + 1}";
            foreach (var row in own[true]) row.Number = "";
            side.Count = slots.Count;
            order.AddRange([side, .. slots, .. own[true]]);
        }
        foreach (var gone in _shown.Except(order).ToList()) _shown.Remove(gone);
        for (var i = 0; i < order.Count; i++)
        {
            var at = _shown.IndexOf(order[i]);
            if (at < 0) _shown.Insert(i, order[i]);
            else if (at != i) _shown.Move(at, i);
        }
    }

    /// <summary>
    /// 用户按位置改了某一侧：看得见的就按看到的顺序定下来，借来的也在这一侧住下。
    /// 自己是这一侧、现在却不在这里的（借出去的、放不下的）排到最后，否则一有空位就插队，把看得见的挤走。
    /// </summary>
    void Settle(bool right)
    {
        var own = On(right).ToLookup(r => !r.Hidden && !r.Borrowed);
        var borrowed = On(!right).Where(r => r.Borrowed).ToList();
        foreach (var row in borrowed) (row.Item.Right, row.Borrowed) = (right, false);
        _rows = [.. On(!right), .. right ? borrowed.Concat(own[true]) : own[true].Concat(borrowed), .. own[false].OrderBy(r => r.Hidden)];
    }

    /// <summary>放到某一侧看得见的第 index 个，从 0 数，不算它自己。</summary>
    void Insert(Row row, bool right, int index)
    {
        _rows.Remove(row);
        Settle(right);
        var side = On(right).Where(r => !r.Hidden && !r.Borrowed).ToList();
        index = Math.Min(index, side.Count);
        _rows.Insert(index == 0 ? 0 : _rows.IndexOf(side[index - 1]) + 1, row);
        (row.Item.Right, row.Borrowed, row.Hidden) = (right, false, false);
    }

    void Place(Row row, bool right, int index)
    {
        Insert(row, right, index);
        ItemsChanged(moved: true);
    }

    /// <summary>把选中的内容放到一个位置上：空位就加在这一侧最后，否则换掉原来的。放不下就不动，返回 false。</summary>
    internal bool Pick(Slot slot, Choice choice)
    {
        ClearNote();
        FlushPreview();
        var old = slot as Row;
        var row = NewRow(choice, old?.OnRight ?? ((Empty)slot).Right);
        if (!FitsAt(row.Item, choice.Value, row.Item.Right, old?.Item.Id ?? ""))
        {
            Note(() => choice.Note("放不下", true), () => choice.Note("", false));
            return false;
        }
        if (old is not null) Remember(old);
        if (old is { Hidden: false })
        {
            Settle(row.Item.Right);
            _rows[_rows.IndexOf(old)] = row;
        }
        else
        {
            if (old is not null) _rows.Remove(old);
            Insert(row, row.Item.Right, int.MaxValue);
        }
        ItemsChanged();
        return true;
    }

    internal bool CanSwitch(Row row) => FitsAt(row.Item, "", !row.OnRight, "");
    internal void Switch(Row row) => Place(row, !row.OnRight, int.MaxValue);

    // ---- 选内容的弹出列表 ----

    Slot? _slot; // 正在给哪个位置选

    internal void OnPickSlot(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        _slot = (Slot)button.DataContext;
        PickerSearch.Text = "";
        ShowPicks();
        Picker.PlacementTarget = _slot is Row ? (UIElement)VisualTreeHelper.GetParent(button) : button;
        Picker.IsOpen = true;
        Dispatcher.BeginInvoke(PickerSearch.Focus, DispatcherPriority.Input);
    }

    void OnPickerSearch(object sender, TextChangedEventArgs e) => ShowPicks();

    /// <summary>已经显示着的不再列出来。</summary>
    void ShowPicks()
    {
        var search = PickerSearch.Text.Trim();
        List<object> picks = [];
        foreach (var group in Matching(search))
            if (group.Where(c => !c.Selected).ToList() is { Count: > 0 } free) picks.AddRange([group.Key, .. free]);
        Picks.ItemsSource = picks;
        if (search != "") Picks.SelectedItem = picks.OfType<Choice>().FirstOrDefault();
    }

    void OnPickerKey(object sender, KeyEventArgs e)
    {
        var step = e.Key switch { Key.Down => 1, Key.Up => -1, _ => 0 };
        if (step != 0)
        {
            var at = Picks.SelectedIndex + step;
            while (at >= 0 && at < Picks.Items.Count && Picks.Items[at] is not Choice) at += step; // 跳过分类名
            if (at >= 0 && at < Picks.Items.Count) Picks.ScrollIntoView(Picks.Items[Picks.SelectedIndex = at]);
        }
        else if (e.Key == Key.Enter) PickAndClose(Picks.SelectedItem as Choice);
        else if (e.Key == Key.Escape) Picker.IsOpen = false;
        else return;
        e.Handled = true;
    }

    void OnPickClick(object sender, MouseButtonEventArgs e) => PickAndClose(((FrameworkElement)sender).DataContext as Choice);

    void PickAndClose(Choice? choice)
    {
        if (choice is not null && Pick(_slot!, choice)) Picker.IsOpen = false;
    }

    // ---- 全部清除 ----

    List<Row>? _cleared; // 刚清除的，再改别的之前可以撤销

    void ShowClear()
    {
        Clear.Content = _cleared is null ? "全部清除" : "撤销";
        Clear.IsEnabled = _cleared is not null || _rows.Count > 0;
    }

    void OnClear(object sender, RoutedEventArgs e)
    {
        ClearNote();
        var undo = _cleared;
        var rows = _rows;
        foreach (var row in rows) Remember(row);
        _rows = undo ?? [];
        ItemsChanged();
        if (undo is not null) return;
        _cleared = rows;
        ShowClear();
    }

    void OnOverflowClick(object sender, MouseButtonEventArgs e) => Tabs.SelectedIndex = 1;

    /// <summary>在任务栏上直接拖动后，让列表跟上。</summary>
    public void SetOrder(IReadOnlyList<Item> items)
    {
        var order = items.Select(i => i.Id).ToList();
        _rows = [.. _rows.OrderBy(r => order.IndexOf(r.Item.Id))];
        foreach (var item in items)
            if (Find(item.Id) is { } row && row.Item.Right != item.Right) (row.Item.Right, row.Borrowed) = (item.Right, false);
        ItemsChanged(moved: true);
    }

    static Row RowOf(object sender) => (Row)((FrameworkElement)sender).DataContext;

    void OnMore(object sender, RoutedEventArgs e)
    {
        var (from, row) = ((FrameworkElement)sender, RowOf(sender));
        if (row.Editing && from is not Button) return; // 正在改名，右键是输入框自己的菜单
        var menu = new ContextMenu { PlacementTarget = from, Placement = from is Button ? PlacementMode.Bottom : PlacementMode.MousePoint };
        Add("重命名", true, () => row.Editing = true);
        Add(row.OnRight ? "移到左侧" : "移到右侧", CanSwitch(row), () => Switch(row));
        Add("移除", true, () => Remove(row));
        from.ContextMenu = menu; // 挂到控件上才会用窗口的主题
        menu.Closed += (_, _) => from.ContextMenu = null;
        menu.IsOpen = true;
        e.Handled = true;

        void Add(string text, bool enabled, Action click)
        {
            var item = new MenuItem { Header = text, IsEnabled = enabled };
            item.Click += (_, _) => click();
            menu.Items.Add(item);
        }
    }

    string _oldLabel = "";

    void OnRenameShown(object sender, DependencyPropertyChangedEventArgs e)
    {
        var box = (TextBox)sender;
        if (!box.IsVisible) return;
        _oldLabel = box.Text;
        Dispatcher.BeginInvoke(() => { box.Focus(); box.SelectAll(); }, DispatcherPriority.Input); // 等菜单关掉，否则焦点又被它还回去
    }

    void OnRenameDone(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is System.Windows.Controls.ContextMenu or MenuItem) return; // 右键粘贴，还没改完
        if (((FrameworkElement)sender).DataContext is Row row) row.Editing = false;
    }

    void OnRenameKey(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape)) return;
        var row = RowOf(sender);
        if (e.Key == Key.Escape) row.Label = _oldLabel;
        row.Editing = false;
        e.Handled = true;
    }

    internal Row? _dragRow;
    bool _dragHome; // 开始拖动时在右侧

    void OnRowDown(object sender, MouseButtonEventArgs e)
    {
        var row = RowOf(sender);
        if (row.Editing) return;
        e.Handled = true;
        if (e.ClickCount == 2) { row.Editing = true; return; }
        Keyboard.ClearFocus(); // 结束别的行的重命名
        _dragRow = row;
        _dragHome = row.OnRight;
        ShownArea.CaptureMouse();
    }

    void OnDragMove(object sender, MouseEventArgs e)
    {
        if (_dragRow is null) return;
        var first = Shown.ItemContainerGenerator.ContainerFromIndex(0);
        DragTo(_dragRow, e.GetPosition((IInputElement)VisualTreeHelper.GetParent(first)).Y, _dragHome);
    }

    /// <summary>把一行拖到列表里的高度 y。拖过“右侧”标题就是换到另一侧，那一侧放不下时停在标题前。</summary>
    internal void DragTo(Row row, double y, bool home)
    {
        Shown.UpdateLayout(); // 刚增减过空位，行可能还没生成
        var heights = _shown.Select(i => ((FrameworkElement)Shown.ItemContainerGenerator.ContainerFromItem(i)).DesiredSize.Height).ToList();
        var from = _shown.IndexOf(row);
        var to = DragOrder.IndexAt(heights, from, y);
        var others = _shown.Where(i => i != row).ToList();
        var header = others.IndexOf(_rightSide);
        var right = to > header;
        if (right != row.OnRight)
        {
            FlushPreview();
            if (right != home && !CanSwitch(row)) // 回到原来那一侧总是可以的
            {
                var side = right ? _rightSide : _leftSide;
                Note(() => side.Full = true, () => side.Full = false);
                right = !right;
                to = right ? header + 1 : header;
            }
        }
        Shown.SelectedItem = row; // 正在拖的这一行加深
        int Index(int at) => others.Take(at).Skip(right ? header : 0).OfType<Row>().Count(r => !r.Hidden);
        if (right == row.OnRight && Index(to) == Index(from)) return;
        Place(row, right, Index(to));
        Shown.UpdateLayout();
        Shown.SelectedItem = row;
        Shown.ScrollIntoView(row);
    }

    void OnDragEnd(object sender, MouseButtonEventArgs e) => ShownArea.ReleaseMouseCapture();

    internal void OnDragLost(object? sender, MouseEventArgs? e)
    {
        _dragRow = null;
        Shown.SelectedItem = null;
        UpdatePlaces();
    }

    // ---- 字体 ----

    async void LoadFonts()
    {
        var chinese = XmlLanguage.GetLanguage("zh-cn");
        var fonts = await Task.Run(() => Fonts.SystemFontFamilies
            .Select(f => new FontChoice(f.Source, f.FamilyNames.TryGetValue(chinese, out var name) ? name : f.Source, f))
            .OrderBy(f => f.Name, StringComparer.CurrentCulture).ToList());
        fonts.Insert(0, new("", "默认", new FontFamily("Segoe UI, Microsoft YaHei UI")));
        FontBox.ItemsSource = fonts;
        FontBox.SelectedItem = fonts.FirstOrDefault(f => f.Source == _font);
    }

    void ShowLook(Look look)
    {
        _font = look.Font;
        if (FontBox.ItemsSource is List<FontChoice> fonts) FontBox.SelectedItem = fonts.FirstOrDefault(f => f.Source == _font);
        LabelSize.Value = look.LabelSize;
        ValueSize.Value = look.ValueSize;
        WeightBox.SelectedValue = look.ValueWeight;
        LabelColor.Text = look.LabelColor;
        ValueColor.Text = look.ValueColor;
        OnColorText(LabelColor, null);
        OnColorText(ValueColor, null);
    }

    void OnResetLook(object sender, RoutedEventArgs e) => ShowLook(new Look());

    void OnLookChanged(object sender, RoutedEventArgs e)
    {
        if (sender == FontBox)
        {
            if (FontBox.SelectedItem is not FontChoice f || f.Source == _font) return; // 字体列表加载完时会选中当前字体
            _font = f.Source;
        }
        QueuePreview();
    }

    // 输入框是唯一的数据来源：点色块写进输入框，输入框再反过来决定哪个色块高亮
    void OnSwatch(object sender, SelectionChangedEventArgs e)
    {
        if (((ListBox)sender).SelectedItem is Swatch s) (sender == LabelSwatches ? LabelColor : ValueColor).Text = s.Hex;
    }

    void OnColorText(object sender, TextChangedEventArgs? e)
    {
        var list = sender == LabelColor ? LabelSwatches : ValueSwatches;
        var text = ((TextBox)sender).Text.Trim();
        list.SelectedItem = Palette.FirstOrDefault(s => s.Hex.Equals(text, StringComparison.OrdinalIgnoreCase));
        if (text != "" && BarWindow.ParseColor(text) is null) return; // 还没打完
        if (sender == LabelColor) _labelColor = text; else _valueColor = text;
        QueuePreview();
    }

    void OnColorDone(object sender, RoutedEventArgs e) => ((TextBox)sender).Text = sender == LabelColor ? _labelColor : _valueColor;
}
