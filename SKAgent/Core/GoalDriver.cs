using System.Text.Encodings.Web;
using System.Text.Json;

namespace SKAgent.Core;

/// <summary>
/// 跨轮目标驱动器（对标 dsh 的 goal-round-driver）：
/// 在 Agent 空闲且目标处于 active + armed 时申请下一轮，先预占 <c>roundsStarted+1</c> 再准入；
/// 达到上限以 <c>round-limit</c> 阻塞，连续两轮没有任何工具调用（无实际进展）以 <c>no-progress</c> 阻塞。
///
/// 取消/出错**绝不自动重启**：<see cref="Abort"/> 只解除本进程的 armed，目标保持 active，
/// 等待用户显式 <c>/goal resume</c>。
/// </summary>
public sealed class GoalDriver
{
    /// <summary>连续多少轮没有工具调用视为无进展（dsh 建议值）。</summary>
    public const int NoProgressLimit = 2;

    private readonly GoalStore _goals;
    private readonly object _lock = new();
    private int _consecutiveNoProgress;
    private volatile bool _inRound;

    /// <summary>当前是否正在执行自动续行轮（GoalPlugin 据此限制可执行的操作）。</summary>
    public bool InRound => _inRound;

    /// <summary>标记进入/退出自动续行轮（由 AgentService 在 SendAsync 前后调用）。</summary>
    public void EnterRound() => _inRound = true;
    public void ExitRound() => _inRound = false;

    public GoalDriver(GoalStore goals)
    {
        _goals = goals ?? throw new ArgumentNullException(nameof(goals));
    }

    /// <summary>当前是否具备自动续行条件（只读判断，不消耗轮次）。</summary>
    public bool CanStart
    {
        get
        {
            var goal = _goals.Current;
            return goal is { Phase: GoalPhase.Active }
                   && _goals.Armed
                   && goal.RoundsStarted < goal.MaxGoalRounds;
        }
    }

    /// <summary>连续无进展计数（测试/状态展示用）。</summary>
    public int ConsecutiveNoProgress
    {
        get { lock (_lock) return _consecutiveNoProgress; }
    }

    /// <summary>
    /// 申请开始下一轮：成功返回 true 并给出注入提示词（已预占 roundsStarted+1）；
    /// 失败返回 false 并给出 stopReason（不消耗轮次）。
    /// </summary>
    public bool TryNextRound(out string prompt, out string? stopReason)
    {
        prompt = "";
        stopReason = null;

        var goal = _goals.Current;
        if (goal is null) { stopReason = "当前没有目标。"; return false; }
        if (goal.Phase != GoalPhase.Active) { stopReason = $"目标状态为 {GoalStore.PhaseLabel(goal.Phase)}，不自动续行。"; return false; }
        if (!_goals.Armed) { stopReason = "自动续行未启用（需要用户 /goal resume）。"; return false; }

        if (goal.RoundsStarted >= goal.MaxGoalRounds)
        {
            BlockQuietly(goal, "round-limit",
                $"已达到自动续行上限 {goal.MaxGoalRounds} 轮；请检查目标是否仍可完成，调整后由用户 /goal resume 继续。");
            stopReason = $"已达到自动续行上限 {goal.MaxGoalRounds} 轮。";
            return false;
        }

        GoalSnapshot reserved;
        try
        {
            reserved = _goals.StartRound(goal.Id, goal.Revision);
        }
        catch (GoalException ex)
        {
            stopReason = ex.Message;
            return false;
        }

        prompt = GoalPrompt.Format(reserved);
        return true;
    }

    /// <summary>
    /// 记录一轮 goal 的结果。<paramref name="progressed"/> 表示这一轮是否有实际动作（至少一次工具调用）。
    /// 连续 <see cref="NoProgressLimit"/> 轮无进展时自动 block 并解除 armed，返回阻塞原因；否则返回 null。
    /// </summary>
    public GoalBlockReason? RecordRoundResult(bool progressed)
    {
        int count;
        lock (_lock)
        {
            if (progressed)
            {
                _consecutiveNoProgress = 0;
                return null;
            }
            _consecutiveNoProgress++;
            count = _consecutiveNoProgress;
        }

        if (count < NoProgressLimit) return null;

        var goal = _goals.Current;
        if (goal is not { Phase: GoalPhase.Active }) return null;

        var reason = new GoalBlockReason(
            "no-progress",
            $"连续 {count} 轮没有产生任何工具调用/实际进展，已自动阻塞自动续行；请检查目标是否仍然可行，修好后由用户 /goal resume 继续。");
        try
        {
            _goals.Block(goal.Id, goal.Revision, reason.Code, reason.Message);
        }
        catch (GoalException)
        {
            return null;
        }
        return reason;
    }

    /// <summary>取消/异常收尾：解除 armed（不改变目标阶段），并清零无进展计数。</summary>
    public void Abort()
    {
        _inRound = false;
        _goals.Disarm();
        ResetNoProgress();
    }

    public void ResetNoProgress()
    {
        lock (_lock) _consecutiveNoProgress = 0;
    }

    private void BlockQuietly(GoalSnapshot goal, string code, string message)
    {
        try
        {
            _goals.Block(goal.Id, goal.Revision, code, message);
        }
        catch (GoalException)
        {
            // 状态已被并发修改：下一轮再判定
        }
    }
}

/// <summary>goal 轮注入提示词（忠实于 dsh 的 prompt.ts 形状，objective 用 JSON 字符串转义）。</summary>
public static class GoalPrompt
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Format(GoalSnapshot goal)
    {
        var objective = JsonSerializer.Serialize(goal.Objective, JsonOpts);
        return $"""
            <goal_round>
            Objective: {objective}
            Round: {goal.RoundsStarted}/{goal.MaxGoalRounds}

            Continue working toward the objective in this same session. Treat the current workspace, tool results, and durable session state as authoritative; inspect them instead of assuming earlier narration is still current. Make concrete progress and verify the result. Before claiming completion, gather evidence that the whole objective is achieved, read the current goal, and mark it complete. If work remains, leave the goal active for the next round. Follow the configured goal-tool policy before reporting a blocker.
            </goal_round>
            """;
    }
}
