using NonetMusicPlayer.Desktop.Models;

namespace NonetMusicPlayer.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private sealed record UpcomingTrack(long Request, TrackItem Track);
    private CancellationTokenSource? _gaplessPreparation;
    private UpcomingTrack? _acknowledgedSegment;

    private void CancelGapless()
    {
        if (_gaplessPreparation == null) return;
        _gaplessPreparation.Cancel(); _gaplessPreparation.Dispose(); _gaplessPreparation = null;
        if (_audio is NativeAudioPlayer native) native.ClearNext();
    }

    // 最后八秒准备当前队列中的下一首。允许拦截播放的插件仍走常规路径，避免绕过钩子。
    private void PrepareGapless()
    {
        if (_gaplessPreparation != null || !Settings.GaplessPlayback || !_audioLoaded || IsSeeking ||
            _requestedTrack != null || _lyricsPlaybackLease != null || CurrentTrack == null || _playingList.Count == 0 ||
            PlaybackDuration - PlaybackPosition > 8 || _audio is not NativeAudioPlayer { ContinuousOutput: true } native ||
            Plugins.HasHook("playback.before")) return;
        var index = _playingList.FindIndex(t => t.Id == CurrentTrack.Id);
        var next = Settings.PlayMode == PlayMode.RepeatOne ? CurrentTrack : _playingList[(index + 1) % _playingList.Count];
        var item = new UpcomingTrack(_playRequest, next);
        _gaplessPreparation = new();
        _ = PrepareAsync(_gaplessPreparation.Token);

        async Task PrepareAsync(CancellationToken token)
        {
            try
            {
                var source = next.ProviderId is null || next.ProviderId.StartsWith("lan:", StringComparison.Ordinal)
                    ? next.FilePath : await Plugins.ResolveAsync(next, token);
                token.ThrowIfCancellationRequested();
                await native.PrepareNextAsync(source, item, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                // 预读失败不能影响当前歌曲，正常到尾时重试并沿用原有故障恢复。
                if (!_disposed && !token.IsCancellationRequested) AppLog.Warning("Playback", "下一首预读未完成，将使用常规切歌", error);
            }
        }
    }

    private void AdvanceGapless()
    {
        if (!_audioLoaded || _audio is not NativeAudioPlayer { CurrentSegment: UpcomingTrack segment } ||
            ReferenceEquals(segment, _acknowledgedSegment) || segment.Request != _playRequest || _requestedTrack != null) return;
        _acknowledgedSegment = segment;
        CancelGapless();
        UpdateListeningStatistics(PlaybackDuration);
        _listeningJournal.End("completed", _listeningClock.GetUtcNow());
        _failedPlaybackIds.Clear();
        CurrentTrack = segment.Track;
        _updatingPosition = true;
        try
        {
            PlaybackDuration = Math.Max(1, _audio.Duration.TotalSeconds);
            PlaybackPosition = _audio.Position.TotalSeconds;
        }
        finally { _updatingPosition = false; }
        _recoveryStartPosition = 0; IsPlaying = _audio.IsPlaying;
        StartListeningSession();
        RecordPlayingTrack(segment.Track, segment.Request, _playCancellation?.Token ?? default);
        CompleteOperation("player.next");
    }
}
