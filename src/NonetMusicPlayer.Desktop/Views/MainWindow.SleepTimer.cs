using Avalonia.Threading;
using NonetMusicPlayer.Core.Commands;
using Avalonia.Controls;
using NonetMusicPlayer.Desktop.Services;

namespace NonetMusicPlayer.Desktop.Views;

public sealed partial class MainWindow
{
    // 倒计时属于本次应用会话，切换页面、重建设置或隐藏到托盘都不会重新计时。
    private System.Threading.Timer? _sleepClock;
    internal TimeSpan SleepDuration { get; private set; } = TimeSpan.FromMinutes(30);
    internal DateTimeOffset? SleepDeadline { get; private set; }
    internal event EventHandler? SleepChanged;

    internal void SetSleepTimer(TimeSpan? duration)
    {
        if (duration is { } value && (value < TimeSpan.FromMinutes(1) || value > TimeSpan.FromMinutes(PlaybackCommandOptions.MaxMinutes) || value.Ticks % TimeSpan.TicksPerMinute != 0))
            throw new ArgumentOutOfRangeException(nameof(duration));
        _sleepClock?.Dispose(); _sleepClock = null;
        SleepDeadline = null;
        if (duration is { } interval)
        {
            SleepDuration = interval;
            SleepDeadline = DateTimeOffset.UtcNow + interval;
            // 即使托盘状态下没有渲染帧，也按秒唤醒；只在 UI 线程处理当前截止时间。
            _sleepClock = new System.Threading.Timer(_ => Dispatcher.UIThread.Post(CheckSleepTimer), null, 1000, Timeout.Infinite);
        }
        SleepChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task ShowSleepTimerAsync()
    {
        var hours = L10n.T("Desktop.Hours"); var minutes = L10n.T("Desktop.Minutes");
        var useHours = SleepDuration.TotalMinutes % 60 == 0;
        var input = new NumericUpDown { Name = "SleepDuration", Minimum = 1, Maximum = useHours ? PlaybackCommandOptions.MaxMinutes / 60 : PlaybackCommandOptions.MaxMinutes, Increment = 1,
            Value = (decimal)(useHours ? SleepDuration.TotalHours : SleepDuration.TotalMinutes), FormatString = "0", MinHeight = 38 };
        var unit = Ui.Choice([minutes, hours], useHours ? hours : minutes, selected =>
        {
            var value = input.Value ?? 1;
            useHours = selected == hours;
            input.Maximum = useHours ? PlaybackCommandOptions.MaxMinutes / 60 : PlaybackCommandOptions.MaxMinutes;
            input.Value = useHours ? decimal.Ceiling(value / 60) : value * 60;
        });
        unit.Name = "SleepUnit";
        var fields = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
        fields.Children.Add(input); Grid.SetColumn(unit, 1); fields.Children.Add(unit);
        var status = Ui.Text("", 14);
        var panel = Ui.Stack(fields, status);
        var dialog = new PlayerDialog(L10n.T("Desktop.Sleep"), L10n.T("Desktop.SleepHint"), panel, window =>
        {
            if (input.Value is not decimal value || value < 1 || value != decimal.Truncate(value) || value > input.Maximum)
                throw new InvalidDataException(L10n.T("Desktop.SleepInvalid"));
            SetSleepTimer(useHours ? TimeSpan.FromHours((double)value) : TimeSpan.FromMinutes((double)value));
            window.Close();
        }, L10n.T(SleepDeadline.HasValue ? "Desktop.Restart" : "Desktop.Start"))
        { Name = "SleepDialog", DataContext = DataContext, Width = Math.Clamp(Bounds.Width - 36, 340, 430) };
        if (SleepDeadline.HasValue)
        {
            var cancel = Ui.Button("Desktop.Stop", () => { SetSleepTimer(null); dialog.Close(); });
            cancel.Name = "CancelSleepTimer"; panel.Children.Add(cancel);
        }
        void Refresh(object? sender, EventArgs args)
        {
            status.IsVisible = SleepDeadline.HasValue;
            var left = Math.Max(0, (long)Math.Ceiling((SleepDeadline - DateTimeOffset.UtcNow)?.TotalSeconds ?? 0));
            status.Text = L10n.Format("Desktop.Remaining", $"{left / 3600:00}:{left / 60 % 60:00}:{left % 60:00}");
        }
        Refresh(null, EventArgs.Empty);
        SleepChanged += Refresh;
        try { await dialog.ShowDialog(this); }
        finally { SleepChanged -= Refresh; }
    }

    private void CheckSleepTimer()
    {
        if (_sleepClock == null) return;
        // 使用绝对截止时间，系统休眠后也能补上；迁移期间延迟退出，避免中断数据复制。
        if (SleepDeadline <= DateTimeOffset.UtcNow && _vm?.IsMigratingData != true)
        {
            SetSleepTimer(null);
            ExitApplication();
        }
        else
        {
            SleepChanged?.Invoke(this, EventArgs.Empty);
            var left = (SleepDeadline - DateTimeOffset.UtcNow)?.TotalMilliseconds ?? 0;
            _sleepClock?.Change(left <= 0 ? 1000 : Math.Clamp((int)Math.Ceiling(left), 1, 1000), Timeout.Infinite);
        }
    }
}
