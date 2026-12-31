using System.Text.Json.Serialization;
using Avalonia.Media.Imaging;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using NonetMusicPlayer.Desktop.Services;

namespace NonetMusicPlayer.Desktop.Models;

public sealed class AppState
{
    public int SchemaVersion { get; set; } = 1;
    /// <summary>仅记录真正进入歌单的访问；旧数据没有记录时保持原有歌单顺序。</summary>
    public Dictionary<string, PlaylistVisit> PlaylistVisits { get; set; } = new(StringComparer.Ordinal);
    public string? ManagedDataRoot { get; set; }
    public List<TrackItem> Tracks { get; set; } = [];
    public List<string> MusicFolders { get; set; } = [];
    public List<Playlist> Playlists { get; set; } = [];
    public List<string> History { get; set; } = [];
    // 仅用于最近播放的临时音频元数据，不属于音乐列表或听歌统计。
    public List<TrackItem> RecentTemporaryTracks { get; set; } = [];
    public AppSettings Settings { get; set; } = new();
    public string? LastTrackId { get; set; }
    public string? LastTemporaryFile { get; set; }
    public bool LastTemporaryCounted { get; set; }
    public double LastPosition { get; set; }
    public string LastSourcePage { get; set; } = "library";
    public string? LastPlaylistId { get; set; }
    public List<ListeningEntry> ListeningEntries { get; set; } = [];
    /// <summary>最近 72 小时的图表缓存；完整小时记录和播放明细另存 SQLite，不随缓存淘汰。</summary>
    public List<HourlyListeningEntry> HourlyListeningEntries { get; set; } = [];
    public Dictionary<string, string> GroupCovers { get; set; } = new(StringComparer.Ordinal);
    public HashSet<string> SoftwareDefaultGroupCovers { get; set; } = new(StringComparer.Ordinal);
}
public sealed class PlaylistVisit
{
    public long Count { get; set; }
    public DateTimeOffset LastVisitedUtc { get; set; }
}
public sealed partial class Playlist : ObservableObject
{
    public const string LikedId = "liked";
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    private string _name = L10n.T("Playlists.NewPlaylist");
    private string _description = "";
    private string? _coverPath;
    public string Name { get => _name; set => SetProperty(ref _name, value); }
    public string Description { get => _description; set => SetProperty(ref _description, value); }
    public string? CoverPath
    {
        get => _coverPath;
        set { var old = _coverPath; if (SetProperty(ref _coverPath, value)) { ArtworkCache.Shared.Invalidate(old); OnPropertyChanged(nameof(Artwork)); OnPropertyChanged(nameof(HasArtwork)); } }
    }
    public List<string> TrackIds { get; set; } = [];
    public string? SourcePluginId { get; set; }
    public string? SourceCatalogId { get; set; }
    [JsonIgnore] public bool IsSourceLinked => !IsSystem && !string.IsNullOrEmpty(SourcePluginId) && !string.IsNullOrEmpty(SourceCatalogId);
    [JsonIgnore] public bool IsSystem => Id == LikedId;
    [JsonIgnore] public IImage? Artwork => ArtworkCache.Shared.GetImage(CoverPath);
    [JsonIgnore] public bool HasArtwork => Artwork is not null;
    public void ReleaseArtwork() => ArtworkCache.Shared.Invalidate(CoverPath);
    public override string ToString() => Name;
}
// 保持已持久化枚举值兼容；旧值 0 在加载时迁移为列表循环。
public enum PlayMode { RepeatAll = 1, RepeatOne = 2, Shuffle = 3 }
public sealed class AppSettings
{
    public int UiRevision { get; set; }
    public string Language { get; set; } = "zh-CN";
    public string Theme { get; set; } = "System";
    public string Accent { get; set; } = "#A895FF";
    /// <summary>显式启用后，背景变化时异步提取主题色；缺少该字段的旧配置默认关闭。</summary>
    public bool AccentFromBackground
    {
        get => _backgroundAccent;
        set { _backgroundAccent = value; if (value) _coverAccent = false; }
    }
    // 保留旧配置字段，两个自动来源互斥；均关闭时使用手动颜色。
    private bool _backgroundAccent, _coverAccent;
    public bool AccentFromCover
    {
        get => _coverAccent;
        set { _coverAccent = value; if (value) _backgroundAccent = false; }
    }
    public bool GaplessPlayback { get; set; } = true;
    public string? BackgroundImagePath { get; set; }
    public double BackgroundImageOpacity { get; set; } = .5;
    public double TitleBarOpacity { get; set; } = .15;
    public double NavigationOpacity { get; set; } = .15;
    public double ContentOpacity { get; set; } = .15;
    public double PlayerOpacity { get; set; } = .15;
    public double TerminalOpacity { get; set; } = .85;
    public int TerminalScrollbackLines { get; set; } = 1000;
    public int LanApprovalWaitSeconds { get; set; } = 30;
    public double TerminalFontSize { get; set; } = 14;
    public string TerminalMinimumLogLevel { get; set; } = "INFO";
    public double UiOpacity { get; set; } = 1;
    public string BackgroundImageStretch { get; set; } = "UniformToFill";
    public double ControlCornerRadius { get; set; } = 9;
    [JsonIgnore] public bool TouchMode { get; set; }
    public bool MyMusicExpanded { get; set; } = true;
    public bool PluginsExpanded { get; set; } = true;
    public bool PlaylistsExpanded { get; set; } = true;
    public bool DesktopLyricsVisible { get; set; }
    public int? DesktopLyricsX { get; set; }
    public int? DesktopLyricsY { get; set; }
    public double DesktopLyricsWidth { get; set; } = 840;
    public double DesktopLyricsHeight { get; set; } = 144;
    public double DesktopLyricsFontSize { get; set; } = 28;
    public bool DesktopLyricsLocked { get; set; }
    public bool OptimizeMemoryWhenMinimized { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool StartOnLogin { get; set; }
    public double FontSize { get; set; } = 13;
    public string FontFamily { get; set; } = "";
    public string? FontFilePath { get; set; }
    public int HistoryLimit { get; set; } = 1000;
    public double SidebarWidth { get; set; } = 208;
    public double PlayerHeight { get; set; } = 96;
    /// <summary>主窗口仅记住普通状态的逻辑尺寸；旧数据为空时按当前屏幕计算，不保存位置。</summary>
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public bool NavigationRight { get; set; }
    public bool PlayerTop { get; set; }
    public bool ConfirmClose { get; set; }
    public bool TitleButtonsOnLeft { get; set; } = OperatingSystem.IsMacOS();
    public Dictionary<string, string> KeyBindings { get; set; } = [];
    public string BackupFolder { get; set; } = "";
    /// <summary>仅用户选择的插件开发目录；模型不接受任意目录参数。</summary>
    // 仅兼容已有设置文件；新项目由宿主管理在数据目录的 PluginProjects 下。
    public string PluginDevelopmentFolder { get; set; } = "";
    [JsonIgnore] public string? ValidationWarning { get; private set; }
    public double Volume { get; set; } = 80;
    public string DeviceName { get; set; } = "Playback.SystemDefault";
    public PlayMode PlayMode { get; set; } = PlayMode.RepeatAll;
    public string LyricsFolder { get; set; } = "";
    public double LyricOffset { get; set; }
    public Dictionary<string, LayoutRect> Layout { get; set; } = [];
    public void Validate()
    {
        if (UiRevision == 0 && PlayerHeight == 114) PlayerHeight = 96;
        UiRevision = 1;
        ValidationWarning = null;
        if (DeviceName == "系统默认") DeviceName = "Playback.SystemDefault"; Layout ??= []; KeyBindings ??= []; BackupFolder ??= ""; if (string.IsNullOrWhiteSpace(DeviceName)) DeviceName = "Playback.SystemDefault";
        try { ShortcutService.Validate(KeyBindings); }
        catch (InvalidDataException) { KeyBindings = []; ValidationWarning = L10n.T("Settings.InvalidOrConflictingShortcutsWereResetToDefaults"); }
        FontSize = Math.Clamp(FontSize, 11, 18); SidebarWidth = Math.Clamp(SidebarWidth, 170, 320);
        PlayerHeight = Math.Clamp(PlayerHeight, 96, 180); Volume = Math.Clamp(Volume, 0, 100);
        LyricOffset = Math.Clamp(LyricOffset, -60, 60);
        HistoryLimit = Math.Clamp(HistoryLimit, 0, 100000);
        DesktopLyricsWidth = double.IsFinite(DesktopLyricsWidth) ? Math.Clamp(DesktopLyricsWidth, 360, 2000) : 840;
        DesktopLyricsHeight = double.IsFinite(DesktopLyricsHeight) ? Math.Clamp(DesktopLyricsHeight, 120, 2000) : 144;
        DesktopLyricsFontSize = double.IsFinite(DesktopLyricsFontSize) ? Math.Clamp(DesktopLyricsFontSize, 14, 48) : 28;
        FontFamily = (FontFamily ?? "").Trim(); if (FontFamily.Length > 200 || FontFamily.Any(char.IsControl)) FontFamily = "";
        if (!Enum.IsDefined(PlayMode)) PlayMode = PlayMode.RepeatAll;
        if (!double.IsFinite(Volume)) Volume = 80;
        if (!double.IsFinite(FontSize)) FontSize = 13;
        if (!double.IsFinite(SidebarWidth)) SidebarWidth = 208;
        if (!double.IsFinite(PlayerHeight)) PlayerHeight = 96;
        if (WindowWidth is not { } windowWidth || WindowHeight is not { } windowHeight
            || !double.IsFinite(windowWidth) || !double.IsFinite(windowHeight)
            || windowWidth is < 320 or > 32768 || windowHeight is < 320 or > 32768)
            WindowWidth = WindowHeight = null;
        UiOpacity = double.IsFinite(UiOpacity) ? Math.Clamp(UiOpacity, .35, 1) : 1;
        if (!double.IsFinite(LyricOffset)) LyricOffset = 0;
        if (Theme is not ("Dark" or "Light" or "System")) Theme = "System";
        if (Language is not ("zh-CN" or "ja-JP" or "en-US")) Language = "zh-CN";
        if (!double.IsFinite(BackgroundImageOpacity)) BackgroundImageOpacity = .5;
        BackgroundImageOpacity = Math.Clamp(BackgroundImageOpacity, 0, 1);
        static double RegionOpacity(double value) => double.IsFinite(value) ? Math.Clamp(value, 0, 1) : .15;
        TitleBarOpacity = RegionOpacity(TitleBarOpacity); NavigationOpacity = RegionOpacity(NavigationOpacity);
        ContentOpacity = RegionOpacity(ContentOpacity); PlayerOpacity = RegionOpacity(PlayerOpacity);
        TerminalOpacity = double.IsFinite(TerminalOpacity) ? Math.Clamp(TerminalOpacity, 0, 1) : .85;
        TerminalScrollbackLines = Math.Clamp(TerminalScrollbackLines, 1, 10000);
        LanApprovalWaitSeconds = Math.Clamp(LanApprovalWaitSeconds, 10, 120);
        TerminalFontSize = double.IsFinite(TerminalFontSize) ? Math.Clamp(TerminalFontSize, 10, 32) : 14;
        if (TerminalMinimumLogLevel is not ("INFO" or "WARN" or "ERROR")) TerminalMinimumLogLevel = "INFO";
        if (!double.IsFinite(ControlCornerRadius)) ControlCornerRadius = 9;
        ControlCornerRadius = Math.Clamp(ControlCornerRadius, 0, 22);
        if (BackgroundImageStretch is not ("UniformToFill" or "Uniform")) BackgroundImageStretch = "UniformToFill";
        if (!System.Text.RegularExpressions.Regex.IsMatch(Accent ?? "", "^#[0-9a-fA-F]{6}$")) Accent = "#A895FF";
        foreach (var key in Layout.Keys.ToArray())
            if (key is not ("Navigation" or "Content" or "Player" or "Player.Info" or "Player.Transport" or "Player.Options") || Layout[key] is null || !Layout[key].IsValid) Layout.Remove(key);
    }
}
public sealed record LayoutRect(double X, double Y, double Width, double Height)
{
    public bool IsValid => double.IsFinite(X + Y + Width + Height) && X >= 0 && Y >= 0 && Width >= .12 && Height >= .1 && X + Width <= 1.001 && Y + Height <= 1.001;
}
