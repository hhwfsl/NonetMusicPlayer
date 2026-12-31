using SoundFlow.Abstracts;
using SoundFlow.Interfaces;
using SoundFlow.Structs;
using NonetMusicPlayer.Core.Diagnostics;
using NonetMusicPlayer.Core.Streaming;

namespace NonetMusicPlayer.Core.Audio;

public sealed partial class NativeAudioPlayer
{
    // 桌面端和独立 CLI 显式启用连续渲染。其他宿主保持原有的 SoundFlow 播放与暂停行为。
    public bool ContinuousOutput { get; init; }
    public object? CurrentSegment => (_player as ContinuousPlayer)?.Active.Tag;
    private readonly HashSet<Task> _preparations = [];
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CountdownEvent _retirements = new(1);
    private ISoundDataProvider? ActiveData => (_player as ContinuousPlayer)?.Active.Data ?? _data;
    private double PlayerTime => _player is ContinuousPlayer player ? player.Position : (_player as SoundPlayerBase)?.Time ?? 0;
    private double PlayerDuration => _player is ContinuousPlayer player ? player.Duration : (_player as SoundPlayerBase)?.Duration ?? 0;
    private bool PlayerRunning => _player is ContinuousPlayer player ? player.Running : (_player as SoundPlayerBase)?.State == SoundFlow.Enums.PlaybackState.Playing;
    private void PauseImmediately()
    {
        if (_player is ContinuousPlayer player) player.Pause();
        else (_player as SoundPlayerBase)?.Pause();
    }
    private bool SeekPlayer(TimeSpan offset)
    {
        if (_player is not ContinuousPlayer player) return ((SoundPlayerBase)_player!).Seek(offset, SeekOrigin.Begin);
        player.Seek(offset); return true;
    }

    private static Stream OpenSource(string source, CancellationToken token) =>
        Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme == "nonet-lan" ? Network.LanLibraryClient.OpenAudio(uri, token)
        : uri is not null && uri.Scheme is "http" or "https" ? new LoopbackRangeStream(uri, token)
        : new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    // 下一首只持有一个有界缓冲。格式不同时交给常规切歌路径重新配置设备。
    public Task PrepareNextAsync(string source, object tag, CancellationToken token)
    {
        lock (_gate)
        {
            if (_disposed || _player is not ContinuousPlayer player || _engine is not { } engine) return Task.CompletedTask;
            var task = Task.Run(async () =>
            {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
                var cancel = lifetime.Token;
                Stream? stream = null;
                ISoundDataProvider? data = null;
                try
                {
                    cancel.ThrowIfCancellationRequested();
                    stream = OpenSource(source, cancel);
                    var failure = new DecodeStatus();
                    var decoded = new DecodedDataProvider(engine, stream, error => Volatile.Write(ref failure.Error, error));
                    data = decoded;
                    if (decoded.Format != player.Format) return;
                    var buffer = new BufferedPcmDataProvider(decoded, decoded.Format.Channels, stream is LoopbackRangeStream cloud ? cloud.CancelPendingReads : () => { });
                    data = buffer;
                    await buffer.PrimeAsync(cancel).ConfigureAwait(false);
                    if (buffer.AtEnd || Volatile.Read(ref failure.Error) != null) return;
                    lock (_gate)
                    {
                        if (_disposed || cancel.IsCancellationRequested || _player != player) return;
                        player.Prepare(new Segment(data, stream, tag, failure));
                        stream = null; data = null;
                    }
                }
                finally { data?.Dispose(); stream?.Dispose(); }
            });
            _preparations.Add(task);
            _ = task.ContinueWith(done => { lock (_gate) _preparations.Remove(done); }, TaskScheduler.Default);
            return task;
        }
    }

    public void ClearNext()
    {
        lock (_gate) { if (_player is ContinuousPlayer player) player.Prepare(null); }
    }
    public void SetPlayingSmoothly(bool playing)
    {
        lock (_gate)
        {
            if (_player is not ContinuousPlayer player) { if (playing) Play(); else Pause(); return; }
            if (playing)
            {
                player.FadeIn();
                if (_device?.IsRunning == true) { Interlocked.Increment(ref _commandGeneration); return; }
                Play();
            }
            else { Interlocked.Increment(ref _commandGeneration); player.FadeOut(); }
        }
    }

    private sealed class DecodeStatus { internal Exception? Error; }
    private sealed record Segment(ISoundDataProvider Data, Stream Stream, object? Tag, DecodeStatus? Status) : IDisposable
    {
        public void Dispose() { try { Data.Dispose(); } finally { Stream.Dispose(); } }
        public void Retire(CountdownEvent pending)
        {
            pending.AddCount();
            ThreadPool.QueueUserWorkItem(static state =>
            {
                try { state.Item.Dispose(); }
                catch (Exception error) { AppLog.Warning("Audio", "回收预读音源失败", error); }
                finally { state.Pending.Signal(); }
            }, (Item: this, Pending: pending), preferLocal: false);
        }
    }

    // 只有设备回调推进解码位置。读到 EOF 时继续填满同一个输出块，不补零、不重启声卡。
    private sealed class ContinuousPlayer(NativeAudioPlayer owner, AudioEngine engine, AudioFormat format, Segment first, long generation)
        : SoundComponent(engine, format)
    {
        public override string Name { get; set; } = "Nonet continuous playback";
        private Segment _active = first;
        private Segment? _next;
        private volatile bool _playing, _fadingOut;
        private float _gain = 1;
        private int _pendingPause;
        public Segment Active => Volatile.Read(ref _active);
        public bool Running => _playing && !_fadingOut;
        private double SamplesPerSecond => (double)Format.SampleRate * Format.Channels;
        public double Position => Active.Data.Position / SamplesPerSecond;
        public double Duration => Math.Max(0, Active.Data.Length) / SamplesPerSecond;
        public void Seek(TimeSpan offset)
        {
            if (offset == TimeSpan.Zero && Active.Data.Position == 0) return;
            var frame = (int)Math.Round(offset.TotalSeconds * Format.SampleRate);
            Active.Data.Seek(checked(frame * Format.Channels));
        }
        public void Prepare(Segment? segment) => Interlocked.Exchange(ref _next, segment)?.Retire(owner._retirements);
        public void Pause() { _playing = false; _fadingOut = false; }
        public void Play() { _fadingOut = false; _playing = true; }
        public void FadeOut() { if (_playing) _fadingOut = true; }
        public void FadeIn() { if (!_playing) _gain = 0; Play(); }

        protected override void GenerateAudio(Span<float> output, int channels)
        {
            output.Clear();
            if (!_playing || channels <= 0) return;
            var fading = _fadingOut;
            var step = 1f / Math.Max(1, Format.SampleRate * .12f);
            var target = fading ? output[..Math.Min(output.Length, (int)Math.Ceiling(_gain / step) * channels)] : output;
            var written = 0;
            while (written < target.Length)
            {
                var segment = Active;
                if (segment.Status is { } status && Volatile.Read(ref status.Error) is { } error)
                { Pause(); owner.DecodeFailed(generation, error); break; }
                if (segment.Data is BufferedPcmDataProvider buffered && !buffered.CanRender(target.Length - written)) break;
                var count = segment.Data.ReadBytes(target[written..]);
                if (count > 0) { written += count; continue; }
                if (fading || Volatile.Read(ref owner._failedSource) == generation) break;
                var next = Interlocked.Exchange(ref _next, null);
                if (next is null)
                {
                    Pause(); owner.Ended(this, EventArgs.Empty); break;
                }
                Volatile.Write(ref _active, next);
                segment.Retire(owner._retirements);
            }
            // 按音频帧而非 UI 时钟变化，声道共用增益。反向操作从当前增益继续。
            if (!fading && _gain >= 1) return;
            for (var i = 0; i < target.Length; i += channels)
            {
                _gain = Math.Clamp(_gain + (fading ? -step : step), 0, 1);
                for (var c = 0; c < channels; c++) target[i + c] *= _gain;
                if (!fading && _gain >= 1) break;
            }
            if (fading && _gain <= .0001f && _fadingOut && Interlocked.Exchange(ref _pendingPause, 1) == 0)
            {
                _gain = 0;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    lock (owner._gate)
                    {
                        Volatile.Write(ref _pendingPause, 0);
                        if (owner._player == this && _fadingOut && _gain == 0) owner.Pause();
                    }
                });
            }
        }
        public void Release()
        {
            Prepare(null); Active.Dispose();
        }
    }
}
