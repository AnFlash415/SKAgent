using System.Text.Json;

namespace SKAgent.Core;

/// <summary>跨轮目标的阶段（对标 dsh 的 goal phase）。</summary>
public enum GoalPhase
{
    Active,
    Paused,
    Blocked,
    Complete,
}

/// <summary>目标阻塞原因：code 是稳定的机器标识（lower-kebab），message 给人看。</summary>
public sealed record GoalBlockReason(string Code, string Message);

/// <summary>
/// 目标的完整快照（可序列化、可回放）。<see cref="Revision"/> 是 CAS 版本号：
/// 每次持久变更 +1，工具调用必须带对版本才能改，避免模型按过期状态操作。
/// </summary>
public sealed record GoalSnapshot(
    string Id,
    int Revision,
    string Objective,
    GoalPhase Phase,
    GoalBlockReason? BlockedReason,
    int RoundsStarted,
    int MaxGoalRounds,
    DateTime CreatedAt,
    DateTime UpdatedAt);

/// <summary>
/// 一次目标变更事件（落盘为 <c>role:"goal/change"</c>）。
/// <see cref="Operation"/>：create / edit / pause / resume / complete / block / clear / round。
/// clear 是墓碑事件（<see cref="Goal"/> 为空，<see cref="ClearedId"/>/<see cref="ClearedRevision"/> 记录被清除的目标）。
/// </summary>
public sealed record GoalChangeEvent(
    string Operation,
    GoalSnapshot? Goal,
    string? ClearedId = null,
    int ClearedRevision = 0,
    string? Reason = null);

/// <summary>目标操作失败（CAS 冲突、阶段不允许、参数非法等），消息可直接展示给模型/用户。</summary>
public sealed class GoalException : Exception
{
    public GoalException(string message) : base(message) { }
}

/// <summary>
/// 跨轮目标存储（每会话至多一个目标）。
///
/// 设计要点（对标 dsh 的事件溯源 + CAS）：
///  - 内存状态只由 <see cref="GoalChangeEvent"/> 驱动，变更通过 <see cref="OnChanged"/> 交给宿主落盘；
///  - 每次持久变更 revision +1，所有修改操作都要求 (id, revision) 与当前一致；
///  - 严格回放：revision 必须连续、id 不能变、round 编号不能缺口、已完成/已清除后不能继续改，
///    第一处不一致即停止回放并记录 <see cref="ReplayError"/>（不崩溃、不静默跳过）；
///  - <see cref="Armed"/> 是**进程本地**状态（绝不持久化）：续聊/派生后一律 disarmed，
///    必须由用户显式 <c>/goal resume</c> 才重新自动续行——避免重启后自作主张继续跑。
/// </summary>
public sealed class GoalStore
{
    public const int DefaultMaxRounds = 32;
    public const int MinMaxRounds = 1;
    public const int MaxMaxRounds = 256;
    public const int MaxObjectiveChars = 4000;

    private readonly object _lock = new();
    private readonly int _defaultMaxRounds;
    private GoalSnapshot? _goal;
    private bool _armed;
    private string? _replayError;

    public GoalStore(int defaultMaxRounds = DefaultMaxRounds)
    {
        // 不能调 ClampRounds：它内部读 _defaultMaxRounds，构造期还没赋值（0/负数会夹成 0）。
        _defaultMaxRounds = Math.Clamp(
            defaultMaxRounds <= 0 ? DefaultMaxRounds : defaultMaxRounds,
            MinMaxRounds, MaxMaxRounds);
    }

    /// <summary>目标变更事件（宿主订阅后写 <c>goal/change</c> 落盘）。</summary>
    public event Action<GoalChangeEvent>? OnChanged;

    /// <summary>当前目标（没有则为 null）。</summary>
    public GoalSnapshot? Current
    {
        get { lock (_lock) return _goal; }
    }

    /// <summary>自动续行是否已启用（进程本地，不持久化）。</summary>
    public bool Armed
    {
        get { lock (_lock) return _armed; }
    }

    /// <summary>回放失败原因（null 表示回放正常或无事件）。</summary>
    public string? ReplayError
    {
        get { lock (_lock) return _replayError; }
    }

    /// <summary>把请求的轮数夹取到 [1,256]；0/负数走默认值。</summary>
    public int ClampRounds(int requested)
        => requested <= 0 ? _defaultMaxRounds : Math.Clamp(requested, MinMaxRounds, MaxMaxRounds);

    // ------------------------------------------------------------------
    // 变更操作（运行时路径，全部走 CAS + 事件）
    // ------------------------------------------------------------------

    public GoalSnapshot Create(string objective, int maxGoalRounds = 0, bool autoArm = false,
        DateTime? now = null, string? id = null)
    {
        var text = NormalizeObjective(objective);
        var max = ClampRounds(maxGoalRounds);
        var ts = now ?? DateTime.Now;
        GoalSnapshot snapshot;
        lock (_lock)
        {
            if (_goal is not null)
                throw new GoalException(
                    $"已存在目标（{PhaseLabel(_goal.Phase)}，revision {_goal.Revision}）；先用 /goal clear 清除后再创建。");
            snapshot = new GoalSnapshot(
                string.IsNullOrWhiteSpace(id) ? NewGoalId(ts) : id.Trim(),
                Revision: 1,
                Objective: text,
                Phase: GoalPhase.Active,
                BlockedReason: null,
                RoundsStarted: 0,
                MaxGoalRounds: max,
                CreatedAt: ts,
                UpdatedAt: ts);
            _goal = snapshot;
            _armed = autoArm;
        }
        Raise(new GoalChangeEvent("create", snapshot));
        return snapshot;
    }

    public GoalSnapshot Edit(string goalId, int revision, string objective, int maxGoalRounds = 0, DateTime? now = null)
    {
        var text = NormalizeObjective(objective);
        var ts = now ?? DateTime.Now;
        GoalSnapshot snapshot;
        lock (_lock)
        {
            var current = RequireCurrent(goalId, revision);
            if (current.Phase == GoalPhase.Complete)
                throw new GoalException("目标已完成，不能再编辑；如需继续请先 /goal clear 后新建。");
            var max = maxGoalRounds <= 0 ? current.MaxGoalRounds : ClampRounds(maxGoalRounds);
            snapshot = current with
            {
                Revision = current.Revision + 1,
                Objective = text,
                MaxGoalRounds = max,
                UpdatedAt = ts,
            };
            _goal = snapshot;
        }
        Raise(new GoalChangeEvent("edit", snapshot));
        return snapshot;
    }

    public GoalSnapshot Pause(string goalId, int revision, DateTime? now = null)
    {
        var ts = now ?? DateTime.Now;
        GoalSnapshot snapshot;
        lock (_lock)
        {
            var current = RequireCurrent(goalId, revision);
            if (current.Phase != GoalPhase.Active)
                throw new GoalException($"只有进行中的目标才能暂停（当前：{PhaseLabel(current.Phase)}）。");
            snapshot = current with
            {
                Revision = current.Revision + 1,
                Phase = GoalPhase.Paused,
                BlockedReason = null,
                UpdatedAt = ts,
            };
            _goal = snapshot;
            _armed = false;
        }
        Raise(new GoalChangeEvent("pause", snapshot));
        return snapshot;
    }

    /// <summary>用户显式恢复（人类专用）：paused/blocked → active，并在本进程内 armed。</summary>
    public GoalSnapshot Resume(string goalId, int revision, DateTime? now = null)
    {
        var ts = now ?? DateTime.Now;
        GoalSnapshot snapshot;
        lock (_lock)
        {
            var current = RequireCurrent(goalId, revision);
            if (current.Phase == GoalPhase.Complete)
                throw new GoalException("目标已完成，不能用 resume；如需继续请 /goal clear 后新建。");
            if (current.Phase == GoalPhase.Active && _armed)
                throw new GoalException("目标已是进行中且自动续行已启用，无需恢复。");
            snapshot = current with
            {
                Revision = current.Revision + 1,
                Phase = GoalPhase.Active,
                BlockedReason = null,
                UpdatedAt = ts,
            };
            _goal = snapshot;
            _armed = true;
        }
        Raise(new GoalChangeEvent("resume", snapshot));
        return snapshot;
    }

    public GoalSnapshot Complete(string goalId, int revision, DateTime? now = null)
    {
        var ts = now ?? DateTime.Now;
        GoalSnapshot snapshot;
        lock (_lock)
        {
            var current = RequireCurrent(goalId, revision);
            if (current.Phase == GoalPhase.Complete)
                throw new GoalException("目标已经完成，无需重复标记。");
            snapshot = current with
            {
                Revision = current.Revision + 1,
                Phase = GoalPhase.Complete,
                BlockedReason = null,
                UpdatedAt = ts,
            };
            _goal = snapshot;
            _armed = false;
        }
        Raise(new GoalChangeEvent("complete", snapshot));
        return snapshot;
    }

    public GoalSnapshot Block(string goalId, int revision, string code, string message, DateTime? now = null)
    {
        if (string.IsNullOrWhiteSpace(code)) throw new GoalException("阻塞原因 code 不能为空。");
        if (string.IsNullOrWhiteSpace(message)) throw new GoalException("阻塞原因 message 不能为空。");
        var ts = now ?? DateTime.Now;
        GoalSnapshot snapshot;
        lock (_lock)
        {
            var current = RequireCurrent(goalId, revision);
            if (current.Phase == GoalPhase.Complete)
                throw new GoalException("目标已完成，不能再标记为阻塞。");
            snapshot = current with
            {
                Revision = current.Revision + 1,
                Phase = GoalPhase.Blocked,
                BlockedReason = new GoalBlockReason(code.Trim(), message.Trim()),
                UpdatedAt = ts,
            };
            _goal = snapshot;
            _armed = false;
        }
        Raise(new GoalChangeEvent("block", snapshot));
        return snapshot;
    }

    /// <summary>清除目标（写墓碑事件）。</summary>
    public void Clear(DateTime? now = null)
    {
        GoalChangeEvent evt;
        lock (_lock)
        {
            if (_goal is null) throw new GoalException("当前没有目标可清除。");
            var clearedId = _goal.Id;
            var clearedRevision = _goal.Revision;
            _goal = null;
            _armed = false;
            evt = new GoalChangeEvent("clear", null, clearedId, clearedRevision);
        }
        OnChanged?.Invoke(evt);
    }

    /// <summary>
    /// 预占下一轮（goal driver 专用）：CAS 校验通过才把 roundsStarted+1 落成事件。
    /// 只有获准的 goal 轮次才消耗额度。
    /// </summary>
    public GoalSnapshot StartRound(string goalId, int revision, DateTime? now = null)
    {
        var ts = now ?? DateTime.Now;
        GoalSnapshot snapshot;
        lock (_lock)
        {
            var current = RequireCurrent(goalId, revision);
            if (current.Phase != GoalPhase.Active)
                throw new GoalException($"只有进行中的目标才能开始新一轮（当前：{PhaseLabel(current.Phase)}）。");
            if (current.RoundsStarted >= current.MaxGoalRounds)
                throw new GoalException($"已达到自动续行上限 {current.MaxGoalRounds} 轮。");
            snapshot = current with
            {
                Revision = current.Revision + 1,
                RoundsStarted = current.RoundsStarted + 1,
                UpdatedAt = ts,
            };
            _goal = snapshot;
        }
        Raise(new GoalChangeEvent("round", snapshot, Reason: $"{snapshot.RoundsStarted}/{snapshot.MaxGoalRounds}"));
        return snapshot;
    }

    /// <summary>进程内解除自动续行（用户取消/出错时调用；目标本身保持 active，等待用户 /goal resume）。</summary>
    public bool Disarm()
    {
        lock (_lock)
        {
            if (!_armed) return false;
            _armed = false;
            return true;
        }
    }

    // ------------------------------------------------------------------
    // 严格回放
    // ------------------------------------------------------------------

    /// <summary>
    /// 从会话原始行回放目标状态（只看 <c>role:"goal/change"</c> 行）。
    /// 首次不一致即停止并记录 <see cref="ReplayError"/>，保留出错前的一致状态。
    /// 回放后一律 disarmed（进程本地状态不持久化）。
    /// </summary>
    public void LoadFromLines(IEnumerable<string>? lines)
    {
        lock (_lock)
        {
            _goal = null;
            _armed = false;
            _replayError = null;
        }
        if (lines is null) return;

        var lineNo = 0;
        var goalEventNo = 0;
        foreach (var line in lines)
        {
            lineNo++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                if (!root.TryGetProperty("role", out var roleEl) || roleEl.ValueKind != JsonValueKind.String
                    || !string.Equals(roleEl.GetString(), "goal/change", StringComparison.OrdinalIgnoreCase))
                    continue;

                goalEventNo++;
                var operation = ReadString(root, "operation");
                GoalSnapshot? incoming = root.TryGetProperty("goal", out var goalEl)
                                         && goalEl.ValueKind == JsonValueKind.Object
                    ? ReadSnapshot(goalEl)
                    : null;
                var clearedId = ReadString(root, "clearedId");
                var clearedRevision = ReadInt(root, "clearedRevision");

                lock (_lock)
                {
                    var error = ApplyReplay(operation, incoming, clearedId, clearedRevision);
                    if (error is not null)
                    {
                        _replayError = $"第 {lineNo} 行（第 {goalEventNo} 条目标事件）无法回放：{error}";
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                lock (_lock)
                {
                    _replayError = $"第 {lineNo} 行（第 {goalEventNo} 条目标事件）无法回放：{ex.Message}";
                }
                break;
            }
        }
    }

    /// <summary>回放单个事件。返回 null 表示成功，否则返回可读错误（调用方已持锁）。</summary>
    private string? ApplyReplay(string operation, GoalSnapshot? incoming, string clearedId, int clearedRevision)
    {
        switch (operation)
        {
            case "create":
                if (_goal is not null) return "重复创建（当前已有目标）";
                if (incoming is null) return "create 事件缺少 goal";
                if (incoming.Revision != 1) return $"create 的 revision 必须是 1（实际 {incoming.Revision}）";
                if (string.IsNullOrWhiteSpace(incoming.Objective)) return "create 的目标内容为空";
                if (incoming.Phase != GoalPhase.Active) return $"create 的 phase 必须是 active（实际 {PhaseName(incoming.Phase)}）";
                if (incoming.RoundsStarted != 0) return $"create 的 roundsStarted 必须是 0（实际 {incoming.RoundsStarted}）";
                if (incoming.MaxGoalRounds is < MinMaxRounds or > MaxMaxRounds) return $"maxGoalRounds 超出范围: {incoming.MaxGoalRounds}";
                _goal = incoming;
                return null;

            case "edit":
                if (_goal is null) return "edit 之前没有目标";
                if (incoming is null) return "edit 事件缺少 goal";
                if (!SameId(incoming.Id, _goal.Id)) return $"edit 的 id 不匹配（{incoming.Id} != {_goal.Id}）";
                if (incoming.Revision != _goal.Revision + 1) return $"edit 的 revision 不连续（期望 {_goal.Revision + 1}，实际 {incoming.Revision}）";
                if (_goal.Phase == GoalPhase.Complete) return "已完成的目标不能 edit";
                if (string.IsNullOrWhiteSpace(incoming.Objective)) return "edit 的目标内容为空";
                if (incoming.MaxGoalRounds is < MinMaxRounds or > MaxMaxRounds) return $"maxGoalRounds 超出范围: {incoming.MaxGoalRounds}";
                if (incoming.RoundsStarted != _goal.RoundsStarted) return "edit 不能改变 roundsStarted";
                _goal = incoming;
                return null;

            case "pause":
                if (Transition(incoming, GoalPhase.Paused, out var pauseError) is { } paused) { _goal = paused; return null; }
                return pauseError;

            case "resume":
                if (_goal is null) return "resume 之前没有目标";
                if (incoming is null) return "resume 事件缺少 goal";
                if (!SameId(incoming.Id, _goal.Id)) return $"resume 的 id 不匹配（{incoming.Id} != {_goal.Id}）";
                if (incoming.Revision != _goal.Revision + 1) return $"resume 的 revision 不连续（期望 {_goal.Revision + 1}，实际 {incoming.Revision}）";
                if (_goal.Phase is not (GoalPhase.Paused or GoalPhase.Blocked)) return $"只有 paused/blocked 能 resume（当前 {PhaseName(_goal.Phase)}）";
                if (incoming.Phase != GoalPhase.Active) return $"resume 的 phase 必须是 active（实际 {PhaseName(incoming.Phase)}）";
                _goal = incoming with { BlockedReason = null };
                return null;

            case "complete":
                if (_goal is null) return "complete 之前没有目标";
                if (incoming is null) return "complete 事件缺少 goal";
                if (!SameId(incoming.Id, _goal.Id)) return $"complete 的 id 不匹配（{incoming.Id} != {_goal.Id}）";
                if (incoming.Revision != _goal.Revision + 1) return $"complete 的 revision 不连续（期望 {_goal.Revision + 1}，实际 {incoming.Revision}）";
                if (_goal.Phase == GoalPhase.Complete) return "已完成的目标不能再次 complete";
                if (incoming.Phase != GoalPhase.Complete) return $"complete 的 phase 必须是 complete（实际 {PhaseName(incoming.Phase)}）";
                _goal = incoming with { BlockedReason = null };
                return null;

            case "block":
                if (_goal is null) return "block 之前没有目标";
                if (incoming is null) return "block 事件缺少 goal";
                if (!SameId(incoming.Id, _goal.Id)) return $"block 的 id 不匹配（{incoming.Id} != {_goal.Id}）";
                if (incoming.Revision != _goal.Revision + 1) return $"block 的 revision 不连续（期望 {_goal.Revision + 1}，实际 {incoming.Revision}）";
                if (_goal.Phase == GoalPhase.Complete) return "已完成的目标不能 block";
                if (incoming.Phase != GoalPhase.Blocked) return $"block 的 phase 必须是 blocked（实际 {PhaseName(incoming.Phase)}）";
                if (incoming.BlockedReason is null) return "block 事件缺少 blockedReason";
                _goal = incoming;
                return null;

            case "clear":
                if (_goal is null) return "clear 之前没有目标";
                if (!SameId(clearedId, _goal.Id)) return $"clear 的 id 不匹配（{clearedId} != {_goal.Id}）";
                if (clearedRevision != _goal.Revision) return $"clear 的 revision 不匹配（期望 {_goal.Revision}，实际 {clearedRevision}）";
                _goal = null;
                return null;

            case "round":
                if (_goal is null) return "round 之前没有目标";
                if (incoming is null) return "round 事件缺少 goal";
                if (!SameId(incoming.Id, _goal.Id)) return $"round 的 id 不匹配（{incoming.Id} != {_goal.Id}）";
                if (incoming.Revision != _goal.Revision + 1) return $"round 的 revision 不连续（期望 {_goal.Revision + 1}，实际 {incoming.Revision}）";
                if (_goal.Phase != GoalPhase.Active) return $"只有 active 目标能开始新一轮（当前 {PhaseName(_goal.Phase)}）";
                if (incoming.RoundsStarted != _goal.RoundsStarted + 1) return $"round 编号缺口（期望 {_goal.RoundsStarted + 1}，实际 {incoming.RoundsStarted}）";
                if (incoming.RoundsStarted > incoming.MaxGoalRounds) return $"round 超出上限（{incoming.RoundsStarted}/{incoming.MaxGoalRounds}）";
                _goal = incoming;
                return null;

            default:
                return $"未知操作: {operation}";
        }
    }

    private GoalSnapshot? Transition(GoalSnapshot? incoming, GoalPhase expected, out string? error)
    {
        error = null;
        if (_goal is null) { error = $"{PhaseName(expected)} 之前没有目标"; return null; }
        if (incoming is null) { error = "事件缺少 goal"; return null; }
        if (!SameId(incoming.Id, _goal.Id)) { error = $"id 不匹配（{incoming.Id} != {_goal.Id}）"; return null; }
        if (incoming.Revision != _goal.Revision + 1)
        {
            error = $"revision 不连续（期望 {_goal.Revision + 1}，实际 {incoming.Revision}）";
            return null;
        }
        if (_goal.Phase != GoalPhase.Active) { error = $"只有 active 目标能切换（当前 {PhaseName(_goal.Phase)}）"; return null; }
        if (incoming.Phase != expected) { error = $"phase 必须是 {PhaseName(expected)}（实际 {PhaseName(incoming.Phase)}）"; return null; }
        return incoming;
    }

    private GoalSnapshot RequireCurrent(string goalId, int revision)
    {
        if (_goal is null) throw new GoalException("当前没有目标。");
        if (!SameId(goalId, _goal.Id))
            throw new GoalException($"目标 ID 不匹配（当前 {_goal.Id}，你传的是 {goalId}）；省略 goalId 即按当前目标执行。");
        if (revision != _goal.Revision)
            throw new GoalException(
                $"目标版本已变化（当前 revision {_goal.Revision}，你传的是 {revision}）；省略 revision 即按当前版本执行，不必先 get_goal。");
        return _goal;
    }

    private static GoalSnapshot ReadSnapshot(JsonElement el) => new(
        Id: ReadString(el, "id"),
        Revision: ReadInt(el, "revision"),
        Objective: ReadString(el, "objective"),
        Phase: ParsePhase(ReadString(el, "phase")),
        BlockedReason: el.TryGetProperty("blockedReason", out var br) && br.ValueKind == JsonValueKind.Object
            ? new GoalBlockReason(ReadString(br, "code"), ReadString(br, "message"))
            : null,
        RoundsStarted: ReadInt(el, "roundsStarted"),
        MaxGoalRounds: ReadInt(el, "maxGoalRounds"),
        CreatedAt: ReadTime(el, "createdAt"),
        UpdatedAt: ReadTime(el, "updatedAt"));

    private static bool SameId(string? a, string b) => string.Equals(a, b, StringComparison.Ordinal);

    private static GoalPhase ParsePhase(string name) => name switch
    {
        "active" => GoalPhase.Active,
        "paused" => GoalPhase.Paused,
        "blocked" => GoalPhase.Blocked,
        "complete" => GoalPhase.Complete,
        _ => throw new GoalException($"未知目标状态: {name}"),
    };

    private static string ReadString(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static int ReadInt(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : 0;

    private static DateTime ReadTime(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.TryGetDateTime(out var dt) ? dt : default;

    private void Raise(GoalChangeEvent evt) => OnChanged?.Invoke(evt);

    private static string NormalizeObjective(string objective)
    {
        var text = (objective ?? "").Trim();
        if (text.Length == 0) throw new GoalException("目标内容不能为空。");
        if (text.Length > MaxObjectiveChars)
            throw new GoalException($"目标内容过长（{text.Length} 字符，上限 {MaxObjectiveChars}）；请精简后再创建。");
        return text;
    }

    private static string NewGoalId(DateTime now)
        => $"goal-{now:yyyyMMdd-HHmmss}-{Random.Shared.Next(0x1000, 0x10_000):x4}";

    // ------------------------------------------------------------------
    // 展示
    // ------------------------------------------------------------------

    public static string PhaseName(GoalPhase phase) => phase switch
    {
        GoalPhase.Active => "active",
        GoalPhase.Paused => "paused",
        GoalPhase.Blocked => "blocked",
        GoalPhase.Complete => "complete",
        _ => "unknown",
    };

    public static string PhaseLabel(GoalPhase phase) => phase switch
    {
        GoalPhase.Active => "进行中",
        GoalPhase.Paused => "已暂停",
        GoalPhase.Blocked => "已阻塞",
        GoalPhase.Complete => "已完成",
        _ => "未知",
    };

    /// <summary>纯文本状态（/goal status 与系统提示共用口径）。</summary>
    public static string FormatStatus(GoalSnapshot? goal, bool armed)
    {
        if (goal is null)
            return "当前没有跨轮目标。用 /goal create <目标> 创建；创建后用 /goal resume 启用自动续行。";

        // 键值行统一 `- 标签：值`（全角冒号）：调用方按行套状态槽，中文标签宽度变化时不会整列错开。
        var body = new System.Text.StringBuilder();
        body.AppendLine($"- 目标：{goal.Objective}");
        body.AppendLine($"- 状态：{PhaseLabel(goal.Phase)}（{PhaseName(goal.Phase)}）");
        body.AppendLine($"- 轮次：{goal.RoundsStarted}/{goal.MaxGoalRounds}");
        body.AppendLine(armed ? "- 自动续行：已启用" : "- 自动续行：未启用（/goal resume 启用）");
        if (goal.BlockedReason is { } reason)
            body.Append($"- 阻塞原因：{reason.Code} — {reason.Message}");
        else
            body.Append($"- ID：{goal.Id}（revision {goal.Revision}）");
        return body.ToString();
    }
}
