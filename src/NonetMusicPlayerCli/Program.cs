using System.Text;
using System.Text.Json;
using NonetMusicPlayer.Core.Commands;
using NonetMusicPlayer.Core.Diagnostics;
using NonetMusicPlayer.Core.Persistence;
using NonetMusicPlayer.Core.Runtime;
using NonetMusicPlayer.Core.Localization;
using NonetMusicPlayer.Core.Updates;

namespace NonetMusicPlayerCli;

/// <summary>纯命令行入口；TTY 默认使用 TUI，管道、无 ANSI 终端和批处理使用逐行输出。</summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false); Console.InputEncoding = Encoding.UTF8;
        if (args.Length == 2 && args[0] == "--apply-update") return UpdateInstaller.RunHelper(args[1], ReleaseProduct.Cli);
        CancellationToken sleepExpired = default;
        var directory = Path.Combine(AppContext.BaseDirectory, "Data"); var commands = new List<string>(); var json = false; var noTui = false; var stay = false; var repl = false; var forceTui = false;
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                string Value() => ++i < args.Length ? args[i] : throw new FormatException(NonetMusicPlayer.Core.Localization.LocalizationCatalog.Get("Commands.MissingOption"));
                switch (args[i])
                {
                    case "--data": directory = Path.GetFullPath(Value()); break;
                    case "--command": commands.Add(Value()); break;
                    case "--json": json = true; noTui = true; break;
                    case "--no-tui": noTui = true; break;
                    case "--tui": noTui = false; forceTui = true; break;
                    case "--repl": repl = true; break;
                    case "--stay": stay = true; break;
                    case "--help": case "-h": PrintHelp(); return 0;
                    case "help" when !json && commands.Count == 0 && i == args.Length - 1: PrintHelp(); return 0;
                    default:
                        // 进程入口直接接受公开命令；各参数重新加引号，不改变路径和 Unicode 内容。
                        commands.Add("nonet " + string.Join(" ", args.Skip(i).Select(QuoteArgument))); i = args.Length; break;
                }
            }
            await using var session = new HeadlessPlayerSession(directory) { SoftwareVersion = ReleaseUpdateService.VersionOf(typeof(Program).Assembly) };
            sleepExpired = session.SleepExpired;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(sleepExpired);
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
            var router = new PlayerCommandRouter(session) { UnknownCommandsAsOutput = true }; session.ResultPublished += (_, result) => router.Publish(result);
            var exitCode = 0;
            var interactive = !json && !noTui && !Console.IsInputRedirected && (forceTui || !Console.IsOutputRedirected && Environment.GetEnvironmentVariable("TERM") != "dumb" && ConsoleCapabilities.EnableAnsi());
            if (interactive && forceTui) ConsoleCapabilities.EnableAnsi();
            if (!interactive || commands.Count > 0)
            {
                void PrintLog(LogEntry entry)
                {
                    if (!json && entry.Level >= TerminalOptions.ParseLevel(session.State.Settings.TerminalMinimumLogLevel)) Console.WriteLine(entry.Text);
                }
                void PrintResult(object? sender, CommandResult result)
                {
                    if (json) Console.WriteLine(JsonSerializer.Serialize(result, CoreJson.Rpc));
                    else if (result.Operation is "help" or "command.unknown") Console.WriteLine(result.Message);
                    else if (result.Operation == "music.share" && result.Data is System.Text.Json.Nodes.JsonValue link) Console.WriteLine(link.GetValue<string>());
                    else if (result.Data is not null) Console.WriteLine(result.Data.ToJsonString(CoreJson.Readable));
                }
                AppLog.EntryWritten += PrintLog;
                router.ResultPublished += PrintResult;
                try
                {
                foreach (var command in commands)
                {
                    var result = await router.ExecuteAsync(command, Console.IsInputRedirected ? null : definition => Confirm(definition, cancellation.Token), cancellation.Token);
                    if (!result.Success) exitCode = 1; if (session.ExitRequested) break;
                }
                if (interactive && stay && !session.ExitRequested)
                {
                    router.ResultPublished -= PrintResult;
                    AppLog.EntryWritten -= PrintLog;
                    if (repl) await new ConsolePlayerView(session, router).RunAsync(cancellation.Token); else await new ConsoleTuiView(session, router).RunAsync(cancellation.Token);
                }
                else if (commands.Count == 0 || stay)
                while (!session.ExitRequested && !cancellation.IsCancellationRequested)
                {
                    if (!Console.IsInputRedirected) Console.Write(PlayerTerminalSession.CommandPrompt);
                    var command = await ReadInputAsync(cancellation.Token);
                    if (command is null)
                    {
                        // --stay 的批处理即使已读到管道末尾，也应播放到已设置的截止时间。
                        if (stay && session.SleepTimerActive) await Task.Delay(Timeout.Infinite, cancellation.Token);
                        break;
                    }
                    if (string.IsNullOrWhiteSpace(command)) continue;
                    var result = await router.ExecuteAsync(command, Console.IsInputRedirected ? null : definition => Confirm(definition, cancellation.Token), cancellation.Token); if (!result.Success) exitCode = 1;
                }
                }
                finally { AppLog.Flush(); AppLog.EntryWritten -= PrintLog; router.ResultPublished -= PrintResult; }
            }
            else if (repl) await new ConsolePlayerView(session, router).RunAsync(cancellation.Token); else await new ConsoleTuiView(session, router).RunAsync(cancellation.Token);
            AppLog.Flush(); return exitCode;
        }
        catch (OperationCanceledException) when (sleepExpired.IsCancellationRequested) { return 0; }
        catch (OperationCanceledException) { return 130; }
        catch (Exception error) { Console.Error.WriteLine(AppLog.Redact(error.Message)); return 1; }
    }
    // 部分控制台的 ReadLineAsync 实际执行同步读取，独立等待使空闲时也能正常定时退出。
    private static Task<string?> ReadInputAsync(CancellationToken token) =>
        Task.Run(Console.ReadLine, token).WaitAsync(token);

    private static async Task<bool> Confirm(CommandDefinition definition, CancellationToken token)
    {
        Console.Write(LocalizationCatalog.Format("Terminal.ConfirmPrompt", CommandSyntax.PublicName(definition.Name))); return (await ReadInputAsync(token))?.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) == true;
    }
    private static void PrintHelp()
    {
        Console.WriteLine(LocalizationCatalog.Get("Terminal.CliHelp"));
        foreach (var command in PlayerCommandRouter.Definitions.Where(d => !d.DesktopOnly)) Console.WriteLine(command.PublicUsage);
    }
    private static string QuoteArgument(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
}
