using System.Text;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// <c>/bashes</c>（对标 Claude Code 的后台命令视图）：查看 / 停止 / 读日志。
///
/// 参数解析与清单渲染都是纯函数（不碰 Console、不启动进程），便于离线 E2E 覆盖；
/// 真正操作进程仍走 <see cref="BackgroundCommandRegistry.Shared"/>，
/// 与模型工具 <c>list_commands</c> / <c>stop_command</c> / <c>read_command_output</c> 共用一套实现。
/// </summary>
public static class BashesCommand
{
    public enum Action
    {
        /// <summary>列出全部后台命令。</summary>
        List,
        /// <summary>停止一个（整个进程树）。</summary>
        Stop,
        /// <summary>停止全部。</summary>
        StopAll,
        /// <summary>读取日志尾部。</summary>
        Read,
    }

    /// <summary>解析后的请求。<see cref="Lines"/> 只在 <see cref="Action.Read"/> 时有意义。</summary>
    public sealed record Request(Action Action, int? Pid = null, int Lines = 0);

    /// <summary>
    /// 解析 <c>/bashes</c> 之后的参数：
    /// <c>""</c> / <c>list</c> → 列出；<c>stop &lt;PID&gt;</c> / <c>stop all</c> → 停止；
    /// <c>read &lt;PID&gt; [行数]</c> → 读日志尾部（默认 100，夹取 1~500）。
    /// 出错时 <paramref name="error"/> 非空，<see cref="Request"/> 仍返回一个可用的默认值。
    /// </summary>
    public static Request Parse(string? args, out string? error)
    {
        error = null;
        var parts = (args ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return new Request(Action.List);

        switch (parts[0].ToLowerInvariant())
        {
            case "list":
                if (parts.Length > 1)
                    error = Usage();
                return new Request(Action.List);

            case "stop":
                if (parts.Length < 2)
                {
                    error = "用法: /bashes stop <PID> | /bashes stop all";
                    return new Request(Action.Stop);
                }
                if (parts[1].Equals("all", StringComparison.OrdinalIgnoreCase))
                    return new Request(Action.StopAll);
                if (!int.TryParse(parts[1], out var pid) || pid <= 0)
                {
                    error = $"PID 不合法: {parts[1]}（要停止全部请用 stop all）";
                    return new Request(Action.Stop);
                }
                return new Request(Action.Stop, pid);

            case "read":
                if (parts.Length < 2 || !int.TryParse(parts[1], out var readPid) || readPid <= 0)
                {
                    error = "用法: /bashes read <PID> [行数]";
                    return new Request(Action.Read);
                }
                var lines = 100;
                if (parts.Length >= 3 && (!int.TryParse(parts[2], out lines) || lines <= 0))
                {
                    error = $"行数不合法: {parts[2]}（需要正整数）";
                    return new Request(Action.Read, readPid);
                }
                return new Request(Action.Read, readPid, Math.Clamp(lines, 1, 500));

            default:
                error = $"未知子命令: {parts[0]}（可用: list / stop / read）";
                return new Request(Action.List);
        }
    }

    /// <summary>用法一行（出错时提示）。</summary>
    public static string Usage() =>
        "/bashes [list] | /bashes stop <PID> | /bashes stop all | /bashes read <PID> [行数]";

    /// <summary>
    /// 后台命令清单文本。<c>/bashes</c> 与模型的 <c>list_commands</c> 共用这一份渲染口径，
    /// 避免两处措辞漂移。
    /// </summary>
    public static string Format(IReadOnlyList<BackgroundCommandRegistry.Snapshot>? entries)
    {
        if (entries is null || entries.Count == 0)
            return CommandOutput.Hint("当前没有后台命令。");

        var sb = new StringBuilder();
        sb.AppendLine(CommandOutput.Head($"后台命令 {entries.Count} 个（停止: /bashes stop <PID>，读日志: /bashes read <PID>）："));
        foreach (var s in entries)
        {
            var state = s.Running
                ? "运行中"
                : s.ExitCode is { } code ? $"已退出（退出码 {code}）" : "已退出";
            // 标题 + `  - ` 条目 + 续行：与任务清单/交付物清单/本轮改动同一套缩进树。
            sb.AppendLine(CommandOutput.Detail($"- PID {s.Pid} [{state}] 启动于 {s.StartedAt:HH:mm:ss}  命令: {Truncate(s.Command, 120)}"));
            // 续行对齐到条目正文列（`  - ` 之后），与任务清单的折行续行同一口径。
            sb.AppendLine(CommandOutput.Detail($"  日志：{s.LogPath}"));
        }
        return sb.ToString().TrimEnd();
    }

    private static string Truncate(string text, int maxLen) =>
        string.IsNullOrEmpty(text) || text.Length <= maxLen ? text : text[..maxLen] + "…";
}
