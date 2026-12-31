using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NonetMusicPlayer.Core.Audio;
using NonetMusicPlayer.Core.Commands;
using NonetMusicPlayer.Desktop.Models;
using NonetMusicPlayer.Desktop.Services;
using NonetMusicPlayer.Desktop.ViewModels;
using NonetMusicPlayer.Desktop.Views;

/// <summary>背景取色只使用测试生成图片，验证默认值、取消竞态、持久化、主题同步和封面对齐。</summary>
internal static class AppearanceChecks
{
    // 用真实菜单和对话框检查切换单位、手动取消和在托盘设置下到期退出。
    public static void Timer(string output)
    {
        AppBuilder.Configure<NonetMusicPlayer.Desktop.App>().UseSkia().WithInterFont().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
        using var vm = new MainViewModel(new MusicLibraryScanner(new AppStorage(Path.Combine(Path.GetFullPath(output), Guid.NewGuid().ToString("N")))), new FakeAudio());
        vm.Settings.CloseToTray = true; vm.Settings.ConfirmClose = true;
        var window = new MainWindow { DataContext = vm, Width = 700, Height = 510 }; window.Show(); Pump();
        static void Click(Button button) => button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Window Show()
        {
            var button = window.FindControl<Button>("PlayerMore")!;
            Click(button); Pump();
            var menu = button.ContextMenu!;
            var item = menu.Items.OfType<MenuItem>().Single(i => i.Header?.ToString() == L10n.T("Desktop.Sleep"));
            menu.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Escape });
            menu.Close(); Pump(40);
            item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent)); Pump();
            return window.OwnedWindows.Single(w => w.Name == "SleepDialog");
        }
        void Start()
        {
            var dialog = Show();
            var amount = dialog.GetVisualDescendants().OfType<NumericUpDown>().Single();
            var unit = dialog.GetVisualDescendants().OfType<ComboBox>().Single();
            unit.SelectedIndex = 1; Pump(); Check(amount.Value == 1, "Hour conversion");
            unit.SelectedIndex = 0; Pump(); Check(amount.Value == 60 && amount.Minimum == 1 && amount.Increment == 1, "Minute step and minimum");
            amount.Value = 1; Pump();
            Click(dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("primary"))); Pump();
        }
        // 弹窗与终端可相互查看、取消同一个计时器。
        CommandResult Run(string command) { var task = window.Commands.ExecuteAsync(command); Wait(task); return task.Result; }
        Check(Run("sleep start 2 hours").Success && !Run("sleep start 0").Success, "Timer validation");
        var scheduled = Show();
        Check(scheduled.GetVisualDescendants().OfType<NumericUpDown>().Single().Value == 2, "Command deadline shown in hours");
        Click(scheduled.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CancelSleepTimer")); Pump();
        Check(!Run("sleep status").Data!["active"]!.GetValue<bool>(), "Menu cancellation reaches terminal");
        Check(Run("sleep start 30").Success && Run("sleep cancel").Success, "Terminal cancellation reaches menu");
        Start(); var active = Show();
        Click(active.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CancelSleepTimer")); Pump();
        Start();
        var deadline = (DateTimeOffset?)typeof(MainWindow).GetProperty("SleepDeadline", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(window);
        Check((deadline - DateTimeOffset.UtcNow)?.TotalSeconds is > 55 and <= 60, $"One-minute deadline was not set, deadline={deadline}, now={DateTimeOffset.UtcNow}");
        var closed = false; window.Closed += (_, _) => closed = true;
        var start = Environment.TickCount64;
        while (!closed && Environment.TickCount64 - start < 65000) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(20); }
        Check(closed && Environment.TickCount64 - start > 56500, $"One-minute timer must exit the window, closed={closed}, elapsed={Environment.TickCount64 - start}, now={DateTimeOffset.UtcNow}, deadline={deadline}");
        Console.WriteLine("PASS player menu, timer dialog, unit conversion, cancel and timed close");
    }

    public static void Run(string output)
    {
        AppBuilder.Configure<NonetMusicPlayer.Desktop.App>().UseSkia().WithInterFont().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
        var root = Path.Combine(Path.GetFullPath(output), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        var blue = Image("blue.png", new SkiaSharp.SKColor(50, 136, 204), true);
        var red = Image("red.png", new SkiaSharp.SKColor(202, 83, 112), false);
        var transparent = Image("transparent.png", SkiaSharp.SKColors.Transparent, false);
        Check(AppBackgroundService.ExtractAccent(blue) == "#3288CC", "Large white borders do not suppress the representative color.");
        Check(AppBackgroundService.ExtractAccent(transparent) is null, "Fully transparent images have no invented color.");
        var storage = new AppStorage(Path.Combine(root, "data"));
        using var vm = new MainViewModel(new MusicLibraryScanner(storage), new FakeAudio());
        vm.Settings.CloseToTray = false; vm.Settings.ConfirmClose = false;
        Check(!vm.Settings.AccentFromBackground, "Background color extraction is off by default.");
        vm.Settings.BackgroundImagePath = blue; vm.ApplySettings(); Check(vm.Settings.Accent == "#A895FF", "Background alone does not change manual accent.");
        var window = new MainWindow { DataContext = vm }; window.Show(); Pump(); vm.Navigate("settings"); Pump();
        Button ButtonNamed(string name) => window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);
        void Click(string name) { ButtonNamed(name).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); Pump(); }
        using (var frame = window.CaptureRenderedFrame()) frame?.Save(Path.Combine(root, "categories.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        CommandResult Run(string command) { var task = window.Commands.ExecuteAsync(command); Wait(task); return task.Result; }
        Check(Run("settings open playback").Data!["group"]!.GetValue<string>() == "playback" && ButtonNamed("SettingsBack").IsVisible, "Command opens playback");
        Check(!Run("settings open missing").Success && Run("settings back").Success, "Settings command rejects missing group and returns");
        Check(Run("settings accent cover").Success && vm.Settings.AccentFromCover && !vm.Settings.AccentFromBackground, "Cover mode");
        Check(Run("settings accent background").Success && !vm.Settings.AccentFromCover && vm.Settings.AccentFromBackground, "Background mode");
        Check(Run("settings accent manual '#A895FF'").Success && !vm.Settings.AccentFromBackground && vm.Settings.Accent == "#A895FF", "Manual mode");
        Check(Run("player gapless off").Success && !vm.Settings.GaplessPlayback && Run("player gapless on").Success && vm.Settings.GaplessPlayback, "Gapless command");
        Check(!ButtonNamed("SettingsBack").IsVisible, "Settings starts at the category list");
        Click("SettingsGroup_playback");
        Check(ButtonNamed("SettingsBack").IsVisible && Grid.GetColumn(ButtonNamed("SettingsBack")) + 1 == Grid.GetColumn(ButtonNamed("SettingsBackToTop")), "Settings back is next to scroll to top");
        Check(!window.GetVisualDescendants().Any(c => c.Name == "SleepDuration"), "Sleep timer stays in the player menu");
        Click("SettingsBack"); Click("SettingsGroup_appearance");
        var toggle = window.GetVisualDescendants().OfType<ToggleSwitch>().Single(c => c.Name == "AccentFromBackground");
        toggle.IsChecked = true; Wait(vm.BackgroundAccentUpdate);
        Check(vm.Settings.Accent == "#3288CC" && ((ISolidColorBrush)Application.Current!.Resources["AccentBrush"]!).Color == Color.Parse("#3288CC"), "Toggle updates settings and all theme resources immediately.");
        var accent = window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "AccentHex");
        Check(accent.Text == "#3288CC" && !accent.IsEffectivelyEnabled, "Color editor reflects the automatic value.");
        vm.Settings.BackgroundImagePath = red; vm.ApplySettings(); Wait(vm.BackgroundAccentUpdate); Check(vm.Settings.Accent == "#CA5370", "Changing background retriggers extraction.");
        vm.Settings.BackgroundImagePath = blue; vm.ApplySettings(); vm.Settings.BackgroundImagePath = red; vm.ApplySettings(); Wait(vm.BackgroundAccentUpdate); Pump();
        Check(vm.Settings.Accent == "#CA5370", "An obsolete image cannot overwrite the latest background color.");
        vm.Settings.BackgroundImagePath = blue; vm.ApplySettings(); vm.Settings.AccentFromBackground = false; vm.ApplySettings(); Pump();
        Check(vm.Settings.Accent == "#CA5370", "Turning off extraction cancels pending changes.");
        vm.Settings.AccentFromBackground = true; vm.ApplySettings(); Wait(vm.BackgroundAccentUpdate); vm.Settings.BackgroundImagePath = null; vm.ApplySettings();
        Check(vm.Settings.Accent == "#3288CC", "Removing a background keeps the last selected color.");
        vm.Save(); Check(storage.Load().Settings.AccentFromBackground, "Automatic-color preference persists.");
        var dynamicColor = window.GetVisualDescendants().OfType<ToggleSwitch>().Single(c => c.Name == "AccentFromCover");
        dynamicColor.IsChecked = true; Pump();
        Check(vm.Settings.AccentFromCover && !vm.Settings.AccentFromBackground && toggle.IsChecked == false && !accent.IsEffectivelyEnabled, "Only cover extraction is active");
        var cachedCover = Path.Combine(root, "cached.image"); File.Copy(red, cachedCover);
        var shortTitle = new TrackItem("first", "One", "Singer", "Test", "missing.wav", ".wav", 0) { CoverPath = cachedCover };
        var longTitle = new TrackItem("second", new string('歌', 85), "Other", "Test", "missing.wav", ".wav", 0) { CoverPath = blue };
        vm.CurrentTrack = shortTitle; Wait(vm.BackgroundAccentUpdate); Pump(90);
        Color Accent() => ((ISolidColorBrush)Application.Current!.Resources["AccentBrush"]!).Color;
        Check(Accent() == Color.Parse("#CA5370") && vm.Settings.Accent == "#3288CC", $"Cover accent does not replace saved color, active={Accent()}, stored={vm.Settings.Accent}, enabled={vm.Settings.AccentFromCover}, track={vm.CurrentTrack?.CoverPath}");
        vm.Navigate("lyrics"); Pump(95);
        Rect BoundsOf(string name)
        {
            var control = window.GetVisualDescendants().OfType<Control>().Single(c => c.Name == name);
            return new Rect(control.TranslatePoint(default, window)!.Value, control.Bounds.Size);
        }
        var names = new[] { "LyricsArtwork", "LyricsTitle", "LyricsArtist" };
        var initial = names.Select(BoundsOf).ToArray();
        vm.CurrentTrack = longTitle; Wait(vm.BackgroundAccentUpdate); Pump(85);
        Check(Accent() == Color.Parse("#3288CC") && names.Select(BoundsOf).SequenceEqual(initial), "Changing title length keeps cover and labels fixed");
        vm.CurrentTrack = shortTitle; vm.CurrentTrack = longTitle; Wait(vm.BackgroundAccentUpdate); Pump(80);
        Check(Accent() == Color.Parse("#3288CC"), "A cancelled cover cannot override the latest track");
        vm.Navigate("settings"); Pump(); dynamicColor.IsChecked = false; Pump();
        SettingsContract.Validate("accentFromBackground", System.Text.Json.Nodes.JsonValue.Create(true));
        try { SettingsContract.Validate("accentFromBackground", System.Text.Json.Nodes.JsonValue.Create("true")); throw new Exception("Invalid Boolean accepted."); } catch (InvalidDataException) { }
        foreach (var language in new[] { "zh-CN", "en-US", "ja-JP" })
        {
            vm.Settings.Language = language; vm.ApplySettings(); L10n.SetLanguage(language); Pump();
            var text = window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
            Check(text.Contains(L10n.T("Layout.NavigationPositionHint")) && text.Contains(L10n.T("Layout.PlayerPositionHint")), "Both layout descriptions are localized.");
        }
        var dialog = new SongInfoDialog(window, new TrackItem("fixture", "Title", "Artist", "Album", "missing.wav", ".wav", 0)); dialog.Show(window); Pump();
        var cover = dialog.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "SongInfoCover");
        var heading = dialog.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == L10n.T("Common.TrackInformation412578"));
        Check(Math.Abs(cover.TranslatePoint(default, dialog)!.Value.X - heading.TranslatePoint(default, dialog)!.Value.X) < .1, "Song information cover aligns with the left content edge.");
        dialog.Close(); window.Close(); Pump();
        Console.WriteLine("PASS automatic background color default/toggle/replacement/cancellation/persistence, UI theme synchronization, layout descriptions and song-cover alignment.");
        string Image(string name, SkiaSharp.SKColor color, bool whiteBorder)
        {
            using var surface = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(96, 96));
            surface.Canvas.Clear(whiteBorder ? SkiaSharp.SKColors.White : color);
            if (whiteBorder) { using var paint = new SkiaSharp.SKPaint { Color = color }; surface.Canvas.DrawRect(25, 25, 46, 46, paint); }
            using var image = surface.Snapshot(); using var bytes = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100); var path = Path.Combine(root, name); using var stream = File.Create(path); bytes.SaveTo(stream); return path;
        }
    }
    private static void Wait(Task task) { var until = Environment.TickCount64 + 10000; while (!task.IsCompleted) { if (Environment.TickCount64 > until) throw new TimeoutException(); Pump(1); } task.GetAwaiter().GetResult(); Pump(); }
    private static void Pump(int count = 20) { for (var n = 0; n < count; n++) { AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); } }
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private sealed class FakeAudio : IAudioPlayer
    {
        public bool IsAvailable => false; public bool IsPlaying => false; public TimeSpan Position { get; set; } public TimeSpan Duration => TimeSpan.Zero; public float Volume { get; set; }
        public event EventHandler? PlaybackStopped { add { } remove { } }
        public Task LoadAsync(string source, CancellationToken token = default) => Task.CompletedTask;
        public void Play() { } public void Pause() { } public void Stop() { } public void Dispose() { }
    }
}
