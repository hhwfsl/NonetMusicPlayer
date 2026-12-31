using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.Styling;
using Avalonia.VisualTree;
using System.Diagnostics;
using NonetMusicPlayer.Desktop.Controls;
using NonetMusicPlayer.Desktop.Services;
using NonetMusicPlayer.Desktop.ViewModels;

namespace NonetMusicPlayer.Desktop.Views;
public sealed class LyricsView : UserControl, IDisposable
{
    private readonly MainWindow _owner;
    private readonly MainViewModel _vm;
    private readonly ListBox _list;
    private readonly Grid _layout, _right;
    private readonly Border _art;
    private readonly Image _cover;
    private readonly TextBlock _title, _artist, _empty;
    private readonly Button _seek;
    private readonly NonetMusicPlayer.Desktop.Models.BulkObservableCollection<LyricLine> _displayLines = [];
    private readonly HashSet<KaraokeLine> _realizedLines = [];
    private double[] _rowHeights = [], _rowOffsets = [];
    private double _measuredWidth;
    private const double LyricRowHeight = 112;
    // 单个渲染帧回调同时驱动滚动和逐字填色，避免 16/33/100 ms 三个时钟互相错拍。
    private bool _framePending, _scrollAnimating;
    private double _scrollVelocity, _animationDuration = .42, _lastPlaybackSample;
    private long _lastScrollFrame;
    private double _wordSample;
    private long _wordSampleAt;
    private long _animationStarted;
    private double _animationFrom, _animationTo;
    private readonly DispatcherTimer _previewSettled, _resumeFollow;
    private ScrollViewer? _scroll;
    private bool _disposed, _previewing, _touchScrolling, _lyricsRefreshPending, _initialCenter = true;
    private bool _preparingEntrance, _entrancePrepared;
    private int _centerRequest;
    private int _previewIndex;
    private int _activeIndex = -1;
    private double _spacerHeight = 120;
    private double _trailingSpacerHeight = 120;
    private LyricLine? _previewLine;
    private Point? _lastTouch;
    public LyricsView(MainWindow owner, MainViewModel vm)
    {
        _owner = owner; _vm = vm;
        Name = "LyricsPage";
        _cover = new Image { Name = "LyricsCoverImage", Source = vm.CurrentArtwork, Stretch = Stretch.UniformToFill };
        _art = new Border
        {
            Name = "LyricsArtwork", Width = 300, Height = 300, CornerRadius = new CornerRadius(22), ClipToBounds = true,
            Background = Ui.Brush("SurfaceRaisedBrush"), HorizontalAlignment = HorizontalAlignment.Center,
            Child = new Grid { Children = { new VectorIcon { Kind = IconKind.Music, Width = 76, Height = 76 }, _cover } }
        };
        _title = Ui.Text(vm.CurrentTitle, 26); _title.Name = "LyricsTitle"; _title.TextAlignment = TextAlignment.Center;
        _artist = Ui.Text(vm.CurrentArtist, 15, true); _artist.Name = "LyricsArtist"; _artist.TextAlignment = TextAlignment.Center;
        // 保留旧方案的稳定锚点，但不再呈现按钮；操作统一放在播放栏的更多菜单中。
        var legacyAnchor = new Border { Name = "LyricsMore", IsVisible = false };
        var left = Ui.Stack(_art, _title, _artist, legacyAnchor);
        left.Name = "LyricsInfo";
        left.VerticalAlignment = VerticalAlignment.Center; left.HorizontalAlignment = HorizontalAlignment.Stretch; left.Margin = new Thickness(12, 12, 12, 12); left.Spacing = 18;
        _list = new ListBox
        {
            Name = "LyricLines", ItemsSource = _displayLines, AutoScrollToSelectedItem = false, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0),
            // 歌词按测量后的行高呈现，换行仍属于同一时间戳；首尾居中通过面板边距实现，不添加伪歌词。
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel { Margin = new Thickness(0, _spacerHeight, 0, _trailingSpacerHeight) }),
            ItemTemplate = new FuncDataTemplate<LyricLine>((line, _) => LyricContent(line))
        };
        ScrollViewer.SetVerticalScrollBarVisibility(_list, ScrollBarVisibility.Hidden);
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        ScrollViewer.SetBringIntoViewOnFocusChange(_list, false);
        _list.Styles.Add(new Style(selector => selector.OfType<ListBoxItem>())
        {
            Setters = { new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch), new Setter(TemplatedControl.ForegroundProperty, Ui.Brush("TextPrimaryBrush")), new Setter(MarginProperty, new Thickness(0)), new Setter(TemplatedControl.PaddingProperty, new Thickness(0)), new Setter(MinHeightProperty, 0d) }
        });
        foreach (var state in new[] { "", ":pointerover", ":selected", ":selected:pointerover", ":selected:focus" })
            _list.Styles.Add(new Style(selector => {
                var selected = selector.OfType<ListBoxItem>();
                foreach (var part in state.Split(':', StringSplitOptions.RemoveEmptyEntries)) selected = selected.Class(":" + part);
                return selected.Template().OfType<ContentPresenter>();
            }) { Setters = { new Setter(BackgroundProperty, Brushes.Transparent), new Setter(Border.BorderBrushProperty, Brushes.Transparent), new Setter(Border.BorderThicknessProperty, new Thickness(0)) } });
        _list.Styles.Add(new Style(selector => selector.OfType<ListBoxItem>().Class(":selected").Descendant().OfType<TextBlock>().Class("lyric-original"))
        { Setters = { new Setter(TextBlock.ForegroundProperty, Ui.Brush("AccentBrush")), new Setter(TextBlock.FontWeightProperty, FontWeight.SemiBold) } });

        _list.AddHandler(PointerWheelChangedEvent, (_, e) => { if (e.Delta.Y != 0) MovePreview(e.Delta.Y > 0 ? -1 : 1); e.Handled = true; }, RoutingStrategies.Tunnel, true);
        _list.AddHandler(PointerPressedEvent, LyricPointerPressed, RoutingStrategies.Tunnel, true);
        _list.AddHandler(PointerMovedEvent, LyricPointerMoved, RoutingStrategies.Tunnel, true);
        _list.AddHandler(PointerReleasedEvent, LyricPointerReleased, RoutingStrategies.Tunnel, true);
        _list.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is not (Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End)) return;
            MovePreview(e.Key switch { Key.Up => -1, Key.Down => 1, Key.PageUp => -5, Key.PageDown => 5, Key.Home => -_vm.LyricLines.Count, _ => _vm.LyricLines.Count }); e.Handled = true;
        }, RoutingStrategies.Tunnel, true);
        _list.TemplateApplied += (_, _) => AttachScroll();
        _empty = Ui.Text("", 18, true); _empty.Name = "LyricsEmpty"; _empty.TextAlignment = TextAlignment.Center;
        _empty.VerticalAlignment = VerticalAlignment.Center; _empty.HorizontalAlignment = HorizontalAlignment.Center;
        _seek = Ui.Button("", SeekPreview); _seek.Name = "LyricPreviewSeek"; _seek.Width = _seek.Height = 46;
        _seek.Content = new VectorIcon { Kind = IconKind.Play, Width = 20, Height = 20, Brush = Ui.Brush("AccentForegroundBrush") };
        _seek.Classes.Add("primary"); _seek.IsVisible = false; _seek.HorizontalAlignment = HorizontalAlignment.Right;
        _seek.VerticalAlignment = VerticalAlignment.Center; _seek.Margin = new Thickness(0, 0, 12, 0);
        _right = new Grid { Name = "LyricsTextPanel", Children = { _list, _empty, _seek }, Margin = new Thickness(0, 10, 12, 10) };
        _layout = new Grid { Name = "LyricsLayout", ColumnDefinitions = new ColumnDefinitions("0.43*,0.57*") };
        _layout.Children.Add(left); Grid.SetColumn(_right, 1); _layout.Children.Add(_right); Content = _layout;
        _previewSettled = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _previewSettled.Tick += (_, _) => { _previewSettled.Stop(); FindPreviewLine(); };
        _resumeFollow = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _resumeFollow.Tick += (_, _) => ResumeFollow();
        SizeChanged += (_, _) => ResizeLayout();
        AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            // 主窗口已准备好首帧时不重新排队定位，否则会在转场后再次滚动。
            if (!_entrancePrepared) PrepareEntrance();
            else FollowPosition();
            ScheduleFrame();
        }, DispatcherPriority.Loaded);
        _list.PointerCaptureLost += (_, _) => { if (_lastTouch is null) return; _lastTouch = null; _touchScrolling = false; if (_previewing) FindPreviewLine(); };
        vm.PropertyChanged += Changed; vm.LyricLines.CollectionChanged += LyricsChanged;
        vm.SettingsChanged += SettingsChanged;
        _accentBrush = Ui.Brush("AccentBrush") as SolidColorBrush;
        if (_accentBrush != null) _accentBrush.PropertyChanged += AccentFrame;
        L10n.LanguageChanged += LanguageChanged;
        UpdateText(); UpdateTrack(); RebuildLyrics();
    }
    public bool IsPreviewing => _previewing;
    private readonly SolidColorBrush? _accentBrush;
    // 逐字控件使用颜色值，随主题画笔更新颜色即可，不在过渡的每一帧重新测量歌词。
    private void AccentFrame(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (_disposed || args.Property != SolidColorBrush.ColorProperty || !string.IsNullOrEmpty(_owner.InterfaceLyricsProfile?.ActiveColor)) return;
        foreach (var line in _realizedLines) line.TextColor = _accentBrush!.Color;
        RefreshWordColors();
    }
    private void SettingsChanged(object? sender, EventArgs e)
    {
        foreach (var text in _realizedLines)
            if (text.Tag is ValueTuple<LyricLine, bool> tag)
            {
                text.TextColor = PresentationColor(_owner.InterfaceLyricsProfile?.ActiveColor, "AccentBrush");
                text.PendingColor = PresentationColor(tag.Item2 ? _owner.InterfaceLyricsProfile?.TranslationColor : _owner.InterfaceLyricsProfile?.PendingColor, tag.Item2 ? "TextMutedBrush" : "TextPrimaryBrush");
            }
        MeasureLines(true); ResizeLayout(); RefreshWordColors();
    }
    private Control LyricContent(LyricLine? line)
    {
        var original = new KaraokeLine { Tag = (line, false), TextSize = 23, TextColor = PresentationColor(_owner.InterfaceLyricsProfile?.ActiveColor, "AccentBrush"), PendingColor = PresentationColor(_owner.InterfaceLyricsProfile?.PendingColor, "TextPrimaryBrush") };
        original.UpdateTimed(line?.Text ?? "", line?.Words ?? [], _vm.PlaybackPosition, false);
        original.Classes.Add("lyric-original");
        var translation = new KaraokeLine { Tag = (line, true), TextSize = 17, TextColor = original.TextColor, PendingColor = PresentationColor(_owner.InterfaceLyricsProfile?.TranslationColor, "TextMutedBrush") };
        translation.UpdateTimed(line?.Translation ?? "", line?.TranslationWords ?? [], _vm.PlaybackPosition, false);
        translation.IsVisible = !string.IsNullOrWhiteSpace(line?.Translation);
        // 虚拟化行随视觉树挂载/卸载维护集合，逐字时钟无需反复遍历整棵控件树。
        foreach (var text in new[] { original, translation })
        {
            text.AttachedToVisualTree += LyricLineAttached;
            text.DetachedFromVisualTree += LyricLineDetached;
        }
        var lines = Ui.Stack(original, translation); lines.Spacing = 7; lines.VerticalAlignment = VerticalAlignment.Center;
        var index = line is null ? -1 : _vm.LyricLines.IndexOf(line);
        return new Border { Name = "LyricRow", Height = index >= 0 && index < _rowHeights.Length ? _rowHeights[index] : LyricRowHeight, Padding = new Thickness(24, 5), Child = lines };
    }
    private void LyricLineAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (!_disposed && sender is KaraokeLine line) { _realizedLines.Add(line); UpdateWordColor(line, PlaybackWordTime()); }
    }
    private void LyricLineDetached(object? sender, VisualTreeAttachmentEventArgs e) { if (sender is KaraokeLine line) _realizedLines.Remove(line); }
    private void LanguageChanged(object? sender, EventArgs e) => UpdateText();
    private static Color PresentationColor(string? value, string fallback) => string.IsNullOrEmpty(value) ? (Ui.Brush(fallback) as ISolidColorBrush)?.Color ?? Colors.White : value.StartsWith('@') ? (Ui.Brush(value[1..]) as ISolidColorBrush)?.Color ?? Colors.White : Color.Parse(value);
    private void UpdateText()
    {
        _empty.Text = L10n.T("Lyrics.NoLyricsAvailable0245E1") + "\n" + L10n.T("Lyrics.ImportAnLRCOrTXTFileMatchingThisTrack");
        ToolTip.SetTip(_seek, L10n.T("Lyrics.PlayFromThisLyric")); AutomationProperties.SetName(_seek, L10n.T("Lyrics.PlayFromThisLyric"));
    }
    private void LyricsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        // 合并逐行歌词集合变更，避免大文件反复重建整张虚拟化列表。
        if (_lyricsRefreshPending || _disposed) return;
        _lyricsRefreshPending = true;
        Dispatcher.UIThread.Post(() => { if (!_lyricsRefreshPending) return; _lyricsRefreshPending = false; if (!_disposed) RebuildLyrics(); }, DispatcherPriority.Background);
    }
    private void RebuildLyrics()
    {
        MeasureLines(true); _displayLines.ReplaceAll(_vm.LyricLines);
        _empty.IsVisible = _vm.LyricLines.Count == 0;
        _entrancePrepared = false; _initialCenter = true; _activeIndex = -1; ResumeFollow();
    }
    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.CurrentTrack) or nameof(MainViewModel.CurrentArtwork)) UpdateTrack();
        if (e.PropertyName == nameof(MainViewModel.PlaybackPosition)) FollowPosition();
        if (e.PropertyName == nameof(MainViewModel.IsPlaying))
        { _wordSample = _vm.PlaybackPosition; _wordSampleAt = Stopwatch.GetTimestamp(); RefreshWordColors(); ScheduleFrame(); }
    }
    private void UpdateTrack()
    {
        _cover.Source = _vm.CurrentArtwork; _title.Text = _vm.CurrentTitle; _artist.Text = _vm.CurrentArtist;
        // 换封面不改变歌词集合与视口；歌词自身通过集合变更单独刷新。
    }
    private void ResizeLayout()
    {
        var narrow = Bounds.Width < 720;
        // 封面和文字的中心只随窗口改变；固定两行标题与一行歌手，换曲不改变整组高度。
        _title.MaxLines = 2; _title.LineHeight = narrow ? 27 : 35; _title.Height = _title.LineHeight * 2;
        _artist.MaxLines = 1; _artist.LineHeight = _artist.Height = 22;
        var artSize = Math.Clamp(Bounds.Width * (narrow ? .27 : .30), 130, 350);
        artSize = Math.Min(artSize, Math.Max(70, Bounds.Height - 158));
        _art.Width = _art.Height = artSize; _title.FontSize = narrow ? 20 : 26;
        _layout.ColumnDefinitions[0].Width = new GridLength(narrow ? .36 : .43, GridUnitType.Star);
        _layout.ColumnDefinitions[1].Width = new GridLength(narrow ? .64 : .57, GridUnitType.Star);
        MeasureLines(false);
        var viewport = _scroll?.Viewport.Height > 0 ? _scroll.Viewport.Height : _right.Bounds.Height;
        _spacerHeight = Math.Max(0, viewport / 2 - RowHeight(0) / 2);
        _trailingSpacerHeight = Math.Max(0, viewport / 2 - RowHeight(_vm.LyricLines.Count - 1) / 2);
        UpdateSpacing();
        AttachScroll(); if (!_previewing) CenterActiveLine();
    }
    private void AttachScroll()
    {
        var scroll = _list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (ReferenceEquals(scroll, _scroll)) return;
        if (_scroll is not null) _scroll.ScrollChanged -= ScrollChanged;
        _scroll = scroll; if (_scroll is not null) { _scroll.ScrollChanged += ScrollChanged; _scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden; _scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled; }
    }
    private void ScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (e.ViewportDelta.Y != 0 || e.ExtentDelta.Y != 0)
        {
            var next = Math.Max(0, _scroll!.Viewport.Height / 2 - RowHeight(0) / 2);
            var tail = Math.Max(0, _scroll.Viewport.Height / 2 - RowHeight(_vm.LyricLines.Count - 1) / 2);
            if (Math.Abs(next - _spacerHeight) > .5 || Math.Abs(tail - _trailingSpacerHeight) > .5) { _spacerHeight = next; _trailingSpacerHeight = tail; UpdateSpacing(); }
            if (!_previewing) CenterActiveLine();
        }
    }
    private void FollowPosition()
    {
        var actual = _vm.PlaybackPosition;
        var predicted = PlaybackWordTime() - _vm.Settings.LyricOffset;
        // 小幅后端采样抖动不让填色倒退；主动回退或大幅跳转立即采用真实位置。
        _wordSample = !_vm.IsPlaying || actual < _lastPlaybackSample - .025 || Math.Abs(predicted - actual) > .3
            ? actual : Math.Clamp(predicted, actual, actual + .12);
        _lastPlaybackSample = actual; _wordSampleAt = Stopwatch.GetTimestamp();
        FollowLyricTime(PlaybackWordTime()); RefreshWordColors(); ScheduleFrame();
    }
    private void FollowLyricTime(double time)
    {
        // 正常帧停留在同一句时无需重扫整份歌词；跨行或跳转才重新定位。
        if (_activeIndex >= 0 && _activeIndex < _vm.LyricLines.Count
            && _vm.LyricLines[_activeIndex].Seconds <= time
            && (_activeIndex + 1 >= _vm.LyricLines.Count || _vm.LyricLines[_activeIndex + 1].Seconds > time)) return;
        var index = -1;
        for (var i = 0; i < _vm.LyricLines.Count; i++) if (_vm.LyricLines[i].Timed && _vm.LyricLines[i].Seconds <= time) index = i;
        index = _vm.LyricLines.Count == 0 ? -1 : Math.Max(0, index);
        if (_activeIndex == index) { if (_initialCenter) CenterActiveLine(); return; }
        _activeIndex = index; _list.SelectedIndex = index; RefreshWordColors(); CenterActiveLine();
    }
    private void CenterActiveLine()
    {
        if (_activeIndex < 0 || _disposed || _previewing || _preparingEntrance) return;
        var index = _activeIndex;
        var request = ++_centerRequest;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || _previewing || _preparingEntrance || request != _centerRequest || _activeIndex != index) return;
            AttachScroll();
            if (_scroll is null) return;
            if (_scroll.Viewport.Height <= 0 || _scroll.Extent.Height <= 0) return;
            if (_initialCenter)
            {
                StopScroll(); _list.ScrollIntoView(index); _list.UpdateLayout();
                _scroll.Offset = new Vector(0, ActiveCenterOffset(index)); _initialCenter = false;
            }
            else StartScroll(ActiveCenterOffset(index));
        }, DispatcherPriority.Render);
    }
    /// <summary>在首帧或转场快照之前同步实现当前行并居中；只进行有界布局，不推进消息循环或等待动画。</summary>
    internal bool PrepareEntrance()
    {
        if (_disposed || _preparingEntrance) return false;
        _preparingEntrance = true; ++_centerRequest; StopScroll();
        try
        {
            AttachScroll(); FollowPosition();
            if (_activeIndex < 0) return _entrancePrepared = true;
            // ScrollIntoView 先实现目标容器，随后按实际位置居中，不能依赖未实现行的高度估计。
            for (var pass = 0; pass < 3; pass++)
            {
                ResizeLayout(); _list.UpdateLayout(); AttachScroll();
                if (_scroll is null || _scroll.Viewport.Height <= 0) return false;
                _list.ScrollIntoView(_activeIndex); _list.UpdateLayout();
                if (_list.ContainerFromIndex(_activeIndex) is null) continue;
                _scroll.Offset = new Vector(0, ActiveCenterOffset(_activeIndex)); _list.UpdateLayout();
            }
            _entrancePrepared = _list.ContainerFromIndex(_activeIndex) is not null;
            if (_entrancePrepared) _initialCenter = false;
            RefreshWordColors();
            return _entrancePrepared;
        }
        finally { ++_centerRequest; _preparingEntrance = false; }
    }
    private double ActiveCenterOffset(int index)
    {
        if (_scroll is null || _list.ContainerFromIndex(index) is not { } row || row.TranslatePoint(new Point(0, row.Bounds.Height / 2), _scroll) is not { } center) return CenterOffset(index);
        return Math.Clamp(_scroll.Offset.Y + center.Y - _scroll.Viewport.Height / 2, 0, Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height));
    }
    /// <summary>恢复焦点立即定位真实当前行，取消失焦前的歌词预览等待。</summary>
    public void RestorePlaybackFocus()
    {
        _previewSettled.Stop(); _resumeFollow.Stop(); StopScroll(); _previewing = false; _seek.IsVisible = false;
        if (_lyricsRefreshPending) { _lyricsRefreshPending = false; RebuildLyrics(); }
        _initialCenter = true; _activeIndex = -1; AttachScroll(); ResizeLayout(); FollowPosition();
    }
    private void RefreshWordColors()
    {
        if (_disposed || !IsVisible) return;
        var time = PlaybackWordTime();
        foreach (var text in _realizedLines) UpdateWordColor(text, time);
    }
    private double PlaybackWordTime() => _wordSample + (_vm.IsPlaying ? Math.Min(.2, Stopwatch.GetElapsedTime(_wordSampleAt).TotalSeconds) : 0) + _vm.Settings.LyricOffset;
    private void UpdateWordColor(KaraokeLine text, double time)
    {
        if (text.Tag is not ValueTuple<LyricLine, bool> tag || tag.Item1 is null) return;
        // 相同歌词重载会生成新 record，显示快照按值相等保留旧行控件；高亮必须使用同一相等语义。
        // 不能只比较对象引用，否则普通 LRC 重载后整页都不再命中当前行，直到重新打开页面。
        var active = _activeIndex >= 0 && _activeIndex < _vm.LyricLines.Count && _vm.LyricLines[_activeIndex] == tag.Item1;
        text.UpdateTimed(tag.Item2 ? tag.Item1.Translation : tag.Item1.Text, [], time, active, active ? LyricsService.LineCharacterProgress(tag.Item1, time, tag.Item2) : 0);
    }
    /// <summary>使用屏幕渲染节奏，暂停且不滚动时停止请求帧；页面释放后回调不再重排。</summary>
    private void ScheduleFrame()
    {
        if (_framePending || _disposed || !IsVisible || !_owner.IsVisible || _owner.WindowState == WindowState.Minimized
            || !(_scrollAnimating || _vm.IsPlaying && _vm.LyricLines.Count > 0)) return;
        var top = TopLevel.GetTopLevel(this); if (top is null) return;
        _framePending = true;
        top.RequestAnimationFrame(_ =>
        {
            _framePending = false;
            if (_disposed || !IsVisible || !_owner.IsVisible || _owner.WindowState == WindowState.Minimized) return;
            if (_scrollAnimating) AnimateScroll();
            FollowLyricTime(PlaybackWordTime()); RefreshWordColors(); ScheduleFrame();
        });
    }
    private void StopScroll() { _scrollAnimating = false; _scrollVelocity = 0; }
    private void AnimateScroll()
    {
        if (_disposed || _scroll is null || _touchScrolling) { StopScroll(); return; }
        var amount = Math.Clamp(Stopwatch.GetElapsedTime(_animationStarted).TotalSeconds / _animationDuration, 0, 1);
        var t2 = amount * amount; var t3 = t2 * amount;
        // Hermite 曲线保留打断时的速度并在终点减速到零，虚拟化修正不会让滚动反复起步。
        var next = (2 * t3 - 3 * t2 + 1) * _animationFrom + (t3 - 2 * t2 + amount) * _animationInitialVelocity * _animationDuration + (-2 * t3 + 3 * t2) * _animationTo;
        var now = Stopwatch.GetTimestamp(); var dt = Stopwatch.GetElapsedTime(_lastScrollFrame, now).TotalSeconds;
        if (dt > 0) _scrollVelocity = (next - _scroll.Offset.Y) / dt;
        _lastScrollFrame = now; _scroll.Offset = new Vector(0, next);
        if (amount >= 1) { StopScroll(); if (_previewing) ShowPreviewSeek(); }
    }
    private double _animationInitialVelocity;
    private double RowHeight(int index) => index >= 0 && index < _rowHeights.Length ? _rowHeights[index] : LyricRowHeight;
    private double RowOffset(int index) => index >= 0 && index < _rowOffsets.Length ? _rowOffsets[index] : index * LyricRowHeight;
    private double CenterOffset(int index) => Math.Clamp(_spacerHeight + RowOffset(index) + RowHeight(index) / 2 - (_scroll?.Viewport.Height ?? 0) / 2, 0, Math.Max(0, (_scroll?.Extent.Height ?? 0) - (_scroll?.Viewport.Height ?? 0)));
    private void StartScroll(double target)
    {
        if (_scroll is null) return;
        if (_scrollAnimating && Math.Abs(target - _animationTo) < .75) return;
        var distance = target - _scroll.Offset.Y;
        if (!InterfaceMotion.IsEnabled || Math.Abs(distance) < .5)
        { StopScroll(); _scroll.Offset = new Vector(0, target); if (_previewing) ShowPreviewSeek(); return; }
        _animationDuration = Math.Clamp(.30 + Math.Abs(distance) / 1500, .34, .52);
        _animationInitialVelocity = Math.Sign(_scrollVelocity) == Math.Sign(distance)
            ? Math.Sign(distance) * Math.Min(Math.Abs(_scrollVelocity), 3 * Math.Abs(distance) / _animationDuration) : 0;
        _animationFrom = _scroll.Offset.Y; _animationTo = target;
        _animationStarted = _lastScrollFrame = Stopwatch.GetTimestamp(); _scrollAnimating = true; ScheduleFrame();
    }
    private int NearestIndex()
    {
        var center = (_scroll?.Offset.Y ?? 0) + (_scroll?.Viewport.Height ?? 0) / 2 - _spacerHeight;
        var nearest = 0; var distance = double.MaxValue;
        for (var i = 0; i < _vm.LyricLines.Count; i++) { var delta = Math.Abs(RowOffset(i) + RowHeight(i) / 2 - center); if (delta < distance) { nearest = i; distance = delta; } }
        return nearest;
    }
    private void MeasureLines(bool force)
    {
        var width = Math.Max(80, (_list.Bounds.Width > 0 ? _list.Bounds.Width : _right?.Bounds.Width > 0 ? _right.Bounds.Width : 400) - 48);
        if (!force && Math.Abs(width - _measuredWidth) < 1 && _rowHeights.Length == _vm.LyricLines.Count) return;
        _measuredWidth = width; _rowHeights = new double[_vm.LyricLines.Count]; _rowOffsets = new double[_rowHeights.Length]; var offset = 0d;
        double Measure(string text, double size, double lineHeight)
        {
            var block = new TextBlock { Text = text, FontSize = size, FontFamily = _owner.FontFamily, FontWeight = size == 23 ? FontWeight.SemiBold : FontWeight.Normal, TextWrapping = TextWrapping.Wrap, LineHeight = lineHeight };
            block.Measure(new Size(width, double.PositiveInfinity)); return block.DesiredSize.Height;
        }
        for (var i = 0; i < _rowHeights.Length; i++)
        {
            var line = _vm.LyricLines[i]; var height = Measure(line.Text, 23, 31) + (string.IsNullOrWhiteSpace(line.Translation) ? 0 : 7 + Measure(line.Translation, 17, 24)) + 10;
            _rowOffsets[i] = offset; _rowHeights[i] = Math.Max(LyricRowHeight, Math.Ceiling(height)); offset += _rowHeights[i];
        }
        foreach (var item in _list.GetVisualDescendants().OfType<ListBoxItem>())
            if (item.DataContext is LyricLine line && item.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "LyricRow") is { } row) { var index = _vm.LyricLines.IndexOf(line); row.Height = RowHeight(index); }
    }
    private void MovePreview(int step)
    {
        AttachScroll(); BeginPreview();
        _previewIndex = Math.Clamp(_previewIndex + step, 0, Math.Max(0, _vm.LyricLines.Count - 1));
        StartScroll(CenterOffset(_previewIndex));
    }
    private void BeginPreview()
    {
        if (_vm.LyricLines.Count == 0) return;
        AttachScroll(); if (!_previewing) _previewIndex = NearestIndex();
        _previewing = true; _previewLine = null; _seek.IsVisible = false;
        StopScroll();
        _previewSettled.Stop(); _previewSettled.Start(); _resumeFollow.Stop(); _resumeFollow.Start();
    }
    private void FindPreviewLine()
    {
        if (!_previewing || _disposed || _touchScrolling) return;
        AttachScroll(); _previewIndex = NearestIndex(); StartScroll(CenterOffset(_previewIndex));
    }
    private void ShowPreviewSeek()
    {
        if (!_previewing || _vm.LyricLines.Count == 0) return;
        _previewLine = _vm.LyricLines[_previewIndex];
        _seek.RenderTransform = null; _seek.IsVisible = _previewLine.Timed;
    }
    private void SeekPreview()
    {
        if (_previewLine is not { Timed: true } line) return;
        _vm.Seek(line.Seconds - _vm.Settings.LyricOffset);
        if (!_vm.IsPlaying) _vm.TogglePlayPauseCommand.Execute(null);
        ResumeFollow();
    }
    private void UpdateSpacing()
    {
        foreach (var panel in _list.GetVisualDescendants().OfType<VirtualizingStackPanel>()) panel.Margin = new Thickness(0, _spacerHeight, 0, _trailingSpacerHeight);
    }
    private void ResumeFollow()
    {
        _previewSettled.Stop(); _resumeFollow.Stop(); _previewing = false; _previewLine = null; _seek.IsVisible = false;
        _activeIndex = -1; FollowPosition();
    }
    private void LyricPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Control control && (control is ScrollBar || control.GetVisualAncestors().OfType<ScrollBar>().Any())) { BeginPreview(); return; }
        if (e.Pointer.Type == PointerType.Touch || e.GetCurrentPoint(_list).Properties.IsLeftButtonPressed) { _lastTouch = e.GetPosition(_list); _touchScrolling = false; e.Pointer.Capture(_list); e.Handled = true; }
    }
    private void LyricPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_lastTouch is not { } previous) return;
        var point = e.GetPosition(_list); var delta = previous.Y - point.Y;
        if (!_touchScrolling && Math.Abs(delta) < 4) return;
        _lastTouch = point; _touchScrolling = true; BeginPreview(); AttachScroll();
        if (_scroll is not null) _scroll.Offset = new Vector(_scroll.Offset.X, Math.Clamp(_scroll.Offset.Y + delta, 0, Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height)));
        e.Handled = true;
    }
    private void LyricPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_lastTouch is null) return;
        _lastTouch = null; _touchScrolling = false; e.Pointer.Capture(null); e.Handled = true;
        if (_previewing) { _previewSettled.Stop(); FindPreviewLine(); }
    }
    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        _vm.PropertyChanged -= Changed; _vm.LyricLines.CollectionChanged -= LyricsChanged; L10n.LanguageChanged -= LanguageChanged;
        _vm.SettingsChanged -= SettingsChanged;
        if (_accentBrush != null) _accentBrush.PropertyChanged -= AccentFrame;
        _previewSettled.Stop(); _resumeFollow.Stop(); StopScroll();
        if (_scroll is not null) _scroll.ScrollChanged -= ScrollChanged;
        _cover.Source = null; _list.ItemsSource = null; _displayLines.Clear();
        _realizedLines.Clear();
    }
}
