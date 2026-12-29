using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace HallNative;

/// <summary>接入新的客户端 / Agent。明文令牌只在添加成功这一屏显示一次。</summary>
public sealed class AddClientWindow : Window
{
    private readonly HallStore _store;
    private readonly string _baseUrl;
    private readonly Grid _root = new();
    private readonly StackPanel _form = new();
    private readonly StackPanel _result = new();
    private readonly TextBlock _error = new();
    private readonly TextBox _nameBox;
    private readonly TextBox _roleBox;
    private string _selectedKind = "Agent";

    public AddClientWindow(HallStore store, string baseUrl)
    {
        _store = store;
        _baseUrl = baseUrl;
        Title = "接入新成员";
        Width = 500;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        var shell = new Border
        {
            Margin = new Thickness(18), Background = B(255, 255, 255), CornerRadius = new CornerRadius(24),
            BorderBrush = B(0xE5E5EA), BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 36, ShadowDepth = 8, Opacity = 0.20, Color = Color.FromRgb(0, 0, 0) }
        };
        _root.Margin = new Thickness(26, 20, 26, 24);
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        shell.Child = _root;
        Content = shell;

        var titleRow = new Grid { Margin = new Thickness(0, 0, 0, 18), Background = Brushes.Transparent };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        var titles = new StackPanel();
        titles.Children.Add(T("接入新成员", 22, FontWeights.SemiBold, 0x1D1D1F));
        titles.Children.Add(T("把别的客户端或 AI Agent 接到这座大厅", 12.5, FontWeights.Normal, 0x6E6E73, 4));
        titleRow.Children.Add(titles);
        var close = LinkButton("✕", 12);
        close.Foreground = B(0x8E8E93);
        close.Padding = new Thickness(10, 4, 10, 4);
        close.Click += (_, _) => Close();
        Grid.SetColumn(close, 1); titleRow.Children.Add(close);
        _root.Children.Add(titleRow);

        _nameBox = Input("例如：整理助手 / 视频剪辑机");
        _roleBox = Input("例如：资料整理 / 视频剪辑，可留空");
        var kindRow = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var kindName in new[] { "Agent", "API", "客户端", "成员" })
        {
            var chosen = kindName;
            var pill = new RadioButton { Content = kindName, GroupName = "MemberKind", IsChecked = chosen == _selectedKind, Style = (Style)Application.Current.FindResource("KindPill") };
            pill.Checked += (_, _) => _selectedKind = chosen;
            kindRow.Children.Add(pill);
        }
        _form.Children.Add(Label("名字"));
        _form.Children.Add(_nameBox);
        _form.Children.Add(Label("类型", 14));
        _form.Children.Add(kindRow);
        _form.Children.Add(Label("负责什么", 14));
        _form.Children.Add(_roleBox);
        _error.Foreground = B(0xD93025); _error.FontSize = 12.5; _error.Margin = new Thickness(2, 8, 0, 0); _error.TextWrapping = TextWrapping.Wrap;
        _form.Children.Add(_error);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        var cancel = LinkButton("取消", 13);
        cancel.Background = B(0xF2F2F7); cancel.Foreground = B(0x3A3A3C); cancel.Padding = new Thickness(18, 9, 18, 9);
        cancel.Click += (_, _) => Close();
        var create = LinkButton("生成接入令牌", 13);
        create.Style = (Style)Application.Current.FindResource("AccentBtn");
        create.Padding = new Thickness(18, 9, 18, 9);
        create.Click += (_, _) => Create();
        actions.Children.Add(cancel);
        actions.Children.Add(create);
        _form.Children.Add(actions);

        _result.Visibility = Visibility.Collapsed;
        var content = _root.RowDefinitions;
        Grid.SetRow(_form, 1); Grid.SetRow(_result, 1);
        _root.Children.Add(_form); _root.Children.Add(_result);
    }

    private static SolidColorBrush B(byte r, byte g = 0, byte b = 0) => new(Color.FromRgb(r, g, b));
    private static SolidColorBrush B(int rgb) => new(Color.FromRgb((byte)((rgb >> 16) & 255), (byte)((rgb >> 8) & 255), (byte)(rgb & 255)));
    private static TextBlock T(string s, double size, FontWeight weight, int rgb, double top = 0) => new()
    { Text = s, FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI"), FontSize = size, FontWeight = weight, Foreground = B(rgb), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0) };
    private static TextBlock Label(string s, double top = 0) => new() { Text = s, FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = B(0x3A3A3C), Margin = new Thickness(2, top, 0, 6) };
    private static TextBox Input(string hint) => new()
    {
        Style = (Style)Application.Current.FindResource("ModernTextBox"), Tag = hint
    };
    private static Button LinkButton(string text, double size)
    {
        var b = new Button { Content = text, FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI"), FontSize = size, Cursor = Cursors.Hand, Focusable = false };
        b.Style = (Style)Application.Current.FindResource("FlatBtn");
        return b;
    }

    private void Create()
    {
        var name = _nameBox.Text.Trim(); var kind = _selectedKind; var role = _roleBox.Text.Trim();
        var r = _store.AddMember(name, kind, role);
        if (!r.ok) { _error.Text = r.message; return; }
        _form.Visibility = Visibility.Collapsed;
        _result.Visibility = Visibility.Visible;
        _result.Children.Clear();
        var ok = T("✓  已接入「" + name + "」", 19, FontWeights.SemiBold, 0x1D1D1F);
        _result.Children.Add(ok);
        _result.Children.Add(T("接入地址", 12.5, FontWeights.SemiBold, 0x3A3A3C, 18));
        var urlBox = ReadOnly(_baseUrl); _result.Children.Add(urlBox);
        _result.Children.Add(T("成员 ID", 12.5, FontWeights.SemiBold, 0x3A3A3C, 14));
        var idBox = ReadOnly(r.id); _result.Children.Add(idBox);
        _result.Children.Add(T("令牌（只显示这一次）", 12.5, FontWeights.SemiBold, 0x3A3A3C, 14));
        var tokenBox = ReadOnly(r.token); tokenBox.TextWrapping = TextWrapping.Wrap; tokenBox.FontFamily = new FontFamily("Cascadia Mono, Consolas"); tokenBox.Height = Double.NaN; tokenBox.MinHeight = 48; tokenBox.Padding = new Thickness(11, 9, 11, 9);
        _result.Children.Add(tokenBox);
        _result.Children.Add(T("把这个令牌交给对应客户端。它凭令牌用 POST /api/member/heartbeat 报在线、GET /api/member/inbox 接任务、POST /api/member/ack / working / reply / fail 回执，也能用 POST /api/member/send 主动发消息。令牌只存哈希，关掉这扇窗就看不到了。接法见 接入说明.md 与 接入示例\\member_client.py。", 12, FontWeights.Normal, 0x6E6E73, 12));
        var copy = LinkButton("复制接入信息", 13); copy.Style = (Style)Application.Current.FindResource("AccentBtn"); copy.Padding = new Thickness(18, 9, 18, 9); copy.HorizontalAlignment = HorizontalAlignment.Left; copy.Margin = new Thickness(0, 18, 0, 0);
        copy.Click += (_, _) => { try { Clipboard.SetText(CopyText(_baseUrl, r.id, r.token)); copy.Content = "已复制"; } catch { copy.Content = "复制失败，请手动选中"; } };
        var done = LinkButton("完成", 13); done.Background = B(0xF2F2F7); done.Foreground = B(0x3A3A3C); done.Padding = new Thickness(18, 9, 18, 9); done.Margin = new Thickness(8, 18, 0, 0); done.HorizontalAlignment = HorizontalAlignment.Left;
        done.Click += (_, _) => { DialogResult = true; Close(); };
        var row = new StackPanel { Orientation = Orientation.Horizontal }; row.Children.Add(copy); row.Children.Add(done); _result.Children.Add(row);
    }

    private static TextBox ReadOnly(string text) => new()
    {
        Text = text, IsReadOnly = true, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12.5, Height = 40,
        Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center,
        Style = (Style)Application.Current.FindResource("ModernTextBox"), Margin = new Thickness(0, 0, 0, 0)
    };

    // 复制给客户端 / Agent 的接入信息：地址、成员 ID、令牌，外加一段照着就能接的说明。
    private static string CopyText(string baseUrl, string id, string token)
    {
        var u = baseUrl.TrimEnd('/');
        return "群聊大厅接入信息\n" +
               $"地址：{u}\n" +
               $"成员 ID：{id}\n" +
               $"令牌：{token}\n" +
               "（令牌只显示这一次，存好，别发到群里、别写进日志）\n" +
               "\n" +
               "【给客户端 / Agent 的接入说明】\n" +
               "你是群聊大厅的成员。凭上面的地址、成员 ID、令牌按下面几步接进来，完整说明见 接入说明.md，可运行的例子见 接入示例/member_client.py。\n" +
               "令牌放 JSON body 的 token 字段，或者请求头 X-Member-Token: <令牌>。\n" +
               $"1. 报在线：POST {u}/api/member/heartbeat，body {{\"token\":\"{token}\"}}\n" +
               $"2. 等任务：GET {u}/api/member/inbox?wait=20&member_id={id}，头 X-Member-Token: <令牌>。长轮询最多等 30 秒，返回 papers[]，每张有 delivery_id、from、text、context。\n" +
               $"3. 确认收到：POST {u}/api/member/ack，body {{\"delivery_id\":\"...\",\"token\":\"{token}\"}}\n" +
               $"4. 开始干：POST {u}/api/member/working，body {{\"delivery_id\":\"...\",\"token\":\"{token}\"}}。活超过 30 分钟就每 10 分钟再调一次续期，不续期会被自动停止并解除忙碌。\n" +
               $"5. 干完回话：POST {u}/api/member/reply，body {{\"delivery_id\":\"...\",\"text\":\"...\",\"token\":\"{token}\"}}；干不了用 {u}/api/member/fail，body {{\"delivery_id\":\"...\",\"note\":\"原因\",\"token\":\"{token}\"}}。\n" +
               $"6. 主动发消息：POST {u}/api/member/send，body {{\"text\":\"...\",\"token\":\"{token}\",\"mentions\":[\"对方成员ID\"]}}。不写 mentions 就只落大厅，不叫别人。\n" +
               "规矩：一位成员同一时间最多 20 张没结的单；手上有「正在干」的单时 inbox 只回 working 单号、不发新单，先 reply 或 fail 结掉再拿下一张。\n" +
               "循环跑：heartbeat → inbox(wait=20) → ack → working → 干活 → reply。\n";
    }
}
