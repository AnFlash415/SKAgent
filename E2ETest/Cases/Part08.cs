using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SKAgent;
using SKAgent.Core;
using SKAgent.Plugins;
using SKAgent.Llm;
using ModelContextProtocol.Protocol;

// 离线用例：测试 3.148 – 3.164（由原 Program.cs 顶层语句原样搬入，执行顺序见 Program.cs）。
partial class Program
{
    static async Task Part08(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        // -----------------------------------------------------------------
        // 3.148 跨轮目标（GoalStore / GoalDriver / GoalPlugin / goal 事件 / 自动续行 CLI）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.148】跨轮目标与自动续行（GoalStore/GoalDriver/GoalPlugin/会话事件/CLI）");

            var temp148 = Path.Combine(Path.GetTempPath(), "skagent-e2e148-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp148);
            try
            {
                var fixedTime148 = new DateTime(2026, 1, 1, 9, 0, 0);

                // ① GoalStore：创建 / 阶段迁移 / CAS / 清除 / 展示
                var events148 = new List<GoalChangeEvent>();
                var goals148 = new GoalStore();
                goals148.OnChanged += e => { lock (events148) events148.Add(e); };
                var goalA148 = goals148.Create("完成跨轮目标", 5, autoArm: false, now: fixedTime148, id: "goal-e2e-1");
                var okCreate148 = goalA148.Revision == 1 && goalA148.Phase == GoalPhase.Active
                    && goalA148.RoundsStarted == 0 && goalA148.MaxGoalRounds == 5
                    && !goals148.Armed && goals148.Current?.Id == "goal-e2e-1"
                    && GoalStore.PhaseName(GoalPhase.Active) == "active"
                    && GoalStore.PhaseLabel(GoalPhase.Paused) == "已暂停";

                var duplicateCreate148 = false;
                try { goals148.Create("第二个目标"); } catch (GoalException) { duplicateCreate148 = true; }
                var staleRevision148 = false;
                try { goals148.Pause("goal-e2e-1", 99, fixedTime148); }
                catch (GoalException ex) { staleRevision148 = ex.Message.Contains("revision", StringComparison.Ordinal); }

                var paused148 = goals148.Pause("goal-e2e-1", 1, fixedTime148);
                var disarmedByPause148 = !goals148.Armed;
                var resumed148 = goals148.Resume("goal-e2e-1", 2, fixedTime148);
                var armedByResume148 = goals148.Armed;
                var round148 = goals148.StartRound("goal-e2e-1", 3, fixedTime148);
                var edited148 = goals148.Edit("goal-e2e-1", 4, "更新后的目标", 8, fixedTime148);
                var completed148 = goals148.Complete("goal-e2e-1", 5, fixedTime148);
                var completeAgain148 = false;
                try { goals148.Complete("goal-e2e-1", 6, fixedTime148); } catch (GoalException) { completeAgain148 = true; }

                var ops148 = events148.Select(e => e.Operation).ToArray();
                var okTransitions148 = paused148.Phase == GoalPhase.Paused && paused148.Revision == 2 && disarmedByPause148
                    && resumed148.Phase == GoalPhase.Active && resumed148.Revision == 3 && armedByResume148
                    && round148.RoundsStarted == 1 && round148.Revision == 4 && round148.Phase == GoalPhase.Active
                    && edited148.Objective == "更新后的目标" && edited148.MaxGoalRounds == 8
                    && edited148.RoundsStarted == 1 && edited148.Revision == 5
                    && completed148.Phase == GoalPhase.Complete && completed148.Revision == 6 && !goals148.Armed
                    && completeAgain148
                    && ops148.SequenceEqual(new[] { "create", "pause", "resume", "round", "edit", "complete" })
                    && events148.First(e => e.Operation == "round").Reason == "1/5";

                goals148.Clear();
                var cleared148 = goals148.Current is null && !goals148.Armed;
                var clearAgain148 = false;
                try { goals148.Clear(); } catch (GoalException) { clearAgain148 = true; }
                var clearEvent148 = events148.Last();
                var okClear148 = cleared148 && clearAgain148
                    && clearEvent148.Operation == "clear" && clearEvent148.Goal is null
                    && clearEvent148.ClearedId == "goal-e2e-1" && clearEvent148.ClearedRevision == 6;

                var statusNull148 = GoalStore.FormatStatus(null, false);
                var statusActive148 = GoalStore.FormatStatus(goalA148, false);
                var okStatus148 = statusNull148.Contains("当前没有跨轮目标", StringComparison.Ordinal)
                    && statusActive148.Contains("目标：完成跨轮目标", StringComparison.Ordinal)
                    && statusActive148.Contains("轮次：0/5", StringComparison.Ordinal)
                    && statusActive148.Contains("自动续行：未启用", StringComparison.Ordinal);

                Console.WriteLine($"  创建/阶段迁移/CAS/清除: {(okCreate148 && duplicateCreate148 && staleRevision148 && okTransitions148 && okClear148 ? "OK" : "FAIL")}");
                Console.WriteLine($"  状态展示文案: {(okStatus148 ? "OK" : "FAIL")}");

                // ② 轮数夹取
                var clampDefault148 = new GoalStore();
                var clampCustom148 = new GoalStore(8);
                var okClamp148 = GoalStore.DefaultMaxRounds == 32
                    && clampDefault148.ClampRounds(0) == 32 && clampDefault148.ClampRounds(-3) == 32
                    && clampDefault148.ClampRounds(1) == 1 && clampDefault148.ClampRounds(256) == 256
                    && clampDefault148.ClampRounds(300) == 256 && clampCustom148.ClampRounds(0) == 8;
                Console.WriteLine($"  轮数夹取（0→默认 / 1·256 边界 / 300→256）: {(okClamp148 ? "OK" : "FAIL")}");

                // ③ GoalDriver：未启用不跑 / 预占轮次 / 上限自动阻塞 / 提示词形状
                var goalsUnarmed148 = new GoalStore();
                var driverUnarmed148 = new GoalDriver(goalsUnarmed148);
                goalsUnarmed148.Create("未启用目标", 3, autoArm: false, now: fixedTime148, id: "goal-unarmed");
                var unarmedStarted148 = driverUnarmed148.TryNextRound(out _, out var stopUnarmed148);
                var okUnarmed148 = !driverUnarmed148.CanStart && !unarmedStarted148
                    && stopUnarmed148 is not null && stopUnarmed148.Contains("未启用", StringComparison.Ordinal);

                var goalsRound148 = new GoalStore();
                var driverRound148 = new GoalDriver(goalsRound148);
                goalsRound148.Create("完成 \"四个\" 模板", maxGoalRounds: 1, autoArm: true, now: fixedTime148, id: "goal-round");
                var canStartBefore148 = driverRound148.CanStart;
                var started148 = driverRound148.TryNextRound(out var prompt148, out var stopNone148);
                var canStartAfter148 = driverRound148.CanStart;
                var startedAgain148 = driverRound148.TryNextRound(out _, out var stopLimit148);
                var blockedGoal148 = goalsRound148.Current;
                var okDriverRound148 = canStartBefore148 && started148 && !canStartAfter148 && stopNone148 is null
                    && prompt148.Contains("<goal_round>", StringComparison.Ordinal)
                    && prompt148.Contains("轮次: 1/1", StringComparison.Ordinal)
                    && prompt148.Contains("目标: \"完成 \\\"四个\\\" 模板\"", StringComparison.Ordinal)
                    && prompt148.Contains("</goal_round>", StringComparison.Ordinal)
                    && !startedAgain148 && stopLimit148 is not null && stopLimit148.Contains("上限", StringComparison.Ordinal)
                    && blockedGoal148?.Phase == GoalPhase.Blocked
                    && blockedGoal148.BlockedReason?.Code == "round-limit" && !goalsRound148.Armed;
                Console.WriteLine($"  未启用不自动跑: {(okUnarmed148 ? "OK" : "FAIL")}");
                Console.WriteLine($"  预占轮次/上限阻塞/提示词形状: {(okDriverRound148 ? "OK" : "FAIL")}");

                // ④ GoalDriver：连续 2 轮无进展自动阻塞 / 有进展清零 / Abort 只 disarm
                var goalsNp148 = new GoalStore();
                var driverNp148 = new GoalDriver(goalsNp148);
                goalsNp148.Create("长时间无进展目标", 4, autoArm: true, now: fixedTime148, id: "goal-np");
                var np1 = driverNp148.RecordRoundResult(false);
                var np2 = driverNp148.RecordRoundResult(false);
                var npGoal148 = goalsNp148.Current;
                var okNoProgress148 = np1 is null && np2?.Code == "no-progress"
                    && driverNp148.ConsecutiveNoProgress == 2
                    && npGoal148?.Phase == GoalPhase.Blocked
                    && npGoal148.BlockedReason?.Code == "no-progress" && !goalsNp148.Armed;

                var goalsNp2_148 = new GoalStore();
                var driverNp2_148 = new GoalDriver(goalsNp2_148);
                goalsNp2_148.Create("有进展目标", 4, autoArm: true, now: fixedTime148, id: "goal-np2");
                driverNp2_148.RecordRoundResult(false);
                driverNp2_148.RecordRoundResult(true);
                var okProgressReset148 = driverNp2_148.ConsecutiveNoProgress == 0
                    && goalsNp2_148.Current?.Phase == GoalPhase.Active;

                var goalsAbort148 = new GoalStore();
                var driverAbort148 = new GoalDriver(goalsAbort148);
                goalsAbort148.Create("取消目标", 4, autoArm: true, now: fixedTime148, id: "goal-abort");
                driverAbort148.EnterRound();
                driverAbort148.Abort();
                var okAbort148 = !goalsAbort148.Armed && goalsAbort148.Current?.Phase == GoalPhase.Active
                    && !driverAbort148.InRound && driverAbort148.ConsecutiveNoProgress == 0;
                Console.WriteLine($"  连续无进展自动阻塞/进展清零: {(okNoProgress148 && okProgressReset148 ? "OK" : "FAIL")}");
                Console.WriteLine($"  取消只 disarm 不重启: {(okAbort148 ? "OK" : "FAIL")}");

                // ⑤ 严格回放：SessionStore 落盘 → LoadFromLines 还原；缺口/未知操作/墓碑
                var storeReplay148 = new SessionStore(temp148);
                var srcGoals148 = new GoalStore();
                srcGoals148.OnChanged += e => storeReplay148.AppendGoalChange(e);
                var sr148 = srcGoals148.Create("回放目标", 3, autoArm: true, now: fixedTime148, id: "goal-replay");
                srcGoals148.StartRound(sr148.Id, sr148.Revision, fixedTime148);
                var sr2_148 = srcGoals148.Current!;
                srcGoals148.Pause(sr2_148.Id, sr2_148.Revision, fixedTime148);
                var replayGoals148 = new GoalStore();
                replayGoals148.LoadFromLines(storeReplay148.LoadRawLines());
                var okReplay148 = replayGoals148.ReplayError is null
                    && replayGoals148.Current is { Id: "goal-replay", Revision: 3, Phase: GoalPhase.Paused, RoundsStarted: 1 }
                    && !replayGoals148.Armed;

                static string GoalLine148(string op, int revision, int rounds, string phase, int max = 3)
                    => $"{{\"role\":\"goal/change\",\"operation\":\"{op}\",\"goal\":{{\"id\":\"goal-replay\",\"revision\":{revision},\"objective\":\"回放目标\",\"phase\":\"{phase}\",\"roundsStarted\":{rounds},\"maxGoalRounds\":{max}}}}}";

                var gapGoals148 = new GoalStore();
                gapGoals148.LoadFromLines(new[] { GoalLine148("create", 1, 0, "active"), GoalLine148("round", 3, 1, "active") });
                var okGap148 = gapGoals148.ReplayError is not null
                    && gapGoals148.Current is { Revision: 1, RoundsStarted: 0 , Phase: GoalPhase.Active };

                var unknownGoals148 = new GoalStore();
                unknownGoals148.LoadFromLines(new[] { GoalLine148("create", 1, 0, "active"), GoalLine148("teleport", 2, 0, "active") });
                var okUnknownOp148 = unknownGoals148.ReplayError is not null && unknownGoals148.Current?.Revision == 1;

                var tombstoneGoals148 = new GoalStore();
                tombstoneGoals148.LoadFromLines(new[]
                {
                    GoalLine148("create", 1, 0, "active"),
                    "{\"role\":\"goal/change\",\"operation\":\"clear\",\"goal\":null,\"clearedId\":\"goal-replay\",\"clearedRevision\":1}",
                });
                var okTombstone148 = tombstoneGoals148.ReplayError is null && tombstoneGoals148.Current is null;
                Console.WriteLine($"  严格回放（还原/缺口/未知操作/墓碑）: {(okReplay148 && okGap148 && okUnknownOp148 && okTombstone148 ? "OK" : "FAIL")}");

                // ⑥ 会话记录：goal/round、goal/change 都是元数据（不计 /rewind 条数）
                var storeRows148 = new SessionStore(temp148);
                storeRows148.AppendUser("普通用户消息");
                storeRows148.AppendGoalRound("goal-row", 1, 5, "<goal_round>\nObjective: \"目标\"\nRound: 1/5\n</goal_round>");
                storeRows148.AppendGoalChange(new GoalChangeEvent("round", sr2_148 with { Revision = 4, RoundsStarted = 2 }, Reason: "2/3"));
                var rows148 = storeRows148.LoadRawLines();
                string RoleOf148(string line)
                {
                    using var d = JsonDocument.Parse(line);
                    return d.RootElement.TryGetProperty("role", out var r) ? r.GetString() ?? "" : "";
                }
                var roles148 = rows148.Select(RoleOf148).ToList();
                var okRows148 = roles148.Contains("user") && roles148.Contains("goal/round") && roles148.Contains("goal/change")
                    && SessionStore.IsMetadataRole("goal/round") && SessionStore.IsMetadataRole("goal/change");
                var trimmed148 = storeRows148.TrimTrailing(1);
                var afterTrim148 = storeRows148.LoadRawLines().Select(RoleOf148).ToList();
                var okTrimGoal148 = trimmed148 == 1 && !afterTrim148.Contains("user")
                    && !afterTrim148.Contains("goal/round") && !afterTrim148.Contains("goal/change");
                Console.WriteLine($"  goal 事件是元数据（不计回退条数）: {(okRows148 && okTrimGoal148 ? "OK" : "FAIL")}");

                // ⑦ 续聊重建：goal/round → 注入消息；goal/change 不产生消息
                var storeRebuild148 = new SessionStore(temp148);
                storeRebuild148.AppendUser("开始任务");
                storeRebuild148.AppendGoalChange(new GoalChangeEvent("round", sr2_148 with { Revision = 4, RoundsStarted = 2 }, Reason: "2/3"));
                var goalRoundText148 = "<goal_round>\nObjective: \"回放目标\"\nRound: 2/3\n\nContinue working\n</goal_round>";
                storeRebuild148.AppendGoalRound("goal-replay", 2, 3, goalRoundText148);
                var rebuiltGoal148 = AgentService.BuildResumedHistory(
                    storeRebuild148.LoadRawLines(), new ChatMessageContent(AuthorRole.System, "系统提示"));
                var okRebuildGoal148 = rebuiltGoal148.Count == 3
                    && rebuiltGoal148[0].Role == AuthorRole.System
                    && rebuiltGoal148[1].Role == AuthorRole.User && (rebuiltGoal148[1].Content ?? "") == "开始任务"
                    && rebuiltGoal148[2].Role == AuthorRole.User && (rebuiltGoal148[2].Content ?? "") == goalRoundText148
                    && rebuiltGoal148[2].IsInjected
                    && AgentService.IsInjectedPrompt(rebuiltGoal148[2])
                    && AgentService.IsInjectedPrompt(goalRoundText148);
                Console.WriteLine($"  续聊重建 goal/round 为注入消息: {(okRebuildGoal148 ? "OK" : "FAIL")}");

                // ⑧ GoalPlugin：JSON 形状 / 自主轮限制 / resume 拒绝 / block 原因解析
                var goalsPlugin148 = new GoalStore();
                var plugin148 = new GoalPlugin(goalsPlugin148, autoContinue: false, () => false);
                using var getDoc148 = JsonDocument.Parse(plugin148.GetGoal());
                var okGet148 = getDoc148.RootElement.GetProperty("goal").ValueKind == JsonValueKind.Null
                    && getDoc148.RootElement.GetProperty("activation").GetString() == "disarmed";

                using var createDoc148 = JsonDocument.Parse(plugin148.CreateGoal("插件创建目标", 3));
                var cg148 = createDoc148.RootElement.GetProperty("goal");
                var goalId148 = cg148.GetProperty("id").GetString() ?? "";
                var okPluginCreate148 = cg148.GetProperty("objective").GetString() == "插件创建目标"
                    && cg148.GetProperty("revision").GetInt32() == 1
                    && cg148.GetProperty("phase").GetString() == "active"
                    && cg148.GetProperty("maxGoalRounds").GetInt32() == 3
                    && createDoc148.RootElement.GetProperty("activation").GetString() == "disarmed";

                using var pauseDoc148 = JsonDocument.Parse(plugin148.UpdateGoal("pause", goalId148, 1));
                var okPausePlugin148 = pauseDoc148.RootElement.GetProperty("goal").GetProperty("phase").GetString() == "paused";
                var resumeRejected148 = plugin148.UpdateGoal("resume", goalId148, 2);
                var okResumeRejected148 = resumeRejected148.StartsWith("目标更新失败: ", StringComparison.Ordinal)
                    && resumeRejected148.Contains("只能由用户在终端执行", StringComparison.Ordinal)
                    && goalsPlugin148.Current?.Phase == GoalPhase.Paused;

                // 省略 goalId / revision：系统已知当前目标与版本，不必先 get_goal 抄一遍
                var goalsOmit148 = new GoalStore();
                var pluginOmit148 = new GoalPlugin(goalsOmit148, autoContinue: false, () => false);
                goalsOmit148.Create("省略参数的目标", 2, now: fixedTime148, id: "goal-omit");
                using var omitDoc148 = JsonDocument.Parse(pluginOmit148.UpdateGoal("complete"));
                var okOmit148 = omitDoc148.RootElement.GetProperty("goal").GetProperty("phase").GetString() == "complete"
                    && omitDoc148.RootElement.GetProperty("goal").GetProperty("revision").GetInt32() == 2
                    && pluginOmit148.UpdateGoal("pause").StartsWith("目标更新失败: ", StringComparison.Ordinal);

                var goalsStale148 = new GoalStore();
                var pluginStale148 = new GoalPlugin(goalsStale148, autoContinue: false, () => false);
                goalsStale148.Create("过期版本的目标", 2, now: fixedTime148, id: "goal-stale");
                var staleMsg148 = pluginStale148.UpdateGoal("complete", "goal-stale", 99);
                var okStale148 = staleMsg148.StartsWith("目标更新失败: ", StringComparison.Ordinal)
                    && staleMsg148.Contains("当前 revision 1", StringComparison.Ordinal)
                    && staleMsg148.Contains("省略 revision 即按当前版本执行", StringComparison.Ordinal);

                var goalsAuto148 = new GoalStore();
                var pluginAuto148 = new GoalPlugin(goalsAuto148, autoContinue: true, () => true);
                var autoCreate148 = pluginAuto148.CreateGoal("自主轮创建");
                var okAutoCreate148 = autoCreate148.StartsWith("目标创建失败: ", StringComparison.Ordinal)
                    && autoCreate148.Contains("自主续行轮次", StringComparison.Ordinal);

                var goalsAuto2_148 = new GoalStore();
                var inRound148 = true;
                var pluginAuto2_148 = new GoalPlugin(goalsAuto2_148, autoContinue: true, () => inRound148);
                var autoGoal148 = goalsAuto2_148.Create("自主轮更新目标", 2, autoArm: true, now: fixedTime148, id: "goal-auto");
                var autoEdit148 = pluginAuto2_148.UpdateGoal("edit", "goal-auto", autoGoal148.Revision, "改目标");
                var okAutoUpdate148 = autoEdit148.StartsWith("目标更新失败: ", StringComparison.Ordinal)
                    && autoEdit148.Contains("complete/block", StringComparison.Ordinal);
                using var autoCompleteDoc148 = JsonDocument.Parse(
                    pluginAuto2_148.UpdateGoal("complete", "goal-auto", autoGoal148.Revision));
                var okAutoComplete148 = autoCompleteDoc148.RootElement.GetProperty("goal").GetProperty("phase").GetString() == "complete";

                var blockedJson148 = GoalPlugin.ParseBlockedReason("{\"code\":\"need-user\",\"message\":\"需要用户提供密钥\"}");
                var blockedText148 = GoalPlugin.ParseBlockedReason("端口被占用");
                var blockedEmpty148 = GoalPlugin.ParseBlockedReason("   ");
                var okBlockedReason148 = blockedJson148.Code == "need-user" && blockedJson148.Message == "需要用户提供密钥"
                    && blockedText148.Code == "blocked" && blockedText148.Message == "端口被占用"
                    && blockedEmpty148.Code == "blocked" && blockedEmpty148.Message.Length > 0;

                var blockedSnapshot148 = goalsPlugin148.Current! with
                {
                    Phase = GoalPhase.Blocked,
                    BlockedReason = new GoalBlockReason("need-user", "需要用户提供密钥"),
                };
                using var renderedDoc148 = JsonDocument.Parse(GoalPlugin.RenderGoalJson(blockedSnapshot148, armed: true));
                var okRender148 = renderedDoc148.RootElement.GetProperty("activation").GetString() == "armed"
                    && renderedDoc148.RootElement.GetProperty("goal").GetProperty("blockedReason")
                        .GetProperty("code").GetString() == "need-user";
                Console.WriteLine($"  GoalPlugin JSON/自主轮限制/resume 拒绝: {(okGet148 && okPluginCreate148 && okPausePlugin148 && okResumeRejected148 && okAutoCreate148 && okAutoUpdate148 && okAutoComplete148 ? "OK" : "FAIL")}");
                Console.WriteLine($"  update_goal 省略 goalId/revision 按当前值执行: {(okOmit148 && okStale148 ? "OK" : "FAIL")}");
                Console.WriteLine($"  block 原因解析与渲染: {(okBlockedReason148 && okRender148 ? "OK" : "FAIL")}");

                // ⑨ 调用行文案
                var callGetGoal148 = new FunctionCallContent("get_goal", "GoalPlugin", "g1", new ToolArguments());
                var callCreateGoal148 = new FunctionCallContent("create_goal", "GoalPlugin", "g2",
                    new ToolArguments { ["objective"] = "生成四个模板" });
                var callUpdateGoal148 = new FunctionCallContent("update_goal", "GoalPlugin", "g3",
                    new ToolArguments { ["action"] = "complete" });
                var okTargets148 = AgentService.FormatCallTarget(callGetGoal148) == "读取目标"
                    && AgentService.FormatCallTarget(callCreateGoal148) == "创建目标 “生成四个模板”"
                    && AgentService.FormatCallTarget(callUpdateGoal148) == "更新目标（complete）";
                Console.WriteLine($"  调用行文案: {(okTargets148 ? "OK" : "FAIL")}");

                // ⑩ CLI 与 /goal 参数解析
                var cliGoal148 = CliOptions.Parse(["--goal-auto-continue"]);
                var settingsGoal148 = new AgentSettings();
                cliGoal148.Apply(settingsGoal148);
                var okCliGoal148 = cliGoal148.Error is null && cliGoal148.GoalAutoContinue
                    && settingsGoal148.GoalAutoContinue && !new AgentSettings().GoalAutoContinue;

                var pgStatus148 = AgentService.ParseGoalCommand(null);
                var pgCreate148 = AgentService.ParseGoalCommand("create 完成所有模板 --max-rounds 5");
                var pgRounds148 = AgentService.ParseGoalCommand("create 目标 --rounds 8");
                var pgBlock148 = AgentService.ParseGoalCommand("block 接口 未返回 数据");
                var pgUnknown148 = AgentService.ParseGoalCommand("bogus x");
                var pgShow148 = AgentService.ParseGoalCommand("show");
                var okParseGoal148 = pgStatus148.Action == "status" && pgStatus148.Text == "" && pgStatus148.MaxRounds == 0
                    && pgCreate148.Action == "create" && pgCreate148.Text == "完成所有模板" && pgCreate148.MaxRounds == 5
                    && pgRounds148.Text == "目标" && pgRounds148.MaxRounds == 8
                    && pgBlock148.Action == "block" && pgBlock148.Text == "接口 未返回 数据"
                    && pgUnknown148.Action == "bogus"
                    && pgShow148.Action == "status";
                Console.WriteLine($"  --goal-auto-continue 与 /goal 解析: {(okCliGoal148 && okParseGoal148 ? "OK" : "FAIL")}");

                var ok148 = okCreate148 && duplicateCreate148 && staleRevision148 && okTransitions148 && okClear148
                    && okStatus148 && okClamp148 && okUnarmed148 && okDriverRound148 && okNoProgress148
                    && okProgressReset148 && okAbort148 && okReplay148 && okGap148 && okUnknownOp148
                    && okTombstone148 && okRows148 && okTrimGoal148 && okRebuildGoal148 && okGet148
                    && okPluginCreate148 && okPausePlugin148 && okResumeRejected148 && okAutoCreate148
                    && okAutoUpdate148 && okAutoComplete148 && okBlockedReason148 && okRender148
                    && okTargets148 && okCliGoal148 && okParseGoal148 && okOmit148 && okStale148;
                Console.WriteLine($"  【测试 3.148】{(ok148 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(temp148, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.149 工作流 DAG（WorkflowDefinitionParser / WorkflowRunner / WorkflowPlugin / 会话事件）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.149】工作流 DAG（解析/校验/并发调度/事件/会话落盘）");

            var temp149 = Path.Combine(Path.GetTempPath(), "skagent-e2e149-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp149);
            try
            {
                // ① 合法定义：解析 / 拓扑顺序 / 分层 / maxParallel 夹取
                const string def149 = """
                {
                  "name": "审查并修复",
                  "description": "两阶段工作流",
                  "maxParallel": 2,
                  "nodes": [
                    { "id": "scan",  "task": "扫描项目结构", "phase": "调研" },
                    { "id": "fix",   "task": "根据 {{scan}} 修复问题", "dependsOn": ["scan"], "agent": "reviewer", "maxSteps": 12 },
                    { "id": "docs",  "task": "更新文档", "dependsOn": "scan" },
                    { "id": "verify","task": "验证 {{fix}} 与 {{docs}}", "dependsOn": ["fix", "docs"], "phase": "验收" }
                  ]
                }
                """;
                var parsed149 = WorkflowDefinitionParser.Parse(def149);
                var d149 = parsed149.Definition;
                var okParse149 = parsed149.IsValid && d149 is not null
                    && d149.Name == "审查并修复" && d149.Nodes.Count == 4 && d149.MaxParallel == 2
                    && parsed149.Order.SequenceEqual(new[] { "scan", "fix", "docs", "verify" })
                    && parsed149.Levels.Count == 3
                    && parsed149.Levels[0].SequenceEqual(new[] { "scan" })
                    && parsed149.Levels[1].SequenceEqual(new[] { "fix", "docs" })
                    && parsed149.Levels[2].SequenceEqual(new[] { "verify" })
                    && d149.Nodes[1].DependsOn.SequenceEqual(new[] { "scan" })
                    && d149.Nodes[1].Agent == "reviewer" && d149.Nodes[1].MaxSteps == 12
                    && d149.Nodes[3].Phase == "验收";

                var clampMp149 = WorkflowDefinitionParser.Parse("""{"name":"x","maxParallel":99,"nodes":[{"id":"a","task":"t"}]}""");
                var zeroMp149 = WorkflowDefinitionParser.Parse("""{"name":"x","maxParallel":0,"nodes":[{"id":"a","task":"t"}]}""", defaultMaxParallel: 3);
                var okClampMp149 = clampMp149.Definition?.MaxParallel == 16 && zeroMp149.Definition?.MaxParallel == 3;
                Console.WriteLine($"  解析/拓扑顺序/分层: {(okParse149 ? "OK" : "FAIL")}");
                Console.WriteLine($"  maxParallel 夹取: {(okClampMp149 ? "OK" : "FAIL")}");

                // ② 非法定义：缺 name / 重复 id / 未知依赖 / 自依赖 / 环 / 占位符非上游 / dependsOn 类型
                var badName149 = WorkflowDefinitionParser.Parse("""{"nodes":[{"id":"a","task":"t"}]}""");
                var dupId149 = WorkflowDefinitionParser.Parse("""{"name":"x","nodes":[{"id":"a","task":"t"},{"id":"a","task":"u"}]}""");
                var unknownDep149 = WorkflowDefinitionParser.Parse("""{"name":"x","nodes":[{"id":"a","task":"t","dependsOn":["zz"]}]}""");
                var selfDep149 = WorkflowDefinitionParser.Parse("""{"name":"x","nodes":[{"id":"a","task":"t","dependsOn":["a"]}]}""");
                var cycle149 = WorkflowDefinitionParser.Parse("""{"name":"x","nodes":[{"id":"a","task":"t","dependsOn":["b"]},{"id":"b","task":"t","dependsOn":["a"]}]}""");
                var nonUpstream149 = WorkflowDefinitionParser.Parse("""{"name":"x","nodes":[{"id":"a","task":"t"},{"id":"b","task":"{{a}}"},{"id":"c","task":"t"}]}""");
                var badDepType149 = WorkflowDefinitionParser.Parse("""{"name":"x","nodes":[{"id":"a","task":"t","dependsOn":[1]}]}""");
                var badJson149 = WorkflowDefinitionParser.Parse("not json");
                var okInvalid149 = !badName149.IsValid && badName149.Errors.Any(e => e.Contains("name", StringComparison.Ordinal))
                    && !dupId149.IsValid && dupId149.Errors.Any(e => e.Contains("重复", StringComparison.Ordinal))
                    && !unknownDep149.IsValid && unknownDep149.Errors.Any(e => e.Contains("不存在", StringComparison.Ordinal))
                    && !selfDep149.IsValid && selfDep149.Errors.Any(e => e.Contains("自身", StringComparison.Ordinal))
                    && !cycle149.IsValid && cycle149.Errors.Any(e => e.Contains("循环依赖", StringComparison.Ordinal))
                    && !nonUpstream149.IsValid && nonUpstream149.Errors.Any(e => e.Contains("非上游", StringComparison.Ordinal))
                    && !badDepType149.IsValid && badDepType149.Errors.Any(e => e.Contains("只能包含字符串", StringComparison.Ordinal))
                    && !badJson149.IsValid && badJson149.Errors.Any(e => e.Contains("JSON", StringComparison.Ordinal));
                Console.WriteLine($"  非法定义七类校验: {(okInvalid149 ? "OK" : "FAIL")}");

                // ③ ExpandTask：占位符替换 / 未引用的直接依赖自动追加 / 未知占位符保留 / 截断
                var defExp149 = WorkflowDefinitionParser.Parse("""
                {"name":"展开","nodes":[
                 {"id":"a","task":"产出A"},
                 {"id":"b","task":"产出B"},
                 {"id":"c","task":"基于 {{a}} 和 {{unknown}}","dependsOn":["a","b"]}
                ]}
                """).Definition!;
                var nodeC149 = defExp149.Nodes.Single(n => n.Id == "c");
                var expanded149 = WorkflowDefinitionParser.ExpandTask(defExp149, nodeC149, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["a"] = "AAA",
                    ["b"] = "BBB",
                });
                var okExpand149 = expanded149.Contains("基于 AAA 和 {{unknown}}", StringComparison.Ordinal)
                    && expanded149.Contains("【上游结果: b】\nBBB", StringComparison.Ordinal)
                    && !expanded149.Contains("【上游结果: a】", StringComparison.Ordinal);
                var trunc149 = WorkflowDefinitionParser.TruncateOutput(new string('x', 100), 20);
                var okTrunc149 = trunc149.Length <= 20 && trunc149.Contains("已截断", StringComparison.Ordinal)
                    && trunc149.Contains("共 100 字符", StringComparison.Ordinal);
                Console.WriteLine($"  ExpandTask 替换/追加/未知占位符: {(okExpand149 ? "OK" : "FAIL")}");
                Console.WriteLine($"  TruncateOutput: {(okTrunc149 ? "OK" : "FAIL")}");

                // ④ WorkflowRunner：依赖顺序 + 并发上限（root → 4 个并行子节点 → final）
                var defConc149 = new WorkflowDefinition("并发", "", new List<WorkflowNode>
                {
                    new("root", "root", Array.Empty<string>(), null, 0, null),
                    new("a", "a", new[] { "root" }, null, 0, null),
                    new("b", "b", new[] { "root" }, null, 0, null),
                    new("c", "c", new[] { "root" }, null, 0, null),
                    new("d", "d", new[] { "root" }, null, 0, null),
                    new("final", "final", new[] { "a", "b", "c", "d" }, null, 0, null),
                }, 2);
                var active149 = 0;
                var maxActive149 = 0;
                var completed149 = new List<string>();
                var lock149 = new object();
                var runConc149 = await WorkflowRunner.RunAsync(defConc149, "wf-conc", async (node, task, ct) =>
                {
                    var now = Interlocked.Increment(ref active149);
                    lock (lock149) { if (now > maxActive149) maxActive149 = now; }
                    await Task.Delay(60, ct);
                    Interlocked.Decrement(ref active149);
                    lock (lock149) completed149.Add(node.Id);
                    return new WorkflowNodeExecution("ok-" + node.Id, 1);
                }, maxParallel: 2);
                var okConc149 = runConc149.Succeeded && runConc149.Nodes.Count == 6
                    && maxActive149 == 2
                    && completed149[^1] == "final"
                    && runConc149.Nodes.All(n => n.Status == WorkflowNodeStatus.Completed);
                Console.WriteLine($"  依赖顺序/并发上限=2: {(okConc149 ? "OK" : "FAIL")}（实测最大并发 {maxActive149}）");

                // ⑤ 失败传播：bad 失败 → after 跳过，独立分支继续；结果按定义顺序；异常也算失败
                var defFail149 = new WorkflowDefinition("失败传播", "", new List<WorkflowNode>
                {
                    new("bad", "bad", Array.Empty<string>(), null, 0, null),
                    new("after", "after", new[] { "bad" }, null, 0, null),
                    new("other", "other", Array.Empty<string>(), null, 0, null),
                    new("other2", "other2", new[] { "other" }, null, 0, null),
                }, 2);
                var runFail149 = await WorkflowRunner.RunAsync(defFail149, "wf-fail", (node, task, ct) =>
                    Task.FromResult(node.Id == "bad"
                        ? new WorkflowNodeExecution("", 0, "模拟失败")
                        : new WorkflowNodeExecution("ok-" + node.Id, 2)));
                var okFail149 = runFail149.StopReason == "failed"
                    && runFail149.Find("bad")?.Status == WorkflowNodeStatus.Failed
                    && runFail149.Find("bad")?.Error == "模拟失败"
                    && runFail149.Find("after")?.Status == WorkflowNodeStatus.Skipped
                    && runFail149.Find("after")?.Error?.Contains("上游节点未成功", StringComparison.Ordinal) == true
                    && runFail149.Find("other")?.Status == WorkflowNodeStatus.Completed
                    && runFail149.Find("other2")?.Status == WorkflowNodeStatus.Completed
                    && runFail149.Nodes.Select(n => n.Id).SequenceEqual(new[] { "bad", "after", "other", "other2" })
                    && runFail149.Error == "模拟失败";
                var runThrow149 = await WorkflowRunner.RunAsync(
                    new WorkflowDefinition("异常", "", new List<WorkflowNode>
                    {
                        new("x", "x", Array.Empty<string>(), null, 0, null),
                    }, 1), "wf-throw",
                    (WorkflowNode node, string task, CancellationToken ct) => throw new InvalidOperationException("执行器异常"));
                var okThrow149 = runThrow149.StopReason == "failed"
                    && runThrow149.Find("x")?.Status == WorkflowNodeStatus.Failed
                    && runThrow149.Find("x")?.Error == "执行器异常";
                Console.WriteLine($"  失败传播/独立分支/定义顺序: {(okFail149 ? "OK" : "FAIL")}");
                Console.WriteLine($"  执行器异常转节点失败: {(okThrow149 ? "OK" : "FAIL")}");

                // ⑥ 事件序列：run-start 首、run-end 尾、跳过节点只有 node-end（Seq=0）
                var events149 = new List<WorkflowEvent>();
                var defEv149 = new WorkflowDefinition("事件", "", new List<WorkflowNode>
                {
                    new("a", "a", Array.Empty<string>(), null, 0, "P1"),
                    new("b", "b", new[] { "a" }, null, 0, "P2"),
                    new("c", "c", new[] { "b" }, null, 0, "P3"),
                }, 2);
                var runEv149 = await WorkflowRunner.RunAsync(defEv149, "wf-ev", (node, task, ct) =>
                    Task.FromResult(node.Id == "b"
                        ? new WorkflowNodeExecution("", 0, "boom")
                        : new WorkflowNodeExecution("ok", 1)),
                    maxParallel: 2, onEvent: e => { lock (events149) events149.Add(e); });
                var okEvents149 = runEv149.StopReason == "failed"
                    && events149.First().Kind == "run-start" && events149.First().NodeCount == 3
                    && events149.Last().Kind == "run-end" && events149.Last().Outcome == "failed"
                    && events149.Count(e => e.Kind == "node-start") == 2
                    && events149.Where(e => e.Kind == "node-start").Select(e => e.NodeId).SequenceEqual(new[] { "a", "b" })
                    && events149.Count(e => e.Kind == "node-end") == 3
                    && events149.Single(e => e.Kind == "node-end" && e.NodeId == "c").Outcome == "skipped"
                    && events149.Single(e => e.Kind == "node-end" && e.NodeId == "c").Seq == 0
                    && events149.Single(e => e.Kind == "node-end" && e.NodeId == "a").Outcome == "completed"
                    && events149.Single(e => e.Kind == "node-start" && e.NodeId == "a").Phase == "P1";
                Console.WriteLine($"  事件序列/跳过节点 Seq=0: {(okEvents149 ? "OK" : "FAIL")}");

                // ⑦ 取消：未启动节点全部 Cancelled
                using var cts149 = new CancellationTokenSource();
                cts149.Cancel();
                var cancelEvents149 = new List<WorkflowEvent>();
                var runCancel149 = await WorkflowRunner.RunAsync(
                    new WorkflowDefinition("取消", "", new List<WorkflowNode>
                    {
                        new("a", "a", Array.Empty<string>(), null, 0, null),
                        new("b", "b", new[] { "a" }, null, 0, null),
                    }, 2), "wf-cancel",
                    (node, task, ct) => Task.FromResult(new WorkflowNodeExecution("ok", 1)),
                    onEvent: e => { lock (cancelEvents149) cancelEvents149.Add(e); },
                    cancellationToken: cts149.Token);
                var okCancel149 = runCancel149.StopReason == "cancelled"
                    && runCancel149.Nodes.All(n => n.Status == WorkflowNodeStatus.Cancelled)
                    && cancelEvents149.Count(e => e.Kind == "node-end" && e.Outcome == "cancelled") == 2;
                Console.WriteLine($"  取消路径: {(okCancel149 ? "OK" : "FAIL")}");

                // ⑧ WorkflowPlugin：ValidateWorkflow 返回形状 / 构造夹取 / 命名代理解析 / FormatRunResult
                var plugin149 = new WorkflowPlugin(new ToolRegistry(), OfflineChat, () => null);
                var validJson149 = plugin149.ValidateWorkflow("""
                {"name":"演示","maxParallel":3,"nodes":[{"id":"a","task":"t"},{"id":"b","task":"u","dependsOn":["a"]}]}
                """);
                using var vdoc149 = JsonDocument.Parse(validJson149);
                var okValidate149 = vdoc149.RootElement.GetProperty("valid").GetBoolean()
                    && vdoc149.RootElement.GetProperty("name").GetString() == "演示"
                    && vdoc149.RootElement.GetProperty("nodeCount").GetInt32() == 2
                    && vdoc149.RootElement.GetProperty("maxParallel").GetInt32() == 3
                    && vdoc149.RootElement.GetProperty("order").EnumerateArray().Select(x => x.GetString()).SequenceEqual(new[] { "a", "b" })
                    && vdoc149.RootElement.GetProperty("levels").GetArrayLength() == 2;
                var invalidJson149 = plugin149.ValidateWorkflow("""{"nodes":[]}""");
                using var vidoc149 = JsonDocument.Parse(invalidJson149);
                var okValidateInvalid149 = !vidoc149.RootElement.GetProperty("valid").GetBoolean()
                    && vidoc149.RootElement.GetProperty("errors").GetArrayLength() > 0;

                var pluginClamp149 = new WorkflowPlugin(new ToolRegistry(), OfflineChat, () => null,
                    defaultMaxSteps: 999, maxParallel: 99, timeoutSeconds: 1);
                var okPluginClamp149 = pluginClamp149.DefaultMaxSteps == 50
                    && pluginClamp149.MaxParallel == 16 && pluginClamp149.TimeoutSeconds == 10;

                var (defNone149, errNone149) = plugin149.ResolveAgent(null);
                var (defMissing149, errMissing149) = plugin149.ResolveAgent("nope");
                var okResolve149 = defNone149 is null && errNone149 is null
                    && defMissing149 is null && errMissing149 is not null
                    && errMissing149.Contains("nope", StringComparison.Ordinal)
                    && errMissing149.Contains("可用", StringComparison.Ordinal);

                var longOut149 = new string('y', 7000);
                var runFmt149 = new WorkflowRunResult("wf-fmt", "格式", "completed", new List<WorkflowNodeResult>
                {
                    new("a", WorkflowNodeStatus.Completed, longOut149, 3, 12, null),
                    new("b", WorkflowNodeStatus.Completed, "short", 1, 5, null),
                }, 17, null);
                using var fmtDoc149 = JsonDocument.Parse(WorkflowPlugin.FormatRunResult(runFmt149));
                var fmtNodes149 = fmtDoc149.RootElement.GetProperty("nodes");
                var okFmt149 = fmtDoc149.RootElement.GetProperty("status").GetString() == "completed"
                    && fmtDoc149.RootElement.GetProperty("nodeCount").GetInt32() == 2
                    && fmtNodes149[0].GetProperty("outputTruncated").GetBoolean()
                    && fmtNodes149[0].GetProperty("outputLength").GetInt32() == 7000
                    && fmtNodes149[0].GetProperty("output").GetString()!.Length <= 6000
                    && !fmtNodes149[1].GetProperty("outputTruncated").GetBoolean()
                    && fmtNodes149[1].GetProperty("output").GetString() == "short"
                    && fmtNodes149[0].GetProperty("status").GetString() == "completed"
                    && fmtNodes149[0].GetProperty("statusName").GetString() == "完成";
                Console.WriteLine($"  ValidateWorkflow 合法/非法: {(okValidate149 && okValidateInvalid149 ? "OK" : "FAIL")}");
                Console.WriteLine($"  构造夹取/命名代理/FormatRunResult: {(okPluginClamp149 && okResolve149 && okFmt149 ? "OK" : "FAIL")}");

                // ⑨ 会话事件落盘：四种 workflow role + 元数据判定
                var store149 = new SessionStore(temp149);
                store149.AppendWorkflowEvent(7, new WorkflowEvent("run-start", "wf-1", Name: "演示", NodeCount: 2, MaxParallel: 2));
                store149.AppendWorkflowEvent(7, new WorkflowEvent("node-start", "wf-1", Seq: 1, NodeId: "a", Phase: "调研"));
                store149.AppendWorkflowEvent(7, new WorkflowEvent("node-end", "wf-1", Seq: 1, NodeId: "a", Phase: "调研",
                    Outcome: "completed", Steps: 3, DurationMs: 120));
                store149.AppendWorkflowEvent(7, new WorkflowEvent("run-end", "wf-1", Name: "演示", Outcome: "completed", DurationMs: 200));
                var wfFile149 = Directory.GetFiles(temp149, "*.jsonl").Single();
                var wfRoles149 = File.ReadAllLines(wfFile149, Encoding.UTF8)
                    .Select(l => { using var d = JsonDocument.Parse(l); return d.RootElement.GetProperty("role").GetString(); })
                    .ToArray();
                var okStore149 = wfRoles149.SequenceEqual(new[]
                    {
                        "header", "workflow/run-start", "workflow/node-start", "workflow/node-end", "workflow/run-end",
                    })
                    && SessionStore.IsMetadataRole("workflow/run-end")
                    && SessionStore.IsMetadataRole("workflow/node-start")
                    && !SessionStore.IsMetadataRole("workflow/bogus");
                Console.WriteLine($"  会话事件四种 role/元数据判定: {(okStore149 ? "OK" : "FAIL")}");

                // ⑩ 调用行文案
                var callRunWf149 = new FunctionCallContent("run_workflow", "WorkflowPlugin", "w1",
                    new ToolArguments { ["definitionJson"] = """{"name":"审查"}""" });
                var callValWf149 = new FunctionCallContent("validate_workflow", "WorkflowPlugin", "w2",
                    new ToolArguments { ["definitionJson"] = "{}" });
                var okTargets149 = AgentService.FormatCallTarget(callRunWf149) == "运行工作流 “审查”"
                    && AgentService.FormatCallTarget(callValWf149) == "校验工作流";
                Console.WriteLine($"  调用行文案: {(okTargets149 ? "OK" : "FAIL")}");

                var ok149 = okParse149 && okClampMp149 && okInvalid149 && okExpand149 && okTrunc149
                    && okConc149 && okFail149 && okThrow149 && okEvents149 && okCancel149
                    && okValidate149 && okValidateInvalid149 && okPluginClamp149 && okResolve149 && okFmt149
                    && okStore149 && okTargets149;
                Console.WriteLine($"  【测试 3.149】{(ok149 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(temp149, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.150 跨会话引用（SessionReference / SessionPlugin / 无副作用读取）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.150】跨会话引用（@session 解析/预算/不可信块/read_session）");

            var temp150 = Path.Combine(Path.GetTempPath(), "skagent-e2e150-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp150);
            try
            {
                // ① @session 基本解析：替换占位 + 不可信块 + 属性转义
                var loadCount150 = 0;
                SessionReferenceContent? Loader150(string id) => id.ToLowerInvariant() switch
                {
                    "alpha" => new SessionReferenceContent("alpha", "会话<A>\"", "ALPHA-BODY"),
                    "beta" => new SessionReferenceContent("beta", "B 会话", "BETA-BODY"),
                    "gamma" => new SessionReferenceContent("gamma", "", "GAMMA-BODY"),
                    "delta" => new SessionReferenceContent("delta", "D", "DELTA-BODY"),
                    _ => null,
                };
                var ref150 = SessionReference.ExtractAndLoad("看看 @session:alpha 和 @session:beta 怎么做的",
                    id => { loadCount150++; return Loader150(id); });
                var okBasic150 = ref150.Sessions.Count == 2
                    && ref150.Text.Contains("[会话 1：alpha]", StringComparison.Ordinal)
                    && ref150.Text.Contains("[会话 2：beta]", StringComparison.Ordinal)
                    && ref150.Text.Contains("<agent-session id=\"alpha\" title=\"会话&lt;A&gt;&quot;\" untrusted=\"true\">", StringComparison.Ordinal)
                    && ref150.Text.Contains(SessionReference.UntrustedNotice, StringComparison.Ordinal)
                    && ref150.Text.Contains("ALPHA-BODY", StringComparison.Ordinal)
                    && ref150.Text.Contains("BETA-BODY", StringComparison.Ordinal)
                    && loadCount150 == 2
                    && ref150.Warnings.Count == 0;
                Console.WriteLine($"  @session 替换/不可信块/属性转义: {(okBasic150 ? "OK" : "FAIL")}");

                // ② 重复引用：复用编号、只注入一次；邮箱式 a@session:x 不误判
                var refDup150 = SessionReference.ExtractAndLoad("@session:alpha 与 @session:ALPHA 是同一个", Loader150);
                var blockCount150 = refDup150.Text.Split("<agent-session ").Length - 1;
                var okDup150 = refDup150.Sessions.Count == 1
                    && refDup150.Text.Contains("[会话 1：alpha] 与 [会话 1：ALPHA]", StringComparison.Ordinal)
                    && blockCount150 == 1;
                var refEmail150 = SessionReference.ExtractAndLoad("发到 a@session:alpha 看看", Loader150);
                var okEmail150 = refEmail150.Sessions.Count == 0 && refEmail150.Text == "发到 a@session:alpha 看看";
                Console.WriteLine($"  重复引用复用编号/邮箱不误判: {(okDup150 && okEmail150 ? "OK" : "FAIL")}");

                // ③ 单条消息最多 3 个会话：第 4 个忽略并警告
                var refMax150 = SessionReference.ExtractAndLoad(
                    "@session:alpha @session:beta @session:gamma @session:delta", Loader150);
                var okMax150 = refMax150.Sessions.Count == 3
                    && refMax150.Warnings.Any(w => w.Contains("最多引用 3 个会话", StringComparison.Ordinal)
                                                    && w.Contains("delta", StringComparison.Ordinal))
                    && !refMax150.Text.Contains("DELTA-BODY", StringComparison.Ordinal)
                    && refMax150.Text.Contains("[会话 3：gamma]", StringComparison.Ordinal);
                Console.WriteLine($"  单条消息 3 个上限: {(okMax150 ? "OK" : "FAIL")}");

                // ④ 会话不存在：原文不动 + 警告（同一缺失只提示一次）
                var refMissing150 = SessionReference.ExtractAndLoad("@session:nope 和 @session:nope", Loader150);
                var okMissing150 = refMissing150.Sessions.Count == 0
                    && refMissing150.Text == "@session:nope 和 @session:nope"
                    && refMissing150.Warnings.Count == 1
                    && refMissing150.Warnings[0].Contains("会话不存在", StringComparison.Ordinal);
                Console.WriteLine($"  会话不存在保持原文/警告一次: {(okMissing150 ? "OK" : "FAIL")}");

                // ⑤ 截断：单会话上限 + 总预算；Describe 标注已截断
                var refTrunc150 = SessionReference.ExtractAndLoad("@session:alpha @session:beta",
                    id => new SessionReferenceContent(id, "T",
                        id == "alpha" ? new string('z', 10) : new string('z', 20)),
                    maxCharsPerSession: 10, maxTotalChars: 15);
                var okTrunc150 = refTrunc150.Sessions.Count == 2
                    && refTrunc150.Sessions[0].Chars == 10 && !refTrunc150.Sessions[0].Truncated
                    && refTrunc150.Sessions[1].Chars == 5 && refTrunc150.Sessions[1].Truncated
                    && refTrunc150.Text.Contains("已截断：仅包含前 5 字符", StringComparison.Ordinal)
                    && SessionReference.Describe(refTrunc150.Sessions).Contains("已截断", StringComparison.Ordinal);

                // ⑥ 零引用原样返回（loader 不被调用）
                var untouched150 = SessionReference.ExtractAndLoad("普通消息没有引用",
                    _ => throw new InvalidOperationException("不应调用"));
                var okUntouched150 = untouched150.Text == "普通消息没有引用"
                    && untouched150.Sessions.Count == 0 && untouched150.Warnings.Count == 0;
                Console.WriteLine($"  单会话/总预算截断/零引用: {(okTrunc150 && okUntouched150 ? "OK" : "FAIL")}");

                // ⑦ SessionPlugin：返回形状 / maxChars 夹取 / 未找到列清单
                var plugin150 = new SessionPlugin(Loader150, () => new List<SessionStore.SessionInfo>
                {
                    new("s1", "C:\\s1.jsonl", DateTime.Now, 3, "第一个会话"),
                    new("s2", "C:\\s2.jsonl", DateTime.Now, 1, ""),
                });
                var readAlpha150 = plugin150.ReadSession("alpha", maxChars: 100);
                var okRead150 = readAlpha150.Contains("会话 alpha（会话<A>\"）", StringComparison.Ordinal)
                    && readAlpha150.Contains(SessionReference.UntrustedNotice, StringComparison.Ordinal)
                    && readAlpha150.Contains("ALPHA-BODY", StringComparison.Ordinal);

                var longPlugin150 = new SessionPlugin(_ => new SessionReferenceContent("long", "L", new string('q', 600)));
                var readLong150 = longPlugin150.ReadSession("long", maxChars: 1);   // 夹取到 500
                var okClamp150 = readLong150.Contains("已截断：共 600 字符，本次返回前 500 字符", StringComparison.Ordinal);

                var readMissing150 = plugin150.ReadSession("nope");
                var okNotFound150 = readMissing150.Contains("未找到会话: nope", StringComparison.Ordinal)
                    && readMissing150.Contains("- s1（第一个会话）", StringComparison.Ordinal)
                    && readMissing150.Contains("- s2（（无标题））", StringComparison.Ordinal)
                    && readMissing150.Contains("提示：用户也可以在消息里用 @session:<id> 直接引用会话。", StringComparison.Ordinal);

                var readEmpty150 = plugin150.ReadSession("  ");
                var okEmpty150 = readEmpty150.StartsWith("未找到会话: （会话 ID 为空）", StringComparison.Ordinal);
                Console.WriteLine($"  read_session 形状/夹取/未找到清单: {(okRead150 && okClamp150 && okNotFound150 && okEmpty150 ? "OK" : "FAIL")}");

                // ⑧ SessionStore 无副作用读取：读别的会话不污染当前会话标题
                var storeA150 = new SessionStore(temp150);
                storeA150.AppendUser("当前会话的第一条");
                var titleA150 = storeA150.Title;
                var storeB150 = new SessionStore(temp150);
                storeB150.AppendUser("另一个会话的第一条");
                storeB150.AppendAssistant("另一个会话的回答");
                var idB150 = storeB150.SessionId;

                var linesB150 = storeA150.ReadSessionLines(idB150);
                var infoB150 = storeA150.FindSession(idB150);
                var okNoSideEffect150 = titleA150 == "当前会话的第一条"
                    && storeA150.Title == titleA150
                    && linesB150.Count >= 2
                    && infoB150 is not null && infoB150.Id == idB150
                    && infoB150.Summary.Contains("另一个会话的第一条", StringComparison.Ordinal);

                var built150 = AgentService.BuildSessionReference(storeA150, idB150);
                var okBuild150 = built150 is not null
                    && built150.Id == idB150
                    && built150.Title is not null && built150.Title.Contains("另一个会话", StringComparison.Ordinal)
                    && built150.Body.Contains("另一个会话的第一条", StringComparison.Ordinal)
                    && built150.Body.Contains("另一个会话的回答", StringComparison.Ordinal)
                    && AgentService.BuildSessionReference(storeA150, "no-such-session") is null;
                Console.WriteLine($"  SessionStore 无副作用读取/BuildSessionReference: {(okNoSideEffect150 && okBuild150 ? "OK" : "FAIL")}");

                // ⑨ 调用行文案 / 失败判定
                var callRead150 = new FunctionCallContent("read_session", "SessionPlugin", "r150",
                    new ToolArguments { ["sessionId"] = "20261009-092727" });
                var okTarget150 = AgentService.FormatCallTarget(callRead150) == "读取会话 “20261009-092727”";
                var okFail150 = ToolFailure.IsFailure("read_session", "未找到会话: nope\n可用会话…")
                    && ToolFailure.IsFailure("read_session", "读取会话失败: 磁盘错误")
                    && !ToolFailure.IsFailure("read_session", "会话 alpha（标题）\n以下内容来自另一个会话…");
                Console.WriteLine($"  调用行文案/失败判定: {(okTarget150 && okFail150 ? "OK" : "FAIL")}");

                var ok150 = okBasic150 && okDup150 && okEmail150 && okMax150 && okMissing150 && okTrunc150
                    && okUntouched150 && okRead150 && okClamp150 && okNotFound150 && okEmpty150
                    && okNoSideEffect150 && okBuild150 && okTarget150 && okFail150;
                Console.WriteLine($"  【测试 3.150】{(ok150 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(temp150, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.151 终端交互：输入回显 / 排队消息显示 / 推荐文本预填
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.151】终端交互（提交回显/排队消息显示/下边框状态/推荐下一步/输入框清空）");

            // ① InputBuffer.Clear：清空文本、光标与未完成的粘贴缓冲
            var buf151 = new InputBuffer();
            buf151.InsertAtCursor("第一行");
            buf151.BeginPaste();
            buf151.AppendPaste("粘贴中的内容");
            buf151.Clear();
            var okClear151 = buf151.Input == "" && buf151.Cursor == 0 && !buf151.Pasting
                && !buf151.EndPaste(); // 粘贴缓冲也已清空
            Console.WriteLine($"  InputBuffer.Clear: {(okClear151 ? "OK" : "FAIL")}");

            // ② FormatEcho：单行/多行缩进/末尾换行不产生空行（执行中排队消息由栏体内部顶部显示，不再加提示行）
            var echoSingle151 = TerminalUi.FormatEcho("你好");
            var echoMulti151 = TerminalUi.FormatEcho("第一行\r\n第二行\n第三行");
            var okEcho151 = echoSingle151 == "> 你好\n"
                && echoMulti151 == "> 第一行\n  第二行\n  第三行\n"
                && TerminalUi.FormatEcho("a\n") == "> a\n"
                // 上色模式：整条（含续行）包在亮青加粗里，内容与纯文本模式逐字一致
                && TerminalUi.FormatEcho("你好", color: true) == "\x1b[1;96m> 你好\x1b[0m\n"
                && TerminalUi.FormatEcho("第一行\n第二行", color: true)
                    == "\x1b[1;96m> 第一行\x1b[0m\n\x1b[1;96m  第二行\x1b[0m\n";
            Console.WriteLine($"  提交回显: {(okEcho151 ? "OK" : "FAIL")}");

            // ②b FormatQueueOverlay：最多显示最近 3 条、换行压平、按显示宽度裁剪（Claude Code 式灰色小字）
            var queueOverlay151 = TerminalUi.FormatQueueOverlay(new[] { "第一条", "补充\n一句" }, 40);
            var queueMore151 = TerminalUi.FormatQueueOverlay(new[] { "一", "二", "三", "四" }, 40);
            var queueLong151 = TerminalUi.FormatQueueOverlay(new[] { new string('长', 50) }, 20);
            var okQueue151 = queueOverlay151 == "> 第一条\n> 补充 一句"
                && !queueMore151.Contains("> 一", StringComparison.Ordinal)
                && queueMore151.Contains("> 二", StringComparison.Ordinal)
                && queueMore151.Contains("> 四", StringComparison.Ordinal)
                && TerminalUi.DisplayWidth(queueLong151) <= 20
                && TerminalUi.FormatQueueOverlay(Array.Empty<string>(), 40) == "";
            Console.WriteLine($"  排队消息显示: {(okQueue151 ? "OK" : "FAIL")}");

            // ②c ComputeLayoutWithQueue：排队行画在栏体内部顶部（滚动区域之外，Agent 输出滚不到）；
            //    只按实际排队条数预留（q=1 只多 1 行、q=0 不留空行，上下边框不会被撑开）；
            //    q=0 与 ComputeLayout 完全一致；小窗口先压缩排队区、滚动区至少留 1 行
            var (rbq151, qtq151, qrq151, btq151, bbq151) = TerminalUi.ComputeLayoutWithQueue(24, 1, 3);
            var (rbq1_151, qtq1_151, qrq1_151, btq1_151, bbq1_151) = TerminalUi.ComputeLayoutWithQueue(24, 1, 1);
            var (rbq0_151, qtq0_151, qrq0_151, btq0_151, bbq0_151) = TerminalUi.ComputeLayoutWithQueue(24, 1, 0);
            var (rbc151, btc151, bbc151) = TerminalUi.ComputeLayout(24, 1);
            var (rbSmall151, qtSmall151, qrSmall151, btSmall151, bbSmall151) = TerminalUi.ComputeLayoutWithQueue(8, 5, 3);
            var (rbClamp151, _, qrClamp151, _, _) = TerminalUi.ComputeLayoutWithQueue(30, 1, 9);
            var okLayout151 = rbq151 == 18 && qtq151 == 20 && qrq151 == 3 && btq151 == 19 && bbq151 == 24
                && rbq1_151 == 20 && qtq1_151 == 22 && qrq1_151 == 1 && btq1_151 == 21 && bbq1_151 == 24
                && qtq151 > rbq151                            // 排队区在滚动区域下方（栏体内），输出滚动碰不到
                && btq151 + qrq151 + 1 == bbq151 - 1          // 最后一个排队行的下一行是输入行，再下一行是下边框
                && btq1_151 + qrq1_151 + 1 == bbq1_151 - 1
                && btq151 + qrq151 == btq1_151 + qrq1_151     // 输入行位置不随排队条数变化（栏体向上长）
                && rbq0_151 == rbc151 && qtq0_151 == btc151 && qrq0_151 == 0
                && btq0_151 == btc151 && bbq0_151 == bbc151
                && rbSmall151 == 1 && qrSmall151 == 0 && btSmall151 == 2 && bbSmall151 == 8
                && qrClamp151 == 3;
            Console.WriteLine($"  排队区布局: {(okLayout151 ? "OK" : "FAIL")}");

            // ②d 全屏备用屏序列：进入用 ?1049h（无原生回滚/滚动条隐藏）、退出用 ?1049l（恢复原屏）；
            //    备用屏内关闭「滚轮转方向键」（?1007l），退出时恢复（?1007h）
            var okFullscreen151 = TerminalUi.FullscreenEnterSequence.StartsWith("\x1b[?1049h", StringComparison.Ordinal)
                && TerminalUi.FullscreenEnterSequence.Contains("\x1b[H\x1b[2J", StringComparison.Ordinal)
                && TerminalUi.FullscreenEnterSequence.Contains("\x1b[?1007l", StringComparison.Ordinal)
                && TerminalUi.FullscreenExitSequence.EndsWith("\x1b[?1049l", StringComparison.Ordinal)
                && TerminalUi.FullscreenExitSequence.Contains("\x1b[?2004l", StringComparison.Ordinal)
                && TerminalUi.FullscreenExitSequence.Contains("\x1b[?1007h", StringComparison.Ordinal);
            Console.WriteLine($"  全屏备用屏: {(okFullscreen151 ? "OK" : "FAIL")}");

            // ③ BuildBottomBorder：无提示纯边框 / 有提示居中且总宽不变 / 放不下回退 / 过窄
            var borderPlain151 = TerminalUi.BuildBottomBorder(30, null);
            var borderHint151 = TerminalUi.BuildBottomBorder(40, "Ctrl+C 中断");
            var borderPrefill151 = TerminalUi.BuildBottomBorder(40, "Esc 清除，Enter 发送");
            var okBorder151 = borderPlain151 == "└" + new string('─', 28) + "┘"
                && borderHint151.StartsWith("└", StringComparison.Ordinal)
                && borderHint151.EndsWith("┘", StringComparison.Ordinal)
                && borderHint151.Contains(" Ctrl+C 中断 ", StringComparison.Ordinal)
                && TerminalUi.DisplayWidth(borderHint151) == 40
                && TerminalUi.DisplayWidth(borderPrefill151) == 40
                && TerminalUi.BuildBottomBorder(10, "Ctrl+C 中断") == "└" + new string('─', 8) + "┘"
                && TerminalUi.BuildBottomBorder(1, "x") == "";
            Console.WriteLine($"  下边框状态: {(okBorder151 ? "OK" : "FAIL")}");

            // ④ PromptSuggestion：工具归类 + 优先级（先修错 → 清单下一项 → 换方法 → 补验证 → 不推荐）
            var okVerifyTool151 = PromptSuggestion.IsVerificationTool("run_build")
                && PromptSuggestion.IsVerificationTool("BuildPlugin.run_tests")
                && PromptSuggestion.IsVerificationTool("RUN_LINT")
                && !PromptSuggestion.IsVerificationTool("run_command")
                && !PromptSuggestion.IsVerificationTool(null);
            var sFailVerify151 = PromptSuggestion.Build(new PromptSuggestionContext
            {
                HadToolCalls = true, VerificationFailed = true, FailedVerificationTool = "run_tests",
                ChangedFiles = ["A.cs", "B.cs"],
            });
            var sFail151 = PromptSuggestion.Build(new PromptSuggestionContext
            {
                HadToolCalls = true, LastCallFailed = true, LastFailedTool = "read_file",
            });
            var sChanged151 = PromptSuggestion.Build(new PromptSuggestionContext
            {
                HadToolCalls = true, ChangedFiles = ["src/b.cs"],
            });
            // 改完且验证通过、清单也做完了 → 没有值得推荐的事，不预填任何东西
            var sVerified151 = PromptSuggestion.Build(new PromptSuggestionContext
            {
                HadToolCalls = true, Verified = true, ChangedFiles = ["a.cs"],
            });
            var sNoChange151 = PromptSuggestion.Build(new PromptSuggestionContext { HadToolCalls = true });
            var sChat151 = PromptSuggestion.Build(new PromptSuggestionContext());
            var okSuggestion151 = okVerifyTool151
                && sFailVerify151 is not null && sFailVerify151.Contains("测试") && sFailVerify151.Contains("A.cs")
                && sFail151 is not null && sFail151.Contains("read_file") && sFail151.Contains("换一种可行的方法")
                && sChanged151 is not null && sChanged151.Contains("运行构建和测试") && sChanged151.Contains("b.cs")
                && sVerified151 is null && sNoChange151 is null && sChat151 is null;
            Console.WriteLine($"  推荐下一步: {(okSuggestion151 ? "OK" : "FAIL")}");

            var okTerminal151 = okClear151 && okEcho151 && okQueue151 && okLayout151 && okFullscreen151 && okBorder151 && okSuggestion151;
            Console.WriteLine($"  【测试 3.151】{(okTerminal151 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.152 执行中用户消息：可注入判定 / 命令屏障 / 通道取用
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.152】执行中用户消息（可注入判定/命令屏障/通道取用）");

            // ① IsInjectable：普通消息/多行可注入；斜杠命令、! Shell、后台通知、空白不可
            var okInject152 = MidTurnInput.IsInjectable("帮我改成蓝色")
                && MidTurnInput.IsInjectable("  先看下 README")
                && MidTurnInput.IsInjectable("第一行\n第二行")
                && !MidTurnInput.IsInjectable("/exit")
                && !MidTurnInput.IsInjectable("  /model gpt")
                && !MidTurnInput.IsInjectable("!dir")
                && !MidTurnInput.IsInjectable("   ")
                && !MidTurnInput.IsInjectable(null)
                && !MidTurnInput.IsInjectable(JobNotifications.Prefix + " PID 1 已完成");
            Console.WriteLine($"  可注入判定: {(okInject152 ? "OK" : "FAIL")}");

            // ② TryTake：按序取普通消息；队首是命令/通知时返回 null 且不消费（留给主循环按原语义处理）
            var ch152 = System.Threading.Channels.Channel.CreateUnbounded<string>();
            var okEmpty152 = MidTurnInput.TryTake(ch152.Reader) is null;
            ch152.Writer.TryWrite("第一条");
            ch152.Writer.TryWrite("第二条");
            var take152A = MidTurnInput.TryTake(ch152.Reader);
            var take152B = MidTurnInput.TryTake(ch152.Reader);
            var take152C = MidTurnInput.TryTake(ch152.Reader);
            var okOrder152 = take152A == "第一条" && take152B == "第二条" && take152C is null;
            ch152.Writer.TryWrite("/exit");
            ch152.Writer.TryWrite("第三条");
            var barrier152 = MidTurnInput.TryTake(ch152.Reader);
            var okBarrier152 = barrier152 is null
                && ch152.Reader.TryRead(out var head152) && head152 == "/exit"
                && ch152.Reader.TryRead(out var tail152) && tail152 == "第三条";
            Console.WriteLine($"  通道取用: {(okEmpty152 && okOrder152 && okBarrier152 ? "OK" : "FAIL")}");

            // ②b HasPending：只看不取——排队有普通消息时为 true，命令/通知在**队首**时为 false
            //      （与 TryTake 同一道屏障：命令要先由主循环自己处理），且调用后消息必须原样留在通道里
            var ch152b = System.Threading.Channels.Channel.CreateUnbounded<string>();
            var okPeekEmpty152 = !MidTurnInput.HasPending(ch152b.Reader);
            ch152b.Writer.TryWrite("/exit");
            var okPeekCmd152 = !MidTurnInput.HasPending(ch152b.Reader);
            var okPeekKeeps152 = ch152b.Reader.TryRead(out var head152b) && head152b == "/exit";
            ch152b.Writer.TryWrite("帮我改个颜色");
            var okPeekMsg152 = MidTurnInput.HasPending(ch152b.Reader)
                && ch152b.Reader.TryRead(out var tail152b) && tail152b == "帮我改个颜色";
            Console.WriteLine($"  排队消息只窥不取: {(okPeekEmpty152 && okPeekCmd152 && okPeekMsg152 && okPeekKeeps152 ? "OK" : "FAIL")}");

            // ③ 排队消息回显复用 FormatEcho（提示行已移除，改由输入栏内部顶部灰色排队区展示）
            var echoQueued152 = TerminalUi.FormatEcho("补充一句");
            var okEchoQueued152 = echoQueued152 == "> 补充一句\n";

            var okMidTurn152 = okInject152 && okEmpty152 && okOrder152 && okBarrier152
                && okPeekEmpty152 && okPeekCmd152 && okPeekMsg152 && okPeekKeeps152 && okEchoQueued152;
            Console.WriteLine($"  【测试 3.152】{(okMidTurn152 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.153 应用内回滚（ANSI 解析 / 翻页位置 / SGR 鼠标滚轮）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.153】应用内回滚（ANSI 解析/翻页位置/SGR 鼠标滚轮）");

            // ① SGR 颜色保留、其它 ANSI（OSC 窗口标题 / 光标移动 / 清行）剥离；宽度不把转义算进去
            var sbAnsi153 = new ScrollbackBuffer();
            sbAnsi153.Append("\x1b[31m红色\x1b[0m");
            var okAnsi153 = sbAnsi153.CurrentLine == "\x1b[31m红色\x1b[0m"
                && ScrollbackBuffer.WidthOf(sbAnsi153.CurrentLine) == 4;
            sbAnsi153.Append("\x1b]0;窗口标题\x07"); // 注意：\x 最多吃 4 位十六进制，后面的 abc 必须分开写
            sbAnsi153.Append("abc");
            okAnsi153 = okAnsi153 && sbAnsi153.CurrentLine == "\x1b[31m红色\x1b[0mabc";
            sbAnsi153.Append("\x1b[2K\x1b[1;1H!");
            okAnsi153 = okAnsi153 && sbAnsi153.CurrentLine == "\x1b[31m红色\x1b[0mabc!";
            okAnsi153 = okAnsi153 && sbAnsi153.CurrentDisplayWidth == 8
                && ScrollbackBuffer.WidthOf(sbAnsi153.CurrentLine) == 8
                && ScrollbackBuffer.AnsiSequenceLength("\x1b[31m", 0) == 5;
            Console.WriteLine($"  SGR 保留/控制序列剥离: {(okAnsi153 ? "OK" : "FAIL")}");

            // ② 换行语义：\r\n 只算一次换行；单独 \r 表示回到行首重写（进度行动画）；\b 删字符；\t 展开 4 空格
            var sbCr153 = new ScrollbackBuffer();
            sbCr153.Append("进度 10%");
            sbCr153.Append("\r进度 20%\n");
            sbCr153.Append("a\r\nb\r\n");
            var rowsCr153 = sbCr153.BuildRows(80);
            var okCr153 = sbCr153.LineCount == 3
                && rowsCr153.Count == 4
                && rowsCr153[0] == "进度 20%" && rowsCr153[1] == "a" && rowsCr153[2] == "b" && rowsCr153[3] == "";
            var sbEdit153 = new ScrollbackBuffer();
            sbEdit153.Append("abc\b\b\tX");
            var okEdit153 = sbEdit153.CurrentLine == "a    X";
            Console.WriteLine($"  换行/回车覆盖/退格/制表符: {(okCr153 && okEdit153 ? "OK" : "FAIL")}");

            // ③ 按窗口宽度折行（CJK 按 2 列）；当前未提交行始终包含（即使为空）
            var sbWrap153 = new ScrollbackBuffer();
            sbWrap153.Append("中文中文ab\n");
            var rowsWrap153 = sbWrap153.BuildRows(4);
            var okWrap153 = rowsWrap153.Count == 4
                && rowsWrap153[0] == "中文" && rowsWrap153[1] == "中文"
                && rowsWrap153[2] == "ab" && rowsWrap153[3] == "";
            Console.WriteLine($"  折行与当前行: {(okWrap153 ? "OK" : "FAIL")}");

            // ③-2 带颜色的折行：每个可视行自带颜色前缀与 reset，任意一页单独重绘都不丢色/不串色
            var sbWrapAnsi153 = new ScrollbackBuffer();
            sbWrapAnsi153.Append("\x1b[31m中文中文\x1b[0m\n");
            var rowsWrapAnsi153 = sbWrapAnsi153.BuildRows(4);
            var okWrapAnsi153 = rowsWrapAnsi153.Count == 3
                && rowsWrapAnsi153[0] == "\x1b[31m中文\x1b[0m"
                && rowsWrapAnsi153[1] == "\x1b[31m中文\x1b[0m"
                && rowsWrapAnsi153[2] == "";

            // ③-3 \r 覆盖时旧行的颜色一并作废；\r 与文本之间新设置的 SGR 要带进新行
            var sbCrColor153 = new ScrollbackBuffer();
            sbCrColor153.Append("\x1b[31m旧\x1b[0m\r\x1b[32m新\x1b[0m");
            var okCrColor153 = sbCrColor153.CurrentLine == "\x1b[32m新\x1b[0m"
                && ScrollbackBuffer.WidthOf(sbCrColor153.CurrentLine) == 2;

            // ③-4 超长行截断不切断 ANSI 序列，保留开头颜色
            var sbLong153 = new ScrollbackBuffer();
            sbLong153.Append("\x1b[31m" + new string('a', ScrollbackBuffer.MaxLineLength + 100) + "\x1b[0m\n");
            var rowsLong153 = sbLong153.BuildRows(100_000);
            var okLong153 = rowsLong153.Count == 2
                && rowsLong153[0].StartsWith("\x1b[31m", StringComparison.Ordinal)
                && rowsLong153[0].Contains("超长行已截断", StringComparison.Ordinal);
            Console.WriteLine($"  带色折行/回车覆盖/超长截断: {(okWrapAnsi153 && okCrColor153 && okLong153 ? "OK" : "FAIL")}");

            // ④ 行数上限：超出丢弃最旧的；Clear 后只剩当前空行
            var sbCap153 = new ScrollbackBuffer(3);
            sbCap153.Append("1\n2\n3\n4\n5\n");
            var rowsCap153 = sbCap153.BuildRows(80);
            var okCap153 = sbCap153.LineCount == 3
                && rowsCap153.Count == 4
                && rowsCap153[0] == "3" && rowsCap153[1] == "4" && rowsCap153[2] == "5" && rowsCap153[3] == "";
            sbCap153.Clear();
            var rowsCleared153 = sbCap153.BuildRows(80);
            var okClear153 = sbCap153.LineCount == 0 && sbCap153.CurrentLine == ""
                && rowsCleared153.Count == 1 && rowsCleared153[0] == "";
            Console.WriteLine($"  行数上限/清空: {(okCap153 && okClear153 ? "OK" : "FAIL")}");

            // ⑤ NextScrollTop：-1=实时视图；内容不足一屏保持实时；从实时往上翻以「最新页」为起点；
            //    向下翻到最底自动回实时；超出范围夹取
            var okScrollPos153 = TerminalUi.NextScrollTop(-1, -3, 100, 10) == 87
                && TerminalUi.NextScrollTop(5, -3, 100, 10) == 2
                && TerminalUi.NextScrollTop(2, -10, 100, 10) == 0
                && TerminalUi.NextScrollTop(88, 3, 100, 10) == -1
                && TerminalUi.NextScrollTop(-1, -3, 5, 10) == -1
                && TerminalUi.NextScrollTop(-1, -3, 10, 10) == -1;
            Console.WriteLine($"  翻页位置: {(okScrollPos153 ? "OK" : "FAIL")}");

            // ⑥ SGR 鼠标序列解析：滚轮 64(上)/65(下)，坐标;非鼠标序列一律 false
            var okMouse153 = TerminalUi.TryParseSgrMouse("[<64;10;5M", out var b64_153, out var c64_153, out var r64_153)
                && b64_153 == 64 && c64_153 == 10 && r64_153 == 5
                && TerminalUi.TryParseSgrMouse("[<65;1;2M", out var b65_153, out _, out _) && b65_153 == 65
                && TerminalUi.TryParseSgrMouse("[<0;3;4M", out var b0_153, out _, out _) && b0_153 == 0
                && TerminalUi.TryParseSgrMouse("[<64;10;5m", out _, out _, out _)
                && !TerminalUi.TryParseSgrMouse("[A", out _, out _, out _)
                && !TerminalUi.TryParseSgrMouse("[<64;x;5M", out _, out _, out _)
                && !TerminalUi.TryParseSgrMouse(null, out _, out _, out _);
            Console.WriteLine($"  SGR 鼠标解析: {(okMouse153 ? "OK" : "FAIL")}");

            // ⑦ 下边框提示与光标列还原：CJK/正好写满/超出折行。
            //    提示里只能有 ASCII 或 TerminalUi.IsWide 认可的双宽字符——·（U+00B7）这类
            //    East-Asian Ambiguous 字符在中文 Windows 终端按双列渲染，会让整行超宽、在末行
            //    折行时把整屏顶上去（用户实测滚动时出现三份「PgUp/PgDn」提示）。
            static bool WidthAccounted153(string s)
            {
                foreach (var ch in s)
                    if (ch >= 0x80 && !TerminalUi.IsWide(ch)) return false;
                return true;
            }
            var okHint153 = TerminalUi.BuildScrollHint(false) == "PgUp/PgDn 翻页，Esc 回到最新"
                && TerminalUi.BuildScrollHint(true).Contains("有新输出", StringComparison.Ordinal)
                && WidthAccounted153(TerminalUi.BuildScrollHint(false))
                && WidthAccounted153(TerminalUi.BuildScrollHint(true))
                && TerminalUi.DisplayWidth(TerminalUi.BuildBottomBorder(80, TerminalUi.BuildScrollHint(false))) == 80
                && TerminalUi.WrapOff == "\x1b[?7l" && TerminalUi.WrapOn == "\x1b[?7h";
            var okCol153 = TerminalUi.ScrollCursorColumn(0, 80) == 0
                && TerminalUi.ScrollCursorColumn(5, 80) == 5
                && TerminalUi.ScrollCursorColumn(79, 80) == 79
                && TerminalUi.ScrollCursorColumn(80, 80) == 79
                && TerminalUi.ScrollCursorColumn(81, 80) == 1
                && TerminalUi.ScrollCursorColumn(3, 1) == 0;
            Console.WriteLine($"  提示文案/光标列: {(okHint153 && okCol153 ? "OK" : "FAIL")}");

            // ⑧ 鼠标上报序列：进入备用屏后开启（1000h+1006h），退出时关闭（1000l+1006l）
            var okMouseSeq153 = TerminalUi.MouseEnableSequence.Contains("?1000h", StringComparison.Ordinal)
                && TerminalUi.MouseEnableSequence.Contains("?1006h", StringComparison.Ordinal)
                && TerminalUi.MouseDisableSequence.Contains("?1000l", StringComparison.Ordinal)
                && TerminalUi.MouseDisableSequence.Contains("?1006l", StringComparison.Ordinal)
                && TerminalUi.FullscreenExitSequence.Contains("?1000l", StringComparison.Ordinal)
                && TerminalUi.FullscreenExitSequence.Contains("?1006l", StringComparison.Ordinal);
            Console.WriteLine($"  鼠标上报序列: {(okMouseSeq153 ? "OK" : "FAIL")}");

            var okScrollback153 = okAnsi153 && okCr153 && okEdit153 && okWrap153 && okCap153 && okClear153
                && okWrapAnsi153 && okCrColor153 && okLong153
                && okScrollPos153 && okMouse153 && okHint153 && okCol153 && okMouseSeq153;
            Console.WriteLine($"  【测试 3.153】{(okScrollback153 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.154 推荐下一步：上下文点名 / 文件清单压缩 / 同状态轮换
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.154】推荐下一步（上下文点名/文件清单压缩/同状态轮换/空场景）");

            // ① 同一份「改完但没验证」的事实，三种说法轮换；点出具体文件名并折叠多余文件
            var files154 = new[]
            {
                "SKAgent/Core/AgentService.cs", "SKAgent/Core/PromptSuggestion.cs",
                "SKAgent/Program.cs", "SKAgent/README.md",
            };
            var ctxUnverified154 = new PromptSuggestionContext { HadToolCalls = true, ChangedFiles = files154 };
            var v0_154 = PromptSuggestion.Build(ctxUnverified154);
            var v1_154 = PromptSuggestion.Build(ctxUnverified154 with { Variation = 1 });
            var v2_154 = PromptSuggestion.Build(ctxUnverified154 with { Variation = 2 });
            var v3_154 = PromptSuggestion.Build(ctxUnverified154 with { Variation = 3 });
            var okRotate154 = v0_154 is not null && v1_154 is not null && v2_154 is not null
                && v0_154 != v1_154 && v1_154 != v2_154 && v0_154 != v2_154
                && v0_154 == v3_154;
            var okNames154 = v0_154 is not null
                && v0_154.Contains("AgentService.cs", StringComparison.Ordinal)
                && v0_154.Contains("PromptSuggestion.cs", StringComparison.Ordinal)
                && v0_154.Contains("等 4 个文件", StringComparison.Ordinal)
                && v1_154 is not null && v1_154.Contains("4 个文件", StringComparison.Ordinal)
                && v0_154.Length < 120 && !v0_154.Contains('\n') && !v1_154.Contains('\n') && !v2_154!.Contains('\n');
            Console.WriteLine($"  同状态轮换与点名: {(okRotate154 && okNames154 ? "OK" : "FAIL")}");

            // ② 改文件未验证：三套说法都点名文件
            var ctxOne154 = new PromptSuggestionContext
            {
                HadToolCalls = true, ChangedFiles = ["templates/EmployeeFiles.html"],
            };
            var u0_154 = PromptSuggestion.Build(ctxOne154);
            var u1_154 = PromptSuggestion.Build(ctxOne154 with { Variation = 1 });
            var u2_154 = PromptSuggestion.Build(ctxOne154 with { Variation = 2 });
            var okUnverified154 = u0_154 is not null && u1_154 is not null && u2_154 is not null
                && u0_154 != u1_154 && u1_154 != u2_154
                && u0_154.Contains("运行构建和测试", StringComparison.Ordinal)
                && u0_154.Contains("EmployeeFiles.html", StringComparison.Ordinal)
                && u2_154.Contains("run_build", StringComparison.Ordinal);
            Console.WriteLine($"  未验证提示: {(okUnverified154 ? "OK" : "FAIL")}");

            // ③ 验证失败 / 最后一步失败：按失败工具给具体文案，不泛泛而谈
            var vfail154 = PromptSuggestion.Build(new PromptSuggestionContext
            {
                HadToolCalls = true, VerificationFailed = true, FailedVerificationTool = "BuildPlugin.run_build",
                ChangedFiles = ["src/A.cs", "src/B.cs"],
            });
            var fail154 = PromptSuggestion.Build(new PromptSuggestionContext
            {
                HadToolCalls = true, LastCallFailed = true, LastFailedTool = "FileSystemPlugin.read_file",
            });
            var okFail154 = vfail154 is not null && vfail154.Contains("构建", StringComparison.Ordinal)
                && vfail154.Contains("A.cs", StringComparison.Ordinal)
                && fail154 is not null && fail154.Contains("read_file", StringComparison.Ordinal)
                && fail154.Contains("换一种可行的方法", StringComparison.Ordinal);
            Console.WriteLine($"  失败场景提示: {(okFail154 ? "OK" : "FAIL")}");

            // ④ 不同目录同名文件退回相对路径；负数轮换序号安全；只读/闲聊不推荐
            var dup154 = PromptSuggestion.Build(new PromptSuggestionContext
            {
                HadToolCalls = true, ChangedFiles = ["src/a/x.cs", "src/b/x.cs", "src/c/y.cs"],
            });
            var neg154 = PromptSuggestion.Build(ctxOne154 with { Variation = -1 });
            var readOnly154 = PromptSuggestion.Build(new PromptSuggestionContext { HadToolCalls = true });
            var chat154 = PromptSuggestion.Build(new PromptSuggestionContext());
            var okEdge154 = dup154 is not null
                && dup154.Contains("src/a/x.cs", StringComparison.Ordinal)
                && dup154.Contains("等 3 个文件", StringComparison.Ordinal)
                && neg154 is not null && neg154 == u2_154
                && readOnly154 is null && chat154 is null;
            Console.WriteLine($"  文件折叠与空场景: {(okEdge154 ? "OK" : "FAIL")}");

            // ⑤ 失败账本：同一工具先失败、后来重试成功 → 失败标记撤销；
            //    先把红修掉再全绿收尾（本次会话的真实形态）→ 不再提那条早已被绕过的失败
            var retryLedger154 = new TurnToolLedger();
            retryLedger154.Record("BuildPlugin.run_tests", failed: true, verification: true, verified: false, wrote: false);
            var failedOnce154 = retryLedger154.VerificationFailed;
            // 重试时插件名前缀/大小写可能不同，账本必须按工具名不区分大小写覆盖
            retryLedger154.Record("buildplugin.run_tests", failed: false, verification: true, verified: true, wrote: false);
            var afterRetry154 = PromptSuggestion.Build(new PromptSuggestionContext
            {
                HadToolCalls = true,
                VerificationFailed = retryLedger154.VerificationFailed,
                Verified = retryLedger154.HasVerified,
                ChangedFiles = ["src/A.cs"],
                LastCallFailed = retryLedger154.LastCallFailed,
            });

            var mixedLedger154 = new TurnToolLedger();
            mixedLedger154.Record("FileSystemPlugin.read_file", failed: true, verification: false, verified: false, wrote: false);
            mixedLedger154.Record("FileSystemPlugin.grep", failed: false, verification: false, verified: false, wrote: false);
            var mixed154 = mixedLedger154.UnresolvedFailures;

            var okLedger154 = failedOnce154
                && !retryLedger154.VerificationFailed && retryLedger154.HasVerified
                && afterRetry154 is null
                && mixed154.Count == 1 && mixed154[0].Tool == "FileSystemPlugin.read_file";
            Console.WriteLine($"  失败后重试成功: {(okLedger154 ? "OK" : "FAIL")}");

            var okSuggestion154 = okRotate154 && okNames154 && okUnverified154 && okFail154 && okEdge154 && okLedger154;
            Console.WriteLine($"  【测试 3.154】{(okSuggestion154 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.155 复制滚动历史与鼠标上报（/copy · /mouse）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.155】复制滚动历史与鼠标上报（/copy · /mouse）");

            // ① GetRecentText：ANSI 全剥离、逻辑行不按窗口宽度折行、只留最后 N 行、\r 覆盖按最终文本算
            var sbCopy155 = new ScrollbackBuffer();
            sbCopy155.Append("\x1b[31m红色\x1b[0m 第一行\n");
            sbCopy155.Append("第二行\x1b[2K\x1b[1;1H\n");
            sbCopy155.Append("进度 10%");
            sbCopy155.Append("\r进度 20%");
            var allText155 = sbCopy155.GetRecentText();
            var okHistory155 = allText155 == "红色 第一行\n第二行\n进度 20%"
                && sbCopy155.TotalLineCount == 3
                && sbCopy155.GetRecentText(2) == "第二行\n进度 20%"
                && sbCopy155.GetRecentText(1) == "进度 20%"
                && sbCopy155.GetRecentText(10) == allText155;
            Console.WriteLine($"  滚动历史纯文本导出: {(okHistory155 ? "OK" : "FAIL")}");

            // ② 空白未提交行不输出；空缓冲返回空串、行数为 0
            var sbBlank155 = new ScrollbackBuffer();
            sbBlank155.Append("一行\n");
            var okBlank155 = sbBlank155.GetRecentText() == "一行"
                && sbBlank155.TotalLineCount == 1
                && new ScrollbackBuffer().GetRecentText() == ""
                && new ScrollbackBuffer().TotalLineCount == 0;
            Console.WriteLine($"  空行与空缓冲: {(okBlank155 ? "OK" : "FAIL")}");

            // ③ StripAnsi：CSI / OSC / 纯文本与 null 都安全
            // 注意：\x 最多吃 4 位十六进制，BEL 后面的 B 必须用字符串拼接，不能写成 \x07B
            var okStrip155 = ScrollbackBuffer.StripAnsi("\x1b[31mA\x1b[0m\x1b]0;标题\x07" + "B") == "AB"
                && ScrollbackBuffer.StripAnsi(null) == ""
                && ScrollbackBuffer.StripAnsi("") == ""
                && ScrollbackBuffer.StripAnsi("纯文本") == "纯文本";
            Console.WriteLine($"  StripAnsi: {(okStrip155 ? "OK" : "FAIL")}");

            // ④ 剪贴板写入候选：macOS=pbcopy；Linux=wl-copy→xclip（stdin 喂文本）
            var macWrite155 = ClipboardText.WriteProvidersFor(true);
            var linuxWrite155 = ClipboardText.WriteProvidersFor(false);
            var okProviders155 = macWrite155.Count == 1 && macWrite155[0].FileName == "pbcopy"
                && linuxWrite155.Count == 2 && linuxWrite155[0].FileName == "wl-copy"
                && linuxWrite155[1].FileName == "xclip"
                && linuxWrite155[1].Args.SequenceEqual(new[] { "-selection", "clipboard" })
                && linuxWrite155.All(p => !p.OutputIsBase64);
            Console.WriteLine($"  剪贴板写入候选: {(okProviders155 ? "OK" : "FAIL")}");

            // ⑤ 空文本直接失败、不碰系统剪贴板（避免测试环境写入）；写入上限不低于读取上限
            var emptyWrite155 = ClipboardText.TryWrite(null);
            var blankWrite155 = ClipboardText.TryWrite("");
            var okEmptyWrite155 = !emptyWrite155.Success && !blankWrite155.Success
                && emptyWrite155.Message.Contains("没有可复制", StringComparison.Ordinal)
                && ClipboardText.MaxWriteChars >= ClipboardText.MaxChars;
            Console.WriteLine($"  空文本写入拒绝: {(okEmptyWrite155 ? "OK" : "FAIL")}");

            // ⑥ /copy、/mouse 已进命令候选清单（输入 /cop、/mou 能提示）
            var copyMatches155 = InputBuffer.MatchCommands("/cop");
            var mouseMatches155 = InputBuffer.MatchCommands("/mou");
            var okCommands155 = copyMatches155.Any(c => c.Command == "/copy")
                && mouseMatches155.Any(c => c.Command == "/mouse")
                && InputBuffer.CommandDefinitions.Any(c => c.Command == "/copy")
                && InputBuffer.CommandDefinitions.Any(c => c.Command == "/mouse");
            Console.WriteLine($"  命令候选登记: {(okCommands155 ? "OK" : "FAIL")}");

            var okCopy155 = okHistory155 && okBlank155 && okStrip155 && okProviders155 && okEmptyWrite155 && okCommands155;
            Console.WriteLine($"  【测试 3.155】{(okCopy155 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.156 实时事件流（AgentEventHub · 方案 A）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.156】实时事件流（AgentEventHub · 方案 A）");

            // ① 同步订阅：按发布顺序立即回调，字段原样透传（At 可显式覆盖）
            var hub156 = new AgentEventHub();
            var seen156 = new List<AgentEvent>();
            using var sub156 = hub156.Subscribe(seen156.Add, "collector");
            var at156 = new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.FromHours(8));
            hub156.Publish(new TurnStartedEvent(7, "m1"));
            hub156.Publish(new UserMessageEvent(7, "你好", false));
            hub156.Publish(new StepStartedEvent(7, 1));
            hub156.Publish(new ModelRequestStartedEvent(7, 1, 1, "m1", 12, 3456, 4096, true));
            hub156.Publish(new AssistantDeltaEvent("你"));
            hub156.Publish(new AssistantMessageEvent("你好", true));
            hub156.Publish(new ToolStartedEvent("call_1", "write_file", "写 a.txt",
                new Dictionary<string, object?> { ["path"] = "a.txt" }));
            hub156.Publish(new ToolFinishedEvent("call_1", "write_file", false, "已写入"));
            hub156.Publish(new ModelRequestFinishedEvent(7, 1, 1, "ok", 123, 2, 1));
            hub156.Publish(new StepFinishedEvent(7, 1, 1));
            hub156.Publish(new NoticeEvent(AgentNoticeLevel.Warning, "注意"));
            hub156.Publish(new TurnFinishedEvent(7, "ok", 2, 1));
            hub156.Publish(new NoticeEvent(AgentNoticeLevel.Info, "带时间") { At = at156 });

            var e156 = seen156;
            var okSync156 = e156.Count == 13
                && e156.All(e => e.At != default)
                && e156[0] is TurnStartedEvent { Turn: 7, Model: "m1" }
                && e156[1] is UserMessageEvent { Turn: 7, Text: "你好", Injected: false }
                && e156[2] is StepStartedEvent { Turn: 7, Step: 1 }
                && e156[3] is ModelRequestStartedEvent
                {
                    Turn: 7, Step: 1, Attempt: 1, Model: "m1",
                    Messages: 12, EstimatedTokens: 3456, MaxTokens: 4096, Streaming: true,
                }
                && e156[4] is AssistantDeltaEvent { Text: "你" }
                && e156[5] is AssistantMessageEvent { Text: "你好", Partial: true }
                && e156[6] is ToolStartedEvent toolStart156
                && toolStart156.CallId == "call_1" && toolStart156.Tool == "write_file"
                && toolStart156.Target == "写 a.txt"
                && toolStart156.Arguments is { Count: 1 }
                && Equals(toolStart156.Arguments["path"], "a.txt")
                && e156[7] is ToolFinishedEvent { CallId: "call_1", Tool: "write_file", IsError: false, Content: "已写入" }
                && e156[8] is ModelRequestFinishedEvent
                {
                    Turn: 7, Step: 1, Attempt: 1, Outcome: "ok",
                    LatencyMs: 123, ContentChars: 2, ToolCalls: 1, Error: null,
                }
                && e156[9] is StepFinishedEvent { Turn: 7, Step: 1, ToolCalls: 1 }
                && e156[10] is NoticeEvent { Level: AgentNoticeLevel.Warning, Text: "注意" }
                && e156[11] is TurnFinishedEvent { Turn: 7, Outcome: "ok", ReplyChars: 2, Steps: 1 }
                && e156[12] is NoticeEvent { Level: AgentNoticeLevel.Info, Text: "带时间" } stamped156
                && stamped156.At == at156
                && hub156.HasSubscribers;
            Console.WriteLine($"  同步订阅顺序与字段: {(okSync156 ? "OK" : "FAIL")}");

            // ② Kind 字符串与会话事件脊柱同名（日志/过滤的稳定标识）
            var kinds156 = e156.Select(e => e.Kind).ToArray();
            var expectedKinds156 = new[]
            {
                "turn/start", "user/message", "step/start", "request/start", "assistant/delta",
                "assistant/message", "tool/start", "tool/end", "request/end", "step/end", "notice",
                "turn/end", "notice",
            };
            var okKinds156 = kinds156.SequenceEqual(expectedKinds156);
            Console.WriteLine($"  Kind 标识: {(okKinds156 ? "OK" : "FAIL")}");

            // ③ 频道订阅：同一序列、Complete 后自然结束、之后的发布被忽略
            var hubCh156 = new AgentEventHub();
            var reader156 = hubCh156.SubscribeChannel("remote", capacity: 16);
            hubCh156.Publish(new TurnStartedEvent(1, "m1"));
            hubCh156.Publish(new AssistantDeltaEvent("你"));
            hubCh156.Publish(new TurnFinishedEvent(1, "ok", 1, 0));
            var chSeen156 = new List<AgentEvent>();
            while (reader156.TryRead(out var chEvt156)) chSeen156.Add(chEvt156);
            var okChannel156 = chSeen156.Count == 3
                && chSeen156[0] is TurnStartedEvent { Turn: 1 }
                && chSeen156[1] is AssistantDeltaEvent { Text: "你" }
                && chSeen156[2] is TurnFinishedEvent { Outcome: "ok" }
                && !reader156.Completion.IsCompleted;
            hubCh156.Complete();
            hubCh156.Publish(new AssistantDeltaEvent("迟到"));
            var okComplete156 = hubCh156.IsCompleted
                && reader156.Completion.IsCompleted
                && hubCh156.SubscriberCount == 0
                && !reader156.TryRead(out _);
            Console.WriteLine($"  频道订阅与 Complete: {(okChannel156 && okComplete156 ? "OK" : "FAIL")}");

            // ④ 慢消费者：缓冲满时丢最旧（不阻塞 Agent）
            var hubDrop156 = new AgentEventHub();
            var dropReader156 = hubDrop156.SubscribeChannel("slow", capacity: 2);
            hubDrop156.Publish(new AssistantDeltaEvent("1"));
            hubDrop156.Publish(new AssistantDeltaEvent("2"));
            hubDrop156.Publish(new AssistantDeltaEvent("3"));
            var dropped156 = new List<string>();
            while (dropReader156.TryRead(out var dropEvt156))
                dropped156.Add(((AssistantDeltaEvent)dropEvt156).Text);
            var okDrop156 = dropped156.SequenceEqual(["2", "3"]);
            hubDrop156.Complete();
            Console.WriteLine($"  慢消费者丢最旧: {(okDrop156 ? "OK" : "FAIL")}");

            // ⑤ 订阅者异常隔离：只记录 LastSubscriberError，不影响其它订阅者与发布方
            var hubEx156 = new AgentEventHub();
            var good156 = new List<AgentEvent>();
            using var badSub156 = hubEx156.Subscribe(_ => throw new InvalidOperationException("订阅者炸了"), "bad");
            using var goodSub156 = hubEx156.Subscribe(good156.Add, "good");
            hubEx156.Publish(new AssistantDeltaEvent("A"));
            hubEx156.Publish(new AssistantDeltaEvent("B"));
            var okIsolation156 = good156.Count == 2
                && hubEx156.LastSubscriberError is { } err156
                && err156.Contains("bad") && err156.Contains("订阅者炸了");
            Console.WriteLine($"  订阅者异常隔离: {(okIsolation156 ? "OK" : "FAIL")}");

            // ⑥ 退订：Dispose 幂等、之后不再接收
            var hubUnsub156 = new AgentEventHub();
            var gotUnsub156 = new List<AgentEvent>();
            var onceSub156 = hubUnsub156.Subscribe(gotUnsub156.Add, "once");
            hubUnsub156.Publish(new NoticeEvent(AgentNoticeLevel.Info, "1"));
            onceSub156.Dispose();
            onceSub156.Dispose();
            var subscribersAfter156 = hubUnsub156.SubscriberCount;
            hubUnsub156.Publish(new NoticeEvent(AgentNoticeLevel.Info, "2"));
            var okUnsub156 = gotUnsub156.Count == 1
                && gotUnsub156[0] is NoticeEvent { Text: "1" }
                && subscribersAfter156 == 0
                && !hubUnsub156.HasSubscribers;
            Console.WriteLine($"  退订与幂等: {(okUnsub156 ? "OK" : "FAIL")}");

            // ⑦ AgentService 暴露同一个事件总线；默认频道容量 4096
            var eventsProp156 = typeof(AgentService).GetProperty("Events", BindingFlags.Public | BindingFlags.Instance);
            var okService156 = eventsProp156 is not null
                && eventsProp156.PropertyType == typeof(AgentEventHub)
                && eventsProp156.GetGetMethod() is not null
                && AgentEventHub.DefaultChannelCapacity == 4096;
            Console.WriteLine($"  服务暴露事件总线: {(okService156 ? "OK" : "FAIL")}");

            // ⑧ StreamJsonWriter 纯数据重载与 FunctionCallContent 重载输出逐字节一致
            var swLegacy156 = new StringWriter();
            var legacyWriter156 = new StreamJsonWriter(swLegacy156);
            var call156 = new FunctionCallContent("write_file", "FileSystemPlugin", "call_9",
                new ToolArguments { ["path"] = "a.txt" });
            legacyWriter156.ToolUse(call156);
            legacyWriter156.ToolResult(call156, "已写入", false);

            var swPlain156 = new StringWriter();
            var plainWriter156 = new StreamJsonWriter(swPlain156);
            plainWriter156.ToolUse("call_9", "write_file", new Dictionary<string, object?> { ["path"] = "a.txt" });
            plainWriter156.ToolResult("call_9", "write_file", "已写入", false);

            var swNull156 = new StringWriter();
            new StreamJsonWriter(swNull156).ToolUse("c2", "read_file", null);
            var okWriter156 = swLegacy156.ToString() == swPlain156.ToString()
                && swPlain156.ToString().Contains("\"tool_use\"")
                && swPlain156.ToString().Contains("\"tool_result\"")
                && swNull156.ToString().Contains("\"input\":{}");
            Console.WriteLine($"  纯数据重载等价: {(okWriter156 ? "OK" : "FAIL")}");

            // ⑨ 模拟 stream-json 宿主：只消费三类事件即可还原 NDJSON（最终 assistant 由收尾统一补）
            var hubHost156 = new AgentEventHub();
            var swHost156 = new StringWriter();
            var hostWriter156 = new StreamJsonWriter(swHost156);
            hostWriter156.Init("s1", "m1", "E:/work");
            using var hostSub156 = hubHost156.Subscribe(evt =>
            {
                switch (evt)
                {
                    case AssistantDeltaEvent d: hostWriter156.TextDelta(d.Text); break;
                    case ToolStartedEvent ts: hostWriter156.ToolUse(ts.CallId, ts.Tool, ts.Arguments); break;
                    case ToolFinishedEvent tf: hostWriter156.ToolResult(tf.CallId, tf.Tool, tf.Content, tf.IsError); break;
                }
            }, "stream-json");
            hubHost156.Publish(new AssistantDeltaEvent("你"));
            hubHost156.Publish(new ToolStartedEvent("c1", "write_file", "写 a.txt",
                new Dictionary<string, object?> { ["path"] = "a.txt" }));
            hubHost156.Publish(new ToolFinishedEvent("c1", "write_file", false, "ok"));
            hubHost156.Publish(new AssistantMessageEvent("你好", false));
            hostWriter156.Result("你好", "s1", "m1", TokenUsage.Zero, null, isError: false);

            var hostTypes156 = swHost156.ToString()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l =>
                {
                    using var doc = JsonDocument.Parse(l.TrimEnd('\r'));
                    return doc.RootElement.GetProperty("type").GetString();
                })
                .ToArray();
            var okHost156 = hostTypes156.SequenceEqual(["system", "stream_event", "assistant", "user", "result"]);
            Console.WriteLine($"  stream-json 宿主只订阅事件: {(okHost156 ? "OK" : "FAIL")}");

            var okEvents156 = okSync156 && okKinds156 && okChannel156 && okComplete156 && okDrop156
                && okIsolation156 && okUnsub156 && okService156 && okWriter156 && okHost156;
            Console.WriteLine($"  【测试 3.156】{(okEvents156 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.157 鼠标拖选复制（可视行映射 / 列转字符 / 选区提取 / 高亮 / 提示 / 鼠标序列）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.157】鼠标拖选复制");

            // ① BuildRowsWithLines：同一逻辑行折出的可视行共享 LineIndex，提取选区时才能拼回原文
            var selBuf157 = new ScrollbackBuffer(100);
            selBuf157.Append("abcdef\nxy\n");
            var selRows157 = selBuf157.BuildRowsWithLines(3);
            var okRows157 = selRows157.Count == 4
                && selRows157[0].Text == "abc" && selRows157[0].LineIndex == 0
                && selRows157[1].Text == "def" && selRows157[1].LineIndex == 0
                && selRows157[2].Text == "xy" && selRows157[2].LineIndex == 1
                && selRows157[3].Text == "" && selRows157[3].LineIndex == 2;
            Console.WriteLine($"  可视行与逻辑行映射: {(okRows157 ? "OK" : "FAIL")}");

            // ② 显示列 → 字符下标：[startCol,endCol] 两端都包含，CJK 占 2 列，交叠即整体选中，反向自动交换
            var okCol157 = TerminalUi.ColumnToCharRange("abcdef", 1, 3) == (1, 4)
                && TerminalUi.ColumnToCharRange("中文ab", 0, 1) == (0, 1)
                && TerminalUi.ColumnToCharRange("中文ab", 2, 3) == (1, 2)
                && TerminalUi.ColumnToCharRange("中文ab", 1, 2) == (0, 2)
                && TerminalUi.ColumnToCharRange("abcdef", 3, 1) == (1, 4)
                && TerminalUi.ColumnToCharRange("", 0, 3) == (0, 0);
            Console.WriteLine($"  显示列转字符范围: {(okCol157 ? "OK" : "FAIL")}");

            // ③ 选区文本提取：折行不插换行、不同逻辑行插 \n、反向拖选也能取对
            var selVisual157 = new List<ScrollbackBuffer.VisualRow>
            {
                new("abc", 0), new("def", 0), new("xy", 1), new("", 2),
            };
            var okExtract157 =
                TerminalUi.ExtractSelectionText(selVisual157, 0, 1, 1, 1) == "bcde"
                && TerminalUi.ExtractSelectionText(selVisual157, 0, 0, 2, 0) == "abcdef\nx"
                && TerminalUi.ExtractSelectionText(selVisual157, 2, 1, 0, 1) == "bcdef\nxy"
                && TerminalUi.ExtractSelectionText(selVisual157, 3, 0, 3, 0) == ""
                && TerminalUi.ExtractSelectionText([], 0, 0, 0, 0) == "";
            Console.WriteLine($"  选区文本提取: {(okExtract157 ? "OK" : "FAIL")}");

            // ④ 下边框提示：只用 ASCII/双宽字符（· … 这类歧义宽度会把末行顶到折行，出现重复提示）
            static bool WidthAccounted157(string s)
            {
                foreach (var ch in s)
                    if (ch >= 0x80 && !TerminalUi.IsWide(ch)) return false;
                return true;
            }
            var okHint157 = TerminalUi.BuildSelectionHint(true, null).Contains("松开鼠标复制", StringComparison.Ordinal)
                && TerminalUi.BuildSelectionHint(false, "已复制 5 字符") == "已复制 5 字符"
                && TerminalUi.BuildSelectionHint(false, null) == "已选中文本，Esc 取消"
                && WidthAccounted157(TerminalUi.BuildSelectionHint(true, null))
                && WidthAccounted157(TerminalUi.BuildSelectionHint(false, null))
                && TerminalUi.DisplayWidth(TerminalUi.BuildBottomBorder(80, TerminalUi.BuildSelectionHint(true, null))) == 80;
            Console.WriteLine($"  选区提示文案: {(okHint157 ? "OK" : "FAIL")}");

            // ⑤ 反显高亮：不改文字内容、保留颜色序列、正确开关反显
            var hl157 = TerminalUi.HighlightSelection("abcd", 1, 2);
            var hlAnsi157 = TerminalUi.HighlightSelection("\x1b[31mabcd\x1b[0m", 1, 2);
            var okHighlight157 = ScrollbackBuffer.StripAnsi(hl157) == "abcd"
                && hl157.Contains("\x1b[7m", StringComparison.Ordinal)
                && hl157.Contains("\x1b[27m", StringComparison.Ordinal)
                && hl157.StartsWith("a", StringComparison.Ordinal)
                && ScrollbackBuffer.StripAnsi(hlAnsi157) == "abcd"
                && hlAnsi157.Contains("\x1b[31m", StringComparison.Ordinal)
                && hlAnsi157.Contains("\x1b[7m", StringComparison.Ordinal)
                && TerminalUi.HighlightSelection("abcd", 5, 9) == "abcd"
                && TerminalUi.HighlightSelection(null, 0, 1) == "";
            Console.WriteLine($"  反显高亮保留颜色: {(okHighlight157 ? "OK" : "FAIL")}");

            // ⑥ 鼠标上报序列：?1002（按住移动事件）是拖选的关键，进出备用屏都要带上
            var okMouseSeq157 = TerminalUi.MouseEnableSequence.Contains("?1002h", StringComparison.Ordinal)
                && TerminalUi.MouseDisableSequence.Contains("?1002l", StringComparison.Ordinal)
                && TerminalUi.FullscreenExitSequence.Contains("?1002l", StringComparison.Ordinal)
                && TerminalUi.MouseEnableSequence.IndexOf("?1000h", StringComparison.Ordinal)
                    < TerminalUi.MouseEnableSequence.IndexOf("?1002h", StringComparison.Ordinal);
            var okMouseParse157 = TerminalUi.TryParseSgrMouse("[<32;5;3M", out var btn157, out var col157, out var row157)
                && btn157 == 32 && col157 == 5 && row157 == 3
                && !TerminalUi.IsRightClickPasteEvent("[<32;5;3M")   // 左键按住拖动
                && TerminalUi.IsRightClickPasteEvent("[<2;5;3M")     // 右键按下
                && !TerminalUi.IsRightClickPasteEvent("[<2;5;3m")    // 右键松开
                && !TerminalUi.IsRightClickPasteEvent("[<64;5;3M");  // 滚轮
            Console.WriteLine($"  鼠标序列与拖选事件: {(okMouseSeq157 && okMouseParse157 ? "OK" : "FAIL")}");

            // ⑦ 右键粘贴判定：有选区（或正在拖选）时右键只取消选区、不粘贴，避免刚复制的内容被灌进输入框
            var okRightPaste157 = TerminalUi.ShouldPasteOnRightClick(selecting: false, hasSelection: false)
                && !TerminalUi.ShouldPasteOnRightClick(selecting: true, hasSelection: false)
                && !TerminalUi.ShouldPasteOnRightClick(selecting: false, hasSelection: true)
                && !TerminalUi.ShouldPasteOnRightClick(selecting: true, hasSelection: true);
            Console.WriteLine($"  右键有选区不粘贴: {(okRightPaste157 ? "OK" : "FAIL")}");

            var okSel157 = okRows157 && okCol157 && okExtract157 && okHint157 && okHighlight157
                && okMouseSeq157 && okMouseParse157 && okRightPaste157;
            Console.WriteLine($"  【测试 3.157】{(okSel157 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.158 模型网关请求标识（User-Agent 改写为项目名 SKAgent）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.158】模型网关请求标识");

            // ① User-Agent 结构：SKAgent/<版本>（运行时信息），不含 Semantic-Kernel
            var ua158 = ProductInfoHandler.FormatUserAgent("0.7.0", ".NET 10.0.12; Microsoft Windows 10.0.17763");
            var okFormat158 = ua158 == "SKAgent/0.7.0 (.NET 10.0.12; Microsoft Windows 10.0.17763)"
                && ua158.StartsWith("SKAgent/", StringComparison.Ordinal)
                && !ua158.Contains("Semantic", StringComparison.OrdinalIgnoreCase);
            Console.WriteLine($"  User-Agent 格式: {(okFormat158 ? "OK" : "FAIL")}");

            // ② 改写请求头：User-Agent 换成项目标识（不再有 SK 连接器的痕迹）
            using var req158 = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/v1/chat/completions");
            req158.Headers.TryAddWithoutValidation("User-Agent", "SomeOtherClient/2.10.0 (.NET 10.0.12; Microsoft Windows 10.0.17763)");
            ProductInfoHandler.ApplyProductHeaders(req158);
            var rewritten158 = req158.Headers.UserAgent.ToString();
            var okApply158 = rewritten158.StartsWith("SKAgent/", StringComparison.Ordinal)
                && !rewritten158.Contains("Semantic", StringComparison.OrdinalIgnoreCase);
            Console.WriteLine($"  改写请求头: {(okApply158 ? "OK" : "FAIL")}");

            // ③ 版本取程序集版本（非空，且与 --version 同源）
            var version158 = CliOptions.ShortVersion();
            var okVersion158 = !string.IsNullOrWhiteSpace(version158) && version158 != "unknown"
                && ProductInfoHandler.FormatUserAgent(version158, "x").StartsWith($"SKAgent/{version158} ", StringComparison.Ordinal);
            Console.WriteLine($"  版本号来源: {(okVersion158 ? "OK" : "FAIL")}");

            var okUa158 = okFormat158 && okApply158 && okVersion158;
            Console.WriteLine($"  【测试 3.158】{(okUa158 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.159 轮末推荐幽灵提示 + 退出续聊提示 + 续聊复盘渲染
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.159】推荐文本幽灵提示与续聊提示");

            // ① 规范化：空/空白 → ""，CRLF/CR 统一为 \n，尾部空白裁掉
            var okNorm159 = TerminalUi.NormalizePrefillText(null) == ""
                && TerminalUi.NormalizePrefillText("   \r\n ") == ""
                && TerminalUi.NormalizePrefillText("a\r\nb\rc") == "a\nb\nc"
                && TerminalUi.NormalizePrefillText("  hello  ") == "  hello";
            Console.WriteLine($"  推荐文本规范化: {(okNorm159 ? "OK" : "FAIL")}");

            // ② 显示条件：仅「已激活 + 输入为空 + 提示非空」时显示
            var okShow159 = TerminalUi.ShouldShowPrefill(true, "", "建议")
                && !TerminalUi.ShouldShowPrefill(false, "", "建议")
                && !TerminalUi.ShouldShowPrefill(true, "x", "建议")
                && !TerminalUi.ShouldShowPrefill(true, "", "");
            Console.WriteLine($"  幽灵提示显示条件: {(okShow159 ? "OK" : "FAIL")}");

            // ③ 渲染：首字符反显 + 其余灰色；ANSI 剥离后与原文本一致，超宽按显示宽度裁剪
            var ghost159 = TerminalUi.FormatPrefillGhost("建议文本", 80);
            var okGhost159 = ghost159.StartsWith("\x1b[7m建\x1b[27m", StringComparison.Ordinal)
                && ghost159.Contains("\x1b[90m", StringComparison.Ordinal)
                && ghost159.EndsWith("\x1b[0m", StringComparison.Ordinal)
                && ScrollbackBuffer.StripAnsi(ghost159) == "建议文本"
                && TerminalUi.FormatPrefillGhost("", 80) == ""
                && ScrollbackBuffer.StripAnsi(TerminalUi.FormatPrefillGhost("abcdef", 3)) == "abc";
            Console.WriteLine($"  幽灵提示渲染: {(okGhost159 ? "OK" : "FAIL")}");

            // ④ 退出续聊提示：有会话 ID 时给 --resume 命令，空白/空 ID 返回空串
            var hint159 = AgentService.FormatResumeHint("20261031-120000");
            var okHint159 = hint159.Contains("--resume 20261031-120000", StringComparison.Ordinal)
                && AgentService.FormatResumeHint("  ") == ""
                && AgentService.FormatResumeHint(null) == "";
            Console.WriteLine($"  退出续聊提示: {(okHint159 ? "OK" : "FAIL")}");

            // ⑤ 续聊复盘：默认纯文本保持逐字不变；渲染模式把 Markdown 表格画成真表格并给前缀上色
            var md159 = "{\"role\":\"assistant\",\"content\":\"| 名称 | 数量 |\\n|---|---|\\n| A | 1 |\"}";
            var plain159 = AgentService.FormatResumedEntries(new[] { md159 }, 10, out _);
            var rendered159 = AgentService.FormatResumedEntries(
                new[] { md159 }, 10, out _, renderMarkdown: true, maxWidth: 80);
            var user159 = AgentService.FormatResumedEntries(
                new[] { "{\"role\":\"user\",\"content\":\"你好\"}" }, 10, out _);
            var okResume159 = plain159.Count == 1
                && plain159[0].StartsWith("  助手> | 名称 | 数量 |", StringComparison.Ordinal)
                && !plain159[0].Contains('┌')
                && rendered159.Count == 1
                && rendered159[0].Contains('┌')
                && rendered159[0].Contains("\x1b[32m助手>\x1b[0m", StringComparison.Ordinal)
                && ScrollbackBuffer.StripAnsi(rendered159[0]).Contains("名称", StringComparison.Ordinal)
                && user159.Count == 1 && user159[0] == "  你> 你好";
            Console.WriteLine($"  续聊复盘渲染: {(okResume159 ? "OK" : "FAIL")}");

            var okPrefill159 = okNorm159 && okShow159 && okGhost159 && okHint159 && okResume159;
            Console.WriteLine($"  【测试 3.159】{(okPrefill159 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.160 输入框下方信息行（本轮 token / 步数 / 缓存命中 / 提示）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.160】输入框下方信息行");

            // ① 紧凑数字：千分位缩写边界（999 / 1.2k / 12k / 999k / 1.0M / 12M）
            var okCount160 = InfoBarFormatter.FormatCount(-5) == "0"
                && InfoBarFormatter.FormatCount(0) == "0"
                && InfoBarFormatter.FormatCount(999) == "999"
                && InfoBarFormatter.FormatCount(1000) == "1.0k"
                && InfoBarFormatter.FormatCount(1234) == "1.2k"
                && InfoBarFormatter.FormatCount(9949) == "9.9k"
                && InfoBarFormatter.FormatCount(9950) == "10k"
                && InfoBarFormatter.FormatCount(999_499) == "999k"
                && InfoBarFormatter.FormatCount(999_500) == "1.0M"
                && InfoBarFormatter.FormatCount(1_000_000) == "1.0M"
                && InfoBarFormatter.FormatCount(12_345_678) == "12M";
            Console.WriteLine($"  紧凑数字: {(okCount160 ? "OK" : "FAIL")}");

            // ② 缓存命中率：四舍五入、无输入 token 为 null、异常比例夹取
            var okCache160 = InfoBarFormatter.CachePercent(new TokenUsage(1000, 100, 250, 0, 1)) == 25
                && InfoBarFormatter.CachePercent(new TokenUsage(0, 0, 0, 0, 0)) is null
                && InfoBarFormatter.CachePercent(new TokenUsage(100, 10, 200, 0, 1)) == 100;
            Console.WriteLine($"  缓存命中率: {(okCache160 ? "OK" : "FAIL")}");

            // ③ 宽窗口：全部分段 + 右侧提示右对齐（整行最多占 width-1 列）
            var data160 = new InfoBarFormatter.Data(
                new TokenUsage(1000, 500, 250, 0, 2),
                new TokenUsage(5000, 2000, 1000, 0, 5),
                Steps: 3, MaxSteps: 150, VerifySteps: 1, MaxVerifySteps: 30);
            var wide160 = InfoBarFormatter.Build(data160, 100, "Ctrl+C 中断");
            var okWide160 = wide160.Stats == "本轮 1.5k tokens | 步数 3/150 | 验证 1/30 | 缓存命中 25% | 会话 7.0k tokens"
                && wide160.Hint == "Ctrl+C 中断"
                && wide160.Gap.Length == 13
                && wide160.Text.EndsWith("Ctrl+C 中断", StringComparison.Ordinal)
                && wide160.HintStart == wide160.Stats.Length + 13
                && TerminalUi.DisplayWidth(wide160.Text) == 99;
            Console.WriteLine($"  宽窗口右对齐: {(okWide160 ? "OK" : "FAIL")}");

            // ④ 窄窗口按优先级丢弃：先会话 → 缓存 → 验证 → 步数，提示始终保留
            var w80 = InfoBarFormatter.Build(data160, 80, "Ctrl+C 中断");
            var w40 = InfoBarFormatter.Build(data160, 40, "Ctrl+C 中断");
            var w20 = InfoBarFormatter.Build(data160, 20, "Ctrl+C 中断");
            var w10 = InfoBarFormatter.Build(data160, 10, "Ctrl+C 中断");
            var okNarrow160 = !w80.Stats.Contains("会话", StringComparison.Ordinal)
                && w80.Stats.Contains("缓存命中", StringComparison.Ordinal)
                && TerminalUi.DisplayWidth(w80.Text) <= 79
                && w40.Stats == "本轮 1.5k tokens"
                && w40.Hint == "Ctrl+C 中断"
                && w20.Stats == "" && w20.Hint == "Ctrl+C 中断" && w20.Gap.Length == 8
                && w10.Hint == "Ctrl+C 中" && TerminalUi.DisplayWidth(w10.Text) == 9;
            Console.WriteLine($"  窄窗口优先级: {(okNarrow160 ? "OK" : "FAIL")}");

            // ⑤ 无提示 / 无数据 / 步数显示条件 / 会话去重 / 缓存回退
            var noHint160 = InfoBarFormatter.Build(data160, 80, null);
            var empty160 = InfoBarFormatter.Build(new InfoBarFormatter.Data(TokenUsage.Zero, TokenUsage.Zero, 0, 0), 80, null);
            var firstReq160 = InfoBarFormatter.Build(
                new InfoBarFormatter.Data(new TokenUsage(100, 10, 0, 0, 1), new TokenUsage(100, 10, 0, 0, 1), 0, 150), 200, null);
            var sessionOnly160 = InfoBarFormatter.Build(
                new InfoBarFormatter.Data(TokenUsage.Zero, new TokenUsage(1000, 100, 500, 0, 2), 0, 150), 200, null);
            var okRules160 = noHint160.Stats.Contains("会话", StringComparison.Ordinal) && !noHint160.HasHint
                && empty160.Text == ""
                && firstReq160.Stats.Contains("步数 0/150", StringComparison.Ordinal)
                && !firstReq160.Stats.Contains("会话", StringComparison.Ordinal)
                && sessionOnly160.Stats.Contains("缓存命中 50%", StringComparison.Ordinal)
                && sessionOnly160.Stats.Contains("会话 1.1k tokens", StringComparison.Ordinal);
            Console.WriteLine($"  分段显示规则: {(okRules160 ? "OK" : "FAIL")}");

            // ⑥ 布局：信息行在输入框与终端底部之间上下居中（1 行上留白 + 1 行信息 + 1 行下留白）；
            //    infoRows=0 保持旧布局
            var l160a = TerminalUi.ComputeLayoutWithQueue(24, 1, 0, 1);
            var l160b = TerminalUi.ComputeLayoutWithQueue(8, 5, 3, 1);
            var l160c = TerminalUi.ComputeLayoutWithQueue(24, 1, 3, 1);
            var l160d = TerminalUi.ComputeLayoutWithQueue(24, 1, 3, 0);
            var l160e = TerminalUi.ComputeLayoutWithQueue(24, 1, 0, 5);
            var l160f = TerminalUi.ComputeLayoutWithQueue(24, 1, 0, 3);
            var okLayout160 = l160a == (20, 21, 0, 21, 23)
                && l160b == (1, 2, 0, 2, 7)
                && l160c == (17, 19, 3, 18, 23)
                && l160d == (18, 20, 3, 19, 24)
                && l160e == (18, 19, 0, 19, 21)
                && l160f == (18, 19, 0, 19, 21)
                && TerminalUi.ComputeInfoRow(24, 3) == 23
                && TerminalUi.ComputeInfoRow(24, 1) == 24
                && TerminalUi.ComputeInfoRow(24, 0) == 0
                && TerminalUi.ComputeInfoRow(24, 5) == 23;
            Console.WriteLine($"  信息行布局: {(okLayout160 ? "OK" : "FAIL")}");

            var okInfo160 = okCount160 && okCache160 && okWide160 && okNarrow160 && okRules160 && okLayout160;
            Console.WriteLine($"  【测试 3.160】{(okInfo160 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.161 终端标题与状态行左对齐（ASCII 2 列前缀）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.161】终端标题与状态行左对齐");

            // ① 标题规范化：空白折叠 / 控制字符剥除（防 OSC 注入）/ 空值回落
            var okTitleNorm = TerminalUi.NormalizeTitle(null) == "SKAgent"
                && TerminalUi.NormalizeTitle("") == "SKAgent"
                && TerminalUi.NormalizeTitle("   ") == "SKAgent"
                && TerminalUi.NormalizeTitle("  读取文件\n并执行\t任务  ") == "读取文件 并执行 任务"
                && TerminalUi.NormalizeTitle("任务\x1b]0;evil\x07标题") == "任务]0;evil标题";
            Console.WriteLine($"  标题规范化: {(okTitleNorm ? "OK" : "FAIL")}");

            // ② 标题按显示宽度截断：中文按 2 列、预留 1 列给省略号；未超宽原样返回
            var zhTitle = new string('任', 30); // 60 列
            var ascii40 = new string('a', 40);
            var ascii41 = new string('a', 41);
            var okTitleCut = TerminalUi.NormalizeTitle(ascii40) == ascii40
                && TerminalUi.DisplayWidth(TerminalUi.NormalizeTitle(zhTitle)) == TerminalUi.TitleMaxWidth - 1
                && TerminalUi.NormalizeTitle(zhTitle).EndsWith("…", StringComparison.Ordinal)
                && TerminalUi.NormalizeTitle(ascii41) == new string('a', 39) + "…"
                && TerminalUi.NormalizeTitle("abcdef", 4) == "abc…";
            Console.WriteLine($"  标题截断: {(okTitleCut ? "OK" : "FAIL")}");

            // ③ 所有任务状态行从第 0 列起排，前缀固定 2 个显示列（纯 ASCII，终端字体不影响对齐）
            var startLine = AgentService.FormatToolStart("读取文件", "\"a.txt\"");
            var doneLine = AgentService.CompletionLine("读取文件", TimeSpan.Zero, false, null);
            var failLine = AgentService.CompletionLine("read_file", TimeSpan.Zero, true, "文件不存在: a.txt");
            var noticeLine = ToolResultBudget.ConsoleLine(1234);
            var budgetLine = StepBudget.ConsoleLine(150, 76);
            var truncLine = OutputTruncation.ContinueNotice("length", 1, 2);
            var okAlign = startLine == "O 读取文件 \"a.txt\""
                && doneLine == "V 读取文件"
                && failLine == "X read_file 失败: 文件不存在: a.txt"
                && noticeLine.StartsWith("~ ", StringComparison.Ordinal)
                && budgetLine.StartsWith("! ", StringComparison.Ordinal)
                && truncLine.StartsWith("! ", StringComparison.Ordinal)
                && TerminalUi.DisplayWidth(startLine[..2]) == 2
                && TerminalUi.DisplayWidth(doneLine[..2]) == 2
                && TerminalUi.DisplayWidth(failLine[..2]) == 2
                && TerminalUi.DisplayWidth(noticeLine[..2]) == 2
                && TerminalUi.DisplayWidth(budgetLine[..2]) == 2
                && TerminalUi.DisplayWidth(truncLine[..2]) == 2
                && startLine == startLine.TrimStart() && doneLine == doneLine.TrimStart()
                && failLine == failLine.TrimStart() && noticeLine == noticeLine.TrimStart()
                && budgetLine == budgetLine.TrimStart() && truncLine == truncLine.TrimStart();
            Console.WriteLine($"  状态行左对齐: {(okAlign ? "OK" : "FAIL")}");

            var okTitle161 = okTitleNorm && okTitleCut && okAlign;
            Console.WriteLine($"  【测试 3.161】{(okTitle161 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.162 /bypass 会话内跳过权限检查
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.162】/bypass 会话内跳过权限检查");

            // ① 参数解析：空 = 切换；on/off 与同义词；status 与非法值只展示状态
            var okBypassParse = AgentService.ParseBypassArgument("", false) == true
                && AgentService.ParseBypassArgument("", true) == false
                && AgentService.ParseBypassArgument("  ON ", false) == true
                && AgentService.ParseBypassArgument("enable", false) == true
                && AgentService.ParseBypassArgument("True", false) == true
                && AgentService.ParseBypassArgument("1", false) == true
                && AgentService.ParseBypassArgument("OFF", true) == false
                && AgentService.ParseBypassArgument("disable", true) == false
                && AgentService.ParseBypassArgument("false", true) == false
                && AgentService.ParseBypassArgument("0", true) == false
                && AgentService.ParseBypassArgument("status", false) is null
                && AgentService.ParseBypassArgument("status", true) is null
                && AgentService.ParseBypassArgument("yolo", false) is null;
            Console.WriteLine($"  参数解析: {(okBypassParse ? "OK" : "FAIL")}");

            // ② 策略闸门：开启后白名单/黑名单/只读/计划模式/参数级规则全部放行
            var bypassPolicy = new ToolPolicy(["read_file"], ["run_command(rm:*)", "delete_file"], readOnlyMode: true)
            {
                PlanMode = true,
            };
            var blockedBefore = bypassPolicy.IsAllowed("read_file", out _)
                && !bypassPolicy.IsAllowed("write_file", out _)
                && !bypassPolicy.IsAllowed("delete_file", out _)
                && !bypassPolicy.IsAllowed("run_command", "rm -rf /", out _);
            bypassPolicy.BypassPermissions = true;
            var okBypassPolicy = blockedBefore
                && !bypassPolicy.IsRestricted
                && bypassPolicy.IsAllowed("write_file", out _)
                && bypassPolicy.IsAllowed("delete_file", out _)
                && bypassPolicy.IsAllowed("run_command", "rm -rf /", out _)
                && bypassPolicy.Describe().Contains("跳过权限检查", StringComparison.Ordinal);
            Console.WriteLine($"  策略闸门: {(okBypassPolicy ? "OK" : "FAIL")}");

            // ③ 命令已登记：候选清单可补全，且与启动参数共用同一开关语义
            var okBypassRegistered = InputBuffer.CommandDefinitions.Any(c => c.Command == "/bypass")
                && InputBuffer.MatchCommands("/by").Any(c => c.Command == "/bypass");
            var dangerSettings = new AgentSettings
            {
                ApprovalMode = "deny",
                ApproveFileChanges = true,
                ReadOnlyMode = true,
                AllowedTools = ["read_file"],
                DeniedTools = ["run_command"],
            };
            CliOptions.Parse(["-p", "x", "--dangerously-skip-permissions"]).Apply(dangerSettings);
            var startupPolicy = new ToolPolicy(dangerSettings.AllowedTools, dangerSettings.DeniedTools, dangerSettings.ReadOnlyMode);
            startupPolicy.BypassPermissions = true; // ApplyStartupPermissionMode 的等价效果
            var okBypassStartup = dangerSettings.ApprovalMode == "auto"
                && startupPolicy.IsAllowed("run_command", "rm -rf /", out _);
            Console.WriteLine($"  命令登记: {(okBypassRegistered ? "OK" : "FAIL")}");
            Console.WriteLine($"  启动等价: {(okBypassStartup ? "OK" : "FAIL")}");

            var okBypass162 = okBypassParse && okBypassPolicy && okBypassRegistered && okBypassStartup;
            Console.WriteLine($"  【测试 3.162】{(okBypass162 ? "全部 OK" : "存在失败项")}\n");

            // -----------------------------------------------------------------
            // 3.163 外部工具登记漂移体检（/doctor + list_tools.health + entry 现场派生）
            // -----------------------------------------------------------------
            Console.WriteLine("【测试 3.163】外部工具登记漂移体检");
            var healthRoot = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_ToolsHealth");
            if (Directory.Exists(healthRoot))
                Directory.Delete(healthRoot, recursive: true);
            Directory.CreateDirectory(Path.Combine(healthRoot, "healthy"));
            Directory.CreateDirectory(Path.Combine(healthRoot, "orphan"));      // 目录存在但未登记
            Directory.CreateDirectory(Path.Combine(healthRoot, "badentry"));    // 登记了但入口不存在
            Directory.CreateDirectory(Path.Combine(healthRoot, "autoentry"));   // 未写 entry，靠现场探测
            File.WriteAllText(Path.Combine(healthRoot, "healthy", "healthy.cmd"), "@echo off\r\necho HEALTHY\r\n");
            File.WriteAllText(Path.Combine(healthRoot, "autoentry", "auto.cmd"), "@echo off\r\necho AUTOOK\r\n");

            var healthManifest = new ToolRegistryPlugin.ToolManifest
            {
                Tools =
                [
                    new ToolRegistryPlugin.ToolEntry { Name = "healthy", Entry = "healthy/healthy.cmd", Description = "正常工具" },
                    new ToolRegistryPlugin.ToolEntry { Name = "gone", Entry = "gone/gone.cmd", Description = "目录已删除" },
                    new ToolRegistryPlugin.ToolEntry { Name = "badentry", Entry = "badentry/nope.exe", Description = "入口写错" },
                    new ToolRegistryPlugin.ToolEntry { Name = "autoentry", Description = "未写入口，现场探测" },
                ],
            };
            File.WriteAllText(Path.Combine(healthRoot, "tools.json"), JsonSerializer.Serialize(healthManifest));
            var trh = new ToolRegistryPlugin(healthRoot);

            // ① 三个方向都要报出来，健康项不能误报
            var issues = trh.CheckHealth();
            var okHealthIssues = issues.Any(i => i.Name == "orphan" && i.Kind == ToolRegistryPlugin.ToolHealthKind.Unregistered)
                && issues.Any(i => i.Name == "gone" && i.Kind == ToolRegistryPlugin.ToolHealthKind.MissingDirectory)
                && issues.Any(i => i.Name == "badentry" && i.Kind == ToolRegistryPlugin.ToolHealthKind.InvalidEntry)
                && issues.All(i => i.Name != "healthy")
                && issues.All(i => i.Name != "autoentry");
            Console.WriteLine($"  体检项: {string.Join(" | ", issues.Select(i => $"{i.Name}:{i.KindText}"))}");
            Console.WriteLine($"  三向检出/不误报: {(okHealthIssues ? "OK" : "FAIL")}");

            // ② 摘要文本（/doctor 展示用）包含工具名与类型，未登记时给补登指引
            var healthText = ToolRegistryPlugin.FormatHealth(issues);
            var okHealthFormat = healthText.Contains("orphan（unregistered）")
                && healthText.Contains("gone（missing-dir）")
                && healthText.Contains("badentry（invalid-entry）")
                && ToolRegistryPlugin.FormatHealth([]) == "";
            Console.WriteLine($"  摘要: {healthText}");
            Console.WriteLine($"  摘要格式: {(okHealthFormat ? "OK" : "FAIL")}");

            // ③ list_tools 只给坏工具加 health 字段（健康时不占上下文）
            var healthListed = trh.ListTools();
            using var healthDoc = JsonDocument.Parse(healthListed);
            var healthByName = healthDoc.RootElement.EnumerateArray()
                .ToDictionary(e => e.GetProperty("name").GetString()!, e => e);
            var okHealthListed =
                healthByName["gone"].TryGetProperty("health", out var goneHealth) && goneHealth.GetString() == "missing-dir"
                && healthByName["badentry"].TryGetProperty("health", out var badHealth) && badHealth.GetString() == "invalid-entry"
                && !healthByName["healthy"].TryGetProperty("health", out _)
                && !healthByName["autoentry"].TryGetProperty("health", out _);
            Console.WriteLine($"  list_tools: {healthListed}");
            Console.WriteLine($"  仅坏工具带 health: {(okHealthListed ? "OK" : "FAIL")}");

            // ④ entry 未登记时：read_tool 现场探测展示，run_tool 直接可用（派生值不写回 tools.json）
            var autoRead = trh.ReadTool("autoentry");
            var okAutoRead = autoRead.Contains("【入口（现场探测，未登记）】") && autoRead.Contains("auto.cmd");
            var autoRun = await trh.RunToolAsync("autoentry", null, 15000);
            var okAutoRun = autoRun.Contains("AUTOOK") && autoRun.Contains("退出码: 0");
            var reloaded = JsonSerializer.Deserialize<ToolRegistryPlugin.ToolManifest>(
                File.ReadAllText(Path.Combine(healthRoot, "tools.json")),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            var okNoPersist = reloaded!.Tools.First(t => t.Name == "autoentry").Entry is null;
            Console.WriteLine($"  read_tool 现场入口: {autoRead.Replace("\r\n", " / ")}");
            Console.WriteLine($"  run_tool 派生入口: {(okAutoRun ? "OK" : "FAIL")}");
            Console.WriteLine($"  派生值不落盘: {(okNoPersist ? "OK" : "FAIL")}");

            // ⑤ 干净清单：无问题 → 空结果 + 空摘要
            var cleanRoot = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_ToolsHealthClean");
            if (Directory.Exists(cleanRoot))
                Directory.Delete(cleanRoot, recursive: true);
            Directory.CreateDirectory(Path.Combine(cleanRoot, "ok"));
            File.WriteAllText(Path.Combine(cleanRoot, "ok", "ok.cmd"), "@echo off\r\necho OK\r\n");
            File.WriteAllText(Path.Combine(cleanRoot, "tools.json"), JsonSerializer.Serialize(
                new ToolRegistryPlugin.ToolManifest
                {
                    Tools = [new ToolRegistryPlugin.ToolEntry { Name = "ok", Entry = "ok/ok.cmd", Description = "正常" }],
                }));
            var trClean = new ToolRegistryPlugin(cleanRoot);
            var okClean = trClean.CheckHealth().Count == 0
                && trClean.ToolCount == 1
                && !trClean.ListTools().Contains("\"health\"");
            Console.WriteLine($"  干净清单: {(okClean ? "OK" : "FAIL")}");

            var okHealth163 = okHealthIssues && okHealthFormat && okHealthListed
                && okAutoRead && okAutoRun && okNoPersist && okClean;
            Console.WriteLine($"  【测试 3.163】{(okHealth163 ? "全部 OK" : "存在失败项")}\n");

            // -----------------------------------------------------------------
            // 3.164 包管理（/pm）：清单解析 / 参数 / 消歧 / 安装计划 / 来源账本
            // -----------------------------------------------------------------
            Console.WriteLine("【测试 3.164】包管理（/pm 清单·解析·消歧·计划·账本）");

            // ① 仓库自带的 .skagent/pm.json 必须能被解析，且每个预置条目的安装计划零告警。
            //    这条直接守着「预设清单被人手改坏」：加 url、漏 command、类型写错都会在这里变红。
            var pmRepoRoot = Path.GetDirectoryName(root)!;
            var pmJsonPath = Path.Combine(pmRepoRoot, ".skagent", "pm.json");
            var okPmFileExists = File.Exists(pmJsonPath);
            List<PackageEntry> pmPresets = [];
            List<PackageSource> pmPresetSources = [];
            List<string> pmPresetErrors = [];
            var pmParsed = okPmFileExists
                && PackageManifest.TryParse(File.ReadAllText(pmJsonPath), "本地", allowSources: true,
                    out pmPresets, out pmPresetSources, out pmPresetErrors);
            var pmPresetPlanPaths = new InstallPaths(pmRepoRoot, Path.Combine(pmRepoRoot, "Skills"),
                Path.Combine(pmRepoRoot, "Plugins"), Path.Combine(pmRepoRoot, "plugins.json"),
                Path.Combine(pmRepoRoot, "Tool"), Path.Combine(pmRepoRoot, "mcp"),
                Path.Combine(pmRepoRoot, ".skagent", "components.lock"));
            var pmPresetPlanWarnings = pmParsed
                ? pmPresets.SelectMany(p => PackageInstaller.BuildPlan(p, pmPresetPlanPaths).Warnings).ToList()
                : ["未解析成功"];
            var okPmPresets = okPmFileExists && pmParsed && pmPresetErrors.Count == 0
                && pmPresetSources.Count == 0   // 默认不预置远程来源：离线可用，也不引入第三方信任
                && pmPresets.Count >= 10
                && pmPresets.All(p => p.Type == PackageType.McpStdio)
                && pmPresets.All(p => p.Url.Length == 0 && p.Sha256.Length == 0)
                && pmPresets.All(p => !string.IsNullOrWhiteSpace(p.Command))
                && pmPresets.All(p => p.Description.Length > 0 && p.Tags.Count > 0)
                && pmPresets.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == pmPresets.Count
                && pmPresetPlanWarnings.Count == 0;
            Console.WriteLine($"  预置清单: {pmPresets.Count} 个包 / 错误 {pmPresetErrors.Count} / 计划告警 {pmPresetPlanWarnings.Count}");
            if (pmPresetErrors.Count > 0) Console.WriteLine($"    错误: {string.Join(" | ", pmPresetErrors)}");
            if (pmPresetPlanWarnings.Count > 0) Console.WriteLine($"    告警: {string.Join(" | ", pmPresetPlanWarnings)}");
            Console.WriteLine($"  预置条目形状: {(okPmPresets ? "OK" : "FAIL")}");

            // ② 参数解析：动作/位置参数/布尔与取值选项/未知选项/缺值
            var okPmArgsBasic = PackageManifest.TryParseArgs("search playwright --offline", out var pmArgs1, out _)
                && pmArgs1.Action == "search" && pmArgs1.Positional.Count == 1
                && pmArgs1.Positional[0] == "playwright" && pmArgs1.Flags.ContainsKey("--offline");
            var okPmArgsDefault = PackageManifest.TryParseArgs("", out var pmArgsDefault, out _)
                && pmArgsDefault.Action == "list" && pmArgsDefault.Positional.Count == 0;
            var okPmArgsEq = PackageManifest.TryParseArgs("install foo --source=远程 --yes", out var pmArgsEq, out _)
                && pmArgsEq.Action == "install" && pmArgsEq.Flags["--source"] == "远程"
                && pmArgsEq.Flags.ContainsKey("--yes");
            var okPmArgsUnknown = !PackageManifest.TryParseArgs("--ofline", out _, out var pmArgsErr1)
                && (pmArgsErr1 ?? "").Contains("未知选项");
            var okPmArgsMissingValue = !PackageManifest.TryParseArgs("install --version", out _, out var pmArgsErr2)
                && (pmArgsErr2 ?? "").Contains("缺少取值");
            var okPmArgsBoolValue = !PackageManifest.TryParseArgs("--offline=1", out _, out var pmArgsErr3)
                && (pmArgsErr3 ?? "").Contains("不接受取值");
            var okPmArgs164 = okPmArgsBasic && okPmArgsDefault && okPmArgsEq
                && okPmArgsUnknown && okPmArgsMissingValue && okPmArgsBoolValue;
            Console.WriteLine($"  参数 动作/选项: {(okPmArgsBasic && okPmArgsDefault && okPmArgsEq ? "OK" : "FAIL")}");
            Console.WriteLine($"  参数 非法输入: {(okPmArgsUnknown && okPmArgsMissingValue && okPmArgsBoolValue ? "OK" : "FAIL")}");
            Console.WriteLine($"    未知选项: {pmArgsErr1}");
            Console.WriteLine($"    缺取值:   {pmArgsErr2}");

            // ③ 同名遮蔽：同名不同源绝不替用户猜，必须用 name@来源 消歧
            static PackageEntry PmMcp(string pmName, string pmSource) => new(
                pmName, PackageType.McpStdio, "latest", "", "", "示例", ["t"], pmSource,
                "npx", ["-y", "x"], null, new Dictionary<string, string>(), null);
            var pmDupCatalog = new Catalog(
                [PmMcp("time", "A"), PmMcp("time", "B"), PmMcp("git", "A")], [], [], []);
            var okPmResolveOne = PackageInstaller.TryResolve(pmDupCatalog, "git", null, out var pmOne, out _)
                && pmOne.Source == "A";
            var okPmResolveAmbiguous = !PackageInstaller.TryResolve(pmDupCatalog, "time", null, out _, out var pmAmbErr)
                && pmAmbErr.Contains("包名有歧义") && pmAmbErr.Contains("time@A") && pmAmbErr.Contains("time@B");
            var okPmResolveInline = PackageInstaller.TryResolve(pmDupCatalog, "time@B", null, out var pmInline, out _)
                && pmInline.Source == "B";
            var okPmResolveByFlag = PackageInstaller.TryResolve(pmDupCatalog, "time", "A", out var pmByFlag, out _)
                && pmByFlag.Source == "A";
            var okPmResolveMissing = !PackageInstaller.TryResolve(pmDupCatalog, "nope", null, out _, out var pmMissErr)
                && pmMissErr.Contains("没有找到包") && pmMissErr.Contains("/pm search");
            var okPmResolve164 = okPmResolveOne && okPmResolveAmbiguous && okPmResolveInline
                && okPmResolveByFlag && okPmResolveMissing;
            Console.WriteLine($"  消歧 唯一/内联/--source: {(okPmResolveOne && okPmResolveInline && okPmResolveByFlag ? "OK" : "FAIL")}");
            Console.WriteLine($"  消歧 同名拒绝: {(okPmResolveAmbiguous ? "OK" : "FAIL")}");
            Console.WriteLine($"    歧义文案: {pmAmbErr.Replace("\n", " / ")}");

            // ④ 安装计划：MCP 不下载只写 mcp.json；制品类要下载/校验/检查内容形状
            var pmPaths = new InstallPaths(
                Path.GetTempPath(),
                Path.Combine(Path.GetTempPath(), "pm-skills"),
                Path.Combine(Path.GetTempPath(), "pm-plugins"),
                Path.Combine(Path.GetTempPath(), "pm-plugins.json"),
                Path.Combine(Path.GetTempPath(), "pm-tools"),
                Path.Combine(Path.GetTempPath(), "pm-tool"),
                Path.Combine(Path.GetTempPath(), "pm.lock"));
            var pmMcpPlan = PackageInstaller.BuildPlan(PmMcp("time", "本地"), pmPaths);
            var okPmPlanMcp = !pmMcpPlan.NeedsDownload
                && pmMcpPlan.Target.EndsWith("mcp.json", StringComparison.OrdinalIgnoreCase)
                && pmMcpPlan.Steps.Any(s => s.Action.Contains("不下载任何文件"))
                && pmMcpPlan.Steps.Any(s => s.Detail.Contains("stdio: npx -y x"))
                && pmMcpPlan.Warnings.Count == 0;
            var pmSkillEntry = new PackageEntry("demo", PackageType.Skill, "1.0.0",
                "https://example.com/demo.zip", "", "示例技能", ["demo"], "本地",
                null, [], null, new Dictionary<string, string>(), null);
            var pmSkillPlan = PackageInstaller.BuildPlan(pmSkillEntry, pmPaths);
            var okPmPlanSkill = pmSkillPlan.NeedsDownload
                && pmSkillPlan.Target.EndsWith("demo")
                && pmSkillPlan.Steps.Any(s => s.Detail.Contains("SKILL.md"))
                && pmSkillPlan.Steps.Any(s => s.Action.Contains("跳过内容校验"))   // 没给 sha256
                && pmSkillPlan.Warnings.Any(w => w.Contains("sha256"));
            var pmBadStdio = PackageInstaller.BuildPlan(
                new PackageEntry("bad", PackageType.McpStdio, "", "", "", "", [], "本地",
                    null, [], null, new Dictionary<string, string>(), null), pmPaths);
            var okPmPlanWarn = pmBadStdio.Warnings.Any(w => w.Contains("缺少 command"));
            var okPmPlan164 = okPmPlanMcp && okPmPlanSkill && okPmPlanWarn;
            Console.WriteLine($"  计划 MCP 不下载: {(okPmPlanMcp ? "OK" : "FAIL")}");
            Console.WriteLine($"  计划 制品下载/校验: {(okPmPlanSkill ? "OK" : "FAIL")}");
            Console.WriteLine($"  计划 缺 command 告警: {(okPmPlanWarn ? "OK" : "FAIL")}");

            // ⑤ 来源账本：往返、按名字+类型查找、同名同类覆盖、坏文件退化
            var pmLockDir = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_PmLock");
            if (Directory.Exists(pmLockDir)) Directory.Delete(pmLockDir, recursive: true);
            Directory.CreateDirectory(pmLockDir);
            var pmLockPath = Path.Combine(pmLockDir, ComponentLock.FileName);
            var pmLockEntry = new LockEntry("playwright", "mcp-stdio", "latest", "本地", "", "",
                "mcp/mcp.json", "2026-11-01T00:00:00Z");
            var okPmLockSave = ComponentLock.Save(pmLockPath, [pmLockEntry], out var pmLockErr);
            var pmLockLoaded = ComponentLock.Load(pmLockPath);
            var pmLockFound = ComponentLock.Find(pmLockLoaded, "Playwright", "mcp-stdio");
            var okPmLockRound = okPmLockSave && pmLockErr is null
                && pmLockLoaded.Count == 1
                && pmLockFound is not null && pmLockFound.Source == "本地"
                && ComponentLock.Find(pmLockLoaded, "playwright", "skill") is null;
            var pmLockUpserted = ComponentLock.Upsert(pmLockLoaded,
                pmLockEntry with { InstalledAt = "2026-11-02T00:00:00Z" });
            var okPmLockUpsert = pmLockUpserted.Count == 1
                && pmLockUpserted[0].InstalledAt == "2026-11-02T00:00:00Z"
                && ComponentLock.Remove(pmLockLoaded, "playwright").Count == 0;
            File.WriteAllText(pmLockPath, "{ 这不是合法 JSON");
            var okPmLockBadFile = ComponentLock.Load(pmLockPath).Count == 0;
            var okPmLock164 = okPmLockRound && okPmLockUpsert && okPmLockBadFile;
            Console.WriteLine($"  账本 往返/查找: {(okPmLockRound ? "OK" : "FAIL")}");
            Console.WriteLine($"  账本 覆盖/移除: {(okPmLockUpsert ? "OK" : "FAIL")}");
            Console.WriteLine($"  账本 坏文件退化: {(okPmLockBadFile ? "OK" : "FAIL")}");

            // ⑥ 写回再读回：SerializeLocal → TryParse 必须自洽（/pm source 增删依赖这条）
            //    来源名与包名共用同一套 NamePattern（只允许小写字母/数字/-/_），所以这里必须用 ASCII 名；
            //    下面另有一条断言专门守住「中文来源名被拒绝」这一语义，避免有人把校验放松。
            var pmRoundTrip = PackageManifest.SerializeLocal(
                [new PackageSource("remote", "https://example.com/index.json", "示例索引")], pmPresets);
            var okPmRoundTrip = PackageManifest.TryParse(pmRoundTrip, "本地", allowSources: true,
                    out var pmRtPackages, out var pmRtSources, out var pmRtErrors)
                && pmRtErrors.Count == 0
                && pmRtSources.Count == 1 && pmRtSources[0].Name == "remote"
                && pmRtPackages.Count == pmPresets.Count
                && pmRtPackages.Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal)
                    .SequenceEqual(pmPresets.Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal))
                && pmRtPackages.All(p => p.Type == PackageType.McpStdio && p.Command is not null);
            var pmCjkSourceJson = PackageManifest.SerializeLocal(
                [new PackageSource("远程", "https://example.com/index.json", "示例索引")], pmPresets);
            // 包本身合法，所以这里不看 TryParse 的返回值（它是 packages.Count>0 || errors.Count==0），
            // 只看「来源被拒绝、包照常解析成功」这两件事。
            PackageManifest.TryParse(pmCjkSourceJson, "本地", allowSources: true,
                out var pmCjkPackages, out var pmCjkSources, out var pmCjkErrors);
            var okPmCjkSourceRejected = pmCjkPackages.Count == pmPresets.Count
                && pmCjkSources.Count == 0
                && pmCjkErrors.Any(e => e.Contains("不合法"));
            Console.WriteLine($"  写回再读回: {(okPmRoundTrip ? "OK" : "FAIL")}");
            Console.WriteLine($"  来源名 中文拒绝: {(okPmCjkSourceRejected ? "OK" : "FAIL")}");
            var okPmRoundTrip164 = okPmRoundTrip && okPmCjkSourceRejected;

            // ⑦ 安装必须真的写账本：早先 LockEntry 只放在返回值里，调用方据此打印「已记账」，
            //    磁盘上却什么都没有（真实踩过：装完 12 个 MCP，/pm lock 说「为空或不存在」）。
            var pmInstallDir = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_PmInstall");
            if (Directory.Exists(pmInstallDir)) Directory.Delete(pmInstallDir, recursive: true);
            Directory.CreateDirectory(pmInstallDir);
            var pmInstallPaths = new InstallPaths(
                pmInstallDir,
                Path.Combine(pmInstallDir, "Skills"),
                Path.Combine(pmInstallDir, "plugins"),
                Path.Combine(pmInstallDir, "plugins.json"),
                Path.Combine(pmInstallDir, "Tool"),
                Path.Combine(pmInstallDir, "mcp"),          // MCP 登记不再进 Tool/（那会被 dotnet clean 清掉）
                Path.Combine(pmInstallDir, ".skagent", ComponentLock.FileName));
            var pmInstallRes = PackageInstaller.Install(
                PmMcp("time", "本地"), null, pmInstallPaths, force: false, "2026-11-01T00:00:00Z");
            var pmInstallLocked = ComponentLock.Load(pmInstallPaths.LockPath);
            var okPmInstallWritesLock = pmInstallRes.Ok && pmInstallRes.Lock is not null
                && pmInstallLocked.Count == 1
                && pmInstallLocked[0].Name == "time"
                && pmInstallLocked[0].Type == "mcp-stdio"
                && File.Exists(Path.Combine(pmInstallPaths.McpRegistryRoot, McpRegistryPlugin.RegistryFile));
            if (Directory.Exists(pmInstallDir)) Directory.Delete(pmInstallDir, recursive: true);
            Console.WriteLine($"  安装写账本: {(okPmInstallWritesLock ? "OK" : "FAIL")}");

            // ⑦b 旧位置迁移：mcp.json 从运行目录的 Tool/ 挪到状态目录的 mcp/，pm.json/components.lock
            //     从 .claude/ 挪到 .skagent/。只复制、不删旧文件、目标已存在时不覆盖（幂等）。
            var migrateDir = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_Migrate");
            if (Directory.Exists(migrateDir)) Directory.Delete(migrateDir, recursive: true);
            var legacyMcp = Path.Combine(migrateDir, "Tool", "mcp.json");
            var newMcp = Path.Combine(migrateDir, "state", "mcp", "mcp.json");
            Directory.CreateDirectory(Path.GetDirectoryName(legacyMcp)!);
            File.WriteAllText(legacyMcp, """{"servers":[{"name":"legacy"}]}""");
            var okMigrateCopied = StateRoot.MigrateLegacyFile(legacyMcp, newMcp)
                && File.Exists(newMcp) && File.Exists(legacyMcp)          // 旧文件保留未删
                && File.ReadAllText(newMcp).Contains("legacy");
            File.WriteAllText(newMcp, """{"servers":[{"name":"current"}]}""");
            var okMigrateNoClobber = !StateRoot.MigrateLegacyFile(legacyMcp, newMcp)
                && File.ReadAllText(newMcp).Contains("current");          // 目标已存在 → 不动
            var okMigrateMissing = !StateRoot.MigrateLegacyFile(
                Path.Combine(migrateDir, "nope.json"), Path.Combine(migrateDir, "state", "nope.json"));
            if (Directory.Exists(migrateDir)) Directory.Delete(migrateDir, recursive: true);
            var okPmMigrate164 = okMigrateCopied && okMigrateNoClobber && okMigrateMissing;
            Console.WriteLine($"  旧位置迁移（只复制/幂等）: {(okPmMigrate164 ? "OK" : "FAIL")}");

            // ⑧ MCP 服务器名普遍带连字符（sequential-thinking / chrome-devtools / brave-search），
            //    而 SK 的插件名只接受 ASCII 字母/数字/下划线——不净化就是「装好了却连不上」。
            var okPmPluginName = McpPlugin.SanitizePluginName("sequential-thinking") == "sequential_thinking"
                && McpPlugin.SanitizePluginName("chrome-devtools") == "chrome_devtools"
                && McpPlugin.SanitizePluginName("memory") == "memory"
                && McpPlugin.SanitizePluginName("a.b c/d") == "a_b_c_d"
                && McpPlugin.SanitizePluginName("") == "mcp"
                && McpPlugin.SanitizePluginName("9lives") == "mcp_9lives";
            Console.WriteLine($"  MCP 插件名净化: {(okPmPluginName ? "OK" : "FAIL")}");

            // ⑧b MCP 工具结果摊平：`CallAsync` 返回的是 CallToolResult，旧代码 `return result.Content`
            //     让 SK 对 List<ContentBlock> 调 ToString()，模型只收到
            //     "System.Collections.Generic.List`1[ModelContextProtocol.Protocol.ContentBlock]"。
            //     这是**所有 MCP 工具、所有服务器**的静默全局故障（实测 rea 的 229 个工具全中）。
            var mcpText = McpPlugin.FormatToolResult(new CallToolResult
            {
                Content =
                [
                    new TextContentBlock { Text = "第一行内容" },
                    new TextContentBlock { Text = "第二行内容" },
                    new ImageContentBlock { Data = Encoding.UTF8.GetBytes("AAAA"), MimeType = "image/png" },
                ],
            });
            var mcpEmpty = McpPlugin.FormatToolResult(new CallToolResult { Content = [] });
            var mcpError = McpPlugin.FormatToolResult(new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = "参数 path 不合法" }],
            });
            var mcpLong = McpPlugin.FormatToolResult(new CallToolResult
            {
                Content = [new TextContentBlock { Text = new string('x', McpPlugin.MaxResultChars + 500) }],
            });
            var okMcpResult = mcpText.StartsWith("第一行内容", StringComparison.Ordinal)
                && mcpText.Contains("第二行内容", StringComparison.Ordinal)
                && mcpText.Contains("[图片内容：image/png", StringComparison.Ordinal)
                && !mcpText.Contains("ContentBlock", StringComparison.Ordinal)   // 绝不能退化成类型名
                && mcpEmpty == "（无输出）"
                // IsError 的失败前缀必须落在首行，ToolFailure 才认得出 MCP 侧失败
                && mcpError.StartsWith("工具执行失败: ", StringComparison.Ordinal)
                && ToolFailure.IsFailure("inspect_managed_artifact", mcpError)
                && mcpLong.Contains("[... 已截断：共 ", StringComparison.Ordinal);
            Console.WriteLine($"  MCP 工具结果摊平: {(okMcpResult ? "OK" : "FAIL")}");

            // ⑨ MCP 体检要真的看命令在不在：装完 12 个预设时，uvx 那三台每次启动都失败，
            //    /pm list 却因为「command 字段非空」把它们全标成正常——报喜不报忧比没有体检更误导。
            var pmMcpCtx = new InventoryContext("", [], "", "", "", [], [
                new McpServerConfig { Name = "cmd-ok", Transport = McpTransportType.Stdio, Command = "cmd" },
                new McpServerConfig { Name = "cmd-missing", Transport = McpTransportType.Stdio, Command = "definitely-not-a-real-cmd-xyz" },
                new McpServerConfig { Name = "no-command", Transport = McpTransportType.Stdio, Command = "" },
                new McpServerConfig { Name = "http-no-endpoint", Transport = McpTransportType.Http },
            ], [], []);
            var pmMcpItems = ComponentInventory.Build(pmMcpCtx);
            ComponentStatus PmMcpStatus(string n) =>
                pmMcpItems.FirstOrDefault(i => i.Name == n)?.Status ?? ComponentStatus.Ok;
            var okPmMcpHealth = ComponentInventory.CommandExists("cmd")
                && !ComponentInventory.CommandExists("definitely-not-a-real-cmd-xyz")
                && !ComponentInventory.CommandExists("")
                && !ComponentInventory.CommandExists("   ")
                && PmMcpStatus("cmd-ok") == ComponentStatus.Ok
                && PmMcpStatus("cmd-missing") == ComponentStatus.Broken
                && PmMcpStatus("no-command") == ComponentStatus.Broken
                && PmMcpStatus("http-no-endpoint") == ComponentStatus.Broken
                && pmMcpItems.First(i => i.Name == "cmd-missing").Detail.Contains("找不到命令");
            Console.WriteLine($"  MCP 体检查命令: {(okPmMcpHealth ? "OK" : "FAIL")}");

            var okPm164 = okPmPresets && okPmArgs164 && okPmResolve164
                && okPmPlan164 && okPmLock164 && okPmRoundTrip164
                && okPmInstallWritesLock && okPmMigrate164 && okPmPluginName && okMcpResult && okPmMcpHealth;
            Console.WriteLine($"  【测试 3.164】{(okPm164 ? "全部 OK" : "存在失败项")}\n");
        }
    }
}
