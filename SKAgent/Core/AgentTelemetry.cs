using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace SKAgent.Core;

/// <summary>
/// 运行时可观测性：<see cref="ActivitySource"/> + <see cref="Meter"/>，名称都是 <c>SKAgent</c>。
///
/// 为什么需要：会话 JSONL 只记「发生了什么」，要回答「这一步慢在哪」（模型请求？某个工具？压缩？）
/// 得事后逐行对时间戳。.NET 自带的 System.Diagnostics 指标/追踪零依赖，随时可以外接观察：
/// <list type="bullet">
///   <item>指标：<c>dotnet-counters monitor -n SKAgent --counters SKAgent</c>（直方图显示 P50/P95/P99）；</item>
///   <item>追踪：任何 <see cref="ActivityListener"/>（dotnet-trace、OpenTelemetry 导出器）订阅 <c>SKAgent</c> 源即可，
///         层级为 <c>agent.turn → agent.step → agent.model_request / agent.tool</c>。</item>
/// </list>
/// 没有监听者时直方图/计数器的 Record/Add 与 Activity 的创建都是近乎零成本的空操作。
///
/// 轮 / 步 / 模型请求 / 工具四类耗时由 <see cref="Observe"/> 订阅 <see cref="AgentEventHub"/> 换算，
/// 不在对话循环里插埋点；压缩与提醒没有对应事件，由调用点直接调 <see cref="RecordCompaction"/> / <see cref="RecordNudge"/>。
/// </summary>
internal static class AgentTelemetry
{
    /// <summary>ActivitySource 与 Meter 的名称（dotnet-counters / 监听器按它订阅）。</summary>
    public const string SourceName = "SKAgent";

    private static readonly string? Version = typeof(AgentTelemetry).Assembly.GetName().Version?.ToString();

    public static readonly ActivitySource Source = new(SourceName, Version);
    public static readonly Meter Meter = new(SourceName, Version);

    public static readonly Histogram<double> TurnDuration =
        Meter.CreateHistogram<double>("skagent.turn.duration", "ms", "一轮对话（用户发言到交付）的耗时");

    public static readonly Histogram<double> StepDuration =
        Meter.CreateHistogram<double>("skagent.step.duration", "ms", "一步（一次模型请求 + 其后工具执行）的耗时");

    public static readonly Histogram<double> ModelRequestDuration =
        Meter.CreateHistogram<double>("skagent.model_request.duration", "ms", "一次逻辑模型请求的耗时（含流式接收）");

    public static readonly Histogram<double> ToolDuration =
        Meter.CreateHistogram<double>("skagent.tool.duration", "ms", "单次工具执行耗时");

    public static readonly Histogram<double> CompactionDuration =
        Meter.CreateHistogram<double>("skagent.compaction.duration", "ms", "一次上下文压缩的耗时（含摘要请求）");

    public static readonly Counter<long> Nudges =
        Meter.CreateCounter<long>("skagent.nudges", "{nudge}", "运行时提醒的触发次数（fired=false 表示被开关挡掉）");

    public static readonly Counter<long> Compactions =
        Meter.CreateCounter<long>("skagent.compactions", "{compaction}", "上下文压缩次数（按 reason / outcome 分）");

    /// <summary>记一次压缩（<c>CompactHistoryAsync</c> 收尾处调用）。</summary>
    public static void RecordCompaction(string reason, string outcome, double elapsedMs, bool ok = true)
    {
        var tags = new TagList { { "reason", reason }, { "outcome", outcome } };
        CompactionDuration.Record(elapsedMs, tags);
        Compactions.Add(1, tags);
        var end = DateTimeOffset.Now;
        EmitCompleted("agent.compaction", end.AddMilliseconds(-elapsedMs), end, default, tags, ok);
    }

    /// <summary>记一次提醒（<see cref="NudgeGate.Hit"/> / <see cref="NudgeGate.Skip"/> 调用）。</summary>
    public static void RecordNudge(string id, bool fired)
        => Nudges.Add(1, new TagList { { "nudge", id }, { "fired", fired } });

    /// <summary>
    /// 订阅事件总线，把轮/步/模型请求/工具的起止事件换算成耗时指标与 Activity。返回的句柄 Dispose 即退订。
    /// </summary>
    public static IDisposable Observe(AgentEventHub hub)
    {
        var observer = new Observer();
        return hub.Subscribe(observer.On, "telemetry");
    }

    /// <summary>
    /// 事件 → 指标/追踪的换算状态（每个总线一份）。
    /// 轮与步的 Activity 在开始事件时建好（子 Activity 要挂在它下面），模型请求与工具在结束事件时一次补齐；
    /// 全程不改动 <see cref="Activity.Current"/>：事件回调同步插在对话循环里，改了 Current 会沿着 async 流程漏出去。
    /// </summary>
    private sealed class Observer
    {
        private (int Turn, DateTimeOffset At, Activity? Activity)? _turn;
        private (int Turn, int Step, DateTimeOffset At, Activity? Activity)? _step;
        private readonly ConcurrentDictionary<(int Turn, int Step, int Attempt), (DateTimeOffset At, string Model, bool Streaming)> _requests = new();
        private readonly ConcurrentDictionary<string, (DateTimeOffset At, string Tool)> _tools = new(StringComparer.Ordinal);

        public void On(AgentEvent evt)
        {
            switch (evt)
            {
                case TurnStartedEvent e:
                    Finish(_turn?.Activity, e.At, ok: false); // 上一轮没收到结束事件：照样收口，避免泄漏
                    _turn = (e.Turn, e.At, StartDetached("agent.turn", e.At, default,
                        new TagList { { "turn", e.Turn }, { "model", e.Model } }));
                    break;

                case TurnFinishedEvent e when _turn is { } t && t.Turn == e.Turn:
                    TurnDuration.Record(Ms(t.At, e.At), new TagList { { "outcome", e.Outcome } });
                    t.Activity?.SetTag("outcome", e.Outcome);
                    t.Activity?.SetTag("steps", e.Steps);
                    Finish(t.Activity, e.At, e.Outcome == "ok");
                    _turn = null;
                    break;

                case StepStartedEvent e:
                    Finish(_step?.Activity, e.At, ok: false);
                    _step = (e.Turn, e.Step, e.At, StartDetached("agent.step", e.At, ParentOf(_turn?.Activity),
                        new TagList { { "turn", e.Turn }, { "step", e.Step } }));
                    break;

                case StepFinishedEvent e when _step is { } s && s.Turn == e.Turn && s.Step == e.Step:
                    StepDuration.Record(Ms(s.At, e.At));
                    s.Activity?.SetTag("tool_calls", e.ToolCalls);
                    Finish(s.Activity, e.At, ok: true);
                    _step = null;
                    break;

                case ModelRequestStartedEvent e:
                    _requests[(e.Turn, e.Step, e.Attempt)] = (e.At, e.Model, e.Streaming);
                    break;

                case ModelRequestFinishedEvent e:
                {
                    var found = _requests.TryRemove((e.Turn, e.Step, e.Attempt), out var started);
                    var tags = new TagList
                    {
                        { "outcome", e.Outcome }, { "model", found ? started.Model : "" }, { "streaming", found && started.Streaming },
                    };
                    ModelRequestDuration.Record(e.LatencyMs, tags);
                    tags.Add("attempt", e.Attempt);
                    tags.Add("tool_calls", e.ToolCalls);
                    var start = found ? started.At : e.At.AddMilliseconds(-e.LatencyMs);
                    EmitCompleted("agent.model_request", start, e.At, ParentOf(_step?.Activity ?? _turn?.Activity), tags, e.Outcome == "ok");
                    break;
                }

                case ToolStartedEvent e:
                    _tools[e.CallId] = (e.At, e.Tool);
                    break;

                case ToolFinishedEvent e when _tools.TryRemove(e.CallId, out var started):
                {
                    var tags = new TagList { { "tool", e.Tool }, { "error", e.IsError } };
                    ToolDuration.Record(Ms(started.At, e.At), tags);
                    EmitCompleted("agent.tool", started.At, e.At, ParentOf(_step?.Activity ?? _turn?.Activity), tags, !e.IsError);
                    break;
                }
            }
        }

        private static double Ms(DateTimeOffset from, DateTimeOffset to) => Math.Max(0, (to - from).TotalMilliseconds);
    }

    private static ActivityContext ParentOf(Activity? activity) => activity?.Context ?? default;

    /// <summary>建一个已开始、但不挂到 <see cref="Activity.Current"/> 的 Activity（没有监听者时返回 null）。</summary>
    private static Activity? StartDetached(string name, DateTimeOffset start, ActivityContext parent, TagList tags)
    {
        if (!Source.HasListeners()) return null;
        var previous = Activity.Current;
        try
        {
            var activity = Source.CreateActivity(name, ActivityKind.Internal, parent, tags);
            if (activity is null) return null;
            activity.SetStartTime(start.UtcDateTime);
            activity.Start();
            return activity;
        }
        finally
        {
            Activity.Current = previous;
        }
    }

    /// <summary>补齐结束时间并停止（同样不改动 <see cref="Activity.Current"/>）。</summary>
    private static void Finish(Activity? activity, DateTimeOffset end, bool ok)
    {
        if (activity is null || activity.IsStopped) return;
        var previous = Activity.Current;
        try
        {
            activity.SetStatus(ok ? ActivityStatusCode.Ok : ActivityStatusCode.Error);
            activity.SetEndTime(end.UtcDateTime);
            activity.Stop();
        }
        finally
        {
            Activity.Current = previous;
        }
    }

    /// <summary>补发一个起止时间都已知的 Activity。</summary>
    private static void EmitCompleted(string name, DateTimeOffset start, DateTimeOffset end, ActivityContext parent, TagList tags, bool ok)
        => Finish(StartDetached(name, start, parent, tags), end, ok);
}
