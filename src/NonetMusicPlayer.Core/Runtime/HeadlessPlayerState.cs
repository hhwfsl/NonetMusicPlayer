using NonetMusicPlayer.Core.Library;
using NonetMusicPlayer.Core.Playback;

namespace NonetMusicPlayer.Core.Runtime;

/// <summary>CLI 的独立持久化状态。没有图形对象，也不读取桌面版的数据目录。</summary>
public sealed class HeadlessPlayerState
{
    public string Host { get; set; } = "cli";
    public int SchemaVersion { get; set; } = 1;
    public List<StoredMusicTrack> Tracks { get; set; } = [];
    public List<StoredMusicTrack> RecentTemporaryTracks { get; set; } = [];
    public List<StoredPlaylist> Playlists { get; set; } = [new() { Id = "liked", Name = "Playlists.LikedSongs" }];
    public List<string> History { get; set; } = [];
    public List<StoredListeningEntry> ListeningEntries { get; set; } = [];
    public HeadlessPlayerSettings Settings { get; set; } = new();
    public string? LastTrackId { get; set; }
    public string? LastPlaylistId { get; set; }
    public double LastPosition { get; set; }
    /// <summary>可选队列快照兼容旧 CLI 数据；实际顺序与来源顺序分开保存。</summary>
    public List<string> LastQueueIds { get; set; } = [];
    public List<StoredMusicTrack> QueueTracks { get; set; } = [];
    public List<string> SourceQueueIds { get; set; } = [];
    public bool ManualQueueOrder { get; set; }
    public Dictionary<string, string> GroupCovers { get; set; } = [];
    public List<StoredListeningHour> ListeningHours { get; set; } = [];
    public List<HeadlessListeningSession> ListeningSessions { get; set; } = [];
    public List<HeadlessListeningInterval> ListeningIntervals { get; set; } = [];
    public List<HeadlessListeningEvent> ListeningEvents { get; set; } = [];
    public HashSet<string> DisabledLyrics { get; set; } = [];
    public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");
}
public sealed record StoredListeningHour(long UtcHour, string TrackId, double Seconds);
public sealed class HeadlessListeningSession
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string TrackId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Source { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastObservedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndedAt { get; set; }
    public double Seconds { get; set; }
    public string EndReason { get; set; } = "";
}
public sealed record HeadlessListeningInterval(string SessionId, string TrackId, DateTimeOffset StartedAt, DateTimeOffset EndedAt, double Seconds, double From, double To);
public sealed record HeadlessListeningEvent(string SessionId, DateTimeOffset At, string Operation, double Position, double Volume, string Mode);
public sealed class StoredMusicTrack
{
    public MusicMetadata Metadata { get; set; } = new("", "", "", "", "", "", 0, 0, null);
    public string? ProviderId { get; set; }
    public string? ProviderTrackId { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool NeedsSourceMetadata { get; set; }
    public string Id => Metadata.Id;
}
public sealed class StoredPlaylist
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string? CoverPath { get; set; }
    // 可选来源身份，旧 CLI 歌单按普通可编辑歌单读取。
    public string? SourcePluginId { get; set; }
    public string? SourceCatalogId { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsSourceLinked => !string.IsNullOrEmpty(SourcePluginId) && !string.IsNullOrEmpty(SourceCatalogId);
    public List<string> TrackIds { get; set; } = [];
}
public sealed class StoredListeningEntry
{
    public string Date { get; set; } = "";
    public string TrackId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public double Seconds { get; set; }
    public int PlayCount { get; set; }
}
public sealed class HeadlessPlayerSettings
{
    public double Volume { get; set; } = 80;
    public bool GaplessPlayback { get; set; } = true;
    public string DeviceName { get; set; } = "Playback.SystemDefault";
    public PlaybackMode PlayMode { get; set; } = PlaybackMode.RepeatAll;
    public string Language { get; set; } = "zh-CN";
    public int HistoryLimit { get; set; } = 1000;
    public int TerminalScrollbackLines { get; set; } = 1000;
    public string TerminalMinimumLogLevel { get; set; } = "INFO";
    public string LyricsFolder { get; set; } = "";
    public string BackupFolder { get; set; } = "";
    public int LanApprovalWaitSeconds { get; set; } = 30;
    public void Validate()
    {
        if (!double.IsFinite(Volume) || Volume is < 0 or > 100) throw new InvalidDataException(NonetMusicPlayer.Core.Localization.LocalizationCatalog.Get("Commands.VolumeRange"));
        if (HistoryLimit is < 0 or > 100000) throw new InvalidDataException(NonetMusicPlayer.Core.Localization.LocalizationCatalog.Get("Commands.HistoryRange"));
        Commands.SettingsContract.Validate("terminalScrollbackLines", System.Text.Json.Nodes.JsonValue.Create(TerminalScrollbackLines));
        Commands.SettingsContract.Validate("terminalMinimumLogLevel", System.Text.Json.Nodes.JsonValue.Create(TerminalMinimumLogLevel));
        Commands.SettingsContract.Validate("lanApprovalWaitSeconds", System.Text.Json.Nodes.JsonValue.Create(LanApprovalWaitSeconds));
        if (Language is not ("zh-CN" or "en-US" or "ja-JP")) throw new InvalidDataException(NonetMusicPlayer.Core.Localization.LocalizationCatalog.Get("Commands.UnsupportedLanguage"));
        if (!Enum.IsDefined(PlayMode)) throw new InvalidDataException(NonetMusicPlayer.Core.Localization.LocalizationCatalog.Get("Commands.UnsupportedMode"));
        if (string.IsNullOrWhiteSpace(DeviceName)) DeviceName = "Playback.SystemDefault";
    }
}
