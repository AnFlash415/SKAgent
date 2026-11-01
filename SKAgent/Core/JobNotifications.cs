using System.Text;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// 后台任务完成通知的格式化与识别（对标 harness 的 job completion 唤醒）。
///
/// 后台命令可能比启动它的工具调用活得久：调用 <c>run_command(background=true)</c> 后模型继续做别的事，
/// 任务结束时如果没人告诉它，它只能靠反复 <c>wait_command</c> 轮询。这里把「结束了什么、结果如何、
/// 日志在哪」压成一条通知：
/// <list type="bullet">
///   <item><b>忙</b>（正在一轮对话里）→ 排进 AgentService 队列，下一次模型请求前注入；</item>
///   <item><b>空闲</b>（停在输入栏）→ 经 <c>AgentService.JobCompleted</c> 写进输入通道，开新一轮。</item>
/// </list>
/// 通知以固定前缀 <see cref="Prefix"/> 开头，<c>SendAsync</c> 据此判定「这是系统通知，不是用户新指令」，
/// 落盘为 <c>role:"notification"</c>（而不是 user），避免污染用户指令链与压缩摘要。
/// </summary>
public static class JobNotifications
{
    /// <summary>通知固定前缀（同时也是注入消息的识别标记，见 InjectedPromptMarkers）。</summary>
    public const string Prefix = "【后台任务完成】";

    /// <summary>通知里最多附带多少字符的日志尾部（超过取最后一段）。</summary>
    public const int MaxTailChars = 1200;

    /// <summary>判断一段输入是否是后台任务完成通知（允许前导空白）。</summary>
    public static bool IsNotification(string? text)
        => text is not null && text.TrimStart().StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>把 settled 事件渲染成给模型看的通知文本。</summary>
    public static string Format(BackgroundCommandRegistry.JobEvent job, int maxTailChars = MaxTailChars)
    {
        var duration = job.SettledAt is { } settledAt ? settledAt - job.StartedAt : TimeSpan.Zero;

        var sb = new StringBuilder();
        sb.Append(Prefix).Append(" PID ").Append(job.Pid).Append(' ')
          .Append(DescribeOutcome(job.Outcome, job.ExitCode))
          .Append("（耗时 ").Append(FormatDuration(duration)).AppendLine("）");
        sb.Append("命令: ").AppendLine(job.Command);
        sb.Append("日志: ").AppendLine(job.LogPath);

        var tail = job.Tail ?? "";
        var truncated = tail.Length > maxTailChars && maxTailChars > 0;
        if (truncated) tail = "…" + tail[^maxTailChars..];
        sb.AppendLine();
        sb.AppendLine("【日志尾部】");
        sb.AppendLine(tail.TrimEnd().Length == 0 ? "（无输出）" : tail.TrimEnd());
        sb.AppendLine();
        sb.Append("这是后台任务的完成通知，不是用户的新指令。请据此更新判断：成功则继续原计划；")
          .Append("失败则按日志尾部排查或向用户说明。需要完整日志可用 read_file 分段读取上面的路径。");
        return sb.ToString();
    }

    /// <summary>短暂时长可读化：12.3s / 2m05s / 1h02m。</summary>
    public static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero) duration = TimeSpan.Zero;
        if (duration.TotalSeconds < 60) return $"{duration.TotalSeconds:F1}s";
        if (duration.TotalMinutes < 60) return $"{(int)duration.TotalMinutes}m{duration.Seconds:D2}s";
        return $"{(int)duration.TotalHours}h{duration.Minutes:D2}m";
    }

    private static string DescribeOutcome(string? outcome, int? exitCode)
    {
        var code = exitCode is null ? "退出码未知" : $"退出码 {exitCode}";
        return outcome switch
        {
            "killed" => $"已停止（{code}）",
            "teardown" => $"会话收尾时停止（{code}）",
            _ => exitCode == 0 ? "已结束（退出码 0）" : $"已退出（{code}）",
        };
    }
}
