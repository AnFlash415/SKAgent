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

// 离线用例：测试 3.212 – 3.222（由原 Program.cs 顶层语句原样搬入，执行顺序见 Program.cs）。
partial class Program
{
    static async Task Part11(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        // -----------------------------------------------------------------
        // 3.212 过程提示按宽度折行（续行仍从第 3 列开始）
        //       背景：PublishNotice 把整行直接交给 Console.WriteLine，中文长句由终端硬折——
        //       续行掉回第 0 列，看起来像另起一段，和上一条提示糊在一起（用户截图里的顶部警告）。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.212】过程提示折行（续行保持状态槽）");

            static List<string> Lines212(string text) => text.Split('\n').ToList();

            // ① 超宽提示折行，且每行（含 CJK 双宽）不超过给定宽度
            var longNotice212 = "! " + new string('中', 40);
            var lines212 = Lines212(CommandOutput.Wrap(longNotice212, 40));
            var okWidth212 = lines212.Count > 1
                && lines212.All(l => TerminalUi.DisplayWidth(l) <= 40);

            // ② 首行保留原状态槽，续行补 DetailMark（正文仍从第 3 列开始）
            var okSlot212 = lines212[0].StartsWith("! ", StringComparison.Ordinal)
                && lines212.Skip(1).All(l => l.StartsWith("  ", StringComparison.Ordinal));

            // ③ 折行不丢字（只插入换行与槽位空格）
            var okText212 = string.Concat(lines212).Replace(" ", "", StringComparison.Ordinal)
                == longNotice212.Replace(" ", "", StringComparison.Ordinal);

            // ④ 放得下的行原样返回
            var short212 = CommandOutput.Warning("短提示");
            var okShort212 = CommandOutput.Wrap(short212, 40) == short212;

            // ⑤ 没有状态槽的文本也按明细缩进，不从第 0 列硬折
            var plain212 = CommandOutput.Wrap(new string('中', 30), 20);
            var okPlain212 = plain212.Split('\n').All(l => TerminalUi.DisplayWidth(l) <= 20)
                && plain212.Split('\n').Skip(1).All(l => l.StartsWith("  ", StringComparison.Ordinal));

            // ⑥ 英文在后半行的空格处断行，不在单词中间硬切
            var english212 = CommandOutput.Wrap(
                "~ " + string.Join(' ', Enumerable.Repeat("alpha", 12)), 30);
            var okEnglish212 = english212.Split('\n').All(l => TerminalUi.DisplayWidth(l) <= 30)
                && english212.Split('\n')
                    .Select(l => l.Length > 2 ? l[2..] : "")
                    .All(body => body.Split(' ').All(word => word is "alpha" or ""));

            // ⑦ 空文本 / 宽度无效时原样返回、不抛异常
            var okEdge212 = CommandOutput.Wrap("", 10) == ""
                         && CommandOutput.Wrap("abc", 0) == "abc";

            // ⑧ 大写是新词表，小写仍要认：回滚缓冲与旧会话日志里已经按小写打印过的行，
            //    折行时续行必须照样落在第 3 列，不能退化成「整体按明细缩进」。
            var upperSlot212 = CommandOutput.Wrap("O " + new string('中', 40), 40).Split('\n');
            var lowerSlot212 = CommandOutput.Wrap("o " + new string('中', 40), 40).Split('\n');
            var okCase212 = upperSlot212[0].StartsWith("O ", StringComparison.Ordinal)
                && lowerSlot212[0].StartsWith("o ", StringComparison.Ordinal)
                && upperSlot212.Skip(1).All(l => l.StartsWith("  ", StringComparison.Ordinal))
                && lowerSlot212.Skip(1).All(l => l.StartsWith("  ", StringComparison.Ordinal))
                && CommandOutput.RunningMark == "O " && CommandOutput.SuccessMark == "V "
                && CommandOutput.FailureMark == "X ";

            Console.WriteLine($"  超宽折行: {(okWidth212 ? "OK" : "FAIL")}");
            Console.WriteLine($"  状态槽续行: {(okSlot212 ? "OK" : "FAIL")}");
            Console.WriteLine($"  折行不丢字: {(okText212 ? "OK" : "FAIL")}");
            Console.WriteLine($"  短行原样: {(okShort212 ? "OK" : "FAIL")}");
            Console.WriteLine($"  无槽文本缩进: {(okPlain212 ? "OK" : "FAIL")}");
            Console.WriteLine($"  英文按词断行: {(okEnglish212 ? "OK" : "FAIL")}");
            Console.WriteLine($"  边界不抛异常: {(okEdge212 ? "OK" : "FAIL")}");
            Console.WriteLine($"  大写槽 + 旧小写行仍识别: {(okCase212 ? "OK" : "FAIL")}");

            var ok212 = okWidth212 && okSlot212 && okText212 && okShort212
                     && okPlain212 && okEnglish212 && okEdge212 && okCase212;
            Console.WriteLine($"  【测试 3.212】{(ok212 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.213 段落节奏（块与块之间空一行，同类块贴紧）
        //       背景（用户反馈「重点是没有段落感」）：所有输出此前都直接续排——意图树贴着
        //       上面的警告、选项贴着意图树最后一行、轮末元信息贴着正文，整屏像一段连续的日志。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.213】段落节奏（块间空行 / 同类贴紧）");

            // ① 不同类块之间空一行（正文↔工具除外，见 ③）
            var okDiff213 = OutputRhythm.NeedsBlank(BlockKind.Intent, BlockKind.Choice)
                            && OutputRhythm.NeedsBlank(BlockKind.Choice, BlockKind.Meta)
                            && OutputRhythm.NeedsBlank(BlockKind.Tool, BlockKind.Notice)
                            && OutputRhythm.NeedsBlank(BlockKind.Notice, BlockKind.Intent)
                            && OutputRhythm.NeedsBlank(BlockKind.Tool, BlockKind.Intent)
                            && OutputRhythm.NeedsBlank(BlockKind.Intent, BlockKind.Text);

            // ② 同类块贴紧：连续工具行、连续提示、连续元信息
            var okSame213 = !OutputRhythm.NeedsBlank(BlockKind.Tool, BlockKind.Tool)
                            && !OutputRhythm.NeedsBlank(BlockKind.Notice, BlockKind.Notice)
                            && !OutputRhythm.NeedsBlank(BlockKind.Meta, BlockKind.Meta)
                            && !OutputRhythm.NeedsBlank(BlockKind.Text, BlockKind.Text);

            // ③ 正文 → 工具不额外留白（同一段「正在做事」）；工具 → 正文要空（那是新的交代）
            var okFlow213 = !OutputRhythm.NeedsBlank(BlockKind.Text, BlockKind.Tool)
                            && OutputRhythm.NeedsBlank(BlockKind.Tool, BlockKind.Text);

            // ④ 轮首第一块不空行
            var okFirst213 = !OutputRhythm.NeedsBlank(BlockKind.None, BlockKind.Text)
                             && !OutputRhythm.NeedsBlank(BlockKind.None, BlockKind.Tool);

            // ④b 批间空行：连续两批工具 separateSame 时也空一行（批内仍贴紧）
            //     背景（用户反馈「行距加大没生效」）：一轮 118 步、几十批读取连排成一堵墙，
            //     只加大「不同类块」的间距根本看不出来。
            var okBatch213 = OutputRhythm.GapFor(BlockKind.Tool, BlockKind.Tool, separateSame: true)
                                 == OutputRhythm.BatchGapLines
                             && OutputRhythm.GapFor(BlockKind.Tool, BlockKind.Tool) == 0
                             && OutputRhythm.GapFor(BlockKind.Tool, BlockKind.Notice, separateSame: true)
                                 == OutputRhythm.GapLines     // 不同类仍走大间距
                             && OutputRhythm.GapFor(BlockKind.None, BlockKind.Tool, separateSame: true) == 0;

            // ⑤ 非交互/管道下 Begin 不写空行（输出保持原样，空行不会被下游当成空记录）
            var origOut213 = Console.Out;
            var sw213 = new StringWriter();
            bool okSilent213;
            try
            {
                Console.SetOut(sw213);
                OutputRhythm.Reset();
                OutputRhythm.Begin(BlockKind.Text);
                OutputRhythm.Begin(BlockKind.Notice);   // 类型变了：交互终端会空一行
            }
            finally
            {
                Console.SetOut(origOut213);
            }
            okSilent213 = sw213.ToString().Length == 0;   // E2E 里栏体未启用

            // ⑥ 选项块渲染：提示行 + 每个选项一行，行间换行、末尾不换行；每行按宽度裁剪
            var opts213 = new List<OptionSpec>
            {
                new("按这个计划做（含新建定时任务 / 后台服务）"),
                new("先别动，我要讨论"),
            };
            var block213 = TerminalUi.FormatChoiceBlock(
                "（问题 1/2）", "计划里要新建执行者，请确认：", "", opts213, discuss: true, multiSelect: false, width: 24);
            var blockLines213 = block213.Split('\n');
            var okBlock213 = blockLines213.Length == 5                       // 标签条 + 提示 + 2 选项 + 讨论
                && !block213.EndsWith('\n')
                && blockLines213[0].StartsWith("（问题 1/2）", StringComparison.Ordinal)
                && blockLines213[1].StartsWith("计划里", StringComparison.Ordinal)
                // 未高亮行是「箭头位 + 空格 + 编号 + 点 + 空格」五列前缀，和画在终端上的缩进一致
                && blockLines213[2].StartsWith("  1. ", StringComparison.Ordinal)
                && blockLines213[3].StartsWith("  2. ", StringComparison.Ordinal)
                && blockLines213[^1].Contains("沟通讨论", StringComparison.Ordinal)
                && blockLines213.All(l => TerminalUi.DisplayWidth(l) <= 23);

            Console.WriteLine($"  不同类块空行: {(okDiff213 ? "OK" : "FAIL")}");
            Console.WriteLine($"  同类块贴紧: {(okSame213 ? "OK" : "FAIL")}");
            Console.WriteLine($"  正文与工具不额外留白: {(okFlow213 ? "OK" : "FAIL")}");
            Console.WriteLine($"  轮首不空行: {(okFirst213 ? "OK" : "FAIL")}");
            Console.WriteLine($"  批间空行（批内贴紧）: {(okBatch213 ? "OK" : "FAIL")}");
            Console.WriteLine($"  非交互不写空行: {(okSilent213 ? "OK" : "FAIL")}");
            Console.WriteLine($"  选项块先打印再重绘: {(okBlock213 ? "OK" : "FAIL")}");

            var ok213 = okDiff213 && okSame213 && okFlow213 && okFirst213 && okBatch213 && okSilent213 && okBlock213;
            Console.WriteLine($"  【测试 3.213】{(ok213 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.214 询问界面（对标 Claude Code 的 AskUserQuestion）
        //       ① 多选候选带缩进说明行；② 末尾「输入自定义回答」「沟通讨论」动作行；
        //       ③ 复盘页逐题列答案 + 提交/返回/取消；④ 标签条按题号标已答。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.214】询问界面（说明行 / 自定义回答 / 复盘页 / 标签条）");

            var opts214 = new List<OptionSpec>
            {
                new("任务清单（/todos）", "结构相同：标题行带进度、完成项沉底"),
                new("交付物清单（present）"),
            };

            // ① 多选：`> 1. [x] 标题` + 缩进到正文列的说明行；自定义行与讨论行都是动作行（不带勾选位）
            var layout214 = TerminalUi.BuildChoiceLayout(
                "", "这套展示还应用到哪些地方？", "", opts214,
                discuss: true, multiSelect: true, width: 60,
                addCustom: true, custom: "", highlight: 0, selected: new[] { 0 });
            var lines214 = layout214.Lines;
            var okDesc214 = lines214[0] == "这套展示还应用到哪些地方？"
                && lines214[1] == "> 1. [x] 任务清单（/todos）"
                && lines214[2] == new string(' ', 9) + "结构相同：标题行带进度、完成项沉底"
                && lines214[3] == "  2. [ ] 交付物清单（present）"
                && lines214[4].Contains(ChoiceResult.CustomLabel, StringComparison.Ordinal)
                && lines214[4].StartsWith("  3. ", StringComparison.Ordinal)
                && lines214[5].StartsWith("  4. ", StringComparison.Ordinal)
                && lines214[5].EndsWith(ChoiceResult.DiscussLabel, StringComparison.Ordinal)
                && lines214[4].Contains("[", StringComparison.Ordinal) == false  // 动作行没有勾选位
                && lines214.All(l => TerminalUi.DisplayWidth(l) <= 59);

            // ② 自定义回答写进去后，那一行显示用户敲的文字（2 个候选 + 1 行说明 → 自定义行在第 5 行）
            var typed214 = TerminalUi.BuildChoiceLayout(
                "", "问题", "", opts214, discuss: false, multiSelect: true, width: 60,
                addCustom: true, custom: "报价单也要", highlight: 2, selected: Array.Empty<int>());
            var okCustom214 = typed214.Lines[4] == "> 3. 输入自定义回答: 报价单也要"
                && typed214.HighlightLine == 4;

            // ③ 复盘页：**一题一行** `- 题干 => 答案`（多选以「、」连接），最后是三个动作。
            //    旧版把答案拆到下一行缩进 4 列，两题就占 4 行；一题一行能把预留高度压掉一半。
            var qs214 = new List<ChoiceQuestion>
            {
                new("任务清单用哪种字形？", new[] { "ASCII 标记", "照抄截图字形" }),
                new("这套展示还应用到哪些地方？", new[] { "任务清单（/todos）", "交付物清单（present）", "其它列表命令" }, multiSelect: true),
            };
            var ans214 = new List<ChoiceResult?>
            {
                ChoiceResult.Ok(new[] { 0 }),
                ChoiceResult.Ok(new[] { 0, 1, 2 }),
            };
            var review214 = TerminalUi.BuildChoiceReviewLayout(
                "[x] 字形  [x] 范围  [+] 提交", qs214, ans214, new[] { "提交答案", "返回修改", "取消" }, 0, 100);
            var rLines214 = review214.Lines;
            var okReview214 = rLines214[0].StartsWith("[x] 字形", StringComparison.Ordinal)
                && rLines214[1] == "复核答案"
                && rLines214[2] == "- 任务清单用哪种字形？ => ASCII 标记"
                && rLines214[3] == "- 这套展示还应用到哪些地方？ => 任务清单（/todos）、交付物清单（present）、其它列表命令"
                && rLines214[4] == "确认提交？"
                && rLines214[5] == "> 1. 提交答案"
                && rLines214[6] == "  2. 返回修改"
                && rLines214[7] == "  3. 取消"
                && rLines214.Count == 8
                && review214.HighlightLine == 5
                && rLines214.All(l => TerminalUi.DisplayWidth(l) <= 99);

            // ④ 标签条：未答 [ ]、已答 [x]、末尾 [+]，短标题按显示宽度截断
            var okChip214 = TerminalUi.ShortChipTitle("任务清单用哪种字形？（三者结构相同）") == "任务清..."
                && TerminalUi.DisplayWidth(TerminalUi.ShortChipTitle("任务清单用哪种字形？（三者结构相同）")) <= 10
                && TerminalUi.ShortChipTitle("范围") == "范围"
                && TerminalUi.ShortChipTitle("") == "?"
                && TerminalUi.ShortChipTitle("12345678901") == "1234567...";

            // ⑤ 单选与多选的动作行都不带勾选位；描述空时不产生说明行
            var single214 = TerminalUi.BuildChoiceLayout(
                "", "选一个", "", new List<OptionSpec> { new("甲"), new("乙", "乙的说明") },
                discuss: false, multiSelect: false, width: 40, highlight: 1);
            var okSingle214 = single214.Lines[0] == "选一个"
                && single214.Lines[1] == "  1. 甲"
                && single214.Lines[2] == "> 2. 乙"
                && single214.Lines[3] == new string(' ', 5) + "乙的说明"
                && single214.HighlightLine == 2;

            Console.WriteLine($"  说明行缩进与动作行: {(okDesc214 ? "OK" : "FAIL")}");
            Console.WriteLine($"  自定义回答回显: {(okCustom214 ? "OK" : "FAIL")}");
            Console.WriteLine($"  复盘页: {(okReview214 ? "OK" : "FAIL")}");
            Console.WriteLine($"  标签条短标题: {(okChip214 ? "OK" : "FAIL")}");
            Console.WriteLine($"  单选排版: {(okSingle214 ? "OK" : "FAIL")}");

            var ok214 = okDesc214 && okCustom214 && okReview214 && okChip214 && okSingle214;
            Console.WriteLine($"  【测试 3.214】{(ok214 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.215 执行者判定的否定写法（「无定时任务/后台服务」不等于「要建执行者」）
        //       背景：实测会话 20261112-065900——用户先选了「仅查询时计算 + 手动触发接口」，
        //       模型在 rules 里写「触发时机：手动触发接口 …（无定时任务/后台服务）」，
        //       旧判定只做子串匹配，把一句**排除**执行者的话当成「要新建执行者」，
        //       于是同一个问题被问了三次，用户反馈「一直询问定时任务的事」。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.215】执行者判定的否定写法（「无定时任务」≠「要建执行者」）");

            // ① 本会话的真实原文：括号里明确排除了两种执行者 → 不算「要新建」
            var realRules215 = "规则2【公海回收】触发时机：**手动触发接口** —— 前端进入「客户公海」Tab 时调一次 "
                + "PostExecutePublicSeaRecycle，管理员也可点「执行回收」按钮主动调用（无定时任务/后台服务）。";
            var okNegated215 = !TimeDrivenNudge.HasExecutorMarker(realRules215)
                && TimeDrivenNudge.HasNegatedExecutorMarker(realRules215)
                && !TimeDrivenNudge.NeedsExecutorConfirmation(realRules215);

            // ② 其它常见否定写法；并列项之间用 / 、和 连接时否定词同样作用于第二项
            var okOtherNegations215 =
                !TimeDrivenNudge.HasExecutorMarker("不需要 cron，用查询时计算")
                && !TimeDrivenNudge.HasExecutorMarker("不建后台服务")
                && !TimeDrivenNudge.HasExecutorMarker("没有定时任务")
                && !TimeDrivenNudge.HasExecutorMarker("无需 Hangfire 和 Quartz");

            // ③ 肯定写法仍要问：否定词不能跨子句把后半句也否掉
            var okPositives215 =
                TimeDrivenNudge.HasExecutorMarker("新建后台服务每天执行一次")
                && TimeDrivenNudge.HasExecutorMarker("不做前端，后端加定时任务")
                && TimeDrivenNudge.NeedsExecutorConfirmation("每天凌晨定时任务清理过期数据");

            // ④ LooksTimeDriven：否定执行者 ≠ 已交代执行者，闸门必须照常提醒；
            //    肯定执行者才是「已交代」，整条闸门豁免
            var okLooks215 =
                TimeDrivenNudge.LooksTimeDriven("不要定时任务，一个月没有跟进就掉公海")
                && !TimeDrivenNudge.LooksTimeDriven("用定时任务，一个月没有跟进就掉公海");

            // ⑤ 已拍板的结论写回给模型时，三种状态各有一句话，且都要求「不要再问」
            var okRepeated215 = Enumerable.Range(1, 3).All(d =>
                IntentionPlugin.ExecutorRepeatedMessage(d).Contains("不要", StringComparison.Ordinal));

            // ⑥ DeclaresQueryOnly：明确了查询时计算且没提执行者才算；同时又提「新建执行者」的不算
            var okDeclares215 = TimeDrivenNudge.DeclaresQueryOnly("仅查询时计算、不落库", "")
                && !TimeDrivenNudge.DeclaresQueryOnly("仅查询时计算" + "，另外新建后台服务", "")
                && !TimeDrivenNudge.DeclaresQueryOnly("新建后台服务每天跑", "");

            Console.WriteLine($"  否定写法不触发确认: {(okNegated215 ? "OK" : "FAIL")}");
            Console.WriteLine($"  其它否定写法: {(okOtherNegations215 ? "OK" : "FAIL")}");
            Console.WriteLine($"  肯定写法仍要确认: {(okPositives215 ? "OK" : "FAIL")}");
            Console.WriteLine($"  时间驱动闸门（否定不豁免）: {(okLooks215 ? "OK" : "FAIL")}");
            Console.WriteLine($"  已拍板结论写回: {(okRepeated215 ? "OK" : "FAIL")}");
            Console.WriteLine($"  查询时计算声明判定: {(okDeclares215 ? "OK" : "FAIL")}");

            var ok215 = okNegated215 && okOtherNegations215 && okPositives215
                && okLooks215 && okRepeated215 && okDeclares215;
            Console.WriteLine($"  【测试 3.215】{(ok215 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.216 用户已拍板的决策有确定性载体（DecisionLog + <decisions> 摘要块）
        //       背景：实测会话 20261112-083427——用户用 ask_questions 明确选了
        //       「仅查询时计算 + 提供刷新公海按钮，由人工或前端触发」，答案随第 12 步的压缩
        //       消失；之后 14 份摘要全部继承压缩前的「尚未确认…下一步调用 clarify」，正文
        //       96 步一字未变。模型于是实现了用户明确否掉的 CustomerPublicScanWorker
        //       （每天 02:00 的 BackgroundService），并在交付说明里把它写成规则的「真正的执行者」。
        //       根因：文件清单/构建结论/任务清单都有程序维护的块，唯独「用户拍板了什么」只有
        //       会被摘要改写的模型正文。这里守住新的三道载体：活实例、摘要块、会话行。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.216】用户已拍板的决策有确定性载体（DecisionLog + decisions 块）");

            // ① 记录与去重：同一问题重复回答以最后一次为准，且移到末尾
            var log216 = new DecisionLog();
            var recorded216 = new List<DecisionLog.Decision>();
            log216.OnRecorded = d => recorded216.Add(d);
            var okRecord216 = log216.Record("掉公海由谁执行？", "定时任务每天扫描")
                && log216.Record("保护期起算点？", "最近一次报价的创建时间")
                && log216.Record("掉公海由谁执行？", "仅查询时计算 + 手动触发按钮")
                && log216.Count == 2
                && log216.Items[0].Question == "保护期起算点？"        // 早期那条被移到末尾
                && log216.Items[1].Answer.Contains("仅查询时计算", StringComparison.Ordinal)
                && recorded216.Count == 3                              // 每次答案变化都落盘
                && !log216.Record("掉公海由谁执行？", "仅查询时计算 + 手动触发按钮"); // 答案未变不重复

            // ② 空文本与换行规范化
            var okNormalize216 = !log216.Record("  ", "有答案")
                && !log216.Record("有问题", "   ")
                && new DecisionLog().Record("多行\n问题", "多行\r\n答案")
                && new DecisionLog().Record("问", "答");
            var multi216 = new DecisionLog();
            multi216.Record("多行\n问题", "多行\r\n答案");
            var okNormalize216b = multi216.Items[0].Question == "多行 问题"
                && multi216.Items[0].Answer == "多行 答案"
                && DecisionLog.Normalize(new string('长', 500), 20).EndsWith("…", StringComparison.Ordinal)
                && DecisionLog.Normalize(new string('长', 500), 20).Length == 20;

            // ③ 摘要块：渲染 → 解析往返一致；空列表不产生块
            var block216 = DecisionLog.FormatBlock(log216.Items);
            var parsed216 = DecisionLog.ParseBlock(block216);
            var okBlock216 = block216.StartsWith("\n\n<decisions>", StringComparison.Ordinal)
                && block216.Contains("不要再当成待确认事项", StringComparison.Ordinal)
                && DecisionLog.FormatBlock([]) == ""
                && parsed216.Count == log216.Count
                && parsed216[0].Question == log216.Items[0].Question
                && parsed216[0].Answer == log216.Items[0].Answer
                && DecisionLog.ParseBlock("没有块").Count == 0
                && DecisionLog.ParseBlock("<decisions>\n- 残缺没有箭头\n</decisions>").Count == 0;

            // ④ 剥离：StripDecisions 幂等，StripProgramBlocks 把决策块与其它程序块一起清零
            var stuffed216 = "## 进度\n正文\n" + block216 + "\n\n<task-state>\n- [v] x\n</task-state>";
            var okStrip216 = AgentService.StripDecisions(stuffed216) is var s216
                && !s216.Contains("<decisions>", StringComparison.Ordinal)
                && s216.Contains("## 进度", StringComparison.Ordinal)
                && AgentService.StripDecisions(AgentService.StripDecisions(stuffed216)) == s216
                && !AgentService.StripProgramBlocks(stuffed216).Contains("<decisions>", StringComparison.Ordinal)
                && !AgentService.StripProgramBlocks(stuffed216).Contains("<task-state>", StringComparison.Ordinal);

            // ⑤ 会话行回放：role="decision" 行恢复为决策，同一问题后出现的覆盖先出现的，坏行跳过
            var lines216 = new[]
            {
                "{\"role\":\"decision\",\"question\":\"掉公海由谁执行？\",\"answer\":\"新建定时任务\"}",
                "{ 坏行",
                "{\"role\":\"user\",\"content\":\"你好\"}",
                "{\"role\":\"decision\",\"question\":\"掉公海由谁执行？\",\"answer\":\"仅查询时计算 + 手动触发\"}",
                "{\"role\":\"decision\",\"question\":\"起算点？\",\"answer\":\"最近一次报价的创建时间\"}",
            };
            var restored216 = DecisionLog.ParseFromLines(lines216);
            var okLines216 = restored216.Count == 2
                && restored216[0].Question == "掉公海由谁执行？"
                && restored216[0].Answer == "仅查询时计算 + 手动触发"     // 后者覆盖前者
                && restored216[1].Question == "起算点？"
                && DecisionLog.ParseFromLines(null).Count == 0
                && DecisionLog.ParseFromLines(["{ 坏行"]).Count == 0;

            // ⑥ 从旧摘要继承：实例已有的问题优先，不被摘要里的旧答案覆盖
            var merged216 = new DecisionLog();
            merged216.Record("掉公海由谁执行？", "仅查询时计算 + 手动触发");
            merged216.MergeFromSummary(block216);   // 摘要里是「仅查询时计算 + 手动触发按钮」同题
            var okMerge216 = merged216.Count == 2
                && merged216.Items.Single(d => d.Question == "掉公海由谁执行？")
                    .Answer == "仅查询时计算 + 手动触发"
                && merged216.Items.Any(d => d.Question == "保护期起算点？");

            // ⑦ 上限：超过 MaxEntries 丢弃最早的
            var capped216 = new DecisionLog();
            for (var i = 0; i < DecisionLog.MaxEntries + 5; i++) capped216.Record($"Q{i}", $"A{i}");
            var okCap216 = capped216.Count == DecisionLog.MaxEntries
                && capped216.Items[^1].Question == $"Q{DecisionLog.MaxEntries + 4}"
                && capped216.Items[0].Question == "Q5";

            // ⑧ ClarifyPlugin 真的会记账（非交互下按默认项作答，与模型当时看到的回执一致）
            var logFromAsk216 = new DecisionLog();
            var ask216 = new ClarifyPlugin(logFromAsk216);
            ask216.AskQuestions(new List<ClarifyPlugin.QuestionSpec>
            {
                new() { Prompt = "掉公海由谁执行？", Options = new List<OptionSpec> { "新建定时任务", "仅查询时计算 + 手动触发按钮" }, DefaultIndex = 1 },
                new() { Prompt = "起算点？", Options = new List<OptionSpec> { "创建时间", "最近一次报价的创建时间" }, DefaultIndex = 1 },
            });
            var okAsk216 = logFromAsk216.Count == 2
                && logFromAsk216.Items[0].Answer == "仅查询时计算 + 手动触发按钮"
                && logFromAsk216.Items[1].Answer == "最近一次报价的创建时间";

            var clarify216 = new ClarifyPlugin(logFromAsk216);
            clarify216.Clarify("是否新建后台服务？", new[] { new OptionSpec("不新建，只用查询时计算"), new OptionSpec("新建后台服务") });
            var okClarify216 = logFromAsk216.Count == 3
                && logFromAsk216.Items[^1].Question == "是否新建后台服务？"
                && logFromAsk216.Items[^1].Answer == "不新建，只用查询时计算";

            // ⑨ 不传决策簿时行为不变（默认构造仍可用，E2E 1.10 的老路径不能坏）
            var okNullLog216 = new ClarifyPlugin().AskQuestions(new List<ClarifyPlugin.QuestionSpec>
            {
                new() { Prompt = "问", Options = new List<OptionSpec> { "是", "否" } },
            }).Contains("用户回答了全部 1 个问题", StringComparison.Ordinal);

            Console.WriteLine($"  记录/去重/最新优先: {(okRecord216 ? "OK" : "FAIL")}");
            Console.WriteLine($"  空文本与换行规范化: {(okNormalize216 && okNormalize216b ? "OK" : "FAIL")}");
            Console.WriteLine($"  摘要块渲染与解析往返: {(okBlock216 ? "OK" : "FAIL")}");
            Console.WriteLine($"  剥离决策块（含 StripProgramBlocks）: {(okStrip216 ? "OK" : "FAIL")}");
            Console.WriteLine($"  会话行回放: {(okLines216 ? "OK" : "FAIL")}");
            Console.WriteLine($"  从旧摘要继承（实例优先）: {(okMerge216 ? "OK" : "FAIL")}");
            Console.WriteLine($"  上限 {DecisionLog.MaxEntries} 条: {(okCap216 ? "OK" : "FAIL")}");
            Console.WriteLine($"  ask_questions 记账: {(okAsk216 ? "OK" : "FAIL")}");
            Console.WriteLine($"  clarify 记账: {(okClarify216 ? "OK" : "FAIL")}");
            Console.WriteLine($"  不传决策簿时行为不变: {(okNullLog216 ? "OK" : "FAIL")}");

            var ok216 = okRecord216 && okNormalize216 && okNormalize216b && okBlock216 && okStrip216
                && okLines216 && okMerge216 && okCap216 && okAsk216 && okClarify216 && okNullLog216;
            Console.WriteLine($"  【测试 3.216】{(ok216 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.217 缺少必填参数给可操作中文（ToolArgumentException「缺少必填参数」）
        //       背景：实测会话 20261112-083427 第 108 步，模型调 replace_in_files 只传了
        //       find/glob 没传 replace，收到的是裸报错
        //       「调用失败: 缺少必填参数 'replace'」，
        //       既不知道哪些参数必填、也不知道工具根本没执行，于是同一组参数原样重试了两次。
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.217】缺少必填参数给可操作中文（缺少必填参数）");
        {
            // 探针：与真实 replace_in_files 同形（find / replace 必填）。
            // 插件名显式写成 FileSystemPlugin——CreateFromObject 默认按类型名注册，
            // 而调用里的 PluginName 是 FileSystemPlugin，取不到函数元数据就拿不到必填清单。
            var kernel217 = new ToolRegistry();
            kernel217.Plugins.Add(ToolPlugin.FromObject(
                new ReplaceProbe217(), "FileSystemPlugin"));

            var missingEx217 = new ToolArgumentException("缺少必填参数 'replace'。");

            // ① 有 Kernel：点名缺失参数、列出全部必填、给出正确形状，并说明未执行
            var partialCall217 = new FunctionCallContent(
                "replace_in_files", "FileSystemPlugin", "call_217a",
                new ToolArguments { ["find"] = "旧字段", ["glob"] = "*.cs" })
            {
                Exception = missingEx217,
            };
            var text217 = InvalidToolArgs.BuildFailureText(kernel217, partialCall217) ?? "";
            var okKernel217 = text217.StartsWith("调用失败: ", StringComparison.Ordinal)
                && text217.Contains("缺少必填参数 `replace`", StringComparison.Ordinal)
                && text217.Contains("未执行", StringComparison.Ordinal)
                && text217.Contains("`find`", StringComparison.Ordinal)
                && text217.Contains("`replace`", StringComparison.Ordinal)
                && text217.Contains("dryRun", StringComparison.Ordinal)
                && text217.Contains("不要原样重试", StringComparison.Ordinal)
                && !text217.Contains("转义", StringComparison.Ordinal);   // 不是 JSON 语法问题

            // ② 只有异常（没有 ToolRegistry 元数据，catch 路径）：仍点名缺失参数并给出形状
            var textNoKernel217 = InvalidToolArgs.BuildFailureText("FileSystemPlugin.replace_in_files", missingEx217) ?? "";
            var okNoKernel217 = textNoKernel217.Contains("`replace`", StringComparison.Ordinal)
                && textNoKernel217.Contains("find", StringComparison.Ordinal)
                && textNoKernel217.Contains("未执行", StringComparison.Ordinal);

            // ③ catch 里传入的异常（未挂在 call 上）同样分流；InnerException 链也能识别
            var bareCall217 = new FunctionCallContent(
                "replace_in_files", "FileSystemPlugin", "call_217b",
                new ToolArguments { ["find"] = "x", ["replace"] = "y" });
            var okCatch217 = (InvalidToolArgs.BuildFailureText(kernel217, bareCall217, missingEx217) ?? "")
                    .Contains("缺少必填参数", StringComparison.Ordinal)
                && (InvalidToolArgs.BuildFailureText(kernel217, bareCall217,
                        new InvalidOperationException("outer", missingEx217)) ?? "")
                    .Contains("缺少必填参数", StringComparison.Ordinal);

            // ④ 参数名抽取：单引号 / 双引号 / 无参数名 / 另一个措辞
            var okExtract217 = InvalidToolArgs.ExtractMissingParameter("缺少必填参数 'replace'。") == "replace"
                && InvalidToolArgs.ExtractMissingParameter("缺少必填参数 \"edits\"。") == "edits"
                && InvalidToolArgs.ExtractMissingParameter("缺少必填参数") == ""
                && InvalidToolArgs.ExtractMissingParameter("")
                    is var empty217 && empty217 == ""
                && InvalidToolArgs.ExtractMissingParameter("Missing argument for function parameter 'name'.") == "name"   // 历史英文文案仍可解析
                && InvalidToolArgs.IsMissingArgument(new ToolArgumentException("缺少必填参数 'path'。"))
                && InvalidToolArgs.IsMissingArgument(
                    new ToolArgumentException("No argument was provided for the function parameter 'path'."));

            // ⑤ 其它异常不受影响：非参数类仍返回 null，JSON 语法错仍走转义指引
            var okOthers217 = !InvalidToolArgs.IsMissingArgument(new ToolArgumentException(ToolArgumentException.InvalidJsonMessage))
                && InvalidToolArgs.BuildFailureText("read_file", new InvalidOperationException("权限不足")) is null
                && (InvalidToolArgs.BuildFailureText("write_file",
                        new ToolArgumentException(ToolArgumentException.InvalidJsonMessage)) ?? "")
                    .Contains("转义", StringComparison.Ordinal);

            // ⑥ 首行仍是「调用失败: 」，ToolFailure 照常记成失败（/stats、isError、失败护栏一致）
            var okFailure217 = ToolFailure.IsFailure("replace_in_files", text217)
                && ToolFailure.IsFailure("replace_in_files", textNoKernel217);

            Console.WriteLine($"  有 ToolRegistry 时点名必填并给形状: {(okKernel217 ? "OK" : "FAIL")}");
            Console.WriteLine($"  无 ToolRegistry 元数据时仍可诊断: {(okNoKernel217 ? "OK" : "FAIL")}");
            Console.WriteLine($"  catch 传入的异常也能分流: {(okCatch217 ? "OK" : "FAIL")}");
            Console.WriteLine($"  参数名抽取: {(okExtract217 ? "OK" : "FAIL")}");
            Console.WriteLine($"  其它异常不受影响: {(okOthers217 ? "OK" : "FAIL")}");
            Console.WriteLine($"  ToolFailure 仍判为失败: {(okFailure217 ? "OK" : "FAIL")}");

            var ok217 = okKernel217 && okNoKernel217 && okCatch217 && okExtract217 && okOthers217 && okFailure217;
            Console.WriteLine($"  【测试 3.217】{(ok217 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.218 结论已拍板却没摆进计划（DecisionNudge 第二道防线）
        //       背景：DecisionLog 保证答案压缩后仍在上下文里，但「在上下文里」不等于「按它做」。
        //       用户已通过 clarify / ask_questions 定下执行者（要不要定时任务 / 后台服务 /
        //       只做查询时计算），模型却直接开写——此时跑偏的代价是「按用户否掉的方案把功能做完」，
        //       所以它在**第一处写操作**就拦，比通用的「先出计划」（第二处）更早。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.218】结论已拍板却没摆进计划（DecisionNudge）");

            var executorDecision218 = new DecisionLog.Decision(
                "掉公海由谁执行？", "仅查询时计算 + 提供「刷新公海」按钮，由人工或前端定时触发");
            var quoteDecision218 = new DecisionLog.Decision(
                "保护期起算点？", "最近一次报价的创建时间；客户 1 个月没有跟进就掉公海");
            var negated218 = new DecisionLog.Decision(
                "要不要加执行者？", "无定时任务/后台服务，只做手动触发接口");
            var trivial218 = new DecisionLog.Decision(
                "改哪个文件？", "CustomerPublicService.cs");

            // ① 方案级判定：执行者 / 否定执行者 / 时间驱动语义都算；只问改哪儿的琐碎确认不算
            var okLevel218 = DecisionNudge.LooksPlanLevel(executorDecision218)
                && DecisionNudge.LooksPlanLevel(quoteDecision218)   // 「N 个月…」区间规则
                && DecisionNudge.LooksPlanLevel(negated218)
                && !DecisionNudge.LooksPlanLevel(trivial218)
                && DecisionNudge.PickPlanLevel([executorDecision218, trivial218, negated218]).Count == 2;
            Console.WriteLine($"  方案级判定: {(okLevel218 ? "OK" : "FAIL")}");

            // ② 触发条件：第一处写操作、未出计划、未提醒过、且确有方案级结论
            var all218 = new[] { executorDecision218, quoteDecision218, trivial218 };
            var okTrigger218 =
                DecisionNudge.HintFor(all218, plannedThisTurn: false, writesWithoutPlan: 1, nudged: false) is not null
                && DecisionNudge.HintFor(all218, plannedThisTurn: false, writesWithoutPlan: 0, nudged: false) is null
                && DecisionNudge.HintFor(all218, plannedThisTurn: true, writesWithoutPlan: 3, nudged: false) is null
                && DecisionNudge.HintFor(all218, plannedThisTurn: false, writesWithoutPlan: 3, nudged: true) is null
                && DecisionNudge.HintFor([trivial218], plannedThisTurn: false, writesWithoutPlan: 1, nudged: false) is null
                && DecisionNudge.HintFor(null, plannedThisTurn: false, writesWithoutPlan: 1, nudged: false) is null
                && DecisionNudge.HintFor([], plannedThisTurn: false, writesWithoutPlan: 1, nudged: false) is null;
            Console.WriteLine($"  触发条件（1 处即拦、已出计划/已提醒/非方案级不打扰）: {(okTrigger218 ? "OK" : "FAIL")}");

            // ③ 文案：把结论原文摆出来，要求逐条落到 rules 里，并明确不得新增用户否掉的执行者
            var hint218 = DecisionNudge.HintFor(all218, false, 1, false) ?? "";
            var okFormat218 = hint218.Contains(executorDecision218.Answer, StringComparison.Ordinal)
                && hint218.Contains(executorDecision218.Question, StringComparison.Ordinal)
                && hint218.Contains("show_intent", StringComparison.Ordinal)
                && hint218.Contains("绝不能新增后台服务或定时任务", StringComparison.Ordinal)
                && hint218.Contains("回退", StringComparison.Ordinal)
                && hint218.StartsWith("⚠ 用户已经通过 clarify / ask_questions 给出了方案级结论", StringComparison.Ordinal);
            Console.WriteLine($"  文案含结论原文与硬约束: {(okFormat218 ? "OK" : "FAIL")}");

            // ④ 注入识别：新文案必须被 IsInjectedPrompt 认成系统注入（否则压缩会把它当成用户指令）
            var okMarker218 = AgentService.IsInjectedPrompt(hint218)
                && DecisionNudge.ConsoleLine(2).Contains("2 条", StringComparison.Ordinal);
            Console.WriteLine($"  注入标记可识别 + 终端提示: {(okMarker218 ? "OK" : "FAIL")}");

            var ok218 = okLevel218 && okTrigger218 && okFormat218 && okMarker218;
            Console.WriteLine($"  【测试 3.218】{(ok218 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.219 上下文估算校准（ContextCalibration）
        //       背景：字符估算（中文算 2）对多数模型高估 1.3–1.9 倍，压缩阈值按它判断，
        //       「75% 才压」在真实用量四五成时就触发（实测一个会话压 14 次）。
        //       现在每次主对话请求后用网关真实 prompt_tokens 校准，阈值按 token 口径判断。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.219】上下文估算校准（ContextCalibration）");

            // ① 未观测 / 换模型：原样返回（偏保守，至多多压一次）
            var cal219 = new ContextCalibration();
            var okFallback219 = cal219.ToTokens(90_000, "m1") == 90_000
                && cal219.ToUnits(40_800, "m1") == 40_800
                && cal219.RatioFor("m1") is null;
            Console.WriteLine($"  未观测时退回原始估算: {(okFallback219 ? "OK" : "FAIL")}");

            // ② 观测后按比值折算；模型名大小写/空白不敏感；别的模型不套用
            var okObserve219 = cal219.Observe("m1", 100_000, 60_000)
                && cal219.ToTokens(150_000, " M1 ") == 90_000
                && cal219.ToUnits(40_800, "m1") == 68_000
                && cal219.ToTokens(150_000, "m2") == 150_000;
            Console.WriteLine($"  按真实用量折算、按模型隔离: {(okObserve219 ? "OK" : "FAIL")}");

            // ③ 同模型平滑：新样本占一半；换模型直接以新样本为准
            cal219.Observe("m1", 100_000, 80_000);   // 0.6 → 0.7
            var smoothed219 = cal219.RatioFor("m1") ?? 0;
            cal219.Observe("m2", 10_000, 25_000);    // 换模型：2.5，不与 m1 平滑
            var okSmooth219 = Math.Abs(smoothed219 - 0.7) < 1e-9
                && Math.Abs((cal219.RatioFor("m2") ?? 0) - 2.5) < 1e-9
                && cal219.RatioFor("m1") is null;
            Console.WriteLine($"  同模型平滑、换模型重置: {(okSmooth219 ? "OK" : "FAIL")}");

            // ④ 噪声与异常：样本太小 / 无 usage / 空模型不采信；极端比值夹在 [Min, Max]
            var cal219b = new ContextCalibration();
            var okGuard219 = !cal219b.Observe("m", ContextCalibration.MinSampleUnits - 1, 500)
                && !cal219b.Observe("m", 50_000, 0)
                && !cal219b.Observe(" ", 50_000, 30_000)
                && cal219b.RatioFor("m") is null
                && cal219b.Observe("m", 50_000, 1)
                && cal219b.RatioFor("m") == ContextCalibration.MinRatio;
            cal219b.Reset();
            cal219b.Observe("m", 10_000, 1_000_000);
            okGuard219 = okGuard219 && cal219b.RatioFor("m") == ContextCalibration.MaxRatio;
            cal219b.Reset();
            okGuard219 = okGuard219 && cal219b.RatioFor("m") is null;
            Console.WriteLine($"  小样本/无用量不采信、比值夹取、Reset: {(okGuard219 ? "OK" : "FAIL")}");

            var ok219 = okFallback219 && okObserve219 && okSmooth219 && okGuard219;
            Console.WriteLine($"  【测试 3.219】{(ok219 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.220 系统提示延迟刷新（SystemPromptRefresh）
        //       背景：todo_write / 决策记账在轮内立即重建系统提示，其后整段历史的前缀缓存全部失效
        //       （实测有 todo 更新的轮次缓存命中率 74.1%，没有的 82.3%）。现在轮内只登记、轮末统一重建。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.220】系统提示延迟刷新（SystemPromptRefresh）");

            // ① 空闲时立即重建，不留标记
            var refresh220 = new SystemPromptRefresh();
            var okIdle220 = refresh220.Request(inTurn: false) && !refresh220.IsPending && !refresh220.TakePending();
            Console.WriteLine($"  空闲时立即重建: {(okIdle220 ? "OK" : "FAIL")}");

            // ② 轮内只登记；多次登记合并成一次，取走后清空
            var okDefer220 = !refresh220.Request(inTurn: true)
                && !refresh220.Request(inTurn: true)
                && refresh220.IsPending
                && refresh220.TakePending()
                && !refresh220.TakePending();
            Console.WriteLine($"  轮内延迟、合并、取走一次: {(okDefer220 ? "OK" : "FAIL")}");

            // ③ 期间若已完整重建（Clear），轮末不再重复重建
            refresh220.Request(inTurn: true);
            refresh220.Clear();
            var okClear220 = !refresh220.IsPending && !refresh220.TakePending();
            Console.WriteLine($"  已完整重建则作废: {(okClear220 ? "OK" : "FAIL")}");

            // ④ 分节说明是固定文案（不随清单内容变化，才不会反过来破坏缓存）
            var note220 = AgentService.VolatileSectionNote("最近一次 todo_write 传入的清单");
            var okNote220 = note220.Contains("每轮结束时刷新", StringComparison.Ordinal)
                && note220.Contains("todo_write", StringComparison.Ordinal)
                && note220 == AgentService.VolatileSectionNote("最近一次 todo_write 传入的清单");
            Console.WriteLine($"  分节说明文案固定: {(okNote220 ? "OK" : "FAIL")}");

            var ok220 = okIdle220 && okDefer220 && okClear220 && okNote220;
            Console.WriteLine($"  【测试 3.220】{(ok220 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.221 热路径优化不改语义
        //       编码识别改为先校验再解码（GBK 不再走异常）、通配符正则缓存、grep 按行区间匹配、
        //       回滚缓冲折行缓存、会话文件头只检查一次。这里守住「结果与优化前完全一致」。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.221】热路径优化不改语义（编码/通配符/grep/回滚折行/会话文件头）");

            // ① 编码识别：合法 UTF-8 → 无 BOM UTF-8；GBK、超长编码、编码后的代理项都回退 GBK（与严格解码一致）
            var gbk221 = Encoding.GetEncoding("GBK");
            var utf8Dec221 = FileSystemPlugin.DecodeWithEncoding(Encoding.UTF8.GetBytes("中文 abc"));
            var gbkDec221 = FileSystemPlugin.DecodeWithEncoding(gbk221.GetBytes("中文 abc"));
            var overlong221 = FileSystemPlugin.DecodeWithEncoding([0x61, 0xC0, 0xAF]);
            var surrogate221 = FileSystemPlugin.DecodeWithEncoding([0xED, 0xA0, 0x80]);
            var empty221 = FileSystemPlugin.DecodeWithEncoding([]);
            var okDecode221 = utf8Dec221.Text == "中文 abc" && utf8Dec221.Encoding is UTF8Encoding
                    && utf8Dec221.Encoding.GetPreamble().Length == 0
                && gbkDec221.Text == "中文 abc" && gbkDec221.Encoding.CodePage == 936
                && overlong221.Encoding.CodePage == 936
                && surrogate221.Encoding.CodePage == 936
                && empty221.Text == "" && empty221.Encoding is UTF8Encoding;
            Console.WriteLine($"  UTF-8 校验与 GBK 回退: {(okDecode221 ? "OK" : "FAIL")}");

            // ② 通配符：缓存命中前后结果一致；超过缓存上限被清空后仍然正确；正则元字符按字面匹配
            static bool GlobCases221() =>
                FileSystemPlugin.GlobMatch("**/*.cs", "a/b/C.cs")
                && FileSystemPlugin.GlobMatch("**/*.cs", "C.cs")
                && FileSystemPlugin.GlobMatch("*.CS", "x/y/z.cs")
                && !FileSystemPlugin.GlobMatch("src/*.cs", "src/a/b.cs")
                && FileSystemPlugin.GlobMatch("a+b(1).txt", "dir/a+b(1).txt")
                && !FileSystemPlugin.GlobMatch("a+b(1).txt", "dir/aab1.txt")
                && FileSystemPlugin.GlobMatch("file?.md", "file1.md")
                && !FileSystemPlugin.GlobMatch("", "a.cs");
            var okGlobFirst221 = GlobCases221();
            var okGlobCached221 = GlobCases221();
            for (var i = 0; i < 300; i++) FileSystemPlugin.GlobMatch($"evict{i}*.txt", "x.txt");
            var okGlob221 = okGlobFirst221 && okGlobCached221 && GlobCases221();
            Console.WriteLine($"  通配符缓存前后一致: {(okGlob221 ? "OK" : "FAIL")}");

            // ③ 行区间切分与 Split('\n') 一一对应（含空串、末尾换行、连续空行）
            var ranges221 = new List<(int Start, int Length)>();
            var okSplit221 = true;
            foreach (var s in new[] { "", "a", "a\n", "\n\nb", "x\ny\nz", "\n" })
            {
                FileSystemPlugin.SplitLineRanges(s, ranges221);
                var expected = s.Split('\n');
                okSplit221 &= ranges221.Count == expected.Length
                    && ranges221.Select(r => s.Substring(r.Start, r.Length)).SequenceEqual(expected);
            }
            Console.WriteLine($"  行区间切分等价 Split: {(okSplit221 ? "OK" : "FAIL")}");

            // ④ grep：CRLF / 单独 CR / GBK 文件的行号、上下文与计数不变
            var grepDir221 = Path.Combine(Path.GetTempPath(), "skagent-e2e-221-" + Guid.NewGuid().ToString("N")[..8]);
            bool okGrep221;
            try
            {
                Directory.CreateDirectory(grepDir221);
                File.WriteAllText(Path.Combine(grepDir221, "crlf.txt"), "alpha\r\n  needle one  \r\nbeta\r\nneedle two\r\n");
                File.WriteAllText(Path.Combine(grepDir221, "cr.txt"), "x\rneedle cr\ry");
                File.WriteAllBytes(Path.Combine(grepDir221, "gbk.txt"), gbk221.GetBytes("第一行\nneedle 中文\n"));
                var fs221 = new FileSystemPlugin(grepDir221);
                var content221 = fs221.Grep("needle", glob: "crlf.txt", context: 1);
                var count221 = fs221.Grep("needle", outputMode: "count");
                var gbkHit221 = fs221.Grep("needle 中文", glob: "gbk.txt");
                okGrep221 = content221.Contains("crlf.txt-1- alpha", StringComparison.Ordinal)
                    && content221.Contains("crlf.txt:2: needle one", StringComparison.Ordinal)
                    && content221.Contains("crlf.txt-3- beta", StringComparison.Ordinal)
                    && content221.Contains("crlf.txt:4: needle two", StringComparison.Ordinal)
                    && count221.Contains("crlf.txt: 2 处", StringComparison.Ordinal)
                    && count221.Contains("cr.txt: 1 处", StringComparison.Ordinal)
                    && count221.Contains("gbk.txt: 1 处", StringComparison.Ordinal)
                    && gbkHit221.Contains("gbk.txt:2: needle 中文", StringComparison.Ordinal);
                if (!okGrep221)
                    Console.WriteLine($"    content:\n{content221}\n    count:\n{count221}\n    gbk:\n{gbkHit221}");
            }
            finally
            {
                try { Directory.Delete(grepDir221, recursive: true); } catch { }
            }
            Console.WriteLine($"  grep 行号/上下文/计数不变: {(okGrep221 ? "OK" : "FAIL")}");

            // ⑤ 回滚折行缓存：换宽度、淘汰旧行、清空后的结果都与全新缓冲逐行折出来的一致
            static ScrollbackBuffer Filled221(int cap, int lines)
            {
                var b = new ScrollbackBuffer(cap);
                for (var i = 0; i < lines; i++)
                    b.Append($"\x1b[31m第{i}行 0123456789abcdef\x1b[0m\n");
                b.Append("未提交的当前行");
                return b;
            }
            static bool SameRows221(List<ScrollbackBuffer.VisualRow> a, List<ScrollbackBuffer.VisualRow> b)
                => a.Count == b.Count && a.SequenceEqual(b);
            var sb221 = Filled221(5, 3);
            sb221.BuildRowsWithLines(12);                       // 先按 12 列缓存
            var okWrap221 = SameRows221(sb221.BuildRowsWithLines(7), Filled221(5, 3).BuildRowsWithLines(7))
                && SameRows221(sb221.BuildRowsWithLines(12), Filled221(5, 3).BuildRowsWithLines(12));
            for (var i = 3; i < 9; i++)                         // 超出容量：旧行淘汰，缓存同步移位
                sb221.Append($"\x1b[31m第{i}行 0123456789abcdef\x1b[0m\n");
            var fresh221 = new ScrollbackBuffer(5);
            for (var i = 4; i < 9; i++)
                fresh221.Append($"\x1b[31m第{i}行 0123456789abcdef\x1b[0m\n");
            okWrap221 = okWrap221 && sb221.LineCount == 5
                && SameRows221(sb221.BuildRowsWithLines(12), fresh221.BuildRowsWithLines(12));
            sb221.Clear();
            sb221.Append("a\n");
            okWrap221 = okWrap221 && sb221.BuildRowsWithLines(12) is [{ Text: "a", LineIndex: 0 }, { Text: "", LineIndex: 1 }];
            Console.WriteLine($"  回滚折行缓存与重折一致: {(okWrap221 ? "OK" : "FAIL")}");

            // ⑥ 会话文件头：旧版（无头）文件不补头；回退把文件清空后，下一条记录前重新写头
            var sessDir221 = Path.Combine(Path.GetTempPath(), "skagent-e2e-221s-" + Guid.NewGuid().ToString("N")[..8]);
            bool okHeader221;
            try
            {
                Directory.CreateDirectory(sessDir221);
                const string id221 = "legacy-221";
                var file221 = Path.Combine(sessDir221, id221 + ".jsonl");
                File.WriteAllText(file221, "{\"role\":\"user\",\"content\":\"old\"}\n");
                var store221 = new SessionStore(sessDir221, id221);
                store221.AppendAssistant("reply-221");
                var legacyKept221 = File.ReadAllLines(file221)[0].Contains("\"old\"", StringComparison.Ordinal);
                var removed221 = store221.TrimTrailing(2);
                store221.AppendAssistant("after-221");
                var lines221 = File.ReadAllLines(file221);
                okHeader221 = legacyKept221 && removed221 == 2
                    && lines221.Length == 2
                    && lines221[0].Contains("\"header\"", StringComparison.Ordinal)
                    && lines221[1].Contains("after-221", StringComparison.Ordinal);
            }
            finally
            {
                try { Directory.Delete(sessDir221, recursive: true); } catch { }
            }
            Console.WriteLine($"  会话文件头只查一次、清空后重写: {(okHeader221 ? "OK" : "FAIL")}");

            var ok221 = okDecode221 && okGlob221 && okSplit221 && okGrep221 && okWrap221 && okHeader221;
            Console.WriteLine($"  【测试 3.221】{(ok221 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.222 网络工具逐跳校验重定向（不能借 3xx 绕过域名/私网策略）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.222】网络工具逐跳校验重定向（不能借 3xx 绕过域名/私网策略）");

            var listener222 = new TcpListener(IPAddress.Loopback, 0);
            listener222.Start();
            var port222 = ((IPEndPoint)listener222.LocalEndpoint).Port;
            using var serverCts222 = new CancellationTokenSource();
            var hits222 = new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.Ordinal);
            var echo222 = new System.Collections.Concurrent.ConcurrentQueue<(string Method, string Body, bool Auth)>();
            var authAtStart222 = false;
            var serverTask222 = Task.Run(async () =>
            {
                while (!serverCts222.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await listener222.AcceptTcpClientAsync(serverCts222.Token); }
                    catch { break; }
                    _ = Task.Run(async () =>
                    {
                        using var c = client;
                        using var stream = c.GetStream();
                        var head = new List<byte>();
                        var one = new byte[1];
                        while (head.Count < 8192)
                        {
                            if (await stream.ReadAsync(one) == 0) return;
                            head.Add(one[0]);
                            if (head.Count >= 4 && head[^4] == 13 && head[^3] == 10 && head[^2] == 13 && head[^1] == 10)
                                break;
                        }
                        var headText = Encoding.ASCII.GetString(head.ToArray());
                        var headLines = headText.Split("\r\n");
                        var parts = headLines[0].Split(' ');
                        var method = parts[0];
                        var path = parts.Length > 1 ? parts[1].Split('?')[0] : "/";
                        var hasAuth = headLines.Any(l => l.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase));
                        var lenLine = headLines.FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                        var bodyLen = lenLine is null ? 0 : int.Parse(lenLine["Content-Length:".Length..].Trim(), CultureInfo.InvariantCulture);
                        var bodyBytes = new byte[bodyLen];
                        var read = 0;
                        while (read < bodyLen)
                        {
                            var n = await stream.ReadAsync(bodyBytes.AsMemory(read));
                            if (n == 0) break;
                            read += n;
                        }
                        hits222.AddOrUpdate(path, 1, (_, v) => v + 1);

                        string status = "200 OK", location = "", text = "final-body";
                        switch (path)
                        {
                            case "/to-local": status = "302 Found"; location = $"http://localhost:{port222}/final"; break;
                            case "/rel": status = "302 Found"; location = "/final"; break;
                            case "/loop": status = "302 Found"; location = "/loop"; break;
                            case "/post303": status = "303 See Other"; location = "/echo"; break;
                            case "/post302": status = "302 Found"; location = "/echo"; break;
                            case "/post307": status = "307 Temporary Redirect"; location = "/echo"; break;
                            case "/auth":
                                authAtStart222 = hasAuth;
                                status = "302 Found"; location = "/echo"; break;
                            case "/echo":
                                echo222.Enqueue((method, Encoding.UTF8.GetString(bodyBytes, 0, read), hasAuth));
                                text = "{\"results\":[]}"; break;
                        }
                        var payload = Encoding.UTF8.GetBytes(location.Length > 0 ? "" : text);
                        var header = $"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\n"
                            + (location.Length > 0 ? $"Location: {location}\r\n" : "")
                            + $"Content-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
                        await stream.WriteAsync(payload);
                        await stream.FlushAsync();
                    });
                }
            });

            try
            {
                var base222 = $"http://127.0.0.1:{port222}";
                int Hits(string p) => hits222.TryGetValue(p, out var v) ? v : 0;

                // ① 起点放行、跳转目标被禁：三个工具都拦在跳转处，目标一次也没被请求
                var guarded222 = new WebPlugin(5, blockedDomains: ["localhost"], cacheMinutes: 0);
                var fetchDenied222 = await guarded222.WebFetchAsync(base222 + "/to-local");
                var getDenied222 = await guarded222.HttpGetAsync(base222 + "/to-local");
                var postDenied222 = await guarded222.HttpPostAsync(base222 + "/to-local", "{}");
                var okDenied222 = new[] { fetchDenied222, getDenied222, postDenied222 }.All(r =>
                        r.Contains("重定向被拦截", StringComparison.Ordinal)
                        && r.Contains("WebBlockedDomains", StringComparison.Ordinal)
                        && !r.Contains("final-body", StringComparison.Ordinal))
                    && Hits("/final") == 0;
                var allowList222 = await new WebPlugin(5, allowedDomains: ["127.0.0.1"], cacheMinutes: 0)
                    .HttpGetAsync(base222 + "/to-local");
                okDenied222 = okDenied222 && allowList222.Contains("WebAllowedDomains", StringComparison.Ordinal)
                    && Hits("/final") == 0;
                Console.WriteLine($"  跳转目标按域名策略拦截: {(okDenied222 ? "OK" : "FAIL")}");
                if (!okDenied222)
                    Console.WriteLine($"    fetch={fetchDenied222}\n    get={getDenied222}\n    post={postDenied222}\n    allow={allowList222}");

                // ② 无限制时照常跟随：绝对/相对 Location 都到达终点，web_fetch 报告最终 URL
                var open222 = new WebPlugin(5, cacheMinutes: 0);
                var fetchOk222 = await open222.WebFetchAsync(base222 + "/to-local");
                var relOk222 = await open222.HttpGetAsync(base222 + "/rel");
                var okFollow222 = fetchOk222.Contains($"网页: http://localhost:{port222}/final", StringComparison.Ordinal)
                    && fetchOk222.Contains("final-body", StringComparison.Ordinal)
                    && relOk222.StartsWith("HTTP 200", StringComparison.Ordinal)
                    && relOk222.Contains("final-body", StringComparison.Ordinal);
                Console.WriteLine($"  放行时照常跟随: {(okFollow222 ? "OK" : "FAIL")}");

                // ③ 跳数上限：首跳 + MaxRedirects 跳后原样返回 3xx
                var loop222 = await open222.HttpGetAsync(base222 + "/loop");
                var okLoop222 = loop222.StartsWith("HTTP 302", StringComparison.Ordinal)
                    && Hits("/loop") == WebPlugin.MaxRedirects + 1;
                Console.WriteLine($"  跳数上限: {(okLoop222 ? "OK" : "FAIL")}");

                // ④ 方法语义：303/302 上的 POST 改为无体 GET，307 保留 POST 与请求体
                echo222.Clear();
                await open222.HttpPostAsync(base222 + "/post303", "{\"a\":303}");
                await open222.HttpPostAsync(base222 + "/post302", "{\"a\":302}");
                await open222.HttpPostAsync(base222 + "/post307", "{\"a\":307}");
                var echoes222 = echo222.ToArray();
                var okMethod222 = echoes222.Length == 3
                    && echoes222[0] is { Method: "GET", Body: "" }
                    && echoes222[1] is { Method: "GET", Body: "" }
                    && echoes222[2] is { Method: "POST", Body: "{\"a\":307}" };
                Console.WriteLine($"  POST 跳转方法语义: {(okMethod222 ? "OK" : "FAIL")}");

                // ⑤ 凭据不随跳转外送：首跳带 Authorization，跟随后的请求不带
                echo222.Clear();
                await new WebPlugin(5, searchEndpoint: base222 + "/auth", searchApiKey: "secret-222").WebSearchAsync("x");
                var okAuth222 = authAtStart222 && echo222.TryDequeue(out var authEcho222) && !authEcho222.Auth;
                Console.WriteLine($"  跳转后不带 Authorization: {(okAuth222 ? "OK" : "FAIL")}");

                var ok222 = okDenied222 && okFollow222 && okLoop222 && okMethod222 && okAuth222;
                Console.WriteLine($"  【测试 3.222】{(ok222 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                serverCts222.Cancel();
                listener222.Stop();
                try { await serverTask222; } catch { /* 关闭时的异常忽略 */ }
            }
        }

        // -----------------------------------------------------------------
        // 3.223 提醒开关与命中统计（NudgeGate / role:"nudge" 聚合）
        //       背景：十几种启发式提醒此前既没有开关也没有命中统计，无法判断哪条还有用。
        //       两个不能错的口径：① 关掉只影响注入，条件仍要照常计数（否则重新打开后状态全乱）；
        //       ② 安全类护栏点名关闭必须被拒绝并提示，不能静默失效。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.223】提醒开关与命中统计");
            NudgeGate.Reset();
            try
            {
                // ① 默认全开：Fire 真的触发并计一次命中
                var okDefault223 = NudgeGate.All.All(n => NudgeGate.Allow(n.Id))
                    && NudgeGate.Fire("intent", true)
                    && NudgeGate.Status("intent") is { Enabled: true, Hits: 1, Skips: 0 };

                // ② 关闭后不注入、记 skip、命中不涨；条件为假时连 skip 都不记
                NudgeGate.Configure(["intent", "todo"], out var unknown223, out var protected223);
                var fireBlocked223 = NudgeGate.Fire("intent", true);
                var fireOff223 = NudgeGate.Fire("todo", false);
                var okDisabled223 = unknown223.Count == 0 && protected223.Count == 0
                    && !fireBlocked223 && !fireOff223
                    && NudgeGate.Status("intent") is { Enabled: false, Hits: 1, Skips: 1 }
                    && NudgeGate.Status("todo") is { Enabled: false, Hits: 0, Skips: 0 };

                // ③ 未受影响的提醒照常触发（关的是单条，不是整个闸门）
                var okUntouched223 = NudgeGate.Fire("verify_density", true)
                    && NudgeGate.Status("verify_density").Hits == 1;

                // ④ 安全类护栏不可关闭：点名被带回、开关仍是开
                NudgeGate.Configure(["write_guard", "rm -rf"], out unknown223, out protected223);
                var okProtected223 = unknown223.Count == 1 && unknown223[0] == "rm -rf"
                    && protected223.Count == 1 && protected223[0] == "write_guard"
                    && NudgeGate.Allow("write_guard");

                // ⑤ 别名与写法归一：verify → verify_density，intent-early → intent_recon
                var resolved223 = NudgeGate.ResolveNames(
                    ["VERIFY", "intent-early", " write_guard "], out var rejected223);
                var okAlias223 = resolved223.Count == 2
                    && resolved223[0] == "verify_density" && resolved223[1] == "intent_recon"
                    && rejected223.Count == 1 && rejected223[0] == "write_guard";

                // ⑥ Reset 清空开关与计数（E2E 用例之间不互相污染）
                NudgeGate.Reset();
                var okReset223 = NudgeGate.All.All(n => NudgeGate.Allow(n.Id))
                    && NudgeGate.Status("intent") is { Hits: 0, Skips: 0 };

                // ⑦ 报表：每条都有 id、可关闭的标「开/关」、安全类标「常开」
                var format223 = NudgeGate.Format();
                var okFormat223 = NudgeGate.All.All(n => format223.Contains(n.Id, StringComparison.Ordinal))
                    && format223.Contains("[常开]", StringComparison.Ordinal)
                    && !format223.Contains("[关]", StringComparison.Ordinal);

                // ⑧ 跨会话聚合：多轮增量相加，坏记录（缺字段/负数/非对象）跳过
                var scan223 = SessionStats.ScanSession("nudge-223",
                [
                    """{"role":"user","ts":"2026-11-10T10:00:00","content":"做点事"}""",
                    """{"role":"nudge","ts":"2026-11-10T10:01:00","hits":{"intent":2,"todo":1}}""",
                    """{"role":"nudge","ts":"2026-11-10T10:02:00","hits":{"intent":1}}""",
                    """{"role":"nudge","ts":"2026-11-10T10:03:00","hits":{"todo":-3,"verify_density":0}}""",
                    """{"role":"nudge","ts":"2026-11-10T10:04:00","hits":5}""",
                    """{"role":"nudge","ts":"2026-11-10T10:05:00"}""",
                    """{"role":"nudge","ts":"2026-11-10T10:06:00","hits":{"delivery":"x"}}""",
                ]);
                var report223 = SessionStats.BuildReport([scan223]);
                var okAggregate223 = scan223 is not null
                    && scan223.Nudges.Count == 2
                    && scan223.Nudges["intent"] == 3 && scan223.Nudges["todo"] == 1
                    && report223.NudgeHits.Count == 2
                    && report223.NudgeHits[0] is { Id: "intent", Hits: 3 }
                    && report223.NudgeHits[1] is { Id: "todo", Hits: 1 };

                // ⑨ 报表输出：文本有「提醒命中」段且 id 对得上；JSON 有 nudgeHits 数组
                var text223 = SessionStats.FormatReport(report223);
                var json223 = JsonNode.Parse(SessionStats.FormatJson(report223));
                var okRender223 = text223.Contains("提醒命中", StringComparison.Ordinal)
                    // 两列按显示宽度补齐：intent 是 6 列、todo 补到同宽，所以 todo 后面是 4 个空格
                    && text223.Contains("- intent  3 次", StringComparison.Ordinal)
                    && text223.Contains("- todo    1 次", StringComparison.Ordinal)
                    && json223?["nudgeHits"] is JsonArray { Count: 2 } arr223
                    && arr223[0]?["id"]?.GetValue<string>() == "intent"
                    && arr223[0]?["hits"]?.GetValue<int>() == 3;

                // ⑩ /config set DisabledNudges 的口径：逗号分隔字符串按字符串数组解析
                //    （写错类型会静默落成 ["intent,todo"] 一项，关不掉任何东西）
                var okCoerce223 = ConfigEditor.TryCoerce("DisabledNudges", "intent, todo", out _, out var coerced223, out _)
                    && coerced223 is string[] { Length: 2 } ids223
                    && ids223[0] == "intent" && ids223[1] == "todo"
                    && NudgeGate.ResolveNames(ids223, out _).Count == 2;

                // ⑪ 没有任何提醒记录时不出空段落（旧会话不占版面）
                var empty223 = SessionStats.FormatReport(SessionStats.BuildReport(
                    [SessionStats.ScanSession("old-223",
                        ["""{"role":"user","ts":"2026-11-10T10:00:00","content":"旧会话"}"""])]));
                var okEmpty223 = !empty223.Contains("提醒命中", StringComparison.Ordinal);

                var ok223 = okDefault223 && okDisabled223 && okUntouched223 && okProtected223
                    && okAlias223 && okReset223 && okFormat223 && okAggregate223
                    && okRender223 && okCoerce223 && okEmpty223;
                Console.WriteLine($"  【测试 3.223】{(ok223 ? "全部 OK" : "存在失败项")}\n");
                if (!ok223)
                    Console.WriteLine(
                        $"    默认={okDefault223} 关闭={okDisabled223} 相邻={okUntouched223} "
                        + $"护栏={okProtected223} 别名={okAlias223} 重置={okReset223} "
                        + $"报表={okFormat223} 聚合={okAggregate223} 渲染={okRender223} "
                        + $"强转={okCoerce223} 空段={okEmpty223}");
            }
            finally
            {
                NudgeGate.Reset();
            }
        }

        // -----------------------------------------------------------------
        // 3.224 多问题模态的固定块（AskQuestions 不再逐题上滚）
        //       背景：旧做法每答一题就「Advance + 空行 + 再打印一整块」，满屏时每答一题上滚
        //       「块高 + 1」行——三道题答完，第一题早已滚出可视区（用户反馈「问题会上移」）。
        //       现在开题时按整轮最大页预留一块固定高度，逐题/复盘都在原位重绘。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.224】多问题固定块（锚点高度 / 标签条 / 复盘一题一行 / 回滚尾部替换）");

            var qs224 = new List<ChoiceQuestion>
            {
                new("第一题：用哪种字形？", new[] { "ASCII 标记", "照抄截图字形" }),
                new("第二题：这套展示应用到哪些地方？",
                    new[] { "任务清单（/todos）", "交付物清单（present）", "其它列表命令" },
                    multiSelect: true),
            };

            // ① 锚点高度 = max(**各题答题页**高)——复盘页不再参与
            var height224 = TerminalUi.ComputeChoiceAnchorHeight(qs224, 60);
            var pageHeights224 = qs224.Select(q => TerminalUi.BuildChoiceLayout(
                    TerminalUi.BuildChoiceChips(qs224, _ => false), q.Prompt,
                    TerminalUi.ChoiceHint(q.MultiSelect, q.AddCustom, true),
                    q.Options, q.AddDiscuss, q.MultiSelect, 60,
                    addCustom: q.AddCustom).Lines.Count)
                .ToList();
            // 用户场景：3 道单选。复盘页（标签条 + 「复核答案」+ 一题一行 ×3 + 「确认提交？」+ 3 个操作）
            // 一定比答题页高；按它预留会让整轮一直空着几行（「预留的高度有些大」）。
            // 现在进复盘页时若放不下就清掉预留区、在底部重新打印一次（ShowChoicePageLocked）。
            var qs3x224 = Enumerable.Range(0, 3)
                .Select(i => new ChoiceQuestion($"第{i + 1}题", new[] { "甲", "乙" }))
                .ToList();
            var pages3x224 = qs3x224.Select(q => TerminalUi.BuildChoiceLayout(
                    TerminalUi.BuildChoiceChips(qs3x224, _ => false), q.Prompt,
                    TerminalUi.ChoiceHint(q.MultiSelect, q.AddCustom, true),
                    q.Options, q.AddDiscuss, q.MultiSelect, 60,
                    addCustom: q.AddCustom).Lines.Count)
                .ToList();
            var review3x224 = TerminalUi.BuildChoiceReviewLayout(
                TerminalUi.BuildChoiceChips(qs3x224, _ => false), qs3x224,
                qs3x224.Select(q => (ChoiceResult?)ChoiceResult.Ok(new[] { 0 }, null)).ToList(),
                new[] { "提交答案", "返回修改", "取消" }, 0, 60).Lines.Count;
            var okHeight224 = height224 == pageHeights224.Max()
                // 复盘页确实更高，但预留只按答题页算（旧口径会取 Math.Max 的那一块）
                && review3x224 > pages3x224.Max()
                && TerminalUi.ComputeChoiceAnchorHeight(qs3x224, 60) == pages3x224.Max()
                // 空题表返回 0（单题由调用方拦：EmitChoiceBlockLocked 只在 Count > 1 时锚定）
                && TerminalUi.ComputeChoiceAnchorHeight(new List<ChoiceQuestion>(), 60) == 0;

            // ② 标签条纯函数版：已答状态由调用方给定（锚点高度按「全未答」预估，宽度不变）
            var chipsNone224 = TerminalUi.BuildChoiceChips(qs224, _ => false);
            var chipsAll224 = TerminalUi.BuildChoiceChips(qs224, _ => true);
            var chipsHalf224 = TerminalUi.BuildChoiceChips(qs224, i => i == 0);
            var okChips224 = chipsNone224.StartsWith("[ ] ", StringComparison.Ordinal)
                && chipsNone224.EndsWith("[+] 提交", StringComparison.Ordinal)
                && !chipsNone224.Contains("[x]", StringComparison.Ordinal)
                && chipsAll224.StartsWith("[x] ", StringComparison.Ordinal)
                && !chipsAll224.Contains("[ ]", StringComparison.Ordinal)
                && chipsHalf224.StartsWith("[x] ", StringComparison.Ordinal)
                // 短标题按显示宽度截到 10 列："第二题：这套…" 按 8 列前缀后换 "..." → "第二题..."
                && chipsHalf224.Contains("[ ] 第二题...", StringComparison.Ordinal)
                // 已答/未答只换一个字符，显示宽度必须完全一致（否则预留高度会随答题变化）
                && TerminalUi.DisplayWidth(chipsNone224) == TerminalUi.DisplayWidth(chipsAll224)
                && TerminalUi.BuildChoiceChips(qs224.Take(1).ToList(), _ => true) == "";

            // ③ 操作提示纯函数版：换题提示只在多题时出现；左右键与 Tab 同义，提示里一并写明
            var okHint224 = TerminalUi.ChoiceHint(multiSelect: false, addCustom: false, multipleQuestions: false) == "（Enter 提交）"
                && TerminalUi.ChoiceHint(multiSelect: true, addCustom: true, multipleQuestions: true)
                    == "（空格 勾选、选中自定义行直接打字、Enter 提交、Tab/左右键 换题）"
                && TerminalUi.ChoiceHint(false, false, true).Contains("Tab/左右键 换题", StringComparison.Ordinal)
                // ←→ 是 East-Asian Ambiguous，提示里绝不能出现（中文终端会整体错列）
                && !TerminalUi.ChoiceHint(false, false, true).Contains('←')
                && !TerminalUi.ChoiceHint(false, false, true).Contains('→');

            // ③b 换题目标纯函数：首题按左 / 末题按右都不动（不循环），单题恒不动
            var okNav224 = TerminalUi.ChoiceNavTarget(3, 1, -1) == 0
                && TerminalUi.ChoiceNavTarget(3, 1, 1) == 2
                && TerminalUi.ChoiceNavTarget(3, 0, -1) == -1
                && TerminalUi.ChoiceNavTarget(3, 2, 1) == -1
                && TerminalUi.ChoiceNavTarget(1, 0, 1) == -1
                && TerminalUi.ChoiceNavTarget(3, 1, 0) == -1;

            // ④ 复盘页一题一行：超长自定义回答也占**一行**，按显示宽度截断并以 ASCII "..." 收尾
            //    （旧版把答案拆成「- 题干」+ 两行缩进答案，3 道题就要 9 行，预留高度才大）
            var long224 = new ChoiceQuestion("题目", new[] { "甲" }, addDiscuss: false, title: null, addCustom: true);
            var longAns224 = new List<ChoiceResult?>
            {
                ChoiceResult.Ok(Array.Empty<int>(), string.Concat(Enumerable.Repeat("很长的一段自定义回答", 30))),
            };
            var reviewLong224 = TerminalUi.BuildChoiceReviewLayout(
                "", new[] { long224 }, longAns224, new[] { "提交答案", "返回修改", "取消" }, 0, 40);
            var answerLines224 = reviewLong224.Lines
                .Where(l => l.StartsWith("- 题目 => ", StringComparison.Ordinal))
                .ToList();
            var okCap224 = answerLines224.Count == 1
                && reviewLong224.Lines.Count(l => l.StartsWith("- ", StringComparison.Ordinal)) == 1
                && answerLines224[0].EndsWith("...", StringComparison.Ordinal)
                && !answerLines224[0].EndsWith(" ...", StringComparison.Ordinal)
                && reviewLong224.Lines.All(l => TerminalUi.DisplayWidth(l) <= 39)
                // 短答案不截断，一题仍只占一行；多题就是多行（一题一行，不按题拆成三行）
                && TerminalUi.FormatReviewLine(long224, ChoiceResult.Ok(Array.Empty<int>(), "短答"), 39)
                    == "- 题目 => 短答";

            // ⑤ 回滚缓冲尾部替换：只换掉打印的那一块，之前的内容原样保留
            var sb224 = new ScrollbackBuffer();
            sb224.Append("之前的输出\n");
            sb224.Append("第一题块第 1 行\n第一题块第 2 行\n第一题块第 3 行");
            var replaced224 = sb224.ReplaceTail(
                new[] { "第一题块第 1 行", "第一题块第 2 行", "第一题块第 3 行" },
                new[] { "最终页第 1 行", "最终页第 2 行", "" });
            var text224 = sb224.GetRecentText();
            var okReplace224 = replaced224
                && text224 == "之前的输出\n最终页第 1 行\n最终页第 2 行"
                && sb224.TotalLineCount == 3;

            // ⑥ 尾部对不上（期间有别的内容写进来）→ 拒绝替换，一个字都不动：
            //    ① 末行不符；② 行数够但中间某行不是当初打印的
            var sbGuard224 = new ScrollbackBuffer();
            sbGuard224.Append("块第 1 行\n块第 2 行\n");
            var touched224 = sbGuard224.ReplaceTail(
                new[] { "块第 1 行", "块第 2 行" }, new[] { "不该出现" });
            var sbGuardMid224 = new ScrollbackBuffer();
            sbGuardMid224.Append("块第 1 行\n别人的输出\n块第 3 行");
            var touchedMid224 = sbGuardMid224.ReplaceTail(
                new[] { "块第 1 行", "块第 2 行", "块第 3 行" }, new[] { "不该出现" });
            var okGuard224 = !touched224
                && !touchedMid224
                && sbGuard224.GetRecentText() == "块第 1 行\n块第 2 行"
                && sbGuardMid224.GetRecentText() == "块第 1 行\n别人的输出\n块第 3 行";

            // ⑦ 模态期间的鼠标：**只放行滚轮**。
            //    答题常要往上翻计划（题干写着「按照这个计划做」），但拖选会冻结视窗并整区重绘、
            //    右键会把剪贴板灌进答题状态，这两类仍拦。滚轮之所以能放开，是因为锚点模式
            //    已经不再要求 _scrollTop < 0（见 RenderChoiceLocked），翻历史时块钉死不跳。
            // 注意：这里传的是**去掉前导 ESC** 之后的部分——HandleEscapeSequenceLocked
            // 收到的 seq 以 "[<" 开头，与 TryParseSgrMouse / IsRightClickPasteEvent 同一约定。
            const string wheelUp224 = "[<64;10;5M";
            const string wheelDown224 = "[<65;10;5M";
            const string leftDown224 = "[<0;10;5M";
            const string rightDown224 = "[<2;10;5M";
            const string rela224 = "[<0;10;5m";
            var okMouse224 = TerminalUi.ShouldAllowMouseWhileChoice(64)   // 滚轮上
                && TerminalUi.ShouldAllowMouseWhileChoice(65)             // 滚轮下
                && !TerminalUi.ShouldAllowMouseWhileChoice(0)             // 左键
                && !TerminalUi.ShouldAllowMouseWhileChoice(2)             // 右键
                && !TerminalUi.ShouldAllowMouseWhileChoice(32)            // 左键拖动
                // 模态：滚轮照常处理，拖选/右键/释放吞掉
                && TerminalUi.ShouldHandleMouseSequence(true, wheelUp224)
                && TerminalUi.ShouldHandleMouseSequence(true, wheelDown224)
                && !TerminalUi.ShouldHandleMouseSequence(true, leftDown224)
                && !TerminalUi.ShouldHandleMouseSequence(true, rightDown224)
                && !TerminalUi.ShouldHandleMouseSequence(true, rela224)
                // 非模态：合法 SGR 鼠标照常处理；非鼠标序列 / 非法序列不处理
                && TerminalUi.ShouldHandleMouseSequence(false, wheelUp224)
                && TerminalUi.ShouldHandleMouseSequence(false, leftDown224)
                && TerminalUi.ShouldHandleMouseSequence(false, rightDown224)
                && !TerminalUi.ShouldHandleMouseSequence(false, "[A")
                && !TerminalUi.ShouldHandleMouseSequence(false, "[<64;10M");

            // ⑧ 模态里 Esc 的语义分层：翻历史时只回最新，**不取消提问**（否则看全计划后一按 Esc
            //    整个问题就没了）；实时视图里 Esc 仍然是取消。
            var okEsc224 = !TerminalUi.ShouldCancelChoiceOnEscape(inScrollView: true)
                && TerminalUi.ShouldCancelChoiceOnEscape(inScrollView: false);

            Console.WriteLine($"  锚点高度: {(okHeight224 ? "OK" : "FAIL")}");
            Console.WriteLine($"  标签条已答态: {(okChips224 ? "OK" : "FAIL")}");
            Console.WriteLine($"  操作提示: {(okHint224 ? "OK" : "FAIL")}");
            Console.WriteLine($"  换题目标边界: {(okNav224 ? "OK" : "FAIL")}");
            Console.WriteLine($"  复盘一题一行: {(okCap224 ? "OK" : "FAIL")}");
            Console.WriteLine($"  回滚尾部替换: {(okReplace224 ? "OK" : "FAIL")}");
            Console.WriteLine($"  尾部不符不替换: {(okGuard224 ? "OK" : "FAIL")}");
            Console.WriteLine($"  模态鼠标只放滚轮: {(okMouse224 ? "OK" : "FAIL")}");
            Console.WriteLine($"  模态 Esc 分层: {(okEsc224 ? "OK" : "FAIL")}");

            var ok224 = okHeight224 && okChips224 && okHint224 && okNav224 && okCap224
                && okReplace224 && okGuard224 && okMouse224 && okEsc224;
            Console.WriteLine($"  【测试 3.224】{(ok224 ? "全部 OK" : "存在失败项")}\n");
            if (!ok224)
                Console.WriteLine($"    高度={okHeight224} 标签={okChips224} 提示={okHint224} 换题={okNav224} "
                    + $"复盘={okCap224} 替换={okReplace224} 守卫={okGuard224} 鼠标={okMouse224} Esc={okEsc224}");
        }
    }
}
