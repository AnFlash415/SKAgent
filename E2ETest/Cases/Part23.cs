using System.Text.Json;
using SKAgent.Core;

// -----------------------------------------------------------------
// 离线用例：测试 3.411 – 3.414（会话 20261224-114818 turn 6 复盘后的改进）：
//   3.411 ContextCalibration.RestoreFromLines：续聊/重启后用会话文件最后一条带 calibratedTokens 的
//         request/header 播种校准比值（无合格行不改状态、取最后一条、夹取、坏行/小样本/无 calibratedTokens 跳过）；
//   3.412 轮首压缩归属即将开始的新轮（recordTurn / recordStep：SessionStore.AppendCompaction 记新轮 turn+1、
//         step 0；轮内/步内压缩仍记当前轮/步）；
//   3.413 todo_stale 按步数计（每批 +1，不再按本批 calls.Count 累加：并行批次 3–4 个调用两步就响的问题）；
//   3.414 已有程序记录的计划时的意图提醒（IntentNudge.ExistingPlanFormat：不再催「补一次 show_intent」，
//         改为按既有计划继续；marker 入 InjectedPromptMarkers、不与其他首句撞车、可单独关闭；
//         DecisionNudge 与既有计划提醒叠加时不会把「逐条对上结论」吞掉）。
// -----------------------------------------------------------------
partial class Program
{
    static void Part23(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        _ = cmdArgs; _ = onlyChat; _ = skillsDir;
        if (!onlyPlugin && onlyChat) return;   // 只有对话模式时不跑

        TestRestoreCalibration411();
        TestTurnStartCompactionStamp412();
        TestTodoStaleStepCount413();
        TestExistingPlanIntentNudge414();
    }

    // -----------------------------------------------------------------
    // 3.411 ContextCalibration.RestoreFromLines
    //       背景：校准只活在进程内存，重启/续聊后 RatioFor 恒为 null，轮首压缩拿未校准的字符估算
    //       去比 token 阈值——会话 20261224-114818 turn 6 step 1 的 request/header 丢了 calibratedTokens，
    //       229,929 单位 × 1.0 会误触发一次 14 秒的模型摘要（真实用量只有 88,265 tokens，比值 0.37）。
    // -----------------------------------------------------------------
    static void TestRestoreCalibration411()
    {
        Console.WriteLine("【测试 3.411】上下文校准续聊恢复（ContextCalibration.RestoreFromLines）");

        static string Header411(string model, long estimated, long? calibrated) => calibrated is { } cal
            ? JsonSerializer.Serialize(new
            {
                role = "request/header", ts = "2026-12-24T19:26:57+08:00", turn = 5, step = 74,
                model, messages = 60, estimatedTokens = estimated, maxTokens = 16384, streaming = true,
                calibratedTokens = cal,
            })
            : JsonSerializer.Serialize(new
            {
                role = "request/header", ts = "2026-12-24T19:27:10+08:00", turn = 6, step = 1,
                model, messages = 60, estimatedTokens = estimated, maxTokens = 16384, streaming = true,
            });

        // ① 有 header：按最后一条带 calibratedTokens 的比值播种（直接设定、不平滑）；别的模型不套用
        var lines411 = new List<string>
        {
            Header411("deepseek-v4-flash", 100_000, 80_000),   // 早先样本 0.8
            Header411("deepseek-v4-flash", 238_328, 88_265),   // 最后一条样本 ≈ 0.370
            Header411("deepseek-v4-flash", 82_330, null),      // turn 6 step 1：没有 calibratedTokens，跳过
            JsonSerializer.Serialize(new { role = "turn/end", ts = "2026-12-24T19:27:20+08:00", turn = 6, outcome = "ok" }),
        };
        var cal411 = new ContextCalibration();
        var restored411 = cal411.RestoreFromLines(lines411);
        var ratio411 = cal411.RatioFor("deepseek-v4-flash") ?? 0;
        var okRestore411 = restored411
            && Math.Abs(ratio411 - 88_265.0 / 238_328.0) < 1e-6
            && cal411.RatioFor(" DEEPSEEK-V4-FLASH ") is not null   // 模型名大小写/空白不敏感
            && cal411.ToTokens(100_000, "deepseek-v4-flash") == (long)Math.Round(100_000 * ratio411)
            && cal411.ToUnits(100_000, "deepseek-v4-flash") == (long)Math.Round(100_000 / ratio411)
            && cal411.ToTokens(150_000, "other-model") == 150_000
            && cal411.RatioFor("other-model") is null;
        Console.WriteLine($"  取最后一条带 calibratedTokens 的 request/header 播种（按模型隔离）: {(okRestore411 ? "OK" : "FAIL")}");
        if (!okRestore411) Console.WriteLine($"    restored={restored411} ratio={ratio411:F6}");

        // ② 无 header / 空列表 / null：返回 false 且不动已有状态
        var cal411b = new ContextCalibration();
        cal411b.Observe("m1", 100_000, 60_000);   // 已有 0.6
        var okNoHeader411 = !cal411b.RestoreFromLines([Header411("m1", 100_000, null)])
            && !cal411b.RestoreFromLines([JsonSerializer.Serialize(new { role = "user", content = "继续" })])
            && !cal411b.RestoreFromLines([])
            && !cal411b.RestoreFromLines(null)
            && !cal411b.RestoreFromLines(["not json", "[1,2,3]", "", "  "])
            && Math.Abs((cal411b.RatioFor("m1") ?? 0) - 0.6) < 1e-9;
        var fresh411 = new ContextCalibration();
        var okFresh411 = !fresh411.RestoreFromLines([Header411("m1", 100_000, null)])
            && fresh411.RatioFor("m1") is null && fresh411.ToTokens(50_000, "m1") == 50_000;
        Console.WriteLine($"  无合格 header：返回 false、不改状态、新实例保持未校准: {(okNoHeader411 && okFresh411 ? "OK" : "FAIL")}");
        if (!(okNoHeader411 && okFresh411)) Console.WriteLine($"    noHeader={okNoHeader411} fresh={okFresh411}");

        // ③ 夹取：比值夹在 [MinRatio, MaxRatio]；小样本（< MinSampleUnits）/ 非正值 / 空模型跳过
        var cal411c = new ContextCalibration();
        var okClamp411 = cal411c.RestoreFromLines([Header411("m", 100_000, 1_000)])
            && cal411c.RatioFor("m") == ContextCalibration.MinRatio;
        var cal411d = new ContextCalibration();
        okClamp411 = okClamp411 && cal411d.RestoreFromLines([Header411("m", 50_000, 1_000_000)])
            && cal411d.RatioFor("m") == ContextCalibration.MaxRatio;
        var cal411e = new ContextCalibration();
        var okSkip411 = !cal411e.RestoreFromLines([Header411("m", ContextCalibration.MinSampleUnits - 1, 1_000)])
            && !cal411e.RestoreFromLines([Header411("m", 100_000, 0)])
            && !cal411e.RestoreFromLines([Header411("m", 100_000, -5)])
            && !cal411e.RestoreFromLines([Header411("  ", 100_000, 50_000)])
            && cal411e.RatioFor("m") is null;
        Console.WriteLine($"  极端比值夹取 + 小样本/无模型跳过: {(okClamp411 && okSkip411 ? "OK" : "FAIL")}");

        // ④ 恢复之后又观测到新样本：与恢复的比值平滑（只播了一次种，不是每次读取都重播）
        var cal411f = new ContextCalibration();
        cal411f.RestoreFromLines([Header411("m1", 100_000, 60_000)]);   // 0.6
        cal411f.Observe("m1", 100_000, 80_000);                         // 0.6*0.5 + 0.8*0.5 = 0.7
        var okSmooth411 = Math.Abs((cal411f.RatioFor("m1") ?? 0) - 0.7) < 1e-9;
        Console.WriteLine($"  恢复后再观测按同模型平滑: {(okSmooth411 ? "OK" : "FAIL")}");

        var ok411 = okRestore411 && okNoHeader411 && okFresh411 && okClamp411 && okSkip411 && okSmooth411;
        Console.WriteLine($"  【测试 3.411】{(ok411 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.412 轮首压缩归属即将开始的新轮
    //       背景：轮首压缩在 ++_turnCounter 之前跑，AppendCompaction 用旧 _turnCounter 落盘——
    //       会话 20261224-114818 的轮首压缩记成 turn 5，实际发生在 turn 6 开始前。
    //       现在 CompactHistoryAsync 的 recordTurn/recordStep 由轮首调用传 _turnCounter+1 与 0；
    //       这里验证落盘行字段与 MaxTurnNumber 不受「压缩行先于 turn/start」影响。
    // -----------------------------------------------------------------
    static void TestTurnStartCompactionStamp412()
    {
        Console.WriteLine("【测试 3.412】轮首压缩归属新轮（recordTurn/recordStep）");

        var ok412 = false;
        var dir412 = Path.Combine(Path.GetTempPath(), "skagent-e2e-412-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir412);
        try
        {
            var store412 = new SessionStore(dir412);
            // 模拟：turn 5 已结束，轮首压缩在 turn 6 的 turn/start 之前落盘
            store412.AppendTurnStart(5, "m");
            store412.AppendTurnEnd(5, "ok", 100, 3);
            store412.AppendCompaction(6, 0, "auto", "summarized", 14_680, 238_328, 96_002, 266, 87,
                structural: false, modelRequested: true);
            store412.AppendTurnStart(6, "m");
            // 轮内压缩仍记当前轮/步（recordTurn/recordStep 为 null 时的默认口径）
            store412.AppendCompaction(6, 2, "mid-turn", "summarized", 500, 90_000, 40_000, 50, 20,
                structural: false, modelRequested: true);

            var compactions412 = new List<JsonElement>();
            var raw412 = store412.LoadRawLines();
            foreach (var l in raw412)
            {
                using var doc = JsonDocument.Parse(l);
                if (doc.RootElement.TryGetProperty("role", out var r) && r.GetString() == "compaction")
                    compactions412.Add(doc.RootElement.Clone());
            }

            var okFields412 = compactions412.Count == 2
                && compactions412[0].GetProperty("turn").GetInt32() == 6
                && compactions412[0].GetProperty("step").GetInt32() == 0
                && compactions412[0].GetProperty("reason").GetString() == "auto"
                && compactions412[1].GetProperty("turn").GetInt32() == 6
                && compactions412[1].GetProperty("step").GetInt32() == 2
                && compactions412[1].GetProperty("reason").GetString() == "mid-turn";
            Console.WriteLine($"  轮首压缩记 turn=6/step=0，轮内压缩记当前轮/步: {(okFields412 ? "OK" : "FAIL")}");
            if (!okFields412)
                Console.WriteLine($"    count={compactions412.Count} first={(compactions412.Count > 0 ? compactions412[0].ToString() : "-")}");

            // 压缩行在 turn/start 之前落盘时，MaxTurnNumber 仍由 turn/start 行决定（不会被压缩行抬高）
            var maxTurn412 = SessionStore.MaxTurnNumber(raw412);
            var lines412 = new List<string>
            {
                JsonSerializer.Serialize(new { role = "turn/start", ts = "2026-12-24T19:20:00+08:00", turn = 5, model = "m" }),
                JsonSerializer.Serialize(new
                {
                    role = "compaction", ts = "2026-12-24T19:26:40+08:00", turn = 6, step = 0, reason = "auto",
                    outcome = "summarized", durationMs = 14680, beforeUnits = 238328, afterUnits = 96002,
                    messagesBefore = 266, messagesAfter = 87, structural = false, modelRequested = true,
                }),
            };
            var okMax412 = maxTurn412 == 6 && SessionStore.MaxTurnNumber(lines412) == 5;
            Console.WriteLine($"  MaxTurnNumber 只认 turn/start（压缩行不抬高轮号）: {(okMax412 ? "OK" : "FAIL")}");
            if (!okMax412) Console.WriteLine($"    store={maxTurn412} lines={SessionStore.MaxTurnNumber(lines412)}");

            // 时间线 Analyze 仍按「当前打开的轮」归属压缩（不改 Analyze 口径；行内 turn 字段只作记录）
            var report412 = SessionTimeline.Analyze(lines412);
            var okTimeline412 = report412.Turns.Count == 1 && report412.Turns[0] is { Turn: 5, Compactions: 1 }
                && report412.Entries.Any(e => e.Kind == "compaction" && e.Turn == 5);
            Console.WriteLine($"  时间线按当前打开的轮归属压缩（口径不变）: {(okTimeline412 ? "OK" : "FAIL")}");

            ok412 = okFields412 && okMax412 && okTimeline412;
        }
        finally
        {
            try { Directory.Delete(dir412, recursive: true); } catch { }
        }

        Console.WriteLine($"  【测试 3.412】{(ok412 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.413 todo_stale 按步数计（每批 +1）
    //       背景：StaleStepThreshold = 8 说的是「连续 8 步没更新」，但 Conversation 里累加的是
    //       本批 calls.Count（一轮并行批次 3–4 个调用，两步就到 8，会话 20261224-114818 的
    //       todo_stale:2）。改成每批 +1，与 ReconBudget.Advance / toolSteps 同口径。
    // -----------------------------------------------------------------
    static void TestTodoStaleStepCount413()
    {
        Console.WriteLine("【测试 3.413】todo_stale 按步数计（每批 +1）");

        // 旧口径：每批 += calls.Count → 3 个并行批（每批 3 个调用）= 9，第 3 批就响
        var oldSteps413 = 0;
        var oldFirst413 = 0;
        for (var i = 1; i <= 3; i++)
        {
            oldSteps413 += 3;
            if (oldFirst413 == 0 && TodoNudge.StaleHintFor(true, true, true, oldSteps413, false) is not null)
                oldFirst413 = i;
        }

        // 新口径：每批 += 1（并行批次也只算一步）→ 要到第 8 批才响
        var newSteps413 = 0;
        var newFirst413 = 0;
        var newFires413 = 0;
        for (var i = 1; i <= 10; i++)
        {
            newSteps413 += 1;
            if (TodoNudge.StaleHintFor(true, true, true, newSteps413, false) is not null)
            {
                newFires413++;
                if (newFirst413 == 0) newFirst413 = i;
            }
        }

        var okSim413 = oldFirst413 == 3 && oldSteps413 == 9
            && newFirst413 == TodoNudge.StaleStepThreshold && newSteps413 == 10 && newFires413 == 3;
        Console.WriteLine($"  旧口径 3 批 / 新口径 8 批才到阈值: {(okSim413 ? "OK" : "FAIL")}");
        if (!okSim413)
            Console.WriteLine($"    oldFirst={oldFirst413} newFirst={newFirst413} fires={newFires413}");

        // 边界与守卫：恰好 8 步触发、7 步不触发、已提醒/已更新/有 in_progress 文案分叉
        var okEdge413 = TodoNudge.StaleStepThreshold == 8
            && TodoNudge.StaleHintFor(true, true, true, 7, false) is null
            && TodoNudge.StaleHintFor(true, true, true, 8, false) is { } hint413a
            && TodoNudge.StaleHintFor(true, true, true, 99, true) is null
            && TodoNudge.StaleHintFor(false, true, true, 99, false) is null
            && TodoNudge.StaleHintFor(true, false, true, 99, false) is null
            && hint413a.Contains("任务清单上的进度已经落后", StringComparison.Ordinal)
            && AgentService.IsInjectedPrompt(hint413a)
            && TodoNudge.StaleHintFor(true, true, false, 8, false) is { } hint413b
            && hint413b.Contains("清单里现在没有 in_progress 项", StringComparison.Ordinal)
            && hint413a != hint413b;
        Console.WriteLine($"  阈值边界 / 守卫 / 文案分叉: {(okEdge413 ? "OK" : "FAIL")}");
        if (!okEdge413) Console.WriteLine($"    threshold={TodoNudge.StaleStepThreshold}");

        var ok413 = okSim413 && okEdge413;
        Console.WriteLine($"  【测试 3.413】{(ok413 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.414 已有程序记录的计划时的意图提醒（IntentNudge.ExistingPlanFormat）
    //       背景：<current-plan> / 【执行计划（程序记录）】已在系统提示里，模型 turn 6 先改了
    //       xaml 与 xaml.cs 两处，intent 提醒触发后又调一次 show_intent，把同一份计划以
    //       「已完成/进行中」再展示一遍（会话 20261224-114818 L2118-2119）。
    //       现在 current-plan 已存在时提醒改成「计划已展示，按既有计划继续、无需重新 show_intent」，
    //       命中后置 plannedThisTurn 避免后续 intent_long 等再催；新提醒登记为独立可关的
    //       NudgeGate id（intent_plan_exists），且不吞掉 DecisionNudge 的「逐条对上结论」。
    // -----------------------------------------------------------------
    static void TestExistingPlanIntentNudge414()
    {
        Console.WriteLine("【测试 3.414】已有程序记录的计划时的意图提醒（IntentNudge.ExistingPlanFormat）");

        // ① 触发条件：hasExistingPlan 走既有计划文案；阈值/已计划/已提醒守卫不变；旧 3 参调用兼容
        var hint414 = IntentNudge.HintFor(false, IntentNudge.WriteThreshold, false, hasExistingPlan: true);
        var okTrigger414 = hint414 is not null
            && hint414 == IntentNudge.ExistingPlanFormat()
            && IntentNudge.HintFor(false, IntentNudge.WriteThreshold - 1, false, hasExistingPlan: true) is null
            && IntentNudge.HintFor(true, 99, false, hasExistingPlan: true) is null
            && IntentNudge.HintFor(false, 99, true, hasExistingPlan: true) is null
            && IntentNudge.HintFor(false, IntentNudge.WriteThreshold, false) == IntentNudge.Format()
            && IntentNudge.HintFor(false, IntentNudge.WriteThreshold, false, hasExistingPlan: false) == IntentNudge.Format();
        Console.WriteLine($"  既有计划走既有计划文案、守卫与旧调用兼容: {(okTrigger414 ? "OK" : "FAIL")}");
        if (!okTrigger414) Console.WriteLine($"    hint={(hint414 is null ? "null" : "non-null")}");

        // ② 文案：不再催「补一次 show_intent」，明说计划已展示、按既有计划继续、修订写正文、换任务才 replaceGoal
        var text414 = hint414 ?? "";
        var okText414 = text414.StartsWith("⚠ 本任务的计划已经展示过", StringComparison.Ordinal)
            && text414.Contains("【执行计划（程序记录）】", StringComparison.Ordinal)
            && text414.Contains("不要再调用 show_intent", StringComparison.Ordinal)
            && text414.Contains("按那份计划继续执行", StringComparison.Ordinal)
            && text414.Contains("写在正文里", StringComparison.Ordinal)
            && text414.Contains("replaceGoal=true", StringComparison.Ordinal)
            && !text414.Contains("补一次 show_intent", StringComparison.Ordinal);
        Console.WriteLine($"  文案不再催补计划、改为按既有计划继续: {(okText414 ? "OK" : "FAIL")}");

        // ③ 注入识别与首句不撞车：新文案必须被 IsInjectedPrompt 认成系统注入；
        //    首句不能含其他几条的 marker（否则压缩/续聊会误认成另一条提醒）
        var okMarker414 = AgentService.IsInjectedPrompt(text414)
            && !text414.Contains("你还没有用 show_intent 展示计划", StringComparison.Ordinal)
            && !text414.Contains("本轮你已经用 show_intent 展示过计划", StringComparison.Ordinal)
            && !text414.Contains("还没有用 show_intent 展示过计划", StringComparison.Ordinal)
            && text414 != IntentNudge.Format()
            && text414 != IntentNudge.RepeatFormat()
            && text414 != IntentNudge.LongTurnFormat(20)
            && IntentNudge.ExistingPlanConsoleLine().StartsWith("! ", StringComparison.Ordinal)
            && IntentNudge.ExistingPlanConsoleLine().Contains("无需重新 show_intent", StringComparison.Ordinal);
        Console.WriteLine($"  注入 marker 可识别、首句不与三条既有提醒撞车、终端提示: {(okMarker414 ? "OK" : "FAIL")}");

        // ④ NudgeGate：intent_plan_exists 已登记、可关、关掉后 Fire 返回 false 且计 skip；别名可用
        NudgeGate.Reset();
        try
        {
            var info414 = NudgeGate.All.FirstOrDefault(n => n.Id == "intent_plan_exists");
            var okGate414 = info414 is { CanDisable: true }
                && NudgeGate.Allow("intent-plan-exists")
                && NudgeGate.Format().Contains("intent_plan_exists", StringComparison.Ordinal)
                && NudgeGate.Fire("intent_plan_exists", true)
                && NudgeGate.Status("intent_plan_exists") is { Enabled: true, Hits: 1, Skips: 0 };
            NudgeGate.Configure(["intent_plan_exists"], out var unknown414, out var protected414);
            var okGateOff414 = unknown414.Count == 0 && protected414.Count == 0
                && !NudgeGate.Allow("intent_plan_exists")
                && !NudgeGate.Fire("intent_plan_exists", true)
                && NudgeGate.Status("intent_plan_exists") is { Enabled: false, Hits: 1, Skips: 1 }
                && NudgeGate.Allow("intent");   // 只关新 id 时不连带关掉旧 intent
            NudgeGate.Reset();
            Console.WriteLine($"  intent_plan_exists 登记 / 别名 / 可关: {(okGate414 && okGateOff414 ? "OK" : "FAIL")}");
            if (!(okGate414 && okGateOff414))
                Console.WriteLine($"    info={info414 is not null} unknown={unknown414.Count} protected={protected414.Count}");
        }
        finally
        {
            NudgeGate.Reset();
        }

        // ⑤ 与 DecisionNudge 的次序：同一批存在「方案级结论」时，DecisionNudge 先命中并置 intentNudged，
        //    既有计划提醒不会立刻接着说；若 DecisionNudge 已提醒过（decisionNudged）但 intentNudged 为假
        //    （例如 /nudges 单关 decision 的等价场景），既有计划提醒仍能补位——且不重复「补计划」的说法
        var planDecision414 = new DecisionLog.Decision(
            "掉公海由谁执行？", "仅查询时计算 + 提供「刷新公海」按钮");
        var decisionHit414 = DecisionNudge.HintFor([planDecision414], plannedThisTurn: false,
            writesWithoutPlan: 1, nudged: false);
        var afterDecision414 = decisionHit414 is not null
            ? IntentNudge.HintFor(plannedThisTurn: false, writesWithoutPlan: 1, nudged: true, hasExistingPlan: true)
            : "unexpected";
        var okOrder414 = decisionHit414 is not null
            && afterDecision414 is null
            && IntentNudge.HintFor(plannedThisTurn: false, writesWithoutPlan: IntentNudge.WriteThreshold,
                nudged: false, hasExistingPlan: true) == IntentNudge.ExistingPlanFormat()
            && DecisionNudge.HintFor([planDecision414], plannedThisTurn: false,
                writesWithoutPlan: IntentNudge.WriteThreshold, nudged: true) is null;
        Console.WriteLine($"  与 DecisionNudge 的次序（逐条对上结论不被既有计划提醒吞掉）: {(okOrder414 ? "OK" : "FAIL")}");
        if (!okOrder414) Console.WriteLine($"    decisionHit={decisionHit414 is not null} after={afterDecision414 ?? "null"}");

        var ok414 = okTrigger414 && okText414 && okMarker414 && okOrder414;
        Console.WriteLine($"  【测试 3.414】{(ok414 ? "全部 OK" : "存在失败项")}\n");
    }
}
