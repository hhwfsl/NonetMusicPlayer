using NonetMusicPlayer.Desktop.Models;
using NonetMusicPlayer.Desktop.Services;

namespace NonetMusicPlayer.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private readonly HashSet<string> _failedPlaybackIds = new(StringComparer.Ordinal);
    private double _recoveryStartPosition;
    private CancellationTokenSource? _playCancellation;
    private TrackItem? _requestedTrack;

    /// <summary>单次播放恢复请求对每首不同歌曲最多尝试一次。</summary>
    private async Task StartTrackWithRecoveryAsync(TrackItem? track, IEnumerable<TrackItem>? list, string sourcePage,
        double resumePosition, bool preserveQueueScope, bool preserveFailures)
    {
        if (track is null || _disposed) return;
        if (_lyricsPlaybackLease is { } restriction && (restriction.Track.Id != track.Id || !restriction.Starting && !preserveQueueScope)) { RejectLyricsPlaybackChange(); return; }
        CancelGapless();
        var request = Interlocked.Increment(ref _playRequest);
        _lanPlaybackResume = null;
        var cancellation = new CancellationTokenSource(); var previous = _playCancellation;
        _playCancellation = cancellation; _requestedTrack = track;
        previous?.Cancel(); previous?.Dispose();
        var token = cancellation.Token; var entered = false;
        try
        {
            if (Plugins.HasHook("playback.before"))
            {
                var decision = await Plugins.EvaluateHooksAsync("playback.before", new() { ["trackId"] = track.Id, ["source"] = sourcePage }, token);
                if (decision.Cancel) return;
                if (decision.Data["trackId"]?.GetValue<string>() is { } selected && selected != track.Id)
                    track = (list ?? SourceTracks(sourcePage)).FirstOrDefault(t => t.Id == selected) ?? track;
                _requestedTrack = track;
            }
            await _playGate.WaitAsync(token); entered = true;
            if (request != Interlocked.Read(ref _playRequest) || _disposed) return;
            if (_lyricsPlaybackLease is { } active && active.Track.Id != track.Id) { RejectLyricsPlaybackChange(); return; }
            UpdateListeningStatistics();
            _listeningJournal.End("track-changed", _listeningClock.GetUtcNow());
            Save(playbackOnly: true);
            if (!preserveFailures) _failedPlaybackIds.Clear();
            var explicitTracks = list?.ToArray();
            if (!preserveQueueScope) _explicitQueueIds = explicitTracks?.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            var queue = explicitTracks ?? SourceTracks(sourcePage).ToArray();
            if (_explicitQueueIds is not null) queue = queue.Where(t => _explicitQueueIds.Contains(t.Id)).ToArray();
            _playingList = queue.DistinctBy(t => t.Id).ToList();
            if (_playingList.All(t => t.Id != track.Id)) _playingList.Add(track);
            if (!preserveQueueScope) { _playingList = OrderPlaybackQueue(_playingList, track); _queueManuallyOrdered = false; }
            NotifyPlaybackQueueChanged();
            _explicitQueueIds?.Add(track.Id);
            PlayingSourcePage = NormalizeSourcePage(sourcePage);
            _loadingAudio = true; _audioLoaded = false; IsPlaying = false;
            _audio.Pause();
            TrackItem? candidate = track;
            while (candidate is not null)
            {
                if (request != Interlocked.Read(ref _playRequest) || _disposed) return;
                try
                {
                    StatusText = L10n.Format("Playback.Loading", candidate.Title);
                    var lan = candidate.ProviderId?.StartsWith("lan:", StringComparison.Ordinal) == true;
                    // 先反馈用户选中的歌曲；封面、歌词等可选资料不进入音频的首播关键路径。
                    CurrentTrack = candidate; _requestedTrack = candidate;
                    _updatingPosition = true;
                    try { PlaybackDuration = Math.Max(1, candidate.DurationSeconds); PlaybackPosition = resumePosition; }
                    finally { _updatingPosition = false; }
                    var source = candidate.ProviderId is null || lan ? candidate.FilePath : await Plugins.ResolveAsync(candidate, token);
                    if (request != Interlocked.Read(ref _playRequest) || _disposed) return;
                    await _audio.LoadAsync(source, token);
                    if (request != Interlocked.Read(ref _playRequest) || _disposed) { _audio.Stop(); return; }
                    _audio.Volume = (float)(Volume / 100);
                    CurrentTrack = candidate;
                    _updatingPosition = true;
                    try
                    {
                        PlaybackDuration = Math.Max(1, _audio.Duration.TotalSeconds);
                        PlaybackPosition = resumePosition >= PlaybackDuration - .05 ? 0 : Math.Clamp(resumePosition, 0, PlaybackDuration);
                        _audio.Position = TimeSpan.FromSeconds(PlaybackPosition);
                    }
                    finally { _updatingPosition = false; }
                    _audioLoaded = true; _resumePending = false; _recoveryStartPosition = PlaybackPosition;
                    _audio.Play(); IsPlaying = true; StartListeningSession();
                    RecordPlayingTrack(candidate, request, token);
                    return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (AudioOutputUnavailableException error)
                {
                    CurrentTrack = candidate; _audioLoaded = false; IsPlaying = false; _resumePending = true;
                    PlaybackPosition = resumePosition; ResetListeningAnchor(); Save();
                    ReportError(L10n.T("Playback.AudioOutputIsUnavailablePlaybackPausedConnectADevice"), error); return;
                }
                catch (Exception error)
                {
                    if (request != Interlocked.Read(ref _playRequest) || _disposed) return;
                    _audioLoaded = false; IsPlaying = false;
                    if (candidate.ProviderId?.StartsWith("lan:", StringComparison.Ordinal) == true && _lanPeers.TryGetValue(candidate.ProviderId[4..], out var peer) && !peer.Reachable)
                    { _resumePending = true; _lanPlaybackResume = (candidate.Id, request, resumePosition); ReportWarning(L10n.T("Lan.Reconnecting")); Save(); return; }
                    _failedPlaybackIds.Add(candidate.Id);
                    try { _audio.Stop(); } catch (Exception stopError) { AppLog.Warning("Audio", "跳过故障音频时停止资源失败", stopError); }
                    ReportError(L10n.Format("Playback.UnableToPlaySkipped", candidate.Title), error);
                    candidate = NextRecoveryTrack(candidate);
                    resumePosition = 0;
                }
            }
            StopUnavailableQueue();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (entered) { _loadingAudio = false; _playGate.Release(); }
            if (ReferenceEquals(_playCancellation, cancellation)) _requestedTrack = null;
        }
    }

    // 无缝交接与普通载入只在音频已经开始输出后更新历史、歌词和资料。
    private void RecordPlayingTrack(TrackItem candidate, long request, CancellationToken token)
    {
        State.History.Remove(candidate.Id); State.History.Insert(0, candidate.Id);
        if (!TrackIndex().ContainsKey(candidate.Id))
        {
            State.RecentTemporaryTracks.RemoveAll(t => t.Id == candidate.Id);
            State.RecentTemporaryTracks.Add(candidate);
        }
        TrimHistory();
        StatusText = L10n.Format("Playback.Playing0CA729", candidate.FormatText, ModeDescription); Save();
        // 最近播放是历史引用的实时投影；成功播放后同步顺序，不导航或重建整页。
        if (Page == "history") ApplyFilterCore(incremental: true); else RefreshPlayingRows();
        RequestPlayingTrackLocation();
        if (candidate.ProviderId is not null) _ = CompletePlaybackMetadataAsync(candidate, request, token);
    }

    /// <summary>资料补全随当前播放请求取消，迟到结果不能覆盖另一首歌的歌词或播放状态。</summary>
    private async Task CompletePlaybackMetadataAsync(TrackItem track, long request, CancellationToken token)
    {
        try
        {
            await Task.Yield(); token.ThrowIfCancellationRequested();
            if (track.ProviderId?.StartsWith("lan:", StringComparison.Ordinal) == true) await PrepareLanTrackAsync(track, token: token);
            else await Plugins.EnrichSourceTrackAsync(track, Lyrics, token);
            if (!token.IsCancellationRequested && !_disposed && request == Interlocked.Read(ref _playRequest) && CurrentTrack?.Id == track.Id)
            { if (Settings.AccentFromCover) ScheduleBackgroundAccent(); ReloadLyrics(); OnPropertyChanged(nameof(CurrentArtwork)); OnPropertyChanged(nameof(HasCurrentArtwork)); Save(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { AppLog.Warning("Playback.Metadata", "可选播放资料补全失败", error); }
    }

    private TrackItem? NextRecoveryTrack(TrackItem? failed)
    {
        var candidates = _playingList.Where(t => !_failedPlaybackIds.Contains(t.Id)).ToArray();
        if (candidates.Length == 0) return null;
        var start = _playingList.FindIndex(t => t.Id == failed?.Id);
        for (var offset = 1; offset <= _playingList.Count; offset++)
        {
            var target = _playingList[(Math.Max(-1, start) + offset) % _playingList.Count];
            if (!_failedPlaybackIds.Contains(target.Id)) return target;
        }
        return null;
    }

    private void RecoverRuntimeFailure()
    {
        if (CurrentTrack is { } failed) _failedPlaybackIds.Add(failed.Id);
        var next = NextRecoveryTrack(CurrentTrack);
        if (next is null) { StopUnavailableQueue(); return; }
        _ = StartTrackWithRecoveryAsync(next, _playingList.ToArray(), PlayingSourcePage, 0, true, true);
    }

    private void StopUnavailableQueue()
    {
        try { _audio.Stop(); } catch (Exception error) { AppLog.Warning("Audio", "不可播放列表停止资源失败", error); }
        _audioLoaded = false; IsPlaying = false; _resumePending = false;
        ResetListeningAnchor(); Save();
        ReportWarning(L10n.T("Playback.NoPlayableSongsRemainInThisListPlaybackStopped"));
    }
}
