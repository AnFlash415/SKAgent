using System.Text;
using SKAgent.Plugins;

namespace SKAgent.Core;

public sealed partial class AgentService
{
    // ------------------------------------------------------------------
    // /stats：跨会话统计（会话数 / 消息 / 工具调用与失败 / 改动文件 / 工具排行）
    // ------------------------------------------------------------------

    private static readonly string StatsUsage =
        CommandOutput.Hint("用法: /stats [--days N] [--json] [--limit N]");

    /// <summary>
    /// 扫描会话目录做汇总。只读：只读 <c>Sessions/*.jsonl</c>，不写任何文件、不调模型。
    /// 单个会话文件读失败或含坏行都不影响整体统计（<see cref="SessionStats.ScanSession"/> 内部跳过）。
    /// </summary>
    private void HandleStatsCommand(string input)
    {
        var tokens = TokenizeArgs(input.Length > "/stats".Length ? input["/stats".Length..] : "");
        var days = 0;
        var asJson = false;
        var toolLimit = SessionStats.DefaultToolLimit;

        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            switch (t.ToLowerInvariant())
            {
                case "--json":
                    asJson = true;
                    continue;
                case "--days" or "-d":
                {
                    if (i + 1 >= tokens.Count || !int.TryParse(tokens[++i], out var d) || d < 0)
                    {
                        Console.WriteLine(CommandOutput.Failure("--days 需要一个非负整数（0 表示全部）"));
                        Console.WriteLine(StatsUsage);
                        return;
                    }
                    days = d;
                    continue;
                }
                case "--limit" or "-n":
                {
                    if (i + 1 >= tokens.Count || !int.TryParse(tokens[++i], out var n) || n <= 0)
                    {
                        Console.WriteLine(CommandOutput.Failure("--limit 需要一个正整数"));
                        Console.WriteLine(StatsUsage);
                        return;
                    }
                    toolLimit = n;
                    continue;
                }
                default:
                    Console.WriteLine(CommandOutput.Failure($"未知选项: {t}"));
                    Console.WriteLine(StatsUsage);
                    return;
            }
        }

        var scans = new List<SessionStats.SessionScan?>();
        foreach (var info in _sessions.ListSessions())
        {
            try
            {
                scans.Add(SessionStats.ScanSession(info.Id, File.ReadAllLines(info.FilePath, Encoding.UTF8)));
            }
            catch (Exception ex)
            {
                // 单个文件读不到（被占用/权限）不拖垮整体统计
                Console.WriteLine(CommandOutput.Warning($"[统计] 跳过 {info.Id}：{ex.Message}"));
            }
        }

        var report = SessionStats.BuildReport(scans, days, toolLimit: toolLimit);
        Console.WriteLine(asJson
            ? SessionStats.FormatJson(report)
            : SessionStats.FormatReport(report, days));
    }

    // ------------------------------------------------------------------
    // /timeline：单个会话的时间线复盘（逐轮耗时 + 可疑点，见 SessionTimeline）
    // ------------------------------------------------------------------

    private static readonly string TimelineUsage =
        CommandOutput.Hint("用法: /timeline [会话ID] [--verbose] [--gap 秒]");

    /// <summary>只读：读会话文件交给 <see cref="SessionTimeline.Analyze"/>，不写文件、不调模型。</summary>
    private void HandleTimelineCommand(string input)
    {
        var tokens = TokenizeArgs(input.Length > "/timeline".Length ? input["/timeline".Length..] : "");
        string? sessionId = null;
        var verbose = false;
        TimeSpan? gap = null;

        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            switch (t.ToLowerInvariant())
            {
                case "--verbose" or "-v":
                    verbose = true;
                    continue;
                case "--gap":
                {
                    if (i + 1 >= tokens.Count || !int.TryParse(tokens[++i], out var s) || s <= 0)
                    {
                        Console.WriteLine(CommandOutput.Failure("--gap 需要一个正整数（秒）"));
                        Console.WriteLine(TimelineUsage);
                        return;
                    }
                    gap = TimeSpan.FromSeconds(s);
                    continue;
                }
                default:
                    if (t.StartsWith('-') || sessionId is not null)
                    {
                        Console.WriteLine(CommandOutput.Failure($"未知选项: {t}"));
                        Console.WriteLine(TimelineUsage);
                        return;
                    }
                    sessionId = t;
                    continue;
            }
        }

        var id = sessionId ?? _sessions.SessionId;
        var info = _sessions.FindSession(id);
        if (info is null)
        {
            Console.WriteLine(sessionId is null
                ? CommandOutput.Hint("（当前会话还没有落盘记录）")
                : CommandOutput.Failure($"找不到会话: {sessionId}"));
            return;
        }

        string[] lines;
        try
        {
            // 当前会话文件可能正被追加：按共享读打开，不和写入方抢锁。
            using var stream = new FileStream(info.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            lines = reader.ReadToEnd().Split('\n');
        }
        catch (Exception ex)
        {
            Console.WriteLine(CommandOutput.Failure($"读取会话失败: {ex.Message}"));
            return;
        }

        var report = SessionTimeline.Analyze(lines, gap);
        Console.WriteLine(SessionTimeline.Format(report, info.Id, verbose));
    }

    // ------------------------------------------------------------------
    // /nudges：提醒与护栏的开关、本次进程命中次数
    // ------------------------------------------------------------------

    /// <summary>
    /// 列出全部提醒/护栏。开关来自设置（<c>DisabledNudges</c>），计数是**本次进程**的——
    /// 跨会话命中率在 <c>/stats</c> 里看（<c>role:"nudge"</c> 记录聚合）。
    /// 只读，不写文件、不调模型。
    /// </summary>
    private void HandleNudgesCommand()
    {
        Console.WriteLine(NudgeGate.Format());
        var toggleable = NudgeGate.All.Count(n => n.CanDisable);
        Console.WriteLine(CommandOutput.Hint(
            $"用法: /config set DisabledNudges intent,todo 关闭指定提醒（可关 {toggleable} 条，"
            + "改完即时生效；安全类常开，写了会被忽略并提示）"));
        Console.WriteLine(CommandOutput.Hint("跨会话命中率: /stats（或 /stats --days 7）"));
    }

    // ------------------------------------------------------------------
    // /usage：跨会话 token 用量与费用（按模型 / 按天 / 按会话）
    // ------------------------------------------------------------------

    private static readonly string UsageCommandUsage =
        CommandOutput.Hint("用法: /usage [--days N] [--json] [--limit N]");

    /// <summary>
    /// 扫描会话目录汇总用量。只读：只读 <c>Sessions/*.jsonl</c>，不写文件、不调模型。
    /// 用量来自 <see cref="SessionStore.AppendUsage"/> 写入的 <c>role=usage</c> 记录
    /// （每轮结束按模型各写一条），旧会话没有这类记录时自然为 0。
    /// </summary>
    private void HandleUsageCommand(string input)
    {
        var tokens = TokenizeArgs(input.Length > "/usage".Length ? input["/usage".Length..] : "");
        var days = 0;
        var asJson = false;
        var limit = UsageStats.DefaultLimit;

        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            switch (t.ToLowerInvariant())
            {
                case "--json":
                    asJson = true;
                    continue;
                case "--days" or "-d":
                {
                    if (i + 1 >= tokens.Count || !int.TryParse(tokens[++i], out var d) || d < 0)
                    {
                        Console.WriteLine(CommandOutput.Failure("--days 需要一个非负整数（0 表示全部）"));
                        Console.WriteLine(UsageCommandUsage);
                        return;
                    }
                    days = d;
                    continue;
                }
                case "--limit" or "-n":
                {
                    if (i + 1 >= tokens.Count || !int.TryParse(tokens[++i], out var n) || n <= 0)
                    {
                        Console.WriteLine(CommandOutput.Failure("--limit 需要一个正整数"));
                        Console.WriteLine(UsageCommandUsage);
                        return;
                    }
                    limit = n;
                    continue;
                }
                default:
                    Console.WriteLine(CommandOutput.Failure($"未知选项: {t}"));
                    Console.WriteLine(UsageCommandUsage);
                    return;
            }
        }

        var scans = new List<UsageStats.SessionUsageScan?>();
        foreach (var info in _sessions.ListSessions())
        {
            try
            {
                scans.Add(UsageStats.ScanSession(info.Id, File.ReadAllLines(info.FilePath, Encoding.UTF8)));
            }
            catch (Exception ex)
            {
                // 单个文件读不到（被占用/权限）不拖垮整体统计
                Console.WriteLine(CommandOutput.Warning($"[用量] 跳过 {info.Id}：{ex.Message}"));
            }
        }

        var report = UsageStats.BuildReport(scans, days, limit: limit, pricingFor: PricingFor);
        Console.WriteLine(asJson
            ? UsageStats.FormatJson(report)
            : UsageStats.FormatReport(report, days));
    }

}
