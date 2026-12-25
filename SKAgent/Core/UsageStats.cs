using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SKAgent.Core;

/// <summary>按某个维度（模型 / 日期）汇总的用量。</summary>
public sealed record UsageBucket(string Key, TokenUsage Usage, decimal? Cost);

/// <summary>单个会话的用量汇总。</summary>
public sealed record SessionUsageRow(
    string Id,
    DateTime Started,
    DateTime LastActivity,
    int Turns,
    TokenUsage Usage,
    decimal? Cost);

/// <summary>跨会话用量报告（<c>/usage</c> 的渲染输入）。</summary>
public sealed record UsageReport(
    int Sessions,
    int Turns,
    TokenUsage Total,
    decimal? TotalCost,
    int PricedModels,
    int UnpricedModels,
    IReadOnlyList<UsageBucket> ByModel,
    IReadOnlyList<UsageBucket> ByDay,
    IReadOnlyList<SessionUsageRow> SessionRows)
{
    /// <summary>是否至少有一个模型配置了单价。</summary>
    public bool HasPricing => PricedModels > 0;
}

/// <summary>
/// 跨会话 token 用量与费用（<c>/usage</c>）：扫描 <c>Sessions/*.jsonl</c> 里
/// <see cref="SessionStore.AppendUsage"/> 写入的 <c>role=usage</c> 记录，按模型 / 日期 / 会话汇总，
/// 再按 <see cref="AgentSettings.ModelPricing"/> 计算成本。
///
/// **为什么单独一层**：扫描、聚合、成本计算与渲染都与 IO 无关，放在纯静态类里可以离线穷举测试；
/// 命令层只负责读文件、取单价与打印。
///
/// 与 <c>/stats</c> 的分工：<c>/stats</c> 看「做了多少事」（消息 / 工具 / 文件），
/// <c>/usage</c> 看「花了多少 token 与钱」；与 <c>/cost</c> 的分工：<c>/cost</c> 只看当前会话，
/// <c>/usage</c> 跨全部会话（可 <c>--days</c> 限定范围）。
///
/// 容错原则：坏行 / 缺字段 / 非法时间戳一律跳过该行或按 0 处理——用量统计不该因一条脏记录失败。
/// 旧会话没有 <c>usage</c> 记录时自然贡献 0，不会报错。
/// </summary>
public static class UsageStats
{
    /// <summary>默认展示的会话条数。</summary>
    public const int DefaultLimit = 10;

    /// <summary>文本报告里「按天」最多展示的天数。</summary>
    public const int MaxDayRows = 14;

    /// <summary>一个会话的扫描中间结果（供 <see cref="BuildReport"/> 跨会话聚合）。</summary>
    public sealed class SessionUsageScan
    {
        public required string Id { get; init; }
        public DateTime Started { get; set; }
        public DateTime LastActivity { get; set; }

        /// <summary>该会话的助手回复条数（粗粒度「轮数」）。</summary>
        public int Turns { get; set; }

        /// <summary>该会话累计用量。</summary>
        public TokenUsage Total { get; private set; }

        /// <summary>按模型累计用量。</summary>
        public Dictionary<string, TokenUsage> ByModel { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>按日期（本地日期）累计用量。</summary>
        public SortedDictionary<DateTime, TokenUsage> ByDay { get; } = new();

        /// <summary>登记一条用量记录；<paramref name="timestamp"/> 缺失时不进按天统计。</summary>
        public void Add(string model, TokenUsage usage, DateTime? timestamp)
        {
            Total += usage;
            ByModel.TryGetValue(model, out var modelPrev);
            ByModel[model] = modelPrev + usage;
            if (timestamp is { } ts)
            {
                var day = ts.Date;
                ByDay.TryGetValue(day, out var dayPrev);
                ByDay[day] = dayPrev + usage;
            }
        }
    }

    /// <summary>
    /// 扫描一个会话的全部原始行。返回 null 表示没有任何可用的时间戳（空文件 / 全是坏行）。
    /// </summary>
    public static SessionUsageScan? ScanSession(string id, IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(lines);

        var scan = new SessionUsageScan { Id = id };
        var sawTimestamp = false;

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                continue; // 坏行跳过：统计不该因一条脏记录失败
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    continue;

                var ts = GetTimestamp(root);
                if (ts is { } stamp)
                {
                    sawTimestamp = true;
                    if (scan.Started == default || stamp < scan.Started)
                        scan.Started = stamp;
                    if (scan.LastActivity == default || stamp > scan.LastActivity)
                        scan.LastActivity = stamp;
                }

                var role = GetString(root, "role");

                // 工具调用前的旁白也是 assistant 行（partial: true），只是同一轮里的过程说明，
                // 不是新的一轮；否则一轮对话会被统计成 5、6 轮。
                if (role == "assistant")
                {
                    if (IsPartial(root)) continue;
                    scan.Turns++;
                    continue;
                }
                if (role != "usage")
                    continue;

                var model = GetString(root, "model").Trim();
                if (model.Length == 0)
                    model = "unknown";

                var prompt = GetInt(root, "prompt");
                var completion = GetInt(root, "completion");
                var cached = GetInt(root, "cached");
                var reasoning = GetInt(root, "reasoning");
                var requests = GetInt(root, "requests");

                // 空记录（没有 tokens 也没有请求次数）直接忽略；缺 requests 的旧记录按 1 次请求算
                if (requests == 0 && prompt + completion == 0)
                    continue;
                if (requests == 0)
                    requests = 1;

                scan.Add(model, new TokenUsage(prompt, completion, cached, reasoning, requests), ts);
            }
        }

        return sawTimestamp ? scan : null;
    }

    /// <summary>
    /// 跨会话汇总。
    /// </summary>
    /// <param name="scans">各会话扫描结果（可为 null 项，自动忽略）。</param>
    /// <param name="days">只统计最近 N 天有活动的会话；0 或负数表示全部。</param>
    /// <param name="now">当前时间（便于测试注入）。</param>
    /// <param name="pricingFor">按模型取单价；返回 null 表示该模型未配置单价（成本记为 null）。</param>
    /// <param name="limit">会话明细条数（夹取到 1..200）。</param>
    public static UsageReport BuildReport(
        IEnumerable<SessionUsageScan?> scans,
        int days = 0,
        DateTime? now = null,
        Func<string, ModelPricing?>? pricingFor = null,
        int limit = DefaultLimit)
    {
        ArgumentNullException.ThrowIfNull(scans);

        limit = Math.Clamp(limit, 1, 200);
        var cutoff = days > 0 ? (now ?? DateTime.Now).AddDays(-days) : (DateTime?)null;

        var byModel = new Dictionary<string, TokenUsage>(StringComparer.OrdinalIgnoreCase);
        var byDay = new SortedDictionary<DateTime, TokenUsage>();
        var rows = new List<SessionUsageRow>();
        var total = TokenUsage.Zero;
        var sessions = 0;
        var turns = 0;

        foreach (var scan in scans)
        {
            if (scan is null || scan.Started == default)
                continue;
            // 没有 usage 记录的旧会话（或本轮网关没给 usage）不进用量报表——
            // 否则「最近会话」会混进一堆 0 token 的条目，把真正的用量淹没。
            if (scan.Total.Requests == 0)
                continue;
            if (cutoff is { } c && scan.LastActivity < c)
                continue;

            sessions++;
            turns += scan.Turns;
            total += scan.Total;

            foreach (var (model, usage) in scan.ByModel)
            {
                byModel.TryGetValue(model, out var prev);
                byModel[model] = prev + usage;
            }
            foreach (var (day, usage) in scan.ByDay)
            {
                byDay.TryGetValue(day, out var prev);
                byDay[day] = prev + usage;
            }

            decimal? cost = null;
            if (pricingFor is not null)
            {
                foreach (var (model, usage) in scan.ByModel)
                {
                    if (TokenCost.Compute(usage, pricingFor(model)) is { } c2)
                        cost = (cost ?? 0m) + c2;
                }
            }

            rows.Add(new SessionUsageRow(scan.Id, scan.Started, scan.LastActivity, scan.Turns, scan.Total, cost));
        }

        var modelRows = new List<UsageBucket>();
        decimal? totalCost = null;
        var priced = 0;
        var unpriced = 0;
        foreach (var (model, usage) in byModel
                     .OrderByDescending(kv => kv.Value.TotalTokens)
                     .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            var cost = pricingFor is null ? null : TokenCost.Compute(usage, pricingFor(model));
            if (cost is { } c)
            {
                totalCost = (totalCost ?? 0m) + c;
                priced++;
            }
            else
            {
                unpriced++;
            }
            modelRows.Add(new UsageBucket(model, usage, cost));
        }

        var dayRows = byDay
            .OrderByDescending(kv => kv.Key)
            .Select(kv => new UsageBucket(
                kv.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), kv.Value, null))
            .ToList();

        var sessionRows = rows
            .OrderByDescending(r => r.LastActivity)
            .Take(limit)
            .ToList();

        return new UsageReport(sessions, turns, total, totalCost, priced, unpriced,
            modelRows, dayRows, sessionRows);
    }

    /// <summary>终端报告（纯文本，无 ANSI）。<paramref name="days"/> 只影响标题里的范围说明。</summary>
    public static string FormatReport(UsageReport report, int days = 0)
    {
        ArgumentNullException.ThrowIfNull(report);

        var scope = days > 0 ? $"近 {days} 天" : "全部";
        var sb = new StringBuilder();
        sb.AppendLine(CommandOutput.Section($"用量统计（{scope}，共 {report.Sessions} 个会话 · {report.Turns} 轮）"));

        if (report.Sessions == 0 || (report.Total.Requests == 0 && report.Total.TotalTokens == 0))
        {
            sb.AppendLine(CommandOutput.Hint("（还没有用量记录：每轮结束会把 role=usage 记录写进会话文件）"));
            return sb.ToString().TrimEnd();
        }

        // 键值行统一 `  - 标签：值`：状态槽（`  `）之后自带条目符号，冒号用全角——
        // 旧写法靠空格对齐（`合计      : `）在中文标签宽度变化时会整列错开。
        sb.AppendLine(CommandOutput.Detail($"- 合计：{TokenUsageFormatter.Format(report.Total)}"));
        sb.AppendLine(CommandOutput.Detail($"- 请求次数：{N(report.Total.Requests)}"));

        if (report.TotalCost is { } cost)
        {
            var note = report.UnpricedModels > 0
                ? $"（{report.UnpricedModels} 个模型未配置单价，仅统计已配置的）"
                : "（按 ModelPricing，美元 / 百万 token）";
            sb.AppendLine(CommandOutput.Detail($"- 费用估算：{TokenCost.Format(cost)}{note}"));
        }
        else
        {
            sb.AppendLine(CommandOutput.Detail("- 费用估算：未配置 ModelPricing，无法估算金额（token 统计照常可用）。"));
            // 与 /cost 同一口径：按实际出现过的模型名给出可粘贴的骨架，价格留给用户填（不猜）。
            var unpriced = report.ByModel
                .Where(m => m.Cost is null)
                .Select(m => m.Key)
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToList();
            if (unpriced.Count > 0)
            {
                sb.AppendLine(CommandOutput.Hint("填进 appsettings.json（美元 / 百万 token；<…> 是要你替换的占位符，替换后才是合法 JSON）："));
                sb.AppendLine(CommandOutput.Detail("  \"ModelPricing\": {"));
                for (var i = 0; i < unpriced.Count; i++)
                {
                    var comma = i == unpriced.Count - 1 ? "" : ",";
                    sb.AppendLine(CommandOutput.Detail(
                        $"    \"{unpriced[i]}\": {{ \"InputPerMillion\": <输入单价>, \"OutputPerMillion\": <输出单价> }}{comma}"));
                }
                sb.AppendLine(CommandOutput.Detail("  }"));
            }
        }

        if (report.ByModel.Count > 0)
        {
            sb.AppendLine(CommandOutput.Head("按模型"));
            // 按显示宽度补齐：模型名通常是 ASCII，但本地部署名可能带中文，PadRight 会错列。
            var width = report.ByModel.Max(m => ContextReport.DisplayWidth(m.Key));
            foreach (var m in report.ByModel)
            {
                var price = m.Cost is { } c
                    ? "，" + TokenCost.Format(c)
                    : "，未配置单价";
                sb.AppendLine(CommandOutput.Detail(
                    $"- {ContextReport.PadRightDisplay(m.Key, width)}  {TokenUsageFormatter.Format(m.Usage)}（{N(m.Usage.Requests)} 次）{price}"));
            }
        }

        if (report.ByDay.Count > 0)
        {
            sb.AppendLine(CommandOutput.Head("按天"));
            foreach (var d in report.ByDay.Take(MaxDayRows))
            {
                sb.AppendLine(CommandOutput.Detail($"- {d.Key}  输入 {N(d.Usage.PromptTokens)} / 输出 {N(d.Usage.CompletionTokens)}"
                    + $" / 合计 {N(d.Usage.TotalTokens)} tokens（{N(d.Usage.Requests)} 次）"));
            }
            if (report.ByDay.Count > MaxDayRows)
                sb.AppendLine(CommandOutput.Detail($"- …（更早的 {report.ByDay.Count - MaxDayRows} 天已省略）"));
        }

        if (report.SessionRows.Count > 0)
        {
            sb.AppendLine(CommandOutput.Head("最近会话"));
            foreach (var r in report.SessionRows)
            {
                var price = r.Cost is { } c ? $" · {TokenCost.Format(c)}" : "";
                sb.AppendLine(CommandOutput.Detail($"- {r.Id}  {r.Turns} 轮 · 合计 {N(r.Usage.TotalTokens)} tokens{price} · {r.LastActivity:MM-dd HH:mm}"));
            }
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>结构化输出（中文不转义，便于模型/脚本直接读）。</summary>
    public static string FormatJson(UsageReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
               {
                   Indented = true,
                   Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
               }))
        {
            writer.WriteStartObject();
            // 计数字段叫 sessionCount：下面明细数组也叫 sessions，同名会让消费方取到数组而丢掉计数
            writer.WriteNumber("sessionCount", report.Sessions);
            writer.WriteNumber("turns", report.Turns);
            WriteTokens(writer, "tokens", report.Total);
            WriteCost(writer, "cost", report.TotalCost);
            writer.WriteBoolean("hasPricing", report.HasPricing);
            writer.WriteNumber("unpricedModels", report.UnpricedModels);

            writer.WriteStartArray("byModel");
            foreach (var m in report.ByModel)
            {
                writer.WriteStartObject();
                writer.WriteString("model", m.Key);
                WriteTokenFields(writer, m.Usage);
                WriteCost(writer, "cost", m.Cost);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteStartArray("byDay");
            foreach (var d in report.ByDay)
            {
                writer.WriteStartObject();
                writer.WriteString("date", d.Key);
                WriteTokenFields(writer, d.Usage);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteStartArray("sessions");
            foreach (var r in report.SessionRows)
            {
                writer.WriteStartObject();
                writer.WriteString("id", r.Id);
                writer.WriteString("started", r.Started.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                writer.WriteString("lastActivity", r.LastActivity.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                writer.WriteNumber("turns", r.Turns);
                WriteTokenFields(writer, r.Usage);
                WriteCost(writer, "cost", r.Cost);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteTokens(Utf8JsonWriter writer, string name, TokenUsage usage)
    {
        writer.WriteStartObject(name);
        writer.WriteNumber("prompt", usage.PromptTokens);
        writer.WriteNumber("completion", usage.CompletionTokens);
        writer.WriteNumber("cached", usage.CachedTokens);
        writer.WriteNumber("reasoning", usage.ReasoningTokens);
        writer.WriteNumber("total", usage.TotalTokens);
        writer.WriteNumber("requests", usage.Requests);
        writer.WriteEndObject();
    }

    private static void WriteTokenFields(Utf8JsonWriter writer, TokenUsage usage)
    {
        writer.WriteNumber("prompt", usage.PromptTokens);
        writer.WriteNumber("completion", usage.CompletionTokens);
        writer.WriteNumber("cached", usage.CachedTokens);
        writer.WriteNumber("reasoning", usage.ReasoningTokens);
        writer.WriteNumber("total", usage.TotalTokens);
        writer.WriteNumber("requests", usage.Requests);
    }

    private static void WriteCost(Utf8JsonWriter writer, string name, decimal? cost)
    {
        if (cost is { } value)
            writer.WriteNumber(name, Math.Round(value, 6));
        else
            writer.WriteNull(name);
    }

    private static string GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";

    /// <summary>工具调用前的过程说明行（<c>partial: true</c>），不计入对话轮数。</summary>
    private static bool IsPartial(JsonElement element)
        => element.TryGetProperty("partial", out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>非负整数；缺失/类型不符/负数一律按 0。</summary>
    private static int GetInt(JsonElement element, string name)
        => element.TryGetProperty(name, out var v)
           && v.ValueKind == JsonValueKind.Number
           && v.TryGetInt32(out var n)
            ? Math.Max(0, n)
            : 0;

    /// <summary>时间戳：接受可解析的 ISO 字符串；非法/缺失返回 null。</summary>
    private static DateTime? GetTimestamp(JsonElement root)
    {
        if (!root.TryGetProperty("ts", out var ts) || ts.ValueKind != JsonValueKind.String)
            return null;
        return ts.TryGetDateTime(out var dt) ? dt : null;
    }

    private static string N(int value) => value.ToString("N0", CultureInfo.InvariantCulture);
}
