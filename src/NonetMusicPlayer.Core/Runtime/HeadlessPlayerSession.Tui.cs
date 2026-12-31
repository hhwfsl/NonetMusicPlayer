namespace NonetMusicPlayer.Core.Runtime;

public sealed record TuiItem(string Id, string Title, string Detail)
{
    public string? SearchGroup { get; init; }
    public string? Artist { get; init; }
    public bool IsSourceLinked { get; init; }
}
public sealed record TuiSnapshot(string Title, string Artist, bool Playing, double Position, double Duration, double Volume, string Mode,
    IReadOnlyList<TuiItem> Music, IReadOnlyList<TuiItem> Playlists, IReadOnlyList<TuiItem> Recent, IReadOnlyList<TuiItem> Plugins, double ListeningSeconds)
{
    public string? CurrentId { get; init; }
    public IReadOnlySet<string> Favorites { get; init; } = new HashSet<string>();
    public IReadOnlyDictionary<string, IReadOnlyList<TuiItem>> PlaylistTracks { get; init; } = new Dictionary<string, IReadOnlyList<TuiItem>>();
    public System.Text.Json.Nodes.JsonObject Settings { get; init; } = new();
    public IReadOnlyList<TuiItem> Queue { get; init; } = [];
    public DateTimeOffset? SleepDeadline { get; init; }
    public IReadOnlyList<TuiItem> SearchGroups { get; init; } = [];
    public IReadOnlyList<TuiItem> SearchResults { get; init; } = [];
    public IReadOnlyList<TuiItem> SearchSources { get; init; } = [];
    public IReadOnlyList<TuiItem> Devices { get; init; } = [];
    public IReadOnlyList<double> HourlySeconds { get; init; } = [];
}

public sealed partial class HeadlessPlayerSession
{
    /// <summary>在业务锁内复制纯文本视图，不直接枚举正在被命令/播放线程修改的集合。</summary>
    public async Task<TuiSnapshot> CaptureTuiAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            AdvanceGapless();
            TuiItem Item(StoredMusicTrack t) => new(t.Id, t.Metadata.Title, t.Metadata.Artist + " · " + t.Metadata.Album) { Artist = t.Metadata.Artist };
            var index = State.Tracks.Concat(State.RecentTemporaryTracks).DistinctBy(t => t.Id).ToDictionary(t => t.Id);
            return new(Current?.Metadata.Title ?? "—", Current?.Metadata.Artist ?? "", _loaded && _audio.IsPlaying, _loaded ? _audio.Position.TotalSeconds : State.LastPosition,
                Current?.Metadata.DurationSeconds ?? 0, State.Settings.Volume, State.Settings.PlayMode.ToString(), VisibleLibraryTracks().Select(Item).ToArray(),
                State.Playlists.Select(p => new TuiItem(p.Id, Localization.LocalizationCatalog.Get(p.Name), p.TrackIds.Count + (p.IsSourceLinked ? " · " + Localization.LocalizationCatalog.Get("Tui.ReadOnlyPlaylist") : "")) { IsSourceLinked = p.IsSourceLinked })
                    .Concat(_lanPeers.Values.SelectMany(peer => peer.Catalog.Playlists.Select(p => new TuiItem(RemotePlaylistId(peer, p), p.Name, peer.Name + " · " + p.TrackIds.Length)))).ToArray(),
                State.History.Where(index.ContainsKey).Select(id => Item(index[id])).ToArray(),
                Plugins.Installed.Select(p => new TuiItem(p.Id, p.Name, p.Version + " · " + (p.Enabled ? "ON" : "OFF"))).ToArray(), State.ListeningEntries.Sum(e => e.Seconds))
            {
                CurrentId = Current?.Id,
                Favorites = State.Playlists.FirstOrDefault(p => p.Id == "liked")?.TrackIds.ToHashSet(StringComparer.Ordinal) ?? [],
                PlaylistTracks = State.Playlists.ToDictionary(p => p.Id, p => (IReadOnlyList<TuiItem>)p.TrackIds.Where(index.ContainsKey).Select(id => Item(index[id])).ToArray())
                    .Concat(_lanPeers.Values.SelectMany(peer => peer.Catalog.Playlists.Select(p => new KeyValuePair<string, IReadOnlyList<TuiItem>>(RemotePlaylistId(peer, p), p.TrackIds.Select(id => _lanTracks.GetValueOrDefault("lan:" + peer.DeviceId + ":" + id)).OfType<StoredMusicTrack>().Select(Item).ToArray())))).ToDictionary(p => p.Key, p => p.Value),
                Settings = System.Text.Json.JsonSerializer.SerializeToNode(State.Settings, Persistence.CoreJson.Options)!.AsObject(),
                Queue = _queue.Select(Item).ToArray(), SearchResults = _musicResults.Where(t => !IsLanTrack(t) || _lanTracks.ContainsKey(t.Id)).Select(Item).ToArray(),
                SleepDeadline = _sleepDeadline,
                SearchGroups = SearchPlaylists().Select(p => new TuiItem(p.Id, p.Name, Localization.LocalizationCatalog.Get("Tui.Playlists")) { SearchGroup = "playlist" })
                    .Concat(SearchArtists().Select(a => new TuiItem(a, a, Localization.LocalizationCatalog.Get("Tui.Artist")) { SearchGroup = "artist" })).ToArray(),
                SearchSources = new[] { new TuiItem("global", Localization.LocalizationCatalog.Get("Desktop.Global"), ""), new TuiItem("local", Localization.LocalizationCatalog.Get("Library.MusicLibrary"), "") }.Concat(Plugins.MusicSearchSources.Select(p => new TuiItem(p.Id, p.MusicSearch!.Label, ""))).ToArray(),
                Devices = _lanPeers.Values.Select(p => new TuiItem(p.DeviceId, p.Name, p.Reachable ? "ON" : "OFF")).ToArray(),
                HourlySeconds = HourlyStatistics(24).Select(h => h!["seconds"]!.GetValue<double>()).ToArray()
            };
        }
        finally { _gate.Release(); }
    }
}
