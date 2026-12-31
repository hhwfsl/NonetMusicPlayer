using NonetMusicPlayer.Desktop.Models;
using NonetMusicPlayer.Desktop.Services;

namespace NonetMusicPlayer.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private readonly List<TrackItem> _cloudSearchTracks = [];
    public const string GlobalSearch = "global";
    public IReadOnlyList<(string Page, string Name)> MatchingPlaylists { get; private set; } = [];
    public IReadOnlyList<string> MatchingArtists { get; private set; } = [];
    private readonly HashSet<string> _musicSearchIds = new(StringComparer.Ordinal);
    private readonly HashSet<(string Id, string Cursor)> _musicSearchCursors = [];
    private readonly Dictionary<string, string> _nextMusicPages = new(StringComparer.Ordinal);
    private CancellationTokenSource? _musicSearchCancellation;
    private string _musicSearchSource = "", _musicSearchQuery = "";
    private long _musicSearchRequest;
    private bool _musicArtworkBusy;
    public bool HasMoreMusicResults => _nextMusicPages.Count > 0;
    public bool MusicSearchBusy { get; private set; }
    public bool ShowMusicSearchSpinner => Page == "cloud-search" && MusicSearchBusy;
    public Avalonia.Layout.VerticalAlignment MusicSearchSpinnerAlignment => VisibleTracks.Count == 0 ? Avalonia.Layout.VerticalAlignment.Center : Avalonia.Layout.VerticalAlignment.Bottom;
    public event EventHandler? MusicSearchChanged;
    public string LastMusicSearchSource => _musicSearchSource;
    public string LastMusicSearchQuery => _musicSearchQuery;
    private void PublishMusicSearchState()
    {
        OnPropertyChanged(nameof(ShowMusicSearchSpinner)); OnPropertyChanged(nameof(IsEmptyStateVisible));
        OnPropertyChanged(nameof(MusicSearchSpinnerAlignment));
        OnPropertyChanged(nameof(EmptyStateTitle)); OnPropertyChanged(nameof(EmptyStateDescription));
        MusicSearchChanged?.Invoke(this, EventArgs.Empty);
    }
    /// <summary>全局查询先给出资料库结果，各音源独立翻页；旧请求不能改写新查询或夺回导航。</summary>
    public async Task SearchMusicAsync(string sourceId, string query, bool nextPage = false)
    {
        query = query.Trim(); if (query.Length == 0) return;
        if (query.Length > 300) { ReportWarning(L10n.T("MusicSearch.QueryTooLong")); return; }
        if (nextPage && (MusicSearchBusy || Page != "cloud-search" || !HasMoreMusicResults || sourceId != _musicSearchSource || query != _musicSearchQuery)) return;
        var global = sourceId == GlobalSearch;
        var sources = Plugins.MusicSearchSources.Where(p => global || p.Id == sourceId).ToArray();
        if (!global && sourceId.Length != 0 && sources.Length == 0) return;
        var request = nextPage ? _musicSearchRequest : ++_musicSearchRequest;
        if (!nextPage)
        {
            CancelMusicSearch();
            if (sourceId.Length == 0) { MusicSearchBusy = false; Navigate("songs"); SearchText = query; PublishMusicSearchState(); return; }
            _musicSearchCancellation = new();
            _musicSearchSource = sourceId; _musicSearchQuery = query;
            _cloudSearchTracks.Clear(); _musicSearchIds.Clear(); _musicSearchCursors.Clear(); _nextMusicPages.Clear();
            MusicSearchBusy = true;
            MatchingPlaylists = []; MatchingArtists = [];
            if (global)
            {
                bool Matches(string text) => text.Contains(query, StringComparison.CurrentCultureIgnoreCase);
                var library = SourceTracks("songs").ToArray();
                MatchingPlaylists = Playlists.Select(p => (Page: "playlist:" + p.Id, Name: p.IsSystem ? L10n.T("Playlists.LikedSongs") : p.Name))
                    .Concat(LanPeers.Where(peer => peer.Connected).SelectMany(peer => peer.Catalog.Playlists
                        .Select(p => (Page: "lan:" + peer.DeviceId + ":" + p.Id, Name: p.Name))))
                    .Where(p => Matches(p.Name)).ToArray();
                MatchingArtists = library.Select(t => GroupDisplayName("artist", t.Artist)).Where(Matches)
                    .Distinct(StringComparer.CurrentCultureIgnoreCase).OrderBy(name => name).ToArray();
                foreach (var t in library.Where(t => t.ProviderId is null && (Matches(t.Title) || Matches(t.Artist) || Matches(t.Album))))
                    if (_musicSearchIds.Add(t.Id)) _cloudSearchTracks.Add(t);
            }
            var title = L10n.Format("MusicSearch.Results", global ? L10n.T("Desktop.Global") : sources[0].MusicSearch!.Label);
            if (Plugins.HasHook("navigation.before")) await NavigateWithHooksAsync("cloud-search", title, ++_extensionNavigationRequest);
            else Navigate("cloud-search", title);
            if (request != _musicSearchRequest || Page != "cloud-search") { if (request == _musicSearchRequest) { MusicSearchBusy = false; PublishMusicSearchState(); } return; }
            SearchText = ""; ApplyFilter(); PageTitle = title;
        }
        if (_musicSearchCancellation is not { } cancellation) return;
        var token = cancellation.Token;
        MusicSearchBusy = true; PublishMusicSearchState();
        bool Active() => request == _musicSearchRequest && !_disposed && !token.IsCancellationRequested && Page == "cloud-search";
        async Task Fetch(string id, string label)
        {
            var cursor = "";
            if (nextPage && !_nextMusicPages.Remove(id, out cursor)) return;
            _musicSearchCursors.Add((id, cursor));
            try
            {
                var result = await Plugins.SearchMusicAsync(id, query, cursor, token);
                if (!Active() || !Plugins.MusicSearchSources.Any(p => p.Id == id)) return;
                var stored = TrackIndex();
                var added = new List<TrackItem>();
                foreach (var candidate in result.Tracks)
                {
                    if (!_musicSearchIds.Add(candidate.Id)) continue;
                    var track = stored.GetValueOrDefault(candidate.Id) ?? candidate;
                    if (track.CoverPath is null && candidate.CoverPath is not null) { track.CoverPath = candidate.CoverPath; track.HasSearchCover = true; if (stored.ContainsKey(track.Id)) Plugins.PersistSearchCover(track); }
                    track.SearchSourceLabel = label;
                    track.DisplayIndex = _cloudSearchTracks.Count + added.Count + 1;
                    track.IsPlayingHere = PlayingSourcePage == "cloud-search" && CurrentTrack?.Id == track.Id; added.Add(track);
                }
                _cloudSearchTracks.AddRange(added);
                var next = result.Page.NextCursor ?? "";
                if (next.Length > 0 && added.Count > 0 && !_musicSearchCursors.Contains((id, next))) _nextMusicPages[id] = next;
                if (SearchText.Length == 0) VisibleTracks.AddRange(added); else ApplyFilter();
                if (PlayingSourcePage == "cloud-search" && CurrentTrack is not null && _cloudSearchTracks.Any(t => ReferenceEquals(t, CurrentTrack)))
                {
                    foreach (var track in added) if (!_playingList.Any(t => t.Id == track.Id)) _playingList.Add(track);
                    NotifyPlaybackQueueChanged();
                }
                OnPropertyChanged(nameof(MusicSearchSpinnerAlignment));
                if (result.Page.Message.Length > 0) ReportWarning(result.Page.Message);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (!Active()) return;
                _musicSearchCursors.Remove((id, cursor));
                if (nextPage) _nextMusicPages[id] = cursor;
                if (global) { AppLog.Warning("MusicSearch", "音源检索失败", error); ReportWarning(L10n.Format("Desktop.Partial", label)); }
                else ReportError(L10n.T("MusicSearch.Failed"), error);
            }
        }
        try
        {
            await Task.WhenAll(sources.Select(p => Fetch(p.Id, p.MusicSearch!.Label)));
            if (Active()) CompleteOperation("music.search");
        }
        finally { if (request == _musicSearchRequest) { MusicSearchBusy = false; PublishMusicSearchState(); } }
    }

    private void CancelMusicSearch()
    {
        _musicSearchCancellation?.Cancel(); _musicSearchCancellation?.Dispose(); _musicSearchCancellation = null;
    }
    public Task LoadMoreMusicResultsAsync() => SearchMusicAsync(_musicSearchSource, _musicSearchQuery, true);
    /// <summary>只下载当前可见行附近的封面，结果元数据不等待图片下载；旧音源无需实现新 RPC。</summary>
    public async Task LoadMusicSearchArtworkAsync(IEnumerable<TrackItem> visible)
    {
        if (_musicArtworkBusy || _disposed || Page != "cloud-search") return;
        var request = _musicSearchRequest; _musicArtworkBusy = true;
        var rows = visible.ToArray();
        async Task ReadAsync(PluginManifest plugin)
        {
            var tracks = rows.Where(t => t.ProviderId == plugin.Id && (t.CoverPath is null || !File.Exists(t.CoverPath))).Take(30).ToArray();
            if (tracks.Length == 0) return;
            try
            {
                var result = await Plugins.ReadMusicArtworkAsync(plugin, tracks);
                if (request != _musicSearchRequest || _disposed) return;
                foreach (var image in result)
                {
                    var track = tracks.FirstOrDefault(t => t.Id == image.Id); if (track is null || image.CoverPath is null) continue;
                    track.CoverPath = image.CoverPath; track.HasSearchCover = true;
                    if (State.Tracks.Any(t => t.Id == track.Id)) Plugins.PersistSearchCover(track);
                    track.RefreshArtwork();
                }
            }
            catch (Exception error) { if (!_disposed && request == _musicSearchRequest) AppLog.Warning("MusicSource", "Deferred search artwork unavailable", error); }
        }
        try { await Task.WhenAll(Plugins.MusicSearchSources.Where(p => p.MusicSearch?.DeferredArtwork == true).Select(ReadAsync)); }
        finally
        {
            _musicArtworkBusy = false;
            // 旧查询图片完成后唤醒新查询的视口，不让新结果等待下一次鼠标滚动。
            if (!_disposed && request != _musicSearchRequest && Page == "cloud-search") MusicSearchChanged?.Invoke(this, EventArgs.Empty);
        }
    }
    private void LeaveMusicSearch(string nextPage)
    {
        if (nextPage is "cloud-search" or "lyrics") return;
        ++_musicSearchRequest; CancelMusicSearch(); _nextMusicPages.Clear(); MusicSearchBusy = false; PublishMusicSearchState();
    }
}
