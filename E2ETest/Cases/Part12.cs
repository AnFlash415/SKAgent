using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SKAgent;
using SKAgent.Core;
using SKAgent.Plugins;
using SKAgent.Llm;

// 离线用例：测试 3.225 – 3.233（会话 20261113-103258 复盘后的五组改进，执行顺序见 Program.cs）。
partial class Program
{
    static async Task Part12(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        // -----------------------------------------------------------------
        // 3.225 中途压缩：失败的摘要请求同样占额度，连续失败后退避
        //       背景（会话 20261113-103258）：摘要请求失败不计数，下一步估算仍超阈值又发一次，
        //       两步之间空等约 833 秒，全花在反复重试的几分钟级摘要请求上。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.225】中途压缩失败计数与退避");

            // ① 决策表：未超阈值 / 正常压缩 / 退避只做结构性折叠 / 额度用尽丢最旧 / 无上限配置
            var okPlan225 =
                AgentService.PlanMidTurnCompaction(0, 6, 0, 700, 1000) == AgentService.MidTurnCompactionAction.None
                && AgentService.PlanMidTurnCompaction(0, 6, 0, 800, 1000) == AgentService.MidTurnCompactionAction.Compact
                && AgentService.PlanMidTurnCompaction(0, 6, 2, 800, 1000) == AgentService.MidTurnCompactionAction.StructuralOnly
                && AgentService.PlanMidTurnCompaction(6, 6, 0, 800, 1000) == AgentService.MidTurnCompactionAction.DropOldest
                && AgentService.PlanMidTurnCompaction(0, 6, 0, 999_999, 0) == AgentService.MidTurnCompactionAction.None;

            // ② 计额度的口径：发过摘要请求就算（成败都算），结构性折叠 / 跳过不算
            var done225 = AgentService.CompactionResult.Done(structural: false);
            var structural225 = AgentService.CompactionResult.Done(structural: true);
            var failed225 = AgentService.CompactionResult.Failed("summary-error");
            var fellBack225 = AgentService.CompactionResult.FellBack("summary-error");
            var skipped225 = AgentService.CompactionResult.Skipped("low-gain");
            var okCount225 = AgentService.ShouldCountMidTurnCompaction(done225)
                && AgentService.ShouldCountMidTurnCompaction(failed225)
                && AgentService.ShouldCountMidTurnCompaction(fellBack225)
                && !AgentService.ShouldCountMidTurnCompaction(structural225)
                && !AgentService.ShouldCountMidTurnCompaction(skipped225)
                && !AgentService.ShouldCountMidTurnCompaction(AgentService.CompactionResult.NotCompacted);

            // ③ 连续失败计数：失败 +1、成功清零、没发请求不动
            var okStreak225 = AgentService.NextSummaryFailureStreak(0, failed225) == 1
                && AgentService.NextSummaryFailureStreak(1, fellBack225) == 2
                && AgentService.NextSummaryFailureStreak(2, done225) == 0
                && AgentService.NextSummaryFailureStreak(2, structural225) == 2
                && AgentService.NextSummaryFailureStreak(1, skipped225) == 1;

            // ④ 结论码（写进会话 role:"compaction"）：降级的要能看出「先失败、后折叠」
            var okOutcome225 = done225.Outcome == "summarized" && structural225.Outcome == "structural"
                && failed225 is { Outcome: "summary-error", Compacted: false, SummaryFailed: true }
                && fellBack225 is { Outcome: "summary-error->structural", Compacted: true, Structural: true }
                && AgentService.CompactionResult.NotCompacted.Outcome == "skipped";

            // ⑤ 事故重演：每一步都超阈值、摘要请求次次失败——10 步里只发 2 次摘要请求，之后只做结构性折叠
            int compactions225 = 0, streak225 = 0, summaryRequests225 = 0, structuralSteps225 = 0;
            for (var step = 0; step < 10; step++)
            {
                var action = AgentService.PlanMidTurnCompaction(compactions225, 6, streak225, 800, 1000);
                var result = action switch
                {
                    AgentService.MidTurnCompactionAction.Compact => AgentService.CompactionResult.Failed("summary-error"),
                    AgentService.MidTurnCompactionAction.StructuralOnly => AgentService.CompactionResult.Done(structural: true),
                    _ => AgentService.CompactionResult.NotCompacted,
                };
                if (action == AgentService.MidTurnCompactionAction.Compact) summaryRequests225++;
                if (action == AgentService.MidTurnCompactionAction.StructuralOnly) structuralSteps225++;
                if (AgentService.ShouldCountMidTurnCompaction(result)) compactions225++;
                streak225 = AgentService.NextSummaryFailureStreak(streak225, result);
            }
            var okIncident225 = summaryRequests225 == AgentService.MaxMidTurnSummaryFailures
                && structuralSteps225 == 10 - AgentService.MaxMidTurnSummaryFailures
                && compactions225 == AgentService.MaxMidTurnSummaryFailures;

            // ⑥ 压缩记录落盘：role:"compaction" 行能被时间线读回并认出摘要失败
            var dir225 = Path.Combine(Path.GetTempPath(), "skagent-e2e-225-" + Guid.NewGuid().ToString("N")[..8]);
            var okPersist225 = false;
            try
            {
                var store225 = new SessionStore(dir225);
                store225.AppendCompaction(3, 7, "mid-turn", "summary-error", 302_000, 98_000, 98_000, 60, 60,
                    structural: false, modelRequested: true);
                store225.AppendCompaction(3, 8, "mid-turn", "summarized", 19_000, 98_000, 30_000, 60, 12,
                    structural: false, modelRequested: true);
                var files225 = Directory.GetFiles(dir225, "*.jsonl");
                var lines225 = files225.Length == 1 ? File.ReadAllLines(files225[0], Encoding.UTF8) : [];
                var report225 = SessionTimeline.Analyze(lines225);
                okPersist225 = lines225.Count(l => l.Contains("\"role\":\"compaction\"", StringComparison.Ordinal)) == 2
                    && lines225.Any(l => l.Contains("\"modelRequested\":true", StringComparison.Ordinal))
                    && report225.Count(SessionTimeline.Kinds.CompactionFailed) == 1
                    && report225.Entries.Count(e => e.Kind == "compaction") == 2;
            }
            finally
            {
                try { Directory.Delete(dir225, recursive: true); } catch { /* 清理失败不影响结果 */ }
            }

            Console.WriteLine($"  决策表: {(okPlan225 ? "OK" : "FAIL")}");
            Console.WriteLine($"  失败请求计额度: {(okCount225 ? "OK" : "FAIL")}");
            Console.WriteLine($"  连续失败计数: {(okStreak225 ? "OK" : "FAIL")}");
            Console.WriteLine($"  结论码: {(okOutcome225 ? "OK" : "FAIL")}");
            Console.WriteLine($"  事故重演只发两次摘要: {(okIncident225 ? "OK" : "FAIL")}");
            Console.WriteLine($"  压缩记录落盘可回读: {(okPersist225 ? "OK" : "FAIL")}");

            var ok225 = okPlan225 && okCount225 && okStreak225 && okOutcome225 && okIncident225 && okPersist225;
            Console.WriteLine($"  【测试 3.225】{(ok225 ? "全部 OK" : "存在失败项")}\n");
            if (!ok225)
                Console.WriteLine($"    摘要请求={summaryRequests225} 结构折叠={structuralSteps225} 计额度={compactions225}\n");
        }

        // -----------------------------------------------------------------
        // 3.226 执行者确认：外部执行者 / 否定写法不再弹框，「先别动」随用户开口解除
        //       背景（会话 20261113-103258）：用户在 clarify 里答了「定时任务在其他项目中」，
        //       show_intent 仍弹执行者框；选了「先别动」之后用户已在对话里说清，show_intent 还两次被挡回。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.226】执行者确认（外部执行者 / 先别动解除 / 已拍板结论）");

            // ① 外部执行者与否定写法：不需要确认；真要在本项目新建的仍要确认
            string[] noConfirm226 =
            [
                "触发时机=外部项目定时任务调用本项目",
                "本项目不新建定时任务/后台服务",
                "【结论A「只需要写划入公海的接口，定时任务在其他项目中」】",
                "绝不新建 IJob/HostedService/Quartz/定时器",
                "非定时任务、非后台服务",
                "外部定时任务调度",
                "本项目无定时器",
                // 外部词与执行者词之间隔一小段定语也算「执行者在外部」：实测会话 20261115-084641，
                // 用户已经说过「定时任务在另一个系统」，模型 rules 写「执行者=外部系统已有定时任务」，
                // 旧逻辑只认紧贴写法，把「已有」当成没交代归属，又弹了一次执行者确认框。
                "执行者=外部系统已有定时任务",
                "R3 掉公海（时间驱动，执行者=外部系统已有定时任务，本系统不新建、不实现判定）",
                "其他项目中的后台服务每日扫描",
                "由外部平台现有的定时任务触发",
                "外界系统已有定时任务调用本项目",
            ];
            var missed226 = noConfirm226.Where(r => TimeDrivenNudge.NeedsExecutorConfirmation(r)).ToList();
            // 反例：定语不能跨小句——前面说了外部归属，后面真的要在本项目新建，仍必须问。
            string[] mustAsk226 =
            [
                "新建定时任务每天扫描",
                "本项目新增后台服务轮询",
                "外部系统负责判定，本项目新建定时任务每天扫描",
                "外部系统已有接口；我们在项目里新建后台服务",
                "定时任务在其他项目中，另需在本项目加 HostedService",
                // 刻意锁定边界：这句里**没有执行者词**，只有「由外部系统掉公海」。
                // 别把豁免放宽成「出现外部词就算交代了执行者」——集成类需求到处都在提「外部系统」，
                // 那样整条闸门会集体哑火，而它存在的意义正是拦住「页面上对、永远不会自动发生」。
                "一个月没有跟进就由外部系统掉公海",
            ];
            var missedAsk226 = mustAsk226.Where(r => !TimeDrivenNudge.NeedsExecutorConfirmation(r)).ToList();
            var okNegated226 = missed226.Count == 0 && missedAsk226.Count == 0;

            // ② 时间驱动判定：说清了执行者在别处就不算「没交代执行者」
            var okTimeDriven226 = !TimeDrivenNudge.LooksTimeDriven("超过30天自动掉公海，定时任务在其他项目中")
                && TimeDrivenNudge.LooksTimeDriven("超过30天自动掉公海")
                && TimeDrivenNudge.HasExternalExecutorMarker("定时任务在其他项目中")
                && TimeDrivenNudge.HasNegatedExecutorMarker("本项目不新建定时任务");

            // ③ 「先别动」只管到用户再开口；「同意」「仅查询」是方案结论，整会话有效
            var log226 = new DecisionLog();
            var plugin226 = new IntentionPlugin(log226);
            var field226 = typeof(IntentionPlugin).GetField("_executorDecision", BindingFlags.NonPublic | BindingFlags.Instance);
            int State226() => Convert.ToInt32(field226!.GetValue(plugin226), System.Globalization.CultureInfo.InvariantCulture);
            void Set226(int value) => field226!.SetValue(plugin226, Enum.ToObject(field226.FieldType, value));
            var okReset226 = false;
            if (field226 is not null)
            {
                Set226(3); plugin226.OnUserMessage(); var afterStop = State226();
                Set226(1); plugin226.OnUserMessage(); var afterConfirm = State226();
                Set226(2); plugin226.OnUserMessage(); var afterQueryOnly = State226();
                okReset226 = afterStop == 0 && afterConfirm == 1 && afterQueryOnly == 2;
            }

            // ④ 「先别动」之后 clarify 出了新的方案级结论：讨论已有结果，同样解除；没有新结论则保持
            var okRefresh226 = false;
            var markStopped226 = typeof(IntentionPlugin).GetMethod("MarkStopped", BindingFlags.NonPublic | BindingFlags.Instance);
            var refresh226 = typeof(IntentionPlugin).GetMethod("RefreshStoppedFromDecisions", BindingFlags.NonPublic | BindingFlags.Instance);
            if (field226 is not null && markStopped226 is not null && refresh226 is not null)
            {
                log226.Record("定时任务由谁执行？", "定时任务在其他项目中");
                Set226(0);
                markStopped226.Invoke(plugin226, null);
                refresh226.Invoke(plugin226, null);
                var stillStopped = State226() == 3;
                log226.Record("本项目要不要建后台服务？", "本项目不新建后台服务");
                refresh226.Invoke(plugin226, null);
                okRefresh226 = stillStopped && State226() == 0;
            }

            // ⑤ 已拍板结论：PickPlanLevel 认得「在其他项目中」，回执把结论原文摆回给模型
            var decided226 = DecisionNudge.PickPlanLevel(
                [new DecisionLog.Decision("定时任务由谁执行？", "定时任务在其他项目中"),
                 new DecisionLog.Decision("列表页叫什么？", "公海客户")]);
            var note226 = IntentionPlugin.ExecutorDecidedNote(decided226);
            var okNote226 = decided226.Count == 1
                && note226.StartsWith("执行者方案已由用户在 clarify 中拍板", StringComparison.Ordinal)
                && note226.Contains("\n- 定时任务由谁执行？ → 定时任务在其他项目中", StringComparison.Ordinal)
                && !note226.Contains("公海客户", StringComparison.Ordinal);

            Console.WriteLine($"  外部/否定写法不弹框: {(okNegated226 ? "OK" : "FAIL")}");
            Console.WriteLine($"  时间驱动豁免: {(okTimeDriven226 ? "OK" : "FAIL")}");
            Console.WriteLine($"  先别动随开口解除: {(okReset226 ? "OK" : "FAIL")}");
            Console.WriteLine($"  新结论解除先别动: {(okRefresh226 ? "OK" : "FAIL")}");
            Console.WriteLine($"  已拍板结论回执: {(okNote226 ? "OK" : "FAIL")}");

            var ok226 = okNegated226 && okTimeDriven226 && okReset226 && okRefresh226 && okNote226;
            Console.WriteLine($"  【测试 3.226】{(ok226 ? "全部 OK" : "存在失败项")}\n");
            if (!ok226 && missed226.Count > 0)
                Console.WriteLine($"    仍要求确认: {string.Join(" | ", missed226)}\n");
            if (!ok226 && missedAsk226.Count > 0)
                Console.WriteLine($"    本该确认却放行: {string.Join(" | ", missedAsk226)}\n");
        }

        // -----------------------------------------------------------------
        // 3.227 运行时提醒：<system-reminder> 包装、执行中进度询问、任务级提醒状态
        //       背景：提醒以 user 角色注入，模型分不清哪句是用户说的；执行中问一句「做到哪了」，
        //       模型汇报完就收尾；任务跨轮时「先出计划」「先建清单」每轮重新催一遍。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.227】提醒包装 / 进度询问 / 任务级状态");

            // ① 包装：首尾标签、去首尾空白、重复包装幂等；带标签的文本被识别为注入
            var wrapped227 = AgentService.WrapReminder("  先跑一次构建  ");
            var okWrap227 = wrapped227 == AgentService.ReminderOpenTag + "\n先跑一次构建\n" + AgentService.ReminderCloseTag
                && AgentService.WrapReminder(wrapped227) == wrapped227
                && AgentService.IsInjectedPrompt(wrapped227)
                && !AgentService.IsInjectedPrompt("先跑一次构建");

            // ② 注入消息带结构化标记（压缩时不当成用户指令）
            var message227 = AgentService.ReminderMessage("提醒正文");
            var okMessage227 = message227.Role == AuthorRole.User
                && message227.IsInjected
                && message227.Content == AgentService.WrapReminder("提醒正文")
                && AgentService.IsInjectedPrompt(message227);

            // ③ 进度询问识别：短、含进度词、不含新指令
            string[] queries227 = ["做到哪了", "进度怎么样了", "好了吗？", "progress?", "卡住了吗"];
            string[] notQueries227 = ["状态改成已完成", "不要做了，进度先停", "状态字段用哪个", "", "   ",
                "请把进度条组件改成环形的并且把颜色换掉以及加上百分比文字显示，顺便把动画也去掉吧谢谢"];
            var okDetect227 = queries227.All(StatusQueryNudge.LooksLikeStatusQuery)
                && !notQueries227.Any(StatusQueryNudge.LooksLikeStatusQuery)
                && notQueries227[^1].Length > StatusQueryNudge.MaxQueryLength;

            // ④ 续行条件：问过进度 + 有未完成项 + 不是在向用户提问 + 本轮没续过
            var okContinue227 = StatusQueryNudge.ContinueHintFor(true, true, false, false) == StatusQueryNudge.ContinuePrompt()
                && StatusQueryNudge.ContinueHintFor(false, true, false, false) is null
                && StatusQueryNudge.ContinueHintFor(true, false, false, false) is null
                && StatusQueryNudge.ContinueHintFor(true, true, true, false) is null
                && StatusQueryNudge.ContinueHintFor(true, true, false, true) is null
                && StatusQueryNudge.EndsWithQuestion("要不要先建表？\n")
                && StatusQueryNudge.EndsWithQuestion("Continue?")
                && !StatusQueryNudge.EndsWithQuestion("已完成 2/4，继续做第 3 项。")
                && !StatusQueryNudge.EndsWithQuestion(null);

            // ⑤ 两段文案都能被识别为注入（续聊重建的历史只剩文案）
            var okMarkers227 = AgentService.IsInjectedPrompt(StatusQueryNudge.Annotation())
                && AgentService.IsInjectedPrompt(StatusQueryNudge.ContinuePrompt());

            // ⑥ 未完成判定与任务级状态：清单没做完就延续闩锁（且清单本身证明建过），做完或没有清单就清零
            List<TodoPlugin.TodoItem> open227 = [new("写接口", "completed"), new("列表筛选", "in_progress")];
            List<TodoPlugin.TodoItem> done227 = [new("写接口", "completed"), new("列表筛选", "done")];
            var prev227 = new TaskNudgeState(Planned: true, TodoWritten: false, IntentNudged: true, DecisionNudged: true);
            var okState227 = StatusQueryNudge.HasUnfinished(open227)
                && !StatusQueryNudge.HasUnfinished(done227)
                && !StatusQueryNudge.HasUnfinished(null)
                && !StatusQueryNudge.HasUnfinished([])
                && TaskNudgeState.Carry(prev227, open227) == prev227 with { TodoWritten = true }
                && TaskNudgeState.Carry(prev227, done227) == TaskNudgeState.Empty
                && TaskNudgeState.Carry(prev227, null) == TaskNudgeState.Empty;

            // ⑦ 两条新提醒在闸门里有登记（可关、计数）
            NudgeGate.Reset();
            var okGate227 = NudgeGate.All.Any(n => n.Id == "status_query")
                && NudgeGate.All.Any(n => n.Id == "status_continue")
                && NudgeGate.ResolveNames(["status"], out _) is [ "status_query" ];

            Console.WriteLine($"  标签包装与幂等: {(okWrap227 ? "OK" : "FAIL")}");
            Console.WriteLine($"  注入消息标记: {(okMessage227 ? "OK" : "FAIL")}");
            Console.WriteLine($"  进度询问识别: {(okDetect227 ? "OK" : "FAIL")}");
            Console.WriteLine($"  自动续一次的条件: {(okContinue227 ? "OK" : "FAIL")}");
            Console.WriteLine($"  文案可识别为注入: {(okMarkers227 ? "OK" : "FAIL")}");
            Console.WriteLine($"  任务级提醒状态: {(okState227 ? "OK" : "FAIL")}");
            Console.WriteLine($"  闸门登记: {(okGate227 ? "OK" : "FAIL")}");

            var ok227 = okWrap227 && okMessage227 && okDetect227 && okContinue227 && okMarkers227 && okState227 && okGate227;
            Console.WriteLine($"  【测试 3.227】{(ok227 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.228 清单 / 交付参数容错：数组元素是 JSON 对象字符串（双重编码）
        //       背景（会话 20261113-103258）：模型连续两次把 todos 传成 ["{\"content\":…}"]，
        //       两次都被「第 1 项不是对象」打回；present 则把整段 JSON 当成路径报「文件不存在」。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.228】清单/交付的字符串化对象");

            var todoRaw228 = JsonSerializer.Serialize(new[]
            {
                "{\"content\":\"写接口\",\"status\":\"in_progress\"}",
                "纯文本任务",
            });
            var todos228 = TodoPlugin.Parse(todoRaw228);
            var okTodo228 = todos228.Count == 2
                && todos228[0] == new TodoPlugin.TodoItem("写接口", "in_progress")
                && todos228[1] == new TodoPlugin.TodoItem("纯文本任务", "pending");

            // 对象与字符串化对象混用
            var mixed228 = TodoPlugin.Parse("[{\"content\":\"查字段\",\"status\":\"done\"},\"{\\\"content\\\":\\\"写接口\\\"}\"]");
            var okMixed228 = mixed228.Count == 2
                && mixed228[0] == new TodoPlugin.TodoItem("查字段", "completed")
                && mixed228[1] == new TodoPlugin.TodoItem("写接口", "pending");

            // 字符串化对象缺 content 仍按原有口径报错（不静默吞掉）
            var okStrict228 = false;
            try { TodoPlugin.Parse(JsonSerializer.Serialize(new[] { "{\"status\":\"pending\"}" })); }
            catch (FormatException ex) { okStrict228 = ex.Message.Contains("content", StringComparison.Ordinal); }

            var base228 = Path.Combine(Path.GetTempPath(), "skagent-e2e-228");
            var presentRaw228 = JsonSerializer.Serialize(new[]
            {
                "{\"path\":\"src/a.cs\",\"description\":\"接口\"}",
                "docs/b.md",
            });
            var deliverables228 = PresentPlugin.Parse(presentRaw228, base228);
            var okPresent228 = deliverables228.Count == 2
                && deliverables228[0].Path == Path.GetFullPath(Path.Combine(base228, "src/a.cs"))
                && deliverables228[0].Description == "接口"
                && deliverables228[1].Path == Path.GetFullPath(Path.Combine(base228, "docs/b.md"))
                && deliverables228[1].Description == "";

            Console.WriteLine($"  清单字符串化对象: {(okTodo228 ? "OK" : "FAIL")}");
            Console.WriteLine($"  对象与字符串混用: {(okMixed228 ? "OK" : "FAIL")}");
            Console.WriteLine($"  缺 content 仍报错: {(okStrict228 ? "OK" : "FAIL")}");
            Console.WriteLine($"  交付字符串化对象: {(okPresent228 ? "OK" : "FAIL")}");

            var ok228 = okTodo228 && okMixed228 && okStrict228 && okPresent228;
            Console.WriteLine($"  【测试 3.228】{(ok228 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.229 read_file 按字符预算整行分页，分段读完等同整篇读过
        //       背景：字符预算截断原先从中间挖掉一段，模型看不到被挖掉的行、也不知道从哪继续；
        //       分段读完全文后 write_file 仍以「只读过一部分」拒绝整篇覆盖。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.229】read_file 整行分页与分段覆盖");

            var dir229 = Path.Combine(Path.GetTempPath(), "skagent-e2e-229-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir229);
            bool okPage229 = false, okCoverage229 = false, okReject229 = false, okRest229 = false,
                okComplete229 = false, okWrite229 = false;
            var pages229 = 0;
            try
            {
                var file229 = Path.Combine(dir229, "big.txt");
                var lines229 = Enumerable.Range(1, 300)
                    .Select(i => $"L{i:D3}:" + new string((char)('a' + i % 26), 55))
                    .ToArray();
                File.WriteAllText(file229, string.Join("\n", lines229) + "\n", new UTF8Encoding(false));

                var reads229 = new ReadRegistry();
                var fs229 = new FileSystemPlugin(dir229, approveChanges: false, reads: reads229);

                // ① 第一页：只按整行切，提示里点明「从第 N 行继续」，返回的最后一行是完整的
                var page1 = fs229.ReadFile("big.txt");
                pages229 = 1;
                var next229 = Regex.Match(page1, @"offset=(\d+)）") is { Success: true } m229 ? int.Parse(m229.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : -1;
                var body229 = page1[..page1.IndexOf("\n\n[... 已截断", StringComparison.Ordinal)];
                okPage229 = next229 > 1
                    && page1.Contains($"从第 {next229} 行继续", StringComparison.Ordinal)
                    && body229.Length <= FileSystemPlugin.ReadMaxChars
                    && body229.Split('\n').Length == next229 - 1
                    && body229.Split('\n')[^1] == lines229[next229 - 2];

                // ② 压缩时的读取范围说明认得这段截断
                okCoverage229 = AgentService.DescribeReadCoverage(page1, 1) == $"已读 1-{next229 - 1} / 共 300 行（未读完）";

                // ③ 只读了一页就整篇覆盖：拒绝
                var rejected229 = fs229.WriteFile("big.txt", string.Join("\n", lines229) + "\n");
                okReject229 = rejected229.Contains("只读过", StringComparison.Ordinal)
                    && reads229.Check(file229) == ReadRegistry.ReadState.Partial;

                // ④ 按提示的 offset 读完剩下的页（每页同样整行、不丢行）
                var seen229 = body229.Split('\n').ToList();
                var offset229 = next229;
                while (offset229 > 0 && pages229 < 10)
                {
                    var page = fs229.ReadFile("big.txt", offset: offset229);
                    pages229++;
                    var cut = page.IndexOf("\n\n[... ", StringComparison.Ordinal);
                    seen229.AddRange((cut >= 0 ? page[..cut] : page).Split('\n'));
                    offset229 = Regex.Match(page, @"offset=(\d+)）") is { Success: true } mm
                        ? int.Parse(mm.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)
                        : 0;
                }
                okRest229 = seen229.SequenceEqual(lines229);
                okComplete229 = reads229.Check(file229) == ReadRegistry.ReadState.Complete;

                // ⑤ 各段并起来覆盖全文：整篇覆盖放行
                var rewritten229 = string.Join("\n", lines229.Select(l => l.ToUpperInvariant())) + "\n";
                fs229.WriteFile("big.txt", rewritten229);
                okWrite229 = File.ReadAllText(file229) == rewritten229;
            }
            finally
            {
                try { Directory.Delete(dir229, recursive: true); } catch { /* 清理失败不影响结果 */ }
            }

            // ⑥ 区间并集判定
            var okUnion229 = ReadRegistry.CoversAll([(1, 100), (101, 300)], 300)
                && ReadRegistry.CoversAll([(150, 300), (1, 160)], 300)
                && !ReadRegistry.CoversAll([(1, 100), (102, 300)], 300)
                && !ReadRegistry.CoversAll([(2, 300)], 300)
                && !ReadRegistry.CoversAll([], 300);

            Console.WriteLine($"  首页整行切分: {(okPage229 ? "OK" : "FAIL")}");
            Console.WriteLine($"  读取范围说明: {(okCoverage229 ? "OK" : "FAIL")}");
            Console.WriteLine($"  只读一页拒绝覆盖: {(okReject229 ? "OK" : "FAIL")}");
            Console.WriteLine($"  分页读完不丢行: {(okRest229 ? "OK" : "FAIL")}");
            Console.WriteLine($"  分段覆盖记为整篇: {(okComplete229 ? "OK" : "FAIL")}");
            Console.WriteLine($"  读完后可整篇覆盖: {(okWrite229 ? "OK" : "FAIL")}");
            Console.WriteLine($"  区间并集: {(okUnion229 ? "OK" : "FAIL")}");

            var ok229 = okPage229 && okCoverage229 && okReject229 && okRest229 && okComplete229 && okWrite229 && okUnion229;
            Console.WriteLine($"  【测试 3.229】{(ok229 ? "全部 OK" : "存在失败项")}\n");
            if (!ok229) Console.WriteLine($"    共读 {pages229} 页\n");
        }

        // -----------------------------------------------------------------
        // 3.230 edit_file 空白容错：oldText 只差缩进 / 行内空白时按文件实际缩进落地
        //       背景：模型从截断或压缩后的上下文凭记忆写 oldText，最常见的偏差是缩进，
        //       精确匹配失败后原样重试，实测一处字段改动连着两轮整批拒绝。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.230】edit_file 空白容错");

            const string File230 = "class A\n{\n        int count = 0;\n        string name = \"x\";\n}\n";

            // ① 缩进不同：命中整行区间，newText 换成文件的缩进
            var loose230 = FileSystemPlugin.WhitespaceTolerantMatch(File230,
                "  int count = 0;\n  string name = \"x\";", "  int count = 1;\n  string name = \"y\";");
            var okIndent230 = loose230 is { FirstLine: 3, LastLine: 4 }
                && File230.Substring(loose230.Start, loose230.Length) == "        int count = 0;\n        string name = \"x\";"
                && loose230.Replacement == "        int count = 1;\n        string name = \"y\";";

            // ② 行内连续空白不同同样命中
            var inner230 = FileSystemPlugin.WhitespaceTolerantMatch(File230, "string   name  =  \"x\";", "string name = \"z\";");
            var okInner230 = inner230 is { FirstLine: 4, LastLine: 4 }
                && inner230.Replacement == "        string name = \"z\";";

            // ③ 不唯一 / 太短 / 找不到：一律交回原有的「未找到」报错，不猜
            const string Dup230 = "a()\n{\n    Console.WriteLine(\"hello world\");\n    Console.WriteLine(\"hello world\");\n}\n";
            var okReject230 =
                FileSystemPlugin.WhitespaceTolerantMatch(Dup230, "Console.WriteLine(\"hello world\");", "x();") is null
                && FileSystemPlugin.WhitespaceTolerantMatch("    return;\n", "return;", "return 1;") is null
                && FileSystemPlugin.WhitespaceTolerantMatch(File230, "  long total = 100;", "  long total = 0;") is null
                && FileSystemPlugin.WhitespaceTolerantMatch(File230, "   \n  ", "x") is null;

            // ④ 端到端：edit_file 落地后内容正确、结果里说明「只差空白/缩进」
            var dir230 = Path.Combine(Path.GetTempPath(), "skagent-e2e-230-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir230);
            var okEdit230 = false;
            var editResult230 = "";
            try
            {
                var file230 = Path.Combine(dir230, "A.cs");
                File.WriteAllText(file230, File230, new UTF8Encoding(false));
                var fs230 = new FileSystemPlugin(dir230, approveChanges: false, reads: new ReadRegistry());
                fs230.ReadFile("A.cs");
                editResult230 = fs230.EditFile("A.cs",
                [
                    new FileSystemPlugin.EditOperation
                    {
                        OldText = "  int count = 0;\n  string name = \"x\";",
                        NewText = "  int count = 1;\n  string name = \"y\";",
                    },
                ]);
                okEdit230 = editResult230.Contains("只差空白/缩进", StringComparison.Ordinal)
                    && File.ReadAllText(file230) == File230.Replace("count = 0", "count = 1").Replace("\"x\"", "\"y\"");
            }
            finally
            {
                try { Directory.Delete(dir230, recursive: true); } catch { /* 清理失败不影响结果 */ }
            }

            Console.WriteLine($"  缩进差异按文件缩进替换: {(okIndent230 ? "OK" : "FAIL")}");
            Console.WriteLine($"  行内空白差异: {(okInner230 ? "OK" : "FAIL")}");
            Console.WriteLine($"  不唯一/太短/找不到不猜: {(okReject230 ? "OK" : "FAIL")}");
            Console.WriteLine($"  edit_file 端到端: {(okEdit230 ? "OK" : "FAIL")}");

            var ok230 = okIndent230 && okInner230 && okReject230 && okEdit230;
            Console.WriteLine($"  【测试 3.230】{(ok230 ? "全部 OK" : "存在失败项")}\n");
            if (!okEdit230) Console.WriteLine($"    edit_file 返回：{editResult230}\n");
        }

        // -----------------------------------------------------------------
        // 3.231 可观测性：ActivitySource / Meter「SKAgent」
        //       事件总线 → 轮/步/模型请求/工具耗时直方图与 Activity 层级；提醒与压缩直接计数。
        //       全程不改动 Activity.Current（回调同步插在对话循环里，改了会沿 async 流程漏出去）。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.231】可观测性（ActivitySource / Meter）");

            var measurements231 = new ConcurrentQueue<(string Name, double Value, Dictionary<string, object?> Tags)>();
            var activities231 = new ConcurrentQueue<Activity>();

            static Dictionary<string, object?> Tags231(ReadOnlySpan<KeyValuePair<string, object?>> tags)
            {
                var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var tag in tags) dict[tag.Key] = tag.Value;
                return dict;
            }

            using var meterListener231 = new MeterListener();
            meterListener231.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == AgentTelemetry.SourceName) listener.EnableMeasurementEvents(instrument);
            };
            meterListener231.SetMeasurementEventCallback<double>(
                (Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? _) =>
                    measurements231.Enqueue((instrument.Name, value, Tags231(tags))));
            meterListener231.SetMeasurementEventCallback<long>(
                (Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? _) =>
                    measurements231.Enqueue((instrument.Name, value, Tags231(tags))));
            meterListener231.Start();

            using var activityListener231 = new ActivityListener
            {
                ShouldListenTo = source => source.Name == AgentTelemetry.SourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity => activities231.Enqueue(activity),
            };
            ActivitySource.AddActivityListener(activityListener231);

            const string Model231 = "e2e-telemetry";
            var currentBefore231 = Activity.Current;
            var t0 = new DateTimeOffset(2026, 11, 13, 10, 0, 0, TimeSpan.FromHours(8));
            using (var hub231 = new AgentEventHub())
            using (AgentTelemetry.Observe(hub231))
            {
                hub231.Publish(new TurnStartedEvent(1, Model231) { At = t0 });
                hub231.Publish(new StepStartedEvent(1, 1) { At = t0.AddMilliseconds(10) });
                hub231.Publish(new ModelRequestStartedEvent(1, 1, 1, Model231, 5, 1000, 8000, Streaming: true) { At = t0.AddMilliseconds(20) });
                hub231.Publish(new ModelRequestFinishedEvent(1, 1, 1, "ok", 500, 10, 1) { At = t0.AddMilliseconds(520) });
                hub231.Publish(new ToolStartedEvent("call-231", "read_file", "a.txt") { At = t0.AddMilliseconds(600) });
                hub231.Publish(new ToolFinishedEvent("call-231", "read_file", IsError: false) { At = t0.AddMilliseconds(850) });
                hub231.Publish(new StepFinishedEvent(1, 1, 1) { At = t0.AddMilliseconds(900) });
                hub231.Publish(new TurnFinishedEvent(1, "ok", 10, 1) { At = t0.AddMilliseconds(1000) });
            }
            var okCurrent231 = ReferenceEquals(Activity.Current, currentBefore231);

            // 提醒计数：开着触发 fired=true，关掉后 fired=false
            NudgeGate.Reset();
            NudgeGate.Fire("status_query", true);
            NudgeGate.Configure(["status_query"], out _, out _);
            NudgeGate.Fire("status_query", true);
            NudgeGate.Reset();

            // 压缩：时长直方图 + 计数器 + 一个状态为 Error 的 agent.compaction
            AgentTelemetry.RecordCompaction("e2e-231", "summary-error", 1234, ok: false);

            meterListener231.RecordObservableInstruments();
            var all231 = measurements231.ToList();
            var spans231 = activities231.ToList();

            static bool Near(double actual, double expected) => Math.Abs(actual - expected) < 0.5;
            static bool HasTag(Dictionary<string, object?> tags, string key, object expected)
                => tags.TryGetValue(key, out var v) && Equals(v, expected);

            // ① 四类耗时直方图：时长按事件时间戳换算，与墙钟无关
            var okDurations231 =
                all231.Any(m => m.Name == "skagent.turn.duration" && Near(m.Value, 1000) && HasTag(m.Tags, "outcome", "ok"))
                && all231.Any(m => m.Name == "skagent.step.duration" && Near(m.Value, 890))
                && all231.Any(m => m.Name == "skagent.model_request.duration" && Near(m.Value, 500)
                    && HasTag(m.Tags, "model", Model231) && HasTag(m.Tags, "streaming", true))
                && all231.Any(m => m.Name == "skagent.tool.duration" && Near(m.Value, 250) && HasTag(m.Tags, "tool", "read_file"));

            // ② Activity 层级：turn → step → model_request / tool，时长与事件一致
            var turnSpan231 = spans231.FirstOrDefault(a => a.OperationName == "agent.turn" && Equals(a.GetTagItem("model"), Model231));
            var stepSpan231 = turnSpan231 is null ? null
                : spans231.FirstOrDefault(a => a.OperationName == "agent.step" && a.ParentSpanId == turnSpan231.SpanId);
            var requestSpan231 = stepSpan231 is null ? null
                : spans231.FirstOrDefault(a => a.OperationName == "agent.model_request" && a.ParentSpanId == stepSpan231.SpanId);
            var toolSpan231 = stepSpan231 is null ? null
                : spans231.FirstOrDefault(a => a.OperationName == "agent.tool" && a.ParentSpanId == stepSpan231.SpanId);
            var okSpans231 = turnSpan231 is not null && stepSpan231 is not null && requestSpan231 is not null && toolSpan231 is not null
                && Near(turnSpan231.Duration.TotalMilliseconds, 1000)
                && Near(stepSpan231.Duration.TotalMilliseconds, 890)
                && Near(requestSpan231.Duration.TotalMilliseconds, 500)
                && Near(toolSpan231.Duration.TotalMilliseconds, 250)
                && turnSpan231.Status == ActivityStatusCode.Ok
                && turnSpan231.TraceId == toolSpan231.TraceId;

            // ③ 提醒计数器带 fired 标签
            var nudges231 = all231.Where(m => m.Name == "skagent.nudges" && HasTag(m.Tags, "nudge", "status_query")).ToList();
            var okNudges231 = nudges231.Any(m => HasTag(m.Tags, "fired", true))
                && nudges231.Any(m => HasTag(m.Tags, "fired", false));

            // ④ 压缩：直方图 + 计数器 + Error 状态的 Activity
            var okCompaction231 =
                all231.Any(m => m.Name == "skagent.compaction.duration" && Near(m.Value, 1234)
                    && HasTag(m.Tags, "reason", "e2e-231") && HasTag(m.Tags, "outcome", "summary-error"))
                && all231.Any(m => m.Name == "skagent.compactions" && HasTag(m.Tags, "reason", "e2e-231"))
                && spans231.Any(a => a.OperationName == "agent.compaction" && Equals(a.GetTagItem("reason"), "e2e-231")
                    && a.Status == ActivityStatusCode.Error && Near(a.Duration.TotalMilliseconds, 1234));

            Console.WriteLine($"  耗时直方图: {(okDurations231 ? "OK" : "FAIL")}");
            Console.WriteLine($"  Activity 层级与时长: {(okSpans231 ? "OK" : "FAIL")}");
            Console.WriteLine($"  不改动 Activity.Current: {(okCurrent231 ? "OK" : "FAIL")}");
            Console.WriteLine($"  提醒计数: {(okNudges231 ? "OK" : "FAIL")}");
            Console.WriteLine($"  压缩计数与追踪: {(okCompaction231 ? "OK" : "FAIL")}");

            var ok231 = okDurations231 && okSpans231 && okCurrent231 && okNudges231 && okCompaction231;
            Console.WriteLine($"  【测试 3.231】{(ok231 ? "全部 OK" : "存在失败项")}\n");
            if (!ok231)
                Console.WriteLine($"    指标 {all231.Count} 条：{string.Join("，", all231.Select(m => $"{m.Name}={m.Value}").Distinct().Take(20))}；"
                    + $"Activity {spans231.Count} 个：{string.Join("，", spans231.Select(a => $"{a.OperationName}={a.Duration.TotalMilliseconds}"))}\n");
        }

        // -----------------------------------------------------------------
        // 3.232 会话回放：合成夹具重演 20261113-103258 的问题形态，修好后的形态里问题消失
        //       夹具是按事件脊柱手写的合成 JSONL（不含真实会话内容），见 E2ETest/Fixtures/sessions/。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.232】会话回放（SessionTimeline 认出问题、修复形态里消失）");

            var fixtureDir232 = Path.Combine(AppContext.BaseDirectory, "Fixtures", "sessions");
            var problemPath232 = Path.Combine(fixtureDir232, "replay-20261113-problem.jsonl");
            var fixedPath232 = Path.Combine(fixtureDir232, "replay-20261113-fixed.jsonl");
            var okFixture232 = File.Exists(problemPath232) && File.Exists(fixedPath232);
            var problem232 = okFixture232 ? File.ReadAllLines(problemPath232, Encoding.UTF8) : [];
            var fixed232 = okFixture232 ? File.ReadAllLines(fixedPath232, Encoding.UTF8) : [];

            var report232 = SessionTimeline.Analyze(problem232);
            var expected232 = new (string Kind, int Count)[]
            {
                (SessionTimeline.Kinds.Gap, 2),
                (SessionTimeline.Kinds.SlowRequest, 1),
                (SessionTimeline.Kinds.RequestFailed, 1),
                (SessionTimeline.Kinds.CompactionFailed, 3),
                (SessionTimeline.Kinds.CompactionChurn, 1),
                (SessionTimeline.Kinds.IntentStopped, 1),
                (SessionTimeline.Kinds.StopIgnored, 1),
                (SessionTimeline.Kinds.RepeatedQuestion, 2),
                (SessionTimeline.Kinds.StatusQueryUnfinished, 1),
            };
            var mismatched232 = expected232.Where(e => report232.Count(e.Kind) != e.Count)
                .Select(e => $"{e.Kind}={report232.Count(e.Kind)}（应为 {e.Count}）").ToList();

            // ① 问题形态：每一类问题都被认出，且数量对得上
            var okFindings232 = okFixture232 && mismatched232.Count == 0
                && report232.Findings.Count == expected232.Sum(e => e.Count);

            // ② 逐轮汇总：坏行跳过计数，两轮的请求/压缩/插话都对得上
            var okTurns232 = report232.BadLines == 1 && report232.Turns.Count == 2
                && report232.Turns[0] is { Turn: 1, Compactions: 3, Requests: 4, Outcome: "ok" }
                && report232.Turns[1] is { Turn: 2, MidTurnMessages: 1, Requests: 4 }
                && report232.Turns[0].Duration == TimeSpan.FromMinutes(14) + TimeSpan.FromMilliseconds(100);

            // ③ 停顿不把「等模型返回」「等用户作答」算进去：放宽阈值后停顿消失
            var okGapRule232 = !SessionTimeline.Analyze(problem232, TimeSpan.FromMinutes(10)).Has(SessionTimeline.Kinds.Gap);

            // ④ 修复形态：只剩一条信息性的「被叫停」，其余问题全部消失
            var fixedReport232 = SessionTimeline.Analyze(fixed232);
            var okFixed232 = okFixture232 && fixedReport232.BadLines == 0
                && fixedReport232.Findings.Count == 1
                && fixedReport232.Count(SessionTimeline.Kinds.IntentStopped) == 1
                && fixedReport232.Turns.Count == 2
                && fixedReport232.Turns[1].MidTurnMessages == 1;

            // ⑤ 报告文案：标题带会话 ID，有逐轮与发现两段，说明跳过的坏行
            var text232 = SessionTimeline.Format(report232, "replay-232");
            var verbose232 = SessionTimeline.Format(report232, "replay-232", verbose: true);
            var okFormat232 = text232.Contains("会话时间线 replay-232（2 轮，13 条发现）", StringComparison.Ordinal)
                && text232.Contains("逐轮", StringComparison.Ordinal)
                && text232.Contains("发现", StringComparison.Ordinal)
                && text232.Contains("[stop-ignored]", StringComparison.Ordinal)
                && text232.Contains("跳过 1 行", StringComparison.Ordinal)
                && !text232.Contains("事件", StringComparison.Ordinal)
                && verbose232.Contains("事件", StringComparison.Ordinal)
                && SessionTimeline.Format(fixedReport232).Contains("（没有发现停顿", StringComparison.Ordinal) is false;

            Console.WriteLine($"  夹具存在: {(okFixture232 ? "OK" : "FAIL")}");
            Console.WriteLine($"  问题形态全部认出: {(okFindings232 ? "OK" : "FAIL")}");
            Console.WriteLine($"  逐轮汇总: {(okTurns232 ? "OK" : "FAIL")}");
            Console.WriteLine($"  停顿排除等待: {(okGapRule232 ? "OK" : "FAIL")}");
            Console.WriteLine($"  修复形态问题消失: {(okFixed232 ? "OK" : "FAIL")}");
            Console.WriteLine($"  报告文案: {(okFormat232 ? "OK" : "FAIL")}");

            var ok232 = okFixture232 && okFindings232 && okTurns232 && okGapRule232 && okFixed232 && okFormat232;
            Console.WriteLine($"  【测试 3.232】{(ok232 ? "全部 OK" : "存在失败项")}\n");
            if (!ok232)
            {
                if (!okFixture232) Console.WriteLine($"    找不到夹具：{fixtureDir232}");
                if (mismatched232.Count > 0) Console.WriteLine($"    数量不符：{string.Join("，", mismatched232)}");
                if (!okFixed232)
                    Console.WriteLine($"    修复形态的发现：{string.Join("，", fixedReport232.Findings.Select(f => f.Kind))}");
                Console.WriteLine();
            }
        }

        // -----------------------------------------------------------------
        // 3.233 时间线与插件文案不漂移 + 边界
        //       时间线靠回执文案认「被叫停 / 重复提问」：直接拿 IntentionPlugin 的返回常量造记录，
        //       插件改了文案而这边没跟上，这里立刻 FAIL。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.233】时间线文案同步与边界");

            var t233 = new DateTimeOffset(2026, 11, 13, 9, 0, 0, TimeSpan.FromHours(8));
            string Line233(object record) => JsonSerializer.Serialize(record);
            string Ts233(int seconds) => t233.AddSeconds(seconds).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            List<string> IntentTurn233(string result, params string[] after)
            {
                var lines = new List<string>
                {
                    Line233(new { role = "turn/start", ts = Ts233(0), turn = 1, model = "m" }),
                    Line233(new { role = "user", ts = Ts233(1), content = "做功能" }),
                    Line233(new { role = "tool_call", ts = Ts233(2), plugin = "Intention", function = "show_intent", arguments = new { understanding = "x" } }),
                    Line233(new { role = "tool_result", ts = Ts233(3), plugin = "Intention", function = "show_intent", result, isError = false }),
                };
                lines.AddRange(after);
                return lines;
            }

            // ① 插件的「叫停」回执（执行者框选先别动 / 沟通讨论）都被认成 intent-stopped
            var stopTexts233 = new[] { IntentionPlugin.ExecutorChoiceOutcome(2)!, IntentionPlugin.DiscussExecutorMessage };
            var okStop233 = stopTexts233.All(text =>
            {
                var r = SessionTimeline.Analyze(IntentTurn233(text));
                return r.Count(SessionTimeline.Kinds.IntentStopped) == 1 && !r.Has(SessionTimeline.Kinds.RepeatedQuestion);
            });

            // ② 「已拍板又问一遍」的三种回执都被认成 repeated-question，且不误报为叫停
            var okRepeat233 = new[] { 1, 2, 3 }.All(decision =>
            {
                var r = SessionTimeline.Analyze(IntentTurn233(IntentionPlugin.ExecutorRepeatedMessage(decision)));
                return r.Count(SessionTimeline.Kinds.RepeatedQuestion) == 1 && !r.Has(SessionTimeline.Kinds.IntentStopped);
            });

            // ③ 叫停后改文件：用户没开口 → stop-ignored；用户先开口（讨论）再改 → 不报
            var editCall233 = Line233(new { role = "tool_call", ts = Ts233(5), plugin = "FileSystem", function = "FileSystem.edit_file", arguments = new { path = "a.cs" } });
            var ignored233 = SessionTimeline.Analyze(IntentTurn233(stopTexts233[0], editCall233));
            var discussed233 = SessionTimeline.Analyze(IntentTurn233(stopTexts233[0],
                Line233(new { role = "user", ts = Ts233(4), content = "定时任务在其他项目中" }), editCall233));
            var okIgnored233 = ignored233.Count(SessionTimeline.Kinds.StopIgnored) == 1
                && ignored233.Findings.First(f => f.Kind == SessionTimeline.Kinds.StopIgnored).Message.Contains("a.cs", StringComparison.Ordinal)
                && !discussed233.Has(SessionTimeline.Kinds.StopIgnored);

            // ④ 文件在轮中结束（进程中断）：进度询问之后没做完照样报
            var dangling233 = SessionTimeline.Analyze(
            [
                Line233(new { role = "turn/start", ts = Ts233(0), turn = 1, model = "m" }),
                Line233(new { role = "user", ts = Ts233(1), content = "做功能" }),
                Line233(new { role = "todo", ts = Ts233(2), items = new[] { new { content = "写接口", status = "in_progress" } } }),
                Line233(new { role = "user", ts = Ts233(3), content = "好了吗" }),
            ]);
            var okDangling233 = dangling233.Count(SessionTimeline.Kinds.StatusQueryUnfinished) == 1
                && dangling233.Turns[0].End is null;

            // ⑤ 问题去重键：全角/半角问号、空白不影响
            var okNormalize233 = SessionTimeline.NormalizeQuestion("定时任务由谁执行？")
                    == SessionTimeline.NormalizeQuestion("定时任务 由谁执行?")
                && SessionTimeline.NormalizeQuestion("  ") == "";

            // ⑥ 空输入 / 只有坏行：不抛异常，提示没有轮次记录
            var empty233 = SessionTimeline.Analyze(["", "{bad", "[1,2]"]);
            var okEmpty233 = empty233.Turns.Count == 0 && empty233.BadLines == 2
                && SessionTimeline.Format(empty233).Contains("没有轮次记录", StringComparison.Ordinal);

            // ⑦ /timeline 已登记进命令表（/help、补全候选由 3.165 统一核对）
            var okCommand233 = CommandRegistry.All.Any(c => c.Name == "/timeline");

            Console.WriteLine($"  叫停回执同步: {(okStop233 ? "OK" : "FAIL")}");
            Console.WriteLine($"  重复提问回执同步: {(okRepeat233 ? "OK" : "FAIL")}");
            Console.WriteLine($"  叫停后继续动手: {(okIgnored233 ? "OK" : "FAIL")}");
            Console.WriteLine($"  中断会话的进度询问: {(okDangling233 ? "OK" : "FAIL")}");
            Console.WriteLine($"  问题去重键: {(okNormalize233 ? "OK" : "FAIL")}");
            Console.WriteLine($"  空输入: {(okEmpty233 ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令登记: {(okCommand233 ? "OK" : "FAIL")}");

            var ok233 = okStop233 && okRepeat233 && okIgnored233 && okDangling233 && okNormalize233 && okEmpty233 && okCommand233;
            Console.WriteLine($"  【测试 3.233】{(ok233 ? "全部 OK" : "存在失败项")}\n");
        }

        await Task.CompletedTask;
    }
}
