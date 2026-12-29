using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace HallNative;

/// <summary>群聊大厅原生「互动」中心：投票、活动接龙、定时消息、置顶与要点小结。浅色圆角，走同一套 SQLite 与接口。</summary>
public sealed class ExtrasWindow : Window
{
    private readonly HallStore _store;
    private readonly string _groupId;
    private readonly Action _onChanged;
    private bool _changed;
    private int _pollMax = 1;

    private readonly TextBox _pollQuestion = Line("投票的问题，例如：周末去哪？");
    private readonly TextBox _pollOptions = Area("同意\n再看看", 110);
    private readonly ListBox _pollList = Lst(150);
    private readonly WrapPanel _voteOptions = new() { Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _pollStatus = Status();

    private readonly TextBox _eventTitle = Line("活动名称，例如：周末爬山");
    private readonly TextBox _eventPlace = Line("地点");
    private readonly TextBox _eventDate = Line("yyyy-MM-dd", DateTime.Today.ToString("yyyy-MM-dd"), 130);
    private readonly TextBox _eventTime = Line("HH:mm", DateTime.Now.AddHours(1).ToString("HH:mm"), 110);
    private readonly TextBox _eventCap = Line("0", "0", 80);
    private readonly TextBox _eventDesc = Area("", 70);
    private readonly ListBox _eventList = Lst(160);
    private readonly TextBlock _eventStatus = Status();

    private readonly TextBox _schedText = Area("", 90);
    private readonly TextBox _schedDate = Line("yyyy-MM-dd", DateTime.Today.ToString("yyyy-MM-dd"), 130);
    private readonly TextBox _schedTime = Line("HH:mm", DateTime.Now.AddMinutes(5).ToString("HH:mm"), 110);
    private readonly ListBox _schedList = Lst(180);
    private readonly TextBlock _schedStatus = Status();

    private readonly ListBox _pinList = Lst(190);
    private readonly TextBox _summaryBox = new() { IsReadOnly = true, Height = 210, Style = (Style)Application.Current.FindResource("AreaBox") };

    private readonly ContentControl _host = new();
    private readonly UIElement[] _pages;

    private static SolidColorBrush B(int rgb) => new(Color.FromRgb((byte)((rgb >> 16) & 255), (byte)((rgb >> 8) & 255), (byte)(rgb & 255)));
    private static TextBlock Heading(string s) => new() { Text = s, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = B(0x1D1D1F), Margin = new Thickness(0, 0, 0, 4) };
    private static TextBlock Hint(string s) => new() { Text = s, FontSize = 11.5, Foreground = B(0x86868B), Margin = new Thickness(0, 2, 0, 8), TextWrapping = TextWrapping.Wrap };
    private static TextBlock Status() => new() { FontSize = 12, Foreground = B(0x6E6E73), Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };

    private static TextBox Line(string hint, string text = "", double width = double.NaN)
    {
        var t = new TextBox { Style = (Style)Application.Current.FindResource("ModernTextBox"), Tag = hint, Text = text };
        if (!double.IsNaN(width)) t.Width = width;
        return t;
    }
    private static TextBox Area(string text, double height) => new() { Style = (Style)Application.Current.FindResource("AreaBox"), Height = height, Text = text };
    private static ListBox Lst(double height) => new() { Height = height, Style = (Style)Application.Current.FindResource("SoftList") };
    private static ListBoxItem Item(string text, object tag, Brush? fg = null)
    {
        var it = new ListBoxItem { Content = text, Tag = tag, Style = (Style)Application.Current.FindResource("SoftListItem") };
        if (fg != null) it.Foreground = fg;
        return it;
    }

    private static Button Flat(string text)
    {
        var b = new Button { Content = text, FontSize = 13, Padding = new Thickness(14, 8, 14, 8), Background = B(0xF2F2F7), Foreground = B(0x3A3A3C) };
        b.Style = (Style)Application.Current.FindResource("FlatBtn");
        return b;
    }
    private static Button Primary(string text)
    {
        var b = new Button { Content = text, FontSize = 13, Padding = new Thickness(16, 8, 16, 8) };
        b.Style = (Style)Application.Current.FindResource("AccentBtn");
        return b;
    }
    private static Border Card(UIElement child) => new()
    {
        Background = Brushes.White, BorderBrush = B(0xE6E6EB), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(16),
        Padding = new Thickness(14), Margin = new Thickness(0, 12, 0, 0), Child = child
    };
    private static StackPanel Page() => new() { Margin = new Thickness(4, 2, 10, 2) };
    private static StackPanel Row(params UIElement[] children)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var x in children) p.Children.Add(x);
        return p;
    }
    private static StackPanel Field(string label, FrameworkElement input, Thickness? margin = null)
    {
        var sp = new StackPanel { Margin = margin ?? new Thickness(0, 10, 0, 0) };
        sp.Children.Add(new TextBlock { Text = label, FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = B(0x3A3A3C), Margin = new Thickness(2, 0, 0, 6) });
        sp.Children.Add(input);
        return sp;
    }
    private static ScrollViewer Scroll(UIElement child) => new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = child };
    private static Border Space(double w) => new() { Width = w };

    public ExtrasWindow(HallStore store, string groupId, Action onChanged)
    {
        _store = store; _groupId = groupId; _onChanged = onChanged;
        Title = "群内互动";
        Width = 820; Height = 720;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI");

        _pages = new UIElement[] { BuildPollTab(), BuildEventTab(), BuildScheduleTab(), BuildPinTab() };

        var shell = new Border
        {
            Margin = new Thickness(18), Background = Brushes.White, CornerRadius = new CornerRadius(24),
            BorderBrush = B(0xE5E5EA), BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 36, ShadowDepth = 8, Opacity = 0.20, Color = Colors.Black }
        };
        var root = new Grid { Margin = new Thickness(26, 20, 26, 22) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var titleRow = new Grid { Margin = new Thickness(0, 0, 0, 16), Background = Brushes.Transparent };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        var titles = new StackPanel();
        titles.Children.Add(new TextBlock { Text = "群内互动", FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = B(0x1D1D1F) });
        titles.Children.Add(new TextBlock { Text = "投票 · 活动接龙 · 定时消息 · 置顶与小结", FontSize = 12.5, Foreground = B(0x6E6E73), Margin = new Thickness(0, 4, 0, 0) });
        titleRow.Children.Add(titles);
        var close = new Button { Content = "✕", FontSize = 12, Padding = new Thickness(10, 4, 10, 4), Foreground = B(0x8E8E93) };
        close.Style = (Style)Application.Current.FindResource("FlatBtn");
        close.Click += (_, _) => Close();
        Grid.SetColumn(close, 1); titleRow.Children.Add(close);
        Grid.SetRow(titleRow, 0); root.Children.Add(titleRow);

        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        var names = new[] { "投票", "活动接龙", "定时消息", "置顶与小结" };
        for (var i = 0; i < names.Length; i++)
        {
            var idx = i;
            var rb = new RadioButton { Content = names[i], GroupName = "ExtrasTab", IsChecked = i == 0, Style = (Style)Application.Current.FindResource("KindPill") };
            rb.Checked += (_, _) => { _host.Content = _pages[idx]; };
            tabs.Children.Add(rb);
        }
        Grid.SetRow(tabs, 1); root.Children.Add(tabs);

        var hostBorder = new Border { Background = B(0xF8F8FA), CornerRadius = new CornerRadius(18), Padding = new Thickness(14, 12, 6, 12), Child = _host };
        Grid.SetRow(hostBorder, 2); root.Children.Add(hostBorder);

        shell.Child = root;
        Content = shell;

        _host.Content = _pages[0];
        _pollList.SelectionChanged += (_, _) => RefreshVoteBoxes();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        Loaded += (_, _) => RefreshAll();
        Closed += (_, _) => { if (_changed) _onChanged(); };
    }

    private UIElement BuildPollTab()
    {
        var p = Page();
        p.Children.Add(Heading("发起一个投票"));
        p.Children.Add(Hint("问题最多 200 字；下面每行写一个选项，2 到 10 个。发出一张投票卡片，大家都能看到票数和谁投了。"));
        p.Children.Add(_pollQuestion);
        p.Children.Add(new TextBlock { Height = 8 });
        p.Children.Add(_pollOptions);

        var maxRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        foreach (var (n, label) in new[] { (1, "单选"), (2, "最多 2 项"), (3, "最多 3 项") })
        {
            var v = n;
            var pill = new RadioButton { Content = label, GroupName = "PollMax", IsChecked = n == 1, Style = (Style)Application.Current.FindResource("KindPill") };
            pill.Checked += (_, _) => _pollMax = v;
            maxRow.Children.Add(pill);
        }
        p.Children.Add(maxRow);
        var createBtn = Primary("发出投票");
        createBtn.Margin = new Thickness(0, 12, 0, 0);
        createBtn.HorizontalAlignment = HorizontalAlignment.Left;
        createBtn.Click += (_, _) => CreatePoll();
        p.Children.Add(createBtn);
        p.Children.Add(_pollStatus);

        var submit = Flat("提交我的选择");
        submit.Click += (_, _) => SubmitVote();
        var box = new StackPanel();
        box.Children.Add(Heading("本会话的投票 · 点一个看结果并投票"));
        box.Children.Add(_pollList);
        box.Children.Add(_voteOptions);
        box.Children.Add(Row(submit));
        p.Children.Add(Card(box));
        p.Children.Add(Hint("投票选择只代表「owner」。未选任何项提交等于清掉自己的票。"));
        return Scroll(p);
    }

    private UIElement BuildEventTab()
    {
        var p = Page();
        p.Children.Add(Heading("发起活动接龙"));
        p.Children.Add(Hint("填名称、地点和时间。份数填 0 表示不限；自己是第一位，后面每人点一次接龙上一位。"));
        p.Children.Add(Field("活动名称", _eventTitle));
        p.Children.Add(Field("地点", _eventPlace));
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(Field("日期（yyyy-MM-dd）", _eventDate, new Thickness(0, 10, 10, 0)));
        row.Children.Add(Field("时间（HH:mm）", _eventTime, new Thickness(0, 10, 10, 0)));
        row.Children.Add(Field("名额（0 不限）", _eventCap, new Thickness(0, 10, 0, 0)));
        p.Children.Add(row);
        p.Children.Add(Field("补充说明（可选）", _eventDesc));
        var createBtn = Primary("发起接龙");
        createBtn.Margin = new Thickness(0, 12, 0, 0);
        createBtn.HorizontalAlignment = HorizontalAlignment.Left;
        createBtn.Click += (_, _) => CreateEvent();
        p.Children.Add(createBtn);
        p.Children.Add(_eventStatus);

        var action = Flat("我要接龙 / 取消参加");
        action.Margin = new Thickness(0, 8, 0, 0);
        action.Click += (_, _) => ToggleJoin();
        var box = new StackPanel();
        box.Children.Add(Heading("本会话的活动"));
        box.Children.Add(_eventList);
        box.Children.Add(Row(action));
        p.Children.Add(Card(box));
        p.Children.Add(Hint("选中一条活动，点按钮接龙；已经参加过再点一次就是取消自己的位置。"));
        return Scroll(p);
    }

    private UIElement BuildScheduleTab()
    {
        var p = Page();
        p.Children.Add(Heading("定时消息"));
        p.Children.Add(Hint("写一段话，选日期和时间。到点后大厅的主进程会自动通过同一条发送管路发出，可离线排队；未发出前可以取消。"));
        p.Children.Add(_schedText);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(Field("日期（yyyy-MM-dd）", _schedDate, new Thickness(0, 10, 10, 0)));
        row.Children.Add(Field("时间（HH:mm）", _schedTime, new Thickness(0, 10, 10, 0)));
        var send = Primary("定时发送");
        send.Margin = new Thickness(0, 36, 0, 0);
        send.Click += (_, _) => CreateSchedule();
        row.Children.Add(send);
        p.Children.Add(row);
        p.Children.Add(_schedStatus);

        var cancel = Flat("取消选中的待发送");
        cancel.Margin = new Thickness(0, 8, 0, 0);
        cancel.Click += (_, _) => CancelSchedule();
        var box = new StackPanel();
        box.Children.Add(Heading("排队中 / 已发送"));
        box.Children.Add(_schedList);
        box.Children.Add(Row(cancel));
        p.Children.Add(Card(box));
        p.Children.Add(Hint("时间到且程序正在运行时自动发。失败会留下原因，可取消重排。"));
        return Scroll(p);
    }

    private UIElement BuildPinTab()
    {
        var p = Page();
        p.Children.Add(Heading("本会话的置顶"));
        p.Children.Add(Hint("在聊天里右键任意消息可以置顶或取消置顶。这里也能统一取消。"));
        var unpin = Flat("取消选中置顶");
        unpin.Margin = new Thickness(0, 8, 0, 0);
        unpin.Click += (_, _) => UnpinSelected();
        var box = new StackPanel();
        box.Children.Add(_pinList);
        box.Children.Add(Row(unpin));
        p.Children.Add(Card(box));

        var summaryBtn = Primary("刷新要点小结");
        summaryBtn.Margin = new Thickness(0, 12, 0, 0);
        summaryBtn.HorizontalAlignment = HorizontalAlignment.Left;
        summaryBtn.Click += (_, _) => RefreshSummary();
        var sumBox = new StackPanel();
        sumBox.Children.Add(_summaryBox);
        sumBox.Children.Add(Row(summaryBtn));
        p.Children.Add(Heading("要点小结"));
        p.Children.Add(Hint("本地抽取最近消息里的高频要点，只显示原文摘录；撤回或删除的内容不参与。不是让模型编一段新的。"));
        p.Children.Add(Card(sumBox));
        p.Children.Add(Hint("小结只读，点一下可以选中复制。"));
        return Scroll(p);
    }

    private void RefreshAll()
    {
        RefreshPolls(); RefreshEvents(); RefreshSchedule(); RefreshPins(); RefreshSummary();
    }
    private void RefreshPolls()
    {
        var selected = (_pollList.SelectedItem as ListBoxItem)?.Tag as PollInfo;
        var keep = selected?.Id;
        var list = _store.GetPolls(_groupId);
        _pollList.Items.Clear();
        foreach (var poll in list)
        {
            var item = Item(poll.Summary + (poll.MaxSelections > 1 ? $"（每人最多选 {poll.MaxSelections} 项）" : "（单选）"), poll);
            _pollList.Items.Add(item);
            if (poll.Id == keep) _pollList.SelectedItem = item;
        }
        if (_pollList.SelectedItem == null && _pollList.Items.Count > 0) _pollList.SelectedIndex = 0;
        RefreshVoteBoxes();
    }
    private PollInfo? SelectedPoll() => (_pollList.SelectedItem as ListBoxItem)?.Tag as PollInfo;
    private void RefreshVoteBoxes()
    {
        _voteOptions.Children.Clear();
        var poll = SelectedPoll(); if (poll == null) return;
        var mine = poll.MySelections.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => int.TryParse(x, out var i) ? i : -1).ToHashSet();
        foreach (var opt in poll.Options)
        {
            var cb = new CheckBox { Content = $"{opt.Index + 1}. {opt.Text}（{opt.Votes}票）", Tag = opt.Index, IsChecked = mine.Contains(opt.Index), Margin = new Thickness(0, 5, 18, 5), Style = (Style)Application.Current.FindResource("SoftCheck") };
            _voteOptions.Children.Add(cb);
        }
    }
    private void CreatePoll()
    {
        try
        {
            var question = _pollQuestion.Text.Trim();
            var options = _pollOptions.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            var max = Math.Max(1, _pollMax);
            var poll = _store.CreatePoll(_groupId, "owner", question, options, max);
            _pollStatus.Text = $"投票已发出：{poll.Question}";
            _changed = true; _pollQuestion.Clear(); RefreshPolls(); RefreshPins(); RefreshSummary();
        }
        catch (Exception ex) { _pollStatus.Text = "没发成：" + ex.Message; }
    }
    private void SubmitVote()
    {
        var poll = SelectedPoll(); if (poll == null) { _pollStatus.Text = "先选一个投票"; return; }
        try
        {
            var picks = _voteOptions.Children.OfType<CheckBox>().Where(x => x.IsChecked == true).Select(x => (int)x.Tag).ToList();
            _store.VotePoll(poll.Id, "owner", picks);
            _pollStatus.Text = picks.Count == 0 ? "已清掉我的票" : "已提交选择：" + string.Join("、", picks.Select(i => i + 1));
            _changed = true; RefreshPolls(); RefreshPins(); RefreshSummary();
        }
        catch (Exception ex) { _pollStatus.Text = "没投成：" + ex.Message; }
    }

    private void RefreshEvents()
    {
        var keep = (SelectedEvent())?.Id;
        _eventList.Items.Clear();
        foreach (var ev in _store.GetEvents(_groupId))
        {
            var item = Item($"{ev.Title} · {ev.StartText}" + (ev.Location.Length > 0 ? $" · {ev.Location}" : "") + $" · {ev.RosterText}" + (ev.Description.Length > 0 ? $" · {ev.Description}" : ""), ev);
            _eventList.Items.Add(item);
            if (ev.Id == keep) _eventList.SelectedItem = item;
        }
        if (_eventList.SelectedItem == null && _eventList.Items.Count > 0) _eventList.SelectedIndex = 0;
    }
    private EventInfo? SelectedEvent() => (_eventList.SelectedItem as ListBoxItem)?.Tag as EventInfo;
    private static DateTime? ParseDate(TextBox box)
    {
        var raw = box.Text.Trim();
        var norm = raw.Replace('/', '-').Replace('.', '-');
        if (DateTime.TryParseExact(norm, new[] { "yyyy-M-d", "yyyy-MM-dd" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d.Date;
        if (DateTime.TryParse(raw, out var d2)) return d2.Date;
        return null;
    }
    private DateTime? ParseLocal(TextBox dateBox, string time)
    {
        var d = ParseDate(dateBox);
        if (d == null || !DateTime.TryParseExact(time.Trim(), new[] { "H:mm", "HH:mm", "H时mm分", "HH时mm分" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return null;
        return d.Value.Date + t.TimeOfDay;
    }
    private void CreateEvent()
    {
        try
        {
            var when = ParseLocal(_eventDate, _eventTime.Text);
            if (when == null) { _eventStatus.Text = "日期或时间没看懂：日期填 yyyy-MM-dd，时间填 24 小时制例如 19:30"; return; }
            if (!int.TryParse(_eventCap.Text.Trim(), out var cap) || cap < 0) { _eventStatus.Text = "名额要填不小于 0 的整数"; return; }
            var ev = _store.CreateEvent(_groupId, "owner", _eventTitle.Text.Trim(), _eventPlace.Text.Trim(), new DateTimeOffset(when.Value).ToUnixTimeSeconds(), cap, _eventDesc.Text.Trim());
            _eventStatus.Text = $"接龙已发起：{ev.Title} · {ev.StartText}";
            _changed = true; _eventTitle.Clear(); _eventPlace.Clear(); _eventDesc.Clear(); RefreshEvents(); RefreshPins(); RefreshSummary();
        }
        catch (Exception ex) { _eventStatus.Text = "没发起：" + ex.Message; }
    }
    private void ToggleJoin()
    {
        var ev = SelectedEvent(); if (ev == null) { _eventStatus.Text = "先选一条活动"; return; }
        try
        {
            var updated = _store.JoinEvent(ev.Id, "owner", !ev.Joined);
            _eventStatus.Text = updated.Joined ? $"已接龙：{updated.RosterText}" : $"已取消接龙：{updated.RosterText}";
            _changed = true; RefreshEvents(); RefreshPins(); RefreshSummary();
        }
        catch (Exception ex) { _eventStatus.Text = "没接上：" + ex.Message; }
    }

    private void RefreshSchedule()
    {
        var keep = (SelectedSchedule())?.Id;
        _schedList.Items.Clear();
        foreach (var s in _store.GetScheduled(_groupId))
        {
            var item = Item(s.Line, s, s.CanCancel ? B(0x1D1D1F) : B(0x86868B));
            _schedList.Items.Add(item);
            if (s.Id == keep) _schedList.SelectedItem = item;
        }
        if (_schedList.SelectedItem == null && _schedList.Items.Count > 0) _schedList.SelectedIndex = 0;
    }
    private ScheduledInfo? SelectedSchedule() => (_schedList.SelectedItem as ListBoxItem)?.Tag as ScheduledInfo;
    private void CreateSchedule()
    {
        try
        {
            var when = ParseLocal(_schedDate, _schedTime.Text);
            if (when == null) { _schedStatus.Text = "日期或时间没看懂：日期填 yyyy-MM-dd，时间填 24 小时制例如 19:30"; return; }
            var s = _store.ScheduleMessage(_groupId, _schedText.Text.Trim(), new DateTimeOffset(when.Value).ToUnixTimeSeconds(), "owner");
            _schedStatus.Text = $"已排好：{s.WhenText} 发出";
            _changed = true; _schedText.Clear(); RefreshSchedule();
        }
        catch (Exception ex) { _schedStatus.Text = "没排成：" + ex.Message; }
    }
    private void CancelSchedule()
    {
        var s = SelectedSchedule(); if (s == null) { _schedStatus.Text = "先选一条定时消息"; return; }
        if (_store.CancelScheduled(s.Id)) { _schedStatus.Text = "已取消这条定时消息"; _changed = true; RefreshSchedule(); }
        else _schedStatus.Text = "这条已经发出或已取消，不能再取消";
    }

    private void RefreshPins()
    {
        _pinList.Items.Clear();
        foreach (var p in _store.GetPinned(_groupId))
            _pinList.Items.Add(Item(p.Line, p.MessageId));
        if (_pinList.SelectedIndex < 0 && _pinList.Items.Count > 0) _pinList.SelectedIndex = 0;
    }
    private void UnpinSelected()
    {
        if ((_pinList.SelectedItem as ListBoxItem)?.Tag is not string id) return;
        _store.SetPinned(id, false); _changed = true; RefreshPins();
    }
    private void RefreshSummary()
    {
        try { _summaryBox.Text = _store.SummarizeGroup(_groupId, 40); }
        catch (Exception ex) { _summaryBox.Text = "这次没取成：" + ex.Message; }
    }
}
