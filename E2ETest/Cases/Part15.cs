using System.Text.Json;
using System.Text.Json.Nodes;
using SKAgent.Core;
using SKAgent.Plugins;

// 离线用例：测试 3.244 – 3.245（底部常驻任务清单面板 / 已确认计划的确定性载体）。
partial class Program
{
    static void Part15(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        _ = cmdArgs; _ = onlyChat; _ = root; _ = skillsDir;
        if (!onlyPlugin && onlyChat) return; // 只有对话模式时不跑

        // -----------------------------------------------------------------
        // 3.244 底部常驻任务清单面板
        //       ① 排序「进行中 → 待办 → 已完成」；② 行数封顶 +「还有 N 项」；③ 全完成/空清单收起；
        //       ④ 布局在信息行之上多留 panel 行、滚动区相应收缩；⑤ taskRows=0 与旧布局逐字段一致；
        //       ⑥ 只在**执行阶段**显示：clarify / show_intent / todo_write 期间不占中区。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.244】底部常驻任务清单面板（排序 / 封顶 / 收起 / 布局）");

            var items244 = new List<TodoPlugin.TodoItem>
            {
                new("侦察现有接口", "completed"),
                new("后端加公海字段", "in_progress"),
                new("暴露划入公海接口", "pending"),
                new("前端接线", "pending"),
                new("自检交付", "pending"),
                new("写文档", "pending"),
            };

            // ① 排序：进行中在最前、已完成沉底；标题带 done/total 与当前步骤
            var rows244 = TaskPanel.Build(items244, 8, 60);
            var okOrder244 = rows244.Count == items244.Count + 1
                && rows244[0].Kind == TaskPanel.RowKind.Header
                && rows244[0].Text.StartsWith("任务清单 1/6 | 后端加公海字段", StringComparison.Ordinal)
                && rows244[1].Kind == TaskPanel.RowKind.Current
                && rows244[1].Text.StartsWith("  [>] 后端加公海字段", StringComparison.Ordinal)
                && rows244[2].Kind == TaskPanel.RowKind.Pending
                && rows244[^1].Kind == TaskPanel.RowKind.Done
                && rows244[^1].Text.StartsWith("  [v] 侦察现有接口", StringComparison.Ordinal);

            // ② 行数封顶：4 行 = 标题 + 2 项 + 「还有 N 项」（不静默截断）
            var capped244 = TaskPanel.Build(items244, 4, 60);
            var okCapped244 = capped244.Count == 4
                && capped244[0].Kind == TaskPanel.RowKind.Header
                && capped244[^1].Kind == TaskPanel.RowKind.Overflow
                && capped244[^1].Text.Contains("还有 4 项", StringComparison.Ordinal)
                && TaskPanel.RowCount(items244, 4) == 4
                && TaskPanel.RowCount(items244, 99) == items244.Count + 1;

            // ③ 收起条件：空清单 / 全部完成都不画（面板回答的是「还要做什么」）
            var allDone244 = new List<TodoPlugin.TodoItem>
            {
                new("一步", "completed"), new("两步", "completed"),
            };
            var okHide244 = !TaskPanel.ShouldShow(null)
                && !TaskPanel.ShouldShow([])
                && !TaskPanel.ShouldShow(allDone244)
                && TaskPanel.ShouldShow(items244)
                && TaskPanel.RowCount(allDone244, 4) == 0
                && TaskPanel.Build(allDone244, 4, 60).Count == 0
                && TaskPanel.Build(items244, 0, 60).Count == 0;

            // ④ 状态简写归一：`~` 进行中、`x` 已完成（与 todo_write 的文本简写同一口径）
            var alias244 = TaskPanel.Build(
                [new("甲", "~"), new("乙", "x"), new("丙", "")], 8, 60);
            var okAlias244 = alias244.Count == 4
                && alias244[0].Text.Contains("1/3", StringComparison.Ordinal)
                && alias244[1].Text.StartsWith("  [>] 甲", StringComparison.Ordinal)
                && alias244[^1].Text.StartsWith("  [v] 乙", StringComparison.Ordinal);

            // ⑤ 宽度裁剪：长内容按显示宽度截断，不带出换行
            var long244 = TaskPanel.Build(
                [new("很长的步骤内容" + new string('甲', 80), "in_progress")], 4, 40);
            var okClip244 = long244.Count == 2
                && long244.All(r => TerminalUi.DisplayWidth(r.Text) <= 40)
                && long244.All(r => !r.Text.Contains('\n'));

            // ⑥ 布局：中区（清单）夹在滚动区与输入框之间；输入框下边框固定，不被清单顶动
            var base244 = TerminalUi.ComputeLayoutWithQueue(24, 1, 0, 1);
            var withDock244 = TerminalUi.ComputeLayoutWithDock(24, 1, 0, 3, 1);
            var okLayout244 = withDock244.DockRows == 3
                && withDock244.DockTop + withDock244.DockRows - 1 == withDock244.BarTop - 1
                && withDock244.RegionBottom == withDock244.DockTop - 1
                && withDock244.InfoRow == 24
                // 关键差别：输入框（上下边框）**不随清单移动**，清单的行全从滚动区借
                && withDock244.BarBottom == base244.BarBottom
                && withDock244.BarTop == base244.BarTop
                && withDock244.RegionBottom == base244.RegionBottom - 3
                // 上区必须还剩够用的行（中区上限 = min(40%, 窗口高 - 信息行 - 输入框 - 上区下限)）
                && base244.RegionBottom - 3 >= TerminalUi.MinRegionRows - 1;

            // ⑦ dockRows = 0（无清单）时与旧布局逐字段一致：不出现「底部平白多出几行」
            var zero244 = TerminalUi.ComputeLayoutWithDock(24, 1, 0, 0, 1);
            var okZero244 = zero244.RegionBottom == base244.RegionBottom
                && zero244.BarTop == base244.BarTop
                && zero244.BarBottom == base244.BarBottom
                && zero244.DockRows == 0 && zero244.DockTop == 0
                && zero244.InfoRow == TerminalUi.ComputeInfoRow(24, 1);

            // ⑧ 窗口过矮：中区**整体让位**（宁可不显示，也不把上区挤没）。
            //    h=8 只够「输入栏 3 行 + 信息行 1 行 + 上区 4 行」，达不到上区下限 5 行 → 中区 0 行。
            var tiny244 = TerminalUi.ComputeLayoutWithDock(8, 1, 0, 4, 1);
            var okTiny244 = TerminalUi.ComputeDockCap(8, 1) == 0
                && tiny244.DockRows == 0 && tiny244.DockTop == 0
                && tiny244.RegionBottom == 4
                && tiny244.BarTop == 5 && tiny244.BarBottom == 7 && tiny244.InfoRow == 8
                // 窗口够高时中区按 40% 封顶，而不是想占多少占多少
                && TerminalUi.ComputeDockCap(40, 1) == 16;

            // ⑨ 全窗口高度扫一遍：任何高度下中区都不能越界或与上区/输入框重叠
            //    （逐行定位画错一行，在真实终端里就是清单盖住输入框上边框）。
            var okSweep244 = true;
            for (var h244 = 8; h244 <= 40; h244++)
            {
                foreach (var info244 in new[] { 0, 1, 2, 3 })
                {
                    var l244 = TerminalUi.ComputeLayoutWithDock(h244, 3, 2, 4, info244);
                    var dockEnd244 = l244.DockRows > 0 ? l244.DockTop + l244.DockRows - 1 : 0;
                    if (l244.RegionBottom < 1
                        || l244.BarTop != l244.RegionBottom + 1 + l244.DockRows
                        || (l244.DockRows > 0 && dockEnd244 != l244.BarTop - 1)
                        || l244.BarBottom != h244 - Math.Clamp(info244, 0, 3)
                        || l244.DockRows > TerminalUi.ComputeDockCap(h244, info244)
                        || l244.DockRows > TaskPanel.MaxRows)
                    {
                        okSweep244 = false;
                        break;
                    }
                }
            }

            // ⑩ 只在**执行阶段**显示：模型刚写下清单、还在 clarify / show_intent 里讨论时，
            //    面板回答不了「做到哪了」，中区那几行该留给对话；轮次结束同样收起。
            //    侦察（read_file）与验证（run_build）算执行——它们本身就是任务的一部分。
            var okExec244 = !TaskPanel.IsExecutionTool("TodoPlugin.todo_write")
                && !TaskPanel.IsExecutionTool("clarify")
                && !TaskPanel.IsExecutionTool("ClarifyPlugin.ask_questions")
                && !TaskPanel.IsExecutionTool("IntentionPlugin.show_intent")
                && !TaskPanel.IsExecutionTool("present")
                && !TaskPanel.IsExecutionTool("")
                && TaskPanel.IsExecutionTool("FileSystemPlugin.edit_file")
                && TaskPanel.IsExecutionTool("read_file")
                && TaskPanel.IsExecutionTool("run_build")
                && TaskPanel.IsExecutionTool("某个没见过的工具")   // 未知按执行：宁可多显示一次
                && TaskPanel.RowCount(items244, 4, executing: false) == 0
                && TaskPanel.RowCount(items244, 4, executing: true) == 4;

            Console.WriteLine($"  排序（进行中优先/已完成沉底）: {(okOrder244 ? "OK" : "FAIL")}");
            Console.WriteLine($"  行数封顶与「还有 N 项」: {(okCapped244 ? "OK" : "FAIL")}");
            Console.WriteLine($"  空清单/全部完成收起: {(okHide244 ? "OK" : "FAIL")}");
            Console.WriteLine($"  状态简写归一: {(okAlias244 ? "OK" : "FAIL")}");
            Console.WriteLine($"  按显示宽度裁剪: {(okClip244 ? "OK" : "FAIL")}");
            Console.WriteLine($"  布局插在边框与信息行之间: {(okLayout244 ? "OK" : "FAIL")}");
            Console.WriteLine($"  无清单时布局不变: {(okZero244 ? "OK" : "FAIL")}");
            Console.WriteLine($"  窗口过矮先砍面板: {(okTiny244 ? "OK" : "FAIL")}");
            Console.WriteLine($"  高度扫描不越界: {(okSweep244 ? "OK" : "FAIL")}");
            Console.WriteLine($"  仅执行阶段显示: {(okExec244 ? "OK" : "FAIL")}");

            var ok244 = okOrder244 && okCapped244 && okHide244 && okAlias244
                        && okClip244 && okLayout244 && okZero244 && okTiny244 && okSweep244
                        && okExec244;
            Console.WriteLine($"  【测试 3.244】{(ok244 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.245 已确认计划的确定性载体（压缩 / 续聊后仍知道「这一版批过」）
        //       背景：实测会话 20261114-100017 第 17 步压缩（267k → 67k 单位、102 → 8 条消息）
        //       后只剩用户原始指令与 <task-state>，模型把已经批过的「前端那步还做不做」又问了一遍。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.245】已确认计划的确定性载体（决策簿 / 摘要块 / 会话回放）");

            // ① 记录：只保留最新一份；目标与计划都能取回，空白计划不记
            var log245 = new DecisionLog();
            var recorded245 = new List<DecisionLog.ApprovedPlan>();
            log245.OnPlanRecorded = p => recorded245.Add(p);
            var okRecord245 = log245.RecordPlan("给客户列表加跟进", "1.后端 2.前端 3.自检")
                && log245.CurrentPlan is { } p245 && p245.Plan.Contains("1.后端", StringComparison.Ordinal)
                && p245.Understanding.Contains("跟进", StringComparison.Ordinal)
                && log245.RecordPlan("改口后", "1.只做后端接口")
                && log245.CurrentPlan!.Plan.Contains("只做后端", StringComparison.Ordinal)
                && !log245.RecordPlan("", "   ")
                && recorded245.Count == 2;

            // ② 摘要块：渲染 → 解析往返；换行折成一行；空计划返回空串
            var block245 = DecisionLog.FormatPlanBlock(log245.CurrentPlan);
            var parsed245 = DecisionLog.ParsePlanBlock(block245);
            var okBlock245 = block245.StartsWith("\n\n<current-plan>", StringComparison.Ordinal)
                && block245.Contains("</current-plan>", StringComparison.Ordinal)
                && parsed245 is not null
                && parsed245.Plan == log245.CurrentPlan!.Plan
                && parsed245.Understanding == log245.CurrentPlan.Understanding
                && DecisionLog.FormatPlanBlock(null) == ""
                && DecisionLog.ParsePlanBlock("<current-plan>\n- 计划：\n</current-plan>") is null
                && DecisionLog.ParsePlanBlock("没有这个块") is null;

            // ③ 压缩链路：上一版摘要有本实例没有时补回；由程序维护的块必须能从正文剥掉
            var restored245 = new DecisionLog();
            restored245.MergePlanFromSummary(block245);
            var stuffed245 = "模型正文\n" + block245 + "\n<task-state>\n- [ ] x\n</task-state>";
            var okStrip245 = restored245.CurrentPlan is { } r245
                && r245.Plan == log245.CurrentPlan!.Plan
                && !AgentService.StripProgramBlocks(stuffed245).Contains("<current-plan>", StringComparison.Ordinal)
                && AgentService.StripProgramBlocks(stuffed245).Contains("模型正文", StringComparison.Ordinal);

            // ④ 会话回放：role="plan" 取最后一条；空计划行视为作废
            var lines245 = new List<string>
            {
                new JsonObject { ["role"] = "plan", ["understanding"] = "旧目标", ["plan"] = "旧计划" }.ToJsonString(),
                new JsonObject { ["role"] = "todo", ["items"] = new JsonArray() }.ToJsonString(),
                new JsonObject { ["role"] = "plan", ["understanding"] = "新目标", ["plan"] = "1.新计划 2.自检" }.ToJsonString(),
            };
            var replay245 = DecisionLog.ParsePlanFromLines(lines245);
            var cancelled245 = DecisionLog.ParsePlanFromLines(
            [
                lines245[0],
                new JsonObject { ["role"] = "plan", ["understanding"] = "", ["plan"] = "" }.ToJsonString(),
            ]);
            var okReplay245 = replay245 is { } rp && rp.Plan.Contains("新计划", StringComparison.Ordinal)
                && rp.Understanding == "新目标"
                && cancelled245 is null
                && DecisionLog.ParsePlanFromLines(null) is null
                && DecisionLog.ParsePlanFromLines(["坏行不是 JSON"]) is null;

            // ⑤ 默认路径（PlanConfirmMode=auto）：展示即记录，但标成「用户未确认」，回执也如实说；
            //    PlanConfirmMode=ask 时才回到弹框路径，选中 0 号才算确认。
            var log245b = new DecisionLog();
            var plugin245 = new IntentionPlugin(log245b);
            var origOut245 = Console.Out;
            Console.SetOut(new StringWriter());
            string ret245;
            try { ret245 = plugin245.ShowIntent("加个跟进入口", "1.改列表 2.自检", IntentionPlugin.ExecutorKind.UserAction); }
            finally { Console.SetOut(origOut245); }
            var bare245 = new IntentionPlugin();
            var origOut245b = Console.Out;
            Console.SetOut(new StringWriter());
            string bareRet245;
            try { bareRet245 = bare245.ShowIntent("加个跟进入口", "1.改列表 2.自检", IntentionPlugin.ExecutorKind.UserAction); }
            finally { Console.SetOut(origOut245b); }
            var okShown245 = ret245.Contains("已向用户展示你的意图与计划", StringComparison.Ordinal)
                && !ret245.Contains("用户确认按此计划执行", StringComparison.Ordinal)
                && bareRet245.Contains("已向用户展示你的意图与计划", StringComparison.Ordinal)
                && log245b.CurrentPlan is { } cp245
                && !cp245.Confirmed
                && cp245.Plan.Contains("1.改列表", StringComparison.Ordinal)
                && cp245.Understanding.Contains("跟进入口", StringComparison.Ordinal);

            // 未确认标记要过摘要块与会话回放两道往返，不能一压缩就变回「已确认」
            var blockShown245 = DecisionLog.FormatPlanBlock(log245b.CurrentPlan);
            var replayShown245 = DecisionLog.ParsePlanFromLines(
            [
                new JsonObject { ["role"] = "plan", ["understanding"] = "加个跟进入口", ["plan"] = "1.改列表",
                    ["status"] = DecisionLog.UnconfirmedMarker }.ToJsonString(),
            ]);
            var okShownRoundTrip245 = blockShown245.Contains(DecisionLog.UnconfirmedMarker, StringComparison.Ordinal)
                && DecisionLog.ParsePlanBlock(blockShown245) is { Confirmed: false }
                && replayShown245 is { Confirmed: false };

            // 弹框路径（ConfirmEveryPlan）：非交互下取默认 0 号 = 确认，回执与记录都变成「已确认」
            var log245c = new DecisionLog();
            var plugin245c = new IntentionPlugin(log245c) { ConfirmEveryPlan = true };
            Console.SetOut(new StringWriter());
            string ret245c;
            try { ret245c = plugin245c.ShowIntent("加个跟进入口", "1.改列表 2.自检", IntentionPlugin.ExecutorKind.UserAction); }
            finally { Console.SetOut(origOut245); }
            var okConfirm245 = okShown245 && okShownRoundTrip245
                && ret245c.Contains("用户确认按此计划执行", StringComparison.Ordinal)
                && log245c.CurrentPlan is { Confirmed: true };

            // 展示期间用户已经开口：不再推着模型走旧计划，而是明确「按用户说的走」
            var log245d = new DecisionLog();
            var plugin245d = new IntentionPlugin(log245d) { PendingUserInput = () => true };
            Console.SetOut(new StringWriter());
            string ret245d;
            try { ret245d = plugin245d.ShowIntent("加个跟进入口", "1.改列表 2.自检", IntentionPlugin.ExecutorKind.UserAction); }
            finally { Console.SetOut(origOut245); }
            var okPending245 = ret245d.Contains("已经开口", StringComparison.Ordinal)
                && ret245d.Contains("按用户说的走", StringComparison.Ordinal)
                && !ret245d.Contains("按计划继续执行", StringComparison.Ordinal);

            var okPlanMode245 = IntentionPlugin.PlanConfirmModeIsAsk("ask")
                && IntentionPlugin.PlanConfirmModeIsAsk(" ASK ")
                && !IntentionPlugin.PlanConfirmModeIsAsk("auto")
                && !IntentionPlugin.PlanConfirmModeIsAsk(null)
                && okPending245;

            // ⑥ 系统提示分节：有计划时出现【执行计划（程序记录）】，未确认版还要写明「用户没点头」
            var okSection245 = AgentService.ConfirmPlanSectionName == "执行计划（程序记录）";

            Console.WriteLine($"  记录/覆盖/空白不记: {(okRecord245 ? "OK" : "FAIL")}");
            Console.WriteLine($"  摘要块往返: {(okBlock245 ? "OK" : "FAIL")}");
            Console.WriteLine($"  压缩继承与剥离: {(okStrip245 ? "OK" : "FAIL")}");
            Console.WriteLine($"  会话回放（取最后一条/作废）: {(okReplay245 ? "OK" : "FAIL")}");
            Console.WriteLine($"  show_intent 展示即记录（标未确认）+ 弹框路径才确认: {(okConfirm245 ? "OK" : "FAIL")}");
            Console.WriteLine($"  计划确认模式解析: {(okPlanMode245 ? "OK" : "FAIL")}");
            Console.WriteLine($"  系统提示分节名: {(okSection245 ? "OK" : "FAIL")}");

            var ok245 = okRecord245 && okBlock245 && okStrip245 && okReplay245 && okConfirm245
                && okPlanMode245 && okSection245;
            Console.WriteLine($"  【测试 3.245】{(ok245 ? "全部 OK" : "存在失败项")}\n");
        }
    }
}
