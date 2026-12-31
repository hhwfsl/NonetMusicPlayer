using NonetMusicPlayer.Core.Audio;
using NonetMusicPlayer.Core.Commands;
using NonetMusicPlayer.Core.Diagnostics;
using NonetMusicPlayer.Core.Playback;

namespace NonetMusicPlayer.Core.Runtime;

public sealed partial class HeadlessPlayerSession
{
    private sealed record Upcoming(StoredMusicTrack Track, double PreviousDuration);
    private Upcoming? _consumed;
    private CancellationTokenSource? _preloading;

    private void SetPlayingSmoothly(bool play)
    {
        if (_audio is NativeAudioPlayer { ContinuousOutput: true } native) native.SetPlayingSmoothly(play);
        else if (play) _audio.Play();
        else _audio.Pause();
    }

    private void CancelGapless()
    {
        if (_preloading == null) return;
        _preloading.Cancel(); _preloading.Dispose(); _preloading = null;
        if (_audio is NativeAudioPlayer native) native.ClearNext();
    }

    private async Task PrepareGaplessAsync()
    {
        if (_preloading != null || !_loaded || !_audio.IsPlaying || !State.Settings.GaplessPlayback || Current == null ||
            _audio is not NativeAudioPlayer { ContinuousOutput: true } native || _audio.Duration.TotalSeconds <= 0 ||
            (_audio.Duration - _audio.Position).TotalSeconds > 8) return;

        var queue = _queue.Where(Available).DistinctBy(t => t.Id).ToArray();
        if (queue.Length == 0) return;
        var next = State.Settings.PlayMode == PlaybackMode.RepeatOne ? Current : Following(queue, Current.Id, 1);
        if (next == null) return;
        var tag = new Upcoming(next, _audio.Duration.TotalSeconds);
        _preloading = CancellationTokenSource.CreateLinkedTokenSource(_catalogStop.Token);
        var token = _preloading.Token;
        try
        {
            // 插件宿主和资料库由会话锁保护，只有解码与填充缓冲在锁外异步运行。
            var source = next.Metadata.FilePath;
            if (next.ProviderId != null && !IsLanTrack(next))
                source = await Plugins.ResolveAsync(next.ProviderId, next.ProviderTrackId!, token);
            token.ThrowIfCancellationRequested();
            _ = PrimeAsync(source);
            if (next.ProviderId != null) await PrepareTrackResourcesAsync(next, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { AppLog.Warning("CLI", "下一首来源暂不可用，将在切歌时重试", error); }

        async Task PrimeAsync(string source)
        {
            try { await native.PrepareNextAsync(source, tag, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) { if (!token.IsCancellationRequested) AppLog.Warning("CLI", "预读失败，将按常规方式切歌", error); }
        }
    }

    // 连续输出不触发播放结束。按段对象确认一次，单曲循环时也要开启新的统计会话。
    private void AdvanceGapless()
    {
        if (!_loaded || _audio is not NativeAudioPlayer { CurrentSegment: Upcoming segment } ||
            ReferenceEquals(_consumed, segment)) return;
        _consumed = segment;
        CancelGapless();
        var position = _audio.Position.TotalSeconds;
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_listeningAnchor, now).TotalSeconds;
        CreditListening(segment.PreviousDuration, Math.Max(0, elapsed - position));
        CountSession();
        EndListeningRecord("completed");
        _failed.Clear();
        Current = segment.Track;
        _sessionSeconds = 0; _sessionCounted = false;
        StartListeningRecord(); AddHistory(Current);
        _listeningPosition = 0;
        _listeningAnchor = now - (long)(Math.Min(position, elapsed) * System.Diagnostics.Stopwatch.Frequency);
        Save();
        Publish(CommandResults.Completed("player.next"));
    }
}
