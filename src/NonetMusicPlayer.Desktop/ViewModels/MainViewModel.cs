using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Reflection;
using Avalonia.Media.Imaging;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NonetMusicPlayer.Desktop.Models;
using NonetMusicPlayer.Desktop.Controls;
using NonetMusicPlayer.Desktop.Plugins;
using NonetMusicPlayer.Desktop.Services;

namespace NonetMusicPlayer.Desktop.ViewModels;

public sealed partial class MainViewModel : ViewModelBase, IDisposable
{
    private readonly MusicLibraryScanner _scanner;
    private readonly IAudioPlayer _audio;
    private readonly DispatcherTimer _timer;
    private readonly SemaphoreSlim _playGate = new(1);
    private readonly Stack<Action> _undo = new();
    private List<TrackItem> _playingList = [];
    private List<TrackItem> _temporaryTracks = [];
    private readonly HashSet<string> _countedTemporaryIds = new(StringComparer.Ordinal);
    private HashSet<string>? _explicitQueueIds;
    private CancellationTokenSource? _scanCancellation;
    private bool _loadingAudio, _updatingPosition, _disposed;
    private bool _audioLoaded, _resumePending, _syncingFavorites;
    private readonly HashSet<TrackItem> _observedTracks = [];
    private readonly Dictionary<string, string> _sourceSorts = new(StringComparer.Ordinal);
    private string? _lastNotification;
    private DateTimeOffset _lastNotificationTime;
    private readonly List<UserNotificationEventArgs> _startupNotifications = [];
    private long _playRequest;
    private DateTimeOffset _lastSave = DateTimeOffset.UtcNow;
    private string? _maintainedBackground;
    public AppStorage Storage => _scanner.Storage;
    public AppState State { get; }
    public AppSettings Settings => State.Settings;
    public string VersionText { get; } = typeof(MainViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "";
    public LyricsService Lyrics => _scanner.Lyrics;
    public PluginManager Plugins { get; }
    public BulkObservableCollection<TrackItem> VisibleTracks { get; } = [];
    public ObservableCollection<Playlist> Playlists { get; } = [];
    public ObservableCollection<LyricLine> LyricLines { get; } = [];
    public event EventHandler? ViewChanged;
    public event EventHandler? SettingsChanged;
    public event EventHandler? LocatePlayingTrack;
    public event EventHandler? NavigationRequested;
    public event EventHandler<UserNotificationEventArgs>? UserNotification;
    public IReadOnlyList<UserNotificationEventArgs> PendingStartupNotifications => _startupNotifications;
    public bool IsSeeking { get; set; }
    public MainViewModel(MusicLibraryScanner scanner, IAudioPlayer audioPlayer, TimeProvider? timeProvider = null)
    {
        _listeningClock = timeProvider ?? TimeProvider.System;
        _scanner = scanner; _audio = audioPlayer; State = Storage.Load(); Plugins = new(Storage);
        // 插件重载、关闭或更新后不复用旧进程的本机流地址。
        Plugins.LifecycleChanged += (_, _) =>
        {
            if (Dispatcher.UIThread.CheckAccess()) _lanPlaybackSources.Clear();
            else Dispatcher.UIThread.Post(() => _lanPlaybackSources.Clear());
        };
        _listeningJournal = new(Storage.ListeningJournal);
        // 重启时连接均未建立，清除未收藏的远端临时引用，保留正常歌单中的移动歌曲。
        var retainedLan = State.Playlists.SelectMany(p => p.TrackIds).ToHashSet(StringComparer.Ordinal);
        var ephemeralLan = State.RecentTemporaryTracks.Where(t => t.ProviderId?.StartsWith("lan:", StringComparison.Ordinal) == true && !retainedLan.Contains(t.Id)).Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        State.RecentTemporaryTracks.RemoveAll(t => ephemeralLan.Contains(t.Id)); State.History.RemoveAll(ephemeralLan.Contains);
        _maintainedBackground = Storage.Root + "\0" + Settings.BackgroundImagePath;
        TrimHistory();
        AppLog.Initialize(Storage.Root);
        try
        {
            Storage.ListeningJournal.MarkInterrupted(_listeningClock.GetUtcNow());
            foreach (var row in Storage.ListeningJournal.Page("hour", 72)["items"]!.AsArray())
            {
                var saved = System.Text.Json.JsonSerializer.Deserialize<HourlyListeningEntry>(row!.ToJsonString(), AppStorage.Json)!;
                var cached = State.HourlyListeningEntries.FirstOrDefault(e => e.UtcHour == saved.UtcHour);
                if (cached is not null) { cached.Seconds = Math.Max(cached.Seconds, saved.Seconds); cached.PlayCount = Math.Max(cached.PlayCount, saved.PlayCount); }
                else if (saved.UtcHour >= _listeningClock.GetUtcNow().ToUnixTimeSeconds() / 3600 - 71) State.HourlyListeningEntries.Add(saved);
            }
            // 保存升级前仍可取得的小时记录；图表缓存淘汰不删除 SQLite 明细。
            foreach (var entry in State.HourlyListeningEntries) Storage.ListeningJournal.Stage(entry);
        }
        catch (Exception error) { ReportError(L10n.T("Statistics.UnableToRecordHistory"), error); }
        if (!RetiredBackgroundCleanup.Run()) ReportWarning(L10n.T("Background.CleanupFailed"));
        NormalizeRetiredBackground();
        AppBackgroundService.CleanupUnused(Storage, Settings.BackgroundImagePath);
        foreach (var playlist in State.Playlists) Playlists.Add(playlist);
        ApplyLyricsDirectory();
        try { Volume = Settings.Volume; _audio.Volume = (float)(Volume / 100); _audio.DeviceName = Settings.DeviceName; }
        catch (Exception e) { ReportError(L10n.T("Playback.UnableToApplyAudioSettings"), e); }
        VisibleTracks.CollectionChanged += (_, _) => { OnPropertyChanged(nameof(TrackCountText)); OnPropertyChanged(nameof(IsEmptyStateVisible)); };
        if (_audio is Core.Audio.IExtensionAudioHost extensible) extensible.ProcessorBypassed += ExtensionAudioBypassed;
        _audio.PlaybackStopped += PlaybackEnded;
        _audio.PlaybackFailed += PlaybackFailed;
        _audio.OutputDeviceChanged += OutputChanged;
        _audio.OutputDevicesChanged += DevicesChanged;
        ObserveTracks();
        PlayingSourcePage = NormalizeSourcePage(State.LastSourcePage);
        CurrentTrack = State.Tracks.Concat(State.RecentTemporaryTracks).FirstOrDefault(t => t.Id == State.LastTrackId); // 启动时只恢复选择，不自动播放。
        if (CurrentTrack is null && State.LastTemporaryFile is { } temporary && File.Exists(temporary))
        {
            try { CurrentTrack = _scanner.ReadTrack(temporary); _temporaryTracks = [CurrentTrack]; PlayingSourcePage = "temporary"; }
            catch (Exception error) { ReportError(L10n.T("Playback.CouldNotReadTheLastTemporaryAudioFile"), error); }
        }
        if (PlayingSourcePage == "temporary" && CurrentTrack is not null)
        {
            _temporaryTracks = [CurrentTrack];
            if (State.LastTemporaryCounted && State.Tracks.Any(t => t.Id == CurrentTrack.Id)) _countedTemporaryIds.Add(CurrentTrack.Id);
        }
        _updatingPosition = true;
        PlaybackDuration = Math.Max(1, Math.Max(CurrentTrack?.DurationSeconds ?? 0, State.LastPosition));
        PlaybackPosition = CurrentTrack is null ? 0 : Math.Clamp(State.LastPosition, 0, PlaybackDuration);
        _updatingPosition = false;
        _resumePending = CurrentTrack is not null;
        _playingList = OrderPlaybackQueue(SourceTracks(PlayingSourcePage), CurrentTrack);
        // 播放队列可以恢复，但临时搜索页与上次播放来源不应成为启动导航。
        Page = "library"; PageTitle = LocalizedTitleForPage(Page);
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Normal, Tick); _timer.Start();
        if (Plugins.RecoveryMessage is { } pluginWarning) ReportWarning(pluginWarning);
        if (Settings.ValidationWarning is { } settingsWarning) ReportWarning(settingsWarning);
        StatusText = Storage.RecoveryMessage ?? _startupNotifications.LastOrDefault()?.Message ?? L10n.T("Library.ReadyDragSongsIntoAPlaylistOrAddA");
        ApplyFilter();
        ScheduleBackgroundAccent();
    }
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private TrackItem? _currentTrack;
    [ObservableProperty] private double _playbackPosition;
    [ObservableProperty] private double _playbackDuration = 1;
    [ObservableProperty] private double _volume = 80;
    [ObservableProperty] private string _page = "library";
    [ObservableProperty] private string _pageTitle = L10n.T("Library.MusicLibrary");
    [ObservableProperty] private bool _isEditingLayout;
    [ObservableProperty] private string _playingSourcePage = "library";
    public string TrackCountText => string.Format(L10n.T("Common.Tracks"), VisibleTracks.Count);
    public bool IsEmptyStateVisible => !IsBusy && !ShowMusicSearchSpinner && VisibleTracks.Count == 0;
    public string EmptyStateTitle => Page == "cloud-search" ? L10n.T("MusicSearch.Empty") : L10n.T(SearchText.Length > 0 ? L10n.T("Common.NoMatchingSongs") : CurrentPlaylist?.IsSystem == true ? L10n.T("Common.KeepYourFavoriteSongsHere") : L10n.T("Library.MakeMusicPartOfYourDay"));
    public string EmptyStateDescription => Page == "cloud-search" ? "" : L10n.T(SearchText.Length > 0 ? L10n.T("Library.SearchSongsArtistsAlbumsOrSourcesPressEscTo") : L10n.T("Playlists.AddMusicFilesOrDragSongsIntoAPlaylist"));
    public string CurrentTitle => CurrentTrack?.Title ?? L10n.T("Common.ChooseASongToPlay");
    public string CurrentArtist => CurrentTrack?.Artist ?? L10n.T("Statistics.YourMusicYourWay");
    public IImage? CurrentArtwork => CurrentTrack?.Artwork;
    public bool HasCurrentArtwork => CurrentTrack?.HasArtwork == true;
    public string CurrentFavoriteText => CurrentTrack?.FavoriteText ?? "♡";
    public bool CurrentIsFavorite => CurrentTrack?.IsFavorite == true;
    public bool HasCurrentTrack => CurrentTrack is not null;
    public bool IsMuted => Volume <= 0;
    public string VolumeText => $"{Volume:0}%";
    public string PositionText => FormatTime(PlaybackPosition);
    public string DurationText => CurrentTrack is null ? "0:00" : FormatTime(PlaybackDuration);
    public string ModeText => L10n.T(Settings.PlayMode switch { PlayMode.RepeatAll => L10n.T("Playback.RepeatAllAD3221"), PlayMode.RepeatOne => L10n.T("Playback.RepeatOne"), _ => L10n.T("Playback.Shuffle") });
    public string ModeDescription => L10n.T(Settings.PlayMode switch { PlayMode.RepeatAll => L10n.T("Playback.RepeatAll"), PlayMode.RepeatOne => L10n.T("Playback.RepeatOne8CDE79"), _ => L10n.T("Playback.ShuffleF34B7C") });
    public IconKind ModeIcon => Settings.PlayMode switch { PlayMode.RepeatAll => IconKind.RepeatAll, PlayMode.RepeatOne => IconKind.RepeatOne, _ => IconKind.Shuffle };
    public string LibraryPath => string.Join("；", State.MusicFolders);
    public Playlist? CurrentPlaylist => State.Playlists.FirstOrDefault(p => "playlist:" + p.Id == Page);
    public Playlist LikedPlaylist => State.Playlists.First(p => p.IsSystem);
    public string? PlayingPlaylistId => PlayingSourcePage.StartsWith("playlist:", StringComparison.Ordinal) ? PlayingSourcePage[9..] : null;
    public IReadOnlyList<string> AudioDevices => _audio.Devices;
    partial void OnSearchTextChanged(string value) { ApplyFilter(); if (State is not null) CompleteOperation("music.search"); }
    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(IsEmptyStateVisible));
    partial void OnVolumeChanged(double value)
    {
        if (!_loadingAudio && !_disposed) try { _audio.Volume = (float)(value / 100); } catch (Exception e) { ReportError(L10n.T("Playback.UnableToChangeVolume"), e); }
        if (State is not null) Settings.Volume = value;
        OnPropertyChanged(nameof(IsMuted)); OnPropertyChanged(nameof(VolumeText));
        if (State is not null) CompleteOperation("player.volume");
    }
    partial void OnPlaybackPositionChanged(double value)
    {
        OnPropertyChanged(nameof(PositionText));
        if (!_updatingPosition && !_loadingAudio && _audioLoaded && CurrentTrack is not null)
            try { if (value < PlaybackDuration - 8) CancelGapless(); UpdateListeningStatistics(); _audio.Position = TimeSpan.FromSeconds(value); _listeningJournal.Seek(_listeningClock.GetUtcNow(), value); ResetListeningAnchor(); } catch (Exception e) { ReportError(L10n.T("Playback.UnableToSeek"), e); }
    }
    partial void OnPlaybackDurationChanged(double value) => OnPropertyChanged(nameof(DurationText));
    partial void OnCurrentTrackChanged(TrackItem? value)
    {
        ObserveCover(value);
        foreach (var name in new[] { nameof(CurrentTitle), nameof(CurrentArtist), nameof(CurrentArtwork), nameof(HasCurrentArtwork), nameof(CurrentFavoriteText), nameof(CurrentIsFavorite), nameof(HasCurrentTrack) }) OnPropertyChanged(name);
        ReloadLyrics();
        RefreshPlayingRows();
    }
    partial void OnPlayingSourcePageChanged(string value) { OnPropertyChanged(nameof(PlayingPlaylistId)); RefreshPlayingRows(); }
    public void Navigate(string page, string? title = null)
    {
        var request = ++_extensionNavigationRequest;
        page = NormalizeNavigationPage(page);
        // 重复导航不清空筛选、不重建控件，也使先前尚未完成的插件导航失效。
        if (Page == page) return;
        if (page is not ("settings" or "plugins" or "terminal") && Plugins.HasHook("navigation.before")) { _ = NavigateWithHooksAsync(page, title, request); return; }
        NavigateCore(page, title);
    }
    private void NavigateCore(string page, string? title)
    {
        page = NormalizeNavigationPage(page);
        // 钩子可能将请求重定向回当前页，同样保持原页面和滚动位置。
        if (Page == page) return;
        // 浮层/后台扩展没有独立页面，导航命令不能为其创建空白页。
        if (page.StartsWith("plugin:", StringComparison.Ordinal) && Plugins.Installed.Any(p => p.Id == page[7..] && !p.HasPage)) return;
        RecordPlaylistVisit(page);
        Page = page; SearchText = "";
        LeaveMusicSearch(Page);
        // 歌词作为覆盖层展开，背景页面标题保持原值，不能在转场截图前变成“正在播放”。
        if (Page != "lyrics") PageTitle = title ?? LocalizedTitleForPage(Page);
        OnPropertyChanged(nameof(CurrentPlaylist));
        ApplyFilter(); ViewChanged?.Invoke(this, EventArgs.Empty);
        NavigationRequested?.Invoke(this, EventArgs.Empty);
        RequestPlayingTrackLocation();
        CompleteOperation("navigate");
    }
    private static string NormalizeNavigationPage(string page) => page == "favorites" ? "playlist:" + Playlist.LikedId : page == "temporary" ? "library" : page;
    public void ApplyFilter() => ApplyFilterCore(incremental: false);
    private void ApplyFilterCore(bool incremental)
    {
        if (Page is "terminal" or "settings" or "plugins" or "statistics" or "lyrics" || Page.StartsWith("plugin:", StringComparison.Ordinal)) { RefreshPlayingRows(); return; }
        ObserveTracks();
        IEnumerable<TrackItem> tracks = SourceTracks(Page);
        var query = SearchText.Trim();
        if (query.Length > 0)
        {
            // 搜索保持原有文化比较规则，不再为每首歌曲分配四项临时数组。
            var local = L10n.T("Common.Local");
            tracks = tracks.Where(t => t.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || t.Artist.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || t.Album.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || (t.ProviderId ?? local).Contains(query, StringComparison.CurrentCultureIgnoreCase));
        }
        if (incremental) VisibleTracks.SynchronizeOrder(tracks); else VisibleTracks.ReplaceAll(tracks);
        RefreshPlayingRows();
        OnPropertyChanged(nameof(EmptyStateTitle)); OnPropertyChanged(nameof(EmptyStateDescription));
    }
    public async Task<IReadOnlyList<TrackItem>> ImportAsync(IEnumerable<string> paths, bool favorite = false, Playlist? playlist = null, bool autoplay = false)
    {
        RequireEditablePlaylist(playlist);
        if (Plugins.HasHook("import.before") && (await Plugins.EvaluateHooksAsync("import.before", new() { ["playlistId"] = playlist?.Id, ["inputCount"] = paths.Count() })).Cancel) return [];
        if (IsBusy) { ReportWarning(L10n.T("Common.AnImportIsInProgressWaitForItTo")); return []; }
        IsBusy = true; var cancellation = new CancellationTokenSource(); _scanCancellation = cancellation; var inputs = paths.ToArray(); StatusText = L10n.T("Lyrics.ScanningMusicArtworkAndLyrics");
        try
        {
            var prepared = await Plugins.PrepareLocalFilesAsync(inputs, "import", ReportWarning, cancellation.Token);
            var tracks = await Task.Run(() => _scanner.ScanPaths(prepared, cancellation.Token));
            if (_disposed) return [];
            playlist ??= favorite ? LikedPlaylist : CurrentPlaylist;
            if (tracks.Count > 0 && playlist is null)
                playlist = State.Playlists.FirstOrDefault(p => !p.IsSystem && p.Name == L10n.T("Library.ImportedMusic")) ?? CreatePlaylist(L10n.T("Library.ImportedMusic"));
            var added = new List<TrackItem>();
            var existingIds = new Dictionary<string, int>(StringComparer.Ordinal);
            var existingPaths = new Dictionary<string, int>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            for (var i = 0; i < State.Tracks.Count; i++)
            {
                existingIds.TryAdd(State.Tracks[i].Id, i);
                if (State.Tracks[i].ProviderId is null && LocalPath(State.Tracks[i].FilePath) is { } localPath) existingPaths.TryAdd(localPath, i);
            }
            foreach (var track in tracks)
            {
                var old = existingIds.GetValueOrDefault(track.Id, -1);
                if (old < 0 && track.ProviderId is null && LocalPath(track.FilePath) is { } localPath) old = existingPaths.GetValueOrDefault(localPath, -1);
                if (old >= 0)
                {
                    var replaced = State.Tracks[old];
                    // 便携迁移会改变按路径生成的 ID；保留资料库原标识，维护歌单、历史和歌词引用。
                    if (track.Id != replaced.Id)
                    {
                        if (string.IsNullOrWhiteSpace(Lyrics.Read(replaced.Id)) && Lyrics.Read(track.Id) is { Length: > 0 } importedLyrics) Lyrics.Save(replaced.Id, importedLyrics);
                        track.Id = replaced.Id;
                    }
                    track.IsFavorite = replaced.IsFavorite || favorite || playlist?.IsSystem == true;
                    track.LyricsSourcePath = replaced.LyricsSourcePath ?? track.LyricsSourcePath;
                    track.LyricsDisabled = replaced.LyricsDisabled;
                    replaced.PropertyChanged -= TrackChanged; _observedTracks.Remove(replaced);
                    if (CurrentTrack?.Id == track.Id) CurrentTrack = track; replaced.ReleaseArtwork(); State.Tracks[old] = track;
                }
                else { track.IsFavorite = favorite || playlist?.IsSystem == true; added.Add(track); }
            }
            State.Tracks.InsertRange(0, added);
            ObserveTracks();
            InsertPlaylistTracks(LikedPlaylist, tracks.Where(t => t.IsFavorite));
            if (playlist is not null) InsertPlaylistTracks(playlist, tracks);
            RefreshSourceQueue();
            foreach (var path in inputs.Where(Directory.Exists).Select(Path.GetFullPath)) if (!State.MusicFolders.Contains(path)) State.MusicFolders.Add(path);
            ApplyFilter(); Save();
            StatusText = L10n.Format("Common.ImportedSongs", tracks.Count);
            if (_scanner.Warnings.Count > 0) ReportWarning(L10n.Format("Plugins.ImportedSongsFilesCouldNotBeReadCheckTheir", tracks.Count, _scanner.Warnings.Count));
            ViewChanged?.Invoke(this, EventArgs.Empty);
            if (autoplay && tracks.FirstOrDefault() is { } first) await PlayTrackAsync(first, tracks);
            CompleteOperation("playlist.add"); _ = CompleteImportedLyricsAsync(tracks); return tracks;
        }
        catch (OperationCanceledException) { StatusText = L10n.T("Common.ImportCancelledYourLibraryIsUnchanged"); return []; }
        catch (Exception e) { ReportError(L10n.T("Common.ImportFailed"), e); return []; }
        finally { IsBusy = false; cancellation.Dispose(); if (ReferenceEquals(_scanCancellation, cancellation)) _scanCancellation = null; }
    }
    private static string? LocalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.GetFullPath(path); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { return null; }
    }
    public Task LoadFolderAsync(string path) => ImportAsync([path]);
    public async Task PlayTemporaryFilesAsync(IEnumerable<string> paths)
    {
        if (RejectLyricsPlaybackChange()) return;
        if (IsBusy) { ReportWarning(L10n.T("Common.AnImportIsInProgressWaitForItTo")); return; }
        var accepted = Plugins.InputFileExtensions.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = paths.Where(p => File.Exists(p) && accepted.Contains(Path.GetExtension(p))).ToArray();
        if (files.Length == 0) { ReportWarning(L10n.T("Playlists.SelectAPlaylistBeforeAddingMusic")); return; }
        IsBusy = true;
        try
        {
            using var cancellation = new CancellationTokenSource(); _scanCancellation = cancellation;
            var prepared = await Plugins.PrepareLocalFilesAsync(files, "temporary-play", ReportWarning, cancellation.Token);
            var tracks = await Task.Run(() => _scanner.ScanPaths(prepared, cancellation.Token));
            if (_disposed || tracks.Count == 0) return;
            _temporaryTracks = tracks.ToList(); _countedTemporaryIds.Clear();
            await StartTrackAsync(tracks[0], tracks, "temporary", 0);
            if (IsPlaying) CompleteOperation("player.play");
        }
        catch (OperationCanceledException) { StatusText = L10n.T("Common.ImportCancelledYourLibraryIsUnchanged"); }
        catch (Exception error) { ReportError(L10n.T("Playback.CouldNotOpenTemporaryAudio"), error); }
        finally { _scanCancellation = null; IsBusy = false; }
    }
    public void CancelImport() { _cancelFolderPlaylists = true; _scanCancellation?.Cancel(); CompleteOperation("import.cancel"); }
    public async Task PlayTrackAsync(TrackItem? track, IEnumerable<TrackItem>? list = null)
    {
        if (RejectLyricsPlaybackChange()) return;
        if (track is null || _disposed) return;
        var sourcePage = NormalizeSourcePage(Page);
        await StartTrackAsync(track, list?.ToArray(), sourcePage, 0);
        if (IsPlaying) CompleteOperation("player.play");
    }
    private async Task StartTrackAsync(TrackItem? track, IEnumerable<TrackItem>? list, string sourcePage, double resumePosition, bool preserveQueueScope = false)
    {
        await StartTrackWithRecoveryAsync(track, list, sourcePage, resumePosition, preserveQueueScope, false);
    }
    [RelayCommand] private void TogglePlayPause()
    {
        _ = TogglePlayPauseAsync();
    }
    private async Task TogglePlayPauseAsync()
    {
        if (_loadingAudio || _switchingOutput) return;
        try { await SetPlayingAsync(!IsPlaying); StatusText = IsPlaying ? L10n.Format("Playback.Playing", ModeDescription) : L10n.T("Playback.PausedPressPlayToResume"); }
        catch (Exception e) { IsPlaying = false; ReportError(L10n.T("Playback.UnableToChangePlaybackState"), e); }
    }
    [RelayCommand] private void PlayPrevious() => PlayRelative(-1, false);
    [RelayCommand] private void PlayNext() => PlayRelative(1, false);
    [RelayCommand] private void StopPlayback()
    {
        CancelGapless();
        Interlocked.Increment(ref _playRequest);
        _playCancellation?.Cancel(); _requestedTrack = null; _lanPlaybackResume = null;
        _failedPlaybackIds.Clear();
        UpdateListeningStatistics();
        try { if (!_loadingAudio) _audio.Pause(); }
        catch (Exception e) { ReportError(L10n.T("Playback.UnableToStopPlayback"), e); }
        _listeningJournal.End("stopped", _listeningClock.GetUtcNow());
        IsPlaying = false; _audioLoaded = false; _resumePending = false;
        ResetListeningAnchor();
        _updatingPosition = true; PlaybackPosition = 0; _updatingPosition = false;
        Save(); StatusText = L10n.T("Playback.PlaybackStopped");
    }
    [RelayCommand] private void CycleMode() => SetPlayMode(Settings.PlayMode == PlayMode.Shuffle ? PlayMode.RepeatAll : (PlayMode)((int)Settings.PlayMode + 1));
    public void SetPlayMode(PlayMode mode)
    {
        if (RejectLyricsPlaybackChange()) return;
        if (!Enum.IsDefined(mode)) return;
        if (Settings.PlayMode == mode) return;
        Settings.PlayMode = mode;
        // 切换随机模式只重排当前播放范围，不受正在浏览的页面影响。
        var queueIds = _playingList.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        _queueManuallyOrdered = false;
        _playingList = OrderPlaybackQueue(mode == PlayMode.Shuffle ? _playingList : SourceTracks(PlayingSourcePage).Concat(_playingList).Where(t => queueIds.Contains(t.Id)), CurrentTrack);
        NotifyPlaybackQueueChanged();
        OnPropertyChanged(nameof(ModeText)); OnPropertyChanged(nameof(ModeIcon)); OnPropertyChanged(nameof(ModeDescription));
        Save(); StatusText = L10n.Format("Playback.PlaybackMode12A803", ModeDescription);
        CompleteOperation("player.mode");
    }
    [RelayCommand] private void ToggleMute() { Volume = Volume == 0 ? _unmutedVolume : RememberVolume(); Save(); }
    private double _unmutedVolume = 80;
    private double RememberVolume() { _unmutedVolume = Volume; return 0; }
    private void PlayRelative(int direction, bool automatic)
        => _ = PlayRelativeSafelyAsync(direction, automatic);
    private async Task PlayRelativeSafelyAsync(int direction, bool automatic)
    {
        try { await PlayRelativeAsync(direction, automatic); }
        catch (Exception error) { ReportError(L10n.T("Playback.UnableToChangePlaybackState"), error); }
    }
    public async Task PlayRelativeAsync(int direction, bool automatic = false)
    {
        AdvanceGapless();
        if (_lyricsPlaybackLease is not null)
        {
            if (automatic) { await SetPlayingAsync(false); return; }
            RejectLyricsPlaybackChange(); return;
        }
        if (_playingList.Count == 0)
        {
            if (CurrentTrack is not null) { StopPlayback(); ReportWarning(L10n.T("Playlists.TheCurrentSourceHasNoAvailableSongsSelectA")); }
            else if (VisibleTracks.FirstOrDefault() is { } first) await PlayTrackAsync(first);
            return;
        }
        var index = _playingList.FindIndex(t => t.Id == (_requestedTrack ?? CurrentTrack)?.Id);
        if (automatic && Settings.PlayMode == PlayMode.RepeatOne) { await StartTrackAsync(CurrentTrack, _playingList.ToArray(), PlayingSourcePage, 0, true); return; }
        var target = index < 0 ? direction > 0 ? 0 : _playingList.Count - 1 : index + direction;
        // 随机模式也沿已生成的队列前进、后退，循环结束前不会重新抽选歌曲。
        target = (target % _playingList.Count + _playingList.Count) % _playingList.Count;
        await StartTrackAsync(_playingList[target], _playingList.ToArray(), PlayingSourcePage, 0, true);
        if (IsPlaying) CompleteOperation(direction < 0 ? "player.previous" : "player.next");
    }
    public void ReloadLyrics()
    {
        LyricLines.Clear(); if (CurrentTrack is null) return;
        try { foreach (var line in LyricsService.Parse(CurrentTrack.LyricsDisabled ? "" : Lyrics.ReadForTrack(CurrentTrack.Id, CurrentTrack.FilePath))) LyricLines.Add(line); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { ReportError(L10n.T("Lyrics.UnableToReadLyricsCheckTheLyricsFolderPermissions"), e); }
    }
    public void ImportLyrics(string path) { if (CurrentTrack is null) throw new InvalidOperationException(L10n.T("Playback.SelectOrPlayASongFirst")); Lyrics.Import(CurrentTrack.Id, path); CurrentTrack.LyricsSourcePath = Path.GetFullPath(path); CurrentTrack.LyricsDisabled = false; ReloadLyrics(); Save(); StatusText = L10n.T("Lyrics.LyricsImportedIntoTheLyricsFolder"); CompleteOperation("lyrics.import"); }
    public void Seek(double seconds)
    {
        if (_loadingAudio || _disposed || CurrentTrack is null) return;
        if (!double.IsFinite(seconds)) { ReportWarning(L10n.T("Playback.PlaybackPositionMustBeAValidNumberOfSeconds")); return; }
        var position = Math.Clamp(seconds, 0, PlaybackDuration);
        try
        {
            // 即使界面显示的值未变化，也向音频后端提交跳转。
            UpdateListeningStatistics();
            if (position < PlaybackDuration - 8) CancelGapless();
            if (_audioLoaded) _audio.Position = TimeSpan.FromSeconds(position);
            else _resumePending = true;
            _listeningJournal.Seek(_listeningClock.GetUtcNow(), position);
            _updatingPosition = true; PlaybackPosition = position; ResetListeningAnchor(); Save();
            CompleteOperation("player.seek");
        }
        catch (Exception error) { ReportError(L10n.T("Playback.UnableToSeek"), error); }
        finally { _updatingPosition = false; }
    }
    public void ApplySettings()
    {
        Settings.Validate();
        if (!Settings.GaplessPlayback) CancelGapless();
        NormalizeRetiredBackground();
        if (_lyricsPlaybackLease is { } lease) Settings.PlayMode = lease.SavedMode;
        if (Settings.ValidationWarning is { } settingsWarning) ReportWarning(settingsWarning);
        try
        {
            if (!_loadingAudio && _audio.DeviceName != Settings.DeviceName) _ = SwitchOutputAsync(Settings.DeviceName);
            TrimHistory();
            ApplyLyricsDirectory();
            ScheduleBackgroundAccent();
            Save(); SettingsChanged?.Invoke(this, EventArgs.Empty); CompleteOperation("settings.set");
            var backgroundKey = Storage.Root + "\0" + Settings.BackgroundImagePath;
            if (_maintainedBackground != backgroundKey && !Storage.IsMigrating)
            {
                _maintainedBackground = backgroundKey;
                AppBackgroundService.CleanupUnused(Storage, Settings.BackgroundImagePath);
            }
        }
        catch (Exception error) { ReportError(L10n.T("Common.UnableToApplySettings"), error); }
    }
    public void ResetSettings()
    {
        var previous = Settings;
        if (previous.StartOnLogin && !SetStartOnLogin(false)) return;
        State.Settings = new AppSettings { LyricsFolder = previous.LyricsFolder, BackupFolder = previous.BackupFolder };
        Volume = Settings.Volume; SetPlayMode(Settings.PlayMode); ApplySettings(); ReloadLyrics(); CompleteOperation("settings.reset");
    }
    /// <summary>旧动态背景仅取消配置引用，不修改原文件或其他外观设置。</summary>
    private void NormalizeRetiredBackground()
    {
        if (!AppBackgroundService.IsRetiredMedia(Settings.BackgroundImagePath)) return;
        Settings.BackgroundImagePath = null;
        ReportWarning(L10n.T("Background.RetiredSetting"));
    }
    /// <summary>只有明确的用户设置操作才写入系统启动注册；失败时保留原设置。</summary>
    public bool SetStartOnLogin(bool enabled)
    {
        try { AutoStartService.SetEnabled(enabled); Settings.StartOnLogin = enabled; ApplySettings(); return true; }
        catch (Exception error) { ReportError(L10n.T("Startup.ChangeFailed"), error); return false; }
    }
    private void ApplyLyricsDirectory()
    {
        try
        {
            var folder = string.IsNullOrWhiteSpace(Settings.LyricsFolder) ? Storage.DefaultLyricsFolder : Path.GetFullPath(Settings.LyricsFolder);
            Directory.CreateDirectory(folder); Lyrics.Folder = folder;
            if (!string.IsNullOrWhiteSpace(Settings.LyricsFolder)) Settings.LyricsFolder = folder;
            Lyrics.MirrorFolder = Storage.PendingRoot is { } pending && DataDirectoryService.Contains(Storage.Root, folder) ? DataDirectoryService.Remap(folder, Storage.Root, pending) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Lyrics.Folder = Storage.DefaultLyricsFolder;
            ReportError(L10n.T("Lyrics.TheCustomLyricsFolderIsUnavailableUsingTheDefault"), error);
        }
    }
    public async Task RefreshProviderAsync(PluginManifest plugin)
    {
        EnsureNotMigratingData();
        if (IsBusy) return; IsBusy = true; StatusText = L10n.T("Plugins.LoadingTheSourceLibraryThroughItsPlugin");
        try
        {
            var tracks = await Plugins.LoadCatalogAsync(plugin, Lyrics); if (_disposed) return;
            if (plugin.MusicSearch is not null)
            {
                // 搜索型音源的已收藏曲目不属于刷新目录快照，不能因空目录删除用户的云端引用。
                Save(); ApplyFilter(); ViewChanged?.Invoke(this, EventArgs.Empty); StatusText = L10n.Format("Common.SourceUpdatedSongs", tracks.Count); return;
            }
            var favoriteIds = LikedPlaylist.TrackIds.ToHashSet();
            State.Tracks.RemoveAll(t => t.ProviderId == plugin.Id); foreach (var track in tracks) track.IsFavorite = favoriteIds.Contains(track.Id);
            State.Tracks.InsertRange(0, tracks); ObserveTracks(); RefreshSourceQueue();
            // 音源目录同样属于歌单引用模型，否则统计式歌曲浏览不会收录这些曲目。
            var sourceId = "provider:" + plugin.Id;
            var sourcePlaylist = State.Playlists.FirstOrDefault(p => p.Id == sourceId);
            if (sourcePlaylist is null) { sourcePlaylist = new Playlist { Id = sourceId, Name = plugin.Name }; State.Playlists.Add(sourcePlaylist); Playlists.Add(sourcePlaylist); }
            sourcePlaylist.TrackIds = tracks.Select(t => t.Id).ToList(); RefreshSourceQueue();
            Save(); ApplyFilter(); ViewChanged?.Invoke(this, EventArgs.Empty); StatusText = L10n.Format("Common.SourceUpdatedSongs", tracks.Count); CompleteOperation("plugins.refresh");
        }
        catch (Exception e) { ReportError(L10n.T("Common.UnableToLoadTheSourceCheckItsConfigurationAnd"), e); }
        finally { IsBusy = false; }
    }
    public void DisablePlugin(PluginManifest plugin)
    {
        EnsureNotMigratingData();
        if (CurrentTrack?.ProviderId == plugin.Id) StopPlayback(); Plugins.SetEnabled(plugin, false);
        _playingList.RemoveAll(t => t.ProviderId == plugin.Id); NotifyPlaybackQueueChanged(); ApplyFilter(); SettingsChanged?.Invoke(this, EventArgs.Empty); StatusText = L10n.T("Plugins.PluginDisabledAndItsProcessStopped");
    }
    public async Task ImportM3uAsync(string path, Playlist? destination = null)
    {
        RequireEditablePlaylist(destination);
        var lines = File.ReadAllLines(path).Where(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith('#')).ToArray();
        if (lines.Length > 50000) throw new InvalidDataException(L10n.T("Playlists.APlaylistImportCannotExceedSongs"));
        var entries = lines.Where(l => !Uri.TryCreate(l, UriKind.Absolute, out var uri) || uri.IsFile).Select(l => Uri.TryCreate(l, UriKind.Absolute, out var uri) && uri.IsFile ? uri.LocalPath : Path.IsPathRooted(l) ? l : Path.Combine(Path.GetDirectoryName(path)!, l)).ToArray();
        var tracks = await ImportAsync(entries); if (tracks.Count == 0) return;
        // 终端可指定已有歌单，图形界面省略参数时仍按原流程新建。
        var playlist = destination ?? CreatePlaylist(Path.GetFileNameWithoutExtension(path)); var ids = tracks.ToDictionary(t => t.FilePath, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var entry in entries) if (ids.TryGetValue(Path.GetFullPath(entry), out var track)) playlist.TrackIds.Add(track.Id);
        playlist.TrackIds = playlist.TrackIds.Distinct().ToList(); Save(); Navigate("playlist:" + playlist.Id); CompleteOperation("playlist.import");
    }
    public void ExportM3u(string path, Playlist? source = null)
    {
        var tracks = source is null ? (IEnumerable<TrackItem>)VisibleTracks : source.TrackIds.Select(id => State.Tracks.FirstOrDefault(t => t.Id == id)).OfType<TrackItem>();
        AppStorage.AtomicWrite(path, "#EXTM3U\n" + string.Join('\n', tracks.Where(t => t.ProviderId is null).Select(t => $"#EXTINF:{(int)t.DurationSeconds},{t.Artist} - {t.Title}\n{t.FilePath}")) + "\n");
        CompleteOperation("playlist.export");
    }
    private void PlaybackEnded(object? sender, EventArgs e)
    {
        var request = Interlocked.Read(ref _playRequest);
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || _loadingAudio || _requestedTrack is not null || !_audioLoaded || request != Interlocked.Read(ref _playRequest)) return;
            if (e is AudioPlaybackEndedEventArgs ended && ended.PlaybackGeneration != 0 && ended.PlaybackGeneration != _audio.PlaybackGeneration) return;
            try { if (_audio.IsPlaying) return; AdvanceGapless(); UpdateListeningStatistics(); _listeningJournal.End("completed", _listeningClock.GetUtcNow()); IsPlaying = false; _failedPlaybackIds.Clear(); PlayRelative(1, true); }
            catch (Exception error) { ReportError(L10n.T("Playback.UnableToAdvanceToTheNextSong"), error); }
        });
    }
    private void PlaybackFailed(object? sender, AudioPlaybackErrorEventArgs e)
    {
        var request = Interlocked.Read(ref _playRequest);
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || _loadingAudio || _requestedTrack is not null || request != Interlocked.Read(ref _playRequest)) return;
            if (_lanPlaybackResume is { } network && network.Track == CurrentTrack?.Id) return;
            if (e.PlaybackGeneration != 0 && e.PlaybackGeneration != _audio.PlaybackGeneration) return;
            try { if (_audio.IsPlaying) return; }
            catch (Exception error) { AppLog.Warning("Audio", "旧错误事件校验失败", error); }
            AdvanceGapless();
            var canRecover = _audioLoaded;
            UpdateListeningStatistics();
            _audioLoaded = false; IsPlaying = false; _resumePending = CurrentTrack is not null;
            _listeningJournal.End("playback-error", _listeningClock.GetUtcNow());
            ReportError(L10n.T("Playback.PlaybackFailed987DF3"), new InvalidOperationException(e.Message));
            if (canRecover) RecoverRuntimeFailure();
        });
    }
    private void Tick(object? sender, EventArgs e)
    {
        if (_loadingAudio || _disposed) return;
        try
        {
            AdvanceGapless();
            UpdateListeningStatistics();
            _updatingPosition = true;
            if (_audioLoaded && !IsSeeking && _audio.Duration.TotalSeconds > 0) { PlaybackPosition = _audio.Position.TotalSeconds; PlaybackDuration = Math.Max(1, _audio.Duration.TotalSeconds); }
            IsPlaying = _audioLoaded && _audio.IsPlaying;
            if (IsPlaying) PrepareGapless();
            if (IsPlaying && PlaybackPosition >= _recoveryStartPosition + 3) _failedPlaybackIds.Clear();
            if (DateTimeOffset.UtcNow - _lastSave > TimeSpan.FromSeconds(Storage.ListeningJournal.HasPending ? 5 : 15)) { Save(playbackOnly: true); _lastSave = DateTimeOffset.UtcNow; }
        }
        catch (Exception error) { _audioLoaded = false; IsPlaying = false; _resumePending = CurrentTrack is not null; ReportError(L10n.T("Playback.UnableToReadPlaybackState"), error); }
        finally { _updatingPosition = false; }
    }
    /// <summary>焦点恢复立即同步后端时钟，不等待节流计时器或异步页面重建。</summary>
    public void RefreshPlaybackState() => Tick(this, EventArgs.Empty);
    public void Save(bool playbackOnly = false)
    {
        if (!playbackOnly && _lanServer is not null) RefreshLocalLanCatalog();
        State.LastTrackId = CurrentTrack?.Id; State.LastPosition = PlaybackPosition;
        State.LastTemporaryFile = PlayingSourcePage == "temporary" && CurrentTrack?.ProviderId is null ? CurrentTrack?.FilePath : null;
        State.LastTemporaryCounted = PlayingSourcePage == "temporary" && CurrentTrack is not null && _countedTemporaryIds.Contains(CurrentTrack.Id);
        State.LastSourcePage = PlayingSourcePage; State.LastPlaylistId = PlayingPlaylistId;
        try { Storage.Save(State, playbackOnly); } catch (Exception e) { ReportError(L10n.T("Plugins.UnableToSaveSettingsCheckDataFolderPermissionsAnd"), e); }
    }
    public void ReportError(string action, Exception exception)
    {
        ++ErrorRevision;
        // 用户可见状态不得包含音源 URL 或会话令牌。
        action = L10n.T(action);
        StatusText = AppLog.Redact(L10n.T(action) + ": " + L10n.T(exception is InvalidDataException or InvalidOperationException or FileNotFoundException ? exception.Message : exception is OperationCanceledException ? L10n.T("Common.TheRequestTimedOutOrWasCancelledTryAgain") : L10n.T("Plugins.TheOperationFailedCheckPermissionsFilesOrConnectionsAnd")));
        AppLog.Error("Client", action, exception); NotifyUser(L10n.T(action), StatusText, false);
        OperationCompleted?.Invoke(this, NonetMusicPlayer.Core.Commands.CommandResults.Failed("operation", StatusText));
    }
    public void ReportWarning(string message)
    {
        StatusText = AppLog.Redact(L10n.T(message)); AppLog.Warning("Client", message); NotifyUser(L10n.T("Common.Notice"), StatusText, true);
    }
    public void ReportSuccess(string message) => NotifyUser(L10n.T("Common.Notice"), message, false, success: true);

    private void NotifyUser(string title, string message, bool warning, bool success = false)
    {
        if (UserNotification is null)
        {
            if (_startupNotifications.Count < 16 && !_startupNotifications.Any(item => item.Message == message)) _startupNotifications.Add(new(title, message, warning));
            return;
        }
        if (!success && _lastNotification == message && DateTimeOffset.UtcNow - _lastNotificationTime < TimeSpan.FromSeconds(30)) return;
        _lastNotification = message; _lastNotificationTime = DateTimeOffset.UtcNow;
        try { UserNotification?.Invoke(this, new(title, message, warning) { IsSuccess = success }); }
        catch (Exception error) { AppLog.Error("UI", "显示错误提示失败", error); }
    }
    public void PublishStartupNotifications()
    {
        if (UserNotification is null) return;
        var pending = _startupNotifications.ToArray(); _startupNotifications.Clear();
        foreach (var notification in pending) NotifyUser(notification.Title, notification.Message, notification.IsWarning);
    }
    private static string FormatTime(double seconds) => TimeSpan.FromSeconds(double.IsFinite(seconds) ? Math.Max(0, seconds) : 0).ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss");
    public void Dispose()
    {
        if (_disposed) return;
        // 先取消可能持有音频锁的网络载入，再读取统计时钟，避免退出等待旧音源超时。
        CancelGapless();
        Interlocked.Increment(ref _playRequest); _playCancellation?.Cancel();
        _lyricsPlaybackLease?.Dispose(); UpdateListeningStatistics(); _listeningJournal.End("application-exit", _listeningClock.GetUtcNow()); _disposed = true; _lyricsSearchLifetime.Cancel(); _playCancellation?.Dispose(); _scanCancellation?.Cancel(); _timer.Stop(); Save();
        CancelMusicSearch();
        if (_accentTrack != null) _accentTrack.PropertyChanged -= CoverChanged;
        _backgroundAccentCancellation?.Cancel(); _backgroundAccentCancellation?.Dispose(); CloseLan();
        _audio.PlaybackStopped -= PlaybackEnded; _audio.PlaybackFailed -= PlaybackFailed;
        if (_audio is Core.Audio.IExtensionAudioHost extensible) extensible.ProcessorBypassed -= ExtensionAudioBypassed;
        _audio.OutputDeviceChanged -= OutputChanged; _audio.OutputDevicesChanged -= DevicesChanged;
        try { _audio.Dispose(); Plugins.Dispose(); } catch (Exception error) { AppLog.Error("Shutdown", "关闭播放资源失败", error); }
        foreach (var track in _observedTracks) track.PropertyChanged -= TrackChanged;
        foreach (var track in State.Tracks) track.ReleaseArtwork(); foreach (var playlist in State.Playlists) playlist.ReleaseArtwork();
        AppBackgroundService.Clear();
        AppBackgroundService.CleanupUnused(Storage, Settings.BackgroundImagePath, previousToKeep: 0);
    }
}
