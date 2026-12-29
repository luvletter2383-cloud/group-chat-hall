using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Media;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace HallNative;

public sealed class AlignConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? HorizontalAlignment.Right : HorizontalAlignment.Left;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class ConvView
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string AvatarUri { get; set; } = "";
    public Brush DotBrush { get; set; } = Brushes.Gray;
}
public sealed class MentionView
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string StateText { get; set; } = "";
    public string AvatarUri { get; set; } = "";
}
public sealed class ContactView
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Role { get; set; } = "";
    public string AvatarUri { get; set; } = "";
    public string StateText { get; set; } = "";
    public Brush StateBrush { get; set; } = Brushes.Gray;
    public Visibility DeleteVisibility { get; set; } = Visibility.Collapsed;
}
public sealed class TaskView
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string TimeText { get; set; } = "";
    public string CheckText { get; set; } = "○";
    public TextDecorationCollection? Decoration { get; set; }
}

public partial class MainWindow : Window
{
    private readonly HallStore _store;
    private readonly ApiServer _api;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(1200) };
    private string _currentId = "hall";
    private string _msgSig = "", _convSig = "", _contactSig = "", _noteSig = "", _taskSig = "";
    private bool _loading, _closing;
    private string _replyToId = "", _pendingScrollId = "";
    private int _messageLimit = 200;
    // 滚轮每格只走一小段像素；用户翻到上面看旧话时，新消息不把视野硬拽回底部。
    private const double WheelScrollPixels = 46;
    private bool _stickToBottom = true;
    private string _renderedGroupId = "", _lastRenderedMessageId = "";
    private bool _messageScrollHooked;
    // 输入框里的 @ 选人浮层：只在刚打出的 @ 后还有光标/没输入空格时打开。
    private bool _mentionOpen;
    private int _mentionStart = -1;
    private string _mentionQuery = "";
    private bool _suppressMentionUpdate;
    private int _chatSwitchVersion;
    private bool _chatSwitchPending;
    private const double ChatSwitchOutMs = 72;   // 先把旧画面淡淡退到背景色，不与新内容叠字
    private const double ChatSwitchInMs = 145;   // 再把新内容柔和地淡入
    private const double ChatSwitchRiseMs = 170;
    private SoundPlayer? _voicePlayer;
    private readonly Dictionary<string, BitmapSource> _attachmentImageCache = new();

    private static readonly Brush OnlineBrush = new SolidColorBrush(Color.FromRgb(0x1E, 0x9E, 0x68));
    private static readonly Brush BusyBrush = new SolidColorBrush(Color.FromRgb(0xC2, 0x6A, 0x00));
    private static readonly Brush AwayBrush = new SolidColorBrush(Color.FromRgb(0xA8, 0x62, 0x00));
    private static readonly Brush IdleBrush = new SolidColorBrush(Color.FromRgb(0x86, 0x86, 0x8B));
    private static readonly Brush GroupBrush = new SolidColorBrush(Color.FromRgb(0x0A, 0x7C, 0xFF));

    public MainWindow(HallStore store, ApiServer api)
    {
        _store = store; _api = api;
        InitializeComponent();
    }

    private static string Pack(string id) => "pack://application:,,,/Assets/avatar-default.jpg";
    private static Brush StateBrush(MemberInfo m) => m.State switch
    {
        "在线" => OnlineBrush, "忙碌" => BusyBrush, "离开一会儿" => AwayBrush, "未接通" => IdleBrush, _ => IdleBrush
    };
    private static string PresenceLabel(MemberInfo m)
    {
        if (m.IsDeleted) return "不在大厅 · 已断开通话，历史保留";
        if (m.Id == "owner") return "在线 · 这台电脑上的你";
        var p = (m.PresenceText ?? "").Trim();
        if (m.State == "忙碌")
        {
            var rest = p.StartsWith("忙碌") ? p[2..].TrimStart(' ', '·') : p;
            return rest.Length == 0 ? "在线 · 忙碌" : "在线 · 忙碌 · " + rest;
        }
        if (p.Length == 0) return m.State;
        return p.StartsWith(m.State) ? p : m.State + " · " + p;
    }
    private static string ClipText(string s, int n)
    {
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Length <= n ? s : s[..n] + "…";
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        HookupMessageScroll();
        BuildEmojiPalette();
        RefreshAll();
        _timer.Tick += (_, _) => RefreshAll();
        _timer.Start();
        InputBox.Focus();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closing = true;
        CloseMentionPicker();
        if (EmojiPopup != null) EmojiPopup.IsOpen = false;
        try { _voicePlayer?.Stop(); _voicePlayer?.Dispose(); } catch { }
        _voicePlayer = null;
        _chatSwitchPending = false;
        _chatSwitchVersion++;
        _timer.Stop();
        _api.Dispose();
    }

    private void OnExitClick(object sender, RoutedEventArgs e) => Close();
    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnMaximizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    // 圆角外壳：窗口本身透明，内容裁进圆角里；最大化时铺满、不留外边。
    private void OnShellSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var r = Shell.CornerRadius.TopLeft;
        Shell.Clip = new System.Windows.Media.RectangleGeometry(new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), r, r);
    }
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (Shell == null) return;
        var max = WindowState == WindowState.Maximized;
        var m = max ? new Thickness(0) : new Thickness(18);
        Shell.Margin = m; ShadowLayer.Margin = m;
        var r = max ? 0 : 24;
        Shell.CornerRadius = new CornerRadius(r);
        ShadowLayer.Visibility = max ? Visibility.Collapsed : Visibility.Visible;
        Shell.Clip = new System.Windows.Media.RectangleGeometry(new Rect(0, 0, Shell.ActualWidth, Shell.ActualHeight), r, r);
    }

    private void ShowPane(string which)
    {
        PaneChat.Visibility = which == "chat" ? Visibility.Visible : Visibility.Collapsed;
        PaneContacts.Visibility = which == "contacts" ? Visibility.Visible : Visibility.Collapsed;
        PaneNotes.Visibility = which == "notes" ? Visibility.Visible : Visibility.Collapsed;
        PaneTasks.Visibility = which == "tasks" ? Visibility.Visible : Visibility.Collapsed;
        NavChat.IsChecked = which == "chat";
        NavContacts.IsChecked = which == "contacts";
        NavNotes.IsChecked = which == "notes";
        NavTasks.IsChecked = which == "tasks";
    }
    private void OnNavChat(object sender, RoutedEventArgs e) { ShowPane("chat"); InputBox.Focus(); }
    private void OnNavContacts(object sender, RoutedEventArgs e) { ShowPane("contacts"); RefreshContacts(_store.GetMembers(true), true); }
    private void OnNavNotes(object sender, RoutedEventArgs e) { ShowPane("notes"); RefreshNotes(true); }
    private void OnNavTasks(object sender, RoutedEventArgs e) { ShowPane("tasks"); RefreshTasks(true); }

    private void RefreshAll()
    {
        if (_closing) return;
        try
        {
            var due = _store.ProcessDueScheduled();
            if (due.Count > 0) _msgSig = "";
            var members = _store.GetMembers(true);
            var active = members.Where(m => !m.IsDeleted).ToList();
            var online = active.Count(m => m.IsOnline);
            OnlineText.Text = $"在线 {Math.Min(online, active.Count)} / {active.Count}";
            RefreshConversations(members);
            RefreshHeader(members);
            RefreshMessages();
            RefreshContacts(members, false);
            RefreshNotes(false);
            RefreshTasks(false);
        }
        catch (Exception ex)
        {
            ConnStatus.Text = "读取失败：" + ex.Message;
        }
    }

    private void RefreshConversations(List<MemberInfo> members)
    {
        var q = SearchBox.Text.Trim(); var cf = ConvFilterBox.Text.Trim();
        var items = new List<ConvView>(); var sig = new System.Text.StringBuilder();
        foreach (var g in _store.GetGroups())
        {
            var last = _store.GetMessages(g.Id, 1).LastOrDefault();
            var sub = last == null ? "还没有话" : $"{last.SenderName}：{ClipText(last.PreviewText, 24)}";
            if ((q.Length == 0 || g.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) &&
                (cf.Length == 0 || g.Name.Contains(cf, StringComparison.OrdinalIgnoreCase) || sub.Contains(cf, StringComparison.OrdinalIgnoreCase)))
                items.Add(new ConvView { Id = g.Id, Title = g.Name, Subtitle = sub, AvatarUri = g.ImageUri, DotBrush = GroupBrush });
            sig.Append(g.Id).Append('|').Append(sub).Append(';');
        }
        foreach (var m in members.Where(x => x.Id != "owner" && !x.IsDeleted))
        {
            var dm = "dm-" + m.Id;
            var last = _store.GetMessages(dm, 1).LastOrDefault();
            var state = m.State == "忙碌" ? "在线 · 忙碌" : m.State;
            var sub = last == null ? state : $"{state} · {ClipText(last.PreviewText, 18)}";
            if ((q.Length == 0 || m.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) &&
                (cf.Length == 0 || m.Name.Contains(cf, StringComparison.OrdinalIgnoreCase) || sub.Contains(cf, StringComparison.OrdinalIgnoreCase)))
                items.Add(new ConvView { Id = dm, Title = m.Name, Subtitle = sub, AvatarUri = Pack(m.Id), DotBrush = StateBrush(m) });
            sig.Append(dm).Append('|').Append(sub).Append('|').Append(m.State).Append(';');
        }
        sig.Append(q).Append('|').Append(cf);
        var s = sig.ToString();
        if (s == _convSig) return;
        _convSig = s;
        _loading = true;
        ConvList.ItemsSource = items;
        var selected = items.FirstOrDefault(x => x.Id == _currentId);
        if (selected != null) ConvList.SelectedItem = selected;
        else if (ConvList.SelectedItem == null && items.Count > 0) { _currentId = items[0].Id; ConvList.SelectedItem = items[0]; }
        _loading = false;
    }

    private void RefreshHeader(List<MemberInfo> members)
    {
        if (_currentId.StartsWith("dm-", StringComparison.Ordinal))
        {
            var id = _currentId[3..];
            var m = members.FirstOrDefault(x => x.Id == id);
            ChatTitle.Text = (m?.Name ?? id) + "  ·  私聊";
            ChatSubtitle.Text = m == null ? "联系人已不在" : $"{m.Role}  ·  {PresenceLabel(m)}";
            _canSend = m != null && !m.IsDeleted;
        }
        else
        {
            var g = _store.GetGroups().FirstOrDefault(x => x.Id == _currentId);
            ChatTitle.Text = g?.Name ?? "大厅";
            var active = members.Where(x => !x.IsDeleted).ToList();
            ChatSubtitle.Text = $"{active.Count} 位成员  ·  " + string.Join("、", active.Select(x => x.Name));
            _canSend = true;
        }
        if (!_canSend)
        {
            InputBox.IsEnabled = false; SendBtn.IsEnabled = false; InputHint.Text = "对方已不在大厅，不能发送";
        }
        else
        {
            if (!InputBox.IsEnabled) InputBox.IsEnabled = true;
            SendBtn.IsEnabled = InputBox.Text.Trim().Length > 0;
            InputHint.Text = "回车发送 · Shift 换行";
        }
        var ann = _store.GetMeta("announcement", "");
        AnnouncementText.Text = string.IsNullOrWhiteSpace(ann) ? "还没定群公告" : ann;
        ConnStatus.Text = "本机数据 · 自动保存";
    }
    private bool _canSend = true;

    private void RefreshMessages()
    {
        var msgs = _store.GetMessages(_currentId, _messageLimit);
        foreach (var m in msgs.Where(x => x.IsImageAttachment && x.AttachmentId.Length > 0))
            m.AttachmentImage = LoadAttachmentImage(m.AttachmentId);
        var sig = string.Join("|", msgs.Select(m => m.Id + ":" + m.Recalled + ":" + m.Deleted + ":" + m.Edited + ":" + m.DeliveryText + ":" + m.QuoteText + ":" + m.Text + ":" + m.AttachmentId + ":" + m.ReactionText + ":" + m.Pinned)) + "#" + _currentId + "#" + _messageLimit;
        if (sig == _msgSig)
        {
            if (_pendingScrollId.Length > 0) TryScrollToPending();
            return;
        }
        if (_renderedGroupId != _currentId)
        {
            _renderedGroupId = _currentId;
            _stickToBottom = true;
            _lastRenderedMessageId = "";
            HideNewMessagePill();
        }
        var hadOld = _msgSig.Length > 0;
        var follow = _stickToBottom;
        var prevLast = _lastRenderedMessageId;
        var newLast = msgs.Count > 0 ? msgs[^1].Id : "";
        var appended = hadOld && prevLast.Length > 0 && newLast.Length > 0 && newLast != prevLast && msgs.Any(m => m.Id == prevLast);
        _msgSig = sig;
        _lastRenderedMessageId = newLast;
        MessagesList.ItemsSource = msgs;
        EmptyHint.Visibility = msgs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_pendingScrollId.Length > 0)
            Dispatcher.BeginInvoke(new Action(TryScrollToPending), DispatcherPriority.Background);
        else if (follow && msgs.Count > 0)
            Dispatcher.BeginInvoke(new Action(() => ScrollMessagesToBottom()), DispatcherPriority.Background);
        else if (appended && !follow)
            ShowNewMessagePill();
    }

    private void TryScrollToPending()
    {
        if (_pendingScrollId.Length == 0) return;
        var items = MessagesList.Items.OfType<MessageItem>().ToList();
        var hit = items.FirstOrDefault(x => x.Id == _pendingScrollId);
        if (hit == null) return;
        MessagesList.ScrollIntoView(hit);
        _pendingScrollId = "";
        _stickToBottom = ReferenceEquals(hit, items[^1]);
        HideNewMessagePill();
        ConnStatus.Text = "已定位到搜索的那条消息";
    }

    /// <summary>滚轮自己接管：每格只滚 46 像素，碰到上下边界就停；用户往上翻时不再被新消息拽回底部。</summary>
    private void OnMessagesPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0) return;
        var sv = FindMessageScrollViewer();
        if (sv == null || sv.ScrollableHeight <= 0) return;
        var notches = e.Delta / 120.0;
        var target = Math.Clamp(sv.VerticalOffset - notches * WheelScrollPixels, 0, sv.ScrollableHeight);
        sv.ScrollToVerticalOffset(target);
        _stickToBottom = target >= sv.ScrollableHeight - 3;
        if (_stickToBottom) HideNewMessagePill();
        e.Handled = true;
    }

    private void HookupMessageScroll()
    {
        if (_messageScrollHooked) return;
        var sv = FindMessageScrollViewer();
        if (sv == null) return;
        sv.ScrollChanged += OnMessagesScrollChanged;
        _messageScrollHooked = true;
    }

    private void OnMessagesScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer sv) return;
        if (sv != FindMessageScrollViewer()) return;
        var atBottom = sv.ScrollableHeight <= 0.5 || sv.VerticalOffset >= sv.ScrollableHeight - 3;
        if (atBottom)
        {
            _stickToBottom = true;
            HideNewMessagePill();
        }
        else if (Math.Abs(e.ExtentHeightChange) < 0.01 && Math.Abs(e.VerticalChange) > 0.01)
        {
            // 自己拖滚动条或滚轮翻上去：解除跟随，新消息来了只亮底部提示。
            _stickToBottom = false;
        }
    }

    private ScrollViewer? FindMessageScrollViewer()
    {
        if (MessagesList == null) return null;
        MessagesList.ApplyTemplate();
        return FindVisualChild<ScrollViewer>(MessagesList);
    }

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        var n = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T hit) return hit;
            var deeper = FindVisualChild<T>(child);
            if (deeper != null) return deeper;
        }
        return null;
    }

    private void ScrollMessagesToBottom()
    {
        var sv = FindMessageScrollViewer();
        if (sv != null) sv.ScrollToEnd();
        else if (MessagesList.Items.Count > 0) MessagesList.ScrollIntoView(MessagesList.Items[^1]);
        _stickToBottom = true;
        HideNewMessagePill();
    }

    private void ShowNewMessagePill()
    {
        if (NewMsgPill != null) NewMsgPill.Visibility = Visibility.Visible;
    }

    private void HideNewMessagePill()
    {
        if (NewMsgPill != null) NewMsgPill.Visibility = Visibility.Collapsed;
    }

    private void OnJumpToBottom(object sender, RoutedEventArgs e)
    {
        ScrollMessagesToBottom();
        InputBox.Focus();
    }

    private static void SwitchTrace(string line)
    {
        var path = Environment.GetEnvironmentVariable("HALL_TRANSITIONS_LOG");
        if (string.IsNullOrWhiteSpace(path)) return;
        try { File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff} {line}\r\n"); } catch { }
    }

    /// <summary>
    /// 切会话前把当前聊天区已经呈现的像素冻成一张图盖在最上面。
    /// 旧画面只在第一步淡回空白背景，那时新 ListBox 在下面保持透明；
    /// 旧画面淡干净后才让新内容淡入，所以两段文字不会重影。
    /// 连续快点时抓的是“当前合成画面”，所以从过渡中间再切也接得上。
    /// </summary>
    private bool CaptureChatSwitch()
    {
        if (!IsLoaded || _closing) return false;
        var w = ChatStage.ActualWidth; var h = ChatStage.ActualHeight;
        if (w < 2 || h < 2) return false;
        try
        {
            var pxW = Math.Max(1, (int)Math.Round(w));
            var pxH = Math.Max(1, (int)Math.Round(h));
            var frame = new RenderTargetBitmap(pxW, pxH, 96, 96, PixelFormats.Pbgra32);
            frame.Render(ChatStage);
            frame.Freeze();
            SwitchVeil.BeginAnimation(OpacityProperty, null);
            SwitchVeilShift.BeginAnimation(TranslateTransform.YProperty, null);
            ChatLive.BeginAnimation(OpacityProperty, null);
            ChatLiveShift.BeginAnimation(TranslateTransform.YProperty, null);
            SwitchVeil.Source = frame;
            SwitchVeil.Opacity = 1;
            SwitchVeilShift.Y = 0;
            ChatLive.Opacity = 0;
            ChatLiveShift.Y = 0;
            _chatSwitchVersion++;
            _chatSwitchPending = true;
            SwitchTrace($"frozen v{_chatSwitchVersion} {pxW}x{pxH}");
            return true;
        }
        catch (Exception ex)
        {
            SwitchTrace("freeze-failed " + ex.Message);
            return false;
        }
    }

    private void QueueChatReveal(int version)
    {
        if (!_chatSwitchPending || version != _chatSwitchVersion) return;
        var jumpToTarget = _pendingScrollId.Length > 0;
        // 等新一轮 ItemsSource、布局和“滚到最新”都落位后再揭幕；这期间上面盖着旧画面，不会闪。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (version != _chatSwitchVersion || !_chatSwitchPending || _closing) return;
            try
            {
                ChatLive.UpdateLayout();
                if (jumpToTarget) TryScrollToPending(); // 搜索跳转要停在命中那条，不能又滚回最底下
                else if (MessagesList.Items.Count > 0) ScrollMessagesToBottom();
                ChatStage.UpdateLayout();
                BeginChatReveal(version);
            }
            catch (Exception ex)
            {
                SwitchTrace("reveal-prep-failed " + ex.Message);
                EndChatVeilImmediately();
            }
        }), DispatcherPriority.ContextIdle);
    }

    private void BeginChatReveal(int version)
    {
        if (!_chatSwitchPending || version != _chatSwitchVersion) return;
        _chatSwitchPending = false;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        // 第一段：新内容还藏着，旧画面淡到纯背景。没有两层内容交叉透明，所以不出现双影。
        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(ChatSwitchOutMs))
        {
            EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd
        };
        fadeOut.Completed += (_, _) =>
        {
            if (version != _chatSwitchVersion || _closing) return;
            try
            {
                SwitchVeil.BeginAnimation(OpacityProperty, null);
                SwitchVeilShift.BeginAnimation(TranslateTransform.YProperty, null);
                SwitchVeil.Opacity = 0;
                SwitchVeil.Source = null;
                SwitchTrace($"fade-out-done v{version}");
                // 第二段：旧画面已经淡干净，新内容从背景里轻轻浮上来，只动透明度和几像素位移。
                var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(ChatSwitchInMs))
                {
                    EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd
                };
                var rise = new DoubleAnimation(7, 0, TimeSpan.FromMilliseconds(ChatSwitchRiseMs))
                {
                    EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd
                };
                fadeIn.Completed += (_, _) =>
                {
                    if (version != _chatSwitchVersion || _closing) return;
                    ChatLive.BeginAnimation(OpacityProperty, null);
                    ChatLiveShift.BeginAnimation(TranslateTransform.YProperty, null);
                    ChatLive.Opacity = 1;
                    ChatLiveShift.Y = 0;
                    SwitchTrace($"revealed v{version}");
                };
                // 基值设终态；动画负责从初态过去，收尾撤动画不会闪回。
                ChatLive.Opacity = 1;
                ChatLiveShift.Y = 0;
                ChatLive.BeginAnimation(OpacityProperty, fadeIn);
                ChatLiveShift.BeginAnimation(TranslateTransform.YProperty, rise);
                SwitchTrace($"fade-in-start v{version}");
            }
            catch (Exception ex)
            {
                SwitchTrace("fade-in-failed " + ex.Message);
                EndChatVeilImmediately();
            }
        };
        // 第一段的基值设成淡尽后的透明；新内容在这一段保持透明。
        SwitchVeil.Opacity = 0;
        ChatLive.BeginAnimation(OpacityProperty, null);
        ChatLive.Opacity = 0;
        ChatLiveShift.Y = 0;
        SwitchVeil.BeginAnimation(OpacityProperty, fadeOut);
        SwitchTrace($"fade-out-start v{version}");
    }

    private void EndChatVeilImmediately()
    {
        SwitchVeil.BeginAnimation(OpacityProperty, null);
        SwitchVeilShift.BeginAnimation(TranslateTransform.YProperty, null);
        ChatLive.BeginAnimation(OpacityProperty, null);
        ChatLiveShift.BeginAnimation(TranslateTransform.YProperty, null);
        SwitchVeil.Opacity = 0;
        SwitchVeilShift.Y = 0;
        SwitchVeil.Source = null;
        ChatLive.Opacity = 1;
        ChatLiveShift.Y = 0;
    }

    private void ClearReply()
    {
        _replyToId = "";
        if (ReplyBar != null) ReplyBar.Visibility = Visibility.Collapsed;
        if (ReplyText != null) ReplyText.Text = "";
    }

    private void StartReply(MessageItem m)
    {
        _replyToId = m.Id;
        var preview = m.Text.Replace("\r", " ").Replace("\n", " ");
        ReplyText.Text = $"回复 {m.SenderName}：{(preview.Length > 52 ? preview[..52] + "…" : preview)}";
        ReplyBar.Visibility = Visibility.Visible;
        InputBox.Focus();
        ConnStatus.Text = "正在引用这条消息，回车发送";
    }

    private void OnCancelReply(object sender, RoutedEventArgs e)
    {
        ClearReply();
        ConnStatus.Text = "已取消引用";
        InputBox.Focus();
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.ImeProcessed) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            var q = SearchBox.Text.Trim();
            if (q.Length == 0) { SearchBox.Focus(); return; }
            var win = new SearchWindow(_store, q, _currentId, JumpToMessage) { Owner = this };
            win.ShowDialog();
            // 搜索窗口里按的是完整历史查询，不是会话筛选；关掉后把左侧会话列表还给用户。
            SearchBox.Clear();
            InputBox.Focus();
        }
        else if (e.Key == Key.Escape) { SearchBox.Clear(); InputBox.Focus(); }
    }

    private void JumpToMessage(MessageItem m)
    {
        ShowPane("chat");
        ClearReply();
        var changed = m.GroupId != _currentId;
        var animated = changed && CaptureChatSwitch();
        var version = _chatSwitchVersion;
        _currentId = m.GroupId;
        _messageLimit = 3000;
        _pendingScrollId = m.Id;
        _convSig = ""; _msgSig = "";
        RefreshAll();
        if (animated) QueueChatReveal(version);
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (SearchHint != null) SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _convSig = ""; RefreshConversations(_store.GetMembers(true));
    }
    private void OnConvFilterChanged(object sender, TextChangedEventArgs e)
    {
        if (ConvFilterHint != null) ConvFilterHint.Visibility = ConvFilterBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _convSig = ""; RefreshConversations(_store.GetMembers(true));
    }
    private void OnConversationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (ConvList.SelectedItem is ConvView c && c.Id != _currentId)
        {
            var animated = CaptureChatSwitch();
            var version = _chatSwitchVersion;
            _currentId = c.Id; _msgSig = ""; _messageLimit = 200; _pendingScrollId = "";
            ClearReply();
            CloseMentionPicker();
            _stickToBottom = true;
            RefreshAll();
            if (animated) QueueChatReveal(version);
            InputBox.Focus();
        }
    }

    private void RefreshContacts(List<MemberInfo> members, bool force)
    {
        var items = new List<ContactView>(); var sig = new System.Text.StringBuilder();
        foreach (var m in members)
        {
            items.Add(new ContactView
            {
                Id = m.Id, Name = m.Name + (m.IsDeleted ? "  （已删除）" : ""),
                Role = string.IsNullOrEmpty(m.Role) ? m.Kind : m.Role,
                AvatarUri = Pack(m.Id),
                StateText = PresenceLabel(m),
                StateBrush = m.IsDeleted || m.Id == "owner" ? StateBrush(m) : StateBrush(m),
                DeleteVisibility = m.Id != "owner" && !m.IsDeleted ? Visibility.Visible : Visibility.Collapsed
            });
            sig.Append(m.Id).Append(':').Append(m.State).Append(':').Append(m.PresenceText).Append(':').Append(m.IsDeleted).Append(';');
        }
        if (!force && sig.ToString() == _contactSig) return;
        _contactSig = sig.ToString();
        ContactsList.ItemsSource = items;
    }

    private void RefreshNotes(bool force)
    {
        var notes = _store.GetNotes();
        var sig = string.Join("|", notes.Select(n => n.Id + ":" + n.Version + ":" + n.UpdatedAt));
        if (!force && sig == _noteSig) return;
        _noteSig = sig; NotesList.ItemsSource = notes;
    }
    private void RefreshTasks(bool force)
    {
        var tasks = _store.GetTasks();
        var sig = string.Join("|", tasks.Select(t => t.Id + ":" + t.Status));
        if (!force && sig == _taskSig) return;
        _taskSig = sig;
        TasksList.ItemsSource = tasks.Select(t => new TaskView
        {
            Id = t.Id, Title = t.Title, TimeText = t.TimeText,
            CheckText = t.IsDone ? "✓" : "○",
            Decoration = t.IsDone ? TextDecorations.Strikethrough : null
        }).ToList();
    }

    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        // 中文输入法用回车选候选字时，这个回车归输入法，不能顺手把半句话发出去。
        if (e.Key == Key.ImeProcessed) return;
        if (_mentionOpen && MentionPopup != null && MentionPopup.IsOpen && MentionList.Items.Count > 0)
        {
            if (e.Key == Key.Down || e.Key == Key.Up)
            {
                var n = MentionList.Items.Count;
                var cur = MentionList.SelectedIndex;
                var next = e.Key == Key.Down ? (cur + 1 + n) % n : (cur - 1 + n) % n;
                MentionList.SelectedIndex = next;
                MentionList.ScrollIntoView(MentionList.Items[next]);
                e.Handled = true;
                return;
            }
            if ((e.Key == Key.Enter || e.Key == Key.Tab) && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
            {
                if (MentionList.SelectedItem is MentionView pick)
                {
                    e.Handled = true;
                    ChooseMention(pick);
                    return;
                }
            }
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseMentionPicker();
                return;
            }
        }
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            SendCurrent();
        }
    }
    private void OnInputChanged(object sender, TextChangedEventArgs e)
    {
        SendBtn.IsEnabled = _canSend && InputBox.Text.Trim().Length > 0;
        if (!_suppressMentionUpdate) UpdateMentionPicker();
    }
    private void OnSend(object sender, RoutedEventArgs e) => SendCurrent();
    private void SendCurrent()
    {
        if (!_canSend) return;
        var text = InputBox.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            var r = _store.SendMessage("owner", text, null, _currentId, null, null, _replyToId.Length > 0 ? _replyToId : null);
            InputBox.Clear();
            ClearReply();
            _stickToBottom = true;
            HideNewMessagePill();
            ConnStatus.Text = r.Duplicate ? "重复发送已拦截" : "已发出 · " + r.SendState;
            _msgSig = ""; RefreshAll();
            InputBox.Focus();
        }
        catch (Exception ex)
        {
            DialogWindow.Info(this, "没发出去", "消息没发出去：" + ex.Message);
        }
    }
    private void SendOutgoingAttachment(AttachmentInfo info)
    {
        try
        {
            var text = InputBox.Text;
            var r = _store.SendMessage("owner", text, null, _currentId, null, info.Id, _replyToId.Length > 0 ? _replyToId : null);
            InputBox.Clear();
            ClearReply();
            _stickToBottom = true;
            HideNewMessagePill();
            ConnStatus.Text = r.Duplicate ? "重复发送已拦截" : "附件已发出 · " + r.SendState;
            _msgSig = ""; RefreshAll();
            InputBox.Focus();
        }
        catch (Exception ex)
        {
            DialogWindow.Info(this, "没发出去", "附件没发出去：" + ex.Message);
        }
    }
    private void InsertAtCaret(string s)
    {
        if (!InputBox.IsEnabled) return;
        _suppressMentionUpdate = true;
        try
        {
            var i = InputBox.CaretIndex;
            InputBox.Text = InputBox.Text.Insert(Math.Clamp(i, 0, InputBox.Text.Length), s);
            InputBox.CaretIndex = Math.Min(InputBox.Text.Length, i + s.Length);
        }
        finally { _suppressMentionUpdate = false; }
        InputBox.Focus();
        UpdateMentionPicker();
    }
    private void OnAtClick(object sender, RoutedEventArgs e) => InsertAtCaret("@");

    /// <summary>双击别人头像：在输入框里填 @名字，等于点名叫他；不直接发，话还能自己接着写。</summary>
    private void OnMessageAvatarClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2) return;
        if ((sender as FrameworkElement)?.DataContext is not MessageItem m) return;
        if (_currentId.StartsWith("dm-", StringComparison.Ordinal) || m.Sender == "owner" || m.Sender == "system") return;
        var member = _store.GetMembers(true).FirstOrDefault(x => x.Id == m.Sender && !x.IsDeleted);
        if (member == null) return;
        if (!InputBox.Text.Contains("@" + member.Name)) InsertAtCaret("@" + member.Name + " ");
        CloseMentionPicker();
        InputBox.Focus();
        e.Handled = true;
    }

    /// <summary>光标前刚打出的 @ 后面还没空格，就弹出可选成员列表；中文名子串匹配。</summary>
    private void UpdateMentionPicker()
    {
        if (MentionPopup == null || MentionList == null || InputBox == null) return;
        if (!InputBox.IsEnabled || _currentId.StartsWith("dm-", StringComparison.Ordinal)) { CloseMentionPicker(); return; }
        var text = InputBox.Text ?? "";
        var caret = Math.Clamp(InputBox.CaretIndex, 0, text.Length);
        var at = -1;
        for (var i = caret - 1; i >= 0; i--)
        {
            var ch = text[i];
            if (ch == '@') { at = i; break; }
            if (char.IsWhiteSpace(ch)) break;
        }
        if (at < 0 || caret <= at) { CloseMentionPicker(); return; }
        var query = text.Substring(at + 1, caret - at - 1);
        if (query.IndexOf('@') >= 0) { CloseMentionPicker(); return; }
        var list = new List<MentionView>();
        foreach (var m in _store.GetMembers(true))
        {
            if (m.IsDeleted || m.Id == "owner" || m.Id == "fake") continue;
            if (query.Length > 0 && !m.Name.Contains(query, StringComparison.OrdinalIgnoreCase) && !m.Id.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(new MentionView { Id = m.Id, Name = m.Name, StateText = m.State + " · " + m.Kind, AvatarUri = m.AvatarUri });
        }
        if (query.Length == 0 || "全部".Contains(query, StringComparison.OrdinalIgnoreCase))
            list.Add(new MentionView { Id = "__all", Name = "全部", StateText = "提醒这个群里的每一位", AvatarUri = "pack://application:,,,/Assets/avatar-default.jpg" });
        if (list.Count == 0) { CloseMentionPicker(); return; }
        _mentionStart = at;
        _mentionQuery = query;
        MentionList.ItemsSource = list;
        MentionList.SelectedIndex = 0;
        _mentionOpen = true;
        if (!MentionPopup.IsOpen) MentionPopup.IsOpen = true;
    }

    private void CloseMentionPicker()
    {
        _mentionOpen = false;
        _mentionStart = -1;
        _mentionQuery = "";
        if (MentionPopup != null) MentionPopup.IsOpen = false;
        if (MentionList != null) { MentionList.ItemsSource = null; MentionList.SelectedIndex = -1; }
    }

    private void OnMentionPopupClosed(object? sender, EventArgs e)
    {
        _mentionOpen = false;
        _mentionStart = -1;
        _mentionQuery = "";
    }

    private void OnMentionPick(object sender, MouseButtonEventArgs e)
    {
        DependencyObject? d = e.OriginalSource as DependencyObject;
        while (d != null && d is not ListBoxItem) d = VisualTreeHelper.GetParent(d);
        if ((d as ListBoxItem)?.DataContext is MentionView m)
        {
            e.Handled = true;
            ChooseMention(m);
        }
    }

    private void ChooseMention(MentionView m)
    {
        if (_mentionStart < 0 || _mentionStart > InputBox.Text.Length) { CloseMentionPicker(); return; }
        var caret = Math.Clamp(InputBox.CaretIndex, _mentionStart, InputBox.Text.Length);
        var insert = "@" + m.Name + " ";
        _suppressMentionUpdate = true;
        try
        {
            var t = InputBox.Text;
            InputBox.Text = t.Remove(_mentionStart, caret - _mentionStart).Insert(_mentionStart, insert);
            InputBox.CaretIndex = Math.Min(InputBox.Text.Length, _mentionStart + insert.Length);
        }
        finally { _suppressMentionUpdate = false; }
        CloseMentionPicker();
        InputBox.Focus();
        ConnStatus.Text = m.Id == "__all" ? "已填 @全部" : $"已填 @{m.Name}，接着说就会叫他/她";
    }
    private void BuildEmojiPalette()
    {
        if (EmojiWrapPanel.Children.Count > 0) return;
        foreach (var emoji in HallStore.EmojiLibrary)
        {
            var b = new Button
            {
                Content = emoji, Width = 32, Height = 30, FontSize = 18, Margin = new Thickness(1),
                Background = Brushes.Transparent, BorderThickness = new Thickness(0), Cursor = System.Windows.Input.Cursors.Hand
            };
            b.Click += (_, _) =>
            {
                InsertAtCaret(emoji);
                EmojiPopup.IsOpen = false;
            };
            EmojiWrapPanel.Children.Add(b);
        }
    }
    private void OnEmojiClick(object sender, RoutedEventArgs e)
    {
        BuildEmojiPalette();
        CloseMentionPicker();
        EmojiPopup.IsOpen = !EmojiPopup.IsOpen;
    }
    private void OnPickAttachment(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选一张图片、一段音频或一个文件发出去",
            Filter = "图片和文件|*.png;*.jpg;*.jpeg;*.gif;*.webp;*.bmp;*.wav;*.mp3;*.m4a;*.ogg;*.flac;*.txt;*.md;*.pdf;*.doc;*.docx;*.xls;*.xlsx;*.ppt;*.pptx;*.zip;*.rar;*.7z|所有文件|*.*",
            Multiselect = false
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var fi = new FileInfo(dlg.FileName);
            if (fi.Length > HallStore.AttachmentMaxBytes)
            {
                DialogWindow.Info(this, "附件太大", $"这个文件有 {fi.Length / 1024.0 / 1024.0:0.0} MB，超过单个附件 25 MB 的上限。");
                return;
            }
            var info = _store.SaveAttachment("owner", fi.Name, File.ReadAllBytes(dlg.FileName));
            SendOutgoingAttachment(info);
        }
        catch (Exception ex) { DialogWindow.Info(this, "群聊大厅", "附件没选成：" + ex.Message); }
    }
    private void OnPickVoice(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选一段音频作为语音消息发出去",
            Filter = "音频文件|*.wav;*.mp3;*.m4a;*.ogg;*.aac;*.flac|所有文件|*.*",
            Multiselect = false
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var fi = new FileInfo(dlg.FileName);
            if (fi.Length > HallStore.AttachmentMaxBytes)
            {
                DialogWindow.Info(this, "语音太大", $"这段音频有 {fi.Length / 1024.0 / 1024.0:0.0} MB，超过单个附件 25 MB 的上限。");
                return;
            }
            var info = _store.SaveAttachment("owner", fi.Name, File.ReadAllBytes(dlg.FileName));
            SendOutgoingAttachment(info);
        }
        catch (Exception ex) { DialogWindow.Info(this, "群聊大厅", "语音没选成：" + ex.Message); }
    }
    private BitmapSource? LoadAttachmentImage(string id)
    {
        if (_attachmentImageCache.TryGetValue(id, out var cached)) return cached;
        var data = _store.GetAttachmentData(id);
        if (data == null || data.Length == 0) return null;
        try
        {
            var bmp = new BitmapImage();
            using var ms = new MemoryStream(data);
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.DecodePixelWidth = 660;
            bmp.EndInit();
            bmp.Freeze();
            if (_attachmentImageCache.Count > 80) _attachmentImageCache.Clear();
            _attachmentImageCache[id] = bmp;
            return bmp;
        }
        catch { return null; }
    }
    private void OnOpenAttachment(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string id) return;
        var info = _store.GetAttachmentInfo(id);
        var data = _store.GetAttachmentData(id);
        if (info == null || data == null) { ConnStatus.Text = "这个附件已经不在了"; return; }
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "HallNativePreview");
            Directory.CreateDirectory(dir);
            var safeName = string.Join("_", Path.GetFileName(info.Name).Split(Path.GetInvalidFileNameChars()));
            if (safeName.Length == 0) safeName = id + ".bin";
            var path = Path.Combine(dir, id + "_" + safeName);
            File.WriteAllBytes(path, data);
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".wav" or ".mp3" or ".m4a" or ".ogg" or ".aac" or ".flac")
            {
                try { _voicePlayer?.Stop(); _voicePlayer?.Dispose(); } catch { }
                if (ext == ".wav")
                {
                    _voicePlayer = new SoundPlayer(path);
                    _voicePlayer.Play();
                    ConnStatus.Text = "▶ 正在播放语音：" + info.Name;
                    return;
                }
            }
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            ConnStatus.Text = "已打开：" + info.Name;
        }
        catch (Exception ex) { DialogWindow.Info(this, "群聊大厅", "打不开这个附件：" + ex.Message); }
    }
    private void OnOpenExtras(object sender, RoutedEventArgs e)
    {
        var dlg = new ExtrasWindow(_store, _currentId, () =>
        {
            _msgSig = "";
            RefreshAll();
        }) { Owner = this };
        dlg.ShowDialog();
    }
    private void OnDraftToNote(object sender, RoutedEventArgs e)
    {
        var t = InputBox.Text.Trim();
        if (t.Length == 0) { InputHint.Text = "先写点要记的话"; return; }
        _store.AddNote(t); InputBox.Clear(); _noteSig = ""; RefreshNotes(true);
        ConnStatus.Text = "已存进笔记"; InputHint.Text = "已存到左侧「笔记」里了";
    }
    private void OnDraftToTask(object sender, RoutedEventArgs e)
    {
        var t = InputBox.Text.Trim();
        if (t.Length == 0) { InputHint.Text = "先写点要办的事"; return; }
        _store.AddTask(t); InputBox.Clear(); _taskSig = ""; RefreshTasks(true);
        ConnStatus.Text = "已加到任务"; InputHint.Text = "已放进左侧「任务」里了";
    }

    private void OnEditAnnouncement(object sender, RoutedEventArgs e)
    {
        var dlg = new PromptWindow("修改群公告", "写一句大家都看得到的公告，留空就是撤掉公告。", _store.GetMeta("announcement", ""), "保存公告") { Owner = this };
        if (dlg.ShowDialog() == true) { _store.SetMeta("announcement", dlg.Value.Trim()); RefreshHeader(_store.GetMembers(true)); }
    }

    private void OnNewGroup(object sender, RoutedEventArgs e)
    {
        var dlg = new PromptWindow("新建群聊", "给新群起个名字，最多 30 个字。成员会一起加进去。", "", "建群") { Owner = this };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var g = _store.CreateGroup(dlg.Value);
            var animated = CaptureChatSwitch();
            var version = _chatSwitchVersion;
            _currentId = g.Id; _convSig = ""; _msgSig = "";
            CloseMentionPicker();
            _stickToBottom = true;
            RefreshAll();
            if (animated) QueueChatReveal(version);
            ConnStatus.Text = $"已建群「{g.Name}」";
            InputBox.Focus();
        }
        catch (Exception ex)
        {
            DialogWindow.Info(this, "新建群聊", ex.Message);
        }
    }

    private void OnConvRightClick(object sender, MouseButtonEventArgs e)
    {
        DependencyObject? d = e.OriginalSource as DependencyObject;
        while (d != null && d is not ListBoxItem) d = VisualTreeHelper.GetParent(d);
        if ((d as ListBoxItem)?.DataContext is not ConvView c) return;
        if (c.Id.StartsWith("dm-", StringComparison.Ordinal) || c.Id is "hall" or "money" or "game") return;
        var menu = new ContextMenu { PlacementTarget = d as UIElement };
        var rename = new MenuItem { Header = "给这个群改名…" };
        rename.Click += (_, _) =>
        {
            var dlg = new PromptWindow("修改群名", "群名最多 30 个字。大厅、赚钱、游戏这三个默认群不能改名。", c.Title, "保存群名") { Owner = this };
            if (dlg.ShowDialog() != true) return;
            var (code, json) = _store.RenameGroup(c.Id, dlg.Value);
            if (code != 200) { DialogWindow.Info(this, "修改群名", ApiError(json)); return; }
            _convSig = ""; RefreshAll(); ConnStatus.Text = $"群名已改为「{dlg.Value.Trim()}」";
        };
        menu.Items.Add(rename);
        var delete = new MenuItem { Header = "解散这个群…" };
        delete.Click += (_, _) =>
        {
            if (!DialogWindow.Confirm(this, "解散群聊", $"确定解散群「{c.Title}」吗？\n\n群会从左侧列表消失，不能再往里发消息，未完成的投递也会停下。已经聊过的记录保留在数据库里，不删除。", danger: true, okLabel: "解散")) return;
            var (code, json) = _store.DeleteGroup(c.Id);
            if (code != 200) { DialogWindow.Info(this, "解散群聊", ApiError(json)); return; }
            var animated = false; var version = _chatSwitchVersion;
            if (_currentId == c.Id)
            {
                animated = CaptureChatSwitch(); version = _chatSwitchVersion;
                _currentId = "hall"; _messageLimit = 200; _pendingScrollId = ""; ClearReply(); _msgSig = "";
            }
            _convSig = ""; RefreshAll(); ConnStatus.Text = $"已解散群「{c.Title}」";
            if (animated) QueueChatReveal(version);
        };
        menu.Items.Add(delete);
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void OnExportChat(object sender, RoutedEventArgs e)
    {
        var title = _currentId.StartsWith("dm-", StringComparison.Ordinal) ? ChatTitle.Text.Replace("  ·  私聊", "") : ChatTitle.Text;
        var safe = string.Concat(title.Split(Path.GetInvalidFileNameChars())).Trim();
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出聊天记录", Filter = "文本文件 (*.txt)|*.txt",
            FileName = (safe.Length > 0 ? safe : "群聊大厅") + "-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".txt"
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dlg.FileName, _store.ExportText(_currentId, title), new UTF8Encoding(false));
            ConnStatus.Text = "已导出 " + Path.GetFileName(dlg.FileName);
        }
        catch (Exception ex)
        {
            DialogWindow.Info(this, "导出聊天记录", "没导出成功：" + ex.Message);
        }
    }

    private void OnMessageRightClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not MessageItem m || m.Recalled) return;
        var menu = new ContextMenu { PlacementTarget = sender as UIElement };
        var quote = new MenuItem { Header = "引用回复这条" };
        quote.Click += (_, _) => StartReply(m);
        menu.Items.Add(quote);
        var react = new MenuItem { Header = "回应一下" };
        foreach (var emoji in HallStore.ReactionEmojis)
        {
            var item = new MenuItem { Header = emoji };
            item.Click += (_, _) =>
            {
                try { _store.ToggleReaction(m.Id, "owner", emoji); _msgSig = ""; RefreshMessages(); ConnStatus.Text = $"已回应 {emoji}"; }
                catch (Exception ex) { DialogWindow.Info(this, "回应", ex.Message); }
            };
            react.Items.Add(item);
        }
        menu.Items.Add(react);
        var pin = new MenuItem { Header = m.Pinned ? "取消置顶" : "📌 置顶这条" };
        pin.Click += (_, _) =>
        {
            try { _store.SetPinned(m.Id, !m.Pinned); _msgSig = ""; RefreshMessages(); ConnStatus.Text = m.Pinned ? "已取消置顶" : "已置顶"; }
            catch (Exception ex) { DialogWindow.Info(this, "置顶", ex.Message); }
        };
        menu.Items.Add(pin);
        menu.Items.Add(new Separator());
        var copy = new MenuItem { Header = "复制这条文字" };
        copy.Click += (_, _) => { try { Clipboard.SetText(m.DisplayText); ConnStatus.Text = "已复制"; } catch { } };
        menu.Items.Add(copy);
        if (m.IsMine && !m.Deleted)
        {
            menu.Items.Add(new Separator());
            var edit = new MenuItem { Header = "编辑…" };
            edit.Click += (_, _) =>
            {
                var dlg = new PromptWindow("编辑消息", "改完以后，原位置会标上「已编辑」，已经发出去的投递照旧。", m.Text, "保存修改") { Owner = this };
                if (dlg.ShowDialog() != true) return;
                var (code, json) = _store.EditMessage(m.Id, dlg.Value);
                if (code != 200) { DialogWindow.Info(this, "编辑消息", ApiError(json)); return; }
                _msgSig = ""; RefreshMessages(); ConnStatus.Text = "已保存修改";
            };
            menu.Items.Add(edit);
            var recall = new MenuItem { Header = "撤回这条消息…" };
            recall.Click += (_, _) =>
            {
                if (!DialogWindow.Confirm(this, "撤回消息", "撤回后所有人看到「已撤回」，还没做完的投递单也会一起停下。\n\n确定撤回吗？", danger: true, okLabel: "撤回")) return;
                var (code, json) = _store.RecallMessage(m.Id);
                if (code != 200) { DialogWindow.Info(this, "撤回消息", ApiError(json)); return; }
                _msgSig = ""; RefreshAll(); ConnStatus.Text = "已撤回";
            };
            menu.Items.Add(recall);
        }
        menu.IsOpen = true;
        e.Handled = true;
    }

    private static string ApiError(string json)
    {
        try { using var d = System.Text.Json.JsonDocument.Parse(json); return d.RootElement.TryGetProperty("error", out var x) ? x.GetString() ?? "操作没成功" : "操作没成功"; }
        catch { return "操作没成功"; }
    }

    private void OnDeleteContact(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string id) return;
        var m = _store.GetMember(id); if (m == null) { RefreshAll(); return; }
        var ans = DialogWindow.Confirm(this, "删除联系人",
            $"确定删除联系人「{m.Name}」吗？\n\n删除后对方立即离线、令牌失效，从会话里消失；已经聊过的话会保留，不会删记录。",
            danger: true, okLabel: "删除");
        if (!ans) return;
        var r = _store.DeleteMember(id);
        if (!r.ok) { DialogWindow.Info(this, "删除联系人", r.message); return; }
        var animated = false; var version = _chatSwitchVersion;
        if (_currentId == "dm-" + id)
        {
            animated = CaptureChatSwitch(); version = _chatSwitchVersion;
            _currentId = "hall"; _msgSig = "";
        }
        _contactSig = ""; _convSig = ""; ContactsHint.Text = $"已删除「{m.Name}」，剩下 {_store.GetMembers(false).Count} 位联系人";
        RefreshAll();
        if (animated) QueueChatReveal(version);
    }

    private void OnAddClientClick(object sender, RoutedEventArgs e)
    {
        var dlg = new AddClientWindow(_store, _api.BaseUrl) { Owner = this };
        var ok = dlg.ShowDialog() == true;
        if (ok)
        {
            _contactSig = ""; _convSig = "";
            ContactsHint.Text = $"已接入新成员，现在共 {_store.GetMembers(false).Count} 位联系人";
            RefreshAll();
        }
    }

    private void OnAddNote(object sender, RoutedEventArgs e)
    {
        var t = NoteInput.Text.Trim(); if (t.Length == 0) return;
        _store.AddNote(t); NoteInput.Clear(); _noteSig = ""; RefreshNotes(true);
    }
    private void OnDeleteNote(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string id) return;
        _store.DeleteNote(id); _noteSig = ""; RefreshNotes(true);
    }
    private void OnAddTask(object sender, RoutedEventArgs e)
    {
        var t = TaskInput.Text.Trim(); if (t.Length == 0) return;
        _store.AddTask(t); TaskInput.Clear(); _taskSig = ""; RefreshTasks(true);
    }
    private void OnToggleTask(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string id) return;
        var task = _store.GetTasks().FirstOrDefault(t => t.Id == id); if (task == null) return;
        _store.ToggleTask(id, task.IsDone ? "待办" : "干完"); _taskSig = ""; RefreshTasks(true);
    }
    private void OnDeleteTask(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string id) return;
        _store.DeleteTask(id); _taskSig = ""; RefreshTasks(true);
    }
}

/// <summary>原生的小输入窗：改公告、改群名、编辑消息。样式跟大厅一致（圆角白卡）。</summary>
public sealed class PromptWindow : Window
{
    private readonly TextBox _box;
    public string Value => _box.Text;
    public PromptWindow(string title, string hint, string initial, string okLabel = "保存")
    {
        Title = title;
        Width = 500;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI");

        var shell = new Border
        {
            Margin = new Thickness(18), Background = Brushes.White, CornerRadius = new CornerRadius(24),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0xE5, 0xEA)), BorderThickness = new Thickness(1),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 36, ShadowDepth = 8, Opacity = 0.20, Color = Colors.Black }
        };
        var root = new Grid { Margin = new Thickness(26, 20, 26, 22) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var titleRow = new Grid { Margin = new Thickness(0, 0, 0, 14), Background = Brushes.Transparent };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        titleRow.Children.Add(new TextBlock { Text = title, FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(0x1D, 0x1D, 0x1F)), VerticalAlignment = VerticalAlignment.Center });
        var close = new Button { Content = "✕", FontSize = 12, Padding = new Thickness(10, 4, 10, 4), Foreground = new SolidColorBrush(Color.FromRgb(0x8E, 0x8E, 0x93)) };
        close.Style = (Style)Application.Current.FindResource("FlatBtn");
        close.Click += (_, _) => Close();
        Grid.SetColumn(close, 1); titleRow.Children.Add(close);
        Grid.SetRow(titleRow, 0); root.Children.Add(titleRow);

        var tip = new TextBlock { Text = hint, FontSize = 12.5, Foreground = new SolidColorBrush(Color.FromRgb(0x6E, 0x6E, 0x73)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        Grid.SetRow(tip, 1); root.Children.Add(tip);

        _box = new TextBox { Text = initial, FontSize = 14, Padding = new Thickness(12, 10, 12, 10), Height = 150, Style = (Style)Application.Current.FindResource("AreaBox") };
        Grid.SetRow(_box, 2); root.Children.Add(_box);

        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var cancel = new Button { Content = "取消", FontSize = 13, Padding = new Thickness(18, 9, 18, 9), Background = new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF7)), Foreground = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3C)), IsCancel = true };
        cancel.Style = (Style)Application.Current.FindResource("FlatBtn");
        cancel.Click += (_, _) => Close();
        var ok = new Button { Content = okLabel, FontSize = 13, Padding = new Thickness(18, 9, 18, 9), IsDefault = true };
        ok.Style = (Style)Application.Current.FindResource("AccentBtn");
        ok.Click += (_, _) => { DialogResult = true; };
        bar.Children.Add(cancel); bar.Children.Add(ok);
        Grid.SetRow(bar, 3); root.Children.Add(bar);

        shell.Child = root;
        Content = shell;

        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        Loaded += (_, _) => { _box.Focus(); _box.SelectAll(); };
    }
}
