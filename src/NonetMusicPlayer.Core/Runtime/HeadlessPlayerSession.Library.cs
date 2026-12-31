using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using NonetMusicPlayer.Core.Library;
using NonetMusicPlayer.Core.Localization;
using NonetMusicPlayer.Core.Playback;

namespace NonetMusicPlayer.Core.Runtime;

public sealed partial class HeadlessPlayerSession
{
    // 远端历史引用持久化，但分类浏览只投影当前连接目录，不能把已断线设备重新列为在线曲库。
    private static bool IsLanTrack(StoredMusicTrack track) => track.ProviderId?.StartsWith("lan:", StringComparison.Ordinal) == true;
    private IEnumerable<StoredMusicTrack> VisibleLibraryTracks() => State.Tracks.Where(t => !IsLanTrack(t)).Concat(_lanTracks.Values).DistinctBy(t => t.Id);
    private static void RequireEditableSource(StoredMusicTrack track)
    { if (IsLanTrack(track)) throw new InvalidOperationException(LocalizationCatalog.Get("Lan.ReadOnly")); }
    private StoredMusicTrack FindTrack(string id) => State.Tracks.Concat(State.RecentTemporaryTracks).Concat(_musicResults).Concat(_lanTracks.Values).Concat(_queue).FirstOrDefault(t => t.Id == id) ?? throw new InvalidDataException(NonetMusicPlayer.Core.Localization.LocalizationCatalog.Get("Commands.TrackNotFound"));
    private StoredPlaylist FindPlaylist(string id) => id.StartsWith("peer:", StringComparison.Ordinal) ? throw new InvalidOperationException(LocalizationCatalog.Get("Lan.ReadOnly")) : State.Playlists.FirstOrDefault(p => p.Id == id) ?? throw new InvalidDataException(NonetMusicPlayer.Core.Localization.LocalizationCatalog.Get("Commands.PlaylistNotFound"));
    private async Task<IReadOnlyList<StoredMusicTrack>> ReadPathsAsync(IEnumerable<string> inputs, CancellationToken token)
    {
        var files = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var pending = new Stack<string>(inputs.Select(Path.GetFullPath));
        while (pending.TryPop(out var path))
        {
            token.ThrowIfCancellationRequested();
            if (File.Exists(path)) { if (!MusicFileReader.SupportedExtensions.Contains(Path.GetExtension(path))) throw new InvalidDataException(NonetMusicPlayer.Core.Localization.LocalizationCatalog.Get("Commands.UnsupportedAudio")); files.Add(path); }
            else if (Directory.Exists(path))
            {
                foreach (var file in Directory.EnumerateFiles(path)) if (MusicFileReader.SupportedExtensions.Contains(Path.GetExtension(file))) files.Add(file);
                foreach (var child in Directory.EnumerateDirectories(path)) if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0) pending.Push(child);
            }
            else throw new FileNotFoundException(NonetMusicPlayer.Core.Localization.LocalizationCatalog.Get("Commands.AudioMissing"));
            if (files.Count > 100000) throw new InvalidDataException(NonetMusicPlayer.Core.Localization.LocalizationCatalog.Get("Commands.ImportTooLarge"));
        }
        var reader = new MusicFileReader(ArtworkDirectory, LyricsDirectory);
        var tracks = new System.Collections.Concurrent.ConcurrentBag<StoredMusicTrack>();
        await Parallel.ForEachAsync(files, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4) }, (file, _) =>
        {
            tracks.Add(new StoredMusicTrack { Metadata = reader.Read(file) }); return ValueTask.CompletedTask;
        });
        return tracks.OrderBy(t => t.Metadata.FilePath, StringComparer.OrdinalIgnoreCase).ToArray();
    }
    private void EnsureStored(IEnumerable<StoredMusicTrack> tracks)
    {
        var known = State.Tracks.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var track in tracks) if (known.Add(track.Id)) State.Tracks.Insert(0, track);
    }
    private void AddToPlaylist(StoredPlaylist playlist, IEnumerable<StoredMusicTrack> tracks)
    {
        RequireEditablePlaylist(playlist);
        var items = tracks.DistinctBy(t => t.Id).ToArray(); EnsureStored(items);
        var existing = playlist.TrackIds.ToHashSet(StringComparer.Ordinal);
        playlist.TrackIds.InsertRange(0, items.Select(t => t.Id).Where(existing.Add));
        RefreshQueue();
    }
    private void RestorePlaylistUndo(HeadlessPlayerState old)
    {
        // 本地撤销不能覆盖后台同步结果，也不能重新创建已取消的订阅。
        var linked = State.Playlists.Where(playlist => playlist.IsSourceLinked).ToDictionary(playlist => playlist.Id, StringComparer.Ordinal);
        var linkedTrackIds = linked.Values.SelectMany(playlist => playlist.TrackIds).ToHashSet(StringComparer.Ordinal);
        var currentLinkedTracks = State.Tracks.Where(track => linkedTrackIds.Contains(track.Id)).ToDictionary(track => track.Id, StringComparer.Ordinal);
        var previousLocalTracks = old.Playlists.Where(playlist => !playlist.IsSourceLinked).SelectMany(playlist => playlist.TrackIds).ToHashSet(StringComparer.Ordinal);
        var previousLinkedTracks = old.Playlists.Where(playlist => playlist.IsSourceLinked).SelectMany(playlist => playlist.TrackIds).ToHashSet(StringComparer.Ordinal);
        State.Tracks = old.Tracks.Where(track => currentLinkedTracks.ContainsKey(track.Id) || !previousLinkedTracks.Contains(track.Id) || previousLocalTracks.Contains(track.Id))
            .Select(track => currentLinkedTracks.GetValueOrDefault(track.Id) ?? track)
            .Concat(currentLinkedTracks.Values).DistinctBy(track => track.Id).ToList();
        State.Playlists = old.Playlists.Where(playlist => !playlist.IsSourceLinked || linked.ContainsKey(playlist.Id))
            .Select(playlist => playlist.IsSourceLinked ? linked[playlist.Id] : playlist).Concat(linked.Values).DistinctBy(playlist => playlist.Id).ToList();
        State.History = old.History;
        State.RecentTemporaryTracks = old.RecentTemporaryTracks;
        State.GroupCovers = old.GroupCovers;
        RefreshQueue();
    }
    private void RefreshQueue()
    {
        if (State.LastPlaylistId is { } id && State.Playlists.FirstOrDefault(p => p.Id == id) is { } playlist)
        {
            CancelGapless();
            var source = PlaylistTracks(playlist).ToArray(); State.SourceQueueIds = source.Select(t => t.Id).ToList();
            var byId = source.ToDictionary(t => t.Id, StringComparer.Ordinal);
            var queued = _queue.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            _queue = State.Settings.PlayMode == PlaybackMode.Shuffle || State.ManualQueueOrder
                ? _queue.Where(t => byId.ContainsKey(t.Id)).Select(t => byId[t.Id]).Concat(source.Where(t => !queued.Contains(t.Id))).ToList() : source.ToList();
        }
    }
    private void AddHistory(StoredMusicTrack track)
    {
        State.History.Remove(track.Id); State.History.Insert(0, track.Id);
        if (!State.Tracks.Any(t => t.Id == track.Id))
        {
            State.RecentTemporaryTracks.RemoveAll(t => t.Id == track.Id); State.RecentTemporaryTracks.Add(track);
        }
        TrimHistory();
    }
    private void TrimHistory()
    {
        State.History = State.History.Distinct(StringComparer.Ordinal).Take(State.Settings.HistoryLimit).ToList();
        var keep = State.History.ToHashSet(StringComparer.Ordinal); if (Current is not null) keep.Add(Current.Id);
        State.RecentTemporaryTracks.RemoveAll(t => !keep.Contains(t.Id));
    }
    private void AccountListening()
    {
        AdvanceGapless();
        var now = Stopwatch.GetTimestamp(); var elapsed = Stopwatch.GetElapsedTime(_listeningAnchor, now).TotalSeconds; _listeningAnchor = now;
        CreditListening(_loaded ? _audio.Position.TotalSeconds : State.LastPosition, elapsed);
    }
    private void CreditListening(double position, double elapsed)
    {
        var advanced = Math.Max(0, position - _listeningPosition); _listeningPosition = position;
        // 只为实际前进的音频记账；暂停、网络缓冲和跳转不凭墙上时间增加时长。
        if (!_loaded || !_audio.IsPlaying || Current is null || !double.IsFinite(elapsed) || advanced > elapsed + .75) return;
        var credit = Math.Min(elapsed, advanced); if (credit <= 0) return;
        RecordListeningInterval(credit, position);
        if (!IsLanTrack(Current) && !State.Tracks.Any(t => t.Id == Current.Id)) return;
        var entry = ListeningEntry(); entry.Seconds += credit; _sessionSeconds += credit;
        RecordListeningHours(credit);
        if (_sessionSeconds >= 30) CountSession();
    }
    private StoredListeningEntry ListeningEntry()
    {
        var date = DateTime.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var entry = State.ListeningEntries.FirstOrDefault(e => e.TrackId == Current!.Id && e.Date == date);
        if (entry is null) { entry = new() { Date = date, TrackId = Current!.Id, Title = Current.Metadata.Title, Artist = Current.Metadata.Artist }; State.ListeningEntries.Add(entry); }
        return entry;
    }
    private void CountSession()
    {
        if (_sessionCounted || _sessionSeconds <= 0 || Current is null || !IsLanTrack(Current) && !State.Tracks.Any(t => t.Id == Current.Id)) return;
        ListeningEntry().PlayCount++; _sessionCounted = true;
    }
    private JsonObject Statistics(DateOnly? selected, string period)
    {
        if (period is not ("all" or "day" or "month" or "year")) throw new FormatException(NonetMusicPlayer.Core.Localization.LocalizationCatalog.Get("Commands.PeriodInvalid"));
        var date = selected ?? DateOnly.FromDateTime(DateTime.Today);
        var prefix = date.ToString(period switch { "month" => "yyyy-MM", "year" => "yyyy", _ => "yyyy-MM-dd" }, System.Globalization.CultureInfo.InvariantCulture);
        var entries = State.ListeningEntries.Where(e => period == "all" || e.Date.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        var songs = entries.GroupBy(e => e.TrackId).Select(g => new { Id = g.Key, Name = g.First().Title, Seconds = g.Sum(e => e.Seconds), Plays = g.Sum(e => e.PlayCount) }).ToArray();
        var artists = entries.GroupBy(e => e.Artist).Select(g => new { Name = g.Key, Seconds = g.Sum(e => e.Seconds), Plays = g.Sum(e => e.PlayCount) }).ToArray();
        var longest = songs.OrderByDescending(s => s.Seconds).FirstOrDefault(); var most = songs.OrderByDescending(s => s.Plays).FirstOrDefault();
        var artist = artists.OrderByDescending(s => s.Seconds).FirstOrDefault();
        return new JsonObject { ["date"] = date.ToString("yyyy-MM-dd"), ["period"] = period, ["totalSeconds"] = entries.Sum(e => e.Seconds), ["totalPlays"] = entries.Sum(e => e.PlayCount), ["activeDays"] = entries.Select(e => e.Date).Distinct().Count(),
            ["longestSong"] = longest is null ? null : new JsonObject { ["id"] = longest.Id, ["name"] = longest.Name, ["seconds"] = longest.Seconds },
            ["mostPlayedSong"] = most is null ? null : new JsonObject { ["id"] = most.Id, ["name"] = most.Name, ["plays"] = most.Plays },
            ["longestArtist"] = artist is null ? null : new JsonObject { ["name"] = artist.Name, ["seconds"] = artist.Seconds } };
    }
    private static string LyricFileId(StoredMusicTrack track) => track.ProviderId is null ? track.Id : MusicFileReader.StableId(track.Id);
    private string? LyricPath() => Current is null ? null : IsLanTrack(Current) ? (File.Exists(RemoteLyricPath(Current)) ? RemoteLyricPath(Current) : null) : State.DisabledLyrics.Contains(Current.Id) ? null : new[] { ".lrc", ".txt" }.Select(ext => Path.Combine(LyricsDirectory, LyricFileId(Current) + ext)).FirstOrDefault(File.Exists);
    private string StoreCover(string file)
    {
        if (!File.Exists(file) || new FileInfo(file).Length is <= 0 or > 20 * 1024 * 1024) throw new InvalidDataException(NonetMusicPlayer.Core.Localization.LocalizationCatalog.Get("Commands.CoverSize"));
        if (Path.GetExtension(file).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp")) throw new InvalidDataException(NonetMusicPlayer.Core.Localization.LocalizationCatalog.Get("Commands.CoverFormat"));
        using var input = File.OpenRead(file); var target = Path.Combine(ArtworkDirectory, Convert.ToHexString(SHA256.HashData(input)) + Path.GetExtension(file).ToLowerInvariant());
        if (!File.Exists(target)) File.Copy(file, target, false); return target;
    }
    private static string ValidName(string name) => name.Trim() is { Length: > 0 and <= 80 } value ? value : throw new InvalidDataException(NonetMusicPlayer.Core.Localization.LocalizationCatalog.Get("Commands.PlaylistName"));
    private static JsonObject TrackJson(StoredMusicTrack t) => new() { ["id"] = t.Id, ["title"] = t.Metadata.Title, ["artist"] = t.Metadata.Artist, ["album"] = t.Metadata.Album, ["path"] = t.Metadata.FilePath, ["duration"] = t.Metadata.DurationSeconds, ["coverPath"] = t.Metadata.CoverPath, ["providerId"] = t.ProviderId };
    private static JsonArray TracksJson(IEnumerable<StoredMusicTrack> tracks) => new(tracks.Select(t => (JsonNode)TrackJson(t)).ToArray());
    private static JsonArray Strings(IEnumerable<string> strings) => new(strings.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());
}
