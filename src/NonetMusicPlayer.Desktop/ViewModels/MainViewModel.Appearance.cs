using Avalonia.Threading;
using NonetMusicPlayer.Desktop.Models;
using NonetMusicPlayer.Desktop.Services;

namespace NonetMusicPlayer.Desktop.ViewModels;

/// <summary>背景取色与界面、终端和插件共用同一路径；过期结果不能覆盖新背景或新设置。</summary>
public sealed partial class MainViewModel
{
    private CancellationTokenSource? _backgroundAccentCancellation;
    private string? _backgroundAccentKey;
    private AppSettings? _backgroundAccentSettings;
    public Task BackgroundAccentUpdate { get; private set; } = Task.CompletedTask;
    public Task<string?> ExtractBackgroundAccentAsync(CancellationToken token = default)
    {
        var path = Settings.BackgroundImagePath;
        return string.IsNullOrWhiteSpace(path) ? Task.FromResult<string?>(null) : Task.Run(() => AppBackgroundService.ExtractAccent(path, token), token);
    }
    // 封面色仅用于当前播放，不把每首歌的颜色写回用户保存的固定色。
    internal event EventHandler? CoverAccentChanged;
    internal string? CoverAccent { get; private set; }
    private TrackItem? _accentTrack;
    private void ObserveCover(TrackItem? track)
    {
        if (_accentTrack != null) _accentTrack.PropertyChanged -= CoverChanged;
        _accentTrack = track;
        if (track != null) track.PropertyChanged += CoverChanged;
        if (Settings.AccentFromCover) ScheduleBackgroundAccent();
    }
    private void CoverChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(TrackItem.Artwork) && Settings.AccentFromCover)
            ScheduleBackgroundAccent(true);
    }
    private void ScheduleBackgroundAccent(bool force = false)
    {
        var cover = Settings.AccentFromCover;
        var path = cover ? CurrentTrack?.CoverPath : Settings.BackgroundImagePath;
        var key = cover ? "cover:" + path : Settings.AccentFromBackground && !string.IsNullOrWhiteSpace(path) ? path : null;
        if (!force && _backgroundAccentKey == key && ReferenceEquals(_backgroundAccentSettings, Settings)) return;
        if (!cover) CoverAccent = null;
        _backgroundAccentKey = key; _backgroundAccentSettings = Settings;
        _backgroundAccentCancellation?.Cancel(); _backgroundAccentCancellation?.Dispose(); _backgroundAccentCancellation = null;
        if (key is null) { BackgroundAccentUpdate = Task.CompletedTask; return; }
        var tokenSource = _backgroundAccentCancellation = new();
        var settings = Settings;
        BackgroundAccentUpdate = UpdateAsync();
        async Task UpdateAsync()
        {
            try
            {
                var token = tokenSource.Token;
                string? color = null;
                if (cover)
                {
                    try
                    {
                        if (!string.IsNullOrEmpty(path))
                            color = await Task.Run(() => AppBackgroundService.ExtractAccent(path, token, artwork: true), token);
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    { AppLog.Warning("Appearance", "封面取色失败，使用已保存的主题色", error); }
                }
                else color = await ExtractBackgroundAccentAsync(token);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_disposed || tokenSource.IsCancellationRequested || !ReferenceEquals(Settings, settings)) return;
                    if (cover)
                    {
                        if (!settings.AccentFromCover || CurrentTrack?.CoverPath != path || CoverAccent == color) return;
                        CoverAccent = color; CoverAccentChanged?.Invoke(this, EventArgs.Empty);
                        return;
                    }
                    if (!settings.AccentFromBackground || settings.BackgroundImagePath != key) return;
                    if (color is null) return;
                    settings.Accent = color; Save(); SettingsChanged?.Invoke(this, EventArgs.Empty); CompleteOperation("settings.background-accent");
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                await Dispatcher.UIThread.InvokeAsync(() => { if (!_disposed && !tokenSource.IsCancellationRequested) ReportError(L10n.T("Background.AccentFailed"), error); });
            }
        }
    }
}
