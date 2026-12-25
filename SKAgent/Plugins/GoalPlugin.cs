using System.ComponentModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SKAgent.Llm;
using SKAgent.Core;

namespace SKAgent.Plugins;

/// <summary>
/// 跨轮目标工具（对标 dsh 的 goal tools）：
/// <c>get_goal</c> 读取、<c>create_goal</c> 创建、<c>update_goal</c> 按 CAS（id + revision）修改。
/// 统一返回紧凑 JSON：<c>{"goal": {...}|null, "activation": "armed|disarmed"}</c>。
///
/// 策略：自主续行（goal round）中只允许 complete / block——创建、编辑、暂停、恢复、清除都必须由人发起，
/// 防止模型自己改目标或把已经暂停的目标重新跑起来。
/// </summary>
public sealed class GoalPlugin
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private readonly GoalStore _goals;
    private readonly bool _autoContinue;
    private readonly Func<bool> _inAutonomousRound;

    public GoalPlugin(GoalStore goals, bool autoContinue, Func<bool> inAutonomousRound)
    {
        _goals = goals ?? throw new ArgumentNullException(nameof(goals));
        _autoContinue = autoContinue;
        _inAutonomousRound = inAutonomousRound;
    }

    [Tool("get_goal")]
    [ToolContract("读取跨轮目标", "查看目标、阶段、轮次与阻塞原因；开始/结束自主续行前先读一次。",
        Quiet = true, Parallel = true)]
    [Description("读取当前跨轮目标（objective / phase / roundsStarted / maxGoalRounds / blockedReason）。"
        + "没有目标时返回 goal:null。目标内容系统提示已经在每轮注入；更新目标时 goalId / revision 也可省略，"
        + "所以一般不必为了更新而先读一次。")]
    public string GetGoal()
    {
        var goal = _goals.Current;
        return Render(goal);
    }

    [Tool("create_goal")]
    [ToolContract("创建跨轮目标", "每会话至多一个；objective 要完整可验收。自主续行轮次中禁止创建。")]
    [Description("创建跨轮目标（每会话至多一个）。objective 写清完整、可验收的目标；"
        + "maxGoalRounds 省略（0）用配置默认。创建后是否自动续行取决于配置；未启用时由用户 /goal resume 开启。"
        + "已存在目标时先 get_goal 查看，完成或清除后才能新建。")]
    public string CreateGoal(
        [Description("完整、可验收的目标描述")] string objective,
        [Description("自动续行最大轮数（1~256）；0 表示用配置默认")] int maxGoalRounds = 0)
    {
        try
        {
            if (_inAutonomousRound())
                return "目标创建失败: 自主续行轮次中不能创建目标；请先完成或阻塞当前目标，由用户发起新目标。";
            var goal = _goals.Create(objective, maxGoalRounds, autoArm: _autoContinue);
            return Render(goal, "目标已创建。");
        }
        catch (GoalException ex)
        {
            return $"目标创建失败: {ex.Message}";
        }
    }

    [Tool("update_goal")]
    [ToolContract("更新跨轮目标",
        "goalId / revision 省略即按当前目标与当前版本执行，**不必先 get_goal**；只有持有旧快照、要确认没被别人改过时才显式传，"
        + "过期会拒绝并返回当前值。action=edit/pause/resume/complete/block/clear。"
        + "自主续行轮次中只允许 complete/block；resume 只能由用户 /goal resume 执行。")]
    [Description("更新跨轮目标。goalId / revision 可省略——省略时按当前目标与当前版本执行（系统已经知道，不必为了抄版本号先调 get_goal）；"
        + "显式传入时按 CAS 校验，revision 过期会拒绝并返回当前值。"
        + "action 取值：edit（改 objective/maxGoalRounds）、pause、resume、complete、block（需 blockedReason）、clear。"
        + "自主续行轮次中只允许 complete/block，其余操作会失败——这是防止模型自行改目标/重启已暂停目标。")]
    public string UpdateGoal(
        [Description("操作：edit / pause / resume / complete / block / clear")] string action,
        [Description("目标 ID；省略则用当前目标")] string goalId = "",
        [Description("版本号；省略或 0 则用当前版本（显式传入时按 CAS 校验）")] int revision = 0,
        [Description("edit 时的新目标描述（其它操作忽略）")] string objective = "",
        [Description("edit 时的新最大轮数（1~256；0 表示保持不变）")] int maxGoalRounds = 0,
        [Description("block 时的阻塞原因，JSON {\"code\":\"...\",\"message\":\"...\"} 或纯文本")] string blockedReason = "")
    {
        try
        {
            var act = (action ?? "").Trim().ToLowerInvariant();
            var autonomous = _inAutonomousRound();
            if (autonomous && act is not ("complete" or "block"))
                return $"目标更新失败: 自主续行轮次中只允许 complete/block，不能执行 {act}。";

            // 系统已经掌握当前目标与版本：省略即按当前值执行，避免为了抄两个不透明字段多跑一次 get_goal。
            var current = _goals.Current;
            if (current is null) return "目标更新失败: 当前没有目标。";
            var id = string.IsNullOrWhiteSpace(goalId) ? current.Id : goalId.Trim();
            var rev = revision > 0 ? revision : current.Revision;

            switch (act)
            {
                case "edit":
                    return Render(_goals.Edit(id, rev, objective, maxGoalRounds), "目标已更新。");
                case "pause":
                    return Render(_goals.Pause(id, rev), "目标已暂停，自动续行已停止。");
                case "resume":
                    return "目标更新失败: 恢复自动续行只能由用户在终端执行 /goal resume（模型不得自行恢复已暂停的目标）。";
                case "complete":
                    return Render(_goals.Complete(id, rev), "目标已标记完成。");
                case "block":
                {
                    var (code, message) = ParseBlockedReason(blockedReason);
                    return Render(_goals.Block(id, rev, code, message), "目标已标记阻塞。");
                }
                case "clear":
                    _goals.Clear();
                    return Render(null, "目标已清除。");
                default:
                    return $"目标更新失败: 未知 action \"{action}\"（可选 edit/pause/resume/complete/block/clear）。";
            }
        }
        catch (GoalException ex)
        {
            return $"目标更新失败: {ex.Message}";
        }
    }

    /// <summary>block 原因：优先按 JSON 对象 {code,message}，否则整段当 message、code=blocked。</summary>
    internal static (string Code, string Message) ParseBlockedReason(string raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return ("blocked", "模型声明目标受阻，未给出原因。");
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var code = doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String
                    ? c.GetString() ?? "" : "";
                var message = doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString() ?? "" : "";
                if (!string.IsNullOrWhiteSpace(code) && !string.IsNullOrWhiteSpace(message))
                    return (code, message);
            }
        }
        catch
        {
            // 不是 JSON：按纯文本处理
        }
        return ("blocked", text);
    }

    /// <summary>渲染统一 JSON（供工具返回与 E2E 断言）。</summary>
    internal static string RenderGoalJson(GoalSnapshot? goal, bool armed, string? message = null)
    {
        var payload = new JsonObject
        {
            ["goal"] = goal is null ? null : new JsonObject
            {
                ["id"] = goal.Id,
                ["revision"] = goal.Revision,
                ["objective"] = goal.Objective,
                ["phase"] = GoalStore.PhaseName(goal.Phase),
                ["roundsStarted"] = goal.RoundsStarted,
                ["maxGoalRounds"] = goal.MaxGoalRounds,
                ["blockedReason"] = goal.BlockedReason is null
                    ? null
                    : new JsonObject { ["code"] = goal.BlockedReason.Code, ["message"] = goal.BlockedReason.Message },
            },
            ["activation"] = armed ? "armed" : "disarmed",
            ["message"] = message,
        };
        return payload.ToJsonString(JsonOpts);
    }

    private string Render(GoalSnapshot? goal, string? message = null)
        => RenderGoalJson(goal, _goals.Armed, message);
}
