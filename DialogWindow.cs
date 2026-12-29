using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace HallNative;

/// <summary>自绘统一对话框：圆角白卡，替掉系统 MessageBox。Confirm 返回 true = 点了主按钮。</summary>
public sealed class DialogWindow : Window
{
    private bool _confirmed;

    private DialogWindow(string title, string text, string okLabel, bool showCancel, bool danger)
    {
        Title = title;
        SizeToContent = SizeToContent.Height;
        Width = 460;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI");
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        var shell = new Border
        {
            Margin = new Thickness(18),
            Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)),
            CornerRadius = new CornerRadius(24),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0xE5, 0xEA)),
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 40, ShadowDepth = 10, Opacity = 0.22, Color = Colors.Black }
        };

        var root = new Grid { Margin = new Thickness(26, 22, 26, 22) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var titleBlock = new TextBlock
        {
            Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x1D, 0x1D, 0x1F)), TextWrapping = TextWrapping.Wrap
        };
        Grid.SetRow(titleBlock, 0); root.Children.Add(titleBlock);

        var body = new TextBlock
        {
            Text = text, FontSize = 14, Foreground = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3C)),
            TextWrapping = TextWrapping.Wrap, LineHeight = 22, Margin = new Thickness(0, 12, 0, 0)
        };
        Grid.SetRow(body, 1); root.Children.Add(body);

        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0) };
        if (showCancel)
        {
            var cancel = MakeButton("取消", false, false);
            cancel.IsCancel = true;
            cancel.Margin = new Thickness(0, 0, 8, 0);
            cancel.Click += (_, _) => Close();
            bar.Children.Add(cancel);
        }
        var ok = MakeButton(okLabel, true, danger);
        ok.IsDefault = true;
        ok.Click += (_, _) => { _confirmed = true; DialogResult = true; };
        bar.Children.Add(ok);
        Grid.SetRow(bar, 2); root.Children.Add(bar);

        shell.Child = root;
        Content = shell;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        };
        Loaded += (_, _) => ok.Focus();
    }

    private static Button MakeButton(string text, bool primary, bool danger)
    {
        var b = new Button { Content = text, Padding = new Thickness(20, 9, 20, 9), FontSize = 13 };
        b.Style = (Style)Application.Current.FindResource("FlatBtn");
        if (danger)
        {
            b.Background = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D));
            b.Foreground = Brushes.White;
            b.FontWeight = FontWeights.SemiBold;
        }
        else if (primary)
        {
            b.Style = (Style)Application.Current.FindResource("AccentBtn");
        }
        else
        {
            b.Background = new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF7));
            b.Foreground = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3C));
        }
        return b;
    }

    private static void Place(Window w, Window? owner)
    {
        if (owner != null && owner.IsVisible) { w.Owner = owner; w.WindowStartupLocation = WindowStartupLocation.CenterOwner; }
        else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }

    public static void Info(Window? owner, string title, string text)
    {
        var w = new DialogWindow(title, text, "知道了", false, false);
        Place(w, owner);
        w.ShowDialog();
    }

    public static bool Confirm(Window? owner, string title, string text, bool danger = false, string okLabel = "确定")
    {
        var w = new DialogWindow(title, text, okLabel, true, danger);
        Place(w, owner);
        w.ShowDialog();
        return w._confirmed;
    }
}
