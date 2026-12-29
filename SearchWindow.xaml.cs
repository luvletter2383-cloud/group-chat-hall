using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HallNative;

public partial class SearchWindow : Window
{
    private readonly HallStore _store;
    private readonly string _currentId;
    private readonly Action<MessageItem> _jump;

    public SearchWindow(HallStore store, string query, string currentId, Action<MessageItem> jump)
    {
        InitializeComponent();
        _store = store; _currentId = currentId; _jump = jump;
        QueryBox.Text = query;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        QueryBox.Focus(); QueryBox.SelectAll();
        RunSearch();
    }

    private void OnSearchClick(object sender, RoutedEventArgs e) => RunSearch();

    private void OnQueryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.ImeProcessed) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            RunSearch();
        }
    }

    private void RunSearch()
    {
        var q = QueryBox.Text.Trim();
        if (q.Length == 0)
        {
            ResultsList.ItemsSource = null;
            ResultHint.Text = "先输入要搜的字";
            JumpBtn.IsEnabled = false;
            return;
        }
        try
        {
            var group = CurrentOnly.IsChecked == true ? _currentId : null;
            var found = _store.SearchMessages(q, group, 200);
            ResultsList.ItemsSource = found;
            ResultHint.Text = found.Count == 0 ? $"没有找到「{q}」" : $"找到 {found.Count} 条（最新在前）";
            JumpBtn.IsEnabled = false;
        }
        catch (Exception ex)
        {
            ResultsList.ItemsSource = null;
            ResultHint.Text = "搜索没成功：" + ex.Message;
            JumpBtn.IsEnabled = false;
        }
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => JumpBtn.IsEnabled = ResultsList.SelectedItem is MessageItem;

    private void OnResultDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ResultsList.SelectedItem is MessageItem) DoJump();
    }

    private void OnJumpClick(object sender, RoutedEventArgs e) => DoJump();

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); return; }
        if (e.Key == Key.Enter && ResultsList.SelectedItem is MessageItem) { e.Handled = true; DoJump(); }
    }

    private void DoJump()
    {
        if (ResultsList.SelectedItem is not MessageItem m) return;
        _jump(m);
        Close();
    }
}
