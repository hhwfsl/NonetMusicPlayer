using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using NonetMusicPlayer.Desktop.Controls;
using NonetMusicPlayer.Desktop.Services;

namespace NonetMusicPlayer.Desktop.Views;

public sealed partial class SettingsView
{
    private readonly StackPanel _directory = Ui.Stack();
    private readonly Button _back;
    private readonly TextBox _search;
    internal IEnumerable<string> Groups => _sections.Select(s => s.Group).Distinct();

    // 命令导航与界面共用搜索和返回层级，避免已输入的筛选条件遮住指定分组。
    internal void NavigateToGroup(string? group)
    {
        _search.Text = "";
        OpenGroup(group);
    }

    internal void GoBack() => NavigateToGroup(string.IsNullOrWhiteSpace(_search.Text) ? null : CurrentGroup);
    private Vector _directoryOffset;
    internal string? CurrentGroup { get; private set; }

    // 类别页只切换现有卡片，保留编辑草稿和插件控件的生命周期。
    private void BuildDirectory(StackPanel parent)
    {
        parent.Children.Insert(0, _directory);
        foreach (var (id, icon, title, hint) in new[]
        {
            ("appearance", IconKind.Sidebar, "Desktop.Appearance", "Desktop.AppearanceHint"),
            ("playback", IconKind.Music, "Desktop.Playback", "Desktop.PlaybackHint"),
            ("general", IconKind.Settings, "Desktop.General", "Desktop.GeneralHint"),
            ("network", IconKind.Devices, "Lan.Title", "Lan.ApprovalWait"),
            ("terminal", IconKind.Terminal, "Terminal.Title", "Desktop.TerminalHint"),
            ("extensions", IconKind.Plugins, "Desktop.Extensions", "Desktop.ExtensionsHint"),
            ("data", IconKind.Folder, "Common.DataAndRecovery", "Desktop.DataHint"),
            ("about", IconKind.Info, "Update.About", "Desktop.AboutHint")
        })
        {
            if (!_sections.Any(s => s.Group == id)) continue;
            var button = Ui.Button("", () => OpenGroup(id));
            button.Name = "SettingsGroup_" + id;
            button.HorizontalAlignment = button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Padding = new Thickness(18, 13);
            Avalonia.Automation.AutomationProperties.SetName(button, L10n.T(title));
            var row = new Grid { ColumnDefinitions = new("24,*,18"), ColumnSpacing = 15 };
            row.Children.Add(new VectorIcon { Kind = icon, Brush = Ui.Brush("AccentTextBrush"), Width = 22, Height = 22 });
            var name = Ui.Text(title, 15); name.FontWeight = FontWeight.SemiBold;
            var labels = Ui.Stack(name, Ui.Text(hint, 12, true)); labels.Spacing = 4;
            Grid.SetColumn(labels, 1); row.Children.Add(labels);
            var arrow = new VectorIcon { Kind = IconKind.Back, RenderTransform = new RotateTransform(180), Width = 16, Height = 16, Brush = Ui.Brush("TextSecondaryBrush") };
            Grid.SetColumn(arrow, 2); row.Children.Add(arrow);
            button.Content = row; _directory.Children.Add(button);
        }
    }

    internal void OpenGroup(string? group)
    {
        if (group != null && !_sections.Any(s => s.Group == group)) group = null;
        if (_directory.IsVisible && group != null) _directoryOffset = _scroll.Offset;
        CurrentGroup = group;
        _directory.IsVisible = group == null;
        _back.IsVisible = group != null;
        _empty.IsVisible = false;
        foreach (var section in _sections) section.Card.IsVisible = section.Group == group;
        _scroll.Offset = group == null ? _directoryOffset : default;
    }
}
