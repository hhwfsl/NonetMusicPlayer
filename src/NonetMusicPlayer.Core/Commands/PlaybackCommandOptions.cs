using System.Globalization;
using System.Text.Json.Nodes;
using NonetMusicPlayer.Core.Localization;

namespace NonetMusicPlayer.Core.Commands;

/// <summary>桌面弹窗和两个命令宿主使用相同的计时范围，倒计时只属于当前会话。</summary>
public static class PlaybackCommandOptions
{
    public const int MaxMinutes = 7 * 24 * 60;

    public static TimeSpan SleepDuration(PlayerCommand command)
    {
        var factor = command.Arguments.ElementAtOrDefault(1)?.ToLowerInvariant() switch
        {
            null or "m" or "min" or "minute" or "minutes" => 1,
            "h" or "hour" or "hours" => 60,
            _ => 0
        };
        if (factor == 0 || !int.TryParse(CommandResults.Required(command, 0), NumberStyles.None,
                CultureInfo.InvariantCulture, out var count) || count < 1 || count > MaxMinutes / factor)
            throw new FormatException(LocalizationCatalog.Get("Commands.SleepRange"));
        return TimeSpan.FromMinutes(count * factor);
    }

    public static JsonObject SleepStatus(DateTimeOffset? deadline, TimeSpan duration) => new()
    {
        ["active"] = deadline.HasValue,
        ["durationMinutes"] = deadline.HasValue ? (int)duration.TotalMinutes : 0,
        ["remainingSeconds"] = Math.Max(0, (int)Math.Ceiling((deadline - DateTimeOffset.UtcNow)?.TotalSeconds ?? 0)),
        ["deadlineUtc"] = deadline
    };

    public static bool Gapless(PlayerCommand command) => CommandResults.Required(command, 0).ToLowerInvariant() switch
    {
        "on" or "true" => true,
        "off" or "false" => false,
        _ => throw new FormatException(LocalizationCatalog.Format("Commands.Usage", "nonet player gapless [on|off]"))
    };
}
