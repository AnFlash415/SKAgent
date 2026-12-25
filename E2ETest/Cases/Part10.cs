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

// 离线用例：测试 3.187 – 3.211（由原 Program.cs 顶层语句原样搬入，执行顺序见 Program.cs）。
partial class Program
{
    static async Task Part10(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        // -----------------------------------------------------------------
        // 3.187 会话文件不带 UTF-8 BOM（Python json.loads / jq 直接消费不被卡住）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.187】会话文件不带 BOM（新建、追加、回退重写三条写入路径）");

            var bomDir187 = Path.Combine(Path.GetTempPath(), "skagent-bom-" + Guid.NewGuid().ToString("N"));
            static bool HasBom187(string path)
            {
                using var fs = File.OpenRead(path);
                Span<byte> head = stackalloc byte[3];
                var read = fs.Read(head);
                return read == 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF;
            }

            bool okCreate187, okAppend187, okTrim187;
            try
            {
                Directory.CreateDirectory(bomDir187);
                var store187 = new SessionStore(bomDir187);
                var sessionFile187 = Path.Combine(bomDir187, store187.SessionId + ".jsonl");

                // 内容一律用 ASCII 标记：JsonOpts 没有配 Encoder，中文会被序列化成 \uXXXX，
                // 直接按中文字面量 Contains 会假失败（这一条踩过一次）。
                const string first187 = "first-user-marker";
                const string second187 = "second-user-marker";

                // ① 首次写入：AppendUser 会先写版本头再写内容行，文件此前不存在，
                //    旧的 Encoding.UTF8 会在这一刻落下 EF BB BF。
                store187.AppendUser(first187);
                okCreate187 = File.Exists(sessionFile187)
                    && !HasBom187(sessionFile187)
                    && File.ReadAllText(sessionFile187, Encoding.UTF8).TrimStart().StartsWith('{');

                // ② 继续追加：无论文件已存在与否，AppendAllText 都不该补 BOM
                store187.AppendAssistant("assistant-reply-marker");
                store187.AppendUser(second187);
                okAppend187 = !HasBom187(sessionFile187)
                    && File.ReadAllText(sessionFile187, Encoding.UTF8).Contains(second187, StringComparison.Ordinal);

                // ③ 回退重写走 WriteAllLines，同样必须保持无 BOM（且内容确实被裁掉）
                var removed187 = store187.TrimTrailing(1);
                var after187 = File.ReadAllText(sessionFile187, Encoding.UTF8);
                okTrim187 = removed187 == 1
                    && !HasBom187(sessionFile187)
                    && !after187.Contains(second187, StringComparison.Ordinal)
                    && after187.Contains(first187, StringComparison.Ordinal);
            }
            finally
            {
                try { Directory.Delete(bomDir187, recursive: true); } catch { }
            }

            Console.WriteLine($"  新建会话无 BOM: {(okCreate187 ? "OK" : "FAIL")}");
            Console.WriteLine($"  追加后仍无 BOM: {(okAppend187 ? "OK" : "FAIL")}");
            Console.WriteLine($"  回退重写仍无 BOM: {(okTrim187 ? "OK" : "FAIL")}");

            var ok187 = okCreate187 && okAppend187 && okTrim187;
            Console.WriteLine($"  【测试 3.187】{(ok187 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.188 任务清单提醒（改了多处文件却一次 todo_write 都没有 → 推送式提醒）
        //       背景：真实任务改了 5 个文件、10 次 edit_file，todo_write/todo_read
        //       调用数都是 0——TodoPlugin 的「清单为空」提示只有模型主动读清单才
        //       有机会出现，等于从未生效。这里改为按写操作累计主动提醒。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.188】任务清单提醒（未建清单就连改多处文件 → 提醒先 todo_write）");

            // ① 工具名识别：只认 todo_write（Plugin.fn / 大小写 / 空白），不误判 todo_read
            var okTodoTool188 = TodoNudge.IsTodoWriteTool("todo_write")
                && TodoNudge.IsTodoWriteTool("TodoPlugin.todo_write")
                && TodoNudge.IsTodoWriteTool("TODO_WRITE")
                && TodoNudge.IsTodoWriteTool("  todo_write  ")
                && !TodoNudge.IsTodoWriteTool("todo_read")
                && !TodoNudge.IsTodoWriteTool("todo_writes")
                && !TodoNudge.IsTodoWriteTool(null)
                && !TodoNudge.IsTodoWriteTool("");
            Console.WriteLine($"  清单写入工具识别（Plugin.fn/大小写/不误判）: {(okTodoTool188 ? "OK" : "FAIL")}");

            // ② 触发矩阵：够阈值才提醒；已建清单或已提醒过都不再打扰
            var hint188 = TodoNudge.HintFor(false, TodoNudge.WriteThreshold, false);
            var okThreshold188 = TodoNudge.WriteThreshold == 3
                && TodoNudge.HintFor(false, TodoNudge.WriteThreshold - 1, false) is null
                && hint188 is not null
                && hint188.Contains("todo_write", StringComparison.Ordinal)
                && hint188.Contains("整表覆盖", StringComparison.Ordinal)
                && hint188.Contains("in_progress", StringComparison.Ordinal)
                && TodoNudge.HintFor(true, 99, false) is null
                && TodoNudge.HintFor(false, 99, true) is null;
            Console.WriteLine($"  阈值/已建清单/已提醒不重复: {(okThreshold188 ? "OK" : "FAIL")}");

            // ③ 注入标记已登记：下一轮压缩/回放才不会把系统话说成用户说的
            var okMarker188 = AgentService.IsInjectedPrompt(TodoNudge.Format())
                && !AgentService.IsInjectedPrompt("帮我给客户列表加一个导出按钮");
            Console.WriteLine($"  注入标记可识别: {(okMarker188 ? "OK" : "FAIL")}");

            // ④ 终端提示带上实际处数，方便回看是哪条闸门先触发
            var line188 = TodoNudge.ConsoleLine(7);
            var okLine188 = line188.StartsWith("! ", StringComparison.Ordinal)
                && line188.Contains("7", StringComparison.Ordinal)
                && line188.Contains("todo_write", StringComparison.Ordinal);
            Console.WriteLine($"  终端提示含处数与下一步: {(okLine188 ? "OK" : "FAIL")}");

            var ok188 = okTodoTool188 && okThreshold188 && okMarker188 && okLine188;
            Console.WriteLine($"  【测试 3.188】{(ok188 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.189 P0 固化：中途压缩上限后的可见兜底 / 压缩净收益闸门
        //       背景（会话 20261107-083551）：① MaxMidTurnCompactions=6 在第 63 步用尽后，
        //       压缩闸门**完全静默**，估算从 48,609 一路涨到 154,244（39 步零压缩、零提示）；
        //       ② 第 7 步那次压缩只看「被删掉的内容」，没看摘要本身有多大，压完估算反而
        //       从 66,606 抬到 71,759，却照样消耗了一次压缩次数。
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.189】中途压缩上限兜底 / 压缩净收益闸门");
        {
            // ① 上限用尽且仍超阈值 → true；次数未用尽 / 未超阈值 / 未配置上限 → false
            const long window = 16384;
            var above = (long)(window * AgentService.AutoCompactRatio) + 1;
            var below = (long)(window * AgentService.AutoCompactRatio) - 1;
            var okCap189 = AgentService.IsMidTurnCapReached(6, 6, above, window)
                && AgentService.IsMidTurnCapReached(7, 6, above, window)   // 已超过也不该漏判
                && !AgentService.IsMidTurnCapReached(5, 6, above, window)  // 还有次数：走正常压缩
                && !AgentService.IsMidTurnCapReached(6, 6, below, window)  // 没超阈值：不必兜底
                && !AgentService.IsMidTurnCapReached(6, 6, 999999, 0);     // 未配置上限：不限制
            Console.WriteLine($"  中途压缩上限判定: {(okCap189 ? "OK" : "FAIL")}");

            // ② 净收益为负（压完不比现在小）→ true；确实变小 → false；手动 /compact 永不跳过
            var okGain189 = AgentService.IsNegativeGainCompaction(66606, 71759, force: false)
                && AgentService.IsNegativeGainCompaction(1000, 1000, force: false)  // 打平也算没收益
                && !AgentService.IsNegativeGainCompaction(66606, 50000, force: false)
                && !AgentService.IsNegativeGainCompaction(66606, 71759, force: true)
                && !AgentService.IsNegativeGainCompaction(0, 99999, force: true);
            Console.WriteLine($"  压缩净收益判定: {(okGain189 ? "OK" : "FAIL")}");

            var ok189 = okCap189 && okGain189;
            Console.WriteLine($"  【测试 3.189】{(ok189 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.190 P1-5 固化：edit_file 锚点不唯一时直接给出「最小唯一锚点」
        //       背景（会话 20261107-083551）：CustomerDto.cs 里 Nullable<int> Industry 在三处重复，
        //       模型连续 4 次整批拒绝，每次都在猜「该多带哪几行」——旧报错只给行号与
        //       「向上下各多带 3~5 行」，等于让模型自己试。现在工具把每处的最小唯一锚点算好，
        //       模型只要把 oldText 换成给的那段即可。
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.190】edit_file 不唯一时给出最小唯一锚点");
        {
            var root190 = Path.Combine(Path.GetTempPath(), "e2e-anchor-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root190);
            var fs190 = new FileSystemPlugin(root190, approveChanges: false);
            try
            {
                const string dupBody190 = "alpha\nsame line\nbeta\nsame line\ngamma";
                var dup190 = Path.Combine(root190, "dup.txt");
                File.WriteAllText(dup190, dupBody190, new System.Text.UTF8Encoding(false));

                var reject190 = fs190.EditFile("dup.txt",
                    [new FileSystemPlugin.EditOperation { OldText = "same line", NewText = "changed" }]);

                // ① 仍是整批拒绝、文件一个字节都没动
                var okReject190 = reject190.Contains("不唯一") && File.ReadAllText(dup190) == dupBody190;

                // ② 每处都给「算好的」唯一锚点，而不是只给行号让人自己试；
                //    最小扩写只带到相邻一行（alpha / beta），不需要带到 gamma。
                //    锚点算出来时不再兜售「自己多带 3~5 行」——那会让模型跳过现成答案。
                var okAnchor190 = reject190.Contains("最小唯一锚点")
                    && reject190.Contains("第 2 行起")
                    && reject190.Contains("第 4 行起")
                    && reject190.Contains("alpha\\nsame line")
                    && reject190.Contains("beta\\nsame line")
                    && reject190.Contains("直接换成上面列出的锚点")
                    && !reject190.Contains("向上下各多带 3~5 行")
                    && !reject190.Contains("gamma");

                // ③ 给的锚点确实可用：原样贴回 oldText 能一次改成功，且只改第一处
                var apply190 = fs190.EditFile("dup.txt",
                    [new FileSystemPlugin.EditOperation { OldText = "alpha\nsame line", NewText = "alpha\nchanged" }]);
                var okApply190 = apply190.Contains("已编辑")
                    && File.ReadAllText(dup190) == "alpha\nchanged\nbeta\nsame line\ngamma";

                Console.WriteLine($"  批次拒绝且文件不动: {(okReject190 ? "OK" : "FAIL")}");
                Console.WriteLine($"  给出最小唯一锚点: {(okAnchor190 ? "OK" : "FAIL")}");
                Console.WriteLine($"  锚点可直接使用: {(okApply190 ? "OK" : "FAIL")}");

                var ok190 = okReject190 && okAnchor190 && okApply190;
                Console.WriteLine($"  【测试 3.190】{(ok190 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(root190, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.191 P1-3 固化：同一任务重复 show_intent 的闸门
        //       背景（会话 20261107-083551）：一个任务调了两次 show_intent——第 40 个事件
        //       只读了 4 个文件就出计划（reuse/rules 全是猜的），第 117 个事件又调一次
        //       （此时已侦察 12 步，5 条规则各自写明了状态字段/写入者/触发者）。
        //       用户侧看到两个几乎一样的意图树，还得自己判断哪个作数。
        //       旧机制里 plannedThisTurn 是一次性闩锁，IntentNudge 所有方法都以它为前置条件，
        //       第一次 show_intent 之后整轮沉默 —— 第二次调用此前完全无人看守。
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.191】同一任务重复 show_intent 的提醒闸门");
        {
            // ① 第一次调用永远不提醒（没有它就没有计划）
            var okFirst191 = IntentNudge.RepeatHintFor(1, nudged: false) is null
                && IntentNudge.RepeatHintFor(0, nudged: false) is null;

            // ② 第二次调用命中，且文案要求「修订写正文」而不是「再侦察」
            var repeat191 = IntentNudge.RepeatHintFor(2, nudged: false);
            var okRepeat191 = repeat191 is not null
                && repeat191.Contains("本轮你已经用 show_intent 展示过计划")
                && repeat191.Contains("不要再调用 show_intent")
                && repeat191.Contains("写在正文里");

            // ③ 已经提醒过就不再刷屏（第三条同类提醒只会变成背景音）
            var okOnce191 = IntentNudge.RepeatHintFor(2, nudged: true) is null
                && IntentNudge.RepeatHintFor(9, nudged: true) is null;

            // ④ 新文案必须登记到 InjectedPromptMarkers —— 否则下一轮压缩会把它当成
            //    用户的真实指令写进摘要（AgentService.Context.cs 的硬规则）
            var okMarker191 = AgentService.IsInjectedPrompt(IntentNudge.RepeatFormat())
                && AgentService.IsInjectedPrompt(IntentNudge.Format()); // 旧标记仍在
            var okDistinct191 = !IntentNudge.RepeatFormat().Contains("你还没有用 show_intent");

            // ⑤ 工具识别（支持 Plugin.fn、大小写不敏感），且不误伤 clarify
            var okTool191 = IntentNudge.IsIntentTool("show_intent")
                && IntentNudge.IsIntentTool("Intention.show_intent")
                && IntentNudge.IsIntentTool("SHOW_INTENT")
                && !IntentNudge.IsIntentTool("clarify")
                && !IntentNudge.IsIntentTool(null);

            // ⑥ 终端一行提示也说清楚了该怎么做
            var okConsole191 = IntentNudge.RepeatConsoleLine().Contains("不要再调 show_intent");

            Console.WriteLine($"  第一次调用不提醒: {(okFirst191 ? "OK" : "FAIL")}");
            Console.WriteLine($"  第二次调用命中且文案正确: {(okRepeat191 ? "OK" : "FAIL")}");
            Console.WriteLine($"  提醒一次后不再重复: {(okOnce191 ? "OK" : "FAIL")}");
            Console.WriteLine($"  注入标记已登记: {(okMarker191 ? "OK" : "FAIL")}");
            Console.WriteLine($"  与首次提醒文案区分: {(okDistinct191 ? "OK" : "FAIL")}");
            Console.WriteLine($"  工具名识别: {(okTool191 ? "OK" : "FAIL")}");
            Console.WriteLine($"  终端提示文案: {(okConsole191 ? "OK" : "FAIL")}");

            var ok191 = okFirst191 && okRepeat191 && okOnce191 && okMarker191
                && okDistinct191 && okTool191 && okConsole191;
            Console.WriteLine($"  【测试 3.191】{(ok191 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.192 P1-4 固化：清单来得比活还晚时也要提醒（同批补 todo_write 不再短路）
        //       背景（会话 20261107-083551）：第一次 todo_write 出现在第 23 步，且与第三次
        //       写文件在**同一条 assistant 消息**里。旧口径用「本轮是否已 todo_write」判断，
        //       同一批里清单先落地、计数永远到不了阈值，而 todoWrittenThisTurn 是一轮单向闩锁，
        //       于是整场会话「建立任务清单」的提醒一次都没发出去（grep 标记片段命中 0 次）。
        //       那条清单建表时第 1 项已是 [x]、第 2 项已是 [~]，等于把做完的事回填成计划。
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.192】清单来得比活晚时也提醒（同批 todo_write 不再短路）");
        {
            // ① 同批里补的清单不算「已经遵守」——本批之前没有清单，改到阈值就要提醒
            var hintLate192 = TodoNudge.HintFor(todoWrittenBeforeBatch: false, TodoNudge.WriteThreshold, nudged: false);
            var okLate192 = hintLate192 is not null
                && hintLate192.Contains("但还没有用 todo_write 建立任务清单", StringComparison.Ordinal);

            // ② 本批之前已建清单则豁免；已提醒过、未到阈值都不重复
            var okSuppress192 = TodoNudge.HintFor(true, 99, false) is null
                && TodoNudge.HintFor(false, 99, true) is null
                && TodoNudge.HintFor(false, TodoNudge.WriteThreshold - 1, false) is null
                && TodoNudge.WriteThreshold == 3;

            // ③ 复刻调用方的折叠时序（AgentService.Conversation.cs 里那三行）：批次1 写 1 处不提醒，
            //    批次2 再写 2 处并在**同批** todo_write → 累计到 3，必须提醒
            var todoWritten = false;
            var writesWithoutTodo = 0;
            var nudged = false;
            string? firedAt = null;
            var batches = new[] { (writes: 1, todo: false), (writes: 2, todo: true) };
            for (var i = 0; i < batches.Length; i++)
            {
                var before = todoWritten;
                todoWritten |= batches[i].todo;
                if (!before) writesWithoutTodo += batches[i].writes;
                if (TodoNudge.HintFor(before, writesWithoutTodo, nudged) is not null)
                {
                    nudged = true;
                    firedAt = $"批次{i + 1}";
                    writesWithoutTodo = 0;
                }
            }
            var okFold192 = firedAt == "批次2" && nudged && writesWithoutTodo == 0;

            // ④ 旧口径的反例：拿折叠**之后**的 todoWritten 判断，同一时序永远不提醒——这正是缺陷本身
            var oldTodoWritten = false;
            var oldWrites = 0;
            string? oldFired = null;
            foreach (var (batchWrites, batchTodo) in batches)
            {
                oldTodoWritten |= batchTodo;
                if (!oldTodoWritten) oldWrites += batchWrites;
                if (TodoNudge.HintFor(oldTodoWritten, oldWrites, false) is not null) oldFired = "命中";
            }
            var okRegression192 = oldFired is null;

            // ⑤ 文案要求「不许把做完的步骤回填成 [v]」，且注入标记仍可识别
            var text192 = TodoNudge.Format();
            var okText192 = text192.Contains("不要把已经做完的步骤回填成 [v]", StringComparison.Ordinal)
                && text192.Contains("整表覆盖", StringComparison.Ordinal)
                && text192.Contains("in_progress", StringComparison.Ordinal)
                && AgentService.IsInjectedPrompt(text192);

            Console.WriteLine($"  同批补清单仍提醒: {(okLate192 ? "OK" : "FAIL")}");
            Console.WriteLine($"  已建清单/已提醒/未到阈值不打扰: {(okSuppress192 ? "OK" : "FAIL")}");
            Console.WriteLine($"  真实时序复刻（批次2 命中）: {(okFold192 ? "OK" : "FAIL")}");
            Console.WriteLine($"  旧口径确为哑炮（回归对照）: {(okRegression192 ? "OK" : "FAIL")}");
            Console.WriteLine($"  文案反对回填且标记可识别: {(okText192 ? "OK" : "FAIL")}");

            var ok192 = okLate192 && okSuppress192 && okFold192 && okRegression192 && okText192;
            Console.WriteLine($"  【测试 3.192】{(ok192 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.193 P2-6 固化：工具参数为空的诊断不再误报成「转义/截断」
        //       背景（会话 20261107-083551 第 97 步）：模型发出
        //       {"function":"run_command","arguments":null}，SK 把它与真正的 JSON
        //       语法错误归到同一个「invalid JSON」异常，于是模型收到的却是
        //       「字符串里的双引号/换行没有转义」——它根本没传任何参数。
        //       这里守住：空参数走专门指引（点出必填参数），非空参数仍走原路径。
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.193】空参数诊断与转义/截断诊断分流（P2-6）");
        {
            // 探针：与真实 run_command 同形（command 必填、workdir 可选）。
            // 插件名必须显式写成 CommandPlugin——CreateFromObject 默认按类型名注册
            // （CommandProbe193），而调用里的 PluginName 是 CommandPlugin，取不到函数元数据
            // 就拿不到必填参数清单。
            var kernel193 = new ToolRegistry();
            kernel193.Plugins.Add(ToolPlugin.FromObject(
                new CommandProbe193(), "CommandPlugin"));

            var skJsonEx193 = new ToolArgumentException(ToolArgumentException.InvalidJsonMessage);

            // ① arguments 为空对象 → 走「一个参数都没传」指引，并点出必填参数
            var emptyCall193 = new FunctionCallContent(
                "run_command", "CommandPlugin", "call_193a", new ToolArguments())
            {
                Exception = skJsonEx193,
            };
            var emptyText193 = InvalidToolArgs.BuildFailureText(kernel193, emptyCall193) ?? "";
            var okEmpty193 = emptyText193.StartsWith("调用失败: ", StringComparison.Ordinal)
                && emptyText193.Contains("一个参数都没传", StringComparison.Ordinal)
                && emptyText193.Contains("不是转义或截断问题", StringComparison.Ordinal)
                && emptyText193.Contains("`command`", StringComparison.Ordinal)
                && !emptyText193.Contains("workdir`", StringComparison.Ordinal)
                && emptyText193.Contains("{\"command\":\"npm run build:prod\",\"workdir\":\"UI\"}", StringComparison.Ordinal);

            // ② arguments 直接为 null（实测形态）同样识别
            var nullCall193 = new FunctionCallContent("run_command", "CommandPlugin", "call_193b", null)
            {
                Exception = skJsonEx193,
            };
            var nullText193 = InvalidToolArgs.BuildFailureText(kernel193, nullCall193) ?? "";
            var okNull193 = InvalidToolArgs.IsEmptyArguments(nullCall193)
                && InvalidToolArgs.IsEmptyArguments(emptyCall193)
                && nullText193.Contains("一个参数都没传", StringComparison.Ordinal);

            // ③ 非空参数仍走原来的转义/截断指引（回归对照：不能把两类混为一谈）
            var filledCall193 = new FunctionCallContent(
                "run_command", "CommandPlugin", "call_193c",
                new ToolArguments { ["command"] = "dir" })
            {
                Exception = skJsonEx193,
            };
            var filledText193 = InvalidToolArgs.BuildFailureText(kernel193, filledCall193) ?? "";
            var okFilled193 = filledText193.Contains("常见原因是内容过长被截断", StringComparison.Ordinal)
                && filledText193.Contains("没有转义", StringComparison.Ordinal)
                && !filledText193.Contains("一个参数都没传", StringComparison.Ordinal);

            // ④ 没有异常 → null，交回调用方的原文逻辑
            var noExCall193 = new FunctionCallContent("run_command", "CommandPlugin", "call_193d", new ToolArguments());
            var okNoEx193 = InvalidToolArgs.BuildFailureText(kernel193, noExCall193) is null
                && InvalidToolArgs.BuildFailureText(kernel193, noExCall193, null) is null;

            // ⑤ 调用方在 catch 里拿到的异常（未挂在 call 上）也能分流——串行/并行两个 catch 走这条
            var okCatchEx193 = (InvalidToolArgs.BuildFailureText(kernel193, noExCall193, skJsonEx193) ?? "")
                    .Contains("一个参数都没传", StringComparison.Ordinal)
                && (InvalidToolArgs.BuildFailureText(kernel193, noExCall193,
                        new InvalidOperationException("outer", skJsonEx193)) ?? "")
                    .Contains("一个参数都没传", StringComparison.Ordinal);

            // ⑥ 两类指引都以「调用失败: 」开头，ToolFailure 照常判失败
            var okFailure193 = ToolFailure.IsFailure("run_command", emptyText193)
                && ToolFailure.IsFailure("run_command", filledText193);

            // ⑦ 真实链路：线上 arguments 为 null → ParseToolCall 不挂异常 → 绑定阶段抛 Missing argument，
            //    仍要走「一个参数都没传」指引（自写栈不再把 null 当坏 JSON）
            var wireCall193 = OpenAiWire.ParseToolCall("call_193e", "CommandPlugin-run_command", null);
            string wireText193;
            try
            {
                await kernel193.InvokeAsync(wireCall193);
                wireText193 = "";
            }
            catch (Exception ex)
            {
                wireText193 = InvalidToolArgs.BuildFailureText(kernel193, wireCall193, ex) ?? "";
            }
            var okWire193 = wireCall193.Exception is null
                && wireText193.Contains("一个参数都没传", StringComparison.Ordinal)
                && wireText193.Contains("`command`", StringComparison.Ordinal);

            Console.WriteLine($"  空参数对象走专门指引并点出必填: {(okEmpty193 ? "OK" : "FAIL")}");
            Console.WriteLine($"  arguments 为 null 同样识别: {(okNull193 ? "OK" : "FAIL")}");
            Console.WriteLine($"  非空参数仍走转义/截断指引: {(okFilled193 ? "OK" : "FAIL")}");
            Console.WriteLine($"  无异常返回 null（交回原逻辑）: {(okNoEx193 ? "OK" : "FAIL")}");
            Console.WriteLine($"  catch 传入的异常也能分流: {(okCatchEx193 ? "OK" : "FAIL")}");
            Console.WriteLine($"  ToolFailure 仍判为失败: {(okFailure193 ? "OK" : "FAIL")}");
            Console.WriteLine($"  线上 arguments:null 经绑定阶段仍走空参数指引: {(okWire193 ? "OK" : "FAIL")}");

            var ok193 = okEmpty193 && okNull193 && okFilled193 && okNoEx193 && okCatchEx193 && okFailure193 && okWire193;
            Console.WriteLine($"  【测试 3.193】{(ok193 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.194 验证过期提醒：构建/测试**成功之后**又改文件，那次验证不再代表当前代码
        //       背景：实测会话 20261107-083551，npm run build:prod 成功（exit 0，51.9s）后
        //       6.8 秒又改 Index.vue，只好再跑一次（52.3s）。判据不是「构建还在跑的时候改文件」
        //       ——那次 wait_command 会阻塞到进程结算；真正的缺陷是旧验证结果没被标记为过期。
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.194】验证过期提醒（P2-7）");
        {
            // ① 常量与计数迁移：成功验证清零；验证后再写 +1；还没验证过时写操作不计数
            var okAdvance194 = VerifyStaleness.StaleWriteThreshold == 1
                && VerifyStaleness.NotVerifiedYet == -1
                && VerifyStaleness.Advance(VerifyStaleness.NotVerifiedYet, VerificationVerdict.Write) == VerifyStaleness.NotVerifiedYet
                && VerifyStaleness.Advance(0, VerificationVerdict.None) == 0
                && VerifyStaleness.Advance(0, VerificationVerdict.Write) == 1
                && VerifyStaleness.Advance(0, VerificationVerdict.Verified) == 0
                && VerifyStaleness.Advance(3, VerificationVerdict.Verified) == 0;
            Console.WriteLine($"  计数迁移与哨兵: {(okAdvance194 ? "OK" : "FAIL")}");

            // 「成功与否」只由 ToolFailure.Judge 判定（与终端 ✘ / isError 同一套规则），
            // VerifyStaleness 只负责「这个工具+命令算不算验证」。下面所有用例都走这条真实链路。
            static ToolFailure.ToolOutcome Judge194(string name, string? command, string? result)
                => ToolFailure.Judge(name, result, command);

            // ② 写类工具识别沿用 VerifyReminder 的同一份白名单（含 Plugin.fn 写法与大小写）
            var okWrite194 = VerifyStaleness.Classify("edit_file", null, Judge194("edit_file", null, "编辑完成")) == VerificationVerdict.Write
                && VerifyStaleness.Classify("FileSystemPlugin.Write_File", null, Judge194("write_file", null, "已写入")) == VerificationVerdict.Write
                && VerifyStaleness.Classify("read_file", null, Judge194("read_file", null, "内容")) == VerificationVerdict.None
                && VerifyStaleness.Classify("grep", null, Judge194("grep", null, "命中")) == VerificationVerdict.None;
            Console.WriteLine($"  写操作判定为 Write: {(okWrite194 ? "OK" : "FAIL")}");

            // ③ 验证类工具：成功才 Verified；失败/中断/超时都不算（中断与超时标记在后续行，须全文扫描）
            var okVerify194 = VerifyStaleness.Classify("run_build", null, Judge194("run_build", null, "构建成功（退出码 0，用时 2.0s）")) == VerificationVerdict.Verified
                && VerifyStaleness.Classify("run_build", null, Judge194("run_build", null, "构建失败（退出码 1，用时 2.0s）")) == VerificationVerdict.None
                && VerifyStaleness.Classify("BuildPlugin.Run_Tests", null, Judge194("run_tests", null, "测试通过（退出码 0，用时 3.1s）")) == VerificationVerdict.Verified
                && VerifyStaleness.Classify("run_lint", null, Judge194("run_lint", null, "静态检查通过（退出码 0，用时 1.0s）")) == VerificationVerdict.Verified
                // 静态检查失败：此前既不在 FailurePrefixes 里、run_lint 也不走退出码规则，
                // 于是「lint 发现问题」被当成通过——顺带断言这条已经补上。
                && VerifyStaleness.Classify("run_lint", null, Judge194("run_lint", null, "静态检查发现问题（退出码 1，用时 1.0s）")) == VerificationVerdict.None
                && ToolFailure.IsFailure("run_lint", "静态检查发现问题（退出码 1，用时 1.0s）")
                && VerifyStaleness.Classify("run_build", null, Judge194("run_build", null, "构建已中断（用时 1.0s）\n⚠ 已被用户中断（Ctrl+C），已终止进程树。")) == VerificationVerdict.None
                && VerifyStaleness.Classify("run_build", null, Judge194("run_build", null, "构建成功（退出码 0，用时 2.0s）\n⚠ 超时（>5000ms），已终止进程树。")) == VerificationVerdict.None;
            Console.WriteLine($"  验证成功/失败/中断/超时: {(okVerify194 ? "OK" : "FAIL")}");

            // ④ 命令形态的构建：run_command 取自身 command；后台启动本身没有退出码；
            //    wait_command 必须带「已结束（耗时」才是一次真结算
            var buildOk194 = "退出码: 0\n（构建输出…）";
            var okCommand194 =
                VerifyStaleness.Classify("run_command", "npm run build:prod", Judge194("run_command", "npm run build:prod", buildOk194)) == VerificationVerdict.Verified
                // 带 `:` 的脚本名（CommandRedirect 放行给 shell 的形态）也必须算一次验证，
                // 否则「验证成功后又改文件」这条提醒在这些项目里永远不会触发
                && VerifyStaleness.Classify("run_command", "npm run test:unit", Judge194("run_command", "npm run test:unit", buildOk194)) == VerificationVerdict.Verified
                && VerifyStaleness.Classify("run_command", "npm run build:prod -- --mode production", Judge194("run_command", "npm run build:prod -- --mode production", buildOk194)) == VerificationVerdict.Verified
                && VerifyStaleness.Classify("run_command", "cargo clippy --all-targets", Judge194("run_command", "cargo clippy --all-targets", buildOk194)) == VerificationVerdict.Verified
                && VerifyStaleness.Classify("run_command", "npm run dev", Judge194("run_command", "npm run dev", buildOk194)) == VerificationVerdict.None
                && VerifyStaleness.Classify("run_command", "dir", Judge194("run_command", "dir", buildOk194)) == VerificationVerdict.None
                && VerifyStaleness.Classify("run_command", "npm run build:prod", Judge194("run_command", "npm run build:prod", "已在后台启动（PID 42132）。\n命令: npm run build:prod")) == VerificationVerdict.None
                && VerifyStaleness.Classify("wait_command", "npm run build:prod", Judge194("wait_command", "npm run build:prod", "退出码: 0\nPID 42132 已结束（耗时 49.9s）\n（无输出）")) == VerificationVerdict.Verified
                && VerifyStaleness.Classify("wait_command", "npm run build:prod", Judge194("wait_command", "npm run build:prod", "退出码: 0\nPID 42132 仍在运行（等待 120000ms 到达超时）")) == VerificationVerdict.None
                && VerifyStaleness.Classify("wait_command", "npm run build:prod", Judge194("wait_command", "npm run build:prod", "退出码: 1\nPID 42132 已结束（耗时 49.9s）")) == VerificationVerdict.None
                && VerifyStaleness.Classify("wait_command", "npm run build:prod", Judge194("wait_command", "npm run build:prod", "退出码: （进程对象已不可用）\nPID 42132 已结束（耗时 1.0s）")) == VerificationVerdict.None;
            Console.WriteLine($"  命令构建与后台结算: {(okCommand194 ? "OK" : "FAIL")}");

            // ④b Judge 本身的三档语义：不失败 ≠ 成功（后台启动 / 超时 / 空结果都是 Unknown）
            var okJudge194 =
                ToolFailure.Judge("run_build", "构建成功（退出码 0，用时 2.0s）") == ToolFailure.ToolOutcome.Success
                && ToolFailure.Judge("run_build", "构建失败（退出码 1，用时 2.0s）") == ToolFailure.ToolOutcome.Failure
                && ToolFailure.Judge("run_command", "退出码: 0\n（输出）") == ToolFailure.ToolOutcome.Success
                && ToolFailure.Judge("run_command", "已在后台启动（PID 42132）。\n命令: npm run build:prod") == ToolFailure.ToolOutcome.Unknown
                && ToolFailure.Judge("wait_command", "退出码: 0\nPID 42132 仍在运行（等待 120000ms 到达超时）") == ToolFailure.ToolOutcome.Unknown
                && ToolFailure.Judge("read_file", "退出码: 0\n（文件内容恰好长这样）") == ToolFailure.ToolOutcome.Unknown
                && ToolFailure.Judge("http_get", "HTTP 200\n\n正文") == ToolFailure.ToolOutcome.Success
                && ToolFailure.Judge("http_get", "HTTP 404\n\n正文") == ToolFailure.ToolOutcome.Failure
                && ToolFailure.Judge("http_get", "本文第一行恰好是 HTTP 404") == ToolFailure.ToolOutcome.Unknown
                && ToolFailure.Judge("run_command", "（无输出）") == ToolFailure.ToolOutcome.Unknown
                // Judge 对 IsFailure 的结论必须完全一致（同一套规则，不允许两处口径分歧）
                && ToolFailure.Judge("run_command", "退出码: 1\n（无输出）", "tasklist | findstr python") == ToolFailure.ToolOutcome.Unknown;
            Console.WriteLine($"  Judge 三档语义与退出码语义化: {(okJudge194 ? "OK" : "FAIL")}");

            // ⑤ 命令解析：run_command 取 command 参数；wait_command 的 pid 无效时返回 null（不误查登记表）
            var okResolve194 =
                VerifyStaleness.ResolveCommand("run_command", new Dictionary<string, object?> { ["command"] = "npm run build:prod" }) == "npm run build:prod"
                && VerifyStaleness.ResolveCommand("wait_command", new Dictionary<string, object?>()) is null
                && VerifyStaleness.ResolveCommand("wait_command", new Dictionary<string, object?> { ["pid"] = "abc" }) is null
                && VerifyStaleness.ResolveCommand("wait_command", new Dictionary<string, object?> { ["pid"] = "999999" }) is null
                && VerifyStaleness.ResolveCommand("read_file", new Dictionary<string, object?> { ["path"] = "a.txt" }) is null;
            Console.WriteLine($"  命令解析与 pid 容错: {(okResolve194 ? "OK" : "FAIL")}");

            // ⑥ 复原实测序列：还没验证过 → 不提示；验证成功 → 清零；再改一处 → 提示一次
            var stale194 = VerifyStaleness.NotVerifiedYet;
            stale194 = VerifyStaleness.Advance(stale194,
                VerifyStaleness.Classify("run_command", "npm run build:prod",
                    Judge194("run_command", "npm run build:prod", "已在后台启动（PID 42132）。")));
            var beforeVerify194 = VerifyStaleness.HintFor(stale194, nudged: false);
            stale194 = VerifyStaleness.Advance(stale194,
                VerifyStaleness.Classify("run_build", null,
                    Judge194("run_build", null, "构建成功（退出码 0，用时 2.0s）")));
            var rightAfterVerify194 = VerifyStaleness.HintFor(stale194, nudged: false);
            stale194 = VerifyStaleness.Advance(stale194,
                VerifyStaleness.Classify("edit_file", null,
                    Judge194("edit_file", null, "编辑完成: Screens/Index.vue")));
            var afterEdit194 = VerifyStaleness.HintFor(stale194, nudged: false);
            var okSequence194 = beforeVerify194 is null
                && rightAfterVerify194 is null
                && afterEdit194 is { } seqHint
                && seqHint.Contains("那次验证已经过期")
                && VerifyStaleness.HintFor(stale194, nudged: true) is null;
            Console.WriteLine($"  验证后改动才提示且只提醒一次: {(okSequence194 ? "OK" : "FAIL")}");

            // ⑦ 文案与标记：含固定片段、不被当成工具失败、注入后压缩时能认出来
            var text194 = VerifyStaleness.Format(2);
            var okText194 = text194.Contains("那次验证已经过期")
                && text194.Contains("2")
                && text194.Contains("run_build")
                && !text194.StartsWith("构建失败（退出码", StringComparison.Ordinal)
                && !text194.StartsWith("测试失败（退出码", StringComparison.Ordinal)
                && !ToolFailure.IsFailure("run_build", text194)
                && AgentService.IsInjectedPrompt(VerifyStaleness.Format(1))
                && AgentService.IsInjectedPrompt(VerifyStaleness.Format(99))
                && VerifyStaleness.ConsoleLine(7).Contains("7")
                && VerifyStaleness.ConsoleLine(7).Length < text194.Length;
            Console.WriteLine($"  文案与注入标记: {(okText194 ? "OK" : "FAIL")}");

            var ok194 = okAdvance194 && okWrite194 && okVerify194 && okCommand194 && okJudge194
                && okResolve194 && okSequence194 && okText194;
            Console.WriteLine($"  【测试 3.194】{(ok194 ? "全部 OK" : "存在失败项")}\n");
        }

        // 3.195 单文件重复读取预算（P2-8）：同一文件被按不同区间反复读时分级提醒
        Console.WriteLine("【测试 3.195】单文件重复读取预算（P2-8）");
        {
            // ① 阈值与分级：6 次起步，每跨一个窗口升一级（0/1/2），最高到严重
            var okReadLevel195 = ReadBudget.FileReadThreshold == 6
                && ReadBudget.Level(0) == 0
                && ReadBudget.Level(5) == 0
                && ReadBudget.Level(6) == 0
                && ReadBudget.Level(11) == 0
                && ReadBudget.Level(12) == 1
                && ReadBudget.Level(17) == 1
                && ReadBudget.Level(18) == 2
                && ReadBudget.Level(99) == 2;
            Console.WriteLine($"  阈值与分级: {(okReadLevel195 ? "OK" : "FAIL")}");

            // ② 只在跨过新窗口时提醒一次：6 次首次提醒，6→7 不重复，12/18 各再提醒一次
            var hint195_6 = ReadBudget.HintFor(6, 5);
            var hint195_12 = ReadBudget.HintFor(12, 11);
            var hint195_18 = ReadBudget.HintFor(18, 17);
            var okReadWindow195 = ReadBudget.HintFor(5, 4) is null
                && ReadBudget.HintFor(5) is null
                && ReadBudget.HintFor(6) is not null
                && hint195_6 is not null
                && ReadBudget.HintFor(7, 6) is null
                && ReadBudget.HintFor(11, 10) is null
                && hint195_12 is not null
                && ReadBudget.HintFor(13, 12) is null
                && hint195_18 is not null;
            Console.WriteLine($"  跨窗口提醒: {(okReadWindow195 ? "OK" : "FAIL")}");

            // ③ 文案：所有等级都带固定片段，逐级加重，且指向 grep/file_outline 而不是继续翻 offset
            var okReadText195 = hint195_6 is not null && hint195_12 is not null && hint195_18 is not null
                && hint195_6.Contains("同一个文件本会话已经读了 6 次")
                && hint195_12.Contains("同一个文件本会话已经读了 12 次")
                && hint195_18.Contains("同一个文件本会话已经读了 18 次")
                && hint195_6.Contains("grep")
                && hint195_6.Contains("file_outline")
                && hint195_12.Contains("grep")
                && hint195_18.Contains("grep")
                && hint195_12 != hint195_6
                && hint195_18 != hint195_12;
            Console.WriteLine($"  文案分级: {(okReadText195 ? "OK" : "FAIL")}");

            // ④ 截断提示同时给「确实要读下一段」与「优先定位」，且 DescribeReadCoverage 仍能解析
            // 用短行：让 2000 行的行数上限先于单次字符上限（ReadMaxChars）生效，测的是行数截断的文案。
            var bulk195 = string.Join("\n", Enumerable.Range(1, 5000).Select(_ => "x"));
            var sliced195 = FileSystemPlugin.SliceForRead(bulk195, 1, 0);
            var coverage195 = AgentService.DescribeReadCoverage(sliced195, 1);
            var okSlice195 = sliced195.Contains("已截断：显示第 1-2000 行，共 5000 行。")
                && sliced195.Contains("确实要读紧接着的下一段才用 offset=2001")
                && sliced195.Contains("不要顺着往下翻")
                && sliced195.Contains("file_outline")
                && coverage195 == "已读 1-2000 / 共 5000 行（未读完）"
                && !ToolFailure.IsFailure("read_file", sliced195);
            Console.WriteLine($"  截断提示兼容: {(okSlice195 ? "OK" : "FAIL")}");

            // ⑤ 端到端：同一个文件按 6 个不同区间各读一次，第 6 次才出现文件级提醒
            var root195 = Path.Combine(Path.GetTempPath(), "skagent-readbudget-" + Guid.NewGuid().ToString("N"));
            var okEnd195 = false;
            try
            {
                Directory.CreateDirectory(root195);
                File.WriteAllText(Path.Combine(root195, "Service.cs"),
                    string.Join("\n", Enumerable.Range(1, 300).Select(i => $"public void M{i}() {{ }}")));
                var fs195 = new FileSystemPlugin(root195, approveChanges: false);
                var hits195 = 0;
                for (var i = 0; i < 6; i++)
                {
                    var read195 = fs195.ReadFile("Service.cs", null, 1 + i * 40, 20);
                    if (read195.Contains("同一个文件本会话已经读了")) hits195++;
                }
                okEnd195 = hits195 == 1;
            }
            finally
            {
                try { Directory.Delete(root195, true); } catch { }
            }
            Console.WriteLine($"  不同区间第 6 次提醒: {(okEnd195 ? "OK" : "FAIL")}");

            // ⑥ 提醒文本不是工具失败，且能被注入标记识别（任何等级）
            var okMarker195 = AgentService.IsInjectedPrompt(ReadBudget.Format(6))
                && AgentService.IsInjectedPrompt(ReadBudget.Format(12))
                && AgentService.IsInjectedPrompt(ReadBudget.Format(18))
                && !AgentService.IsInjectedPrompt("帮我看看 CustomerService.cs 的实现")
                && !ToolFailure.IsFailure("read_file", "public class A { }\n\n[... Service.cs：" + ReadBudget.Format(6) + "]");
            Console.WriteLine($"  注入标记: {(okMarker195 ? "OK" : "FAIL")}");

            var ok195 = okReadLevel195 && okReadWindow195 && okReadText195 && okSlice195 && okEnd195
                && okMarker195;
            Console.WriteLine($"  【测试 3.195】{(ok195 ? "全部 OK" : "存在失败项")}\n");
        }

        // 3.196 落盘轮同时放行写文件类与构建/测试类工具（P0-A）
        Console.WriteLine("【测试 3.196】落盘轮工具集（P0-A）");
        {
            // ① 并集语义：写文件类放行、构建/测试类也放行（这是 20261107-174715 的核心缺陷）
            var okUnion196 = StepBudget.IsFlushRoundTool("write_file")
                && StepBudget.IsFlushRoundTool("edit_file")
                && StepBudget.IsFlushRoundTool("append_file")
                && StepBudget.IsFlushRoundTool("replace_in_files")
                && StepBudget.IsFlushRoundTool("run_build")
                && StepBudget.IsFlushRoundTool("run_tests")
                && StepBudget.IsFlushRoundTool("run_lint")
                && StepBudget.IsFlushRoundTool("FileSystemPlugin.write_file")
                && StepBudget.IsFlushRoundTool("BuildPlugin.run_build")
                && StepBudget.IsFlushRoundTool("RUN_BUILD");
            Console.WriteLine($"  写文件 + 构建/测试并集: {(okUnion196 ? "OK" : "FAIL")}");

            // ② 无关工具不被误放行：读类、命令、子代理都不该在落盘轮出现
            var okExclude196 = !StepBudget.IsFlushRoundTool("read_file")
                && !StepBudget.IsFlushRoundTool("grep")
                && !StepBudget.IsFlushRoundTool("glob")
                && !StepBudget.IsFlushRoundTool("list_files")
                && !StepBudget.IsFlushRoundTool("run_command")
                && !StepBudget.IsFlushRoundTool("invoke_subagent")
                && !StepBudget.IsFlushRoundTool("todo_write")
                && !StepBudget.IsFlushRoundTool("")
                && !StepBudget.IsFlushRoundTool(null);
            Console.WriteLine($"  无关工具不放行: {(okExclude196 ? "OK" : "FAIL")}");

            // ③ 两类判定本身仍各自独立（并集没有把口径搞混）
            var okSplit196 = VerifyReminder.IsWriteTool("write_file")
                && !VerifyReminder.IsWriteTool("run_build")
                && !StepBudget.IsVerificationTool("write_file")
                && StepBudget.IsVerificationTool("run_build");
            Console.WriteLine($"  两类判定互不污染: {(okSplit196 ? "OK" : "FAIL")}");

            // ④ 落盘轮文案必须点名三类验证工具，并给出可直接照抄的调用形式
            var flush196 = StepBudget.FlushMessage(1, StepBudget.MaxFlushTurns);
            var okFlush196 = StepBudget.MaxFlushTurns == 2
                && flush196.Contains("write_file")
                && flush196.Contains("run_build")
                && flush196.Contains("run_tests")
                && flush196.Contains("run_lint")
                && flush196.Contains("不占步数")
                && flush196.Contains("run_build(target=\"UI\")")
                && flush196.Contains("在回复正文里粘贴代码");
            Console.WriteLine($"  落盘轮文案: {(okFlush196 ? "OK" : "FAIL")}");

            // ⑤ 终端一行提示说明「落盘并验证」，且两条文案的注入标记判定各不相同
            var console196 = StepBudget.FlushConsoleLine(1, StepBudget.MaxFlushTurns);
            var okConsole196 = console196.Contains("落盘并验证")
                && console196.Contains("1/2")
                && !AgentService.IsInjectedPrompt(console196)
                && AgentService.IsInjectedPrompt(flush196);
            Console.WriteLine($"  终端提示与注入标记: {(okConsole196 ? "OK" : "FAIL")}");

            var ok196 = okUnion196 && okExclude196 && okSplit196 && okFlush196 && okConsole196;
            Console.WriteLine($"  【测试 3.196】{(ok196 ? "全部 OK" : "存在失败项")}\n");
        }

        // 3.197 构建/测试命令重定向（P0-B）
        Console.WriteLine("【测试 3.197】构建/测试命令重定向（P0-B）");
        {
            // ① 构建类 → run_build，并抽出台阶参数（target / configuration）
            //    实测会话 20261107-174715 的两次 dotnet build 都走 run_command + wait_command，
            //    30 步验证预算一步没动，主预算却被烧到 80%。
            var dotnetBuild197 = CommandRedirect.TryRedirect(
                "dotnet build Admin/HuaMing.Web.Entry/HuaMing.Web.Entry.csproj -c Release -v m") ?? "";
            var flutterBuild197 = CommandRedirect.TryRedirect("flutter build apk --debug") ?? "";
            var cargoBuild197 = CommandRedirect.TryRedirect("cargo build --release") ?? "";
            var goBuild197 = CommandRedirect.TryRedirect("go build ./...") ?? "";
            var npmBuild197 = CommandRedirect.TryRedirect("npm run build:prod") ?? "";
            var okBuild197 = dotnetBuild197.Contains("run_build")
                && dotnetBuild197.Contains(CommandRedirect.VerificationMarker)   // 点明「独立步数预算」
                && dotnetBuild197.Contains("target=\"Admin/HuaMing.Web.Entry/HuaMing.Web.Entry.csproj\"")
                && dotnetBuild197.Contains("configuration=\"Release\"")
                && flutterBuild197.Contains("run_build")
                && flutterBuild197.Contains("platform=\"apk\"")
                && flutterBuild197.Contains("configuration=\"Debug\"")
                && cargoBuild197.Contains("run_build")
                && cargoBuild197.Contains("configuration=\"Release\"")
                && goBuild197.Contains("run_build")
                && npmBuild197.Contains("run_build")
                // 脚本名必须原样透传：此前 run_build 只会跑写死的 build，
                // 拦下 build:prod 再指过去仍是错目标，模型只能绕回 run_command
                && npmBuild197.Contains("script=\"build:prod\"")
                && !npmBuild197.Contains("不认 build:prod");
            Console.WriteLine($"  构建类改走 run_build: {(okBuild197 ? "OK" : "FAIL")}");

            // ② 测试类 → run_tests，并抽取 filter / configuration
            var dotnetTest197 = CommandRedirect.TryRedirect("dotnet test --filter Login") ?? "";
            var pytest197 = CommandRedirect.TryRedirect("pytest -q") ?? "";
            var pyPytest197 = CommandRedirect.TryRedirect("python -m pytest -k test_login") ?? "";
            var cargoTest197 = CommandRedirect.TryRedirect("cargo test --release") ?? "";
            var goTest197 = CommandRedirect.TryRedirect("go test -run TestX") ?? "";
            var npmTest197 = CommandRedirect.TryRedirect("npm run test:unit") ?? "";
            var flutterTest197 = CommandRedirect.TryRedirect("flutter test --name login") ?? "";
            var okTest197 = dotnetTest197.Contains("run_tests")
                && dotnetTest197.Contains("filter=\"Login\"")
                && pytest197.Contains("run_tests")
                && pyPytest197.Contains("run_tests")
                && pyPytest197.Contains("filter=\"test_login\"")
                && cargoTest197.Contains("run_tests")
                && cargoTest197.Contains("configuration=\"Release\"")
                && goTest197.Contains("run_tests")
                && goTest197.Contains("filter=\"TestX\"")
                && npmTest197.Contains("run_tests")
                && npmTest197.Contains("script=\"test:unit\"")
                && flutterTest197.Contains("run_tests")
                && flutterTest197.Contains("filter=\"login\"");
            Console.WriteLine($"  测试类改走 run_tests: {(okTest197 ? "OK" : "FAIL")}");

            // ③ 静态检查类 → run_lint
            var dotnetFormat197 = CommandRedirect.TryRedirect("dotnet format --verify-no-changes") ?? "";
            var npmLint197 = CommandRedirect.TryRedirect("npm run lint") ?? "";
            var npmLintCi197 = CommandRedirect.TryRedirect("npm run lint:ci") ?? "";
            var cargoClippy197 = CommandRedirect.TryRedirect("cargo clippy") ?? "";
            var goVet197 = CommandRedirect.TryRedirect("go vet ./...") ?? "";
            var flutterAnalyze197 = CommandRedirect.TryRedirect("flutter analyze") ?? "";
            var pyRuff197 = CommandRedirect.TryRedirect("python -m ruff check .") ?? "";
            var okLint197 = dotnetFormat197.Contains("run_lint")
                && npmLint197.Contains("run_lint")
                && npmLintCi197.Contains("run_lint")
                && npmLintCi197.Contains("script=\"lint:ci\"")   // 与 build/test 同一条透传规则
                && !npmLint197.Contains("script=")               // 默认脚本名不必显式指定
                && cargoClippy197.Contains("run_lint")
                && goVet197.Contains("run_lint")
                && flutterAnalyze197.Contains("run_lint")
                && pyRuff197.Contains("run_lint");
            Console.WriteLine($"  静态检查改走 run_lint: {(okLint197 ? "OK" : "FAIL")}");

            // ④ 非「一次性验证」的子命令一律放行：依赖安装 / 常驻服务 / 会改文件的工具 / 普通查询
            var okAllow197 = CommandRedirect.TryRedirect("dotnet restore") is null
                && CommandRedirect.TryRedirect("dotnet run") is null
                && CommandRedirect.TryRedirect("dotnet format") is null          // 裸 format 会改文件
                && CommandRedirect.TryRedirect("npm install") is null
                && CommandRedirect.TryRedirect("npm run dev") is null            // 常驻
                && CommandRedirect.TryRedirect("yarn start") is null
                && CommandRedirect.TryRedirect("cargo run") is null
                && CommandRedirect.TryRedirect("go run .") is null
                && CommandRedirect.TryRedirect("flutter pub get") is null
                && CommandRedirect.TryRedirect("python -m pip install requests") is null
                && CommandRedirect.TryRedirect("git status") is null
                // 脚本后面带转发参数的放行：run_build 没有透传口子，指过去等于换一条命令跑
                // （`npm run build:prod -- --mode production` 少了 --mode 就是另一个产物）
                && CommandRedirect.TryRedirect("npm run build:prod -- --mode production") is null
                && CommandRedirect.TryRedirect("yarn build --outDir dist") is null
                && CommandRedirect.TryRedirect("pnpm run test:unit -- --watch=false") is null
                // workspace 选择器：`pnpm --filter web run build` 只构建 web 子包，
                // run_build 的 target 只认目录、不认包名，指过去会变成构建根目录，范围完全不同
                && CommandRedirect.TryRedirect("pnpm --filter web run build") is null
                && CommandRedirect.TryRedirect("pnpm --filter=web run build") is null
                && CommandRedirect.TryRedirect("pnpm -F web run test") is null
                && CommandRedirect.TryRedirect("pnpm -r run build") is null
                && CommandRedirect.TryRedirect("npm run build:prod") is not null   // 无转发参数仍重定向
                && CommandRedirect.TryRedirect("pnpm run build") is not null       // 无选择器仍重定向
                // 管道里的 findstr 是过滤器：SplitSegments 不切单个 '|'
                && CommandRedirect.TryRedirect("tasklist | findstr build") is null;
            Console.WriteLine($"  非验证子命令仍放行: {(okAllow197 ? "OK" : "FAIL")}");

            // ⑤ 后台已有同类命令时点名提醒先 wait_command，别开两个
            var running197 = new List<(int Pid, string Command)>
            {
                (7777, "dotnet build Admin/x.csproj -c Release"),
            };
            var withRunning197 = CommandRedirect.TryRedirect("dotnet build", running197) ?? "";
            var withoutRunning197 = CommandRedirect.TryRedirect("dotnet build") ?? "";
            // 注意：VerificationMessage 的固定「原因」句里本来就有 run_command+wait_command 字样，
            // 所以只能断言「没有带 PID 的 wait_command 提示」，不能断言整段不含该词。
            var okRunning197 = withRunning197.Contains("wait_command(pid=7777")
                && !withoutRunning197.Contains("wait_command(pid=");
            Console.WriteLine($"  后台同类命令提示: {(okRunning197 ? "OK" : "FAIL")}");

            // ⑥ 80% 预算预警必须点明「三类验证工具不占主预算」，否则模型只会选择跳过验证；
            //    同时核对 workingDirectory 的分流文案：验证类是 target，文件类是「请写完整路径」
            var urgent197 = StepBudget.Format(150, 120, urgent: true);
            var buildWorkdir197 = CommandRedirect.TryRedirect("dotnet build", null, "E:\\proj") ?? "";
            var fileWorkdir197 = CommandRedirect.TryRedirect("type a.txt", null, "E:\\proj") ?? "";
            var okPrompt197 = urgent197.Contains("run_build")
                && urgent197.Contains("run_tests")
                && urgent197.Contains("run_lint")
                && urgent197.Contains("不占这里的工具步数")
                && urgent197.Contains("无法再调用工具")          // E2E 3.104 依赖的短语，不能被改掉
                && !urgent197.Contains("收敛做法")                // 八成不与该复用五成文案
                && AgentService.IsInjectedPrompt(urgent197)
                // 建议行本身就展开成该目录下的绝对路径（E2E 3.311）；末尾不再给第二个 target，
                // 否则模型只会跟第一条，按项目根解析得到「目标不存在」（会话 20261127-115600 第 36→39 步）
                && buildWorkdir197.Contains("target=\"E:\\proj\"")
                && buildWorkdir197.Contains("已按该目录展开成完整路径")
                && !buildWorkdir197.Contains("上面的 target")
                && !buildWorkdir197.Contains("文件工具的相对路径")
                && fileWorkdir197.Contains("文件工具的相对路径")
                && !fileWorkdir197.Contains("target=\"E:\\proj\"");
            Console.WriteLine($"  预警文案与工作目录分流: {(okPrompt197 ? "OK" : "FAIL")}");

            var ok197 = okBuild197 && okTest197 && okLint197 && okAllow197 && okRunning197 && okPrompt197;
            Console.WriteLine($"  【测试 3.197】{(ok197 ? "全部 OK" : "存在失败项")}\n");
        }

        // 3.198 整篇覆盖的「灾难性缩减」护栏（P0-C）
        Console.WriteLine("【测试 3.198】整篇覆盖灾难性缩减护栏（P0-C）");
        {
            // ① 判定边界：旧内容 ≥2000 字符才判定；新内容严格少于一半才拦（刚好一半是正常精简的边界）
            //    实测会话 20261107-174715：Index.vue 14478 字节 → 1151 字节（-92%），全程无人察觉。
            var okEdge198 = !WriteGuard.IsSuspiciousShrink(1999, 100)   // 小文件不判定
                && WriteGuard.IsSuspiciousShrink(2000, 999)             // 刚好跨过一半 → 拦
                && !WriteGuard.IsSuspiciousShrink(2000, 1000)           // 正好一半 → 放行
                && !WriteGuard.IsSuspiciousShrink(2000, 1500)
                && WriteGuard.IsSuspiciousShrink(14478, 1151)
                && !WriteGuard.IsSuspiciousShrink(0, 0);
            Console.WriteLine($"  判定边界（1999/2000 字符、49%/50%）: {(okEdge198 ? "OK" : "FAIL")}");

            // ② 缩减百分比与终端行（非交互模式下没有 diff 输出，这行是唯一可见提示）
            var okPercent198 = WriteGuard.ShrinkPercent(14478, 1151) == 92
                && WriteGuard.ShrinkPercent(2000, 1000) == 50
                && WriteGuard.ShrinkPercent(0, 0) == 0;
            var line198 = WriteGuard.ConsoleLine("Index.vue", 14478, 1151);
            var okLine198 = okPercent198
                && line198.Contains("Index.vue")
                && line198.Contains("14478")
                && line198.Contains("1151")
                && line198.Contains("92%")
                && line198.Contains("文件未改动");
            Console.WriteLine($"  缩减百分比与终端行: {(okLine198 ? "OK" : "FAIL")}");

            // ③ 拒绝文案：新建文件不判定；命中时首句是结论，并给出三条可执行的下一步
            var big198 = new string('A', 14478);
            var small198 = new string('B', 1151);
            var blocked198 = WriteGuard.BlockMessage("UI/src/views/Sale/Customer/Index.vue", big198, small198) ?? "";
            var okBlock198 = WriteGuard.BlockMessage("new.vue", null, small198) is null    // 新建文件不判定
                && WriteGuard.BlockMessage("a.vue", new string('A', 2000), new string('B', 1000)) is null
                && WriteGuard.BlockMessage("a.vue", new string('A', 2000), "") is not null  // 覆盖成空内容同样拦
                && blocked198.StartsWith("写入被拦下：")
                && blocked198.Contains("14478")
                && blocked198.Contains("1151")
                && blocked198.Contains("92%")
                && blocked198.Contains("文件未改动")
                && blocked198.Contains("edit_file")            // 出口①：只改一部分 → 局部替换
                && blocked198.Contains("allowShrink=true")     // 出口②：确认要大幅精简 → 显式放行
                && blocked198.Contains("delete_file");         // 出口③：删文件别用写空内容
            // 首句被 ToolFailure 判为失败 → isError / 终端 x / 失败统计 / 重复失败护栏口径一致
            var okFail198 = ToolFailure.IsFailure("write_file", blocked198)
                && !ToolFailure.IsFailure("write_file", "已写入 a.vue（新建，1 行）");
            Console.WriteLine($"  拒绝文案与失败判定: {(okBlock198 && okFail198 ? "OK" : "FAIL")}");

            // ④ 端到端：非交互模式（ConfirmOrAbort 直接放行、不打印任何东西）下护栏仍然生效，文件一字不动
            var shrinkRoot198 = Path.Combine(Path.GetTempPath(), "skagent-writeguard-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(shrinkRoot198);
            try
            {
                var fs198 = new FileSystemPlugin(shrinkRoot198);
                fs198.WriteFile("big.vue", big198);
                var before198 = File.ReadAllText(Path.Combine(shrinkRoot198, "big.vue"));

                var blockedResult198 = fs198.WriteFile("big.vue", small198);
                var after198 = File.ReadAllText(Path.Combine(shrinkRoot198, "big.vue"));

                var allowedResult198 = fs198.WriteFile("big.vue", small198, allowShrink: true);
                var shrunk198 = File.ReadAllText(Path.Combine(shrinkRoot198, "big.vue"));

                var created198 = fs198.WriteFile("small-new.vue", small198);

                var okEndToEnd198 = before198.Length == 14478
                    && blockedResult198.StartsWith("写入被拦下：")   // 命中即拒绝
                    && after198.Length == 14478                      // 文件一字不动
                    && allowedResult198.StartsWith("已写入")          // 显式确认后放行
                    && shrunk198 == small198
                    && created198.StartsWith("已写入");              // 新建文件不受影响
                Console.WriteLine($"  端到端（非交互拦截/确认放行/新建放行）: {(okEndToEnd198 ? "OK" : "FAIL")}");

                var ok198 = okEdge198 && okLine198 && okBlock198 && okFail198 && okEndToEnd198;
                Console.WriteLine($"  【测试 3.198】{(ok198 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(shrinkRoot198, recursive: true); } catch { /* 清理失败不影响测试结论 */ }
            }
        }

        // 3.199 验证密度提醒的分级升级（P1-D）
        //       背景：第一版「达到 3 处就提醒一次并清零」会把同一句话每 3 处原样重放一遍，
        //       模型只会当背景音（与 ReconBudget 当初修掉的缺陷同源）。
        //       现在计数不清零、按窗口升级（3 / 6 / 9 处），越过硬阈值时收紧工具集。
        Console.WriteLine("【测试 3.199】验证密度提醒分级升级（P1-D）");
        {
            // ① 等级映射：每跨一个 WriteThreshold 窗口升一级，最高到强制（2）
            var okLevel199 = VerifyReminder.Level(0) == 0
                && VerifyReminder.Level(VerifyReminder.WriteThreshold - 1) == 0
                && VerifyReminder.Level(VerifyReminder.WriteThreshold) == 0
                && VerifyReminder.Level(VerifyReminder.WriteThreshold + 2) == 0
                && VerifyReminder.Level(VerifyReminder.WriteThreshold * 2) == 1
                && VerifyReminder.Level(VerifyReminder.WriteThreshold * 3 - 1) == 1
                && VerifyReminder.Level(VerifyReminder.WriteThreshold * 3) == 2
                && VerifyReminder.Level(VerifyReminder.WriteThreshold * 3 + 3) == 2
                && VerifyReminder.Level(9999) == 2;   // 夹取到最高级，不越界
            Console.WriteLine($"  等级映射（3/6/9 处）: {(okLevel199 ? "OK" : "FAIL")}");

            // ② 只在**跨窗口**时提醒：同一窗口内反复调用不会刷屏（这是与旧实现的根本区别）
            var okWindow199 = VerifyReminder.HintFor(VerifyReminder.WriteThreshold - 1) is null   // 单参老语义：未达标
                && VerifyReminder.HintFor(VerifyReminder.WriteThreshold) is not null              // 单参老语义：达标即返回
                && VerifyReminder.HintFor(VerifyReminder.WriteThreshold + 2) is not null
                && VerifyReminder.HintFor(3, 2) is not null      // 2 → 3：跨过第 1 个窗口
                && VerifyReminder.HintFor(4, 3) is null          // 同窗口（3/3 = 4/3 = 1）
                && VerifyReminder.HintFor(5, 4) is null
                && VerifyReminder.HintFor(6, 5) is not null      // 跨过第 2 个窗口
                && VerifyReminder.HintFor(8, 7) is null
                && VerifyReminder.HintFor(9, 8) is not null      // 跨过第 3 个窗口（硬阈值）
                && VerifyReminder.HintFor(18, 9) is not null     // 再次跨过硬窗口
                && VerifyReminder.HintFor(2, 0) is null;         // 仍未达标
            Console.WriteLine($"  只在跨窗口时提醒: {(okWindow199 ? "OK" : "FAIL")}");

            // ③ 硬阈值：达到 9 处仍未验证 → 调用方只开放验证类工具一轮
            var okHard199 = VerifyReminder.HardThreshold == VerifyReminder.WriteThreshold * 3
                && !VerifyReminder.ShouldForceVerify(0)
                && !VerifyReminder.ShouldForceVerify(VerifyReminder.HardThreshold - 1)
                && VerifyReminder.ShouldForceVerify(VerifyReminder.HardThreshold)
                && VerifyReminder.ShouldForceVerify(VerifyReminder.HardThreshold * 2);
            Console.WriteLine($"  硬阈值与强制判定: {(okHard199 ? "OK" : "FAIL")}");

            // ④ 三档文案逐级加重，且每一档都保留 IsInjectedPrompt 的识别片段
            var text0_199 = VerifyReminder.Format(VerifyReminder.WriteThreshold);
            var text1_199 = VerifyReminder.Format(VerifyReminder.WriteThreshold * 2);
            var text2_199 = VerifyReminder.Format(VerifyReminder.WriteThreshold * 3);
            var okText199 = text0_199.Contains("但还没有验证过")
                && text1_199.Contains("但还没有验证过")
                && text2_199.Contains("但还没有验证过")
                // 第 1 档保留原有可执行指引（3.175 组③ 的口径不能丢）
                && text0_199.Contains("run_build")
                && text0_199.Contains("run_tests")
                && text0_199.Contains("独立预算")
                && text0_199.Contains("不要为省步数跳过验证")
                // 第 2 档点名「上一次没生效」，不再是同一句话重放
                && text1_199.Contains("第 2 次提醒")
                && text1_199.Contains((VerifyReminder.WriteThreshold * 2).ToString())
                // 第 3 档说明已经升级为事实约束
                && text2_199.Contains("只开放验证类工具")
                && text2_199.Contains((VerifyReminder.WriteThreshold * 3).ToString())
                && text0_199 != text1_199 && text1_199 != text2_199
                // 显式指定等级时以参数为准（调用方按实际处数推算以外的场景）
                && VerifyReminder.Format(5, 1).Contains("第 2 次提醒")
                && VerifyReminder.Format(4, 2).Contains("只开放验证类工具")
                && VerifyReminder.Format(4, 2).Contains("4");
            Console.WriteLine($"  三档文案逐级加重: {(okText199 ? "OK" : "FAIL")}");

            // ⑤ 终端一行提示同样分三档，且始终比模型文案短（终端不复述整段）
            var line0_199 = VerifyReminder.ConsoleLine(VerifyReminder.WriteThreshold);
            var line1_199 = VerifyReminder.ConsoleLine(VerifyReminder.WriteThreshold * 2);
            var line2_199 = VerifyReminder.ConsoleLine(VerifyReminder.WriteThreshold * 3);
            var okLine199 = line0_199.Contains("已提醒模型先验证")
                && line1_199.Contains("第 2 次提醒")
                && line2_199.Contains("已升级为强制")
                && line2_199.Contains("只开放验证类工具一轮")
                && line0_199.Length < text0_199.Length
                && line1_199.Length < text1_199.Length
                && line2_199.Length < text2_199.Length
                && line0_199.Contains(VerifyReminder.WriteThreshold.ToString())
                && line1_199.Contains((VerifyReminder.WriteThreshold * 2).ToString())
                && line2_199.Contains((VerifyReminder.WriteThreshold * 3).ToString());
            Console.WriteLine($"  终端提示分档: {(okLine199 ? "OK" : "FAIL")}");

            // ⑥ 三档文案都必须被压缩识别为「系统注入」（否则下一轮压缩会当成用户最新指令）
            var okMarker199 = AgentService.IsInjectedPrompt(text0_199)
                && AgentService.IsInjectedPrompt(text1_199)
                && AgentService.IsInjectedPrompt(text2_199);
            Console.WriteLine($"  三档文案均可被识别为注入: {(okMarker199 ? "OK" : "FAIL")}");

            // ⑦ 强制工具集只看验证类：write_file 不在其中，run_build/run_tests/run_lint 在
            var okSet199 = StepBudget.IsVerificationTool("run_build")
                && StepBudget.IsVerificationTool("run_tests")
                && StepBudget.IsVerificationTool("BuildPlugin.Run_Lint")
                && !StepBudget.IsVerificationTool("write_file")
                && !StepBudget.IsVerificationTool("read_file");
            Console.WriteLine($"  强制轮工具集口径: {(okSet199 ? "OK" : "FAIL")}");

            var ok199 = okLevel199 && okWindow199 && okHard199 && okText199
                && okLine199 && okMarker199 && okSet199;
            Console.WriteLine($"  【测试 3.199】{(ok199 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.200 侦察预算第 2 次提醒升级为工具集限制（P1-E）
        // 真实会话 20261107-174717：「已连续 8 步未改动任何文件」触发 12 次，「16 步（第 2 次提醒）」
        // 2 次，结果 grep 反而从 25 涨到 52（edit_file 只有 10 次）——只加重措辞只会让模型换个关键词继续搜，
        // 因此 16 步起必须把纯读类工具从工具集里剔除一轮，让「读不到新东西」成为事实约束。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.200】侦察预算第 2 次提醒升级为工具集限制（禁用纯读类工具一轮）");

            // ① 纯读类工具识别：只认 grep / glob / read_file / file_outline（支持 Plugin.fn、大小写不敏感、取末段）
            var okIsRead200 = ReconBudget.IsReadTool("grep")
                && ReconBudget.IsReadTool("glob")
                && ReconBudget.IsReadTool("read_file")
                && ReconBudget.IsReadTool("file_outline")
                && ReconBudget.IsReadTool("FileSystemPlugin.Read_File")
                && ReconBudget.IsReadTool("GREP")
                && ReconBudget.IsReadTool("  glob  ");
            // 刻意不把 run_command / git_* 算进去：它们既可能读也可能写，按名字猜会把
            // 「跑一次构建、看一眼 git diff」也挡掉，反而把模型逼向更差的绕行路径。
            var okNotRead200 = !ReconBudget.IsReadTool("run_command")
                && !ReconBudget.IsReadTool("git_diff")
                && !ReconBudget.IsReadTool("write_file")
                && !ReconBudget.IsReadTool("edit_file")
                && !ReconBudget.IsReadTool("run_build")
                && !ReconBudget.IsReadTool("file_outline_extra")
                && !ReconBudget.IsReadTool(null)
                && !ReconBudget.IsReadTool("")
                && !ReconBudget.IsReadTool("   ");
            Console.WriteLine($"  纯读类工具识别（四个读工具 + 非读类/空值不误判）: {(okIsRead200 && okNotRead200 ? "OK" : "FAIL")}");

            // ② 阈值：RestrictThreshold = 两个窗口（16 步），15 步不收紧、16 步起收紧
            var okThreshold200 = ReconBudget.RestrictThreshold == ReconBudget.StepThreshold * 2
                && ReconBudget.RestrictThreshold == 16
                && ReconBudget.RestrictThreshold < ReconBudget.HardThreshold
                && !ReconBudget.ShouldRestrictReads(ReconBudget.RestrictThreshold - 1)
                && ReconBudget.ShouldRestrictReads(ReconBudget.RestrictThreshold)
                && ReconBudget.ShouldRestrictReads(ReconBudget.RestrictThreshold + 1)
                && ReconBudget.ShouldRestrictReads(999)
                // 16~23 步之间是这次要补的空洞：以前只有劝告、没有任何工具集后果
                && ReconBudget.ShouldRestrictReads(ReconBudget.RestrictThreshold)
                && !ReconBudget.ShouldForceWrite(ReconBudget.RestrictThreshold)
                && ReconBudget.Level(ReconBudget.RestrictThreshold) == 1;
            Console.WriteLine($"  收紧阈值（16 步起、低于硬阈值、等级仍为 1）: {(okThreshold200 ? "OK" : "FAIL")}");

            // ③ 第 2 次提醒的文案必须明说「本轮已禁用哪四个工具」，否则模型无从知道搜索已经不可用
            var text200 = ReconBudget.Format(ReconBudget.RestrictThreshold);
            var line200 = ReconBudget.ConsoleLine(ReconBudget.RestrictThreshold);
            var okText200 = text200.Contains("第 2 次提醒", StringComparison.Ordinal)
                && text200.Contains("一处文件都没改", StringComparison.Ordinal)
                && text200.Contains("grep", StringComparison.Ordinal)
                && text200.Contains("glob", StringComparison.Ordinal)
                && text200.Contains("read_file", StringComparison.Ordinal)
                && text200.Contains("file_outline", StringComparison.Ordinal)
                && text200.Contains("edit_file", StringComparison.Ordinal)
                && text200.Contains("自动恢复", StringComparison.Ordinal)
                && text200.Contains(ReconBudget.RestrictThreshold.ToString(), StringComparison.Ordinal);
            var okLine200 = line200.Contains("第 2 次提醒", StringComparison.Ordinal)
                && line200.Contains("grep/glob/read_file/file_outline", StringComparison.Ordinal)
                && line200.Contains(ReconBudget.RestrictThreshold.ToString(), StringComparison.Ordinal)
                && line200.Length < text200.Length;
            Console.WriteLine($"  第 2 次提醒文案（禁用清单/恢复说明/终端行更短）: {(okText200 && okLine200 ? "OK" : "FAIL")}");

            // ④ 注入识别：收紧档文案仍带固定片段，压缩时才不会被当成用户的最新指令
            var okMarker200 = AgentService.IsInjectedPrompt(text200)
                && AgentService.IsInjectedPrompt(ReconBudget.Format(ReconBudget.HardThreshold))
                && AgentService.IsInjectedPrompt(ReconBudget.Format(999));
            Console.WriteLine($"  三档文案仍可被识别为注入: {(okMarker200 ? "OK" : "FAIL")}");

            // ⑤ 原有分级行为不能被这次改动破坏：8/24 两档的固定片段与强制文案保持原样
            var okRegression200 = ReconBudget.Format(8).Contains("一处文件都没改", StringComparison.Ordinal)
                && ReconBudget.Format(ReconBudget.HardThreshold).Contains("一处文件都没改", StringComparison.Ordinal)
                && ReconBudget.Format(ReconBudget.HardThreshold).Contains("只开放写文件类工具", StringComparison.Ordinal)
                && ReconBudget.ConsoleLine(ReconBudget.HardThreshold).Contains("已只开放写文件类工具一轮", StringComparison.Ordinal)
                && ReconBudget.HintFor(9, 8) is null                                  // 同窗口内仍不重复
                && ReconBudget.HintFor(ReconBudget.RestrictThreshold, 15) is { } h200
                && h200.Contains("第 2 次提醒", StringComparison.Ordinal)
                && ReconBudget.Level(15) == 0 && ReconBudget.Level(16) == 1 && ReconBudget.Level(23) == 1
                && ReconBudget.Level(24) == 2
                && ReconBudget.Advance(5, 1, false) == 0;
            Console.WriteLine($"  既有分档/强制/推进逻辑回归: {(okRegression200 ? "OK" : "FAIL")}");

            var ok200 = okIsRead200 && okNotRead200 && okThreshold200
                && okText200 && okLine200 && okMarker200 && okRegression200;
            Console.WriteLine($"  【测试 3.200】{(ok200 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.201 读取后台命令对已结算 PID 首行直接给结束状态（P2-F）
        // 真实会话 20261107-174717：call 70 在 wait_command 已报「PID 45276 已结束」之后又去
        // read_command_output(pid=45276) 一次，白跑一步。现在命中已结算 PID 时首行直接给
        // 「已结束（退出码 N），无需轮询；完整输出见日志路径」，运行中的 PID 行为保持不变。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.201】读取后台命令对已结算 PID 首行直接给结束状态（P2-F）");

            var readRoot = Path.Combine(Path.GetTempPath(), "skagent-readout-test-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(readRoot);
            var readReg = new BackgroundCommandRegistry();
            var isWinRead = OperatingSystem.IsWindows();
            var sampleRead = Path.Combine(readRoot, "sample.txt");
            File.WriteAllText(sampleRead, "hello\nworld\n");

            async Task<bool> WaitExitedAsync(int p)
            {
                for (var i = 0; i < 50; i++)
                {
                    if (readReg.List().FirstOrDefault(s => s.Pid == p) is { Running: false } or null) return true;
                    await Task.Delay(100);
                }
                return false;
            }

            try
            {
                // ① 退出码 0：首行给出「已结束（退出码 0），无需轮询；完整输出见日志路径」，日志尾部仍然返回
                var okCmdR = isWinRead ? "echo alpha & echo beta" : "echo alpha; echo beta";
                var (ok1R, msg1R) = readReg.Start(okCmdR, readRoot, readRoot);
                var pid1R = ParsePid(msg1R);
                var settled1R = ok1R && pid1R > 0 && await WaitExitedAsync(pid1R);
                var read1 = settled1R ? readReg.ReadOutput(pid1R, 10) : "";
                var first1 = read1.Split('\n')[0];
                var snap1R = settled1R ? readReg.List().FirstOrDefault(s => s.Pid == pid1R) : null;
                var okReadDone = settled1R
                    && first1.Contains("已结束（退出码 0）", StringComparison.Ordinal)
                    && first1.Contains("无需轮询", StringComparison.Ordinal)
                    && first1.Contains("完整输出见日志路径", StringComparison.Ordinal)
                    && snap1R is not null && first1.Contains(snap1R.LogPath, StringComparison.Ordinal)
                    && read1.Contains("alpha", StringComparison.Ordinal)
                    && read1.Contains("beta", StringComparison.Ordinal)
                    && !ToolFailure.IsFailure("read_command_output", read1);

                // ② 非零退出码：首行给出退出码，但仍不算工具失败
                //    （read_command_output 刻意不在 ToolFailure.ExitCodeTools 里——它是「看日志」不是「跑命令」）
                var failCmdR = isWinRead ? "exit /b 3" : "exit 3";
                var (_, msg2R) = readReg.Start(failCmdR, readRoot, readRoot);
                var pid2R = ParsePid(msg2R);
                var settled2R = pid2R > 0 && await WaitExitedAsync(pid2R);
                var read2 = settled2R ? readReg.ReadOutput(pid2R, 5) : "";
                var okReadFail = settled2R
                    && read2.Split('\n')[0].Contains("已结束（退出码 3）", StringComparison.Ordinal)
                    && !ToolFailure.IsFailure("read_command_output", read2);

                // ③ 筛选类退出码 1 是结果不是失败：首行加注，避免模型以为任务失败又去重跑
                var filterCmdR = isWinRead
                    ? $"findstr /i zzzznomatch \"{sampleRead}\""
                    : $"grep -i zzzznomatch \"{sampleRead}\"";
                var (_, msg3R) = readReg.Start(filterCmdR, readRoot, readRoot);
                var pid3R = ParsePid(msg3R);
                var settled3R = pid3R > 0 && await WaitExitedAsync(pid3R);
                var read3 = settled3R ? readReg.ReadOutput(pid3R, 5) : "";
                var first3 = read3.Split('\n')[0];
                var okReadBenign = settled3R
                    && first3.Contains("已结束（退出码 1）", StringComparison.Ordinal)
                    && first3.Contains("正常结果", StringComparison.Ordinal)
                    && first3.Contains("不是失败", StringComparison.Ordinal)
                    && !ToolFailure.IsFailure("read_command_output", read3);

                // ④ 运行中的 PID：行为不变——不出现「已结束 / 无需轮询」，仍能读到日志尾部
                var longCmdR = isWinRead ? "ping -n 60 127.0.0.1 > nul" : "sleep 60";
                var (_, msg4R) = readReg.Start(longCmdR, readRoot, readRoot);
                var pid4R = ParsePid(msg4R);
                var read4 = pid4R > 0 ? readReg.ReadOutput(pid4R, 5) : "";
                var running4R = pid4R > 0 && readReg.List().FirstOrDefault(s => s.Pid == pid4R)?.Running == true;
                var okReadRunning = running4R
                    && !read4.Contains("已结束", StringComparison.Ordinal)
                    && !read4.Contains("无需轮询", StringComparison.Ordinal)
                    && read4.Contains($"PID {pid4R}", StringComparison.Ordinal);
                if (pid4R > 0) readReg.Stop(pid4R);

                // ⑤ 未登记的 PID：保持原有可读提示，仍按失败识别
                var read5 = readReg.ReadOutput(999999, 5);
                var okReadMissing = read5.Contains("未找到 PID 999999", StringComparison.Ordinal)
                    && ToolFailure.IsFailure("read_command_output", read5);

                // ⑥ 契约：安静 + 可并行（纯读，不打印内容）
                var okReadContract = ToolContracts.IsQuiet("read_command_output")
                    && ToolContracts.IsParallel("read_command_output");

                Console.WriteLine($"  已结算 PID 首行给退出码与日志路径: {(okReadDone ? "OK" : "FAIL")}");
                Console.WriteLine($"  非零退出码仍不误判失败: {(okReadFail ? "OK" : "FAIL")}");
                Console.WriteLine($"  筛选类退出码 1 加注不是失败: {(okReadBenign ? "OK" : "FAIL")}");
                Console.WriteLine($"  运行中 PID 行为不变: {(okReadRunning ? "OK" : "FAIL")}");
                Console.WriteLine($"  未知 PID 可读提示: {(okReadMissing ? "OK" : "FAIL")}");
                Console.WriteLine($"  安静与并行契约: {(okReadContract ? "OK" : "FAIL")}");
                var ok201 = okReadDone && okReadFail && okReadBenign && okReadRunning && okReadMissing && okReadContract;
                Console.WriteLine($"  【测试 3.201】{(ok201 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                readReg.StopAll();
                try { Directory.Delete(readRoot, recursive: true); } catch { /* 清理失败不影响测试结论 */ }
            }
        }

        // -----------------------------------------------------------------
        // 3.202 结构性折叠忽略系统注入的伪用户消息（P2-G 压缩复盘）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.202】结构性折叠忽略系统注入的伪用户消息（长任务里注入提醒不再让折叠永不触发）");

            static ChatMessageContent Msg202(AuthorRole role, string text)
                => new(role, text);

            var toolRoundTrip202 = new List<ChatMessageContent>
            {
                Msg202(AuthorRole.Assistant, "先看实体定义。"),
                Msg202(AuthorRole.Tool, "read_file: public class Sale_Customer { ... }"),
                Msg202(AuthorRole.Assistant, "再看服务层。"),
                Msg202(AuthorRole.Tool, "read_file: public class CustomerService { ... }"),
            };

            // ① 关键回归：工具循环中途注入的提醒（AuthorRole.User + agent.injected 标记）
            //    不得阻断结构性折叠。修复前按角色一刀切恒为 false，实测 115 步会话 6 次压缩
            //    全部走完整模型摘要，结构性折叠一次也没触发。
            var todoNudge202 = AgentService.InjectedUserMessage("你还没有用 todo_write 建立任务清单：这个任务超过 3 步。");
            var withTodoNudge202 = new List<ChatMessageContent>(toolRoundTrip202) { todoNudge202 };
            var okInjectedNudge202 = AgentService.ShouldUseStructuralSummary(true, withTodoNudge202);
            Console.WriteLine($"  注入的任务清单提醒不再阻断折叠: {(okInjectedNudge202 ? "OK" : "FAIL")}");

            // ② 文案兜底：标记不随会话落盘，续聊重建的历史只剩文案，也必须认成注入
            var textOnlyNudge202 = Msg202(AuthorRole.User, VerifyReminder.Format(3));
            var withTextNudge202 = new List<ChatMessageContent>(toolRoundTrip202) { textOnlyNudge202 };
            var okTextNudge202 = AgentService.IsInjectedPrompt(textOnlyNudge202)
                && AgentService.ShouldUseStructuralSummary(true, withTextNudge202);
            Console.WriteLine($"  纯文案注入提醒同样不阻断折叠: {(okTextNudge202 ? "OK" : "FAIL")}");

            // ③ 真实用户消息仍然阻断折叠（目标/约束/被推翻的决定必须交给模型压）
            var realUser202 = Msg202(AuthorRole.User, "客户超过 1 个月无跟进自动进公海，有报价的享 2 个月保护期");
            var withRealUser202 = new List<ChatMessageContent>(toolRoundTrip202) { realUser202 };
            var okRealUser202 = !AgentService.ShouldUseStructuralSummary(true, withRealUser202);
            Console.WriteLine($"  真实用户消息仍走模型摘要: {(okRealUser202 ? "OK" : "FAIL")}");

            // ④ 注入提醒与真实用户消息并存时仍必须走模型摘要（不能被注入提醒掩盖真实约束）
            var withBoth202 = new List<ChatMessageContent>(toolRoundTrip202) { todoNudge202, realUser202 };
            var okBoth202 = !AgentService.ShouldUseStructuralSummary(true, withBoth202);
            Console.WriteLine($"  注入提醒+真实消息并存仍走模型摘要: {(okBoth202 ? "OK" : "FAIL")}");

            // ⑤ 轮首压缩即便只有工具往返也不折叠（midTurn=false 的口径不变）
            var okTurnHead202 = !AgentService.ShouldUseStructuralSummary(false, withTodoNudge202);
            Console.WriteLine($"  轮首压缩口径不变: {(okTurnHead202 ? "OK" : "FAIL")}");

            var ok202 = okInjectedNudge202 && okTextNudge202 && okRealUser202 && okBoth202 && okTurnHead202;
            Console.WriteLine($"  【测试 3.202】{(ok202 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.203 结构性折叠不占用中途压缩额度（P2-G 压缩复盘）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.203】结构性折叠不占用中途压缩额度（免费折叠不再把 6 次摘要额度提前耗尽）");

            // ① 没压缩成功（阈值未到 / 无安全裁剪点 / 空转 / 摘要失败）不计数
            var notCompacted203 = AgentService.CompactionResult.NotCompacted;
            var okNotCompacted203 = !notCompacted203.Compacted
                && !notCompacted203.Structural
                && !AgentService.ShouldCountMidTurnCompaction(notCompacted203);
            Console.WriteLine($"  未压缩不占额度: {(okNotCompacted203 ? "OK" : "FAIL")}");

            // ② 结构性折叠（不发起模型请求）不占用 MaxMidTurnCompactions 额度。
            //    修复前它与模型摘要共用一个计数器：6 次免费折叠就把额度耗尽，之后只能
            //    DropOldestForOverflow 无摘要静默丢弃（实测 115 步会话 6 次摘要 + 5 次丢弃）。
            var structural203 = AgentService.CompactionResult.Done(structural: true);
            var okStructural203 = structural203.Compacted
                && structural203.Structural
                && !AgentService.ShouldCountMidTurnCompaction(structural203);
            Console.WriteLine($"  结构性折叠不占额度: {(okStructural203 ? "OK" : "FAIL")}");

            // ③ 真正调了模型的摘要仍照常计数（额度语义是「单轮最多几次完整摘要请求」）
            var modelSummary203 = AgentService.CompactionResult.Done(structural: false);
            var okModelSummary203 = modelSummary203.Compacted
                && !modelSummary203.Structural
                && AgentService.ShouldCountMidTurnCompaction(modelSummary203);
            Console.WriteLine($"  模型摘要照常计数: {(okModelSummary203 ? "OK" : "FAIL")}");

            // ④ 行为回归：连续 6 次结构性折叠后额度仍为零消耗，中途闸门不因「压过 6 次」而误判到达上限；
            //    只有 6 次真实模型摘要才会触发 IsMidTurnCapReached。
            const int max203 = 6;
            var compactions203 = 0;
            for (var i = 0; i < max203; i++)
                if (AgentService.ShouldCountMidTurnCompaction(structural203)) compactions203++;
            var okFreeFolds203 = compactions203 == 0
                && !AgentService.IsMidTurnCapReached(compactions203, max203, estimate: 1_000_000, maxTokens: 100_000);

            for (var i = 0; i < max203; i++)
                if (AgentService.ShouldCountMidTurnCompaction(modelSummary203)) compactions203++;
            var okPaidSummaries203 = compactions203 == max203
                && AgentService.IsMidTurnCapReached(compactions203, max203, estimate: 1_000_000, maxTokens: 100_000);
            Console.WriteLine($"  6 次折叠不耗尽额度、6 次摘要才到上限: {(okFreeFolds203 && okPaidSummaries203 ? "OK" : "FAIL")}");

            var ok203 = okNotCompacted203 && okStructural203 && okModelSummary203 && okFreeFolds203 && okPaidSummaries203;
            Console.WriteLine($"  【测试 3.203】{(ok203 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.204 结构折叠不得重复追加程序块（P2-G 压缩复盘）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.204】结构折叠不得重复追加程序块（40 次折叠摘要长度不再线性膨胀）");

            static int CountTag204(string text, string tag)
            {
                var count = 0;
                var at = text.IndexOf($"<{tag}>", StringComparison.Ordinal);
                while (at >= 0)
                {
                    count++;
                    at = text.IndexOf($"<{tag}>", at + tag.Length + 2, StringComparison.Ordinal);
                }
                return count;
            }

            static string FoldOnce204(string? previous)
            {
                var summary = string.IsNullOrWhiteSpace(previous)
                    ? AgentService.StructuralFoldPlaceholder
                    : AgentService.StripProgramBlocks(previous);
                if (string.IsNullOrWhiteSpace(summary))
                    summary = AgentService.StructuralFoldPlaceholder;

                var readFiles = new HashSet<string> { "src/Entites/Customer.cs", "src/Services/CustomerService.cs" };
                var modifiedFiles = new HashSet<string> { "src/Views/Customer/Index.vue" };
                var readNotes = new Dictionary<string, string> { ["src/Services/CustomerService.cs"] = "已完整读取" };
                var digests = new Dictionary<string, string>
                {
                    ["src/Entites/Customer.cs"] = "L3: public class Customer\nL5: public int Id { get; set; }",
                };
                var buildStates = new Dictionary<string, AgentService.BuildStateEntry>
                {
                    ["run_build"] = new("run_build", "target=UI", "（退出码 0，用时 1.0s）", ""),
                };

                if (!string.IsNullOrWhiteSpace(previous))
                {
                    AgentService.MergeFileListsFromSummary(previous, readFiles, modifiedFiles);
                    AgentService.MergeReadNotesFromSummary(previous, readNotes);
                    AgentService.MergeReadDigestsFromSummary(previous, digests);
                    AgentService.MergeBuildStatesFromSummary(previous, buildStates);
                }
                readFiles.ExceptWith(modifiedFiles);
                AgentService.RemoveDigestsForModifiedFiles(digests, modifiedFiles);

                var sb = new StringBuilder(summary);
                sb.Append(AgentService.FormatFileLists(readFiles, modifiedFiles, readNotes));
                sb.Append(AgentService.FormatReadDigests(digests));
                sb.Append(AgentService.FormatBuildStates(buildStates));
                sb.Append(AgentService.FormatTaskStates(new List<TodoPlugin.TodoItem>
                {
                    new("完成实体修改", "completed"),
                    new("补接口实现", "in_progress"),
                }));
                return sb.ToString();
            }

            static string FoldOnceLegacy204(string? previous)
            {
                var summary = string.IsNullOrWhiteSpace(previous)
                    ? AgentService.StructuralFoldPlaceholder
                    : previous!;

                var readFiles = new HashSet<string> { "src/Entites/Customer.cs", "src/Services/CustomerService.cs" };
                var modifiedFiles = new HashSet<string> { "src/Views/Customer/Index.vue" };
                var readNotes = new Dictionary<string, string> { ["src/Services/CustomerService.cs"] = "已完整读取" };
                var digests = new Dictionary<string, string>
                {
                    ["src/Entites/Customer.cs"] = "L3: public class Customer\nL5: public int Id { get; set; }",
                };
                var buildStates = new Dictionary<string, AgentService.BuildStateEntry>
                {
                    ["run_build"] = new("run_build", "target=UI", "（退出码 0，用时 1.0s）", ""),
                };

                if (!string.IsNullOrWhiteSpace(previous))
                {
                    AgentService.MergeFileListsFromSummary(previous, readFiles, modifiedFiles);
                    AgentService.MergeReadNotesFromSummary(previous, readNotes);
                    AgentService.MergeReadDigestsFromSummary(previous, digests);
                    AgentService.MergeBuildStatesFromSummary(previous, buildStates);
                }
                readFiles.ExceptWith(modifiedFiles);
                AgentService.RemoveDigestsForModifiedFiles(digests, modifiedFiles);

                var sb = new StringBuilder(summary);
                sb.Append(AgentService.FormatFileLists(readFiles, modifiedFiles, readNotes));
                sb.Append(AgentService.FormatReadDigests(digests));
                sb.Append(AgentService.FormatBuildStates(buildStates));
                sb.Append(AgentService.FormatTaskStates(new List<TodoPlugin.TodoItem>
                {
                    new("完成实体修改", "completed"),
                    new("补接口实现", "in_progress"),
                }));
                return sb.ToString();
            }

            var tags204 = new[] { "read-files", "modified-files", "read-digests", "build-state", "task-state" };

            // ① 剥离：正文保留、五类程序块全部消失（read-files 故意叠两份）
            var contaminated204 = new StringBuilder()
                .Append("【用户目标】修复客户跟进\n\n### 已完成\n- [x] 修改实体")
                .Append("\n\n<read-files>\nsrc/Old/A.cs\n</read-files>")
                .Append("\n\n<read-files>\nsrc/Old/B.cs\n</read-files>")
                .Append("\n\n<modified-files>\nsrc/Old/C.cs\n</modified-files>")
                .Append("\n\n<read-digests>\n## src/Old/A.cs\nL1: class A\n</read-digests>")
                .Append("\n\n<build-state>\ntool: run_build\nverdict: ok\n</build-state>")
                .Append("\n\n<task-state>\n- [x] 旧任务\n</task-state>")
                .ToString();
            var stripped204 = AgentService.StripProgramBlocks(contaminated204);
            var okStripAll204 = tags204.All(tag => CountTag204(stripped204, tag) == 0);
            var okBodyPreserved204 = stripped204.Contains("【用户目标】修复客户跟进")
                && stripped204.Contains("### 已完成")
                && stripped204.Contains("- [x] 修改实体");

            // ② 40 次折叠后每类块恰一份，且长度从第二轮起恒定
            string? folded204 = null;
            var lengths204 = new List<int>();
            for (var i = 0; i < 40; i++)
            {
                folded204 = FoldOnce204(folded204);
                lengths204.Add(folded204.Length);
            }
            var okSingleCopy204 = tags204.All(tag => CountTag204(folded204!, tag) == 1);
            var okBounded204 = lengths204.Skip(1).All(l => l == lengths204[1]);

            // ③ 旧逻辑每轮叠一份（40 轮 → 40 份），改后逻辑能把膨胀历史一次性收敛
            string? legacy204 = null;
            for (var i = 0; i < 40; i++)
                legacy204 = FoldOnceLegacy204(legacy204);
            var okLegacyGrows204 = CountTag204(legacy204!, "read-files") == 40;
            var healed204 = FoldOnce204(legacy204);
            var okHeals204 = tags204.All(tag => CountTag204(healed204, tag) == 1);

            // ④ 只有程序块、没有正文时回退占位文本
            var onlyBlocks204 = new StringBuilder()
                .Append("<read-files>\nsrc/Old/A.cs\n</read-files>")
                .Append("\n\n<modified-files>\nsrc/Old/C.cs\n</modified-files>")
                .Append("\n\n<read-digests>\n## src/Old/A.cs\nL1: class A\n</read-digests>")
                .Append("\n\n<build-state>\ntool: run_build\nverdict: ok\n</build-state>")
                .Append("\n\n<task-state>\n- [x] 旧任务\n</task-state>")
                .ToString();
            var okPlaceholder204 = string.IsNullOrWhiteSpace(AgentService.StripProgramBlocks(onlyBlocks204))
                && FoldOnce204(onlyBlocks204).StartsWith(AgentService.StructuralFoldPlaceholder, StringComparison.Ordinal);

            Console.WriteLine($"  剥离后五类程序块全清零: {(okStripAll204 ? "OK" : "FAIL")}");
            Console.WriteLine($"  正文保留: {(okBodyPreserved204 ? "OK" : "FAIL")}");
            Console.WriteLine($"  40 次折叠每类块恰一份: {(okSingleCopy204 ? "OK" : "FAIL")}");
            Console.WriteLine($"  40 次折叠长度恒定（首轮 {lengths204[0]} / 末轮 {lengths204[^1]}）: {(okBounded204 ? "OK" : "FAIL")}");
            Console.WriteLine($"  旧逻辑 40 轮叠出 40 份: {(okLegacyGrows204 ? "OK" : "FAIL")}");
            Console.WriteLine($"  膨胀历史一次折叠收敛为一份: {(okHeals204 ? "OK" : "FAIL")}");
            Console.WriteLine($"  纯程序块摘要回退占位文本: {(okPlaceholder204 ? "OK" : "FAIL")}");

            var ok204 = okStripAll204 && okSingleCopy204 && okBounded204 && okBodyPreserved204
                && okLegacyGrows204 && okHeals204 && okPlaceholder204;
            Console.WriteLine($"  【测试 3.204】{(ok204 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.205 P1-4 固化：show_intent 意图树（缩进 / 折行 / 规则与计划拆行）
        //       背景（用户反馈）：「终端我理解中的任务 排版优化下 现在看着很乱」→
        //       「我觉得没必要换个边框 到不如用缩进，类似子目录一样」「规则已经分了 R1~R3，
        //       最好是 R1+标题 独立一行，下面一行是介绍」。
        //       旧版画边框（┌─ … ┐ / │ / └─ … ┘）：右边框每行吃 6 列、规则与计划被当普通文本重折、
        //       │ ─ ┌ 还是 East-Asian Ambiguous（中文终端可能按双列渲染）。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.205】show_intent 意图树（缩进 / 折行 / 规则与计划拆行）");

            // ① 标题走 `* ` 槽，字段走 `  - `，正文缩进 4 列；空字段整段跳过
            var tree205 = IntentionPlugin.RenderIntent(
                "生成员工档案表等4个HTML模板",
                "源接口已有4个RichText模板",
                "",
                "1.读源结构 2.复用源模板 3.自检占位符 4.交付",
                100);
            var rows205 = tree205.Replace("\r\n", "\n").Split('\n').Where(l => l.Length > 0).ToList();

            var okLayout205 = rows205[0] == "* " + IntentionPlugin.IntentTitle
                && rows205.Contains("  - 目标")
                && rows205.Contains("  - 复用")
                && rows205.Contains("  - 计划")
                && !rows205.Any(l => l.StartsWith("  - 规则", StringComparison.Ordinal))  // 空字段跳过
                && rows205.Contains("    源接口已有4个RichText模板")
                && !tree205.Contains('│') && !tree205.Contains('┌') && !tree205.Contains('└');

            // 字段之间空一行（用户反馈「重点是没有段落感」）；空字段不留下多余空行
            var allRows205 = tree205.Replace("\r\n", "\n").Split('\n').ToList();
            var reuseRow205 = allRows205.FindIndex(l => l == "  - 复用");
            var planRow205 = allRows205.FindIndex(l => l == "  - 计划");
            var okFieldGap205 = reuseRow205 > 0
                && planRow205 == reuseRow205 + 3              // 复用 → 正文 → 空行 → 计划
                && allRows205[reuseRow205 + 2].Length == 0;

            // ② 超宽内容折行：每行都不超宽，续行保持 4 列缩进，且不丢字
            var longText205 = string.Join(" ", Enumerable.Repeat("客户超过三十天无跟进自动进入公海", 8));
            var treeLong205 = IntentionPlugin.RenderIntent("目标", "", "", longText205, 80);
            var longRows205 = treeLong205.Replace("\r\n", "\n").Split('\n').Where(l => l.Length > 0).ToList();
            var okWrap205 = longRows205.Count > 3
                && longRows205.All(l => TerminalUi.DisplayWidth(l) <= 79)
                && longRows205.Where(l => !l.StartsWith("  - ", StringComparison.Ordinal) && l != "* " + IntentionPlugin.IntentTitle)
                    .All(l => l.StartsWith("    ", StringComparison.Ordinal));

            var joinedLong205 = longRows205
                .Where(l => l.StartsWith("    ", StringComparison.Ordinal))
                .Select(l => l.Trim())
                .Aggregate("", (a, b) => a + b)
                .Replace(" ", "");
            var okNoLoss205 = joinedLong205.Contains("客户超过三十天无跟进自动进入公海", StringComparison.Ordinal)
                && joinedLong205.EndsWith("进入公海", StringComparison.Ordinal);

            // ③ 窄窗口不强行留白（旧版按 MinBoxWidth 硬排），只保证不超宽
            var narrow205 = IntentionPlugin.RenderIntent("目标", "", "", "计划", 20);
            var okNarrow205 = narrow205.Replace("\r\n", "\n").Split('\n')
                .Where(l => l.Length > 0)
                .All(l => TerminalUi.DisplayWidth(l) <= 19);

            // ④ 规则拆行：R1/R2 标题独立一行，介绍缩进 8 列
            var rules205 = "R1「一个月没有跟进记录的，就掉公海」：改公海/归属标记与最后跟进时间。\n"
                         + "执行者方案未定：A=定时扫描 / B=仅查询时计算。\n"
                         + "R2「报价客户，保护2个月」：改保护期截止，用户保存报价时写入。";
            var split205 = IntentionPlugin.SplitRules(rules205);
            var okSplitRules205 = split205.Count == 2
                && split205[0].Title == "R1 「一个月没有跟进记录的，就掉公海」"   // 编号与引号之间补空格
                && split205[0].Body.StartsWith("改公海/归属标记", StringComparison.Ordinal)
                && split205[0].Body.Contains("执行者方案未定", StringComparison.Ordinal)  // 续行并入上一条
                && split205[1].Title == "R2 「报价客户，保护2个月」"
                && split205[1].Body.StartsWith("改保护期截止", StringComparison.Ordinal);

            // 没有 R\d 行首的文本不硬拆（返回空列表，调用方按普通正文排）
            var okSplitRulesFallback205 = IntentionPlugin.SplitRules("只有一段说明，没有任何编号").Count == 0
                && IntentionPlugin.SplitRules("").Count == 0;

            // 渲染后：标题与介绍分行，介绍比标题多缩进 4 列
            var treeRules205 = IntentionPlugin.RenderIntent("", "", rules205, "", 100);
            var ruleRows205 = treeRules205.Replace("\r\n", "\n").Split('\n').Where(l => l.Length > 0).ToList();
            var okRulesRender205 = ruleRows205.Any(l => l.StartsWith("    R1 「", StringComparison.Ordinal))
                && ruleRows205.Any(l => l.StartsWith("        ", StringComparison.Ordinal))
                && ruleRows205.Count(l => l.StartsWith("    R", StringComparison.Ordinal)) == 2;

            // ⑤ 计划拆行：`1) 2)` 各自一行，续行对齐到编号之后
            var plan205 = "1) 补全只读侦察：实体字段、跟进记录表、划拨逻辑；2) 就执行者方案向用户确认；"
                        + "3) 后端：跟进记录读写与划拨校验；4) 前端加选项卡；5) run_build / run_tests 验证。";
            var steps205 = IntentionPlugin.SplitPlan(plan205);
            var okSplitPlan205 = steps205.Count == 5
                && steps205[0].Marker == "1)" && steps205[0].Body.StartsWith("补全只读侦察", StringComparison.Ordinal)
                && !steps205[0].Body.EndsWith('；')
                && steps205[4].Marker == "5)" && steps205[4].Body.StartsWith("run_build", StringComparison.Ordinal);

            // 已用换行写好的计划同样拆；只有一个编号时不拆（返回空列表）
            var okSplitPlanFallback205 = IntentionPlugin.SplitPlan("1) 只做一件事").Count == 0
                && IntentionPlugin.SplitPlan("没有任何编号的一段计划").Count == 0
                && IntentionPlugin.SplitPlan("1) 第一步\n2) 第二步").Count == 2;

            var treePlan205 = IntentionPlugin.RenderIntent("", "", "", plan205, 100);
            var planRows205 = treePlan205.Replace("\r\n", "\n").Split('\n').Where(l => l.Length > 0).ToList();
            var okPlanRender205 = planRows205.Count(l => l.StartsWith("    1) ", StringComparison.Ordinal)) == 1
                && planRows205.Any(l => l.StartsWith("    5) run_build", StringComparison.Ordinal))
                && !planRows205.Any(l => l.Contains("；2)", StringComparison.Ordinal));

            // ⑥ WrapToWidth 纯函数：空格处断行保住英文单词、无空格按字符断、空串返回空
            var wrappedEn205 = IntentionPlugin.WrapToWidth("npm run build:prod --mode production", 12);
            var okWrapEn205 = wrappedEn205.Count > 1
                && wrappedEn205.All(l => TerminalUi.DisplayWidth(l) <= 12)
                && !wrappedEn205.Any(l => l.EndsWith("buil", StringComparison.Ordinal));
            var wrappedCjk205 = IntentionPlugin.WrapToWidth("客户超过三十天无跟进", 8);
            var okWrapCjk205 = wrappedCjk205.All(l => TerminalUi.DisplayWidth(l) <= 8)
                && string.Concat(wrappedCjk205) == "客户超过三十天无跟进";
            // 空串返回空列表；放得下时不折行（原样返回，仅去尾部空白）
            var okWrapEmpty205 = IntentionPlugin.WrapToWidth("", 10).Count == 0
                && IntentionPlugin.WrapToWidth("短  ", 10).SequenceEqual(["短"]);

            // ⑦ 中文禁则：开启标点不吊在行尾、闭合标点不掉到行首、`=` 两侧不断开
            var kinsoku205 = IntentionPlugin.WrapToWidth("客户（参考 Sale 列表）的跟进", 8);
            var okKinsoku205 = kinsoku205.All(l => !l.EndsWith('（'))
                && kinsoku205.All(l => !l.StartsWith('）') && !l.StartsWith('，') && !l.StartsWith('。'))
                && string.Concat(kinsoku205).Replace(" ", "") == "客户（参考Sale列表）的跟进";
            // `候选A=定时…` 不能断成 `候选A` / `=定时…`
            var assign205 = IntentionPlugin.WrapToWidth("候选A=定时后台服务每日扫描", 8);
            var okAssign205 = assign205.All(l => !l.StartsWith('='))
                && string.Concat(assign205) == "候选A=定时后台服务每日扫描";
            // `1 个月` 不能断成行尾 `1` + 行首 `个月`（数字与量词拆开读起来像两个概念）
            var unit205 = IntentionPlugin.WrapToWidth("并落实「1 个月无跟进掉公海」三条规则", 14);
            var okUnit205 = !unit205.Any(l => l.StartsWith("个月", StringComparison.Ordinal))
                && !unit205.Any(l => l.EndsWith(" 1", StringComparison.Ordinal))
                && string.Concat(unit205).Replace(" ", "") == "并落实「1个月无跟进掉公海」三条规则";

            // 中文长句优先断在句读标点之后（空格不再无条件优先，避免一行空掉大半）
            var punct205 = IntentionPlugin.WrapToWidth("改客户实体公海标记，最后跟进时间，执行者方案未定", 20);
            var okPunct205 = punct205.Count > 1
                && punct205[0].EndsWith('，')                       // 首行正好停在逗号后
                && punct205.All(l => TerminalUi.DisplayWidth(l) <= 20)
                && string.Concat(punct205) == "改客户实体公海标记，最后跟进时间，执行者方案未定";

            Console.WriteLine($"  缩进树排版且空字段跳过: {(okLayout205 ? "OK" : "FAIL")}");
            Console.WriteLine($"  字段之间空一行: {(okFieldGap205 ? "OK" : "FAIL")}");
            Console.WriteLine($"  超宽折行且续行保持缩进: {(okWrap205 ? "OK" : "FAIL")}");
            Console.WriteLine($"  折行不丢内容: {(okNoLoss205 ? "OK" : "FAIL")}");
            Console.WriteLine($"  窄窗口不强行留白: {(okNarrow205 ? "OK" : "FAIL")}");
            Console.WriteLine($"  规则按 R1/R2 拆成标题+介绍: {(okSplitRules205 && okSplitRulesFallback205 ? "OK" : "FAIL")}");
            Console.WriteLine($"  规则渲染标题与介绍分行: {(okRulesRender205 ? "OK" : "FAIL")}");
            Console.WriteLine($"  计划按 1) 2) 拆行: {(okSplitPlan205 && okSplitPlanFallback205 ? "OK" : "FAIL")}");
            Console.WriteLine($"  计划渲染每步一行: {(okPlanRender205 ? "OK" : "FAIL")}");
            Console.WriteLine($"  WrapToWidth（英文断词/中文硬断/空串）: {(okWrapEn205 && okWrapCjk205 && okWrapEmpty205 ? "OK" : "FAIL")}");
            Console.WriteLine($"  中文禁则与 = 两侧不断开: {(okKinsoku205 && okAssign205 && okUnit205 && okPunct205 ? "OK" : "FAIL")}");

            var ok205 = okLayout205 && okFieldGap205 && okWrap205 && okNoLoss205 && okNarrow205
                && okSplitRules205 && okSplitRulesFallback205 && okRulesRender205
                && okSplitPlan205 && okSplitPlanFallback205 && okPlanRender205
                && okWrapEn205 && okWrapCjk205 && okWrapEmpty205
                && okKinsoku205 && okAssign205 && okUnit205 && okPunct205;
            Console.WriteLine($"  【测试 3.205】{(ok205 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.206 固化：CommandOutput 状态槽（斜杠命令输出与工具行共用同一条文字左边界）
        //       背景（用户反馈）：「终端我理解中的任务 排版优化下 现在看着很乱」→
        //       斜杠命令（/commit、/pr、/worktree、/pm …）的输出原本是「  [标签] 内容」，
        //       与工具行（O / V / X）、用户回显（>）、助手正文（*）的左边界不一致。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.206】CommandOutput 状态槽（槽宽 / 续行缩进 / 区块标题 / 无 ANSI）");

            // ① 每个槽恰好两列显示宽度，且都是 ASCII（中文终端不会把歧义宽字符当双宽）
            var slots206 = new (string Mark, string Text)[]
            {
                (CommandOutput.RunningMark, CommandOutput.Running("内容")),
                (CommandOutput.SuccessMark, CommandOutput.Success("内容")),
                (CommandOutput.FailureMark, CommandOutput.Failure("内容")),
                (CommandOutput.WarningMark, CommandOutput.Warning("内容")),
                (CommandOutput.HintMark, CommandOutput.Hint("内容")),
                (CommandOutput.HeadMark, CommandOutput.Head("内容")),
                (CommandOutput.DetailMark, CommandOutput.Detail("内容")),
                (CommandOutput.UserMark, CommandOutput.Line(CommandOutput.UserMark, "内容")),
            };
            var okSlots206 = slots206.All(s =>
                TerminalUi.DisplayWidth(s.Mark) == 2
                && s.Text == s.Mark + "内容"
                && s.Mark.All(c => c < 128))
                // 进度线的三个标记必须彼此不同，且 `>` 专属于用户输入（工具行用 `O`）：
                // 早先 `>` 同时表示「用户说话」和「工具开始」，一屏里两种语义撞在一起。
                // 大写是刻意的：小写 o/v/x 会和正文首字母连读，看不出这是状态列。
                && CommandOutput.RunningMark == "O " && CommandOutput.SuccessMark == "V "
                && CommandOutput.FailureMark == "X " && CommandOutput.UserMark == "> "
                && AgentService.FormatToolStart("读取文件", null).StartsWith("O ", StringComparison.Ordinal)
                && TerminalUi.FormatEcho("你好").StartsWith("> ", StringComparison.Ordinal);

            // ② 多行续行补两空格：正文左边界保持在三列，相对缩进原样保留
            var multi206 = CommandOutput.Hint("用法: /pm <子命令>\nlist   已装组件\n  lock  来源账本")
                .Replace("\r\n", "\n").Split('\n');
            var okContinuation206 = multi206.Length == 3
                && multi206.All(l => l.StartsWith("~ ", StringComparison.Ordinal) || l.StartsWith("  ", StringComparison.Ordinal))
                && multi206[1] == "  list   已装组件"
                && multi206[2] == "    lock  来源账本";   // 原有 2 空格缩进被保留在续行缩进之上

            // ③ 区块标题形如 `* ── 会话状态 ──`；空串只留槽、不补空格
            var okSection206 = CommandOutput.Section("会话状态") == "* ── 会话状态 ──"
                && CommandOutput.Detail("") == "  "
                && CommandOutput.Hint("") == "~ ";

            // ④ 不夹带 ANSI 转义（回滚重绘时颜色由 TerminalStyle 单独负责，纯函数不该自己染色）
            var anyEsc206 = slots206.Any(s => s.Text.Contains('\x1b'))
                || CommandOutput.Section("x").Contains('\x1b');

            // ⑤ 真实命令文案：转换后正文一字不差，只换了左边界
            var commit206 = CommandOutput.Success("[提交] 已提交 abc1234 修复登录跳转");
            var okText206 = commit206 == "V [提交] 已提交 abc1234 修复登录跳转"
                && commit206.Contains("已提交", StringComparison.Ordinal)
                && CommandOutput.Failure("[提交] 读取 Git 状态失败（退出码 128）").StartsWith("X ", StringComparison.Ordinal);

            Console.WriteLine($"  槽宽两列且为 ASCII: {(okSlots206 ? "OK" : "FAIL")}");
            Console.WriteLine($"  多行续行缩进且保留相对缩进: {(okContinuation206 ? "OK" : "FAIL")}");
            Console.WriteLine($"  区块标题与空串: {(okSection206 ? "OK" : "FAIL")}");
            Console.WriteLine($"  不含 ANSI 转义: {(!anyEsc206 ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令文案原样保留: {(okText206 ? "OK" : "FAIL")}");

            var ok206 = okSlots206 && okContinuation206 && okSection206 && !anyEsc206 && okText206;
            Console.WriteLine($"  【测试 3.206】{(ok206 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.207 各命令渲染器落同一条左边界（提交/PR/评审/统计/用量/后台命令/PR 意见/模型清单/输出风格）
        //       3.206 只验证 CommandOutput 本身；这里验证**真正在用的渲染函数**每一行都从状态槽起步，
        //       防止后续给某个 Formatter 补一行 `AppendLine("  …")` 又把排版打散。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.207】命令渲染器排版（每行都落在两列状态槽内）");

            // 每行必须以 7 个槽之一开头（`* ` / `O ` / `V ` / `X ` / `! ` / `~ ` / `  `），且槽是 ASCII 两列
            static bool OnSlotBoundary(string text) => text.Replace("\r\n", "\n").Split('\n')
                .Where(l => l.Length > 0)
                .All(l => l.Length >= 2 && l[..2] is "* " or "O " or "V " or "X " or "! " or "~ " or "  ");

            // ① 提交计划
            var commitFiles207 = new List<ChangedFile>
            {
                new("src/a.cs", 'M', ' '),
                new("src/b.cs", 'R', ' ', "src/a.cs"),
                new("docs/x.md", 'M', ' '),
            };
            var commitPlan207 = CommitPlanner.FormatPlan(commitFiles207, "feat: 新增登录页\n\n- 补测试");
            var okCommit207 = OnSlotBoundary(commitPlan207)
                && commitPlan207.Contains("* 将提交 3 个文件", StringComparison.Ordinal)
                && commitPlan207.Contains("  - [重命名] src/b.cs（原 src/a.cs）", StringComparison.Ordinal)
                && commitPlan207.Contains("  feat: 新增登录页", StringComparison.Ordinal);

            // ② PR 计划（含 gh 不可用时的降级行必须是 `! ` 警告槽）
            var prCommits207 = new List<CommitInfo>
            {
                new("abc1234", "alice", "2026-01-01", "feat: 登录"),
                new("def5678", "bob", "2026-01-02", "test: 补测试"),
            };
            var prFiles207 = new List<DiffFile> { new("src/a.cs", 10, 2) };
            var prPlan207 = PullRequestPlanner.FormatPlan(
                "feat/login", "main", "origin", prCommits207, prFiles207, "feat: 登录", "## 摘要\n- 新增登录", ghAvailable: false);
            var okPr207 = OnSlotBoundary(prPlan207)
                && prPlan207.Contains("* 将创建 PR：feat/login → main（远程 origin）", StringComparison.Ordinal)
                && prPlan207.Contains("! 建 PR：未检测到 gh CLI", StringComparison.Ordinal);

            // ③ 变更评审：无问题 → `+ ` 结论；有高危 → `x ` 结论 + 区块标题
            var clean207 = ChangeScanner.Scan([new FileChangeSnapshot("src/ok.cs", "ok", "写入文件", 1, false, "", "var x = 1;", null)]);
            var risky207 = ChangeScanner.Scan(
                [new FileChangeSnapshot("src/x.cs", "x", "写入文件", 1, false, "", "eval(input);", null)]);
            var cleanText207 = ChangeScanner.FormatReport(clean207);
            var riskyText207 = ChangeScanner.FormatReport(risky207);
            var okScan207 = OnSlotBoundary(cleanText207) && OnSlotBoundary(riskyText207)
                && cleanText207.Contains("V 结论：未发现明显问题", StringComparison.Ordinal)
                && riskyText207.Contains("X 结论：", StringComparison.Ordinal)
                && riskyText207.Contains("* ── 高危", StringComparison.Ordinal);

            // ④ 跨会话统计：空报告也是 `~ ` 提示，不再是顶格/裸缩进
            var emptyStats207 = SessionStats.FormatReport(SessionStats.BuildReport(Array.Empty<SessionStats.SessionScan?>()));
            var okStats207 = OnSlotBoundary(emptyStats207)
                && emptyStats207.Contains("* ── 会话统计（全部，共 0 个会话） ──", StringComparison.Ordinal)
                && emptyStats207.Contains("~ （还没有可统计的会话记录）", StringComparison.Ordinal)
                && OnSlotBoundary(UsageStats.FormatReport(UsageStats.BuildReport(Array.Empty<UsageStats.SessionUsageScan?>())));

            // ⑤ 后台命令清单：空清单 `~ `，有条目时标题 `* `、明细两列
            var bashes207 = BashesCommand.Format(
            [
                new BackgroundCommandRegistry.Snapshot(100, "dotnet run", @"C:\logs\a.log", new DateTime(2026, 1, 2, 3, 4, 5), true, null),
            ]);
            var okBashes207 = OnSlotBoundary(bashes207)
                && OnSlotBoundary(BashesCommand.Format([]))
                && bashes207.Contains("* 后台命令 1 个", StringComparison.Ordinal)
                && bashes207.Contains("  - PID 100 [运行中]", StringComparison.Ordinal);

            // ⑥ PR 评审意见：未解决 `! `、已解决 `+ `、讨论 `~ `，正文落在明细列
            var prInfo207 = new PrInfo(42, "feat: add widgets", "https://example.invalid/pr/42",
                State: "OPEN", IsDraft: false, BaseRefName: "main", HeadRefName: "feat/a",
                ReviewDecision: "CHANGES_REQUESTED");
            var threads207 = new List<PrComment>
            {
                new(PrCommentKind.ReviewThread, "alice", "这里要判空", "src/a.cs", 42),
                new(PrCommentKind.ReviewThread, "bob", "已改", "src/b.cs", 7, Resolved: true),
                new(PrCommentKind.IssueComment, "carol", "讨论一下", null, null),
            };
            var prText207 = PrComments.FormatSummary(prInfo207, threads207, includeResolved: true);
            var okPrText207 = OnSlotBoundary(prText207)
                && prText207.Contains("* [PR #42] feat: add widgets", StringComparison.Ordinal)
                && prText207.Contains("! 未解决  src/a.cs:42 · alice", StringComparison.Ordinal)
                && prText207.Contains("V 已解决  src/b.cs:7 · bob", StringComparison.Ordinal)
                && prText207.Contains("~ 讨论评论 · carol", StringComparison.Ordinal)
                && prText207.Contains("  这里要判空", StringComparison.Ordinal);

            // ⑦ 模型清单与输出风格清单：当前项 `* `、其余 `  `、用法 `~ `
            var modelText207 = ModelSelector.FormatList("fast-model", "base-model", ["fast-model", "base-model"]);
            var styleText207 = OutputStyleStore.FormatList(
            [
                new OutputStyleStore.OutputStyle("default", "默认口吻", "", ""),
                new OutputStyleStore.OutputStyle("mine", "自定义口吻", "正文", "/styles/mine.md"),
            ], "default");
            var okLists207 = OnSlotBoundary(modelText207) && OnSlotBoundary(styleText207)
                && modelText207.Contains("* 当前模型: fast-model", StringComparison.Ordinal)
                && modelText207.Contains("* fast-model", StringComparison.Ordinal)
                && modelText207.Contains("~ 用法: /model", StringComparison.Ordinal)
                && styleText207.Contains("* default（内置） — 默认口吻", StringComparison.Ordinal)
                && styleText207.Contains("  - mine（自定义） — 自定义口吻", StringComparison.Ordinal);

            // ⑧ 工作树列表：当前工作树 `* `、其余明细
            var wtList207 = WorktreePlanner.FormatList(
                [new WorktreeEntry("/repo", "abcdef1234", "refs/heads/main"), new WorktreeEntry("/repo-feat", "abcdef1234", "refs/heads/feat")],
                "/repo");
            var okWorktree207 = OnSlotBoundary(wtList207)
                && wtList207.Contains("* /repo", StringComparison.Ordinal)
                && wtList207.Contains("main   ← 当前", StringComparison.Ordinal)
                && wtList207.Contains("  - /repo-feat  feat", StringComparison.Ordinal);

            // ⑨ 直接 Shell 与命令护栏：`!` 直跑的回显/错误段/退出码、护栏提示都落在槽内
            //    注意：命令的标准输出正文原样保留（用户自己命令的输出不能加缩进），只断言本程序补的行
            var shellErr207 = ShellMode.FormatBody("", "boom") + "\n" + ShellMode.FormatEcho("git status");
            var shellExit207 = ShellMode.FormatOutput(3, "", "");
            var guard207 = CommandGuard.FormatNotice("rm -rf /", CommandGuard.Analyze("rm -rf /"));
            var okShellGuard207 = OnSlotBoundary(shellExit207) && OnSlotBoundary(guard207)
                && shellErr207.StartsWith("! [错误输出]", StringComparison.Ordinal)
                && shellErr207.Contains("\n* Shell · $ git status", StringComparison.Ordinal)
                && shellExit207.Contains("~ 退出码 3", StringComparison.Ordinal)
                && guard207.StartsWith("! [命令护栏]", StringComparison.Ordinal);

            // ⑩ 斜杠命令的用法串：首行 `~ 用法: `，多行子命令也只占槽内两列
            //    这些是 private static readonly 字段（嵌在 `x 未知选项: …` 之后单独 WriteLine 输出），
            //    取值走反射——改了缩进而没跑真实命令时，这里能立刻发现。
            var usageFields207 = new[] { "CommitUsage", "StatsUsage", "UsageCommandUsage", "CopyUsage", "PrCommentsUsage", "WorktreeUsage" };
            var usageTexts207 = usageFields207
                .Select(n => (Name: n, Text: (string?)typeof(AgentService)
                    .GetField(n, BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null)))
                .ToArray();
            var okUsage207 = usageTexts207.All(u => u.Text is not null
                    && u.Text.StartsWith("~ 用法: ", StringComparison.Ordinal)
                    && OnSlotBoundary(u.Text))
                // 多行用法串的续行统一 8 列（`~ ` 2 + 续行 2 + 源码 4/6 取决于命令），只要与首行 `/` 同列即可
                && usageTexts207.Single(u => u.Name == "WorktreeUsage").Text!
                    .Split('\n').All(l => l.StartsWith("~ 用法: /worktree", StringComparison.Ordinal) || l.StartsWith("        /worktree", StringComparison.Ordinal))
                // 同样走 `~ ` 槽的非字段用法串：裸 `!` 的提示、/bashes 的用法清单
                && ShellMode.Usage.StartsWith("~ 用法: ", StringComparison.Ordinal)
                && OnSlotBoundary(CommandOutput.Hint(BashesCommand.Usage()));

            // ⑫ /gen-skill 的调用参数必须覆盖插件方法的全部形参（除 ToolRegistry 注入的 kernel/ct）：
            //    漏一个就会在 Kernel.InvokeAsync 里抛 KernelException 把整个进程带崩（实测过一次）。
            var genSkillMethod207 = typeof(SkillRegistryPlugin)
                .GetMethod("GenerateSkillFromProjectAsync", BindingFlags.Public | BindingFlags.Instance)!;
            var genSkillRequired207 = genSkillMethod207.GetParameters()
                .Select(p => p.Name!)
                .Where(n => n is not ("kernel" or "cancellationToken" or "ct"))
                .ToArray();
            var genSkillArgs207 = AgentService.BuildGenerateSkillArguments("demo-skill");
            var okGenSkill207 = genSkillRequired207.Length > 0
                && genSkillRequired207.All(n => genSkillArgs207.ContainsName(n))
                && (string?)genSkillArgs207["name"] == "demo-skill"
                && (genSkillArgs207["description"] as string ?? "").Contains("demo-skill", StringComparison.Ordinal);

            // ⑪ MCP 清单：不再顶格裸 JSON，标题 `* `、每台一条明细，名字按显示宽度补齐
            var mcpText207 = McpRegistryPlugin.FormatList(
            [
                new McpServerConfig { Name = "ctx7", Transport = McpTransportType.Stdio, Command = "npx", Arguments = ["-y", "@upstash/context7-mcp"] },
                new McpServerConfig { Name = "longer-name", Transport = McpTransportType.Http, Endpoint = "http://127.0.0.1:9999/mcp" },
            ]);
            var okMcp207 = OnSlotBoundary(mcpText207)
                && mcpText207.StartsWith("* ── MCP 服务器（2 台） ──", StringComparison.Ordinal)
                && mcpText207.Contains("  - ctx7         stdio  npx -y @upstash/context7-mcp", StringComparison.Ordinal)
                && mcpText207.Contains("  - longer-name  http  http://127.0.0.1:9999/mcp", StringComparison.Ordinal)
                && McpRegistryPlugin.FormatList([]) == "~ （暂无 MCP 服务器）";

            Console.WriteLine($"  提交计划: {(okCommit207 ? "OK" : "FAIL")}");
            Console.WriteLine($"  PR 计划: {(okPr207 ? "OK" : "FAIL")}");
            Console.WriteLine($"  变更评审: {(okScan207 ? "OK" : "FAIL")}");
            Console.WriteLine($"  统计报表: {(okStats207 ? "OK" : "FAIL")}");
            Console.WriteLine($"  后台命令: {(okBashes207 ? "OK" : "FAIL")}");
            Console.WriteLine($"  PR 意见: {(okPrText207 ? "OK" : "FAIL")}");
            Console.WriteLine($"  清单类（模型/风格）: {(okLists207 ? "OK" : "FAIL")}");
            Console.WriteLine($"  工作树列表: {(okWorktree207 ? "OK" : "FAIL")}");
            Console.WriteLine($"  Shell 与命令护栏: {(okShellGuard207 ? "OK" : "FAIL")}");
            Console.WriteLine($"  用法串: {(okUsage207 ? "OK" : "FAIL")}");
            Console.WriteLine($"  MCP 清单: {(okMcp207 ? "OK" : "FAIL")}");
            Console.WriteLine($"  /gen-skill 参数: {(okGenSkill207 ? "OK" : "FAIL")}");

            var ok207 = okCommit207 && okPr207 && okScan207 && okStats207 && okBashes207 && okPrText207 && okLists207 && okWorktree207 && okShellGuard207 && okUsage207 && okMcp207 && okGenSkill207;
            Console.WriteLine($"  【测试 3.207】{(ok207 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.208 选项行前缀只用 ASCII（高亮 / 已选 / 讨论项对齐）
        //       背景：`▶`（U+25B6）与 `✓`（U+2713）都是 East-Asian Ambiguous 字符，
        //       中文终端按双列渲染时高亮行/已选行会比其它行宽一列，选项文字整体错列。
        //       现按 Claude Code 的询问界面排成 `> 1. 标题`（单选）/ `> 1. [x] 标题`（多选）。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.208】选项行前缀（ASCII / 对齐 / 勾选语义）");

            var rows208 = new[]
            {
                ("普通", TerminalUi.FormatChoiceLine(false, false, false, false, 0, "确认")),
                ("高亮", TerminalUi.FormatChoiceLine(true, false, false, false, 0, "确认")),
                ("多选未选", TerminalUi.FormatChoiceLine(false, true, false, false, 0, "甲")),
                ("多选已选", TerminalUi.FormatChoiceLine(false, true, true, false, 0, "甲")),
                ("高亮已选", TerminalUi.FormatChoiceLine(true, true, true, false, 0, "甲")),
                ("讨论项", TerminalUi.FormatChoiceLine(false, false, false, true, 1, ChoiceResult.DiscussLabel)),
            };

            // ① 单选项前缀 `{arrow} N. ` 恒为 5 列且全 ASCII；正文从下标 5 开始。
            var okSinglePrefix208 = rows208[0].Item2[..5].All(c => c < 128)
                && TerminalUi.DisplayWidth(rows208[0].Item2[..5]) == 5
                && rows208[0].Item2[2] >= '0' && rows208[0].Item2[2] <= '9'
                && rows208[0].Item2[3] == '.' && rows208[0].Item2[4] == ' '
                && TerminalUi.ChoiceTextIndentFor(false) == 5;

            // ② 多选项在编号后多一个 4 列的勾选位：`> 1. [x] ` / `  1. [ ] `（正文列 9）。
            var okMultiPrefix208 = rows208[2].Item2.StartsWith("  1. [ ] ", StringComparison.Ordinal)
                && rows208[3].Item2.StartsWith("  1. [x] ", StringComparison.Ordinal)
                && rows208[4].Item2.StartsWith("> 1. [x] ", StringComparison.Ordinal)
                && TerminalUi.DisplayWidth(rows208[2].Item2[..9]) == 9
                && rows208[2].Item2[..9].All(c => c < 128)
                && TerminalUi.ChoiceTextIndentFor(true) == 9;

            // ③ 语义：高亮 `>`、已选 `[x]`、未选 `[ ]`；讨论项是动作行，不带勾选位
            var okSemantics208 = rows208[1].Item2[0] == '>' && rows208[0].Item2[0] == ' '
                && rows208[5].Item2.StartsWith("  2. ", StringComparison.Ordinal)
                && rows208.All(r => r.Item2[0] is ' ' or '>');

            // ④ 正文完整保留（前缀不改写候选文字）
            var okText208 = rows208[0].Item2.EndsWith("确认", StringComparison.Ordinal)
                && rows208[5].Item2.EndsWith(ChoiceResult.DiscussLabel, StringComparison.Ordinal);

            Console.WriteLine($"  单选项前缀 4 列且为 ASCII: {(okSinglePrefix208 ? "OK" : "FAIL")}");
            Console.WriteLine($"  多选勾选位对齐: {(okMultiPrefix208 ? "OK" : "FAIL")}");
            Console.WriteLine($"  高亮/勾选语义: {(okSemantics208 ? "OK" : "FAIL")}");
            Console.WriteLine($"  正文完整保留: {(okText208 ? "OK" : "FAIL")}");

            var ok208 = okSinglePrefix208 && okMultiPrefix208 && okSemantics208 && okText208;
            Console.WriteLine($"  【测试 3.208】{(ok208 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.209 执行者确认的选项判定（选「先别动」必须停下，不能被当成同意）
        //       背景：实测会话 20261111-100856——show_intent 就「要不要新建定时任务」
        //       弹出 0 按计划做 / 1 改为仅查询时计算 / 2 先别动，用户选了 2，
        //       旧代码只判了 == 1，下标 2 落到「按计划继续执行」，模型随即继续读文件。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.209】执行者确认选项判定（先别动 ≠ 同意）");

            // ① 0 号「按这个计划做」→ null，表示继续执行
            var okContinue209 = IntentionPlugin.ExecutorChoiceOutcome(0) is null;

            // ② 每个非零选项都必须有明确处置：选项表共 3 项（0/1/2），1..2 一个都不能漏
            var okAllStop209 = Enumerable.Range(1, 2).All(i => IntentionPlugin.ExecutorChoiceOutcome(i) is { Length: > 0 });

            // ③ 1 号「改为仅查询时计算」→ 要求改 rules 重新展示，不能继续按旧计划动手
            var one209 = IntentionPlugin.ExecutorChoiceOutcome(1) ?? "";
            var okIndex1_209 = one209.Contains("仅查询时计算", StringComparison.Ordinal)
                && one209.Contains("重新调用", StringComparison.Ordinal)
                && !one209.Contains("先别动", StringComparison.Ordinal);

            // ④ 2 号「先别动，我要讨论」→ 必须停止执行并回到讨论（回归点：旧代码这里返回「按计划继续」）
            var two209 = IntentionPlugin.ExecutorChoiceOutcome(2) ?? "";
            var okIndex2_209 = two209.Contains("先别动", StringComparison.Ordinal)
                && two209.Contains("停止执行", StringComparison.Ordinal)
                && !two209.Contains("按计划继续", StringComparison.Ordinal);

            // ⑤ 「沟通讨论」回执与 2 号同处置
            var okDiscuss209 = IntentionPlugin.DiscussExecutorMessage.Contains("沟通讨论", StringComparison.Ordinal)
                && IntentionPlugin.DiscussExecutorMessage.Contains("停止执行", StringComparison.Ordinal);

            Console.WriteLine($"  0 号继续执行: {(okContinue209 ? "OK" : "FAIL")}");
            Console.WriteLine($"  非零选项全部有处置: {(okAllStop209 ? "OK" : "FAIL")}");
            Console.WriteLine($"  1 号改为仅查询时计算: {(okIndex1_209 ? "OK" : "FAIL")}");
            Console.WriteLine($"  2 号先别动即停止: {(okIndex2_209 ? "OK" : "FAIL")}");
            Console.WriteLine($"  沟通讨论回执: {(okDiscuss209 ? "OK" : "FAIL")}");

            var ok209 = okContinue209 && okAllStop209 && okIndex1_209 && okIndex2_209 && okDiscuss209;
            Console.WriteLine($"  【测试 3.209】{(ok209 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.210 --help 排版（说明列统一对齐 / 用法示例同列 / 续行不歪）
        //       背景：选项说明按字符数补空格，而选项名里有中文（`<任务>`、`[类别]`），
        //       按字符补出来的列在终端里会差 1 列，说明文字整体参差不齐。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.210】--help 排版（说明列 30 / 用法示例列 45）");

            var lines210 = CliOptions.Usage().Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

            // 说明列 = 最后一段 2+ 空格之后的显示列（选项名里的空格都是单个，不会误判）
            static int DescColumn210(string line)
            {
                var t = line.TrimStart(' ');
                var lead = line.Length - t.Length;
                var idx = -1;
                var len = 0;
                for (var i = 0; i < t.Length;)
                {
                    if (t[i] != ' ') { i++; continue; }
                    var j = i;
                    while (j < t.Length && t[j] == ' ') j++;
                    if (j - i >= 2) { idx = i; len = j - i; }
                    i = j;
                }
                return idx < 0 ? -1 : lead + TerminalUi.DisplayWidth(t[..idx]) + len;
            }

            // ① 两行用法示例的说明同列（45）
            var usageCols210 = lines210
                .Where(l => l.TrimStart().StartsWith("SKAgent", StringComparison.Ordinal))
                .Select(DescColumn210)
                .ToList();
            var okUsage210 = usageCols210.Count == 2 && usageCols210.All(c => c == 45);

            // ② 选项区：带同行说明的行都在第 30 列；只有选项名的行，其续行必须以 30 个空格起
            var start210 = Array.FindIndex(lines210, l => l.Trim() == "选项:");
            var end210 = start210 < 0 ? -1 : Array.FindIndex(lines210, start210 + 1, l => l.Trim().Length == 0);
            var okOption210 = start210 >= 0 && end210 > start210;
            var inline210 = 0;
            if (okOption210)
            {
                for (var k = start210 + 1; k < end210; k++)
                {
                    var line = lines210[k];
                    if (line.Trim().Length == 0) continue;
                    var lead = line.Length - line.TrimStart(' ').Length;
                    if (lead >= 30)
                    {
                        // 说明续行：必须恰好从第 30 列开始
                        okOption210 &= lead == 30;
                        continue;
                    }
                    var col = DescColumn210(line);
                    if (col >= 0)
                    {
                        inline210++;
                        okOption210 &= col == 30;
                    }
                    else
                    {
                        // 选项名独占一行 → 下一行必须是第 30 列起的说明
                        var next = k + 1 < end210 ? lines210[k + 1] : "";
                        okOption210 &= next.Trim().Length > 0
                            && next.Length - next.TrimStart(' ').Length == 30;
                    }
                }
            }
            okOption210 &= inline210 >= 15;  // 说明确实是被逐行检查过的，不是空集

            Console.WriteLine($"  用法示例同列: {(okUsage210 ? "OK" : "FAIL")}");
            Console.WriteLine($"  选项说明列 30（同行 {inline210} 行）: {(okOption210 ? "OK" : "FAIL")}");

            var ok210 = okUsage210 && okOption210;
            Console.WriteLine($"  【测试 3.210】{(ok210 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.211 Markdown 正文按宽度折行 + 悬挂缩进
        //       背景：渲染器此前完全不折行，长行交给终端硬折——续行掉回第 0 列，
        //       列表项第二行看起来像新的一条，中文正文折行点参差不齐（用户截图对照 Claude Code）。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.211】Markdown 折行与悬挂缩进");

            static List<string> PlainLines211(string rendered) =>
                System.Text.RegularExpressions.Regex
                    .Replace(rendered, @"\x1b\[[0-9;]*m", "")
                    .Split('\n')
                    .ToList();

            // ① 长段落按 maxWidth 折行，续行保持正文左边界（gutter 2 列）
            var longPara211 = new string('中', 60);
            var paraOut211 = PlainLines211(MarkdownRenderer.Render(longPara211, ansi: true, maxWidth: 40, gutter: true));
            var okWrap211 = paraOut211.Count > 1
                && paraOut211.All(l => TerminalUi.DisplayWidth(l) <= 40)
                && paraOut211[0].StartsWith("* ", StringComparison.Ordinal)
                && paraOut211.Skip(1).All(l => l.StartsWith("  ", StringComparison.Ordinal))
                // 内容一字不少（折行只插入换行与槽位空格，首行的 `* ` 标记不算正文）
                && string.Concat(paraOut211).Replace(" ", "").TrimStart('*') == longPara211;

            // ② 无序列表悬挂缩进：续行对齐到项目符号之后的正文列，不是第 0 列也不是 gutter 列
            var bulletOut211 = PlainLines211(MarkdownRenderer.Render(
                "- " + new string('中', 40), ansi: true, maxWidth: 40, gutter: true));
            var okBullet211 = bulletOut211.Count > 1
                && bulletOut211[0].StartsWith("* - ", StringComparison.Ordinal)      // gutter 标记 + 项目符号
                && bulletOut211.Skip(1).All(l => l.StartsWith("    ", StringComparison.Ordinal))  // 2 列槽 + 2 列符号
                && bulletOut211.All(l => TerminalUi.DisplayWidth(l) <= 40);

            // ③ 有序列表同理：续行对齐到「N. 」之后
            var orderedOut211 = PlainLines211(MarkdownRenderer.Render(
                "1. " + new string('中', 40), ansi: true, maxWidth: 40, gutter: true));
            var okOrdered211 = orderedOut211.Count > 1
                && orderedOut211[0].StartsWith("* 1. ", StringComparison.Ordinal)
                && orderedOut211.Skip(1).All(l => l.StartsWith("     ", StringComparison.Ordinal));

            // ④ 引用行折行后仍带竖线缩进，且首行不会只剩一个「│」
            var quoteOut211 = PlainLines211(MarkdownRenderer.Render(
                "> " + new string('中', 40), ansi: true, maxWidth: 40, gutter: true));
            var okQuote211 = quoteOut211.Count > 1
                && quoteOut211.All(l => TerminalUi.DisplayWidth(l) <= 40)
                && quoteOut211[0].StartsWith("* │ 中", StringComparison.Ordinal)
                && quoteOut211.Skip(1).All(l => l.StartsWith("    ", StringComparison.Ordinal));

            // ⑤ 折行不切 ANSI 转义序列：粗体段落折行后每行都不含半截转义
            var boldOut211 = MarkdownRenderer.Render(
                "**" + new string('中', 40) + "**", ansi: true, maxWidth: 40);
            var okAnsi211 = !System.Text.RegularExpressions.Regex.IsMatch(boldOut211, @"\x1b(?!\[[0-9;]*m)")
                && PlainLines211(boldOut211).All(l => l.Contains('中'));

            // ⑥ 代码行不折行（复制粘贴不该多出换行）
            var codeOut211 = PlainLines211(MarkdownRenderer.Render(
                "```cs\nvar veryLongVariableName = SomeVeryLongMethodCall(anotherLongArgument, yetAnotherOne);\n```",
                ansi: true, maxWidth: 40));
            var okCode211 = codeOut211.Any(l => l.Contains("yetAnotherOne"));

            // ⑦ maxWidth = 0（管道/CI、E2E 默认）完全不折行
            var noWrap211 = PlainLines211(MarkdownRenderer.Render("- " + new string('中', 40), ansi: true, gutter: true))
                .Where(l => l.Length > 0).ToList();
            var okNoWrap211 = noWrap211.Count == 1 && noWrap211[0].StartsWith("* - ", StringComparison.Ordinal);

            // ⑧ 项目符号是 ASCII（East-Asian Ambiguous 的 • 会让悬挂缩进差一列）
            var bulletGlyph211 = PlainLines211(MarkdownRenderer.Render("- 甲", ansi: true, gutter: true))[0];
            var okGlyph211 = bulletGlyph211 == "* - 甲";

            Console.WriteLine($"  长段落折行: {(okWrap211 ? "OK" : "FAIL")}");
            Console.WriteLine($"  无序列表悬挂缩进: {(okBullet211 ? "OK" : "FAIL")}");
            Console.WriteLine($"  有序列表悬挂缩进: {(okOrdered211 ? "OK" : "FAIL")}");
            Console.WriteLine($"  引用折行: {(okQuote211 ? "OK" : "FAIL")}");
            Console.WriteLine($"  折行不切 ANSI: {(okAnsi211 ? "OK" : "FAIL")}");
            Console.WriteLine($"  代码行不折行: {(okCode211 ? "OK" : "FAIL")}");
            Console.WriteLine($"  未设宽度不折行: {(okNoWrap211 ? "OK" : "FAIL")}");
            Console.WriteLine($"  项目符号 ASCII: {(okGlyph211 ? "OK" : "FAIL")}");

            var ok211 = okWrap211 && okBullet211 && okOrdered211 && okQuote211
                     && okAnsi211 && okCode211 && okNoWrap211 && okGlyph211;
            Console.WriteLine($"  【测试 3.211】{(ok211 ? "全部 OK" : "存在失败项")}\n");
        }
    }
}
